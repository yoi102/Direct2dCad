using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// DXF import paths for malformed structure and skipped entities, the hatch boundary forms a writer can get wrong, the
/// encoding and MTEXT decoders, and the losses the export summary reports.
/// </summary>
public sealed class DxfPathCoverageTests
{
    private const string Line = "0\nLINE\n8\n0\n10\n0\n20\n0\n11\n1\n21\n1\n";

    [Fact]
    public async Task EntitiesTheModelCannotHoldAreSkippedAndCounted()
    {
        var entities =
            // A spline whose second control point leaves the plane.
            "0\nSPLINE\n8\n0\n70\n8\n71\n1\n72\n4\n73\n2\n74\n0\n40\n0\n40\n0\n40\n1\n40\n1\n10\n0\n20\n0\n30\n0\n10\n1\n20\n1\n30\n5\n" +
            "0\nELLIPSE\n8\n0\n10\n0\n20\n0\n11\n5\n21\n0\n40\n0\n41\n0\n42\n1\n" + // ratio 0
            "0\nELLIPSE\n8\n0\n10\n0\n20\n0\n11\n5\n21\n0\n40\n0.5\n41\n1\n42\n1\n" + // empty sweep
            "0\nARC\n8\n0\n10\n0\n20\n0\n40\n5\n50\n10\n51\n10\n" +
            "0\nLWPOLYLINE\n8\n0\n90\n2\n70\n0\n10\n0\n10\n5\n20\n0\n" + // first vertex without Y
            "0\nLWPOLYLINE\n8\n0\n90\n3\n70\n0\n10\n0\n20\n0\n10\n5\n20\n0\n" + // count mismatch
            "0\nLWPOLYLINE\n8\n0\n90\n2\n70\n0\n10\n1\n20\n1\n42\n0.5\n10\n1\n20\n1\n" + // only a zero-length bulge
            "0\nTEXT\n8\n0\n10\n0\n20\n0\n40\n2\n1\nX\n71\n2\n" + // mirrored text
            "0\nMTEXT\n8\n0\n10\n0\n20\n0\n40\n0\n1\nX\n" +
            "0\nMTEXT\n8\n0\n10\n0\n20\n0\n40\n2\n1\n{}\n" + // nothing left to draw
            "0\nINSERT\n8\n0\n2\nB\n10\n0\n20\n0\n70\n2\n" +
            "0\nINSERT\n8\n0\n2\nNOPE\n10\n0\n20\n0\n" +
            "0\nINSERT\n8\n0\n2\n*X1\n10\n0\n20\n0\n" +
            "0\nLINE\n8\n0\n420\n99999999999\n10\n0\n20\n0\n11\n1\n21\n1\n" +
            Line;
        var blocks = "0\nBLOCK\n8\n0\n2\nB\n70\n0\n10\n0\n20\n0\n" + Line + "0\nENDBLK\n8\n0\n";

        var result = await ImportAsync(Dxf(entities, blocks));

        Assert.Equal(3, result.Imported); // The two model-space lines and the one in B.
        Assert.Equal(1, result.Unsupported["3D/extrusion"]);
        Assert.Equal(1, result.Unsupported["Invalid ELLIPSE"]);
        Assert.Equal(1, result.Unsupported["Degenerate ELLIPSE"]);
        Assert.Equal(1, result.Unsupported["Degenerate ARC"]);
        Assert.Equal(3, result.Unsupported["Invalid polyline"]);
        Assert.Equal(1, result.Unsupported["TEXT alignment/shape"]);
        Assert.Equal(1, result.Unsupported["MTEXT with zero or negative height"]);
        Assert.Equal(1, result.Unsupported["INSERT array (MINSERT)"]);
        Assert.Equal(1, result.Unsupported["INSERT of a missing block"]);
        Assert.Equal(1, result.Unsupported["INSERT of a special anonymous block"]);
        Assert.Equal(1, result.Unsupported["ACI color substituted"]);
        Assert.DoesNotContain(result.Document.Entities.Values, e => e is CadText or CadBlockReference or CadPolyline);
    }

