using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Pdf;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// Emoji sequences and colour emoji in PDF text: the GSUB ligatures and GPOS placements that make a sequence the
/// glyphs the font has for it, the COLR layers drawn in their palette colours, and a CID per glyph and text so copying
/// gives every character back. The table readers are checked on small synthetic tables, the export on the Windows fonts.
/// </summary>
public sealed partial class PdfEmojiTextTests
{
    private const int Man = 10, Zwj = 20, Woman = 30, Vs16 = 40, Family = 99;

    private static readonly string Fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
    private static readonly string EmojiFont = Path.Combine(Fonts, "seguiemj.ttf");

    // ---- GSUB, GPOS and COLR on synthetic tables ----

    [Fact]
    public void ALigatureTurnsAZwjSequenceIntoOneGlyphThatStandsForTheWholeText()
    {
        // Each emoji of a sequence was drawn on its own.
        var gsub = PdfGlyphSubstitution.TryRead(LayoutTable([("ccmp", [0])], [(4, [Ligature(Man, Family, Zwj, Woman)])]));
        Assert.NotNull(gsub);

        var glyphs = PdfLayoutTable.Shape("\U0001F468\u200D\U0001F469", Map, gsub, null);

        Assert.Equal([new PdfShapedGlyph(Family, 0, 5)], glyphs);
    }

    [Fact]
    public void LigatureMatchingPassesOverAVariationSelectorTheFontListsSequencesWithout()
    {
        // Segoe UI Emoji lists the rainbow flag as white flag, ZWJ, rainbow: the U+FE0F typed after the flag stopped the
        // ligature. The selector's text stays with the glyph.
        var gsub = PdfGlyphSubstitution.TryRead(LayoutTable([("ccmp", [0])], [(4, [Ligature(Man, Family, Zwj, Woman)])]));

        var glyphs = PdfLayoutTable.Shape("\U0001F468\uFE0F\u200D\U0001F469", Map, gsub, null);

        Assert.Equal([new PdfShapedGlyph(Family, 0, 6)], glyphs);
    }

    [Fact]
    public void AVariationSelectorNoLigatureTookIsLeftOutAndItsTextKeptWithThePreviousGlyph()
    {
        var glyphs = PdfLayoutTable.Shape("\U0001F468\uFE0F\U0001F469", Map, null, null);

        Assert.Equal([new PdfShapedGlyph(Man, 0, 3), new PdfShapedGlyph(Woman, 3, 5)], glyphs);
        Assert.Null(PdfLayoutTable.Shape("\U0001F468\U0001F600", Map, null, null)); // The font lacks U+1F600.
    }

    [Theory]
    [InlineData("ccmp", true)]
    [InlineData("liga", true)]
    [InlineData("rlig", true)]
    [InlineData("smcp", false)]
    [InlineData("dlig", false)]
    public void OnlyTheCompositionAndLigatureFeaturesAreApplied(string feature, bool applied)
    {
        var gsub = PdfGlyphSubstitution.TryRead(LayoutTable([(feature, [0])], [(4, [Ligature(Man, Family, Zwj, Woman)])]));

        List<PdfShapedGlyph> glyphs = gsub is null ? [] : PdfLayoutTable.Shape("\U0001F468\u200D\U0001F469", Map, gsub, null)!;

        Assert.Equal(applied, glyphs is [{ Glyph: Family }]);
    }

    [Fact]
    public void ChainedContextsSubstituteThePiecesOfASequenceAndPositioningSetsThemOverEachOther()
    {
        // Segoe UI Emoji draws a family as pieces: a chained context swaps the first person for its left half when a
        // joiner and a person follow, another joins the joiner and the next person into a right half, and GPOS 'dist'
        // moves the halves together.
        const int left = Man + 1, right = 31;
        var gsub = PdfGlyphSubstitution.TryRead(LayoutTable(
            [("ccmp", [0])],
            [
                (6, [ChainedContext([], [[Man]], [[Zwj], [Woman]], (0, 1)), ChainedContext([[left]], [[Zwj], [Woman]], [], (0, 2))]),
                (1, [SingleDelta([Man], 1)]),
                (4, [Ligature(Zwj, right, Woman)])
            ]));
        var gpos = PdfGlyphPositioning.TryRead(LayoutTable(
            [("dist", [0]), ("kern", [2])],
            [
                (8, [ChainedContext([], [[left]], [[right]], (0, 1))]),
                (1, [SinglePosition([left], xPlacement: 100, xAdvance: -50)]),
                (1, [SinglePosition([right], xPlacement: 7, xAdvance: 7)])
            ]));
        Assert.NotNull(gsub);
        Assert.NotNull(gpos);

        var glyphs = PdfLayoutTable.Shape("\U0001F468\u200D\U0001F469", Map, gsub, gpos);

        Assert.Equal([new PdfShapedGlyph(left, 0, 2) { XPlacement = 100, XAdvance = -50 }, new PdfShapedGlyph(right, 2, 5)], glyphs);
    }

