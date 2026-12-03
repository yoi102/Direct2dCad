using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// Gradient region fills as AutoCAD gradient HATCHes (450 = 1, 460 angle, 461 shift, 421 colours, 470 name). Export
/// wrote only solid gradients, so a gradient region lost its fill, and import read a gradient HATCH as a solid fill of
/// the entity colour.
/// </summary>
public sealed partial class DxfGradientHatchTests(ITestOutputHelper output)
{
    private const string Simplified = "Gradient simplified to two colours";

    [Fact]
    public async Task ALinearGradientIsWrittenAsALinearGradientHatch()
    {
        var document = CadDocument.Create("linear");
        var fill = document.CreateGradientFillStyle("linear", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)]);
        Square(document, fill);

        var (report, hatch) = await ExportHatch(document);

        Assert.DoesNotContain("Fill omitted", report.Keys);
        Assert.DoesNotContain(Simplified, report.Keys);
        Assert.Equal("SOLID", Value(hatch, 2));
        Assert.Equal("1", Value(hatch, 70));
        Assert.Equal([450, 451, 460, 461, 452, 462, 453, 463, 421, 463, 421, 470], GradientCodes(hatch));
        Assert.Equal("1", Value(hatch, 450));
        Assert.Equal(0, Number(hatch, 460), 12);
        Assert.Equal(0, Number(hatch, 461), 12);
        Assert.Equal("2", Value(hatch, 453));
        Assert.Equal([0xFF0000, 0x0000FF], Colours(hatch));
        Assert.Equal("LINEAR", Value(hatch, 470));
    }

    [Fact]
    public async Task ARadialGradientIsWrittenAsASphereWithItsCentreColourSecond()
    {
        // AutoCAD's SPHERICAL has colour 2 at the centre and colour 1 at the inscribed circle.
        var document = CadDocument.Create("radial");
        var fill = document.CreateGradientFillStyle("radial", CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Blue)]);
        Square(document, fill);

        var (report, hatch) = await ExportHatch(document);

        Assert.DoesNotContain(Simplified, report.Keys);
        Assert.Equal("SPHERICAL", Value(hatch, 470));
        Assert.Equal([0x0000FF, 0xFFFFFF], Colours(hatch));
        Assert.Equal(0, Number(hatch, 461), 12);
    }

    [Fact]
    public async Task ALinearAngleIsWrittenAsTheDrawingAngleOfItsLinesOfEqualColour()
    {
        // Ours is stretched over the 200 x 100 frame: atan(0.5) in the frame has lines of equal colour at 45 degrees
        // in the drawing. At the scale that runs from corner to corner, AutoCAD draws it the same.
        var document = CadDocument.Create("angle");
        var angle = Math.Atan(0.5);
        var fill = document.CreateGradientFillStyle("angle", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)],
            gradientAngle: angle, gradientScale: Math.Cos(angle) + Math.Sin(angle));
        Rectangle(document, fill, 200, 100);

        var (report, hatch) = await ExportHatch(document);

        Assert.Equal(Math.PI / 4, Number(hatch, 460), 12);
        Assert.DoesNotContain(Simplified, report.Keys);
    }

    public static TheoryData<string> SimplifiedCases => new() { "three stops", "scaled", "moved centre", "stops of different opacity" };

    [Theory]
    [MemberData(nameof(SimplifiedCases))]
    public async Task WhatAutoCadCannotHoldIsReportedAndTheEndStopsAreWritten(string simplification)
    {
        var document = CadDocument.Create("simplified");
        CadGradientStop[] stops = simplification switch
        {
            "three stops" => [new(0, CadColor.Red), new(0.5, CadColor.Green), new(1, CadColor.Blue)],
            "stops of different opacity" => [new(0, CadColor.Red), new(1, CadColor.FromArgb(55, 0, 0, 255))],
            _ => [new(0, CadColor.Red), new(1, CadColor.Blue)]
        };
        var fill = document.CreateGradientFillStyle("simplified", CadGradientKind.Linear, stops,
            gradientScale: simplification == "scaled" ? 2 : 1,
            gradientOrigin: new CadPointD(3, 1), isCentered: simplification != "moved centre");
        Square(document, fill);

        var (report, hatch) = await ExportHatch(document);

        Assert.Equal(1, report[Simplified]);
        Assert.Equal([0xFF0000, 0x0000FF], Colours(hatch));
        if (simplification == "stops of different opacity")
            Assert.Equal(0x02000000 | 155, int.Parse(Value(hatch, 440), CultureInfo.InvariantCulture));
    }

    public static TheoryData<string> RoundTripCases => new()
    {
        "linear", "linear at an angle on a long frame", "radial", "radial shifted as AutoCAD shifts", "three stops", "scaled and moved", "translucent"
    };

    [Theory]
    [MemberData(nameof(RoundTripCases))]
    public async Task OurOwnImportReadsBackAGradientThatExportsTheSame(string arrangement)
    {
        var document = CadDocument.Create("round trip");
        var (width, height) = arrangement == "linear at an angle on a long frame" ? (200.0, 100.0) : (100.0, 100.0);
        var kind = arrangement.StartsWith("radial", StringComparison.Ordinal) ? CadGradientKind.Radial : CadGradientKind.Linear;
        var colour = arrangement == "translucent" ? CadColor.FromArgb(128, 255, 0, 0) : CadColor.Red;
        CadGradientStop[] stops = arrangement == "three stops"
            ? [new(0, colour), new(0.5, CadColor.Green), new(1, CadColor.Blue)]
            : [new(0, colour), new(1, arrangement == "translucent" ? CadColor.FromArgb(128, 0, 0, 255) : CadColor.Blue)];
        var angle = arrangement.Contains("angle", StringComparison.Ordinal) ? 0.4 : 0;
        // AutoCAD's shift moves the centre up and left by a quarter of the 100 x 100 extents.
        var origin = arrangement switch
        {
            "radial shifted as AutoCAD shifts" => new CadPointD(-25, 25),
            "scaled and moved" => new CadPointD(7, -2),
            _ => CadPointD.Origin
        };
        var fill = document.CreateGradientFillStyle("round trip", kind, stops, angle,
            gradientScale: arrangement == "scaled and moved" ? 1.5 : 1, gradientOrigin: origin, isCentered: origin == CadPointD.Origin);
        Rectangle(document, fill, width, height);

        var (_, first) = await ExportHatch(document);
        var imported = await ExportImport(document);
        var region = Assert.Single(imported.Entities.Values.OfType<CadRegion>());
        var importedFill = Assert.IsType<CadGradientFillStyle>(imported.Styles[region.FillStyleId!.Value]);
        var (report, second) = await ExportHatch(imported);

        Assert.Equal(kind, importedFill.GradientKind);
        Assert.Equal(stops[0].Color, importedFill.Stops[0].Color);
        Assert.Equal(stops[^1].Color with { A = importedFill.Stops[^1].Color.A }, importedFill.Stops[^1].Color);
        Assert.Equal(Gradient(first), Gradient(second));
        Assert.Equal(Value(first, 420), Value(second, 420));
        Assert.Equal(first.Pairs.FirstOrDefault(p => p.Code == 440).Value, second.Pairs.FirstOrDefault(p => p.Code == 440).Value);
        // What came back is exactly what AutoCAD holds.
        Assert.DoesNotContain(Simplified, report.Keys);
        if (arrangement == "radial shifted as AutoCAD shifts")
        {
            Assert.Equal(1, Number(first, 461), 12);
            Assert.False(importedFill.IsCentered);
            Assert.Equal(origin, importedFill.GradientOrigin);
        }
    }

    public static TheoryData<string, double, CadGradientKind, string[], double, bool, double, double> AutoCadNames => new()
    {
        // name, shift, kind, stop colours from first to last, scale, centred, origin x and y on the 100 x 100 frame
        { "LINEAR", 0, CadGradientKind.Linear, ["#FF0000", "#0000FF"], 1, true, 0, 0 },
        { "CYLINDER", 0, CadGradientKind.Linear, ["#FF0000", "#0000FF", "#FF0000"], 1, true, 0, 0 },
        { "INVCYLINDER", 0, CadGradientKind.Linear, ["#0000FF", "#FF0000", "#0000FF"], 1, true, 0, 0 },
        { "SPHERICAL", 0, CadGradientKind.Radial, ["#0000FF", "#FF0000"], 1, true, 0, 0 },
        { "SPHERICAL", 1, CadGradientKind.Radial, ["#0000FF", "#FF0000"], 1, false, -25, 25 },
        { "INVSPHERICAL", 0, CadGradientKind.Radial, ["#FF0000", "#0000FF"], 1, true, 0, 0 },
        { "HEMISPHERICAL", 0, CadGradientKind.Radial, ["#0000FF", "#FF0000"], 2, false, 0, -50 },
        { "INVHEMISPHERICAL", 0, CadGradientKind.Radial, ["#FF0000", "#0000FF"], 2, false, 0, -50 },
        { "CURVED", 0, CadGradientKind.Linear, ["#0000FF", "#FF0000"], 1, true, 0, 0 },
        { "INVCURVED", 0, CadGradientKind.Linear, ["#FF0000", "#0000FF"], 1, true, 0, 0 }
    };

    [Theory]
    [MemberData(nameof(AutoCadNames))]
    public async Task AnAutoCadGradientImportsAsTheClosestGradient(
        string name, double shift, CadGradientKind kind, string[] colours, double scale, bool centred, double originX, double originY)
    {
        var result = await Import(GradientHatch(name, 0, shift, 0xFF0000, 0x0000FF));

        var region = Assert.Single(result.Document.Entities.Values.OfType<CadRegion>());
        var fill = Assert.IsType<CadGradientFillStyle>(result.Document.Styles[region.FillStyleId!.Value]);
        Assert.Equal(kind, fill.GradientKind);
        Assert.Equal(colours, fill.Stops.Select(stop => $"#{stop.Color.R:X2}{stop.Color.G:X2}{stop.Color.B:X2}").ToArray());
        Assert.Equal(scale, fill.GradientScale, 12);
        Assert.Equal(centred, fill.IsCentered);
        Assert.Equal(originX, fill.GradientOrigin.X, 9);
        Assert.Equal(originY, fill.GradientOrigin.Y, 9);
        // CURVED runs from the bottom up: a quarter turn from AutoCAD's angle.
        Assert.Equal(name.EndsWith("CURVED", StringComparison.Ordinal) ? Math.PI / 2 : 0, fill.GradientAngle, 12);
    }

    [Fact]
    public async Task AnAutoCadAngleTurnsTheGradientAndItsHemisphere()
    {
        var linear = await Import(GradientHatch("LINEAR", Math.PI / 4, 0, 0xFF0000, 0x0000FF));
        var hemisphere = await Import(GradientHatch("HEMISPHERICAL", Math.PI / 2, 0, 0xFF0000, 0x0000FF));

        var linearFill = (CadGradientFillStyle)linear.Document.Styles[linear.Document.Entities.Values.OfType<CadRegion>().Single().FillStyleId!.Value];
        Assert.Equal(Math.PI / 4, linearFill.GradientAngle, 12);
        // From corner to corner of the square, as AutoCAD runs it across the extents.
        Assert.Equal(Math.Sqrt(2), linearFill.GradientScale, 12);
        var hemisphereFill = (CadGradientFillStyle)hemisphere.Document.Styles[hemisphere.Document.Entities.Values.OfType<CadRegion>().Single().FillStyleId!.Value];
        // A quarter turn counter-clockwise moves the hemisphere's centre from the bottom edge to the right edge.
        Assert.Equal(50, hemisphereFill.GradientOrigin.X, 9);
        Assert.Equal(0, hemisphereFill.GradientOrigin.Y, 9);
    }

    [Fact]
    public async Task AOneColourGradientBlendsItsColourByTheTintAndTheHatchOpacityApplies()
    {
        var dark = await Import(GradientHatch("LINEAR", 0, 0, 0x804020, null, oneColour: true, tint: 0.25, transparency: 0x02000080));

        var fill = (CadGradientFillStyle)dark.Document.Styles[dark.Document.Entities.Values.OfType<CadRegion>().Single().FillStyleId!.Value];
        Assert.Equal(CadColor.FromArgb(128, 0x80, 0x40, 0x20), fill.Stops[0].Color);
        // Half way from the colour to black.
        Assert.Equal(CadColor.FromArgb(128, 0x40, 0x20, 0x10), fill.Stops[1].Color);
    }

    [Fact]
    public async Task AGradientHatchOfSolidKindStaysASolidFill()
    {
        var result = await Import(GradientHatch("LINEAR", 0, 0, 0xFF0000, 0x0000FF, kind: 0));

        var fill = Assert.IsType<CadGradientFillStyle>(
            result.Document.Styles[result.Document.Entities.Values.OfType<CadRegion>().Single().FillStyleId!.Value]);
        Assert.True(fill.IsSolid);
    }

    [Fact]
    public async Task AutoCadOpensTheGradientHatchesAndReadsThemBackWhenItsCoreConsoleIsConfigured()
    {
        var console = Environment.GetEnvironmentVariable("DIRECT2DCAD_ACCORECONSOLE");
        if (string.IsNullOrEmpty(console) || !File.Exists(console)) { output.WriteLine("DIRECT2DCAD_ACCORECONSOLE is not set; AutoCAD was not run."); return; }
        var document = CadDocument.Create("gradients");
        var angle = Math.Atan(0.5);
        document.AddRegion([Box(0, 0, 200, 100)], fillStyleId: document.CreateGradientFillStyle("linear", CadGradientKind.Linear,
            [new(0, CadColor.Red), new(1, CadColor.Blue)], gradientAngle: angle, gradientScale: Math.Cos(angle) + Math.Sin(angle)));
        document.AddRegion([Box(300, 0, 100, 100)], fillStyleId: document.CreateGradientFillStyle("radial", CadGradientKind.Radial,
            [new(0, CadColor.White), new(1, CadColor.FromArgb(128, 0, 128, 0))]));
        document.AddRegion([Box(450, 0, 100, 100)], fillStyleId: document.CreateGradientFillStyle("shifted", CadGradientKind.Radial,
            [new(0, CadColor.FromRgb(255, 255, 0)), new(1, CadColor.Blue)], gradientOrigin: new CadPointD(-25, 25), isCentered: false));
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(directory);
        try
        {
            var dxf = Path.Combine(directory, "gradients.dxf");
            var report = Path.Combine(directory, "gradients.txt").Replace('\\', '/');
            var saved = Path.Combine(directory, "acad.dxf").Replace('\\', '/');
            await new CadDxfStorage().ExportAsync(document, dxf, true);
            // One line per HATCH as entget gives it back: gradient flag, name, angle, shift, colour count and colours.
            var script = Path.Combine(directory, "read.scr");
            await File.WriteAllTextAsync(script, $"_.FILEDIA\r\n0\r\n_.DXFIN\r\n\"{dxf}\"\r\n" +
                $"(progn (setq f (open \"{report}\" \"w\")) (setq s (ssget \"_X\" '((0 . \"HATCH\")))) (setq i 0) " +
                "(while (< i (sslength s)) (setq d (entget (ssname s i))) " +
                "(write-line (strcat (itoa (cdr (assoc 450 d))) \" \" (cdr (assoc 470 d)) \" \" (rtos (cdr (assoc 460 d)) 2 12) \" \" " +
                "(rtos (cdr (assoc 461 d)) 2 12) \" \" (itoa (cdr (assoc 453 d))) " +
                "(apply 'strcat (mapcar '(lambda (p) (strcat \" \" (itoa (cdr p)))) (vl-remove-if-not '(lambda (p) (= (car p) 421)) d)))) f) " +
                "(setq i (1+ i))) (close f) (princ))\r\n" +
                $"(command \"_.DXFOUT\" \"{saved}\" \"_V\" \"2018\" \"16\")\r\n_.QUIT\r\n_Y\r\n");
            var (_, text) = Run(console, ["/s", script, "/l", "en-US"], 300_000);
            Assert.True(File.Exists(report), text);
            var lines = (await File.ReadAllLinesAsync(report)).Order(StringComparer.Ordinal).ToArray();
            output.WriteLine(string.Join(Environment.NewLine, lines));
            Assert.Equal(3, lines.Length); // Fewer when AutoCAD rejected the file or a hatch.
            var hatches = lines.Select(line => line.Split(' ')).ToDictionary(parts => (parts[1], double.Parse(parts[3], CultureInfo.InvariantCulture)));
            AssertHatch(hatches[("LINEAR", 0)], Math.PI / 4, 0xFF0000, 0x0000FF);
            AssertHatch(hatches[("SPHERICAL", 0)], 0, 0x008000, 0xFFFFFF);
            AssertHatch(hatches[("SPHERICAL", 1)], 0, 0x0000FF, 0xFFFF00);

            // AutoCAD's own DXF of the same drawing reads back as the gradients that were exported.
            Assert.True(File.Exists(saved), text);
            var reread = (await new CadDxfStorage().ImportAsync(saved)).Document;
            var fills = reread.Entities.Values.OfType<CadRegion>().Select(region => (CadGradientFillStyle)reread.Styles[region.FillStyleId!.Value])
                .OrderBy(fill => fill.GradientKind).ThenBy(fill => fill.IsCentered).ToArray();
            Assert.Equal(3, fills.Length);
            Assert.Equal(angle, fills[0].GradientAngle, 9);
            Assert.Equal(Math.Cos(angle) + Math.Sin(angle), fills[0].GradientScale, 9);
            Assert.Equal(new CadPointD(-25, 25), fills[1].GradientOrigin);
            Assert.False(fills[1].IsCentered);
            // One opacity for the whole HATCH: the mean of the end stops'.
            Assert.Equal(CadColor.FromArgb(192, 255, 255, 255), fills[2].Stops[0].Color);
        }
        finally { Directory.Delete(directory, true); }

        static void AssertHatch(string[] parts, double angle, int colour1, int colour2)
        {
            Assert.Equal("1", parts[0]);
            Assert.Equal(angle, double.Parse(parts[2], CultureInfo.InvariantCulture), 9);
            Assert.Equal("2", parts[4]);
            Assert.Equal([colour1, colour2], parts[5..].Select(p => int.Parse(p, CultureInfo.InvariantCulture) & 0xFFFFFF).ToArray());
        }
    }

    private static CadRegionContour Box(double x, double y, double width, double height) => new([
        CadPlanarPrimitive.Line(new(x, y), new(x + width, y)), CadPlanarPrimitive.Line(new(x + width, y), new(x + width, y + height)),
        CadPlanarPrimitive.Line(new(x + width, y + height), new(x, y + height)), CadPlanarPrimitive.Line(new(x, y + height), new(x, y))]);

    private static void Square(CadDocument document, StyleId fill) => Rectangle(document, fill, 100, 100);

    private static void Rectangle(CadDocument document, StyleId fill, double width, double height) =>
        document.AddRegion([Box(0, 0, width, height)], fillStyleId: fill);

    // A HATCH over the 100 x 100 square at the origin, in millimetres, laid out as AutoCAD writes a gradient.
    private static string GradientHatch(string name, double angle, double shift, int colour1, int? colour2,
        bool oneColour = false, double tint = 1, int? transparency = null, int kind = 1)
    {
        var text = new StringBuilder("0\nHATCH\n8\n0\n");
        if (transparency is { } t)
            text.Append(CultureInfo.InvariantCulture, $"440\n{t}\n");
        text.Append("100\nAcDbHatch\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n2\nSOLID\n70\n1\n71\n0\n91\n1\n92\n2\n72\n0\n73\n1\n93\n4\n" +
                    "10\n0\n20\n0\n10\n100\n20\n0\n10\n100\n20\n100\n10\n0\n20\n100\n97\n0\n75\n0\n76\n1\n98\n1\n10\n0\n20\n0\n");
        text.Append(CultureInfo.InvariantCulture,
            $"450\n{kind}\n451\n0\n460\n{angle:R}\n461\n{shift:R}\n452\n{(oneColour ? 1 : 0)}\n462\n{tint:R}\n453\n{(colour2 is null ? 1 : 2)}\n");
        text.Append(CultureInfo.InvariantCulture, $"463\n0\n63\n5\n421\n{colour1}\n");
        if (colour2 is { } second)
            text.Append(CultureInfo.InvariantCulture, $"463\n1\n63\n2\n421\n{second}\n");
        text.Append(CultureInfo.InvariantCulture, $"470\n{name}\n");
        return "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
               $"0\nSECTION\n2\nENTITIES\n{text}0\nENDSEC\n0\nEOF\n";
    }

    private static async Task<CadDxfResult> Import(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path, text);
        try { return await new CadDxfStorage().ImportAsync(path); }
        finally { File.Delete(path); }
    }

    private static async Task<(IReadOnlyDictionary<string, int> Report, DxfRecord Hatch)> ExportHatch(CadDocument document)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        try
        {
            var storage = new CadDxfStorage();
            await storage.ExportAsync(document, path, true);
            return (storage.AnalyzeExport(document), Assert.Single(ReadRecords(path), record => record.Type == "HATCH"));
        }
        finally { File.Delete(path); }
    }

    private static async Task<CadDocument> ExportImport(CadDocument document)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        try
        {
            await new CadDxfStorage().ExportAsync(document, path, true);
            return (await new CadDxfStorage().ImportAsync(path)).Document;
        }
        finally { File.Delete(path); }
    }

    private static int[] GradientCodes(DxfRecord hatch) =>
        hatch.Pairs.SkipWhile(pair => pair.Code != 450).Select(pair => pair.Code).TakeWhile(code => code < 1000).ToArray();

    // The gradient groups, which must come back the same.
    private static string Gradient(DxfRecord hatch) =>
        string.Join("|", hatch.Pairs.SkipWhile(pair => pair.Code != 450).Select(pair => $"{pair.Code}={pair.Value}"));

    private static int[] Colours(DxfRecord hatch) =>
        hatch.Pairs.Where(pair => pair.Code == 421).Select(pair => int.Parse(pair.Value, CultureInfo.InvariantCulture)).ToArray();

    private static string Value(DxfRecord record, int code) => record.Pairs.First(p => p.Code == code).Value;

    private static double Number(DxfRecord record, int code) => double.Parse(Value(record, code), CultureInfo.InvariantCulture);

    private sealed record DxfRecord(string Type, List<(int Code, string Value)> Pairs);

    private static List<DxfRecord> ReadRecords(string path)
    {
        var lines = File.ReadAllLines(path, Encoding.UTF8); var records = new List<DxfRecord>(); DxfRecord? current = null;
        for (var i = 0; i + 1 < lines.Length; i += 2)
        {
            var code = int.Parse(lines[i], CultureInfo.InvariantCulture); var value = lines[i + 1];
            if (code == 0) { current = new(value, []); records.Add(current); }
            else current?.Pairs.Add((code, value));
        }
        return records;
    }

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
}
