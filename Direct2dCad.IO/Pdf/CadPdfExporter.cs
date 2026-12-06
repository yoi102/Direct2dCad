using System.Globalization;
using System.IO.Compression;
using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Export;

namespace Direct2dCad.IO.Pdf;

/// <summary>Which CJK font draws Han characters in a text that has no kana or hangul to tell the language.</summary>
public enum CadPdfHanFont
{
    Japanese,
    SimplifiedChinese,
    TraditionalChinese,
    Korean
}

public sealed record CadPdfExportOptions(
    LayoutId? LayoutId = null,
    bool ExportAllLayouts = false,
    bool IncludeBackground = true,
    double MarginMm = 10.0,
    bool CompressStreams = true)
{
    /// <summary>The space exported when no layout is: model space, or a block being edited.</summary>
    public BlockId OwnerBlockId { get; init; } = BlockId.ModelSpace;

    /// <summary>Draws OLE content; without it, or when it fails, OLE objects are exported as their frame.</summary>
    public CadExportOleRasterizer? OleRasterizer { get; init; }

    /// <summary>The font for Han characters; by default the one of the current UI language.</summary>
    public CadPdfHanFont HanFont { get; init; } = CadPdfExporter.DefaultHanFont(CultureInfo.CurrentUICulture);

    /// <summary>Total hatch lines allowed per exported PDF page; extra hatches are omitted and reported.</summary>
    public int MaximumHatchLines { get; init; } = CadExportGeometryHelper.MaximumExportHatchLines;

    /// <summary>Maximum expanded block references per exported PDF page; excess instances are skipped and reported.</summary>
    public long MaximumExpandedBlockInstances { get; init; } = CadExportGeometryHelper.MaximumExpandedBlockInstances;

    /// <summary>
    /// TrueType files searched in order for characters beyond the Basic Multilingual Plane; null for the Windows fonts
    /// (<see cref="CadPdfExporter.DefaultFallbackFontFiles"/>).
    /// </summary>
    internal IReadOnlyList<string>? FallbackFontFiles { get; init; }
}

/// <summary>
/// Zero-dependency, NativeAOT-safe vector PDF exporter supporting exact millimeter paper coordinates,
/// multi-layout sheets, clipped layout viewports, cubic Bezier curves, even-odd fills, hatch patterns,
/// alpha ExtGState, text (WinAnsi Helvetica plus non-embedded CJK fonts, and embedded subsets of system fonts for
/// characters beyond the Basic Multilingual Plane and emoji sequences, in colour where the font has colour layers),
/// raster images, dimensions, and nested
/// block references. Page content is streamed: memory stays at about one buffer whatever the drawing's size.
/// </summary>
public sealed class CadPdfExporter
{
    private const double PointsPerMillimeter = 72.0 / 25.4;

    // PDF 1.6 implementation limit for a page side in default user units (200 inches); larger sheets use UserUnit.
    private const double MaximumPageSideUnits = 14400.0;

    // And the smallest side a page may have.
    private const double MinimumPageSideUnits = 3.0;

