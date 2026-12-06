using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Pdf;

namespace Direct2dCad.IO.Tests;

/// <summary>TEXT control codes, MTEXT placement and formatting, and HATCH pattern definitions in DXF exchange.</summary>
public sealed class DxfTextAndHatchFidelityTests(ITestOutputHelper output)
{
    // Imported text has no style, so it is laid out in Meiryo: 1.5 em per line at an em of CadText.FontSizeScale heights.
    private const double LinePitch = 1.5 * CadText.FontSizeScale;

    [Fact]
    public async Task TextControlCodesBecomeTheCharactersTheyStandFor()
    {
        var entities =
            "0\nTEXT\n8\n0\n10\n0\n20\n0\n30\n0\n40\n2.5\n1\n%%c50 %%D45 %%p0.1 100%%% %%065%%uB%%U%%O%%k %%x %%12\n" +
            "0\nMTEXT\n8\n0\n10\n0\n20\n50\n30\n0\n40\n2.5\n71\n7\n1\n{\\H1.2x;%%C20}\\P%%d%%P\n";

        var result = await ImportAsync(Dxf(entities));

        var texts = result.Document.Entities.Values.OfType<CadText>().OrderBy(t => t.Position.Y).ToArray();
        Assert.Equal(2, texts.Length);
        Assert.Equal("\u00D850 \u00B045 \u00B10.1 100% AB %%x %%12", texts[0].Text);
        Assert.Equal("\u00D820\n\u00B0\u00B1", texts[1].Text);
    }

    [Fact]
    public async Task TextWithPercentSignsReadsBackAsWritten()
    {
        // Now that "%%" starts a control code on import, the export has to keep a literal one from becoming one.
        var document = CadDocument.Create("percent");
        const string content = "%%c is 100%% literal, 5% is %%%";
        document.AddText(content, new(0, 0), 2.5);

        await WithExport(document, async path =>
        {
            Assert.Equal("%%%%%%c is 100%%%%%% literal, 5% is %%%%%%%%%", Value(Assert.Single(ReadRecords(path), r => r.Type == "TEXT"), 1));
            Assert.Equal(content, Assert.Single((await new CadDxfStorage().ImportAsync(path)).Document.Entities.Values.OfType<CadText>()).Text);
        });
    }

    [Theory]
    [InlineData(1, 0, 1)]
    [InlineData(2, .5, 1)]
    [InlineData(3, 1, 1)]
    [InlineData(4, 0, .5)]
    [InlineData(5, .5, .5)]
    [InlineData(6, 1, .5)]
    [InlineData(7, 0, 0)]
    [InlineData(8, .5, 0)]
    [InlineData(9, 1, 0)]
    public async Task MTextAttachmentPointSitsOnThatPointOfTheWholeBlock(int attachment, double across, double up)
    {
        // The model anchors text at the bottom left of its block with the lines stacked upwards, so a five-line MTEXT
        // attached at the top must start five lines, not one, below its insertion point; the offset turns with the text.
        const double height = 2.5;
        var mtext = $"0\nMTEXT\n8\n0\n10\n100\n20\n200\n30\n0\n40\n2.5\n71\n{attachment}\n11\n0.8660254037844387\n21\n0.5\n31\n0\n" +
            "1\nABCD\\PABCD\\PABCD\\PABCD\\PABCD\n";

        var text = Assert.Single((await ImportAsync(Dxf(mtext))).Document.Entities.Values.OfType<CadText>());

        Assert.Equal(Math.PI / 6, text.RotationRadians, 12);
        var offset = new CadPointD(100, 200) - text.Position;
        var cos = Math.Cos(text.RotationRadians);
        var sin = Math.Sin(text.RotationRadians);
        var blockWidth = CadDxfStorage.EstimateTextWidth("ABCD", height); // The width the app draws the line at.
        var blockHeight = 5 * height * LinePitch;
        Assert.Equal(across * blockWidth, offset.X * cos + offset.Y * sin, 9);
        Assert.Equal(up * blockHeight, offset.Y * cos - offset.X * sin, 9);
    }

    [Theory]
    [InlineData(8, .5, "")]
    [InlineData(9, 1, "")]
    [InlineData(8, .5, "42\n20\n")]
    [InlineData(9, 1, "42\n20\n")]
    [InlineData(9, 1, "42\n5\n")]
    [InlineData(8, .5, "41\n100\n42\n20\n")]
    [InlineData(9, 1, "41\n100\n42\n20\n")]
    public async Task CentredAndRightAlignedMTextAnchorByTheWidthThisAppDrawsWhateverGroup42Says(int attachment, double across, string groups)
    {
        // Group 42 is the width the writer laid the text out at in its own font: AutoCAD's 20 for "SCALE 1:50" put the
        // end of the line drawn here in Meiryo (about 11.3 wide) 8.7 units short of the insertion point. The reference
        // rectangle (41) does not move a line justified inside it by the attachment point.
        var text = await ImportMTextAsync(attachment, "SCALE 1:50", groups);

        Assert.Equal("SCALE 1:50", text.Text);
        Assert.Equal(100 - across * CadDxfStorage.EstimateTextWidth("SCALE 1:50", 2.5), text.Position.X, 9);
        Assert.Equal(200, text.Position.Y, 9);
    }