    [Fact]
    public async Task FitAlignedTextTakesItsRotationFromTheAlignmentPoints()
    {
        var result = await ImportAsync(Dxf("0\nTEXT\n8\n0\n10\n0\n20\n0\n40\n2\n1\nFIT\n72\n5\n11\n10\n21\n10\n"));

        var text = Assert.Single(result.Document.Entities.Values.OfType<CadText>());
        Assert.Equal(Math.PI / 4, text.RotationRadians, 9);
        Assert.Equal(CadPointD.Origin, text.Position);
    }

    [Fact]
    public async Task MalformedHatchBoundariesSkipOnlyTheirHatch()
    {
        const string head = "0\nHATCH\n8\n0\n2\nSOLID\n70\n1\n";
        var entities =
            head + // no loop count
            head + "91\n1\n92\n2\n72\n0\n73\n1\n93\n1\n10\n0\n20\n0\n" + // a polyline loop of one vertex
            head + "91\n1\n92\n2\n72\n0\n73\n1\n93\n3\n1\njunk\n10\n0\n20\n0\n" + // three vertices declared, one given
            head + "91\n1\n92\n1\n10\n0\n" + // an edge loop without its edge count
            head + "91\n1\n92\n1\n93\n1\n10\n0\n" + // an edge without its type
            head + "91\n1\n92\n1\n93\n1\n72\n2\n10\n0\n20\n0\n40\n0\n50\n0\n51\n90\n73\n1\n" + // arc of radius 0
            head + "91\n1\n92\n1\n93\n1\n72\n3\n10\n0\n20\n0\n11\n5\n21\n0\n40\n0\n50\n0\n51\n90\n73\n1\n" + // flat ellipse
            head + "91\n1\n92\n1\n93\n1\n72\n4\n94\n3\n" + // a spline edge
            head + "91\n1\n92\n1\n93\n1\n72\n1\n10\n0\n20\n0\n11\n0\n21\n0\n" + // only a zero-length line
            Line;

        var result = await ImportAsync(Dxf(entities));

        Assert.Equal(9, result.Unsupported["HATCH"]);
        Assert.Equal(1, result.Imported);
        Assert.DoesNotContain(result.Document.Entities.Values, e => e is CadRegion);
    }

    [Fact]
    public async Task NamedPatternsWithoutDefinitionLinesAndArcEdgesBeyondOneTurnAreImported()
    {
        static string Hatch(string pattern, string scale) =>
            $"0\nHATCH\n8\n0\n2\n{pattern}\n70\n0\n91\n1\n92\n1\n93\n1\n" +
            "72\n2\n10\n0\n20\n0\n40\n5\n50\n0\n51\n720\n73\n1\n97\n0\n" +
            $"75\n0\n76\n1\n52\n0\n41\n{scale}\n77\n0\n78\n0\n";

        var result = await ImportAsync(Dxf(Hatch("HORIZ", "0") + Hatch("VERT", "2")));

        var regions = result.Document.Entities.Values.OfType<CadRegion>().ToList();
        Assert.Equal(2, regions.Count);
        foreach (var region in regions)
        {
            var edge = Assert.Single(Assert.Single(region.Contours).Edges);
            Assert.Equal(Math.PI * 2, Math.Abs(edge.Sweep), 9);
            Assert.True(result.Document.TryGetStyle(region.FillStyleId!.Value, out var style));
            var hatch = Assert.IsType<CadHatchFillStyle>(style);
            var line = Assert.Single(result.Document.HatchPatterns[hatch.PatternId].Lines);
            Assert.Equal(hatch.HatchScale == 1 ? 0 : 90, line.Angle, 9); // a scale of 0 is read as 1
        }
        Assert.Contains(regions, r => ((CadHatchFillStyle)result.Document.Styles[r.FillStyleId!.Value]).HatchScale == 2);
    }

    [Fact]
    public async Task GradientColoursWithoutTheirMarkerGroupStillStartTheNextColour()
    {
        var hatch =
            "0\nHATCH\n8\n0\n2\nSOLID\n70\n1\n91\n1\n92\n2\n72\n0\n73\n1\n93\n4\n" +
            "10\n0\n20\n0\n10\n10\n20\n0\n10\n10\n20\n10\n10\n0\n20\n10\n97\n0\n" +
            "75\n0\n76\n1\n450\n1\n451\n0\n452\n0\n453\n2\n460\n0\n461\n0\n462\n1\n63\n1\n63\n5\n470\nLINEAR\n";

        var result = await ImportAsync(Dxf(hatch));

        var region = Assert.Single(result.Document.Entities.Values.OfType<CadRegion>());
        var gradient = Assert.IsType<CadGradientFillStyle>(result.Document.Styles[region.FillStyleId!.Value]);
        Assert.Equal(CadDxfAciPalette.ToColor(1), gradient.Stops[0].Color);
        Assert.Equal(CadDxfAciPalette.ToColor(5), gradient.Stops[^1].Color);
    }