    [Fact]
    public void AMalformedLayoutTableLeavesTheGlyphsAsMapped()
    {
        var table = LayoutTable([("ccmp", [0])], [(4, [Ligature(Man, Family, Zwj, Woman)])]);
        // The ligature subtable is cut off: the lookup reads past the end of the table.
        var gsub = PdfGlyphSubstitution.TryRead(table[..^6]);
        Assert.NotNull(gsub);
        var glyphs = new List<PdfShapedGlyph> { new(Man, 0, 2), new(Zwj, 2, 3), new(Woman, 3, 5) };

        Assert.False(gsub.Apply(glyphs));

        Assert.Equal([Man, Zwj, Woman], glyphs.Select(g => g.Glyph));
        Assert.Null(PdfGlyphSubstitution.TryRead(table[..12]));
        Assert.Null(PdfGlyphSubstitution.TryRead([]));
    }

    [Fact]
    public void ColourLayersComeWithTheirPaletteColoursAndNoneForTheForeground()
    {
        // Base glyph 5: glyph 6 in palette entry 1, then glyph 7 in the text's colour. Base glyph 9 names an entry the
        // palette does not have.
        var colr = ColrTable([(5, [(6, 1), (7, 0xFFFF)]), (9, [(8, 3)])]);
        var cpal = CpalTable([CadColor.FromArgb(255, 10, 20, 30), CadColor.FromArgb(128, 200, 100, 50)]);

        var glyphs = PdfColorGlyphs.TryRead(Reader(colr), Reader(cpal));

        Assert.NotNull(glyphs);
        Assert.Equal([new PdfColorLayer(6, CadColor.FromArgb(128, 200, 100, 50)), new PdfColorLayer(7, null)], glyphs.GetLayers(5) ?? []);
        Assert.Null(glyphs.GetLayers(4));
        Assert.Null(glyphs.GetLayers(9));
        Assert.Null(PdfColorGlyphs.TryRead(Reader(colr[..20]), Reader(cpal)));
    }

    // ---- Segoe UI Emoji ----

    [Theory]
    [InlineData("\U0001F44D\U0001F3FD")] // Skin tone.
    [InlineData("1\uFE0F\u20E3")] // Keycap.
    [InlineData("#\uFE0F\u20E3")]
    [InlineData("\U0001F3F3\uFE0F\u200D\U0001F308")] // Rainbow flag.
    [InlineData("\u2764\uFE0F\u200D\U0001F525")] // Heart on fire.
    [InlineData("\U0001F469\U0001F3FD\u200D\U0001F4BB")] // Woman technologist, medium skin tone.
    public void SegoeUiEmojiShapesASequenceIntoOneColourGlyph(string sequence)
    {
        Assert.SkipUnless(File.Exists(EmojiFont), "Needs the Windows font Segoe UI Emoji.");
        using var font = PdfTrueTypeFont.TryOpen(EmojiFont);
        Assert.NotNull(font);

        var glyph = Assert.Single(font.Shape(sequence) ?? []);

        Assert.Equal((0, sequence.Length), (glyph.Start, glyph.End));
        Assert.NotNull(font.GetColorLayers(glyph.Glyph));
    }

