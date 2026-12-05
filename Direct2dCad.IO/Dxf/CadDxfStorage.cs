using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Dxf;

public sealed record CadDxfResult(CadDocument Document, int Imported, IReadOnlyDictionary<string, int> Unsupported);
public sealed class CadDxfUnitRequiredException(int declaredCode)
    : IOException("DXF units are missing or unsupported. Choose the source drawing unit once before importing.")
{
    public int DeclaredCode { get; } = declaredCode;
}
/// <summary>
/// Import budgets, also applied to export so the app can always reopen what it writes. MaximumEntities counts DXF objects
/// (entity, block and table records); it is 20% above the native format's 1M entities so a drawing at that limit, with
/// its tables, blocks and layouts, can be exchanged. The other two are sized so a file of that many objects fits: our
/// export averages 16-25 groups and 12-16 bytes per group for simple entities (AutoCAD writes slightly more), so 32 groups
/// and 512 bytes per object leave room for polylines and text. Importing 1M mixed entities peaks at about 1.4 GB.
/// </summary>
public sealed record CadDxfLimits(
    long MaximumBytes = 600L * 1024 * 1024,
    int MaximumGroups = 38_400_000,
    int MaximumEntities = 1_200_000,
    int MaximumBlockDepth = 32,
    long MaximumExpandedBlockInstances = 1_000_000);

/// <summary>Bounded ASCII DXF exchange, exported as R2004. Unsupported or invalid objects are skipped and reported; invalid structure is rejected.</summary>
public sealed partial class CadDxfStorage
{
    public CadDxfLimits Limits { get; init; } = new();
    // Test seam between the encoding pass and the parse pass, given the path about to be read again; none by default.
    internal Action<string>? AfterEncodingDetected { get; init; }
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private const string PaperSpaceContent = "Paper space layout content";
    // AutoCAD's gradient holds two colours, a name, an angle and a shift: more stops, other scales and centre offsets are lost.
    private const string GradientSimplified = "Gradient simplified to two colours";
    // Line is the 1-based line of the group code, or 0 for groups synthesized while folding legacy polylines.
    private readonly record struct Pair(int Code, string Value, int Line = 0);
    private sealed record Record(string Type, ArraySegment<Pair> Values)
    {
        public string Get(int code, string fallback = "")
        {
            foreach (var p in Values)
            {
                if (p.Code == code)
                    return p.Value;
            }
            return fallback;
        }
        public Pair? Find(int code)
        {
            foreach (var p in Values)
            {
                if (p.Code == code)
                    return p;
            }
            return null;
        }
        public double Number(int code, double fallback = 0) => Find(code) is { } p && p.Value.Length > 0 ? Parse(p, Type) : fallback;
        public int Integer(int code, int fallback = 0)
        {
            var value = Number(code, fallback);
            if (value != Math.Truncate(value) || value < int.MinValue || value > int.MaxValue)
                throw new InvalidDataException($"Invalid DXF integer in {Type}, group {code}{Where(Find(code))}.");
            return (int)value;
        }
    }
    // Invariant Float style: a locale-formatted "1,5" is rejected instead of being read as 15.
    private static double Parse(Pair p, string type) => double.TryParse(p.Value, NumberStyles.Float, Culture, out var n) && double.IsFinite(n) ? n :
        throw new InvalidDataException(
            $"Invalid DXF number \"{(p.Value.Length > 32 ? p.Value[..32] + "..." : p.Value)}\" in {type}, group {p.Code}{Where(p)}.");
    private static string Where(Pair? p) => p is { Line: > 0 } l ? $", near line {l.Line}" : "";
    private static void Count(Dictionary<string, int> report, string key) => report[key] = report.GetValueOrDefault(key) + 1;
    public Task<CadDxfResult> ImportAsync(string path, CadUnit? sourceUnit = null, CancellationToken token = default) =>
        Task.Run(() => Import(path, sourceUnit, token), token);