    public static CadPdfHanFont DefaultHanFont(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        var name = culture.Name;
        if (name.StartsWith("ko", StringComparison.OrdinalIgnoreCase))
            return CadPdfHanFont.Korean;
        if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return name.Contains("Hant", StringComparison.OrdinalIgnoreCase) ||
                   name.EndsWith("TW", StringComparison.OrdinalIgnoreCase) ||
                   name.EndsWith("HK", StringComparison.OrdinalIgnoreCase) ||
                   name.EndsWith("MO", StringComparison.OrdinalIgnoreCase)
                ? CadPdfHanFont.TraditionalChinese
                : CadPdfHanFont.SimplifiedChinese;
        }
        return CadPdfHanFont.Japanese;
    }

    /// <summary>
    /// Windows fonts that cover characters beyond the Basic Multilingual Plane, in the order they are tried: Meiryo, the
    /// font text is drawn in on screen (JIS X 0213 ideographs), the emoji and symbol fonts, then the CJK Extension B
    /// fonts, the one of the Han font's script first.
    /// </summary>
    internal static IReadOnlyList<string> DefaultFallbackFontFiles(CadPdfHanFont han)
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (string.IsNullOrEmpty(folder))
            return [];
        string[] extensionB = han == CadPdfHanFont.TraditionalChinese ? ["mingliub.ttc", "simsunb.ttf"] : ["simsunb.ttf", "mingliub.ttc"];
        return new[] { "meiryo.ttc", "seguiemj.ttf", "seguisym.ttf" }.Concat(extensionB).Append("seguihis.ttf")
            .Select(name => Path.Combine(folder, name))
            .ToArray();
    }

    public CadExportReport Export(
        CadDocument document,
        Stream output,
        CadPdfExportOptions? options = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        options ??= new CadPdfExportOptions();
        token.ThrowIfCancellationRequested();

        var pages = ResolvePages(document, options);
        var report = new CadExportReport();
        using (var writer = new PdfFileWriter(output, document, options, report, token))
            writer.WritePdf(pages);
        output.Flush();
        return report;
    }

    public async Task<CadExportReport> ExportToFileAsync(
        CadDocument document,
        string path,
        CadPdfExportOptions? options = null,
        CadFileRevision? expectedDestination = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        CadExportReport? report = null;
        await CadExportGeometryHelper.WriteAtomicallyAsync(
            path,
            stream => report = Export(document, stream, options, token),
            expectedDestination,
            token).ConfigureAwait(false);
        return report ?? new CadExportReport();
    }

    private static List<PdfPage> ResolvePages(CadDocument document, CadPdfExportOptions options)
    {
        List<CadLayout?> layouts;
        if (options.ExportAllLayouts && document.Layouts.Count > 0)
            layouts = document.Layouts.Values.Cast<CadLayout?>().ToList();
        else if (options.LayoutId is { } id && document.TryGetLayout(id, out var found) && found is not null)
            layouts = [found];
        else
            layouts = [null];

        var pages = new List<PdfPage>(layouts.Count);
        foreach (var layout in layouts)
        {
            double widthMm;
            double heightMm;
            CadPointD origin;
            if (layout is not null)
            {
                origin = CadPointD.Origin;
                widthMm = Math.Max(1.0, layout.PaperWidth);
                heightMm = Math.Max(1.0, layout.PaperHeight);
            }
            else
            {
                var bounds = CadExportGeometryHelper.ComputeContentBounds(document, options.OwnerBlockId);
                var margin = double.IsFinite(options.MarginMm) ? Math.Max(0.0, options.MarginMm) : 10.0;
                if (bounds.IsEmpty)
                    bounds = CadRectD.FromXYWH(0, 0, 100, 100);
                origin = new CadPointD(bounds.MinX - margin, bounds.MinY - margin);
                widthMm = Math.Max(1.0, bounds.Width + margin * 2);
                heightMm = Math.Max(1.0, bounds.Height + margin * 2);
            }

            // Drawings larger than 5.08 m keep their 1:1 size through UserUnit (PDF 1.6): one unit becomes
            // UserUnit/72 inch, so the page stays within the 14,400-unit limit and still prints at full size.
            var longestPoints = Math.Max(widthMm, heightMm) * PointsPerMillimeter;
            var userUnit = longestPoints > MaximumPageSideUnits ? Math.Ceiling(longestPoints / MaximumPageSideUnits) : 1.0;
            pages.Add(new PdfPage(layout, origin, widthMm, heightMm, userUnit));
        }
        return pages;
    }

    private sealed record PdfPage(CadLayout? Layout, CadPointD Origin, double WidthMm, double HeightMm, double UserUnit)
    {
        /// <summary>Page units per millimetre.</summary>
        public double Scale => PointsPerMillimeter / UserUnit;

        public double WidthUnits => Math.Max(MinimumPageSideUnits, WidthMm * Scale);
        public double HeightUnits => Math.Max(MinimumPageSideUnits, HeightMm * Scale);

        public CadMatrixD ToPage => new(Scale, 0, 0, Scale, -Origin.X * Scale, -Origin.Y * Scale);
    }

    private enum PdfFont
    {
        Helvetica,
        HelveticaBold,
        HelveticaOblique,
        HelveticaBoldOblique,
        Japanese,
        SimplifiedChinese,
        TraditionalChinese,
        Korean
    }

    private sealed record PdfPendingImage(int ObjectId, int? MaskId, CadImage? Image, CadExportRaster? Raster);

    /// <summary>
    /// A fallback font embedded as a subset of the glyphs drawn from it. Each CID is one glyph drawn for one text at one
    /// advance, so a glyph two characters share (or a ligature) gives each its own text back, and a colour layer can
    /// advance nothing; CID 0 is the missing glyph.
    /// </summary>
    private sealed class PdfEmbeddedFont(PdfTrueTypeFont font, int id)
    {
        private readonly Dictionary<(int Glyph, string Text, int Advance), int> _cidOf = [];

        public PdfTrueTypeFont Font { get; } = font;
        public int Id { get; } = id;
        public List<(int Glyph, string Text, int Advance)> Cids { get; } = [(0, "", 0)];

        /// <summary>The CID drawing <paramref name="glyph"/> for <paramref name="text"/>; -1 once the 65,536 are used up.</summary>
        public int Cid(int glyph, string text, int advance)
        {
            if (_cidOf.TryGetValue((glyph, text, advance), out var cid))
                return cid;
            if (Cids.Count > ushort.MaxValue)
                return -1;
            cid = Cids.Count;
            Cids.Add((glyph, text, advance));
            _cidOf[(glyph, text, advance)] = cid;
            return cid;
        }
    }

    /// <summary>A colour layer drawn from an embedded font: its CID and colour, null for the text's.</summary>
    private readonly record struct PdfLayerCid(int Cid, CadColor? Color);

    /// <summary>
    /// A glyph of a cluster: its CID, or the CIDs of its colour layers, and how far the pen moves before and after it
    /// (GPOS placements), in thousandths of an em.
    /// </summary>
    private sealed record PdfClusterGlyph(int Cid, PdfLayerCid[]? Layers, double MoveBefore, double MoveAfter);

    /// <summary>
    /// A grapheme cluster drawn from one embedded font (by index; -1 when it draws nothing), and its text when the
    /// glyphs are wrapped in marked content giving it: when there are several of them or colour layers.
    /// </summary>
    private sealed record PdfFallbackCluster(int Font, PdfClusterGlyph[] Glyphs, string? ActualText);

    /// <summary>
    /// Writes objects with exact byte offsets; streams go straight to the output. Disposing it closes the fallback font
    /// files, which stay open while the export reads glyphs from them.
    /// </summary>
    private sealed class PdfFileWriter(
        Stream output,
        CadDocument document,
        CadPdfExportOptions options,
        CadExportReport report,
        CancellationToken token) : IDisposable
    {
        private readonly CountingStream _out = new(output);
        private readonly List<long> _offsets = [0];
        private readonly Dictionary<(int Fill, int Stroke), (string Name, int Id)> _extGStates = [];
        private readonly Dictionary<PdfFont, int> _fonts = [];
        // Characters beyond the BMP and emoji sequences: the fallback files are opened one by one as clusters need them,
        // and each one that draws a cluster becomes an embedded font.
        private readonly List<PdfTrueTypeFont?> _fallbackFonts = [];
        private readonly List<PdfEmbeddedFont> _embeddedFonts = [];
        private readonly Dictionary<(string Cluster, bool EmojiPresentation, bool Color), PdfFallbackCluster?> _fallbackClusters = [];
        private IReadOnlyList<string>? _fallbackFiles;
        private readonly Dictionary<CadGradientFillStyle, (string Name, int Id)> _gradientShadings =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(CadGradientFillStyle Gradient, int Opacity, string Box), (string Name, int Id)> _gradientMasks = [];
        private readonly Dictionary<CadImage, PdfPendingImage> _sharedImages = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<int> _writtenImageIds = [];
        // Objects that pages refer to, written after the pages (a page's content stream is open while it is built).
        private readonly List<Action> _deferredObjects = [];

        public void Dispose()
        {
            foreach (var font in _fallbackFonts)
                font?.Dispose();
            _fallbackFonts.Clear();
        }

        public void WritePdf(List<PdfPage> pages)
        {
            var version = pages.Exists(static p => p.UserUnit > 1.0) ? "1.6" : "1.4";
            WriteAscii($"%PDF-{version}\n%");
            // Binary marker bytes, so transfer tools treat the file as binary.
            _out.Write([0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
            var catalogId = Reserve();
            var pagesId = Reserve();

            var pageIds = new List<int>(pages.Count);
            foreach (var page in pages)
            {
                token.ThrowIfCancellationRequested();
                pageIds.Add(WritePage(page, pagesId));
            }

            WriteFonts();
            foreach (var ((fill, stroke), (_, id)) in _extGStates)
                WriteObject(id, $"<< /Type /ExtGState /ca {F(fill / 255.0)} /CA {F(stroke / 255.0)} >>");
            foreach (var write in _deferredObjects)
                write();

            var kids = string.Join(" ", pageIds.Select(static id => $"{id} 0 R"));
            WriteObject(pagesId, $"<< /Type /Pages /Kids [{kids}] /Count {pageIds.Count} >>");
            WriteObject(catalogId, $"<< /Type /Catalog /Pages {pagesId} 0 R >>");

            var xrefOffset = _out.Position;
            var xref = new StringBuilder(32 + _offsets.Count * 20);
            xref.Append("xref\n0 ").Append(_offsets.Count).Append('\n');
            xref.Append("0000000000 65535 f \n");
            for (var i = 1; i < _offsets.Count; i++)
            {
                if (_offsets[i] < 0)
                    throw new InvalidOperationException($"PDF object {i} was reserved but never written.");
                xref.Append(_offsets[i].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            }
            WriteAscii(xref.ToString());
            WriteAscii($"trailer\n<< /Size {_offsets.Count} /Root {catalogId} 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
            _out.Flush();
        }

        private int WritePage(PdfPage page, int pagesId)
        {
            var contentId = Reserve();
            var builder = new PdfPageContentBuilder(this, document, page, options, report, token);
            WriteStream(contentId, "", options.CompressStreams, builder.Build);

            foreach (var image in builder.Images)
            {
                if (_writtenImageIds.Add(image.ObjectId))
                    WriteImage(image);
            }

            var resources = new StringBuilder("<< /ProcSet [/PDF /Text /ImageB /ImageC]");
            if (builder.Fonts.Count > 0 || builder.EmbeddedFonts.Count > 0)
            {
                resources.Append(" /Font <<");
                foreach (var font in builder.Fonts)
                    resources.Append(" /").Append(FontResourceName(font)).Append(' ').Append(FontId(font)).Append(" 0 R");
                foreach (var index in builder.EmbeddedFonts)
                    resources.Append(" /").Append(EmbeddedFontResourceName(index)).Append(' ').Append(EmbeddedFontId(index)).Append(" 0 R");
                resources.Append(" >>");
            }
            if (builder.ExtGStates.Count > 0)
            {
                resources.Append(" /ExtGState <<");
                foreach (var (name, id) in builder.ExtGStates)
                    resources.Append(" /").Append(name).Append(' ').Append(id).Append(" 0 R");
                resources.Append(" >>");
            }
            if (builder.Shadings.Count > 0)
            {
                resources.Append(" /Shading <<");
                foreach (var (name, id) in builder.Shadings)
                    resources.Append(" /").Append(name).Append(' ').Append(id).Append(" 0 R");
                resources.Append(" >>");
            }
            if (builder.Images.Count > 0)
            {
                resources.Append(" /XObject <<");
                var pageImageIds = new HashSet<int>();
                foreach (var image in builder.Images)
                {
                    if (pageImageIds.Add(image.ObjectId))
                        resources.Append(" /Im").Append(image.ObjectId).Append(' ').Append(image.ObjectId).Append(" 0 R");
                }
                resources.Append(" >>");
            }
            resources.Append(" >>");

            var pageId = Reserve();
            var userUnit = page.UserUnit > 1.0 ? $" /UserUnit {F(page.UserUnit)}" : "";
            WriteObject(pageId,
                $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 {F(page.WidthUnits)} {F(page.HeightUnits)}]{userUnit} " +
                $"/Resources {resources} /Contents {contentId} 0 R >>");
            return pageId;
        }

        public (string Name, int Id) GetExtGState(int fillAlpha, int strokeAlpha)
        {
            if (!_extGStates.TryGetValue((fillAlpha, strokeAlpha), out var state))
            {
                state = ($"GS{_extGStates.Count + 1}", Reserve());
                _extGStates[(fillAlpha, strokeAlpha)] = state;
            }
            return state;
        }

        /// <summary>The colour shading of <paramref name="gradient"/> in the unit square, shared by every page.</summary>
        public (string Name, int Id) GetGradientShading(CadGradientFillStyle gradient)
        {
            if (!_gradientShadings.TryGetValue(gradient, out var shading))
            {
                shading = ($"Sh{_gradientShadings.Count + 1}", Reserve());
                _gradientShadings[gradient] = shading;
                var id = shading.Id;
                var body = CreateShading(gradient, "/DeviceRGB",
                    static c => $"{F(c.R / 255.0)} {F(c.G / 255.0)} {F(c.B / 255.0)}");
                _deferredObjects.Add(() => WriteObject(id, body));
            }
            return shading;
        }

        /// <summary>
        /// A graphics state whose luminosity soft mask holds the stop alphas of <paramref name="gradient"/>, laid out
        /// as its colour shading, with <paramref name="opacity"/> (0-255) on top. <paramref name="shapeBox"/> is the
        /// filled shape's frame in gradient space; outside the mask's box nothing would be painted.
        /// </summary>
        public (string Name, int Id) GetGradientMaskState(CadGradientFillStyle gradient, int opacity, CadRectD shapeBox)
        {
            // The box leaves room around the shape. Shapes of one centred gradient share one box, and so one mask.
            var margin = Math.Max(Math.Max(shapeBox.Width, shapeBox.Height), 1.0);
            var box = shapeBox.Inflate(margin);
            var boxText = $"{F(box.MinX)} {F(box.MinY)} {F(box.MaxX)} {F(box.MaxY)}";
            if (!_gradientMasks.TryGetValue((gradient, opacity, boxText), out var state))
            {
                state = ($"GM{_gradientMasks.Count + 1}", Reserve());
                _gradientMasks[(gradient, opacity, boxText)] = state;
                var stateId = state.Id;
                var formId = Reserve();
                var alphaId = Reserve();
                var alphaShading = CreateShading(gradient, "/DeviceGray", static c => F(c.A / 255.0));
                _deferredObjects.Add(() =>
                {
                    WriteObject(stateId,
                        $"<< /Type /ExtGState /ca {F(opacity / 255.0)} /SMask << /Type /Mask /S /Luminosity /G {formId} 0 R >> >>");
                    WriteStream(formId,
                        $"/Type /XObject /Subtype /Form /BBox [{boxText}] /Group << /S /Transparency /CS /DeviceGray >> " +
                        $"/Resources << /Shading << /A {alphaId} 0 R >> >> ",
                        compress: false,
                        static stream => stream.Write("/A sh\n"u8));
                    WriteObject(alphaId, alphaShading);
                });
            }
            return state;
        }

        // Stops become one exponential interpolation per interval between them, stitched together; an interval of no
        // length (a hard edge) is left out.
        private static string CreateShading(CadGradientFillStyle gradient, string colorSpace, Func<CadColor, string> color)
        {
            var functions = new List<string>();
            var bounds = new List<double>();
            var stops = gradient.Stops;
            var lastBound = 0.0;
            for (var index = 0; index + 1 < stops.Count; index++)
            {
                var startRounded = Math.Round(stops[index].Offset, 4);
                var endRounded = Math.Round(stops[index + 1].Offset, 4);
                if (stops[index + 1].Offset <= stops[index].Offset || endRounded <= startRounded)
                    continue;
                if (functions.Count > 0)
                {
                    // ISO 32000-1 §7.10.4 requires strictly increasing /Bounds strictly inside (0, 1).
                    if (startRounded <= lastBound || startRounded >= 1.0)
                        continue;
                    bounds.Add(startRounded);
                    lastBound = startRounded;
                }
                functions.Add(
                    $"<< /FunctionType 2 /Domain [0 1] /C0 [{color(stops[index].Color)}] /C1 [{color(stops[index + 1].Color)}] /N 1 >>");
            }
            if (functions.Count == 0)
            {
                var firstColor = stops.Count > 0 ? stops[0].Color : CadColor.Black;
                var lastColor = stops.Count > 0 ? stops[^1].Color : firstColor;
                functions.Add($"<< /FunctionType 2 /Domain [0 1] /C0 [{color(firstColor)}] /C1 [{color(lastColor)}] /N 1 >>");
            }
            var function = functions.Count == 1
                ? functions[0]
                : $"<< /FunctionType 3 /Domain [0 1] /Functions [{string.Join(" ", functions)}] " +
                  $"/Bounds [{string.Join(" ", bounds.Select(F))}] /Encode [{string.Join(" ", functions.Select(static _ => "0 1"))}] >>";
            if (gradient.GradientKind == CadGradientKind.Radial)
            {
                var center = CadGradientFillLayout.RadialCenter;
                var radius = CadGradientFillLayout.RadialRadius;
                return $"<< /ShadingType 3 /ColorSpace {colorSpace} /Coords [{F(center.X)} {F(center.Y)} 0 {F(center.X)} {F(center.Y)} {F(radius)}] " +
                       $"/Function {function} /Extend [true true] >>";
            }

            var (start, end) = CadGradientFillLayout.GetLinearAxis(gradient);
            return $"<< /ShadingType 2 /ColorSpace {colorSpace} /Coords [{F(start.X)} {F(start.Y)} {F(end.X)} {F(end.Y)}] " +
                   $"/Function {function} /Extend [true true] >>";
        }

        public int FontId(PdfFont font)
        {
            if (!_fonts.TryGetValue(font, out var id))
            {
                id = Reserve();
                _fonts[font] = id;
            }
            return id;
        }

        /// <summary>
        /// The embedded font and glyphs that draw a grapheme cluster, shaped as a whole (its ligatures substituted) by the
        /// first fallback font that has all its characters; null when none has. An emoji presentation sequence is taken
        /// from a colour font first, as on screen, though an earlier font has its characters in black and white. With
        /// <paramref name="color"/>, a glyph that has colour layers is drawn as them.
        /// </summary>
        public PdfFallbackCluster? FindFallbackCluster(string cluster, bool emojiPresentation, bool color)
        {
            if (_fallbackClusters.TryGetValue((cluster, emojiPresentation, color), out var known))
                return known;
            _fallbackFiles ??= options.FallbackFontFiles ?? DefaultFallbackFontFiles(options.HanFont);
            PdfFallbackCluster? found = null;
            for (var pass = emojiPresentation ? 0 : 1; pass < 2 && found is null; pass++)
            {
                for (var i = 0; i < _fallbackFiles.Count && found is null; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (i == _fallbackFonts.Count)
                        _fallbackFonts.Add(PdfTrueTypeFont.TryOpen(_fallbackFiles[i]));
                    // The first pass tries the colour fonts, the second the others.
                    if (_fallbackFonts[i] is not { } font || emojiPresentation && font.HasColorTables != (pass == 0) ||
                        font.Shape(cluster) is not { } glyphs)
                    {
                        continue;
                    }
                    found = Embed(font, cluster, glyphs, color);
                }
            }
            _fallbackClusters[(cluster, emojiPresentation, color)] = found;
            return found;
        }

        // Gives each glyph of a shaped cluster its CID in the font's subset. The first glyph gives the whole cluster's text
        // back, once, so pieces set over each other cannot reorder it. A colour glyph is its layers stacked at one
        // position: each layer but the top one advances nothing, and only the top one gives the text.
        private PdfFallbackCluster? Embed(PdfTrueTypeFont font, string cluster, List<PdfShapedGlyph> glyphs, bool color)
        {
            if (glyphs.Count == 0)
                return new PdfFallbackCluster(-1, [], null);
            var index = _embeddedFonts.FindIndex(e => e.Font == font);
            if (index < 0)
            {
                index = _embeddedFonts.Count;
                _embeddedFonts.Add(new PdfEmbeddedFont(font, Reserve()));
            }
            var embedded = _embeddedFonts[index];
            var clusterText = ToUnicodeText(cluster);
            var result = new PdfClusterGlyph[glyphs.Count];
            var layered = false;
            for (var k = 0; k < glyphs.Count; k++)
            {
                var glyph = glyphs[k];
                var text = k == 0 ? clusterText : "";
                var advance = font.Advance(glyph.Glyph);
                var before = glyph.XPlacement * 1000.0 / font.UnitsPerEm;
                var after = (glyph.XAdvance - glyph.XPlacement) * 1000.0 / font.UnitsPerEm;
                if (color && font.GetColorLayers(glyph.Glyph) is { } layers)
                {
                    var cids = new PdfLayerCid[layers.Length];
                    for (var l = 0; l < layers.Length; l++)
                    {
                        var top = l == layers.Length - 1;
                        var cid = embedded.Cid(layers[l].Glyph, top ? text : "", top ? advance : 0);
                        if (cid < 0)
                            return null;
                        cids[l] = new PdfLayerCid(cid, layers[l].Color);
                    }
                    result[k] = new PdfClusterGlyph(cids[^1].Cid, cids, before, after);
                    layered = true;
                }
                else
                {
                    var cid = embedded.Cid(glyph.Glyph, text, advance);
                    if (cid < 0)
                        return null;
                    result[k] = new PdfClusterGlyph(cid, null, before, after);
                }
            }
            return new PdfFallbackCluster(index, result, layered || glyphs.Count > 1 ? clusterText : null);
        }

        // ToUnicode destination strings may be 512 bytes long: a longer text keeps its first 256 UTF-16 units, a surrogate
        // pair whole.
        private static string ToUnicodeText(string text)
        {
            const int MaximumUnits = 256;
            if (text.Length <= MaximumUnits)
                return text;
            return text[..(char.IsHighSurrogate(text[MaximumUnits - 1]) ? MaximumUnits - 1 : MaximumUnits)];
        }

        public int EmbeddedFontId(int index) => _embeddedFonts[index].Id;

        public static string EmbeddedFontResourceName(int index) => "E" + (index + 1).ToString(CultureInfo.InvariantCulture);

        public PdfPendingImage? FindSharedImage(CadImage image) => _sharedImages.GetValueOrDefault(image);

        public PdfPendingImage AddImage(CadImage? image, CadExportRaster? raster, bool hasAlpha)
        {
            if (image is not null)
            {
                if (_sharedImages.TryGetValue(image, out var existing))
                    return existing;
                var shared = new PdfPendingImage(Reserve(), hasAlpha ? Reserve() : null, image, null);
                _sharedImages[image] = shared;
                return shared;
            }
            var id = Reserve();
            int? maskId = hasAlpha ? Reserve() : null;
            return new PdfPendingImage(id, maskId, null, raster);
        }

        public static string FontResourceName(PdfFont font) => font switch
        {
            PdfFont.Helvetica => "F1",
            PdfFont.HelveticaBold => "F2",
            PdfFont.HelveticaOblique => "F3",
            PdfFont.HelveticaBoldOblique => "F4",
            PdfFont.Japanese => "C1",
            PdfFont.SimplifiedChinese => "C2",
            PdfFont.TraditionalChinese => "C3",
            _ => "C4"
        };

        private void WriteFonts()
        {
            int? toUnicodeId = null;
            foreach (var (font, id) in _fonts.OrderBy(static f => f.Value))
            {
                switch (font)
                {
                    case PdfFont.Helvetica:
                    case PdfFont.HelveticaBold:
                    case PdfFont.HelveticaOblique:
                    case PdfFont.HelveticaBoldOblique:
                        var baseFont = font switch
                        {
                            PdfFont.HelveticaBold => "Helvetica-Bold",
                            PdfFont.HelveticaOblique => "Helvetica-Oblique",
                            PdfFont.HelveticaBoldOblique => "Helvetica-BoldOblique",
                            _ => "Helvetica"
                        };
                        WriteObject(id, $"<< /Type /Font /Subtype /Type1 /BaseFont /{baseFont} /Encoding /WinAnsiEncoding >>");
                        break;
                    default:
                        toUnicodeId ??= WriteToUnicodeCMap();
                        WriteCjkFont(font, id, toUnicodeId.Value);
                        break;
                }
            }
            foreach (var embedded in _embeddedFonts)
                WriteEmbeddedFont(embedded);
        }

        // A TrueType subset drawn by CID (Identity-H), each CID mapped to its glyph by a CIDToGIDMap stream and given its
        // width; the ToUnicode map gives each CID back the text it stands for (a ligature's whole sequence), so copying
        // and searching find it. The colour layers under the top one have no text: the top one gives it.
        private void WriteEmbeddedFont(PdfEmbeddedFont embedded)
        {
            token.ThrowIfCancellationRequested();
            var font = embedded.Font;
            var cids = embedded.Cids;
            var glyphs = cids.Select(static c => c.Glyph).Distinct().Order().ToArray();
            var program = font.Subset(glyphs);
            string Units(int value) => F(Math.Round(value * 1000.0 / font.UnitsPerEm));
            var name = SubsetTag(glyphs) + "+" + font.PostScriptName;
            var widths = cids.Count > 1 ? $"1 [{string.Join(" ", cids.Skip(1).Select(c => Units(c.Advance)))}]" : "";
            var descendantId = Reserve();
            var descriptorId = Reserve();
            var programId = Reserve();
            var cidToGidId = Reserve();
            var toUnicodeId = Reserve();
            WriteObject(embedded.Id,
                $"<< /Type /Font /Subtype /Type0 /BaseFont /{name} /Encoding /Identity-H " +
                $"/DescendantFonts [{descendantId} 0 R] /ToUnicode {toUnicodeId} 0 R >>");
            WriteObject(descendantId,
                $"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{name} " +
                "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
                $"/FontDescriptor {descriptorId} 0 R /CIDToGIDMap {cidToGidId} 0 R /DW 1000 /W [{widths}] >>");
            WriteObject(descriptorId,
                $"<< /Type /FontDescriptor /FontName /{name} /Flags 4 " +
                $"/FontBBox [{Units(font.XMin)} {Units(font.YMin)} {Units(font.XMax)} {Units(font.YMax)}] /ItalicAngle 0 " +
                $"/Ascent {Units(font.Ascent)} /Descent {Units(font.Descent)} /CapHeight {Units(font.Ascent)} /StemV 80 " +
                $"/FontFile2 {programId} 0 R >>");
            WriteStream(programId, $"/Length1 {program.Length} ", options.CompressStreams, stream => stream.Write(program));
            var cidToGid = new byte[cids.Count * 2];
            for (var cid = 0; cid < cids.Count; cid++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(cidToGid.AsSpan(cid * 2), (ushort)cids[cid].Glyph);
            WriteStream(cidToGidId, "", options.CompressStreams, stream => stream.Write(cidToGid));

            var mapped = Enumerable.Range(0, cids.Count).Where(cid => cids[cid].Text.Length > 0).ToArray();
            var cmap = new StringBuilder(256 + mapped.Length * 24);
            cmap.Append("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n")
                .Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n")
                .Append("/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n")
                .Append("1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
            foreach (var chunk in mapped.Chunk(100))
            {
                cmap.Append(chunk.Length).Append(" beginbfchar\n");
                foreach (var cid in chunk)
                {
                    cmap.Append(CultureInfo.InvariantCulture, $"<{cid:X4}> <");
                    foreach (var unit in cids[cid].Text)
                        cmap.Append(CultureInfo.InvariantCulture, $"{(int)unit:X4}");
                    cmap.Append(">\n");
                }
                cmap.Append("endbfchar\n");
            }
            cmap.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
            var bytes = Encoding.ASCII.GetBytes(cmap.ToString());
            WriteStream(toUnicodeId, "", options.CompressStreams, stream => stream.Write(bytes));
        }

        // Six capitals naming the subset (ISO 32000-1 §9.6.4), from the glyphs it holds.
        private static string SubsetTag(IEnumerable<int> glyphs)
        {
            var hash = 2166136261u;
            foreach (var glyph in glyphs)
                hash = unchecked((hash ^ (uint)glyph) * 16777619u);
            Span<char> tag = stackalloc char[6];
            for (var i = 0; i < tag.Length; i++)
            {
                tag[i] = (char)('A' + hash % 26);
                hash /= 26;
            }
            return new string(tag);
        }

        // Non-embedded CID fonts with the predefined Unicode (UCS-2) CMaps every PDF reader with Asian font support
        // knows; the character codes are the UTF-16 code units themselves.
        private void WriteCjkFont(PdfFont font, int id, int toUnicodeId)
        {
            var (cidFont, cmap, ordering, supplement, bbox, widths) = font switch
            {
                PdfFont.Japanese => ("KozMinPro-Regular", "UniJIS-UCS2-H", "Japan1", 4, "[-195 -272 1110 1075]", " /W [231 632 500]"),
                PdfFont.SimplifiedChinese => ("STSong-Light", "UniGB-UCS2-H", "GB1", 4, "[-25 -254 1000 880]", ""),
                PdfFont.TraditionalChinese => ("MSung-Light", "UniCNS-UCS2-H", "CNS1", 0, "[-160 -259 1015 888]", ""),
                _ => ("HYSMyeongJo-Medium", "UniKS-UCS2-H", "Korea1", 1, "[-28 -148 1001 880]", "")
            };
            var descendantId = Reserve();
            var descriptorId = Reserve();
            WriteObject(id,
                $"<< /Type /Font /Subtype /Type0 /BaseFont /{cidFont}-{cmap} /Encoding /{cmap} " +
                $"/DescendantFonts [{descendantId} 0 R] /ToUnicode {toUnicodeId} 0 R >>");
            WriteObject(descendantId,
                $"<< /Type /Font /Subtype /CIDFontType0 /BaseFont /{cidFont} " +
                $"/CIDSystemInfo << /Registry (Adobe) /Ordering ({ordering}) /Supplement {supplement} >> " +
                $"/FontDescriptor {descriptorId} 0 R /DW 1000{widths} >>");
            WriteObject(descriptorId,
                $"<< /Type /FontDescriptor /FontName /{cidFont} /Flags 6 /FontBBox {bbox} /ItalicAngle 0 " +
                "/Ascent 880 /Descent -120 /CapHeight 700 /StemV 80 >>");
        }

        // The codes are UCS-2 values, so code = Unicode; one range per high byte (a range may only vary its last
        // byte), surrogate code units left out.
        private int WriteToUnicodeCMap()
        {
            var cmap = new StringBuilder(16 * 1024);
            cmap.Append("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n")
                .Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n")
                .Append("/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n")
                .Append("1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
            var ranges = Enumerable.Range(0, 256).Where(static high => high is < 0xD8 or > 0xDF).ToArray();
            for (var start = 0; start < ranges.Length; start += 100)
            {
                var count = Math.Min(100, ranges.Length - start);
                cmap.Append(count).Append(" beginbfrange\n");
                for (var i = start; i < start + count; i++)
                    cmap.Append(CultureInfo.InvariantCulture, $"<{ranges[i]:X2}00> <{ranges[i]:X2}FF> <{ranges[i]:X2}00>\n");
                cmap.Append("endbfrange\n");
            }
            cmap.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
            var id = Reserve();
            var bytes = Encoding.ASCII.GetBytes(cmap.ToString());
            WriteStream(id, "", options.CompressStreams, stream => stream.Write(bytes));
            return id;
        }

        private void WriteImage(PdfPendingImage pending)
        {
            token.ThrowIfCancellationRequested();
            int width;
            int height;
            if (pending.Image is { } image)
            {
                width = image.PixelWidth;
                height = image.PixelHeight;
            }
            else
            {
                width = pending.Raster!.PixelWidth;
                height = pending.Raster.PixelHeight;
            }

            var mask = pending.MaskId is { } maskId ? $" /SMask {maskId} 0 R" : "";
            WriteStream(pending.ObjectId,
                $"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8{mask} ",
                compress: true,
                stream => WriteSamples(stream, pending, alpha: false));
            if (pending.MaskId is { } id)
            {
                WriteStream(id,
                    $"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceGray /BitsPerComponent 8 ",
                    compress: true,
                    stream => WriteSamples(stream, pending, alpha: true));
            }
        }

        // PDF image rows run top to bottom. CadImage rows are stored bottom row first; OLE rasters top row first.
        private static void WriteSamples(Stream stream, PdfPendingImage pending, bool alpha)
        {
            ReadOnlySpan<byte> pixels;
            int width, height, stride;
            bool bottomUp;
            if (pending.Image is { } image)
            {
                pixels = image.PixelMemory.Span;
                (width, height, stride, bottomUp) = (image.PixelWidth, image.PixelHeight, image.Stride, true);
            }
            else
            {
                var raster = pending.Raster!;
                pixels = raster.Pixels;
                (width, height, stride, bottomUp) = (raster.PixelWidth, raster.PixelHeight, raster.Stride, false);
            }

            var unpremultiply = pending.Image is not null;
            var row = new byte[alpha ? width : width * 3];
            for (var y = 0; y < height; y++)
            {
                var source = pixels.Slice((bottomUp ? height - 1 - y : y) * stride, width * 4);
                if (alpha)
                {
                    for (var x = 0; x < width; x++)
                        row[x] = source[x * 4 + 3];
                }
                else if (unpremultiply)
                {
                    // CadImage stores premultiplied BGRA32, while PDF /DeviceRGB + /SMask expects straight RGB samples.
                    for (var x = 0; x < width; x++)
                    {
                        var a = source[x * 4 + 3];
                        if (a is > 0 and < 255)
                        {
                            row[x * 3] = (byte)Math.Min(255, (source[x * 4 + 2] * 255 + (a >> 1)) / a);
                            row[x * 3 + 1] = (byte)Math.Min(255, (source[x * 4 + 1] * 255 + (a >> 1)) / a);
                            row[x * 3 + 2] = (byte)Math.Min(255, (source[x * 4] * 255 + (a >> 1)) / a);
                        }
                        else if (a == 0)
                        {
                            row[x * 3] = 0;
                            row[x * 3 + 1] = 0;
                            row[x * 3 + 2] = 0;
                        }
                        else
                        {
                            row[x * 3] = source[x * 4 + 2];
                            row[x * 3 + 1] = source[x * 4 + 1];
                            row[x * 3 + 2] = source[x * 4];
                        }
                    }
                }
                else
                {
                    for (var x = 0; x < width; x++)
                    {
                        row[x * 3] = source[x * 4 + 2];
                        row[x * 3 + 1] = source[x * 4 + 1];
                        row[x * 3 + 2] = source[x * 4];
                    }
                }
                stream.Write(row);
            }
        }

        private int Reserve()
        {
            _offsets.Add(-1);
            return _offsets.Count - 1;
        }

        private void WriteObject(int id, string body)
        {
            _offsets[id] = _out.Position;
            WriteAscii($"{id} 0 obj\n");
            WriteAscii(body);
            WriteAscii("\nendobj\n");
        }

        /// <summary>
        /// Writes a stream object whose data goes straight to the output; its length, known only afterwards, is an
        /// indirect object written right after it.
        /// </summary>
        private void WriteStream(int id, string dictionary, bool compress, Action<Stream> writeData)
        {
            var lengthId = Reserve();
            _offsets[id] = _out.Position;
            WriteAscii($"{id} 0 obj\n<< {dictionary}/Length {lengthId} 0 R{(compress ? " /Filter /FlateDecode" : "")} >>\nstream\n");
            var start = _out.Position;
            if (compress)
            {
                using var zlib = new ZLibStream(_out, CompressionLevel.Fastest, leaveOpen: true);
                writeData(zlib);
            }
            else
            {
                writeData(_out);
            }
            var length = _out.Position - start;
            WriteAscii("\nendstream\nendobj\n");
            WriteObject(lengthId, length.ToString(CultureInfo.InvariantCulture));
        }

        private void WriteAscii(string text) => _out.Write(Encoding.Latin1.GetBytes(text));
    }

    /// <summary>Counts what is written so object offsets and stream lengths are exact.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Position;
        public override long Position { get; set; }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            Position += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            inner.WriteByte(value);
            Position++;
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Content-stream bytes built in one reused buffer and flushed to the (compressing) stream.</summary>
    private sealed class PdfContentWriter(Stream target)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _length;

        public void Op(ReadOnlySpan<byte> ascii)
        {
            if (ascii.Length > _buffer.Length - _length)
            {
                Flush();
                if (ascii.Length > _buffer.Length)
                {
                    target.Write(ascii);
                    return;
                }
            }
            ascii.CopyTo(_buffer.AsSpan(_length));
            _length += ascii.Length;
        }

        public void Byte(byte value)
        {
            if (_length == _buffer.Length)
                Flush();
            _buffer[_length++] = value;
        }

        /// <summary>A number followed by a space.</summary>
        public void Num(double value)
        {
            if (_buffer.Length - _length < CadExportGeometryHelper.NumberBufferLength + 1)
                Flush();
            _length += CadExportGeometryHelper.FormatNumber(value, _buffer.AsSpan(_length));
            _buffer[_length++] = (byte)' ';
        }

        public void Num(double value, int decimals)
        {
            if (_buffer.Length - _length < CadExportGeometryHelper.NumberBufferLength + 1)
                Flush();
            _length += CadExportGeometryHelper.FormatNumber(value, decimals, _buffer.AsSpan(_length));
            _buffer[_length++] = (byte)' ';
        }

        public void Int(int value)
        {
            if (_buffer.Length - _length < 16)
                Flush();
            value.TryFormat(_buffer.AsSpan(_length), out var written, default, CultureInfo.InvariantCulture);
            _length += written;
        }

        public void Flush()
        {
            if (_length == 0)
                return;
            target.Write(_buffer, 0, _length);
            _length = 0;
        }
    }

    private sealed class PdfPageContentBuilder(
        PdfFileWriter file,
        CadDocument document,
        PdfPage page,
        CadPdfExportOptions options,
        CadExportReport report,
        CancellationToken token)
    {
        private const double OleDotsPerInch = 200.0;
        private const int MaximumOlePixels = 4096;

        private readonly Dictionary<BlockId, CadEntity[]> _orderedBlocks = [];
        private readonly HashSet<BlockId> _activeBlocks = [];
        private readonly CadMatrixD _toPage = page.ToPage;
        private readonly double _scale = page.Scale;
        private PdfContentWriter _w = null!;
        private CadColor _paperColor = CadColor.White;
        private int _remainingHatchLines = Math.Max(0, options.MaximumHatchLines);
        private long _expandedBlockInstances;

        public List<PdfPendingImage> Images { get; } = [];
        public SortedSet<PdfFont> Fonts { get; } = [];
        public SortedSet<int> EmbeddedFonts { get; } = [];
        public SortedDictionary<string, int> ExtGStates { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, int> Shadings { get; } = new(StringComparer.Ordinal);

        public void Build(Stream target)
        {
            _w = new PdfContentWriter(target);
            _paperColor = page.Layout?.PaperColor ?? document.ViewSettings.BackgroundColor;
            if (options.IncludeBackground)
            {
                _w.Op("q "u8);
                AppendFillColor(_paperColor);
                AppendAlphaState(_paperColor.A / 255.0, 1.0);
                _w.Op("0 0 "u8);
                _w.Num(page.WidthUnits);
                _w.Num(page.HeightUnits);
                _w.Op("re f Q\n"u8);
            }

            if (page.Layout is { } layout)
                EmitLayout(layout);
            else
                EmitBlock(options.OwnerBlockId, CadMatrixD.Identity, null, 0);
            _w.Flush();
        }

        private void EmitLayout(CadLayout layout)
        {
            foreach (var vp in layout.Viewports)
            {
                token.ThrowIfCancellationRequested();
                if (!vp.IsVisible)
                    continue;
                _w.Op("q "u8);
                AppendRect(vp.Bounds);
                _w.Op(" W n\n"u8);
                EmitBlock(BlockId.ModelSpace, CadExportGeometryHelper.CreateLayoutViewportTransform(vp), null, 0);
                _w.Op("Q\n"u8);

                // Viewport frame
                _w.Op("q 0.4 0.4 0.4 RG "u8);
                _w.Num(0.2 * _scale);
                _w.Op("w "u8);
                AppendRect(vp.Bounds);
                _w.Op(" S Q\n"u8);
            }

            EmitBlock(layout.PaperSpaceBlockId, CadMatrixD.Identity, null, 0);
        }

        private void EmitBlock(BlockId blockId, CadMatrixD transform, CadExportBlockStyle? blockStyle, int depth)
        {
            if (!_activeBlocks.Add(blockId))
                return;
            try
            {
                if (!_orderedBlocks.TryGetValue(blockId, out var entities))
                {
                    entities = CadExportGeometryHelper.OrderEntities(document, blockId);
                    _orderedBlocks[blockId] = entities;
                }
                foreach (var entity in entities)
                {
                    token.ThrowIfCancellationRequested();
                    EmitEntity(entity, transform, blockStyle, depth);
                }
            }
            finally
            {
                _activeBlocks.Remove(blockId);
            }
        }

        private void EmitEntity(CadEntity entity, CadMatrixD transform, CadExportBlockStyle? blockStyle, int depth)
        {
            if (entity is CadBlockReference blockRef)
            {
                if (depth >= CadExportGeometryHelper.MaxBlockDepth ||
                    !CadExportGeometryHelper.TryResolveBlockStyle(document, blockRef, blockStyle, out var referenceStyle) ||
                    !document.TryGetBlock(blockRef.DefinitionBlockId, out var def) || def is null)
                {
                    return;
                }
                if (_expandedBlockInstances >= Math.Max(0L, options.MaximumExpandedBlockInstances))
                {
                    report.Add(CadExportReport.BlockExpansionLimitKey);
                    return;
                }
                _expandedBlockInstances++;
                EmitBlock(def.Id, CadBlockTransform.Create(def, blockRef) * transform, referenceStyle, depth + 1);
                return;
            }

            if (!CadExportGeometryHelper.TryResolveAppearance(document, entity, blockStyle, transform, out var app))
                return;

            switch (entity)
            {
                case CadLine line:
                    _w.Op("q "u8);
                    AppendStrokeState(app, app.StrokeColor);
                    AppendMoveTo(transform.TransformPoint(line.Start));
                    AppendLineTo(transform.TransformPoint(line.End));
                    _w.Op("S Q\n"u8);
                    break;
                case CadText text:
                    EmitText(text, transform, app);
                    break;
                case CadShapeText shapeText:
                    var shapeColor = app.StrokeColor;
                    if (shapeText.IsInverted)
                    {
                        EmitFilledRect(shapeText.InvertedBackgroundBounds, transform, shapeColor);
                        shapeColor = _paperColor;
                    }
                    EmitStrokeSegments(shapeText.CreateStrokeSegments(), transform, app, shapeColor);
                    break;
                case CadDimension dim:
                    EmitStrokeSegments(dim.Strokes, transform, app, app.StrokeColor);
                    break;
                case CadImage image:
                    EmitImage(image, transform, app);
                    break;
                case CadOleObject ole:
                    EmitOle(ole, transform, app);
                    break;
                default:
                    EmitShape(entity, transform, app);
                    break;
            }
        }

        private void EmitShape(CadEntity entity, CadMatrixD transform, CadExportAppearance app)
        {
            if (!IsDrawableShape(entity, out var closed))
                return;
            var evenOdd = entity is CadRegion;

            if (closed && app.HatchFill is { } hatch &&
                document.TryGetHatchPattern(hatch.PatternId, out var pattern) && pattern is not null)
            {
                EmitHatch(entity, hatch, pattern, transform, evenOdd);
            }

            CadColor? fillColor = null;
            if (closed)
            {
                if (app.SolidFillColor is { } solid)
                    fillColor = solid;
                else if (app.GradientFill is { Stops.Count: > 0 } gradient)
                    EmitGradientFill(entity, gradient, transform, app.Opacity, evenOdd);
            }

            _w.Op("q "u8);
            AppendStrokeState(app, app.StrokeColor, fillColor);
            AppendEntityPath(entity, transform);
            if (fillColor is not null)
                _w.Op(evenOdd ? "B* Q\n"u8 : "B Q\n"u8);
            else
                _w.Op("S Q\n"u8);
        }

        private static bool IsDrawableShape(CadEntity entity, out bool closed)
        {
            closed = false;
            switch (entity)
            {
                case CadCircle or CadEllipse or CadRectangle:
                    closed = true;
                    return true;
                case CadArc or CadEllipseArc:
                    return true;
                case CadPolyline poly:
                    closed = poly.Closed;
                    return poly.Points.Count >= 2;
                case CadCompositePath path:
                    closed = path.Closed;
                    return CadPlanarCurves.Get(path).Count > 0;
                case CadRegion region:
                    closed = true;
                    return region.Contours.Count > 0;
                case CadSpline spline:
                    closed = spline.Closed;
                    return spline.GetBezierSegments().Count > 0;
                default:
                    return false;
            }
        }

        private void AppendEntityPath(CadEntity entity, CadMatrixD transform)
        {
            switch (entity)
            {
                case CadCircle circle:
                    AppendPrimitives([CadPlanarPrimitive.Arc(circle.Center, circle.Radius, 0, Math.PI * 2)], true, transform);
                    break;
                case CadArc arc:
                    AppendPrimitives([CadPlanarPrimitive.Arc(arc.Center, arc.Radius, arc.StartAngleRadians, arc.SweepAngleRadians)], false, transform);
                    break;
                case CadEllipse ellipse:
                    AppendPrimitives([CadPlanarPrimitive.EllipseArc(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY, ellipse.RotationRadians, 0, Math.PI * 2)], true, transform);
                    break;
                case CadEllipseArc eArc:
                    AppendPrimitives([CadPlanarPrimitive.EllipseArc(eArc.Center, eArc.RadiusX, eArc.RadiusY, eArc.RotationRadians, eArc.StartAngleRadians, eArc.SweepAngleRadians)], false, transform);
                    break;
                case CadRectangle rect:
                    AppendPrimitives(CadPlanarCurves.GetExplodablePrimitives(rect), true, transform);
                    break;
                case CadPolyline poly:
                    for (var i = 0; i < poly.Points.Count; i++)
                    {
                        var pt = transform.TransformPoint(poly.Points[i]);
                        if (i == 0)
                            AppendMoveTo(pt);
                        else
                            AppendLineTo(pt);
                    }
                    if (poly.Closed)
                        _w.Op("h "u8);
                    break;
                case CadCompositePath path:
                    AppendPrimitives(CadPlanarCurves.Get(path), path.Closed, transform);
                    break;
                case CadRegion region:
                    foreach (var contour in region.Contours)
                        AppendPrimitives(contour.Edges, closed: true, transform);
                    break;
                case CadSpline spline:
                    var beziers = spline.GetBezierSegments();
                    AppendMoveTo(transform.TransformPoint(beziers[0].Start));
                    foreach (var seg in beziers)
                        AppendCurveTo(transform.TransformPoint(seg.Control1), transform.TransformPoint(seg.Control2), transform.TransformPoint(seg.End));
                    if (spline.Closed)
                        _w.Op("h "u8);
                    break;
            }
        }

        private void AppendPrimitives(IReadOnlyList<CadPlanarPrimitive> primitives, bool closed, CadMatrixD transform)
        {
            var first = true;
            foreach (var prim in primitives)
            {
                if (prim.IsLine)
                {
                    if (first)
                        AppendMoveTo(transform.TransformPoint(prim.Start));
                    first = false;
                    AppendLineTo(transform.TransformPoint(prim.End));
                    continue;
                }
                foreach (var c in CadExportGeometryHelper.ApproximatePrimitiveAsCubics(prim, transform))
                {
                    if (first)
                        AppendMoveTo(c.P0);
                    first = false;
                    AppendCurveTo(c.P1, c.P2, c.P3);
                }
            }
            if (closed && !first)
                _w.Op("h "u8);
        }

        private void EmitHatch(CadEntity entity, CadHatchFillStyle hatch, CadHatchPatternDefinition pattern, CadMatrixD transform, bool evenOdd)
        {
            if (_remainingHatchLines <= 0)
            {
                report.Add(CadExportReport.FillOmittedKey);
                return;
            }
            // In the entity's frame, as the screen and print lay it out: a rotated rectangle's or ellipse's pattern
            // turns with it and is anchored at its own top-left corner.
            // Built as it would be with the whole budget left: a fill that no longer fits is left out and reported,
            // not drawn with fewer lines, which looked like another pattern and depended on the draw order.
            var families = CadExportGeometryHelper.BuildHatchFamilies(
                CadGradientFillLayout.GetFrameBounds(entity), pattern, hatch, CadExportGeometryHelper.MaximumLinesPerHatchFamily);
            if (families.Count == 0)
                return;
            var totalSegments = 0;
            foreach (var family in families)
                totalSegments += family.Segments.Count;
            if (totalSegments > _remainingHatchLines)
            {
                report.Add(CadExportReport.FillOmittedKey);
                return;
            }
            _remainingHatchLines -= totalSegments;
            var frameTransform = CadGradientFillLayout.GetFrameToOwner(entity) * transform;
            _w.Op("q "u8);
            AppendEntityPath(entity, transform);
            _w.Op(evenOdd ? "W* n "u8 : "W n "u8);
            AppendStrokeColor(hatch.ForegroundColor);
            AppendAlphaState(1.0, hatch.ForegroundColor.A / 255.0);
            _w.Num(CadExportGeometryHelper.HatchStrokeWidthMm * _scale);
            _w.Op("w 0 J\n"u8);
            foreach (var family in families)
            {
                token.ThrowIfCancellationRequested();
                if (family.Dashes.Length > 0)
                {
                    var v = frameTransform.TransformVector(family.Direction);
                    var scaleAlong = Math.Sqrt(v.X * v.X + v.Y * v.Y) * _scale;
                    var dashes = CadExportGeometryHelper.ScaleHatchDashes(
                        family.Dashes, scaleAlong, CadExportGeometryHelper.HatchStrokeWidthMm * _scale);
                    AppendDash(dashes, family.Phase * scaleAlong);
                }
                else
                {
                    _w.Op("[] 0 d "u8);
                }
                foreach (var (s, e) in family.Segments)
                {
                    AppendMoveTo(frameTransform.TransformPoint(s));
                    AppendLineTo(frameTransform.TransformPoint(e));
                }
                _w.Op("S\n"u8);
            }
            _w.Op("Q\n"u8);
        }

        // An axial or radial shading laid out in the gradient space of CadGradientFillLayout and placed, scale and
        // centre offset included, as the screen and SVG place it; /Extend continues the end colours as they do. It is
        // painted through the entity's path. The first colour alone stood in for every gradient. The placement matrix
        // keeps seven significant digits however small the gradient is on the page (CadExportGeometryHelper
        // .MatrixDecimals); CadGradientFillLayout keeps its scale and offset within single precision.
        private void EmitGradientFill(
            CadEntity entity, CadGradientFillStyle gradient, CadMatrixD transform, double opacity, bool evenOdd)
        {
            var frame = CadGradientFillLayout.GetFrameBounds(entity);
            var gradientToFrame = CadGradientFillLayout.GetGradientToFrame(frame, gradient);
            var gradientToPage = gradientToFrame * CadGradientFillLayout.GetFrameToOwner(entity) * transform * _toPage;
            if (!CadExportGeometryHelper.IsFiniteAndInvertible(gradientToPage) || !gradientToFrame.TryInvert(out var frameToGradient))
                return;
            var (shadingName, shadingId) = file.GetGradientShading(gradient);
            Shadings[shadingName] = shadingId;

            _w.Op("q "u8);
            AppendEntityPath(entity, transform);
            _w.Op(evenOdd ? "W* n "u8 : "W n "u8);
            var decimals = CadExportGeometryHelper.MatrixDecimals(gradientToPage);
            _w.Num(gradientToPage.M11, decimals);
            _w.Num(gradientToPage.M12, decimals);
            _w.Num(gradientToPage.M21, decimals);
            _w.Num(gradientToPage.M22, decimals);
            _w.Num(gradientToPage.OffsetX, decimals);
            _w.Num(gradientToPage.OffsetY, decimals);
            _w.Op("cm "u8);
            var alpha = gradient.Stops[0].Color.A;
            if (gradient.Stops.All(stop => stop.Color.A == alpha))
            {
                AppendAlphaState(alpha / 255.0 * opacity, 1.0);
            }
            else
            {
                // Stops of different opacity: a luminosity soft mask of their alphas, set in this gradient space so
                // the mask lies where the colours do, over a box that holds the whole shape.
                var (maskName, maskId) = file.GetGradientMaskState(
                    gradient, Math.Clamp((int)Math.Round(opacity * 255), 0, 255), frame.Transform(frameToGradient));
                ExtGStates[maskName] = maskId;
                _w.Byte((byte)'/');
                _w.Op(Encoding.ASCII.GetBytes(maskName));
                _w.Op(" gs "u8);
            }
            _w.Byte((byte)'/');
            _w.Op(Encoding.ASCII.GetBytes(shadingName));
            _w.Op(" sh Q\n"u8);
        }

        private void EmitText(CadText text, CadMatrixD transform, CadExportAppearance app)
        {
            var color = app.StrokeColor;
            if (text.IsInverted)
            {
                EmitFilledRect(text.InvertedBackgroundBounds, CadExportGeometryHelper.InvertedTextBackgroundToOwner(text) * transform, color);
                color = _paperColor;
            }
            if (string.IsNullOrEmpty(text.Text))
                return;

            var layout = CadExportGeometryHelper.LayoutText(document, text);
            var latin = layout switch
            {
                { IsBold: true, IsItalic: true } => PdfFont.HelveticaBoldOblique,
                { IsBold: true } => PdfFont.HelveticaBold,
                { IsItalic: true } => PdfFont.HelveticaOblique,
                _ => PdfFont.Helvetica
            };
            var han = ResolveHanFont(text.Text, options.HanFont);

            _textColor = color;
            _opacity = app.Opacity;
            _textAlpha = _fillAlpha = AlphaByte(color.A / 255.0 * app.Opacity);
            _w.Op("q "u8);
            AppendFillColor(color);
            AppendAlphaState(color.A / 255.0 * app.Opacity, 1.0);
            _w.Op("BT\n"u8);
            foreach (var line in layout.Lines)
            {
                if (line.Text.Length == 0)
                    continue;
                AppendMatrix(line.GlyphToOwner * transform * _toPage);
                _w.Op("Tm "u8);
                EmitTextRuns(line.Text, layout.FontSize, latin, han);
                _w.Byte((byte)'\n');
            }
            _w.Op("ET Q\n"u8);
        }

        // The font of a run: a PdfFont, or EmbeddedFont plus the index of an embedded fallback font.
        private const int EmbeddedFont = 0x100;

        // The text being drawn, and the run being written: its font (-1 before the first) and whether its string is open.
        private CadColor _textColor;
        private double _opacity;
        private int _textAlpha;
        private int _fillAlpha;
        private double _runFontSize;
        private int _runFont;
        private bool _runOpen;

        private void EmitTextRuns(string text, double fontSize, PdfFont latin, PdfFont han)
        {
            _runFontSize = fontSize;
            _runFont = -1;
            _runOpen = false;
            for (var i = 0; i < text.Length;)
            {
                var length = StringInfo.GetNextTextElementLength(text.AsSpan(i));
                var cluster = text.AsSpan(i, length);
                // A ZWJ sequence, flag, skin tone or keycap is drawn from one font as the glyph it has for the whole
                // sequence; a cluster no font has whole is drawn character by character.
                if (CadTextCharacters.IsFallbackCluster(cluster, out var emojiPresentation, out var color) &&
                    file.FindFallbackCluster(cluster.ToString(), emojiPresentation, color) is { } found)
                {
                    EmitFallbackCluster(found);
                }
                else
                {
                    EmitCharacters(cluster, latin, han, color);
                }
                i += length;
            }
            CloseRun(" Tj"u8);
        }

        private void EmitCharacters(ReadOnlySpan<char> text, PdfFont latin, PdfFont han, bool color)
        {
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\t')
                    c = ' ';
                // Default-ignorable characters (joiners, variation selectors, the soft hyphen, bidi controls) draw
                // nothing and advance nothing, as on screen; the CJK fonts drew a box or a full-width gap for them.
                if (c < 0x20 || CadTextCharacters.IsDefaultIgnorable(c))
                    continue;
                if (char.IsSurrogate(c))
                {
                    // A pair is one character beyond the BMP, which the UCS-2 CMaps cannot reach: it is drawn by glyph
                    // from a system font that has it, and is '?' only when none has (or the surrogate is unpaired).
                    if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        var codePoint = char.ConvertToUtf32(c, text[++i]);
                        // Tags, the ideographic variation selectors and the other default-ignorable characters beyond
                        // the BMP: nothing is drawn for them, rather than a '?' after the character they qualify.
                        if (CadTextCharacters.IsDefaultIgnorable(codePoint))
                            continue;
                        if (file.FindFallbackCluster(char.ConvertFromUtf32(codePoint), emojiPresentation: false, color) is { } found)
                        {
                            EmitFallbackCluster(found);
                            continue;
                        }
                    }
                    EmitCode((int)latin, '?');
                }
                else if (TryEncodeWinAnsi(c, out var latinCode))
                {
                    EmitCode((int)latin, latinCode);
                }
                else
                {
                    EmitCode((int)ResolveCjkFont(c, han), c);
                }
            }
        }

        // The marked content around a cluster drawn as several glyphs or as colour layers gives readers its text once,
        // whatever its glyphs say.
        private void EmitFallbackCluster(PdfFallbackCluster cluster)
        {
            var font = EmbeddedFont + cluster.Font;
            if (cluster.ActualText is { } text)
            {
                SelectFont(font);
                CloseRun(" Tj "u8);
                _w.Op("/Span << /ActualText <FEFF"u8);
                foreach (var unit in text)
                    AppendHex(unit);
                _w.Op(">>> BDC "u8);
            }
            var move = 0.0;
            var fill = _textColor;
            foreach (var glyph in cluster.Glyphs)
            {
                MovePen(font, move + glyph.MoveBefore);
                move = glyph.MoveAfter;
                if (glyph.Layers is not { } layers)
                {
                    // In the text's colour, after a colour glyph's layers too.
                    if (fill != _textColor)
                        AppendFillColor(fill = _textColor);
                    SetFillAlpha(_textAlpha);
                    EmitCode(font, glyph.Cid);
                    continue;
                }
                // A colour glyph: its layers bottom first, each in its palette colour (the text's for the foreground) at
                // one position, since every layer but the top one advances nothing; each in a run of its own, as colours
                // cannot change inside one.
                SelectFont(font);
                CloseRun(" Tj "u8);
                foreach (var layer in layers)
                {
                    var color = layer.Color ?? _textColor;
                    if (color != fill)
                        AppendFillColor(fill = color);
                    SetFillAlpha(layer.Color is { } c ? AlphaByte(c.A / 255.0 * _opacity) : _textAlpha);
                    _w.Byte((byte)'<');
                    AppendHex(layer.Cid);
                    _w.Op("> Tj "u8);
                }
            }
            MovePen(font, move);
            if (fill != _textColor)
                AppendFillColor(_textColor);
            SetFillAlpha(_textAlpha);
            if (cluster.ActualText is not null)
            {
                CloseRun(" Tj "u8);
                _w.Op("EMC "u8);
            }
        }

        // Moves the pen along the line by a number of thousandths of an em, as a GPOS placement does: a TJ adjustment,
        // which counts the other way.
        private void MovePen(int font, double thousandths)
        {
            if (thousandths == 0)
                return;
            SelectFont(font);
            CloseRun(" Tj "u8);
            _w.Byte((byte)'[');
            _w.Num(-thousandths);
            _w.Op("] TJ "u8);
        }

        // A WinAnsi byte for Helvetica, a UCS-2 code for the CJK fonts, a CID for an embedded one.
        private void EmitCode(int font, int code)
        {
            SelectFont(font);
            if (!_runOpen)
            {
                _w.Byte(IsLatin(font) ? (byte)'(' : (byte)'<');
                _runOpen = true;
            }
            if (IsLatin(font))
            {
                if (code is '(' or ')' or '\\')
                    _w.Byte((byte)'\\');
                _w.Byte((byte)code);
            }
            else
            {
                AppendHex(code);
            }
        }

        private void SelectFont(int font)
        {
            if (_runFont == font)
                return;
            CloseRun(" Tj "u8);
            _w.Byte((byte)'/');
            if (font >= EmbeddedFont)
            {
                EmbeddedFonts.Add(font - EmbeddedFont);
                _w.Op(Encoding.ASCII.GetBytes(PdfFileWriter.EmbeddedFontResourceName(font - EmbeddedFont)));
            }
            else
            {
                Fonts.Add((PdfFont)font);
                file.FontId((PdfFont)font);
                _w.Op(FontResourceBytes[font]);
            }
            _w.Byte((byte)' ');
            _w.Num(_runFontSize);
            _w.Op("Tf "u8);
            _runFont = font;
        }

        private void CloseRun(ReadOnlySpan<byte> show)
        {
            if (!_runOpen)
                return;
            _w.Byte(IsLatin(_runFont) ? (byte)')' : (byte)'>');
            _w.Op(show);
            _runOpen = false;
        }

        private void AppendHex(int code)
        {
            Span<byte> hex = stackalloc byte[4];
            code.TryFormat(hex, out _, "X4", CultureInfo.InvariantCulture);
            _w.Op(hex);
        }

        // Fill opacity inside a text object, where q and Q are not allowed: set only when it changes.
        private void SetFillAlpha(int alpha)
        {
            if (alpha == _fillAlpha)
                return;
            var (name, id) = file.GetExtGState(alpha, 255);
            ExtGStates[name] = id;
            _w.Byte((byte)'/');
            _w.Op(Encoding.ASCII.GetBytes(name));
            _w.Op(" gs "u8);
            _fillAlpha = alpha;
        }

        private static int AlphaByte(double alpha) => Math.Clamp((int)Math.Round(alpha * 255), 0, 255);

        private static readonly byte[][] FontResourceBytes =
            Enum.GetValues<PdfFont>().Select(static font => Encoding.ASCII.GetBytes(PdfFileWriter.FontResourceName(font))).ToArray();

        private static bool IsLatin(int font) => font <= (int)PdfFont.HelveticaBoldOblique;

        /// <summary>Kana mark a text as Japanese and hangul as Korean; otherwise the option decides.</summary>
        private static PdfFont ResolveHanFont(string text, CadPdfHanFont preference)
        {
            var hasHangul = false;
            foreach (var c in text)
            {
                if (IsKana(c))
                    return PdfFont.Japanese;
                hasHangul |= IsHangul(c);
            }
            if (hasHangul)
                return PdfFont.Korean;
            return preference switch
            {
                CadPdfHanFont.SimplifiedChinese => PdfFont.SimplifiedChinese,
                CadPdfHanFont.TraditionalChinese => PdfFont.TraditionalChinese,
                CadPdfHanFont.Korean => PdfFont.Korean,
                _ => PdfFont.Japanese
            };
        }

        // Every character Helvetica cannot show goes to a CJK font: besides Han, kana and hangul they cover Greek,
        // Cyrillic, arrows, circled numbers and most symbols CAD text uses.
        private static PdfFont ResolveCjkFont(char c, PdfFont han) =>
            IsKana(c) ? PdfFont.Japanese : IsHangul(c) ? PdfFont.Korean : han;

        private static bool IsKana(char c) => c is >= (char)0x3040 and <= (char)0x30FF or >= (char)0x31F0 and <= (char)0x31FF or >= (char)0xFF66 and <= (char)0xFF9F;

        private static bool IsHangul(char c) => c is >= (char)0xAC00 and <= (char)0xD7AF or >= (char)0x1100 and <= (char)0x11FF or >= (char)0x3130 and <= (char)0x318F;

        /// <summary>The WinAnsiEncoding byte of <paramref name="c"/>, if Helvetica has it.</summary>
        internal static bool TryEncodeWinAnsi(char c, out byte code)
        {
            if (c is >= ' ' and <= '~' || c >= (char)0xA0 && c <= (char)0xFF)
            {
                code = (byte)c;
                return true;
            }
            code = c switch
            {
                (char)0x20AC => 0x80,
                (char)0x201A => 0x82,
                (char)0x0192 => 0x83,
                (char)0x201E => 0x84,
                (char)0x2026 => 0x85,
                (char)0x2020 => 0x86,
                (char)0x2021 => 0x87,
                (char)0x02C6 => 0x88,
                (char)0x2030 => 0x89,
                (char)0x0160 => 0x8A,
                (char)0x2039 => 0x8B,
                (char)0x0152 => 0x8C,
                (char)0x017D => 0x8E,
                (char)0x2018 => 0x91,
                (char)0x2019 => 0x92,
                (char)0x201C => 0x93,
                (char)0x201D => 0x94,
                (char)0x2022 => 0x95,
                (char)0x2013 => 0x96,
                (char)0x2014 => 0x97,
                (char)0x02DC => 0x98,
                (char)0x2122 => 0x99,
                (char)0x0161 => 0x9A,
                (char)0x203A => 0x9B,
                (char)0x0153 => 0x9C,
                (char)0x017E => 0x9E,
                (char)0x0178 => 0x9F,
                // The diameter sign: no standard or CJK font has it reliably, and CAD fonts draw it as O-slash
                // (AutoCAD's %%c).
                (char)0x2300 => 0xD8,
                _ => 0
            };
            return code != 0;
        }

        private void EmitImage(CadImage image, CadMatrixD transform, CadExportAppearance app)
        {
            // An image drawn again (a block inserted many times) is already known: its pixels are scanned once.
            var pending = file.FindSharedImage(image) ??
                file.AddImage(image, null, HasTransparency(image.PixelMemory.Span, image.PixelWidth, image.PixelHeight, image.Stride));
            Images.Add(pending);
            EmitXObject(pending.ObjectId, CadExportGeometryHelper.ImageUnitSquareToOwner(image.FrameBounds, image.RotationRadians) * transform, app.Opacity);
        }

        private void EmitOle(CadOleObject ole, CadMatrixD transform, CadExportAppearance app)
        {
            var unitToOwner = CadExportGeometryHelper.ImageUnitSquareToOwner(ole.Bounds, 0);
            if (RasterizeOle(ole, unitToOwner * transform) is { } raster)
            {
                var pending = file.AddImage(null, raster, HasTransparency(raster.Pixels, raster.PixelWidth, raster.PixelHeight, raster.Stride));
                Images.Add(pending);
                EmitXObject(pending.ObjectId, unitToOwner * transform, app.Opacity);
                return;
            }

            // Without its content the frame keeps the object's place, and the report says what was replaced.
            report.Add(CadExportReport.OleObjectKey);
            _w.Op("q "u8);
            AppendStrokeState(app, app.StrokeColor);
            AppendRectPath(ole.Bounds, transform);
            _w.Op("S Q\n"u8);
        }

        private CadExportRaster? RasterizeOle(CadOleObject ole, CadMatrixD unitToOutput)
        {
            if (options.OleRasterizer is not { } rasterize)
                return null;
            var x = unitToOutput.TransformVector(new CadVectorD(1, 0));
            var y = unitToOutput.TransformVector(new CadVectorD(0, 1));
            CadExportRaster? raster;
            try
            {
                raster = rasterize(ole, OlePixels(Math.Sqrt(x.X * x.X + x.Y * x.Y)), OlePixels(Math.Sqrt(y.X * y.X + y.Y * y.Y)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return null;
            }
            return raster is { IsValid: true } ? raster : null;
        }

        private static int OlePixels(double lengthMm)
        {
            var pixels = lengthMm / 25.4 * OleDotsPerInch;
            return double.IsFinite(pixels) ? (int)Math.Clamp(Math.Ceiling(pixels), 1, MaximumOlePixels) : 1;
        }

        private static bool HasTransparency(ReadOnlySpan<byte> pixels, int width, int height, int stride)
        {
            for (var y = 0; y < height; y++)
            {
                var row = pixels.Slice(y * stride, width * 4);
                for (var x = 3; x < row.Length; x += 4)
                {
                    if (row[x] != 255)
                        return true;
                }
            }
            return false;
        }

        private void EmitXObject(int objectId, CadMatrixD unitSquareDownToOwner, double opacity)
        {
            // PDF image space has v up with the first row at the top; the helper's unit square has v down.
            var imageToPage = new CadMatrixD(1, 0, 0, -1, 0, 1) * unitSquareDownToOwner * _toPage;
            _w.Op("q "u8);
            AppendAlphaState(opacity, opacity);
            AppendMatrix(imageToPage);
            _w.Op("cm /Im"u8);
            _w.Int(objectId);
            _w.Op(" Do Q\n"u8);
        }

        private void EmitFilledRect(CadRectD bounds, CadMatrixD transform, CadColor color)
        {
            if (bounds.IsEmpty)
                return;
            _w.Op("q "u8);
            AppendFillColor(color);
            AppendAlphaState(color.A / 255.0, 1.0);
            AppendRectPath(bounds, transform);
            _w.Op("f Q\n"u8);
        }

        private void AppendRectPath(CadRectD bounds, CadMatrixD transform)
        {
            AppendMoveTo(transform.TransformPoint(new CadPointD(bounds.MinX, bounds.MinY)));
            AppendLineTo(transform.TransformPoint(new CadPointD(bounds.MaxX, bounds.MinY)));
            AppendLineTo(transform.TransformPoint(new CadPointD(bounds.MaxX, bounds.MaxY)));
            AppendLineTo(transform.TransformPoint(new CadPointD(bounds.MinX, bounds.MaxY)));
            _w.Op("h "u8);
        }

        private void EmitStrokeSegments(
            IReadOnlyList<CadStrokeTextSegment> segments,
            CadMatrixD transform,
            CadExportAppearance app,
            CadColor color)
        {
            if (segments.Count == 0)
                return;
            _w.Op("q "u8);
            AppendStrokeState(app, color);
            foreach (var seg in segments)
            {
                AppendMoveTo(transform.TransformPoint(seg.Start));
                AppendLineTo(transform.TransformPoint(seg.End));
            }
            _w.Op("S Q\n"u8);
        }

        private void AppendStrokeState(CadExportAppearance app, CadColor strokeColor, CadColor? fillColor = null)
        {
            AppendStrokeColor(strokeColor);
            if (fillColor is { } fc)
                AppendFillColor(fc);
            var strokeAlpha = strokeColor.A / 255.0 * app.Opacity;
            var fillAlpha = fillColor is { } f ? f.A / 255.0 * app.Opacity : 1.0;
            AppendAlphaState(fillAlpha, strokeAlpha);

            _w.Num(app.StrokeWidthMm * _scale);
            _w.Op("w "u8);
            _w.Op(app.StrokeCap switch
            {
                CadStrokeCap.Round => "1 J "u8,
                CadStrokeCap.Square => "2 J "u8,
                _ => "0 J "u8
            });
            _w.Op(app.StrokeJoin switch
            {
                CadStrokeLineJoin.Round => "1 j "u8,
                CadStrokeLineJoin.Bevel => "2 j "u8,
                _ => "0 j "u8
            });
            if (app.DashPatternMm.Length > 0)
            {
                var dashes = new double[app.DashPatternMm.Length];
                for (var i = 0; i < dashes.Length; i++)
                    dashes[i] = app.DashPatternMm[i] * _scale;
                AppendDash(dashes, 0);
            }
        }

        private void AppendDash(double[] dashes, double phase)
        {
            var maxDash = 0.0;
            foreach (var dash in dashes)
            {
                if (double.IsFinite(dash) && dash > maxDash)
                    maxDash = dash;
            }
            // ISO 32000-1 §8.4.3.6 forbids an all-zero dash array; fall back to solid when no positive dash exists.
            if (!(maxDash > 0))
            {
                _w.Op("[] 0 d "u8);
                return;
            }
            var decimals = maxDash < 0.001
                ? Math.Clamp(4 - (int)Math.Floor(Math.Log10(maxDash)), 4, CadExportGeometryHelper.MaximumDecimals)
                : 4;
            if (maxDash < 0.5 * Math.Pow(10.0, -decimals))
            {
                _w.Op("[] 0 d "u8);
                return;
            }
            _w.Byte((byte)'[');
            foreach (var dash in dashes)
            {
                var safe = double.IsFinite(dash) && dash > 0 ? dash : 0.0;
                if (decimals > 4)
                    _w.Num(safe, decimals);
                else
                    _w.Num(safe);
            }
            _w.Op("] "u8);
            if (decimals > 4)
                _w.Num(phase, decimals);
            else
                _w.Num(phase);
            _w.Op("d "u8);
        }

        private void AppendAlphaState(double fillAlpha, double strokeAlpha)
        {
            var fa = Math.Clamp((int)Math.Round(fillAlpha * 255), 0, 255);
            var sa = Math.Clamp((int)Math.Round(strokeAlpha * 255), 0, 255);
            if (fa == 255 && sa == 255)
                return;
            var (name, id) = file.GetExtGState(fa, sa);
            ExtGStates[name] = id;
            _w.Byte((byte)'/');
            _w.Op(Encoding.ASCII.GetBytes(name));
            _w.Op(" gs "u8);
        }

        private void AppendStrokeColor(CadColor c)
        {
            _w.Num(c.R / 255.0);
            _w.Num(c.G / 255.0);
            _w.Num(c.B / 255.0);
            _w.Op("RG "u8);
        }

        private void AppendFillColor(CadColor c)
        {
            _w.Num(c.R / 255.0);
            _w.Num(c.G / 255.0);
            _w.Num(c.B / 255.0);
            _w.Op("rg "u8);
        }

        private void AppendMatrix(CadMatrixD m)
        {
            var decimals = Math.Max(6, CadExportGeometryHelper.MatrixDecimals(m));
            _w.Num(m.M11, decimals);
            _w.Num(m.M12, decimals);
            _w.Num(m.M21, decimals);
            _w.Num(m.M22, decimals);
            _w.Num(m.OffsetX);
            _w.Num(m.OffsetY);
        }

        private void AppendRect(CadRectD r)
        {
            var p = _toPage.TransformPoint(new CadPointD(r.MinX, r.MinY));
            _w.Num(p.X);
            _w.Num(p.Y);
            _w.Num(r.Width * _scale);
            _w.Num(r.Height * _scale);
            _w.Op("re"u8);
        }

        private void AppendMoveTo(CadPointD p)
        {
            var q = _toPage.TransformPoint(p);
            _w.Num(q.X);
            _w.Num(q.Y);
            _w.Op("m "u8);
        }

        private void AppendLineTo(CadPointD p)
        {
            var q = _toPage.TransformPoint(p);
            _w.Num(q.X);
            _w.Num(q.Y);
            _w.Op("l "u8);
        }

        private void AppendCurveTo(CadPointD p1, CadPointD p2, CadPointD p3)
        {
            var a = _toPage.TransformPoint(p1);
            var b = _toPage.TransformPoint(p2);
            var c = _toPage.TransformPoint(p3);
            _w.Num(a.X);
            _w.Num(a.Y);
            _w.Num(b.X);
            _w.Num(b.Y);
            _w.Num(c.X);
            _w.Num(c.Y);
            _w.Op("c "u8);
        }
    }

    private static string F(double value) => CadExportGeometryHelper.FormatNumber(value);
}
