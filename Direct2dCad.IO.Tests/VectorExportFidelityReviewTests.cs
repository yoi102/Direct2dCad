using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// SVG and PDF export draw what the screen and WPF print draw: text encodings and sizes, line weights, layers,
/// images, hatch patterns, page sizes and memory. Each test names the behaviour it guards against.
/// </summary>
public sealed partial class VectorExportFidelityReviewTests
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    // ---- 1. PDF text encodings ----

    [Fact]
    public void PdfKeepsLatinOneCadSymbolsThroughWinAnsiEncoding()
    {
        // Every character outside 32-126 became '?', so a diameter, tolerance or angle lost its symbol.
        var doc = CadDocument.Create("symbols");
        doc.AddText("Ø50 ±0.1 30° ⌀8", new(0, 0), 5);

        var pdf = ExportPdf(doc, culture: "en-US");
        var content = pdf.PageContents()[0];

        Assert.Contains("(Ø50 ±0.1 30° Ø8) Tj", content, StringComparison.Ordinal);
        Assert.Contains(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/BaseFont /Helvetica /Encoding /WinAnsiEncoding", StringComparison.Ordinal));
    }

    [Fact]
    public void PdfDrawsJapaneseTextWithAJapaneseCidFontAndUnicodeCodes()
    {
        var doc = CadDocument.Create("ja");
        doc.AddText("平面図 ひらがな", new(0, 0), 5);

        var pdf = ExportPdf(doc, culture: "en-US");
        var content = pdf.PageContents()[0];

        // UCS-2 codes in hex: Han and kana in one run with the Japanese font, the space in Helvetica.
        Assert.Contains("<5E73976256F3> Tj", content, StringComparison.Ordinal);
        Assert.Contains("<30723089304C306A> Tj", content, StringComparison.Ordinal);
        var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
        Assert.Contains("/Encoding /UniJIS-UCS2-H", type0, StringComparison.Ordinal);
        Assert.Contains("/BaseFont /KozMinPro-Regular-UniJIS-UCS2-H", type0, StringComparison.Ordinal);
        AssertToUnicodeMapsCodesToThemselves(pdf, type0);
        Assert.Contains(pdf.ObjectIds.Select(pdf.Body), b =>
            b.Contains("/Subtype /CIDFontType0", StringComparison.Ordinal) &&
            b.Contains("/Registry (Adobe) /Ordering (Japan1)", StringComparison.Ordinal));
        Assert.DoesNotContain("?", ExtractLiteralStrings(content), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("zh-CN", "/UniGB-UCS2-H", "(GB1)")]
    [InlineData("zh-TW", "/UniCNS-UCS2-H", "(CNS1)")]
    [InlineData("ja-JP", "/UniJIS-UCS2-H", "(Japan1)")]
    public void PdfDrawsHanOnlyTextWithTheUiLanguagesFont(string culture, string cmap, string ordering)
    {
        var doc = CadDocument.Create("han");
        doc.AddText("图纸说明", new(0, 0), 5);

        var pdf = ExportPdf(doc, culture);
        Assert.Contains("<56FE7EB88BF4660E> Tj", pdf.PageContents()[0], StringComparison.Ordinal);
        var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
        Assert.Contains($"/Encoding {cmap}", type0, StringComparison.Ordinal);
        Assert.Contains(pdf.ObjectIds.Select(pdf.Body), b => b.Contains($"/Ordering {ordering}", StringComparison.Ordinal));
    }

    [Fact]
    public void PdfDrawsKanaWithTheJapaneseFontAndHangulWithTheKoreanFontWhateverTheUiLanguage()
    {
        var doc = CadDocument.Create("scripts");
        doc.AddText("カタカナ", new(0, 0), 5);
        doc.AddText("한국어", new(0, 10), 5);

        var pdf = ExportPdf(doc, "zh-CN");
        var type0 = pdf.ObjectIds.Select(pdf.Body).Where(b => b.Contains("/Subtype /Type0", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, type0.Count);
        Assert.Contains(type0, b => b.Contains("/UniJIS-UCS2-H", StringComparison.Ordinal));
        Assert.Contains(type0, b => b.Contains("/UniKS-UCS2-H", StringComparison.Ordinal));
        Assert.Contains("<D55CAD6DC5B4> Tj", pdf.PageContents()[0], StringComparison.Ordinal);
    }

    [Fact]
    public void PdfDrawsCharactersBeyondTheBmpWithGlyphsEmbeddedFromSystemFonts()
    {
        // They were '?': the UCS-2 CMaps of the CJK fonts reach only the Basic Multilingual Plane.
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        Assert.SkipUnless(File.Exists(Path.Combine(fonts, "seguiemj.ttf")) && File.Exists(Path.Combine(fonts, "simsunb.ttf")),
            "Needs the Windows fonts Segoe UI Emoji and SimSun-ExtB.");
        const string emoji = "\U0001F600";
        const string extensionB = "\U00020000";
        var doc = CadDocument.Create("beyond the BMP");
        doc.AddText($"A{emoji}B{extensionB}C", new(0, 0), 5);

        var pdf = ExportPdf(doc, culture: "en-US");
        var content = pdf.PageContents()[0];

        // Each surrogate pair is drawn from an embedded font, between the Helvetica runs: the emoji as its colour
        // layers, the ideograph as one CID.
        Assert.Equal("ABC", ExtractLiteralStrings(content));
        var embedded = Regex.Matches(content, @"/(E\d) [\d.]+ Tf").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(2, embedded.Length);
        var page = Assert.Single(pdf.PageDictionaries());
        foreach (var (font, character) in embedded.Zip([emoji, extensionB]))
        {
            var type0 = pdf.Body(ObjectReference(page, $"/{font}"));
            Assert.Contains("/Subtype /Type0", type0, StringComparison.Ordinal);
            Assert.Contains("/Encoding /Identity-H", type0, StringComparison.Ordinal);
            // Copying and searching give the character back: one CID maps to the surrogate pair.
            var cid = Assert.Single(PdfEmojiTextTests.ToUnicode(pdf, type0), entry => entry.Value == character).Key;
            // The subset program has the outline of the CID's glyph, and the font its width.
            var glyph = PdfEmojiTextTests.CidToGid(pdf, type0)[cid];
            var descendant = pdf.Body(int.Parse(Regex.Match(type0, @"/DescendantFonts \[(\d+) 0 R\]").Groups[1].Value, CultureInfo.InvariantCulture));
            Assert.Matches(@"/CIDToGIDMap \d+ 0 R /DW 1000 /W \[1 \[[\d ]*[1-9]\d*[\d ]*\]\]", descendant);
            var programId = ObjectReference(pdf.Body(ObjectReference(descendant, "/FontDescriptor")), "/FontFile2");
            var program = pdf.StreamData(programId);
            Assert.Contains($"/Length1 {program.Length} ", pdf.Body(programId), StringComparison.Ordinal);
            Assert.True(TrueTypeGlyphLength(program, glyph) > 0);
        }
    }

    [Fact]
    public void PdfTakesACharacterBeyondTheBmpFromTheFirstFallbackFontThatHasIt()
    {
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        var historic = Path.Combine(fonts, "seguihis.ttf");
        var emoji = Path.Combine(fonts, "seguiemj.ttf");
        Assert.SkipUnless(File.Exists(historic) && File.Exists(emoji), "Needs the Windows fonts Segoe UI Historic and Segoe UI Emoji.");
        var doc = CadDocument.Create("fallback order");
        doc.AddText("\U0001F600", new(0, 0), 5);

        // A missing file and a font without the character are passed over.
        var pdf = ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false)
        {
            FallbackFontFiles = [Path.Combine(Path.GetTempPath(), "missing.ttf"), historic, emoji]
        });

        var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
        Assert.Matches(@"/BaseFont /[A-Z]{6}\+SegoeUIEmoji ", type0);
    }

    [Fact]
    public void PdfDrawsNothingAndAdvancesNothingForDefaultIgnorableCharacters()
    {
        // Variation selectors, joiners, the soft hyphen and the like went to the CJK font (or WinAnsi's hyphen), which
        // drew a box or a full-width gap between the characters they join or qualify.
        var doc = CadDocument.Create("ignorables");
        doc.AddText("❤️", new(0, 0), 5);
        doc.AddText("x‍y­z​⁠﻿!", new(0, 10), 5);
        doc.AddText("a\U0001D173b\U000E0001c", new(0, 20), 5);

        var pdf = ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [] });
        var content = pdf.PageContents()[0];

        // One run each: nothing is drawn between the characters, so nothing moves the ones after them.
        Assert.Equal(["<2764>"], Regex.Matches(content, "<[0-9A-F]+>").Select(m => m.Value));
        Assert.Contains("(xyz!) Tj", content, StringComparison.Ordinal);
        Assert.Contains("(abc) Tj", content, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(content, " Tj").Count);
    }

    [Fact]
    public void PdfDrawsAZeroWidthJoinerSequenceAsTheGlyphsTheFontHasForIt()
    {
        var emoji = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "seguiemj.ttf");
        Assert.SkipUnless(File.Exists(emoji), "Needs the Windows font Segoe UI Emoji.");
        var doc = CadDocument.Create("family");
        doc.AddText("👨‍👩‍👧", new(0, 0), 5);

        var pdf = ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [emoji] });
        var content = pdf.PageContents()[0];

        // The glyphs the font has for the whole sequence, in one marked-content span giving its text, no CJK font gap.
        Assert.Matches(@"^[^\n]*Tm /E1 [\d.]+ Tf /Span << /ActualText <FEFFD83DDC68200DD83DDC69200DD83DDC67>>> BDC [^\n]* EMC $", content.Split("BT\n")[1].Split("\nET")[0]);
        Assert.Single(Regex.Matches(content, "BDC"));
        Assert.DoesNotContain("/C1", content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x0002, false)] // Restricted-license embedding.
    [InlineData(0x0100, false)] // No subsetting.
    [InlineData(0x0200, false)] // Bitmap embedding only.
    [InlineData(0x0006, true)] // Restricted and preview & print: the least restrictive applies.
    [InlineData(0x0008, true)] // Editable embedding.
    public void PdfEmbedsAFallbackFontOnlyWhenItsLicenceAllowsASubsetOfItsOutlines(int fsType, bool embedded)
    {
        // OS/2 fsType was never read, so a font that forbids it was embedded as a subset; such a font is passed over.
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        var symbol = Path.Combine(fonts, "seguisym.ttf");
        var emoji = Path.Combine(fonts, "seguiemj.ttf");
        Assert.SkipUnless(File.Exists(symbol) && File.Exists(emoji), "Needs the Windows fonts Segoe UI Symbol and Segoe UI Emoji.");
        var directory = Directory.CreateTempSubdirectory("d2cad-font-");
        try
        {
            var patched = Path.Combine(directory.FullName, "patched.ttf");
            var font = File.ReadAllBytes(symbol);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(TrueTypeTableOffset(font, "OS/2") + 8), (ushort)fsType);
            File.WriteAllBytes(patched, font);
            var doc = CadDocument.Create("licence");
            doc.AddText("\U0001F600", new(0, 0), 5);

            var pdf = ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [patched, emoji] });

            var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
            Assert.Matches(embedded ? @"/BaseFont /[A-Z]{6}\+SegoeUISymbol " : @"/BaseFont /[A-Z]{6}\+SegoeUIEmoji ", type0);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void PdfFallsBackForAGlyphThatCannotBeReadAndStillDrawsTheFontsOtherGlyphs()
    {
        // The first glyph that failed to read marked the whole font unreadable, so whatever came after it in the export
        // was '?' too, depending on the order of the text.
        var symbol = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "seguisym.ttf");
        Assert.SkipUnless(File.Exists(symbol), "Needs the Windows font Segoe UI Symbol.");
        var directory = Directory.CreateTempSubdirectory("d2cad-font-");
        try
        {
            var patched = Path.Combine(directory.FullName, "patched.ttf");
            var font = File.ReadAllBytes(symbol);
            var intact = TrueTypeGlyphId(font, 0x1F601);
            Assert.NotEqual(0, intact);
            // The grinning face becomes a composite of a glyph id beyond the font.
            var (glyph, length) = TrueTypeGlyphRange(font, TrueTypeGlyphId(font, 0x1F600));
            Assert.True(length >= 16);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(font.AsSpan(glyph), -1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(glyph + 10), 0);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(glyph + 12), ushort.MaxValue);
            File.WriteAllBytes(patched, font);

            foreach (var text in new[] { "\U0001F600\U0001F601", "\U0001F601\U0001F600" })
            {
                var doc = CadDocument.Create("broken glyph");
                doc.AddText(text, new(0, 0), 5);

                var pdf = ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [patched] });
                var content = pdf.PageContents()[0];

                Assert.Matches(@"/E1 [\d.]+ Tf <0001> Tj", content);
                var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
                Assert.Equal(intact, PdfEmojiTextTests.CidToGid(pdf, type0)[1]);
                Assert.Contains("(?) Tj", content, StringComparison.Ordinal);
            }
            // The export closed the font file again.
            File.Delete(patched);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void AnOpenFallbackFontKeepsItsFileUntilDisposed()
    {
        // The file was opened again by path for every glyph, so one replaced during an export was read at the offsets
        // of the table directory read from the old one.
        var symbol = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "seguisym.ttf");
        Assert.SkipUnless(File.Exists(symbol), "Needs the Windows font Segoe UI Symbol.");
        var directory = Directory.CreateTempSubdirectory("d2cad-font-");
        try
        {
            var copy = Path.Combine(directory.FullName, "copy.ttf");
            File.Copy(symbol, copy);
            var font = PdfTrueTypeFont.TryOpen(copy);
            try
            {
                Assert.NotNull(font);
                Assert.Throws<IOException>(() => File.WriteAllBytes(copy, new byte[16]));
                Assert.True(font.TryGetGlyph(0x1F600, out _));
            }
            finally
            {
                font?.Dispose();
            }
            File.Delete(copy);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void PdfWithTextImagesAndManyObjectsKeepsExactXrefOffsetsAndStreamLengths()
    {
        var doc = CreateRichDocument();
        foreach (var compress in new[] { false, true })
        {
            using var stream = new MemoryStream();
            new CadPdfExporter().Export(doc, stream, new CadPdfExportOptions(CompressStreams: compress));
            var pdf = new PdfTestFile(stream.ToArray()); // validates the xref table and every stream length
            Assert.Contains("Tj", pdf.PageContents()[0], StringComparison.Ordinal);
        }
    }

    // ---- 2. Line weights on paper, line-type dashes in the drawing ----

    [Fact]
    public void LineWeightsInsideAScaledBlockStayConstantOnPaper()
    {
        // The width was multiplied by the insertion scale: a 0.25 mm line in a block inserted at 25.4 was 6.35 mm.
        var doc = CadDocument.Create("block-weight");
        var style = doc.CreateGraphicStyle("Thin", CadColor.Red, new CadLineWeight(0.25), LineTypeId.Continuous);
        var block = doc.CreateBlockDefinition("Part", CadPointD.Origin);
        var line = doc.AddLine(new(0, 0), new(1, 0), graphicStyleId: style);
        doc.MoveEntityToBlock(line.Id, block);
        doc.AddBlockReference(block, new(0, 0), scaleX: 25.4, scaleY: 25.4);

        var svgLine = Assert.Single(ExportSvg(doc).Descendants(Svg + "line"));
        Assert.Equal("0.25", (string?)svgLine.Attribute("stroke-width"));
        Assert.Contains("0.7087 w ", ExportPdf(doc).PageContents()[0], StringComparison.Ordinal);
    }

    [Fact]
    public void LineWeightsInAOneToHundredViewportStayConstantOnPaper()
    {
        // In a 1:100 viewport every line collapsed to the 0.05 mm minimum.
        var doc = CadDocument.Create("viewport-weight");
        var style = doc.CreateGraphicStyle("Wall", CadColor.Black, new CadLineWeight(0.5), LineTypeId.Continuous);
        doc.AddLine(new(0, 0), new(5000, 0), graphicStyleId: style);
        var layout = doc.CreateLayout("Sheet", 297, 210);
        doc.AddLayoutViewport(layout, CadRectD.FromXYWH(10, 10, 270, 190), new CadPointD(2500, 0), 0.01);

        // A new layout may already hold a default viewport; every viewport draws the line 0.5 mm wide.
        var lines = ExportSvg(doc, new CadSvgExportOptions(LayoutId: layout)).Descendants(Svg + "line").ToList();
        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.Equal("0.5", (string?)l.Attribute("stroke-width")));
        Assert.DoesNotContain("0.1417 w ", ExportPdf(doc, options: new CadPdfExportOptions(LayoutId: layout, CompressStreams: false)).PageContents()[0], StringComparison.Ordinal);
        Assert.Contains("1.4173 w ", ExportPdf(doc, options: new CadPdfExportOptions(LayoutId: layout, CompressStreams: false)).PageContents()[0], StringComparison.Ordinal);
    }

    [Fact]
    public void LineTypeDashesScaleWithTheBlockLikePrint()
    {
        var doc = CadDocument.Create("dashes");
        var lineType = doc.CreateLineType("Dash63", [6.0, -3.0]);
        var style = doc.CreateGraphicStyle("Dashed", CadColor.Blue, new CadLineWeight(0.25), lineType);
        var block = doc.CreateBlockDefinition("Dashed", CadPointD.Origin);
        var line = doc.AddLine(new(0, 0), new(50, 0), graphicStyleId: style);
        doc.MoveEntityToBlock(line.Id, block);
        doc.AddBlockReference(block, new(0, 0), scaleX: 2, scaleY: 2);

        var svgLine = Assert.Single(ExportSvg(doc).Descendants(Svg + "line"));
        Assert.Equal("12 6", (string?)svgLine.Attribute("stroke-dasharray"));
        Assert.Equal("0.25", (string?)svgLine.Attribute("stroke-width"));
    }

    [Theory]
    // Flat caps: Direct2D draws dashes 2 on 2 off and dots 1 on 1 off (pen widths), so dots are written a pen long.
    [InlineData(CadStrokeDashStyle.DashDot, CadStrokeCap.Flat, CadStrokeCap.Flat, "1 1 0.5 0.5")]
    [InlineData(CadStrokeDashStyle.Dot, CadStrokeCap.Flat, CadStrokeCap.Flat, "0.5 0.5")]
    // Round caps everywhere: the export's round cap adds the half pens Direct2D adds, so the nominal lengths are written.
    [InlineData(CadStrokeDashStyle.Dash, CadStrokeCap.Round, CadStrokeCap.Round, "1 1")]
    // Flat line ends but square dash caps: Direct2D draws dashes 3 on 1 off, which a butt cap needs written out.
    [InlineData(CadStrokeDashStyle.Dash, CadStrokeCap.Flat, CadStrokeCap.Square, "1.5 0.5")]
    // Round line ends but flat dash caps: the export's round cap would lengthen every dash, so it is written shorter.
    [InlineData(CadStrokeDashStyle.DashDotDot, CadStrokeCap.Round, CadStrokeCap.Flat, "0.5 1.5 0.0005 1 0.0005 1")]
    public void StrokeDashStylesExportAtTheLengthsTheScreenDraws(
        CadStrokeDashStyle dashStyle, CadStrokeCap lineCap, CadStrokeCap dashCap, string expected)
    {
        // Export wrote the removed WPF print renderer's lengths (dash 4 on 2 off, dots a tenth of a pen), while the
        // screen and print page draw Direct2D's dash styles.
        var doc = CadDocument.Create("dash styles");
        var style = doc.CreateGraphicStyle("Pen", CadColor.Black, new CadLineWeight(0.5), LineTypeId.Continuous);
        var line = doc.AddLine(new(0, 0), new(50, 0), graphicStyleId: style);
        line.SetStrokeStyle(new CadStrokeStyle(lineCap, lineCap, dashCap, dashStyle, CadStrokeLineJoin.Miter));

        var written = (string?)Assert.Single(ExportSvg(doc).Descendants(Svg + "line")).Attribute("stroke-dasharray");

        Assert.Equal(expected, written);
    }

    [Fact]
    public void DimensionsStaySolidOnADashedLayerAsOnScreen()
    {
        // The screen and the print page draw dimensions solid; the export dashed them with their layer's line type,
        // and after an EXPLODE of a scaled block those dashes changed length.
        var doc = CadDocument.Create("dimension dashes");
        var lineType = doc.CreateLineType("Dash63", [6.0, -3.0]);
        var dashed = doc.CreateGraphicStyle("Dashed", CadColor.Blue, new CadLineWeight(0.25), lineType);
        var layer = doc.CreateLayer("Dashed", CadColor.Blue, CadLineWeight.Default, dashed);
        doc.AddLine(new(0, 20), new(80, 20), layer);
        doc.AddDimension(new CadDimensionDefinition(
            CadDimensionKind.LinearX,
            [new CadDimensionAnchor(new(0, 0)), new CadDimensionAnchor(new(80, 0))],
            new CadPointD(40, -10),
            CadDimensionStyles.Get("ISO", doc.DocumentSettings.Unit)), layer);

        var svg = ExportSvg(doc);
        var dashedElements = svg.Descendants().Where(e => e.Attribute("stroke-dasharray") is not null).ToList();
        // Only the line on the layer is dashed (PDF takes its dashes from the same appearance).
        Assert.Equal("6 3", (string?)Assert.Single(dashedElements).Attribute("stroke-dasharray"));
    }

    // ---- 3. Layers ----

    [Fact]
    public void FrozenLayersAreNotExportedAndDoNotWidenTheSheet()
    {
        var doc = CadDocument.Create("frozen");
        doc.AddLine(new(0, 0), new(10, 0));
        var frozen = doc.CreateLayer("Frozen", CadColor.Green, new CadLineWeight(0.25));
        doc.AddLine(new(0, 0), new(1000, 0), frozen);
        doc.GetLayer(frozen).SetFrozen(true);

        var svg = ExportSvg(doc);
        Assert.Single(svg.Descendants(Svg + "line"));
        Assert.Equal("20mm", (string?)svg.Root!.Attribute("width")); // 10 + 2 x 5 mm margin
        Assert.DoesNotContain(svg.Descendants(Svg + "g"), g => (string?)g.Attribute("data-layer") == "Frozen");
        Assert.Contains("/MediaBox [0 0 85.0394 ", ExportPdf(doc).Text, StringComparison.Ordinal); // 30 mm
    }

    [Fact]
    public void EntitiesOnLayerZeroInsideABlockTakeTheReferencesLayer()
    {
        var doc = CadDocument.Create("layer0");
        var red = doc.CreateLayer("Red", CadColor.FromRgb(200, 0, 0), new CadLineWeight(0.7));
        var hidden = doc.CreateLayer("Hidden", CadColor.Green, new CadLineWeight(0.25));
        doc.GetLayer(hidden).SetFrozen(true);
        var block = doc.CreateBlockDefinition("Part", CadPointD.Origin);
        var line = doc.AddLine(new(0, 0), new(10, 0));
        doc.MoveEntityToBlock(line.Id, block);
        doc.AddBlockReference(block, new(0, 0), red);
        doc.AddBlockReference(block, new(0, 20), hidden);

        var svgLine = Assert.Single(ExportSvg(doc).Descendants(Svg + "line"));
        Assert.Equal("#C80000", (string?)svgLine.Attribute("stroke"));
        Assert.Equal("0.7", (string?)svgLine.Attribute("stroke-width"));
    }

    [Fact]
    public void ByLayerColourUsesTheLayersDefaultGraphicStyle()
    {
        var doc = CadDocument.Create("layer-style");
        var style = doc.CreateGraphicStyle("Blue", CadColor.FromRgb(0, 0, 210), new CadLineWeight(0.25), LineTypeId.Continuous);
        var layer = doc.CreateLayer("Styled", CadColor.Green, new CadLineWeight(0.25), style);
        doc.AddLine(new(0, 0), new(10, 0), layer);

        var svgLine = Assert.Single(ExportSvg(doc).Descendants(Svg + "line"));
        Assert.Equal("#0000D2", (string?)svgLine.Attribute("stroke"));
    }

    // ---- 4. Text ----

    [Fact]
    public void TextUsesTheAppsFontSizeScale()
    {
        var doc = CadDocument.Create("text-size");
        doc.AddText("Size", new(0, 0), 5);

        var text = Assert.Single(ExportSvg(doc).Descendants(Svg + "text"));
        Assert.Equal("3.9", (string?)text.Attribute("font-size")); // 5 x CadText.FontSizeScale
        Assert.Contains("/F1 3.9 Tf", ExportPdf(doc).PageContents()[0], StringComparison.Ordinal);
    }

    [Fact]
    public void MultiLineTextGrowsUpwardsFromItsPositionWithTheFirstLineOnTop()
    {
        // Lines were stacked downwards from Position; the model puts Position at the bottom-left of the block.
        var doc = CadDocument.Create("multi-line");
        doc.AddLine(new(-5, 0), new(-1, 0)); // marks Position's height
        var text = doc.AddText("First\nSecond", new(0, 0), 4);
        text.SetLocalBounds(CadRectD.FromLTRB(0, 0, 20, 9.36));

        var svg = ExportSvg(doc);
        var positionY = double.Parse((string)Assert.Single(svg.Descendants(Svg + "line")).Attribute("y1")!, CultureInfo.InvariantCulture);
        var baselines = svg.Descendants(Svg + "text").ToDictionary(t => t.Value, t => SvgTextBaselineY(t));
        Assert.True(baselines["First"] < baselines["Second"], "the first line is drawn above the second");
        Assert.True(baselines["Second"] < positionY, "both lines are above Position");
        Assert.True(baselines["First"] > positionY - 9.36, "the block stays within its measured height");
    }

    [Fact]
    public void TextStyleWidthFactorAndObliqueAngleShapeTheGlyphs()
    {
        var doc = CadDocument.Create("text-style");
        var style = doc.CreateTextStyle("Narrow", "Arial", 5, widthFactor: 0.6, obliqueAngle: 15 * Math.PI / 180);
        doc.AddText("Narrow", new(0, 0), 5, textStyleId: style);

        var matrix = SvgMatrix(Assert.Single(ExportSvg(doc).Descendants(Svg + "text")));
        Assert.Equal(0.6, matrix[0], 4);
        Assert.Equal(0.0, matrix[1], 4);
        Assert.Equal(-Math.Tan(15 * Math.PI / 180), matrix[2], 4); // slanted to the right in SVG's downward y
        Assert.Equal(1.0, matrix[3], 4);
    }

    // ---- 5. Images ----

    [Fact]
    public void SvgEmbedsRasterImagesAsPngWithTheTopRowFirst()
    {
        var doc = CadDocument.Create("image");
        doc.AddImage(CadRectD.FromXYWH(0, 0, 40, 20), 2, 2, 8, TwoByTwoBottomRowRed());

        var image = Assert.Single(ExportSvg(doc).Descendants(Svg + "image"));
        var href = (string)image.Attribute(XName.Get("href", "http://www.w3.org/1999/xlink"))!;
        Assert.StartsWith("data:image/png;base64,", href);
        var png = Convert.FromBase64String(href["data:image/png;base64,".Length..]);
        var rows = DecodePngRows(png, 2, 2);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, rows[0][..4]); // top row: blue (CadImage row 1)
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, rows[1][..4]); // bottom row: red (CadImage row 0)
    }

    [Fact]
    public void PdfEmbedsRasterImagesAsImageXObjectsWithASoftMaskForAlpha()
    {
        var doc = CadDocument.Create("image");
        var pixels = TwoByTwoBottomRowRed();
        pixels[3] = 128; // one half-transparent pixel
        doc.AddImage(CadRectD.FromXYWH(0, 0, 40, 20), 2, 2, 8, pixels);

        var pdf = ExportPdf(doc);
        var imageId = Assert.Single(pdf.ObjectIds, id => pdf.Body(id).Contains("/ColorSpace /DeviceRGB", StringComparison.Ordinal));
        Assert.Contains("/Subtype /Image /Width 2 /Height 2", pdf.Body(imageId), StringComparison.Ordinal);
        Assert.Equal(new byte[] { 0, 0, 255, 0, 0, 255, 255, 0, 0, 255, 0, 0 }, pdf.StreamData(imageId)); // top row first
        var maskId = int.Parse(Regex.Match(pdf.Body(imageId), @"/SMask (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Equal(new byte[] { 255, 255, 128, 255 }, pdf.StreamData(maskId));
        Assert.Matches($@"cm /Im{imageId} Do", pdf.PageContents()[0]);
    }

    // ---- 6. Hatch ----

    [Fact]
    public void HatchLinesAreAnchoredAtTheFillStylesOrigin()
    {
        // Lines ran through the drawing origin whatever HatchOrigin said.
        var doc = CadDocument.Create("hatch-origin");
        var pattern = doc.CreateHatchPattern("H", CadHatchPatternLines.Horizontal(10));
        var fill = doc.CreateHatchFillStyle("H", pattern, CadColor.Red, hatchOrigin: new CadPointD(0, 3));
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 40, 40), fillStyleId: fill);

        var svg = ExportSvg(doc);
        var (_, maxY) = SvgViewMapping(svg, worldMinX: 0, worldMaxY: 40);
        var hatchPath = Assert.Single(svg.Descendants(Svg + "path"), p => (string?)p.Attribute("stroke") == "#FF0000");
        var ys = PathPoints((string)hatchPath.Attribute("d")!).Select(p => maxY - p.Y).Distinct().ToList();
        Assert.NotEmpty(ys);
        // Anchored at the bounds' top-left corner plus the origin, as the screen does: y = 40 + 3 + 10k.
        Assert.All(ys, y => Assert.Equal(3.0, PositiveModulo(y, 10.0), 6));
    }

    [Fact]
    public void BrickHatchKeepsItsDashedJointsInsteadOfAGrid()
    {
        var doc = CadDocument.Create("brick");
        var pattern = doc.CreateHatchPattern("Brick", CadHatchPatternLines.Brick(20, 10));
        var fill = doc.CreateHatchFillStyle("Brick", pattern, CadColor.FromRgb(150, 60, 20));
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 100, 60), fillStyleId: fill);

        var hatchPaths = ExportSvg(doc).Descendants(Svg + "path").Where(p => (string?)p.Attribute("stroke") == "#963C14").ToList();
        Assert.Equal(3, hatchPaths.Count);
        Assert.Single(hatchPaths, p => p.Attribute("stroke-dasharray") is null); // the continuous courses
        Assert.Equal(2, hatchPaths.Count(p => (string?)p.Attribute("stroke-dasharray") == "10 10")); // the joints

        var pdfContent = ExportPdf(doc).PageContents()[0];
        Assert.Equal(2, Regex.Count(pdfContent, @"\[28\.3465 28\.3465 \] 0 d"));
    }

    // ---- 7. SVG text the XML format cannot hold ----

    [Fact]
    public void SvgExportSurvivesControlCharactersAndLoneSurrogatesInTextAndLayerNames()
    {
        // XmlWriter threw on them and the whole export failed.
        var doc = CadDocument.Create("bad-chars");
        var layer = doc.CreateLayer("Layer\u0001A", CadColor.Red, new CadLineWeight(0.25));
        doc.AddText("A\u0002B\uD800C", new(0, 0), 5, layerId: layer);

        var svg = ExportSvg(doc);
        Assert.Contains(svg.Descendants(Svg + "g"), g => (string?)g.Attribute("data-layer") == "LayerA");
        Assert.Equal("AB�C", Assert.Single(svg.Descendants(Svg + "text")).Value);
    }

    // ---- 8. Very large model-space sheets ----

    [Fact]
    public void PdfPagesWiderThanTheTwoHundredInchLimitKeepTheirSizeThroughUserUnit()
    {
        var doc = CadDocument.Create("site-plan");
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 6000, 1000)); // 6 m: 17,000 pt, beyond 14,400

        var pdf = ExportPdf(doc);
        Assert.StartsWith("%PDF-1.6\n", pdf.Text);
        var page = Assert.Single(pdf.PageDictionaries());
        var mediaBox = Regex.Match(page, @"/MediaBox \[0 0 ([\d.]+) ([\d.]+)\]");
        var width = double.Parse(mediaBox.Groups[1].Value, CultureInfo.InvariantCulture);
        var userUnit = double.Parse(Regex.Match(page, @"/UserUnit ([\d.]+)").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.InRange(width, 3, 14400);
        Assert.Equal(6020.0 * 72 / 25.4, width * userUnit, 1); // still 1:1 with the 10 mm margins
    }

    // ---- 9. Memory ----

    [Fact]
    public void PdfExportOfManyHatchedRegionsAllocatesAboutTheOutputNotSeveralCopiesOfIt()
    {
        // The content was built as a string, copied to bytes, compressed and copied twice more: about 267 MiB here.
        var doc = CadDocument.Create("hatched");
        var pattern = doc.CreateHatchPattern("Diag", CadHatchPatternLines.Diagonal45(4));
        var fill = doc.CreateHatchFillStyle("Diag", pattern, CadColor.Red);
        for (var i = 0; i < 1000; i++)
            doc.AddCircle(new((i % 40) * 2000.0, i / 40 * 2000.0), 900, fillStyleId: fill);

        var exporter = new CadPdfExporter();
        exporter.Export(doc, Stream.Null); // warm up
        var before = GC.GetAllocatedBytesForCurrentThread();
        exporter.Export(doc, Stream.Null);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(allocated, 0, 40L * 1024 * 1024); // measured: about 12 MiB, 267 MiB before
    }

    [Fact]
    public void SvgExportFormatsCoordinatesWithoutAStringPerNumber()
    {
        var doc = CadDocument.Create("many");
        for (var i = 0; i < 20_000; i++)
            doc.AddPolyline([new(i, 0), new(i + 0.5, 3.25), new(i + 1, 0.125)]);

        var exporter = new CadSvgExporter();
        exporter.Export(doc, Stream.Null);
        var before = GC.GetAllocatedBytesForCurrentThread();
        exporter.Export(doc, Stream.Null);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(allocated, 0, 4L * 1024 * 1024); // measured: about 1 MiB, 16 MiB before
    }

    // ---- helpers ----

    internal static XDocument ExportSvg(CadDocument doc, CadSvgExportOptions? options = null)
    {
        using var stream = new MemoryStream();
        new CadSvgExporter().Export(doc, stream, options);
        stream.Position = 0;
        return XDocument.Load(stream);
    }

    internal static PdfTestFile ExportPdf(CadDocument doc, string culture = "ja-JP", CadPdfExportOptions? options = null)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            using var stream = new MemoryStream();
            new CadPdfExporter().Export(doc, stream, options ?? new CadPdfExportOptions(CompressStreams: false));
            return new PdfTestFile(stream.ToArray());
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static CadDocument CreateRichDocument()
    {
        var doc = CadDocument.Create("rich");
        doc.AddText("Bracket A", new(0, 0), 4);
        doc.AddText("平面図 Ø20", new(0, 10), 4);
        doc.AddImage(CadRectD.FromXYWH(50, 0, 20, 20), 2, 2, 8, TwoByTwoBottomRowRed());
        var pattern = doc.CreateHatchPattern("Brick", CadHatchPatternLines.Brick(5, 2.5));
        var fill = doc.CreateHatchFillStyle("Brick", pattern, CadColor.Red);
        doc.AddRectangle(CadRectD.FromXYWH(80, 0, 30, 20), fillStyleId: fill);
        doc.AddCircle(new(0, 40), 5, fillStyleId: doc.CreateSolidFillStyle("Half", CadColor.FromArgb(128, 0, 0, 255)));
        return doc;
    }

    private static byte[] TwoByTwoBottomRowRed() =>
    [
        0, 0, 255, 255, 0, 0, 255, 255, // row 0 (bottom): red, BGRA
        255, 0, 0, 255, 255, 0, 0, 255 // row 1 (top): blue
    ];

    private static List<byte[]> DecodePngRows(byte[] png, int width, int height)
    {
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        var idatLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33, 4));
        Assert.Equal("IDAT", Encoding.ASCII.GetString(png, 37, 4));
        using var zlib = new System.IO.Compression.ZLibStream(new MemoryStream(png, 41, idatLength), System.IO.Compression.CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        zlib.CopyTo(decoded);
        var data = decoded.ToArray();
        var rows = new List<byte[]>();
        for (var y = 0; y < height; y++)
        {
            var filter = data[y * (width * 4 + 1)];
            Assert.Equal(1, filter); // Sub
            var row = data.AsSpan(y * (width * 4 + 1) + 1, width * 4).ToArray();
            for (var i = 4; i < row.Length; i++)
                row[i] = unchecked((byte)(row[i] + row[i - 4]));
            rows.Add(row);
        }
        return rows;
    }

    private static void AssertToUnicodeMapsCodesToThemselves(PdfTestFile pdf, string type0)
    {
        var toUnicode = int.Parse(Regex.Match(type0, @"/ToUnicode (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture);
        var cmap = Encoding.ASCII.GetString(pdf.StreamData(toUnicode));
        Assert.Contains("<5E00> <5EFF> <5E00>", cmap, StringComparison.Ordinal);
        Assert.Contains("<3000> <30FF> <3000>", cmap, StringComparison.Ordinal);
        Assert.DoesNotContain("<D800>", cmap, StringComparison.Ordinal);
    }

    private static int ObjectReference(string body, string key) =>
        int.Parse(Regex.Match(body, Regex.Escape(key) + @" (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture);

    // The outline length of a glyph in a TrueType program, from its table directory and long loca table.
    private static int TrueTypeGlyphLength(byte[] font, int glyph)
    {
        static uint U32(byte[] data, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        Assert.Equal(0x00010000u, U32(font, 0));
        var tables = Enumerable.Range(0, System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4)))
            .ToDictionary(i => Encoding.ASCII.GetString(font, 12 + i * 16, 4), i => (int)U32(font, 12 + i * 16 + 8));
        Assert.Equal(1, System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(font.AsSpan(tables["head"] + 50)));
        return (int)(U32(font, tables["loca"] + (glyph + 1) * 4) - U32(font, tables["loca"] + glyph * 4));
    }

    // Where a table starts in a TrueType file that is not a collection.
    private static int TrueTypeTableOffset(byte[] font, string tag)
    {
        var count = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        var record = Enumerable.Range(0, count).Single(i => Encoding.ASCII.GetString(font, 12 + i * 16, 4) == tag);
        return (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(12 + record * 16 + 8));
    }

    // The glyph the Windows full-Unicode cmap (format 12) of a TrueType file maps a character to; 0 for none.
    private static int TrueTypeGlyphId(byte[] font, int codePoint)
    {
        static uint U32(byte[] data, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        static int U16(byte[] data, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
        var cmap = TrueTypeTableOffset(font, "cmap");
        var subtable = Enumerable.Range(0, U16(font, cmap + 2)).Select(i => cmap + 4 + i * 8)
            .Where(at => U16(font, at) == 3 && U16(font, at + 2) == 10).Select(at => cmap + (int)U32(font, at + 4)).Single();
        for (var group = 0; group < U32(font, subtable + 12); group++)
        {
            var at = subtable + 16 + group * 12;
            if (codePoint >= U32(font, at) && codePoint <= U32(font, at + 4))
                return (int)(U32(font, at + 8) + (uint)codePoint - U32(font, at));
        }
        return 0;
    }

    // Where a glyph's outline lies in a TrueType file that is not a collection, from its loca table.
    private static (int Offset, int Length) TrueTypeGlyphRange(byte[] font, int glyph)
    {
        var longLoca = System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(font.AsSpan(TrueTypeTableOffset(font, "head") + 50)) != 0;
        var loca = TrueTypeTableOffset(font, "loca");
        int Start(int id) => longLoca
            ? (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(loca + id * 4))
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(loca + id * 2)) * 2;
        return (TrueTypeTableOffset(font, "glyf") + Start(glyph), Start(glyph + 1) - Start(glyph));
    }

    private static string ExtractLiteralStrings(string content) =>
        string.Concat(Regex.Matches(content, @"\((.*?)\) Tj").Select(m => m.Groups[1].Value));

    internal static double[] SvgMatrix(XElement element)
    {
        var transform = (string)element.Attribute("transform")!;
        var match = Regex.Match(transform, @"matrix\(([^)]*)\)");
        Assert.True(match.Success, transform);
        return match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
    }

    private static double SvgTextBaselineY(XElement text) =>
        text.Attribute("transform") is not null && text.Attribute("transform")!.Value.StartsWith("matrix", StringComparison.Ordinal)
            ? SvgMatrix(text)[5]
            : double.Parse((string?)text.Attribute("y") ?? "0", CultureInfo.InvariantCulture);

    private static (double OriginX, double MaxY) SvgViewMapping(XDocument svg, double worldMinX, double worldMaxY)
    {
        // Model space: 5 mm margin around the content bounds.
        _ = svg;
        return (worldMinX - 5, worldMaxY + 5);
    }

    private static IEnumerable<CadPointD> PathPoints(string d)
    {
        foreach (Match m in PointRegex().Matches(d))
        {
            yield return new CadPointD(
                double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
        }
    }

    private static double PositiveModulo(double value, double divisor)
    {
        var result = value % divisor;
        return result < 0 ? result + divisor : result;
    }

    [GeneratedRegex(@"[ML]\s*(-?[\d.]+)[ ,](-?[\d.]+)")]
    private static partial Regex PointRegex();
}