    private static bool IsAnonymousBlock(string name) =>
        Regex.IsMatch(name, @"^\*U\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static CadUnit? UnitFromCode(int code) =>
        code switch { 1 => CadUnit.Inch, 2 => CadUnit.Foot, 4 => CadUnit.Millimeter, 5 => CadUnit.Centimeter, 6 => CadUnit.Meter, 9 => CadUnit.Mil, _ => null };
    private static int UnitCode(CadUnit unit) =>
        unit switch { CadUnit.Inch => 1, CadUnit.Foot => 2, CadUnit.Millimeter => 4, CadUnit.Centimeter => 5, CadUnit.Meter => 6, CadUnit.Mil => 9, _ => 0 };
    private static CadColor ReadColor(Record r, Dictionary<string, int>? report = null)
    {
        if (r.Get(420).Length > 0)
        {
            var rawRgb = Math.Truncate(r.Number(420));
            if (rawRgb is >= int.MinValue and <= uint.MaxValue)
            {
                var rgb = (long)rawRgb;
                return CadColor.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            }
            if (report is not null)
                Count(report, "ACI color substituted");
        }
        var aciRaw = Math.Truncate(r.Number(62, 7));
        var aci = Math.Abs(aciRaw);
        return aci is >= 1 and <= 255 ? CadDxfAciPalette.ToColor((int)aci) : CadColor.White;
    }
    private static void ReportColor(Record r, Dictionary<string, int> report)
    {
        var has420 = r.Get(420).Length > 0;
        var valid420 = has420 && Math.Truncate(r.Number(420)) is >= int.MinValue and <= uint.MaxValue;
        if (has420 && !valid420)
            Count(report, "ACI color substituted");
        else if (!has420 && Math.Abs(Math.Truncate(r.Number(62, 7))) > 256)
            Count(report, "ACI color substituted");
    }
    static CadDxfStorage() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>
    /// DXF R2007+ is UTF-8. Older files use the ANSI code page named by $DWGCODEPAGE (for example GBK for
    /// ANSI_936 or Shift-JIS for ANSI_932), which AutoCAD writes for Chinese and Japanese drawings.
    /// </summary>
    internal static Encoding DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        var utf8 = new UTF8Encoding(false, true);
        if (bytes is [0xEF, 0xBB, 0xBF, ..] || System.Text.Unicode.Utf8.IsValid(bytes))
            return utf8;
        return DetectCodePageEncoding(bytes[..Math.Min(bytes.Length, 1024 * 1024)]);
    }

    internal static Encoding DetectEncoding(Stream stream, CancellationToken token)
    {
        var utf8 = new UTF8Encoding(false, true);
        var decoder = utf8.GetDecoder();
        var buffer = new byte[1 << 16];
        var chars = new char[utf8.GetMaxCharCount(buffer.Length)];
        var head = new byte[Math.Min(stream.Length, 1024 * 1024)];
        var headFilled = 0;
        var isFirstChunk = true;
        var isValidUtf8 = true;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (isFirstChunk)
            {
                isFirstChunk = false;
                if (read >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                    return utf8;
            }
            if (headFilled < head.Length)
            {
                var copy = Math.Min(read, head.Length - headFilled);
                Buffer.BlockCopy(buffer, 0, head, headFilled, copy);
                headFilled += copy;
            }
            if (isValidUtf8)
            {
                try
                {
                    decoder.GetChars(buffer, 0, read, chars, 0, flush: false);
                }
                catch (DecoderFallbackException)
                {
                    isValidUtf8 = false;
                    if (headFilled >= head.Length)
                        break;
                }
            }
            else if (headFilled >= head.Length)
            {
                break;
            }
        }
        if (isValidUtf8)
        {
            try
            {
                decoder.GetChars(buffer, 0, 0, chars, 0, flush: true);
                return utf8;
            }
            catch (DecoderFallbackException)
            {
            }
        }
        return DetectCodePageEncoding(head.AsSpan(0, headFilled));
    }