    public static TheoryData<string, string> MalformedFiles() => new()
    {
        { Dxf(Line) + "0\nLINE\n", "Trailing data after DXF EOF." },
        { "0\nLINE\n" + Dxf(Line), "Expected a DXF SECTION." },
        { "0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n0\nEOF\n", "DXF is incomplete." },
        { Dxf(Line).Replace("AC1018", "AC1001", StringComparison.Ordinal), "Unsupported DXF version: AC1001" },
        { "abc\n" + Dxf(Line), "Invalid or binary DXF group stream near line 1." },
        { Dxf(Line) + "5", "Truncated DXF group pair." },
        { Dxf(Line, "0\nBLOCK\n2\nB\n10\n0\n20\n0\n" + Line), "Unterminated DXF block." },
        { Dxf(Line, Block("B", Line) + Block("B", Line)), "Invalid or duplicate block name." },
        { Dxf(Line, Block("A", Insert("B")) + Block("B", Insert("A"))), "DXF block graph is cyclic or too deep." },
        { Dxf("0\nLWPOLYLINE\n8\n0\n90\n2\n70\n1.5\n10\n0\n20\n0\n10\n1\n20\n0\n"), "Invalid DXF integer in LWPOLYLINE, group 70, near line" },
        { Dxf("999\ncomment\n" + "5\nAB\n" + Line).Replace("\n1\n21\n1\n", "\n" + new string('9', 65_600) + "\n21\n1\n", StringComparison.Ordinal),
            "DXF exceeds its group/text budget." },
        { Dxf(Line).Replace("\n1\n21\n1\n", "\n" + new string('9', 200_000) + "\n21\n1\n", StringComparison.Ordinal),
            "DXF exceeds its group/text budget." },
    };