    [Theory]
    [InlineData(8, .5, "")]
    [InlineData(9, 1, "")]
    [InlineData(8, .5, "41\n100\n")]
    [InlineData(9, 1, "41\n100\n")]
    public async Task CentredAndRightAlignedMTextCountWideCharactersAsAWholeEm(int attachment, double across, string rectangle)
    {
        // The renderer draws imported text in Meiryo at an em of CadText.FontSizeScale heights: kana and ideographs (one
        // of them a surrogate pair) advance a whole em.
        const double em = 2.5 * CadText.FontSizeScale;
        foreach (var (content, width) in new[] { ("漢字かな", 4 * em), ("AB𠮟る", CadDxfStorage.EstimateTextWidth("AB", 2.5) + 2 * em) })
        {
            var text = await ImportMTextAsync(attachment, content, rectangle);

            Assert.Equal(content, text.Text);
            Assert.Equal(100 - across * width, text.Position.X, 9);
        }
    }

    [Fact]
    public void ImportedTextIsMeasuredWithMeiryosOwnAdvanceWidths()
    {
        // Every Latin letter was 0.6 em: "iiii" is a quarter of that in Meiryo and "WWWW" two thirds more.
        var meiryo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "meiryo.ttc");
        Assert.SkipUnless(File.Exists(meiryo), "Needs the Windows font Meiryo.");
        const double oneEm = 1 / CadText.FontSizeScale; // The height whose em is one unit.