    [Theory]
    [InlineData("\U0001F468\u200D\U0001F469\u200D\U0001F467")] // Family: man, woman, girl.
    [InlineData("\U0001F9D1\U0001F3FB\u200D\U0001F91D\u200D\U0001F9D1\U0001F3FF")] // People holding hands, two skin tones.
    [InlineData("\U0001F468\U0001F3FB\u200D\u2764\uFE0F\u200D\U0001F468\U0001F3FF")] // Couple with heart, two skin tones.
    public void SegoeUiEmojiSetsThePiecesOfAFamilyOrCoupleOverEachOther(string sequence)
    {
        // Segoe UI Emoji draws these as pieces its GPOS 'dist' feature moves together; drawn at their own advances they
        // stood apart, a couple two emoji wide.
        Assert.SkipUnless(File.Exists(EmojiFont), "Needs the Windows font Segoe UI Emoji.");
        using var font = PdfTrueTypeFont.TryOpen(EmojiFont);
        var widths = PdfTrueTypeFont.TryReadAdvanceWidths(EmojiFont);
        Assert.NotNull(font);
        Assert.NotNull(widths);

        var glyphs = font.Shape(sequence);

        Assert.NotNull(glyphs);
        Assert.True(glyphs.Count > 1);
        Assert.Contains(glyphs, g => g.XPlacement != 0 || g.XAdvance != 0);
        Assert.True(widths.TryMeasureCluster(sequence, out var ems));
        Assert.InRange(ems, 0.9, 2812 / 2048.0 + 1e-9);
    }

    // ---- PDF export ----