    [Theory]
    [MemberData(nameof(MalformedFiles))]
    public async Task MalformedFilesAreRejectedWithTheReason(string text, string reason)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(text));
        Assert.StartsWith(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BlockGraphsAndObjectCountsBeyondTheLimitsAreRejected()
    {
        // B and C are checked first, so A's depth comes from B's saved result rather than the walk.
        var deep = Dxf(Line, Block("B", Insert("C")) + Block("C", Line) + Block("A", Insert("B")));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(deep, new CadDxfLimits(MaximumBlockDepth: 2)));
        Assert.Equal("DXF block graph is too deep.", error.Message);
        Assert.Equal(4, (await ImportAsync(deep, new CadDxfLimits(MaximumBlockDepth: 3))).Imported); // the model line, C's line and the inserts in A and B

        var wide = Dxf(Line, Block("B", Insert("C") + Insert("C")) + Block("C", Line));
        error = await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(wide, new CadDxfLimits(MaximumExpandedBlockInstances: 1)));
        Assert.Equal("DXF block graph exceeds the expanded block instance budget.", error.Message);

        error = await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(Dxf(Line + Line), new CadDxfLimits(MaximumEntities: 1)));
        Assert.Equal("DXF exceeds its object budget.", error.Message);

        error = await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(Dxf(Line), new CadDxfLimits(MaximumBytes: 10)));
        Assert.Equal("DXF exceeds the file budget.", error.Message);
    }

    [Fact]
    public async Task AnExplicitlyUnitlessSourceUnitStillRequiresAUnit()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path, Dxf(Line));
        try
        {
            var error = await Assert.ThrowsAsync<CadDxfUnitRequiredException>(() => new CadDxfStorage().ImportAsync(path, CadUnit.Unitless));
            Assert.Equal(4, error.DeclaredCode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void EncodingDetectionFollowsTheDeclaredCodePage()
    {
        var header = Encoding.ASCII.GetBytes("0\nSECTION\n2\nHEADER\n9\n$DWGCODEPAGE\n3\n");
        byte[] Declared(string codePage, params byte[] body) =>
            [.. header, .. Encoding.ASCII.GetBytes(codePage + "\n"), .. body];

        Assert.Equal(65001, CadDxfStorage.DetectEncoding(Encoding.UTF8.GetBytes("0\nEOF\n")).CodePage);
        Assert.Equal(65001, CadDxfStorage.DetectEncoding([0xEF, 0xBB, 0xBF, 0xFF]).CodePage);
        Assert.Equal(932, CadDxfStorage.DetectEncoding(Declared("ANSI_932", 0x82, 0xA0)).CodePage);
        Assert.Equal(936, CadDxfStorage.DetectEncoding(Declared("GB2312", 0xB0, 0xA1)).CodePage);
        Assert.Equal(950, CadDxfStorage.DetectEncoding(Declared("BIG5", 0xA4, 0x40)).CodePage);
        var error = Assert.Throws<InvalidDataException>(() => CadDxfStorage.DetectEncoding(Declared("ANSI_99999", 0xFF)));
        Assert.Equal("DXF code page 99999 is not supported.", error.Message);
    }

    [Fact]
    public void StreamEncodingDetectionStopsAfterTheHeadAndChecksTheLastSequence()
    {
        // Invalid UTF-8 at once and more than the 1 MiB head: the declared code page decides, without reading it all.
        var body = new byte[1_200_000];
        Array.Fill(body, (byte)'a');
        var declared = Encoding.ASCII.GetBytes("9\n$DWGCODEPAGE\n3\nANSI_1252\n");
        declared.CopyTo(body, 0);
        body[declared.Length] = 0xFF;
        using (var stream = new MemoryStream(body))
            Assert.Equal(1252, CadDxfStorage.DetectEncoding(stream, CancellationToken.None).CodePage);

        // Valid until a multi-byte sequence the end of the file cuts short.
        byte[] truncated = [.. Encoding.ASCII.GetBytes("9\n$DWGCODEPAGE\n3\nANSI_932\n"), 0xE3, 0x81];
        using (var stream = new MemoryStream(truncated))
            Assert.Equal(932, CadDxfStorage.DetectEncoding(stream, CancellationToken.None).CodePage);
    }

    [Theory]
    [InlineData(@"\{a\}\\b", @"{a}\b")]
    [InlineData(@"\Uzz", "Uzz")]
    [InlineData(@"\M+18140x", "　x")]
    [InlineData(@"\M+1zzzz", "M+1zzzz")]
    [InlineData(@"\Xq", "Xq")]
    [InlineData(@"\H2.5x;tall\P\~end", "tall\n end")]
    public void MTextFormattingCodesAreStrippedOrDecoded(string input, string expected)
    {
        Assert.Equal(expected, CadDxfStorage.StripMTextFormatting(input));
    }

    [Fact]
    public void ExportSummaryReportsEveryLossBeforeAnythingIsWritten()
    {
        var doc = CadDocument.Create("losses");
        doc.DocumentSettings.SetUnit(CadUnit.Unitless);
        var slash = doc.CreateLayer("a/b", CadColor.Red, CadLineWeight.Default);
        doc.CreateLayer("a_b", CadColor.Blue, CadLineWeight.Default);
        doc.AddLine(new(0, 0), new(1, 0), layerId: slash);
        var layout = doc.CreateLayout("Sheet");
        var paper = doc.AddLine(new(0, 0), new(1, 1));
        doc.MoveEntityToBlock(paper.Id, doc.GetLayout(layout).PaperSpaceBlockId);
        doc.AddCircle(new(5, 5), 2, fillStyleId: doc.CreateSolidFillStyle("Solid", CadColor.Green));
        var dashDotDot = doc.AddLine(new(0, 2), new(5, 2));
        dashDotDot.SetStrokeStyle(dashDotDot.StrokeStyle with { DashStyle = CadStrokeDashStyle.DashDotDot });
        var odd = doc.AddLine(new(0, 3), new(5, 3));
        odd.SetLineWeight(new CadLineWeight(0.33));
        doc.AddCompositePath(new CadPointD(0, 5), [new CadCompositeSplineSegment([new(2, 7), new(4, 5)])]);

        var report = new CadDxfStorage().AnalyzeExport(doc);

        Assert.Equal(1, report["Paper space layout content"]);
        Assert.Equal(1, report["Fill omitted"]);
        Assert.Equal(1, report["DashDotDot substituted"]);
        Assert.Equal(1, report["Line weight rounded to a standard DXF value"]);
        Assert.Equal(2, report["Layer or block name changed to a valid DXF name"]);
        Assert.Equal(1, report["Unitless drawing"]);
        Assert.Equal(1, report["Path with spline segments"]);

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        Assert.Throws<InvalidOperationException>(() => new CadDxfStorage().Export(doc, path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ExportRefusesAnAuthorizationForAnotherPathAndAFileOverItsBudget()
    {
        var doc = CadDocument.Create("budget");
        doc.AddLine(new(0, 0), new(10, 10));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        var other = CadFileRevision.Capture(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf"));

        var error = Assert.Throws<ArgumentException>(() => new CadDxfStorage().Export(doc, path, expected: other));
        Assert.Equal("Overwrite authorization belongs to another path.", error.Message);
        Assert.Throws<InvalidDataException>(() => new CadDxfStorage { Limits = new CadDxfLimits(MaximumBytes: 2000) }.Export(doc, path));
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + ".*.tmp"));
    }

    [Fact]
    public async Task FullCircleArcsDottedLinesAndLongMultiLineTextRoundTrip()
    {
        var doc = CadDocument.Create("emit");
        doc.AddArc(new(0, 0), 5, 0, Math.PI * 2);
        var dot = doc.AddLine(new(0, 10), new(10, 10));
        dot.SetStrokeStyle(dot.StrokeStyle with { DashStyle = CadStrokeDashStyle.Dot });
        var dashDot = doc.AddLine(new(0, 20), new(10, 20));
        dashDot.SetStrokeStyle(dashDot.StrokeStyle with { DashStyle = CadStrokeDashStyle.DashDot });
        var text = "Café " + new string('w', 300) + "\r\nsecond\rthird\nfourth";
        doc.AddText(text, new(0, 30), 2);
        doc.AddCompositePath(
            new CadPointD(20, 0),
            [new CadCompositeLineSegment(new(30, 0)), new CadCompositeLineSegment(new(30, 10))],
            closed: true);

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        try
        {
            await new CadDxfStorage().ExportAsync(doc, path, allowLoss: true);
            var dxf = await File.ReadAllTextAsync(path);
            Assert.Contains("Caf\\U+00E9", dxf, StringComparison.Ordinal);
            Assert.Contains("\r\n3\r\n", dxf, StringComparison.Ordinal); // MTEXT continues in 250-character chunks

            var loaded = (await new CadDxfStorage().ImportAsync(path)).Document;

            var circle = Assert.Single(loaded.Entities.Values.OfType<CadCircle>());
            Assert.Equal(5, circle.Radius, 9);
            var lines = loaded.Entities.Values.OfType<CadLine>().ToDictionary(l => Math.Round(l.Start.Y));
            Assert.Equal(CadStrokeDashStyle.Dot, lines[10].StrokeStyle.DashStyle);
            Assert.Equal(CadStrokeDashStyle.DashDot, lines[20].StrokeStyle.DashStyle);
            var loadedText = Assert.Single(loaded.Entities.Values.OfType<CadText>()).Text;
            Assert.Equal(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'), loadedText.Replace("\r\n", "\n", StringComparison.Ordinal));
            var polyline = Assert.Single(loaded.Entities.Values.OfType<CadPolyline>());
            Assert.True(polyline.Closed);
            Assert.Equal(3, polyline.Points.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string Block(string name, string content) =>
        $"0\nBLOCK\n8\n0\n2\n{name}\n70\n0\n10\n0\n20\n0\n{content}0\nENDBLK\n8\n0\n";

    private static string Insert(string name) => $"0\nINSERT\n8\n0\n2\n{name}\n10\n0\n20\n0\n";

    private static string Dxf(string entities, string blocks = "") =>
        "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
        (blocks.Length > 0 ? $"0\nSECTION\n2\nBLOCKS\n{blocks}0\nENDSEC\n" : "") +
        $"0\nSECTION\n2\nENTITIES\n{entities}0\nENDSEC\n0\nEOF\n";

    private static async Task<CadDxfResult> ImportAsync(string text, CadDxfLimits? limits = null)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path, text);
        try { return await new CadDxfStorage { Limits = limits ?? new() }.ImportAsync(path); }
        finally { File.Delete(path); }
    }
}