    private static Encoding DetectCodePageEncoding(ReadOnlySpan<byte> headBytes)
    {
        // The header is ASCII, so a byte-preserving view is enough to find the declared code page.
        var head = Encoding.Latin1.GetString(headBytes);
        var declared = Regex.Match(head, @"\$DWGCODEPAGE[ \t]*\r?\n[ \t]*3[ \t]*\r?\n[ \t]*([^\r\n]+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var codePage = declared.Success ? CodePageFromName(declared.Groups[1].Value.Trim()) : null;
        codePage ??= CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        try
        {
            return Encoding.GetEncoding(codePage.Value, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException($"DXF code page {codePage} is not supported.", ex);
        }
    }

    private static int? CodePageFromName(string name)
    {
        var numbered = Regex.Match(name, @"^(?:ANSI|DOS|CP)_?(\d{3,5})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (numbered.Success)
            return int.Parse(numbered.Groups[1].Value, Culture);
        return name.ToUpperInvariant() switch { "GB2312" => 936, "BIG5" => 950, "KSC5601" => 949, "JOHAB" => 1361, "UTF8" or "UTF-8" => 65001, _ => null };
    }

    // \U+XXXX is a UTF-16 code unit; \M+nXXXX is a double-byte character from the AutoCAD MBCS table n.
    private static string Decode(string text) => Regex.Replace(text, @"\\U\+([0-9A-Fa-f]{4})|\\M\+([1-5])([0-9A-Fa-f]{4})", m =>
    {
        if (m.Groups[1].Success)
            return ((char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, Culture)).ToString();
        var value = int.Parse(m.Groups[3].Value, NumberStyles.HexNumber, Culture);
        return TryDecodeMbcs(m.Groups[2].Value[0], value) ?? m.Value;
    }, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string? TryDecodeMbcs(char table, int value)
    {
        var codePage = table switch { '1' => 932, '2' => 950, '3' => 949, '4' => 1361, '5' => 936, _ => 0 };
        if (codePage == 0)
            return null;
        try
        {
            return Encoding.GetEncoding(codePage).GetString([(byte)(value >> 8), (byte)value]);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// R12 and older writers store 2D polylines as POLYLINE, VERTEX..., SEQEND. They are folded into the
    /// equivalent LWPOLYLINE record so both forms share one import path. 3D polylines and meshes stay unsupported.
    /// </summary>
    private static List<Record> MergeLegacyPolylines(List<Record> records)
    {
        var result = new List<Record>(records.Count);
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (record.Type == "SEQEND")
                continue; // Terminates INSERT attributes or a polyline handled below.
            if (record.Type != "POLYLINE")
            {
                result.Add(record);
                continue;
            }
            var vertices = new List<Record>();
            while (i + 1 < records.Count && records[i + 1].Type == "VERTEX")
                vertices.Add(records[++i]);
            var flags = record.Integer(70);
            if ((flags & (8 | 16 | 32 | 64)) != 0)
            {
                result.Add(new("POLYLINE (3D/mesh)", record.Values));
                continue;
            }
            var values = record.Values.Where(p => p.Code is not (10 or 20 or 30 or 40 or 41 or 66 or 70 or 71 or 72 or 73 or 74 or 75)).ToList();
            // The POLYLINE's own point only carries the elevation.
            var elevation = record.Number(30);
            if (elevation != 0)
                values.Add(new(38, elevation.ToString("R", Culture)));
            var width = Math.Abs(record.Number(40)) + Math.Abs(record.Number(41));
            var count = 0;
            foreach (var vertex in vertices)
            {
                // Spline frame control points are not on the curve; the fitted vertices are.
                if ((vertex.Integer(70) & 16) != 0)
                    continue;
                values.Add(vertex.Find(10) ?? new(10, "0"));
                values.Add(vertex.Find(20) ?? new(20, "0"));
                if (vertex.Get(42).Length > 0)
                    values.Add(vertex.Find(42)!.Value);
                width += Math.Abs(vertex.Number(40)) + Math.Abs(vertex.Number(41));
                count++;
            }
            if (count < 2)
            {
                result.Add(new("Degenerate POLYLINE", record.Values));
                continue;
            }
            values.Add(new(70, ((flags & 1) != 0 ? 1 : 0).ToString(Culture)));
            values.Add(new(90, count.ToString(Culture)));
            if (width > 1e-12)
                values.Add(new(43, width.ToString("R", Culture)));
            result.Add(new("LWPOLYLINE", values.ToArray()));
        }
        return result;
    }
    private static string Encode(string text)
    {
        if (text.Length > 65536)
            throw new InvalidDataException("DXF text exceeds the group budget.");
        var builder = new StringBuilder();
        foreach (var c in text)
            builder.Append(c is < ' ' or > '~' || c == '\\' ? "\\U+" + ((int)c).ToString("X4", Culture) : c.ToString());
        return builder.ToString();
    }

    // TEXT reads "%%" as the start of a control code (see TranslateControlCodes), so every '%' in a run of two or more is
    // written as "%%%", the code for one percent sign, and the text reads back as it was.
    private static string EscapeControlCodes(string text)
    {
        if (!text.Contains("%%", StringComparison.Ordinal))
            return text;
        var builder = new StringBuilder(text.Length * 2);
        for (var i = 0; i < text.Length;)
        {
            var run = 0;
            while (i + run < text.Length && text[i + run] == '%')
                run++;
            if (run == 0)
                builder.Append(text[i++]);
            else
            {
                builder.Insert(builder.Length, run == 1 ? "%" : "%%%", run);
                i += run;
            }
        }
        return builder.ToString();
    }

    private const string LineWeightRounded = "Line weight rounded to a standard DXF value";
    private const string NameReplaced = "Layer or block name changed to a valid DXF name";
    // DXF line weights are one of these hundredths of a millimetre; any other value, such as 33, is invalid.
    private static readonly int[] StandardLineWeights = [0, 5, 9, 13, 15, 18, 20, 25, 30, 35, 40, 50, 53, 60, 70, 80, 90, 100, 106, 120, 140, 158, 200, 211];
    private static int LineWeightCode(double millimeters) => StandardLineWeights.MinBy(w => Math.Abs(w - millimeters * 100));
    private static bool IsStandardLineWeight(double millimeters) => Math.Abs(LineWeightCode(millimeters) - millimeters * 100) < 1e-6;
    private static string LossLabel(CadEntity e) =>
        e switch
        {
            CadShapeText => "Shape text",
            CadImage => "Raster image",
            CadOleObject => "OLE object",
            CadCompositePath => "Path with spline segments",
            _ => Describe(e)
        };
    private static string Describe(CadEntity e)
    {
        var name = e.GetType().Name;
        name = Regex.Replace(
            name.StartsWith("Cad", StringComparison.Ordinal) ? name[3..] : name,
            "(?<=[a-z])(?=[A-Z])",
            " ",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        return name.Length == 0 ? name : name[0] + name[1..].ToLowerInvariant();
    }
    // AutoCAD rejects these characters in symbol names; anonymous *U block names keep their asterisk.
    private static Dictionary<TKey, string> SymbolNames<TKey>(IEnumerable<(TKey Key, string Name)> items, bool blocks, params string[] reserved)
        where TKey : notnull
    {
        var used = new HashSet<string>(reserved, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<TKey, string>();
        foreach (var (key, name) in items)
        {
            var clean = blocks && IsAnonymousBlock(name)
                ? name
                : Regex.Replace(name, "[<>/\\\\\":;?*|,=`]", "_", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            var unique = clean;
            for (var i = 1; !used.Add(unique); i++)
                unique = clean + "_" + i.ToString(Culture);
            result[key] = unique;
        }
        return result;
    }
    private static Dictionary<LayerId, string> LayerNames(CadDocument doc) =>
        SymbolNames(doc.Layers.Values.Where(l => l.Id != LayerId.Default).Select(l => (l.Id, l.Name)), false, "0");
    private static Dictionary<BlockId, string> BlockNames(CadDocument doc)
    {
        var names = doc.Blocks.Values.Where(b => b.Kind == CadBlockKind.SystemSpace)
            .ToDictionary(
                b => b.Id,
                b => b.Id == BlockId.ModelSpace ? "*Model_Space" : b.Id == BlockId.PaperSpace ? "*Paper_Space" : "*Paper_Space" + b.Id.Value.ToString(Culture));
        foreach (var (id, name) in SymbolNames(
            doc.Blocks.Values.Where(b => b.Kind != CadBlockKind.SystemSpace).Select(b => (b.Id, b.Name)), true, [.. names.Values]))
            names[id] = name;
        return names;
    }

    public IReadOnlyDictionary<string, int> AnalyzeExport(CadDocument doc, CancellationToken token = default)
    {
        var report = new Dictionary<string, int>();
        foreach (var e in doc.Entities.Values.Where(e => !e.IsErased))
        {
            token.ThrowIfCancellationRequested();
            if (doc.GetBlock(e.OwnerBlockId).Kind == CadBlockKind.SystemSpace && e.OwnerBlockId != BlockId.ModelSpace)
            {
                Count(report, PaperSpaceContent);
                continue;
            }
            if (e is CadDimension)
                Count(report, "Dimension association flattened to strokes");
            else if (e is CadRegion region)
            {
                Count(
                    report,
                    region.Contours.Any(c => c.Edges.Any(p => p.IsEllipse))
                        ? "Region converted to exact boundary curves"
                        : "Region converted to boundary polylines");
                if (region.FillStyleId is not null && !TryRegionFill(doc, region, 1, out _))
                    Count(report, "Fill omitted");
                else if (region.FillStyleId is { } fillId && doc.TryGetStyle(fillId, out var fill) &&
                         fill is CadGradientFillStyle { IsSolid: false } gradient &&
                         !IsExactGradient(gradient, CadGradientFillLayout.GetFrameBounds(region)))
                    Count(report, GradientSimplified);
            }
            else if (e is not (CadLine
                or CadCircle
                or CadArc
                or CadEllipse
                or CadEllipseArc
                or CadRectangle
                or CadPolyline
                or CadSpline
                or CadText
                or CadBlockReference
                or CadCompositePath) || e is CadCompositePath p && p.Segments.Any(s => s is CadCompositeSplineSegment))
                Count(report, LossLabel(e));
            if (e is CadText t)
                Count(report, t.IsInverted ? "TEXT font/effects" : "TEXT font substituted");
            if (e.IsLocked)
                Count(report, "Entity lock omitted");
            if (e.StrokeStyle.StartCap != CadStrokeCap.Flat
                || e.StrokeStyle.EndCap != CadStrokeCap.Flat
                || e.StrokeStyle.DashCap != CadStrokeCap.Flat
                || e.StrokeStyle.LineJoin != CadStrokeLineJoin.Miter)
                Count(report, "Stroke caps/joins omitted");
            if (e.StrokeStyle.DashStyle == CadStrokeDashStyle.DashDotDot)
                Count(report, "DashDotDot substituted");
            if (e is not CadRegion && e.GetFillStyleId() is not null)
                Count(report, "Fill omitted");
            if (!e.UseLayerLineWeight)
            {
                var effectiveWeight = e.LineWeight is { IsByLayer: false } explicitWeight
                    ? explicitWeight
                    : e.LineWeight is null &&
                      e.GetGraphicStyleId() is { } ownStyleId &&
                      doc.TryGetStyle(ownStyleId, out var ownStyleObj) &&
                      ownStyleObj is CadGraphicStyle { LineWeight.IsByLayer: false } ownGraphicStyle
                        ? ownGraphicStyle.LineWeight
                        : (CadLineWeight?)null;
                if (effectiveWeight is { } weight && !IsStandardLineWeight(weight.Value))
                    Count(report, LineWeightRounded);
            }
        }
        foreach (var layer in doc.Layers.Values)
        {
            if (!layer.LineWeight.IsByLayer && !IsStandardLineWeight(layer.LineWeight.Value))
                Count(report, LineWeightRounded);
        }
        foreach (var (id, name) in LayerNames(doc))
        {
            if (name != doc.GetLayer(id).Name)
                Count(report, NameReplaced);
        }
        foreach (var (id, name) in BlockNames(doc))
        {
            if (doc.GetBlock(id).Kind != CadBlockKind.SystemSpace && name != doc.GetBlock(id).Name)
                Count(report, NameReplaced);
        }
        foreach (var (id, name) in LineTypeNames(doc).Document)
        {
            var lineType = doc.GetLineType(id);
            if (name != lineType.Name)
                Count(report, LineTypeNameReplaced);
            if (LineTypeElementCount(lineType.DashPattern) > MaximumDxfLineTypeElements)
                Count(report, LineTypeShortened);
        }
        if (doc.DocumentSettings.Unit == CadUnit.Unitless)
            Count(report, "Unitless drawing");
        return report;
    }

    public Task ExportAsync(
        CadDocument snapshot,
        string path,
        bool allowLoss = false,
        CadFileRevision? expected = null,
        CancellationToken token = default) => Task.Run(() => Export(snapshot, path, allowLoss, expected, token), token);
    public void Export(CadDocument doc, string path, bool allowLoss = false, CadFileRevision? expected = null, CancellationToken token = default)
    {
        if (!allowLoss && AnalyzeExport(doc, token).Count > 0)
            throw new InvalidOperationException("DXF export has losses. Review the summary before writing.");
        path = Path.GetFullPath(path);
        expected ??= new(path, false, 0, "");
        if (!string.Equals(path, expected.FullPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Overwrite authorization belongs to another path.");
        expected.Verify();
        // $HANDSEED comes before every handle, so a dry run counts them. It also rejects budgets and bad numbers before a file exists.
        var extents = ModelExtents(doc, token);
        var handleSeed = Emit(doc, extents, null, null, 0, token);
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                Emit(doc, extents, stream, writer, handleSeed, token);
                writer.Flush();
                if (stream.Length > Limits.MaximumBytes)
                    throw new InvalidDataException("DXF export exceeds its byte budget.");
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            expected.Verify();
            File.Move(temp, path, true);
        }
        catch
        {
            // A cleanup failure must not replace the reason the export failed.
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
    private static CadRectD ModelExtents(CadDocument doc, CancellationToken token)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var e in doc.GetEntitiesInBlock(BlockId.ModelSpace))
        {
            token.ThrowIfCancellationRequested();
            if (e.IsErased)
                continue;
            var b = e.Bounds;
            if (b.IsEmpty || !double.IsFinite(b.MinX) || !double.IsFinite(b.MinY) || !double.IsFinite(b.MaxX) || !double.IsFinite(b.MaxY))
                continue;
            minX = Math.Min(minX, b.MinX);
            minY = Math.Min(minY, b.MinY);
            maxX = Math.Max(maxX, b.MaxX);
            maxY = Math.Max(maxY, b.MaxY);
        }
        return minX > maxX ? CadRectD.FromLTRB(0, 0, 100, 100) : CadRectD.FromLTRB(minX, minY, maxX, maxY);
    }
}