    [Fact]
    public void PdfDrawsAnEmojiSequenceAsTheFontsGlyphsAndGivesItsTextBackWhole()
    {
        // A family was three emoji in a row, a skin tone a swatch after the hand, a keycap a digit and a box; copying
        // gave the code points of whichever glyphs were drawn.
        Assert.SkipUnless(File.Exists(EmojiFont), "Needs the Windows font Segoe UI Emoji.");
        string[] sequences = ["\U0001F468\u200D\U0001F469\u200D\U0001F467", "\U0001F44D\U0001F3FD", "1\uFE0F\u20E3"];
        var doc = CadDocument.Create("sequences");
        doc.AddText(string.Join(" ", sequences), new(0, 0), 5);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [EmojiFont] });

        var content = pdf.PageContents()[0];
        var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
        var toUnicode = ToUnicode(pdf, type0);
        foreach (var sequence in sequences)
        {
            // One marked-content span gives the sequence, and one CID of the font maps back to all of it (ZWJ and
            // variation selector included) as a multi-unit bfchar.
            Assert.Contains($"/Span << /ActualText <FEFF{Hex(sequence)}>>> BDC", content, StringComparison.Ordinal);
            Assert.Single(toUnicode, entry => entry.Value == sequence);
        }
        Assert.Equal(3, Regex.Count(content, "BDC"));
        Assert.Equal(3, Regex.Count(content, "EMC"));
        Assert.DoesNotContain("(1)", content, StringComparison.Ordinal);
        Assert.DoesNotContain("/C1", content, StringComparison.Ordinal);
        Assert.Contains("( ) Tj", content, StringComparison.Ordinal);
    }

    [Fact]
    public void PdfDrawsAColourEmojiAsItsLayersInTheirPaletteColoursStackedAtOnePosition()
    {
        // Emoji were black-and-white outlines in the text's colour.
        Assert.SkipUnless(File.Exists(EmojiFont), "Needs the Windows font Segoe UI Emoji.");
        using var font = PdfTrueTypeFont.TryOpen(EmojiFont);
        Assert.NotNull(font);
        var baseGlyph = font.MapGlyph(0x1F600);
        var layers = font.GetColorLayers(baseGlyph);
        Assert.NotNull(layers);
        var doc = CadDocument.Create("colour");
        doc.AddText("A\U0001F600B", new(0, 0), 5);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [EmojiFont] });

        var content = pdf.PageContents()[0];
        var span = Regex.Match(content, @"/Span << /ActualText <FEFFD83DDE00>>> BDC (.*?) EMC").Groups[1].Value;
        var drawn = Regex.Matches(span, @"(?:([\d.]+) ([\d.]+) ([\d.]+) rg )?<([0-9A-F]{4})> Tj").ToArray();
        var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
        var gids = CidToGid(pdf, type0);
        var widths = Widths(pdf, type0);
        Assert.Equal(layers.Length, drawn.Length);
        var textColor = Regex.Match(content, @"q (\S+) (\S+) (\S+) rg BT").Groups;
        var fill = (Number(textColor[1].Value), Number(textColor[2].Value), Number(textColor[3].Value));
        for (var i = 0; i < layers.Length; i++)
        {
            var cid = int.Parse(drawn[i].Groups[4].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Assert.Equal(layers[i].Glyph, gids[cid]);
            if (drawn[i].Groups[1].Success)
                fill = (Number(drawn[i].Groups[1].Value), Number(drawn[i].Groups[2].Value), Number(drawn[i].Groups[3].Value));
            var color = layers[i].Color!.Value;
            Assert.Equal((color.R / 255.0, color.G / 255.0, color.B / 255.0), fill, (a, b) =>
                Math.Abs(a.Item1 - b.Item1) < 1e-3 && Math.Abs(a.Item2 - b.Item2) < 1e-3 && Math.Abs(a.Item3 - b.Item3) < 1e-3);
            // Every layer but the top one advances nothing, so they stack whatever the text matrix; the top one carries
            // the emoji's advance and its text.
            var top = i == layers.Length - 1;
            Assert.Equal(top ? Math.Round(font.Advance(baseGlyph) * 1000.0 / font.UnitsPerEm) : 0, widths[cid]);
            Assert.Equal(top, ToUnicode(pdf, type0).ContainsKey(cid));
        }
        // The text's own colour comes back for what follows.
        Assert.Matches(@"EMC /F1 [\d.]+ Tf \(B\) Tj", content);
        Assert.EndsWith($"{textColor[1].Value} {textColor[2].Value} {textColor[3].Value} rg ", Regex.Match(content, @"BDC .*? EMC").Value[..^"EMC".Length]);
    }

    [Fact]
    public void PdfKeepsTheLayersOfAColourEmojiTogetherInRotatedAndMirroredText()
    {
        Assert.SkipUnless(File.Exists(EmojiFont), "Needs the Windows font Segoe UI Emoji.");
        var doc = CadDocument.Create("mirrored");
        var block = doc.CreateBlockDefinition("Mirror", CadPointD.Origin);
        var text = doc.AddText("\U0001F600", new(0, 0), 5, rotationRadians: 0.6);
        doc.MoveEntityToBlock(text.Id, block);
        doc.AddBlockReference(block, new(50, 0), scaleX: -1, scaleY: 1);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [EmojiFont] });

        var content = pdf.PageContents()[0];
        // One text matrix, mirrored (a negative determinant), and nothing but colours between the layers.
        var matrix = Regex.Match(content, @"BT\n(\S+) (\S+) (\S+) (\S+) \S+ \S+ Tm").Groups;
        Assert.True(Number(matrix[1].Value) * Number(matrix[4].Value) - Number(matrix[2].Value) * Number(matrix[3].Value) < 0);
        var span = Regex.Match(content, @"BDC (.*?) EMC").Groups[1].Value;
        Assert.Matches(@"^(?:(?:[\d.]+ [\d.]+ [\d.]+ rg )?<[0-9A-F]{4}> Tj ?)+(?:[\d.]+ [\d.]+ [\d.]+ rg)?$", span);
        Assert.Single(Regex.Matches(content, " Tm"));
    }

    [Fact]
    public void PdfDrawsAForegroundLayerInTheTextsColour()
    {
        // Palette index 0xFFFF is the text's colour; Segoe UI Emoji has no such layer, so a copy is given one.
        Assert.SkipUnless(File.Exists(EmojiFont), "Needs the Windows font Segoe UI Emoji.");
        var directory = Directory.CreateTempSubdirectory("d2cad-font-");
        try
        {
            var bytes = File.ReadAllBytes(EmojiFont);
            int glyph;
            using (var font = PdfTrueTypeFont.TryOpen(EmojiFont))
                glyph = font!.MapGlyph(0x1F600);
            var colr = TableOffset(bytes, "COLR");
            var bases = colr + (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(colr + 4));
            var record = Enumerable.Range(0, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(colr + 2)))
                .Select(i => bases + i * 6).Single(at => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at)) == glyph);
            var firstLayer = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(record + 2));
            var layerRecord = colr + (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(colr + 8)) + firstLayer * 4;
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(layerRecord + 2), 0xFFFF);
            var patched = Path.Combine(directory.FullName, "patched.ttf");
            File.WriteAllBytes(patched, bytes);
            var doc = CadDocument.Create("foreground");
            var style = doc.CreateGraphicStyle("Blue", CadColor.FromRgb(0, 0, 255), new CadLineWeight(0.25), LineTypeId.Continuous);
            doc.AddText("\U0001F600", new(0, 0), 5, graphicStyleId: style);

            var content = VectorExportFidelityReviewTests.ExportPdf(
                doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [patched] }).PageContents()[0];

            // The bottom layer is drawn without a colour of its own: in the text's blue, set before BT.
            Assert.Matches(@"0 0 1 rg BT\n.*BDC <0001> Tj [\d.]+ [\d.]+ [\d.]+ rg <0002> Tj", content);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void PdfDrawsAnEmojiWithTheTextPresentationSelectorInBlackAndWhite()
    {
        Assert.SkipUnless(File.Exists(EmojiFont), "Needs the Windows font Segoe UI Emoji.");
        var doc = CadDocument.Create("text presentation");
        doc.AddText("\U0001F600\uFE0E", new(0, 0), 5);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [EmojiFont] });

        var content = pdf.PageContents()[0];
        Assert.Matches(@"/E1 [\d.]+ Tf <0001> Tj", content);
        Assert.DoesNotContain(" rg <", content, StringComparison.Ordinal);
        var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
        Assert.Equal("\U0001F600\uFE0E", ToUnicode(pdf, type0)[1]);
    }

    [Fact]
    public void PdfGivesEachCharacterAGlyphSharesItsOwnCidSoBothCopyBack()
    {
        // Meiryo draws U+233CC and U+2F8DB with one glyph; drawn by glyph id, the ToUnicode map could give that glyph
        // only one of them, so the other was copied as the wrong character.
        var meiryo = Path.Combine(Fonts, "meiryo.ttc");
        Assert.SkipUnless(File.Exists(meiryo), "Needs the Windows font Meiryo.");
        int shared;
        using (var font = PdfTrueTypeFont.TryOpen(meiryo))
        {
            shared = font!.MapGlyph(0x233CC);
            Assert.Equal(shared, font.MapGlyph(0x2F8DB));
        }
        var doc = CadDocument.Create("shared glyph");
        doc.AddText("\U000233CC\U0002F8DB\U000233CC", new(0, 0), 5);

        foreach (var compress in new[] { false, true })
        {
            var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: compress) { FallbackFontFiles = [meiryo] });

            Assert.Contains("/E1 3.9 Tf <000100020001> Tj", pdf.PageContents()[0], StringComparison.Ordinal);
            var type0 = Assert.Single(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/Subtype /Type0", StringComparison.Ordinal));
            Assert.Equal([0, shared, shared], CidToGid(pdf, type0));
            Assert.Equal(new Dictionary<int, string> { [1] = "\U000233CC", [2] = "\U0002F8DB" }, ToUnicode(pdf, type0));
            Assert.Equal(new Dictionary<int, double> { [1] = 1000, [2] = 1000 }, Widths(pdf, type0));
        }
    }

    [Fact]
    public void PdfKeepsALetterOrIdeographWithAVariationSelectorBeyondTheBmpInItsOwnFont()
    {
        // The cluster has a surrogate pair, but an ideographic variation selector is no reason to draw the character it
        // follows from an embedded fallback font instead of Helvetica or the CJK font.
        var meiryo = Path.Combine(Fonts, "meiryo.ttc");
        Assert.SkipUnless(File.Exists(meiryo), "Needs the Windows font Meiryo.");
        var doc = CadDocument.Create("variation selectors");
        doc.AddText("C\U000E0100\U0000845B\U000E0100", new(0, 0), 5);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [meiryo] });

        Assert.Matches(@"/F1 [\d.]+ Tf \(C\) Tj /C1 [\d.]+ Tf <845B> Tj", pdf.PageContents()[0]);
        Assert.DoesNotContain("/FontFile2", pdf.Text, StringComparison.Ordinal);
    }

    // ---- helpers ----

    private static int Map(int codePoint) => codePoint switch
    {
        0x1F468 => Man,
        0x200D => Zwj,
        0x1F469 => Woman,
        0xFE0F => Vs16,
        _ => 0
    };

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private static string Hex(string text) => string.Concat(text.Select(c => ((int)c).ToString("X4", CultureInfo.InvariantCulture)));

    private static string DescendantFont(PdfTestFile pdf, string type0) =>
        pdf.Body(int.Parse(Regex.Match(type0, @"/DescendantFonts \[(\d+) 0 R\]").Groups[1].Value, CultureInfo.InvariantCulture));

    /// <summary>The glyph of each CID, from the descendant font's CIDToGIDMap stream.</summary>
    internal static int[] CidToGid(PdfTestFile pdf, string type0)
    {
        var map = pdf.StreamData(int.Parse(Regex.Match(DescendantFont(pdf, type0), @"/CIDToGIDMap (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture));
        return Enumerable.Range(0, map.Length / 2).Select(cid => (int)BinaryPrimitives.ReadUInt16BigEndian(map.AsSpan(cid * 2))).ToArray();
    }

    /// <summary>The text of each CID the font's ToUnicode map has a bfchar entry for.</summary>
    internal static Dictionary<int, string> ToUnicode(PdfTestFile pdf, string type0)
    {
        var cmap = Encoding.ASCII.GetString(pdf.StreamData(int.Parse(Regex.Match(type0, @"/ToUnicode (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture)));
        var entries = string.Concat(Regex.Matches(cmap, @"beginbfchar\n(.*?)endbfchar", RegexOptions.Singleline).Select(m => m.Groups[1].Value));
        return Regex.Matches(entries, @"<([0-9A-F]{4})> <([0-9A-F]+)>\n").ToDictionary(
            m => int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            m => new string(m.Groups[2].Value.Chunk(4).Select(unit => (char)int.Parse(unit, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray()));
    }

    /// <summary>The width of each CID from the descendant font's W array, written as one run from CID 1.</summary>
    private static Dictionary<int, double> Widths(PdfTestFile pdf, string type0)
    {
        var w = Regex.Match(DescendantFont(pdf, type0), @"/W \[1 \[([^\]]*)\]\]").Groups[1].Value;
        return w.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((value, i) => (Cid: i + 1, Width: Number(value)))
            .ToDictionary(e => e.Cid, e => e.Width);
    }

    private static int TableOffset(byte[] font, string tag)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        var record = Enumerable.Range(0, count).Single(i => Encoding.ASCII.GetString(font, 12 + i * 16, 4) == tag);
        return (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(12 + record * 16 + 8));
    }

    private static Func<long, int, byte[]> Reader(byte[] table) => (offset, count) =>
        offset >= 0 && count >= 0 && offset + count <= table.Length
            ? table.AsSpan((int)offset, count).ToArray()
            : throw new InvalidDataException("Outside the table.");

    // A GSUB or GPOS table: one DFLT script whose default language system uses every feature, the features with the
    // lookups they name, and each lookup's type and subtables (offsets inside a subtable relative to its start).
    private static byte[] LayoutTable((string Tag, int[] Lookups)[] features, (int Type, byte[][] Subtables)[] lookups)
    {
        var w = new TableWriter();
        w.U16(1);
        w.U16(0);
        var scriptListAt = w.Reserve();
        var featureListAt = w.Reserve();
        var lookupListAt = w.Reserve();
        w.Patch(scriptListAt, w.Position);
        w.U16(1);
        w.Tag("DFLT");
        w.U16(8);
        w.U16(4); // Default language system right after the script table.
        w.U16(0);
        w.U16(0);
        w.U16(0xFFFF);
        w.U16(features.Length);
        for (var i = 0; i < features.Length; i++)
            w.U16(i);
        var featureList = w.Position;
        w.Patch(featureListAt, featureList);
        w.U16(features.Length);
        var featureOffsets = features.Select(f =>
        {
            w.Tag(f.Tag);
            return w.Reserve();
        }).ToArray();
        for (var i = 0; i < features.Length; i++)
        {
            w.Patch(featureOffsets[i], w.Position - featureList);
            w.U16(0);
            w.U16(features[i].Lookups.Length);
            foreach (var lookup in features[i].Lookups)
                w.U16(lookup);
        }
        var lookupList = w.Position;
        w.Patch(lookupListAt, lookupList);
        w.U16(lookups.Length);
        var lookupOffsets = lookups.Select(_ => w.Reserve()).ToArray();
        for (var i = 0; i < lookups.Length; i++)
        {
            var lookup = w.Position;
            w.Patch(lookupOffsets[i], lookup - lookupList);
            w.U16(lookups[i].Type);
            w.U16(0);
            w.U16(lookups[i].Subtables.Length);
            var subtableOffsets = lookups[i].Subtables.Select(_ => w.Reserve()).ToArray();
            for (var k = 0; k < subtableOffsets.Length; k++)
            {
                w.Patch(subtableOffsets[k], w.Position - lookup);
                w.Bytes(lookups[i].Subtables[k]);
            }
        }
        return w.ToArray();
    }

    private static byte[] Coverage(params int[] glyphs)
    {
        var w = new TableWriter();
        w.U16(1);
        w.U16(glyphs.Length);
        foreach (var glyph in glyphs.Order())
            w.U16(glyph);
        return w.ToArray();
    }

    // Ligature substitution format 1 with one ligature: first followed by components becomes ligature.
    private static byte[] Ligature(int first, int ligature, params int[] components)
    {
        var w = new TableWriter();
        w.U16(1);
        var coverageAt = w.Reserve();
        w.U16(1);
        w.U16(8);
        w.U16(1); // The ligature set: one ligature, right after it.
        w.U16(4);
        w.U16(ligature);
        w.U16(components.Length + 1);
        foreach (var component in components)
            w.U16(component);
        w.Patch(coverageAt, w.Position);
        w.Bytes(Coverage(first));
        return w.ToArray();
    }

    private static byte[] SingleDelta(int[] glyphs, int delta)
    {
        var w = new TableWriter();
        w.U16(1);
        w.U16(6);
        w.U16(delta & 0xFFFF);
        w.Bytes(Coverage(glyphs));
        return w.ToArray();
    }

    // Single positioning format 1 with XPlacement and XAdvance.
    private static byte[] SinglePosition(int[] glyphs, int xPlacement, int xAdvance)
    {
        var w = new TableWriter();
        w.U16(1);
        w.U16(10);
        w.U16(0x0005);
        w.U16(xPlacement & 0xFFFF);
        w.U16(xAdvance & 0xFFFF);
        w.Bytes(Coverage(glyphs));
        return w.ToArray();
    }

    // Chained context format 3: a coverage per backtrack (nearest first), input and lookahead glyph, and the nested
    // lookups to apply at input positions.
    private static byte[] ChainedContext(int[][] backtrack, int[][] input, int[][] lookahead, params (int Sequence, int Lookup)[] records)
    {
        var w = new TableWriter();
        w.U16(3);
        var offsets = new List<(int At, int[] Glyphs)>();
        foreach (var part in new[] { backtrack, input, lookahead })
        {
            w.U16(part.Length);
            foreach (var glyphs in part)
                offsets.Add((w.Reserve(), glyphs));
        }
        w.U16(records.Length);
        foreach (var (sequence, lookup) in records)
        {
            w.U16(sequence);
            w.U16(lookup);
        }
        foreach (var (at, glyphs) in offsets)
        {
            w.Patch(at, w.Position);
            w.Bytes(Coverage(glyphs));
        }
        return w.ToArray();
    }

    private static byte[] ColrTable((int Glyph, (int Glyph, int Palette)[] Layers)[] bases)
    {
        var w = new TableWriter();
        var layerCount = bases.Sum(b => b.Layers.Length);
        w.U16(0);
        w.U16(bases.Length);
        w.U32(14);
        w.U32(14 + bases.Length * 6);
        w.U16(layerCount);
        var first = 0;
        foreach (var (glyph, layers) in bases)
        {
            w.U16(glyph);
            w.U16(first);
            w.U16(layers.Length);
            first += layers.Length;
        }
        foreach (var (glyph, palette) in bases.SelectMany(b => b.Layers))
        {
            w.U16(glyph);
            w.U16(palette);
        }
        return w.ToArray();
    }

    private static byte[] CpalTable(CadColor[] palette)
    {
        var w = new TableWriter();
        w.U16(0);
        w.U16(palette.Length);
        w.U16(1);
        w.U16(palette.Length);
        w.U32(14);
        w.U16(0);
        foreach (var color in palette)
            w.Bytes([color.B, color.G, color.R, color.A]);
        return w.ToArray();
    }

    private sealed class TableWriter
    {
        private readonly List<byte> _bytes = [];

        public int Position => _bytes.Count;

        public void U16(int value)
        {
            _bytes.Add((byte)(value >> 8));
            _bytes.Add((byte)value);
        }

        public void U32(int value)
        {
            U16(value >>> 16);
            U16(value & 0xFFFF);
        }

        public void Tag(string tag) => _bytes.AddRange(Encoding.ASCII.GetBytes(tag));

        public void Bytes(byte[] bytes) => _bytes.AddRange(bytes);

        public int Reserve()
        {
            var at = Position;
            U16(0);
            return at;
        }

        // An offset relative to the start of what this writer writes.
        public void Patch(int at, int value)
        {
            _bytes[at] = (byte)(value >> 8);
            _bytes[at + 1] = (byte)value;
        }

        public byte[] ToArray() => [.. _bytes];
    }
}