        Assert.Equal(4 * 520 / 2048.0, CadDxfStorage.EstimateTextWidth("iiii", oneEm), 9);
        Assert.Equal(4 * 2051 / 2048.0, CadDxfStorage.EstimateTextWidth("WWWW", oneEm), 9);
        Assert.Equal(11862 / 2048.0, CadDxfStorage.EstimateTextWidth("SCALE 1:50", oneEm), 9);
        Assert.Equal(4.0, CadDxfStorage.EstimateTextWidth("○※①■", oneEm), 9);
        // Joiners, variation selectors and the soft hyphen are drawn as nothing, whatever the font's glyph for them.
        Assert.Equal(CadDxfStorage.EstimateTextWidth("ab", oneEm), CadDxfStorage.EstimateTextWidth("a­‍b️", oneEm), 12);
    }

    [Theory]
    [InlineData("○※①→■", 5)] // East Asian Ambiguous symbols Meiryo draws a whole em wide.
    [InlineData("😀👍", 2)] // Emoji.
    [InlineData("漢字かなｶ", 4.6)] // Halfwidth katakana stays narrow.
    [InlineData(" \t", .68)] // Spaces and tabs about a third of an em.
    [InlineData("a­b‍️c\U000E0001", 1.8)] // Default-ignorable characters take no room.
    public void WithoutMeiryoTheWidthIsEstimatedPerCharacter(string line, double ems)
    {
        Assert.Equal(ems, CadDxfStorage.EstimateTextWidth(line, 1 / CadText.FontSizeScale, font: null), 9);
    }

    [Fact]
    public void ImportedEmojiAreMeasuredInTheFontTheRendererFallsBackTo()
    {
        // Meiryo has no emoji, so DirectWrite draws them in Segoe UI Emoji, 2812/2048 em wide, where a whole em (or, for
        // the star, a narrow 0.6) was counted; a skin tone or a couple of two skin tones is one emoji wide, not two.
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        Assert.SkipUnless(File.Exists(Path.Combine(fonts, "meiryo.ttc")) && File.Exists(Path.Combine(fonts, "seguiemj.ttf")),
            "Needs the Windows fonts Meiryo and Segoe UI Emoji.");
        const double oneEm = 1 / CadText.FontSizeScale;
        const double emoji = 2812 / 2048.0;

        Assert.Equal(emoji, CadDxfStorage.EstimateTextWidth("\U0001F600", oneEm), 9);
        Assert.Equal(emoji, CadDxfStorage.EstimateTextWidth("\U00002B50", oneEm), 9); // A star of the BMP Meiryo lacks.
        Assert.Equal(emoji, CadDxfStorage.EstimateTextWidth("\U0001F44D\U0001F3FD", oneEm), 9);
        Assert.Equal(emoji, CadDxfStorage.EstimateTextWidth("\U0001F9D1\U0001F3FB\U0000200D\U0001F91D\U0000200D\U0001F9D1\U0001F3FF", oneEm), 9);
        Assert.Equal(CadDxfStorage.EstimateTextWidth("AB", oneEm) + 2 * emoji, CadDxfStorage.EstimateTextWidth("A\U0001F600B\U0001F600", oneEm), 9);
    }

    [Theory]
    [InlineData("A", 0.5)] // Meiryo has it.
    [InlineData("\U0001F600", 1.37)] // An emoji: Segoe UI Emoji before Segoe UI Symbol.
    [InlineData("\U00002B50", 1.37)] // A BMP character drawn as emoji by default, too.
    [InlineData("\U00002B60", 0.8)] // Another symbol: Segoe UI Symbol first.
    [InlineData("\U0001F680", 0.9)] // An emoji only the symbol font has.
    [InlineData("Z", 0.6)] // No font has it: estimated.
    public void WhatMeiryoLacksIsMeasuredInTheFontDirectWriteFallsBackTo(string text, double ems)
    {
        var fonts = new CadDxfStorage.TextWidthFonts(
            Font(('A', 500)),
            Font((0x1F600, 1370), (0x2B50, 1370), (0x2B60, 1370)),
            Font((0x1F600, 1000), (0x2B50, 900), (0x2B60, 800), (0x1F680, 900)));

        Assert.Equal(ems, CadDxfStorage.EstimateTextWidth(text, 1 / CadText.FontSizeScale, fonts), 9);
    }

    // A font whose glyph i + 1 draws the i-th character with the given advance, at 1000 units per em.
    private static TrueTypeAdvanceWidths Font(params (int CodePoint, int Advance)[] glyphs)
    {
        var groups = glyphs.Select((glyph, i) => (glyph.CodePoint, Glyph: i + 1)).OrderBy(g => g.CodePoint)
            .SelectMany(g => new[] { (uint)g.CodePoint, (uint)g.CodePoint, (uint)g.Glyph }).ToArray();
        var hmtx = new byte[(glyphs.Length + 1) * 4];
        for (var i = 0; i < glyphs.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan((i + 1) * 4), (ushort)glyphs[i].Advance);
        return new TrueTypeAdvanceWidths(groups, hmtx, glyphs.Length + 1, glyphs.Length + 1, 1000);
    }

    [Theory]
    [InlineData("漢字漢字。", "漢字漢字", "漢字漢\n字。")] // A full stop does not start a line: the break moves one character back.
    [InlineData("漢字漢字、漢字", "漢字漢字", "漢字漢\n字、漢字")] // Nor does a comma.
    [InlineData("漢字「漢字」", "漢字「", "漢字\n「漢\n字」")] // An opening bracket does not end a line, a closing one not start it.
    [InlineData("キャンプ", "キ", "キャ\nン\nプ")] // A small kana with nothing to move back to hangs past the edge.
    [InlineData("コーヒー", "コ", "コー\nヒー")] // So does the prolonged sound mark, at the end of the text too.
    [InlineData("ABCD)", "ABCD", "ABC\nD)")] // Inside a word too.
    [InlineData("AB(AB", "AB(", "AB\n(AB")]
    public async Task MTextWrapsByJapaneseLineBreakingRules(string content, string fits, string expected)
    {
        // Lines were broken wherever the rectangle was full, so one could start with 。 or a small kana and end with 「.
        var rectangle = CadDxfStorage.EstimateTextWidth(fits, 2.5) * 1.001;

        var text = await ImportMTextAsync(7, content, $"41\n{rectangle.ToString("R", CultureInfo.InvariantCulture)}\n");

        Assert.Equal(expected, text.Text);
    }

    [Theory]
    [InlineData(1, 0, 1)]
    [InlineData(2, .5, 1)]
    [InlineData(3, 1, 1)]
    [InlineData(5, .5, .5)]
    [InlineData(7, 0, 0)]
    [InlineData(9, 1, 0)]
    public async Task MTextWrapsToItsReferenceRectangleAndIsPlacedByItsWrappedLines(int attachment, double across, double up)
    {
        // Only \P broke lines, so a paragraph AutoCAD wraps to the rectangle (41) was one long line, placed by the width
        // of the widest wrapped line (42) and the height of one line. It is wrapped at spaces where it fills the
        // rectangle as drawn here, the spaces at the breaks are dropped, and the block placed by its wrapped lines.
        const double height = 2.5;
        var rectangle = CadDxfStorage.EstimateTextWidth("ABCD ABCD", height) * 1.001;
        var groups = $"11\n0.8660254037844387\n21\n0.5\n31\n0\n41\n{rectangle.ToString("R", CultureInfo.InvariantCulture)}\n42\n50\n";

        var text = await ImportMTextAsync(attachment, "ABCD ABCD  ABCD ABCD", groups);

        Assert.Equal("ABCD ABCD\nABCD ABCD", text.Text);
        Assert.Equal(Math.PI / 6, text.RotationRadians, 12);
        var offset = new CadPointD(100, 200) - text.Position;
        var cos = Math.Cos(text.RotationRadians);
        var sin = Math.Sin(text.RotationRadians);
        Assert.Equal(across * CadDxfStorage.EstimateTextWidth("ABCD ABCD", height), offset.X * cos + offset.Y * sin, 9);
        Assert.Equal(up * 2 * height * LinePitch, offset.Y * cos - offset.X * sin, 9);
    }

    [Theory]
    [InlineData("漢字漢字漢字", "漢字", "漢字\n漢字\n漢字")] // Between East Asian characters.
    [InlineData("ABCD漢字", "ABCD", "ABCD\n漢字")] // Between Latin and East Asian text.
    [InlineData("AAAAAAAAAA", "AAAA", "AAAA\nAAAA\nAA")] // Inside a word only when it alone is wider than the rectangle.
    [InlineData("AB CD\\PABCD ABCD ABCD\\P\\PAB", "ABCD ABCD", "AB CD\nABCD ABCD\nABCD\n\nAB")] // Each paragraph on its own.
    public async Task MTextWrapsBetweenEastAsianCharactersAndInsideAWordWiderThanTheRectangle(string content, string fits, string expected)
    {
        // The rectangle is just wider than the line "fits" as drawn here.
        var rectangle = CadDxfStorage.EstimateTextWidth(fits, 2.5) * 1.001;

        var text = await ImportMTextAsync(7, content, $"41\n{rectangle.ToString("R", CultureInfo.InvariantCulture)}\n");

        Assert.Equal(expected, text.Text);
        Assert.Equal(new CadPointD(100, 200), text.Position);
    }

    [Theory]
    [InlineData("")]
    [InlineData("41\n0\n")]
    public async Task MTextWithoutAReferenceWidthIsNotWrapped(string groups)
    {
        var text = await ImportMTextAsync(3, "ABCD ABCD ABCD ABCD ABCD ABCD", groups + "42\n1\n");

        Assert.Equal("ABCD ABCD ABCD ABCD ABCD ABCD", text.Text);
        Assert.Equal(100 - CadDxfStorage.EstimateTextWidth(text.Text, 2.5), text.Position.X, 9);
        Assert.Equal(200 - 2.5 * LinePitch, text.Position.Y, 9);
    }

    [Fact]
    public async Task RightAlignedTextCountsWideCharactersAndItsWidthFactor()
    {
        var entities = "0\nTEXT\n8\n0\n10\n0\n20\n0\n30\n0\n11\n50\n21\n10\n31\n0\n40\n2.5\n41\n2\n72\n2\n1\n漢字\n";

        var text = Assert.Single((await ImportAsync(Dxf(entities))).Document.Entities.Values.OfType<CadText>());

        Assert.Equal(50 - 2 * 2.5 * CadText.FontSizeScale * 2, text.Position.X, 9);
    }

    private static async Task<CadText> ImportMTextAsync(int attachment, string content, string groups) =>
        Assert.Single((await ImportAsync(Dxf($"0\nMTEXT\n8\n0\n10\n100\n20\n200\n30\n0\n40\n2.5\n71\n{attachment}\n{groups}1\n{content}\n")))
            .Document.Entities.Values.OfType<CadText>());

    [Fact]
    public async Task MTextRotationComesFromWhicheverOfAngleAndDirectionIsLast()
    {
        // The DXF reference: when both group 50 and the direction vector 11/21 are given, the last one wins.
        const string head = "0\nMTEXT\n8\n0\n10\n0\n20\n0\n30\n0\n40\n2.5\n71\n7\n1\nA\n";
        var entities = head + "50\n30\n11\n0\n21\n1\n31\n0\n" + head.Replace("10\n0\n20\n0", "10\n50\n20\n0") + "11\n0\n21\n1\n31\n0\n50\n30\n";

        var texts = (await ImportAsync(Dxf(entities))).Document.Entities.Values.OfType<CadText>().OrderBy(t => t.Position.X).ToArray();

        Assert.Equal(Math.PI / 2, texts[0].RotationRadians, 12);
        Assert.Equal(Math.PI / 6, texts[1].RotationRadians, 12);
    }

    [Fact]
    public void ChainedMTextCodesWithoutTheirSemicolonsStripInLinearTime()
    {
        // Each code once searched to the end of the text for its ';', so megabytes of them took minutes. The deadline
        // cancels a quadratic strip instead of letting the test run for that long.
        var input = string.Concat(Enumerable.Repeat("\\H", 1_000_000)) + "end";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.Equal("end", CadDxfStorage.StripMTextFormatting(input, deadline.Token));
    }

    [Fact]
    public async Task AnMTextOfChainedCodesSpreadOverManyGroupsImports()
    {
        var chunk = string.Concat(Enumerable.Repeat("\\H", 32_000));
        var entities = "0\nMTEXT\n8\n0\n10\n0\n20\n0\n30\n0\n40\n2.5\n71\n7\n" +
            string.Concat(Enumerable.Repeat($"3\n{chunk}\n", 40)) + "1\nend\n";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var result = await ImportAsync(Dxf(entities), deadline.Token);

        Assert.Equal("end", Assert.Single(result.Document.Entities.Values.OfType<CadText>()).Text);
    }

    [Fact]
    public void StrippingMTextFormattingStopsWhenCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => CadDxfStorage.StripMTextFormatting(new string('x', 100_000), cancelled.Token));
    }

    // AutoCAD 2026 output for ANSI31 at scale 2 and 30 degrees in a metres drawing (MEASUREMENT 1), once with the default
    // origin and once with the origin at (21, 2), and for DASH at scale 0.5 and 15 degrees.
    private const string AutoCadHatches =
        "0\nHATCH\n5\n25F\n330\n1F\n100\nAcDbEntity\n8\n0\n100\nAcDbHatch\n10\n0.0\n20\n0.0\n30\n0.0\n210\n0.0\n220\n0.0\n230\n1.0\n" +
        "2\nANSI31\n70\n0\n71\n1\n91\n1\n92\n1\n93\n4\n72\n1\n10\n0.0\n20\n0.0\n11\n10.0\n21\n0.0\n72\n1\n10\n10.0\n20\n0.0\n11\n10.0\n21\n5.0\n" +
        "72\n1\n10\n10.0\n20\n5.0\n11\n0.0\n21\n5.0\n72\n1\n10\n0.0\n20\n5.0\n11\n0.0\n21\n0.0\n97\n1\n330\n25C\n75\n1\n76\n1\n52\n30.0\n41\n2.0\n" +
        "77\n0\n78\n1\n53\n74.99999999999999\n43\n0.0\n44\n0.0\n45\n-6.133628996935582\n46\n1.643500936401007\n79\n0\n98\n1\n10\n0.0\n20\n0.0\n" +
        "1001\nACAD\n1010\n0.0\n1020\n0.0\n1030\n0.0\n" +
        "0\nHATCH\n5\n262\n330\n1F\n100\nAcDbEntity\n8\n0\n100\nAcDbHatch\n10\n0.0\n20\n0.0\n30\n0.0\n210\n0.0\n220\n0.0\n230\n1.0\n" +
        "2\nANSI31\n70\n0\n71\n1\n91\n1\n92\n1\n93\n4\n72\n1\n10\n20.0\n20\n0.0\n11\n30.0\n21\n0.0\n72\n1\n10\n30.0\n20\n0.0\n11\n30.0\n21\n5.0\n" +
        "72\n1\n10\n30.0\n20\n5.0\n11\n20.0\n21\n5.0\n72\n1\n10\n20.0\n20\n5.0\n11\n20.0\n21\n0.0\n97\n1\n330\n261\n75\n1\n76\n1\n52\n30.0\n41\n2.0\n" +
        "77\n0\n78\n1\n53\n74.99999999999999\n43\n21.0\n44\n2.0\n45\n-6.133628996935582\n46\n1.643500936401007\n79\n0\n98\n1\n10\n0.0\n20\n0.0\n" +
        "1001\nACAD\n1010\n21.0\n1020\n2.0\n1030\n0.0\n" +
        "0\nHATCH\n5\n266\n330\n1F\n100\nAcDbEntity\n8\n0\n100\nAcDbHatch\n10\n0.0\n20\n0.0\n30\n0.0\n210\n0.0\n220\n0.0\n230\n1.0\n" +
        "2\nDASH\n70\n0\n71\n1\n91\n1\n92\n1\n93\n4\n72\n1\n10\n60.0\n20\n0.0\n11\n70.0\n21\n0.0\n72\n1\n10\n70.0\n20\n0.0\n11\n70.0\n21\n5.0\n" +
        "72\n1\n10\n70.0\n20\n5.0\n11\n60.0\n21\n5.0\n72\n1\n10\n60.0\n20\n5.0\n11\n60.0\n21\n0.0\n97\n1\n330\n265\n75\n1\n76\n1\n52\n15.0\n41\n0.5\n" +
        "77\n0\n78\n1\n53\n15.0\n43\n0.0\n44\n0.0\n45\n1.122532015133644\n46\n1.944282483334147\n79\n2\n49\n1.587499999999999\n49\n-1.587499999999999\n" +
        "98\n1\n10\n0.0\n20\n0.0\n";

    [Fact]
    public async Task AutoCadPatternLinesImportAtTheirRealSpacingAngleAndOrigin()
    {
        var result = await ImportAsync(Dxf(AutoCadHatches, unit: 6));

        Assert.Empty(result.Unsupported);
        var document = result.Document;
        var regions = document.Entities.Values.OfType<CadRegion>().OrderBy(r => r.Bounds.MinX).ToArray();
        Assert.Equal(3, regions.Length);
        var styles = regions.Select(r => Assert.IsType<CadHatchFillStyle>(document.Styles[r.FillStyleId!.Value])).ToArray();

        // ANSI31 is 45 degree lines 3.175 drawing units (here metres) apart, at scale 2 and turned by 30 degrees.
        foreach (var style in styles[..2])
        {
            Assert.Equal(2, style.HatchScale, 12);
            Assert.Equal(Math.PI / 6, style.HatchAngle, 12);
            var line = Assert.Single(document.HatchPatterns[style.PatternId].Lines);
            Assert.Equal(45, line.Angle, 9);
            Assert.Equal(3175, line.Offset.Length, 6);
            Assert.True(line.DashPattern.Count == 0);
        }
        Assert.Equal(styles[0].PatternId, styles[1].PatternId);
        // Drawn as AutoCAD draws them: 75 degrees, 6.35 m apart, through the hatch origin.
        AssertDrawn(document, styles[0], regions[0].Bounds, 75, new(0, 0), new(-6133.628996935582, 1643.500936401007));
        AssertDrawn(document, styles[1], regions[1].Bounds, 75, new(21000, 2000), new(-6133.628996935582, 1643.500936401007));

        // DASH: 3.175 long dashes and gaps along lines 3.175 apart, at half scale.
        Assert.Equal(.5, styles[2].HatchScale, 12);
        Assert.Equal(Math.PI / 12, styles[2].HatchAngle, 12);
        var dash = Assert.Single(document.HatchPatterns[styles[2].PatternId].Lines);
        Assert.Equal(0, dash.Angle, 9);
        Assert.Equal(new[] { 3175d, -3175d }, dash.DashPattern.Select(d => Math.Round(d, 6)));
        AssertDrawn(document, styles[2], regions[2].Bounds, 15, new(0, 0), new(1122.532015133644, 1944.282483334147));
    }

    [Fact]
    public async Task UserDefinedHatchesOfOtherSpacingsKeepTheirOwnLinesUnderDistinctNames()
    {
        static string UserHatch(int x, int spacing) =>
            $"0\nHATCH\n8\n0\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n2\n_USER\n70\n0\n71\n0\n91\n1\n92\n2\n72\n0\n73\n1\n93\n4\n" +
            $"10\n{x}\n20\n0\n10\n{x + 10}\n20\n0\n10\n{x + 10}\n20\n5\n10\n{x}\n20\n5\n97\n0\n75\n0\n76\n0\n52\n0\n41\n1\n77\n0\n78\n1\n" +
            $"53\n0\n43\n0\n44\n0\n45\n0\n46\n{spacing}\n79\n0\n98\n0\n";

        var document = (await ImportAsync(Dxf(UserHatch(0, 1) + UserHatch(20, 2) + UserHatch(40, 1)))).Document;

        var patterns = document.Entities.Values.OfType<CadRegion>().OrderBy(r => r.Bounds.MinX)
            .Select(r => document.HatchPatterns[((CadHatchFillStyle)document.Styles[r.FillStyleId!.Value]).PatternId]).ToArray();
        Assert.Equal(new[] { 1d, 2, 1 }, patterns.Select(p => Assert.Single(p.Lines).Offset.Y));
        Assert.Same(patterns[0], patterns[2]);
        Assert.Equal(new[] { "DXF-_USER", "DXF-_USER-2" }, document.HatchPatterns.Values.Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task APatternWithoutDefinitionLinesIsSpacedInDrawingUnits()
    {
        const string hatch =
            "0\nHATCH\n8\n0\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n2\nANSI31\n70\n0\n71\n0\n91\n1\n92\n2\n72\n0\n73\n1\n93\n4\n" +
            "10\n0\n20\n0\n10\n10\n20\n0\n10\n10\n20\n5\n10\n0\n20\n5\n97\n0\n75\n0\n76\n1\n52\n0\n41\n1\n98\n0\n";

        var document = (await ImportAsync(Dxf(hatch, unit: 6))).Document;

        var style = Assert.IsType<CadHatchFillStyle>(document.Styles[Assert.Single(document.Entities.Values.OfType<CadRegion>()).FillStyleId!.Value]);
        Assert.Equal(1, style.HatchScale);
        // The name stands in for its lines: 45 degrees, 5 drawing units apart, not 5 mm in a metres drawing.
        var line = Assert.Single(document.HatchPatterns[style.PatternId].Lines);
        Assert.Equal(45, line.Angle);
        Assert.Equal(5000, line.Offset.Length, 6);
    }

    [Fact]
    public async Task PatternedRegionsExportAsHatchesThatReadBackTheSame()
    {
        var document = CadDocument.Create("patterns");
        document.DocumentSettings.SetUnit(CadUnit.Meter);
        var brick = document.CreateHatchPattern("Brick", CadHatchPatternLines.Brick(200, 100));
        var brickFill = document.CreateHatchFillStyle("brick", brick, CadColor.FromArgb(128, 200, 60, 20),
            hatchScale: 2, hatchAngle: Math.PI / 6, hatchOrigin: new(30, -40));
        document.AddRegion([new CadRegionContour([
            CadPlanarPrimitive.Line(new(0, 0), new(10000, 0)), CadPlanarPrimitive.Line(new(10000, 0), new(10000, 5000)),
            CadPlanarPrimitive.Line(new(10000, 5000), new(0, 5000)), CadPlanarPrimitive.Line(new(0, 5000), new(0, 0))])], fillStyleId: brickFill);
        var dashed = document.CreateHatchPattern("Dashed lines", CadHatchPatternLines.DashedHorizontal(1000, 600, 400));
        var dashedFill = document.CreateHatchFillStyle("dashed", dashed, CadColor.Blue, hatchScale: .5, hatchAngle: Math.PI / 12, hatchOrigin: new(300, -200));
        document.AddRegion([new CadRegionContour([CadPlanarPrimitive.EllipseArc(new(20000, 2500), 5000, 2500, .3, 0, Math.PI * 2)])], fillStyleId: dashedFill);
        var io = new CadDxfStorage();

        Assert.DoesNotContain("Fill omitted", io.AnalyzeExport(document).Keys);
        await WithExport(document, async path =>
        {
            var hatches = ReadRecords(path).Where(r => r.Type == "HATCH").ToArray();
            Assert.Equal(2, hatches.Length);
            var brickHatch = Assert.Single(hatches, h => Value(h, 2) == "Brick");
            Assert.Equal("0", Value(brickHatch, 70));
            Assert.Equal("30", Value(brickHatch, 52));
            Assert.Equal("2", Value(brickHatch, 41));
            Assert.Equal("3", Value(brickHatch, 78));
            Assert.Equal(((200 << 16) | (60 << 8) | 20).ToString(CultureInfo.InvariantCulture), Value(brickHatch, 420));
            Assert.Equal((0x02000000 | 128).ToString(CultureInfo.InvariantCulture), Value(brickHatch, 440)); // alpha 128: the low byte is the opacity
            // Lines are written as drawn: turned, scaled, through the origin and in metres.
            Assert.Equal(new[] { 30d, 120, 120 }, Values(brickHatch, 53));
            // The origin is the bounds' top left plus HatchOrigin; the third line starts at (100, 100) of the pattern.
            var (cos, sin) = (Math.Cos(Math.PI / 6), Math.Sin(Math.PI / 6));
            Assert.Equal(new[] { .03, .03, .03 + (100 * cos - 100 * sin) * 2 / 1000 }, Values(brickHatch, 43), new Tolerance(1e-12));
            Assert.Equal(new[] { 4.96, 4.96, 4.96 + (100 * sin + 100 * cos) * 2 / 1000 }, Values(brickHatch, 44), new Tolerance(1e-12));
            Assert.Equal(new[] { .2, -.2, .2, -.2 }, Values(brickHatch, 49), new Tolerance(1e-12));
            var dashedHatch = Assert.Single(hatches, h => Value(h, 2) == "Dashed_lines");
            Assert.Equal(new[] { .3, -.2 }, Values(dashedHatch, 49), new Tolerance(1e-12));

            var imported = (await io.ImportAsync(path)).Document;
            foreach (var source in document.Entities.Values.OfType<CadRegion>())
            {
                var copy = Assert.Single(imported.Entities.Values.OfType<CadRegion>(), r => r.Bounds.NearEquals(source.Bounds, 1e-6));
                var expected = (CadHatchFillStyle)document.Styles[source.FillStyleId!.Value];
                var actual = Assert.IsType<CadHatchFillStyle>(imported.Styles[copy.FillStyleId!.Value]);
                Assert.Equal(expected.HatchScale, actual.HatchScale, 12);
                Assert.Equal(expected.HatchAngle, actual.HatchAngle, 12);
                Assert.True(expected.HatchOrigin.DistanceTo(actual.HatchOrigin) < 1e-6);
                Assert.Equal(expected.ForegroundColor, actual.ForegroundColor);
                var expectedLines = document.HatchPatterns[expected.PatternId].Lines;
                var actualLines = imported.HatchPatterns[actual.PatternId].Lines;
                Assert.Equal(expectedLines.Count, actualLines.Count);
                for (var i = 0; i < expectedLines.Count; i++)
                {
                    Assert.Equal(expectedLines[i].Angle, actualLines[i].Angle, 9);
                    Assert.True(expectedLines[i].Origin.DistanceTo(actualLines[i].Origin) < 1e-6);
                    Assert.True((expectedLines[i].Offset - actualLines[i].Offset).Length < 1e-6);
                    Assert.Equal(expectedLines[i].DashPattern, actualLines[i].DashPattern, new Tolerance(1e-6));
                }
            }
            Assert.Equal("DXF-Brick", imported.HatchPatterns.Values.Single(p => p.Lines.Count == 3).Name);
        });
    }

    [Fact]
    public async Task StraightHatchBoundariesWriteNoBulges()
    {
        // Group 72 = 0 says the boundary has no bulges; AutoCAD rejects the whole file when 42 follows its vertices anyway.
        var document = CadDocument.Create("square");
        var fill = document.CreateSolidFillStyle("fill", CadColor.Red);
        document.AddRegion([new CadRegionContour([
            CadPlanarPrimitive.Line(new(0, 0), new(10, 0)), CadPlanarPrimitive.Line(new(10, 0), new(10, 5)),
            CadPlanarPrimitive.Line(new(10, 5), new(0, 5)), CadPlanarPrimitive.Line(new(0, 5), new(0, 0))])], fillStyleId: fill);

        await WithExport(document, path =>
        {
            var hatch = Assert.Single(ReadRecords(path), r => r.Type == "HATCH");
            Assert.Equal("0", Value(hatch, 72));
            Assert.DoesNotContain(hatch.Pairs, p => p.Code == 42);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task AutoCadReadsAnExportedPatternAtItsScaleAngleAndSpacingWhenItsCoreConsoleIsConfigured()
    {
        var console = Environment.GetEnvironmentVariable("DIRECT2DCAD_ACCORECONSOLE");
        if (string.IsNullOrEmpty(console) || !File.Exists(console)) { output.WriteLine("DIRECT2DCAD_ACCORECONSOLE is not set; AutoCAD was not run."); return; }
        var document = CadDocument.Create("pattern");
        document.DocumentSettings.SetUnit(CadUnit.Meter);
        var fill = document.CreateHatchFillStyle("diagonal", document.CreateHatchPattern("Diagonal", CadHatchPatternLines.Diagonal45(1000)),
            CadColor.Red, hatchScale: 2, hatchAngle: Math.PI / 6);
        document.AddRegion([new CadRegionContour([
            CadPlanarPrimitive.Line(new(0, 0), new(10000, 0)), CadPlanarPrimitive.Line(new(10000, 0), new(10000, 5000)),
            CadPlanarPrimitive.Line(new(10000, 5000), new(0, 5000)), CadPlanarPrimitive.Line(new(0, 5000), new(0, 0))])], fillStyleId: fill);
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(directory);
        try
        {
            var dxf = Path.Combine(directory, "pattern.dxf"); var report = Path.Combine(directory, "hatch.txt").Replace('\\', '/');
            await new CadDxfStorage().ExportAsync(document, dxf, true);
            // entget gives angles in radians; the exploded hatch gives the lines AutoCAD draws.
            var script = Path.Combine(directory, "load.scr");
            await File.WriteAllTextAsync(script, $"_.FILEDIA\r\n0\r\n_.DXFIN\r\n\"{dxf}\"\r\n" +
                $"(progn (setq f (open \"{report}\" \"w\")) (setq h (ssname (ssget \"_X\" '((0 . \"HATCH\"))) 0)) (setq d (entget h)) " +
                "(write-line (rtos (cdr (assoc 41 d)) 2 12) f) (write-line (rtos (cdr (assoc 52 d)) 2 12) f) (setq m (entlast)) (command \"_.EXPLODE\" h) " +
                "(setq e (entnext m)) (while e (setq d (entget e)) (if (= (cdr (assoc 0 d)) \"LINE\") (write-line (strcat (rtos (car (cdr (assoc 10 d))) 2 12) \" \" " +
                "(rtos (cadr (cdr (assoc 10 d))) 2 12) \" \" (rtos (car (cdr (assoc 11 d))) 2 12) \" \" (rtos (cadr (cdr (assoc 11 d))) 2 12)) f)) (setq e (entnext e))) " +
                "(close f) (princ))\r\n_.QUIT\r\n_Y\r\n");
            var (_, text) = Run(console, ["/s", script, "/l", "en-US"], 300_000);
            Assert.True(File.Exists(report), text);
            var lines = await File.ReadAllLinesAsync(report);
            Assert.True(lines.Length > 2, text); // Empty when AutoCAD rejected the file and found no HATCH.
            Assert.Equal(2, double.Parse(lines[0], CultureInfo.InvariantCulture), 9);
            Assert.Equal(Math.PI / 6, double.Parse(lines[1], CultureInfo.InvariantCulture), 9);
            var drawn = lines.Skip(2).Select(l => l.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray()).ToArray();
            Assert.True(drawn.Length >= 3, text);
            // 45 + 30 degrees, 1 m x 2 apart: the lines cross the bottom edge 2 / sin 75 apart.
            Assert.All(drawn, l => Assert.Equal(75, (Math.Atan2(l[3] - l[1], l[2] - l[0]) * 180 / Math.PI + 360) % 180, 6));
            var crossings = drawn.SelectMany(l => new[] { (l[0], l[1]), (l[2], l[3]) }).Where(p => Math.Abs(p.Item2) < 1e-9).Select(p => p.Item1).Order().ToArray();
            Assert.True(crossings.Length >= 3, text);
            Assert.All(crossings.Zip(crossings.Skip(1)), pair => Assert.Equal(2 / Math.Sin(75 * Math.PI / 180), pair.Second - pair.First, 6));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task AnAutoCadHatchImportsAtItsSpacingAndAngleWhenItsCoreConsoleIsConfigured()
    {
        var console = Environment.GetEnvironmentVariable("DIRECT2DCAD_ACCORECONSOLE");
        if (string.IsNullOrEmpty(console) || !File.Exists(console)) { output.WriteLine("DIRECT2DCAD_ACCORECONSOLE is not set; AutoCAD was not run."); return; }
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(directory);
        try
        {
            var dxf = Path.Combine(directory, "acad.dxf").Replace('\\', '/');
            var script = Path.Combine(directory, "make.scr");
            await File.WriteAllTextAsync(script, "_.FILEDIA\r\n0\r\n_.MEASUREMENT\r\n1\r\n_.INSUNITS\r\n6\r\n" +
                "(command \"_.RECTANG\" \"0,0\" \"10,5\")\r\n(command \"-HATCH\" \"_P\" \"ANSI31\" \"2\" \"30\" \"_S\" (entlast) \"\" \"\")\r\n" +
                $"(command \"_.DXFOUT\" \"{dxf}\" \"_V\" \"2018\" \"16\")\r\n_.QUIT\r\n_Y\r\n");
            var (_, text) = Run(console, ["/s", script, "/l", "en-US"], 300_000);
            Assert.True(File.Exists(dxf), text);

            var document = (await new CadDxfStorage().ImportAsync(dxf)).Document;

            var region = Assert.Single(document.Entities.Values.OfType<CadRegion>());
            var style = Assert.IsType<CadHatchFillStyle>(document.Styles[region.FillStyleId!.Value]);
            Assert.Equal(2, style.HatchScale, 9);
            Assert.Equal(Math.PI / 6, style.HatchAngle, 9);
            var line = Assert.Single(document.HatchPatterns[style.PatternId].Lines);
            Assert.Equal(45, line.Angle, 9);
            Assert.Equal(3175, Math.Abs(line.Offset.X * -Math.Sin(Math.PI / 4) + line.Offset.Y * Math.Cos(Math.PI / 4)), 6);
        }
        finally { Directory.Delete(directory, true); }
    }

    // A pattern line as Direct2DHatchRenderer lays it: its angle plus the style's, its offset turned and scaled, and its
    // origin from the top left of the bounds plus HatchOrigin.
    private static void AssertDrawn(CadDocument document, CadHatchFillStyle style, CadRectD bounds, double angle, CadPointD origin, CadVectorD offset)
    {
        var cos = Math.Cos(style.HatchAngle);
        var sin = Math.Sin(style.HatchAngle);
        CadVectorD Place(CadVectorD v) => new((v.X * cos - v.Y * sin) * style.HatchScale, (v.X * sin + v.Y * cos) * style.HatchScale);
        var line = document.HatchPatterns[style.PatternId].Lines[0];
        Assert.Equal(angle, line.Angle + style.HatchAngle * 180 / Math.PI, 9);
        var drawnOrigin = new CadPointD(bounds.MinX + style.HatchOrigin.X, bounds.MaxY + style.HatchOrigin.Y) + Place(line.Origin - CadPointD.Origin);
        Assert.True(drawnOrigin.DistanceTo(origin) < 1e-6, $"{drawnOrigin} is not {origin}");
        Assert.True((Place(line.Offset) - offset).Length < 1e-6, $"{Place(line.Offset)} is not {offset}");
    }

    private static string Dxf(string entities, int unit = 4) =>
        $"0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n{unit}\n0\nENDSEC\n" +
        $"0\nSECTION\n2\nENTITIES\n{entities}0\nENDSEC\n0\nEOF\n";

    private static async Task<CadDxfResult> ImportAsync(string text, CancellationToken token = default)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path, text, token);
        try { return await new CadDxfStorage().ImportAsync(path, token: token); }
        finally { File.Delete(path); }
    }

    private static async Task WithExport(CadDocument document, Func<string, Task> check)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        try { await new CadDxfStorage().ExportAsync(document, path, true); await check(path); }
        finally { File.Delete(path); }
    }

    private sealed record DxfRecord(string Type, List<(int Code, string Value)> Pairs);

    private static List<DxfRecord> ReadRecords(string path)
    {
        var lines = File.ReadAllLines(path, Encoding.UTF8); var records = new List<DxfRecord>(); DxfRecord? current = null;
        for (var i = 0; i < lines.Length; i += 2)
        {
            var code = int.Parse(lines[i], CultureInfo.InvariantCulture); var value = lines[i + 1];
            if (code == 0) { current = new(value, []); records.Add(current); }
            else current?.Pairs.Add((code, value));
        }
        return records;
    }

    private static string Value(DxfRecord record, int code) => record.Pairs.First(p => p.Code == code).Value;

    private static double[] Values(DxfRecord record, int code) =>
        record.Pairs.Where(p => p.Code == code).Select(p => double.Parse(p.Value, CultureInfo.InvariantCulture)).ToArray();

    private static (int ExitCode, string Output) Run(string program, IEnumerable<string> arguments, int timeoutMilliseconds)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMilliseconds)) { process.Kill(true); return (-1, program + " timed out."); }
            return (process.ExitCode, stdout.Result + stderr.Result);
        }
        catch (Win32Exception ex) { return (-1, ex.Message); }
    }

    private sealed class Tolerance(double tolerance) : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) <= tolerance;
        public int GetHashCode(double obj) => 0;
    }
}
