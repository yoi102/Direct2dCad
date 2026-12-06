using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Export;
using Direct2dCad.IO.Imaging;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// SVG and PDF export of what the other export tests leave out: open curves and paths, inverted and styled text,
/// stroke caps and joins, the Windows-1252 range of WinAnsi, budgets, empty drawings and writing to a file.
/// </summary>
public sealed class ExportPathCoverageTests
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    [Fact]
    public void OpenCurvesClosedPolylinesAndPathsAreDrawnAsPathsInBothFormats()
    {
        var doc = CadDocument.Create("curves");
        doc.AddArc(new(0, 0), 5, 0, Math.PI / 2);
        doc.AddEllipseArc(new(20, 0), 6, 3, 0, Math.PI);
        doc.AddPolyline([new(40, 0), new(50, 0), new(45, 8)], isClosed: true);
        doc.AddCompositePath(
            new CadPointD(60, 0),
            [new CadCompositeLineSegment(new(70, 0)), new CadCompositeArcSegment(new(70, 5), Math.PI)],
            closed: true);

        var svg = VectorExportFidelityReviewTests.ExportSvg(doc);
        var paths = svg.Descendants(Svg + "path").Select(p => (string)p.Attribute("d")!).ToList();
        Assert.True(paths.Count >= 4, string.Join(" | ", paths));
        Assert.Equal(2, paths.Count(d => d.EndsWith('Z')));
        Assert.Contains(paths, d => d.Contains('C', StringComparison.Ordinal));

        var content = VectorExportFidelityReviewTests.ExportPdf(doc).PageContents()[0];
        Assert.Contains(" c ", content, StringComparison.Ordinal);
        Assert.Equal(2, CountOf(content, "h S Q"));
    }

    [Fact]
    public void InvertedTextAndShapeTextPaintTheirBackgroundAndThenTheTextInThePaperColour()
    {
        var doc = CadDocument.Create("inverted");
        doc.AddText("NOTE", new(0, 0), 5, isInverted: true);
        doc.AddShapeText("TAG", new(0, 20), 5, isInverted: true);

        var svg = VectorExportFidelityReviewTests.ExportSvg(doc);
        var filled = svg.Descendants(Svg + "path").Where(p => (string?)p.Attribute("fill") is { } fill && fill != "none").ToList();
        Assert.Equal(2, filled.Count);
        Assert.Single(svg.Descendants(Svg + "text"));

        var content = VectorExportFidelityReviewTests.ExportPdf(doc).PageContents()[0];
        Assert.Equal(2, CountOf(content, "h f Q"));
        Assert.Contains("(NOTE) Tj", content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true, "Helvetica-BoldOblique", "bold", "italic")]
    [InlineData(true, false, "Helvetica-Bold", "bold", null)]
    [InlineData(false, true, "Helvetica-Oblique", null, "italic")]
    public void BoldAndItalicTextStylesPickTheMatchingFont(bool bold, bool italic, string pdfFont, string? weight, string? style)
    {
        var doc = CadDocument.Create("styled");
        var textStyle = doc.CreateTextStyle("Styled", "Arial", 5, isBold: bold, isItalic: italic);
        doc.AddText("Label", new(0, 0), 5, textStyleId: textStyle);

        var text = Assert.Single(VectorExportFidelityReviewTests.ExportSvg(doc).Descendants(Svg + "text"));
        Assert.Equal(weight, (string?)text.Attribute("font-weight"));
        Assert.Equal(style, (string?)text.Attribute("font-style"));

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc);
        Assert.Contains(pdf.ObjectIds.Select(pdf.Body), b => b.Contains($"/BaseFont /{pdfFont} ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(CadStrokeCap.Round, CadStrokeLineJoin.Round, "round", "round", "1 J 1 j ")]
    [InlineData(CadStrokeCap.Square, CadStrokeLineJoin.Bevel, "square", "bevel", "2 J 2 j ")]
    public void StrokeCapsAndJoinsAreWritten(CadStrokeCap cap, CadStrokeLineJoin join, string svgCap, string svgJoin, string pdfOps)
    {
        var doc = CadDocument.Create("caps");
        var polyline = doc.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);
        polyline.SetStrokeStyle(polyline.StrokeStyle with { StartCap = cap, EndCap = cap, LineJoin = join });

        var path = Assert.Single(VectorExportFidelityReviewTests.ExportSvg(doc).Descendants(Svg + "path"));
        Assert.Equal(svgCap, (string?)path.Attribute("stroke-linecap"));
        Assert.Equal(svgJoin, (string?)path.Attribute("stroke-linejoin"));
        Assert.Contains(pdfOps, VectorExportFidelityReviewTests.ExportPdf(doc).PageContents()[0], StringComparison.Ordinal);
    }

    [Fact]
    public void PdfWritesTheWindows1252PunctuationRangeAsSingleBytes()
    {
        const string punctuation = "€‚ƒ„…†‡ˆ‰Š‹ŒŽ‘’“”•–—˜™š›œžŸ";
        var doc = CadDocument.Create("winansi");
        doc.AddText(punctuation + "\t(a)\\", new(0, 0), 5);

        var content = VectorExportFidelityReviewTests.ExportPdf(doc, "en-US").PageContents()[0];

        // Latin1 decoding of the content shows each byte 0x80-0x9F as the C1 control of the same value.
        int[] codes = [0x80, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x8B, 0x8C, 0x8E, 0x91, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0x9B, 0x9C, 0x9E, 0x9F];
        var expected = new string(codes.Select(b => (char)b).ToArray());
        Assert.Contains("(" + expected + @" \(a\)\\) Tj", content, StringComparison.Ordinal);
        Assert.DoesNotContain("/Type0", VectorExportFidelityReviewTests.ExportPdf(doc, "en-US").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void PdfReplacesCharactersBeyondTheBasicMultilingualPlaneThatNoFontHasAndUnpairedSurrogates()
    {
        // A variation selector (U+E0100) is default-ignorable: it draws nothing, not a '?'.
        var doc = CadDocument.Create("emoji");
        doc.AddText("A\U0001F600B\uD800C\U000E0100D", new(0, 0), 5);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(
            doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { FallbackFontFiles = [Path.Combine(Path.GetTempPath(), "missing.ttf")] });

        Assert.Contains("(A?B?CD) Tj", pdf.PageContents()[0], StringComparison.Ordinal);
        Assert.DoesNotContain("/Type0", pdf.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void KoreanUiLanguageAndHanFontOptionUseTheKoreanFontForHan()
    {
        Assert.Equal(CadPdfHanFont.Korean, CadPdfExporter.DefaultHanFont(CultureInfo.GetCultureInfo("ko-KR")));
        var doc = CadDocument.Create("han");
        doc.AddText("图纸", new(0, 0), 5);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(
            doc, "en-US", new CadPdfExportOptions(CompressStreams: false) { HanFont = CadPdfHanFont.Korean });

        Assert.Contains(pdf.ObjectIds.Select(pdf.Body), b => b.Contains("/UniKS-UCS2-H", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEmptyDrawingExportsADefaultSizedPage()
    {
        var doc = CadDocument.Create("empty");

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, options: new CadPdfExportOptions(MarginMm: 0, CompressStreams: false));
        Assert.Contains("/MediaBox [0 0 283.4646 283.4646]", pdf.Text, StringComparison.Ordinal); // 100 mm

        var svg = VectorExportFidelityReviewTests.ExportSvg(doc, new CadSvgExportOptions(MarginMm: 0));
        Assert.Equal("100mm", (string?)svg.Root!.Attribute("width"));
    }

    [Fact]
    public void HatchesBeyondTheLineBudgetAreOmittedAndReported()
    {
        var doc = CadDocument.Create("budget");
        var pattern = doc.CreateHatchPattern("Diag", CadHatchPatternLines.Diagonal45(1));
        var fill = doc.CreateHatchFillStyle("Diag", pattern, CadColor.Red);
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 50, 50), fillStyleId: fill);
        doc.AddRectangle(CadRectD.FromXYWH(100, 0, 50, 50), fillStyleId: fill);

        foreach (var budget in new[] { 0, 1 })
        {
            var svgReport = new CadSvgExporter().Export(doc, Stream.Null, new CadSvgExportOptions { MaximumHatchLines = budget });
            Assert.Equal(2, svgReport.Losses[CadExportReport.FillOmittedKey]);
            var pdfReport = new CadPdfExporter().Export(doc, Stream.Null, new CadPdfExportOptions { MaximumHatchLines = budget });
            Assert.Equal(2, pdfReport.Losses[CadExportReport.FillOmittedKey]);
        }
    }

    [Fact]
    public void HatchFamiliesWithLongDashedLinesAreWrittenInChunksWithAPhase()
    {
        var doc = CadDocument.Create("dashed hatch");
        var pattern = doc.CreateHatchPattern(
            "Dashed",
            [new CadHatchLineDefinition(0, new CadPointD(0.7, 0), new CadVectorD(0, 0.5), [-0.3, 1, -0.5])]);
        var fill = doc.CreateHatchFillStyle("Dashed", pattern, CadColor.Blue);
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 100, 100), fillStyleId: fill);

        var hatch = VectorExportFidelityReviewTests.ExportSvg(doc).Descendants(Svg + "path")
            .Single(p => (string?)p.Attribute("stroke-dasharray") is not null && (string?)p.Attribute("fill") == "none" &&
                         (string?)p.Attribute("stroke") == "#0000FF");
        Assert.NotNull(hatch.Attribute("stroke-dashoffset"));
    }

    [Fact]
    public void PdfWithMoreContentThanItsWriteBufferKeepsEveryOperator()
    {
        var doc = CadDocument.Create("large");
        for (var i = 0; i < 4000; i++)
            doc.AddLine(new(i * 0.123456, 0), new(i * 0.123456, 10.654321));
        doc.AddText(new string('x', 70_000), new(0, -20), 1);

        foreach (var compress in new[] { false, true })
        {
            using var stream = new MemoryStream();
            new CadPdfExporter().Export(doc, stream, new CadPdfExportOptions(CompressStreams: compress));
            var content = new PdfTestFile(stream.ToArray()).PageContents()[0];
            Assert.Equal(4000, CountOf(content, "S Q\n"));
            Assert.Contains(new string('x', 70_000), content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PdfImagesWriteFullyTransparentPixelsAsBlackUnderTheirMask()
    {
        var doc = CadDocument.Create("alpha");
        // Premultiplied BGRA, bottom row first: a transparent pixel, a half-transparent red and two opaque ones.
        byte[] pixels = [0, 0, 0, 0, 0, 0, 128, 128, 255, 0, 0, 255, 0, 255, 0, 255];
        doc.AddImage(CadRectD.FromXYWH(0, 0, 10, 10), 2, 2, 8, pixels);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc);

        var image = Assert.Single(pdf.ObjectIds, id => pdf.Body(id).Contains("/SMask", StringComparison.Ordinal));
        var rgb = pdf.StreamData(image);
        Assert.Equal(12, rgb.Length);
        // Top row (the second in the buffer) comes first in PDF: blue, green; then black and straight red.
        Assert.Equal(new byte[] { 0, 0, 255, 0, 255, 0, 0, 0, 0, 255, 0, 0 }, rgb);
    }

    [Fact]
    public async Task ExportToFileWritesAtomicallyAndHonoursTheExpectedRevision()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"export-{Guid.NewGuid():N}", "nested");
        try
        {
            var doc = CadDocument.Create("file");
            doc.AddLine(new(0, 0), new(10, 10));
            var svgPath = Path.Combine(directory, "drawing.svg");
            var pdfPath = Path.Combine(directory, "drawing.pdf");
            var pngPath = Path.Combine(directory, "drawing.png");

            var svgReport = await new CadSvgExporter().ExportToFileAsync(doc, svgPath);
            var pdfReport = await new CadPdfExporter().ExportToFileAsync(
                doc, pdfPath, new CadPdfExportOptions(CompressStreams: false), CadFileRevision.Capture(pdfPath));
            var png = CadPngWriter.EncodeBgra32(new byte[] { 0, 0, 255, 255 }, 1, 1, 4);
            await CadPngWriter.WriteFileAtomicallyAsync(pngPath, png);

            Assert.Empty(svgReport.Losses);
            Assert.Empty(pdfReport.Losses);
            Assert.Equal("svg", XDocument.Load(svgPath).Root!.Name.LocalName);
            _ = new PdfTestFile(await File.ReadAllBytesAsync(pdfPath));
            Assert.Equal(png, await File.ReadAllBytesAsync(pngPath));

            // The destination changed after its revision was taken: nothing is written and no temporary file is left.
            var stale = CadFileRevision.Capture(pdfPath);
            await File.AppendAllTextAsync(pdfPath, "%changed");
            var before = await File.ReadAllBytesAsync(pdfPath);
            await Assert.ThrowsAsync<CadFileConflictException>(() => new CadPdfExporter().ExportToFileAsync(doc, pdfPath, expectedDestination: stale));
            Assert.Equal(before, await File.ReadAllBytesAsync(pdfPath));
            Assert.Equal(3, Directory.GetFiles(directory).Length);

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new CadSvgExporter().ExportToFileAsync(doc, svgPath, token: cancelled.Token));
            Assert.Equal(3, Directory.GetFiles(directory).Length);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(directory)))
                Directory.Delete(Path.GetDirectoryName(directory)!, recursive: true);
        }
    }

    [Fact]
    public void PngWriterRejectsInvalidDimensionsAndShortBuffers()
    {
        var pixels = new byte[16];
        Assert.Throws<ArgumentOutOfRangeException>(() => CadPngWriter.EncodeBgra32(pixels, 0, 1, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadPngWriter.EncodeBgra32(pixels, 1, 0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadPngWriter.EncodeBgra32(pixels, 2, 1, 4));
        Assert.Throws<ArgumentException>(() => CadPngWriter.EncodeBgra32(pixels, 2, 3, 8));
        Assert.Throws<ArgumentNullException>(() => { _ = CadPngWriter.WriteFileAtomicallyAsync("x.png", null!); });
    }

    [Fact]
    public void SvgGroupsEntitiesByLayerAndClosesEachGroup()
    {
        var doc = CadDocument.Create("layers");
        var a = doc.CreateLayer("A", CadColor.Red, CadLineWeight.Default);
        var b = doc.CreateLayer("B\u0001", CadColor.Blue, CadLineWeight.Default);
        doc.AddLine(new(0, 0), new(1, 0), layerId: a);
        doc.AddLine(new(0, 1), new(1, 1), layerId: b);
        doc.AddLine(new(0, 2), new(1, 2), layerId: a);

        var groups = VectorExportFidelityReviewTests.ExportSvg(doc).Descendants(Svg + "g")
            .Where(g => g.Attribute("data-layer") is not null).ToList();

        Assert.Equal(["A", "B", "A"], groups.Select(g => (string)g.Attribute("data-layer")!));
        Assert.All(groups, g => Assert.Single(g.Elements(Svg + "line")));
    }

    // ---- CadExportGeometryHelper ----

    [Fact]
    public void SanitizeXmlDropsControlCharactersAndReplacesUnpairedSurrogates()
    {
        Assert.Equal(string.Empty, CadExportGeometryHelper.SanitizeXml(null));
        Assert.Equal(string.Empty, CadExportGeometryHelper.SanitizeXml(""));
        Assert.Equal("plain\ttext", CadExportGeometryHelper.SanitizeXml("plain\ttext"));
        const char replacement = (char)0xFFFD;
        const char high = (char)0xD83D;
        const char low = (char)0xDE00;
        const char control = (char)0x01;
        const char nonCharacter = (char)0xFFFF;
        var emoji = new string([high, low]);
        // The first invalid character is a control character; a pair after it is kept, lone halves and U+FFFF are replaced.
        Assert.Equal(
            "a" + emoji + "b" + replacement + "c" + replacement + replacement,
            CadExportGeometryHelper.SanitizeXml("a" + control + emoji + "b" + high + "c" + low + nonCharacter));
        // A valid pair before the first invalid character, and a high half that ends the text.
        Assert.Equal(emoji + "x" + replacement, CadExportGeometryHelper.SanitizeXml(emoji + "x" + high));
        Assert.Equal("y" + replacement, CadExportGeometryHelper.SanitizeXml("y" + nonCharacter));
    }

    [Fact]
    public void LinePrimitivesApproximateAsOneStraightCubic()
    {
        var cubic = Assert.Single(CadExportGeometryHelper.ApproximatePrimitiveAsCubics(
            CadPlanarPrimitive.Line(new(0, 0), new(3, 6)), CadMatrixD.CreateTranslation(1, 1)));

        Assert.Equal(new CadPointD(1, 1), cubic.P0);
        Assert.Equal(new CadPointD(2, 3), cubic.P1);
        Assert.Equal(new CadPointD(3, 5), cubic.P2);
        Assert.Equal(new CadPointD(4, 7), cubic.P3);
    }

    [Fact]
    public void HatchDashesShorterThanADotTakeTheirLengthFromTheFollowingGap()
    {
        Assert.Equal(new[] { 0.5, 1.5, 2.0, 0.5 }, CadExportGeometryHelper.ScaleHatchDashes([0, 1, 1, 0.25], 2, 0.5));
    }

    [Fact]
    public void NumbersRoundingToZeroAreWrittenAsZero()
    {
        Span<char> buffer = stackalloc char[CadExportGeometryHelper.NumberBufferLength];
        Assert.Equal("0", buffer[..CadExportGeometryHelper.FormatNumber(-0.00001, buffer)].ToString());
        Assert.Equal("0", buffer[..CadExportGeometryHelper.FormatNumber(double.NaN, 8, buffer)].ToString());
        Assert.Equal("0", buffer[..CadExportGeometryHelper.FormatNumber(-0.000000001, 8, buffer)].ToString());
        Assert.Equal("-0.00000001", buffer[..CadExportGeometryHelper.FormatNumber(-0.00000001, 8, buffer)].ToString());
    }

    [Fact]
    public void OrderingTheEntitiesOfAnUnknownBlockGivesNone()
    {
        Assert.Empty(CadExportGeometryHelper.OrderEntities(CadDocument.Create("none"), new BlockId(987654)));
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
