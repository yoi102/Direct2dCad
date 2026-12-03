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
/// AutoCAD's gradients through the app and back: CYLINDER and HEMISPHERICAL kept their names, one gradient stayed one
/// style, a malformed gradient colour did not abort the import, the import said what it approximates and a centred
/// radial gradient was written turned. Where AutoCAD draws each name was measured on plots from AutoCAD 2026's core
/// console; the notes above CadDxfStorage.GradientFill describe it.
/// </summary>
public sealed partial class DxfGradientHatchTests
{
    private const string Approximated = "Gradient approximated";
    private const string ColourSubstituted = "ACI color substituted";

    public static TheoryData<string, double, double, string, double, double, int, int> AutoCadRoundTrips => new()
    {
        // As AutoCAD wrote it on the 100 x 100 square (colour 1 red, colour 2 blue), then as the app writes it back.
        { "CYLINDER", 0.3, 0, "CYLINDER", 0.3, 0, 0xFF0000, 0x0000FF },
        { "INVCYLINDER", 0.3, 0, "CYLINDER", 0.3, 0, 0x0000FF, 0xFF0000 },
        { "HEMISPHERICAL", 0, 0, "HEMISPHERICAL", 0, 0, 0xFF0000, 0x0000FF },
        { "HEMISPHERICAL", Math.PI / 2, 0, "HEMISPHERICAL", Math.PI / 2, 0, 0xFF0000, 0x0000FF },
        { "HEMISPHERICAL", 0.7, 0, "HEMISPHERICAL", 0.7, 0, 0xFF0000, 0x0000FF },
        { "INVHEMISPHERICAL", 0, 0, "HEMISPHERICAL", 0, 0, 0x0000FF, 0xFF0000 },
        { "SPHERICAL", Math.PI / 4, 1, "SPHERICAL", Math.PI / 4, 1, 0xFF0000, 0x0000FF },
        { "SPHERICAL", 0.5, 0, "SPHERICAL", 0.5, 0, 0xFF0000, 0x0000FF },
        { "INVSPHERICAL", 0, 0, "SPHERICAL", 0, 0, 0x0000FF, 0xFF0000 },
        { "LINEAR", 0.3, 0, "LINEAR", 0.3, 0, 0xFF0000, 0x0000FF }
    };

    [Theory]
    [MemberData(nameof(AutoCadRoundTrips))]
    public async Task AnAutoCadGradientOnASquareComesBackAsTheSameAutoCadGradient(
        string name, double angle, double shift, string writtenName, double writtenAngle, double writtenShift, int colour1, int colour2)
    {
        var result = await Import(GradientHatch(name, angle, shift, 0xFF0000, 0x0000FF));
        var (report, hatch) = await ExportHatch(result.Document);

        // The INV names are the same gradient with the colours swapped.
        Assert.Equal(writtenName, Value(hatch, 470));
        Assert.Equal(writtenAngle, Number(hatch, 460), 12);
        Assert.Equal(writtenShift, Number(hatch, 461), 12);
        Assert.Equal([colour1, colour2], Colours(hatch));
        Assert.DoesNotContain(Approximated, result.Unsupported.Keys);
        Assert.DoesNotContain(Simplified, report.Keys);
    }

    [Fact]
    public async Task AutoCadSpheresImportWhereAutoCadDrawsThem()
    {
        // AutoCAD lays a sphere out in a square whose side is the larger width of the extents along the turned axes: 141.4
        // on the 100 x 100 square at 45 degrees. Its plots put the shifted centre there on the left edge and the
        // hemisphere's on the bottom right corner; on the 200 x 100 frame at 90 degrees the shifted centre lies 50 left and
        // 50 down, which our radial gradient, stretched over the frame, holds as 50 left and 25 down.
        var turned = await Import(GradientHatches((0, 0, 100, 100, "SPHERICAL", Math.PI / 4, 1)));
        var hemisphere = await Import(GradientHatches((0, 0, 100, 100, "HEMISPHERICAL", Math.PI / 4, 0)));
        var wide = await Import(GradientHatches((0, 0, 200, 100, "SPHERICAL", Math.PI / 2, 1)));
        var half = await Import(GradientHatches((0, 0, 100, 100, "SPHERICAL", 0, 0.5)));

        AssertSphere(turned, Math.Sqrt(2), -50, 0);
        AssertSphere(hemisphere, 2 * Math.Sqrt(2), 50, -50);
        AssertSphere(wide, 1, -50, -25);
        // AutoCAD draws a shift of 0.25 or 0.5 as it draws 1.
        AssertSphere(half, 1, -25, 25);

        static void AssertSphere(CadDxfResult result, double scale, double x, double y)
        {
            var fill = Assert.IsType<CadGradientFillStyle>(
                result.Document.Styles[Assert.Single(result.Document.Entities.Values.OfType<CadRegion>()).FillStyleId!.Value]);
            Assert.Equal(CadGradientKind.Radial, fill.GradientKind);
            Assert.False(fill.IsCentered);
            Assert.Equal(scale, fill.GradientScale, 9);
            Assert.Equal(x, fill.GradientOrigin.X, 9);
            Assert.Equal(y, fill.GradientOrigin.Y, 9);
        }
    }

    public static TheoryData<string, double, double, double, double, bool> ApproximationCases => new()
    {
        // name, angle, shift, frame width and height, and whether our gradient draws differently from AutoCAD's
        { "LINEAR", 0.3, 0, 200, 100, false },
        { "CYLINDER", 0.3, 0, 200, 100, false },
        { "SPHERICAL", 0.4, 1, 100, 100, false },
        { "HEMISPHERICAL", 0.4, 0, 100, 100, false },
        { "SPHERICAL", 0, 0.5, 100, 100, false },
        // CURVED bends its lines of equal colour.
        { "CURVED", 0, 0, 100, 100, true },
        { "INVCURVED", 0.3, 0, 100, 100, true },
        // A shift bends the blend of every name but SPHERICAL.
        { "LINEAR", 0, 1, 100, 100, true },
        { "CYLINDER", 0, 0.5, 100, 100, true },
        { "HEMISPHERICAL", 0, 1, 100, 100, true },
        // AutoCAD's sphere is a circle, ours is stretched over the frame.
        { "SPHERICAL", 0, 0, 200, 100, true },
        { "HEMISPHERICAL", 0, 0, 100, 200, true },
        { "UNKNOWN", 0, 0, 100, 100, true }
    };

    [Theory]
    [MemberData(nameof(ApproximationCases))]
    public async Task TheImportReportsEachGradientItApproximates(string name, double angle, double shift, double width, double height, bool approximated)
    {
        var result = await Import(GradientHatches((0, 0, width, height, name, angle, shift), (300, 0, width, height, name, angle, shift)));

        Assert.Equal(2, result.Document.Entities.Values.OfType<CadRegion>().Count());
        Assert.Equal(approximated ? 2 : 0, result.Unsupported.GetValueOrDefault(Approximated));
    }

    [Fact]
    public async Task OneLinearGradientOnRegionsOfManySizesStaysOneStyle()
    {
        // Each frame turns the drawing's angle into its own angle in the frame, and the export rounds that drawing angle,
        // so the angles read back differ in their last digits from region to region.
        var document = CadDocument.Create("sizes");
        var fill = document.CreateGradientFillStyle("one", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)],
            gradientAngle: 0.3, gradientScale: Math.Cos(0.3) + Math.Sin(0.3));
        var random = new Random(7);
        for (var i = 0; i < 300; i++)
            document.AddRegion([Box(i * 50, 0, 5 + random.NextDouble() * 40, 5 + random.NextDouble() * 40)], fillStyleId: fill);

        var imported = await ExportImport(document);

        var styles = imported.Entities.Values.OfType<CadRegion>().Select(region => region.FillStyleId!.Value).Distinct().ToArray();
        Assert.Equal(300, imported.Entities.Values.OfType<CadRegion>().Count());
        var style = Assert.IsType<CadGradientFillStyle>(imported.Styles[Assert.Single(styles)]);
        Assert.Equal(0.3, style.GradientAngle, 9);

        // Frames of other shapes still need their own style: 45 degrees in the drawing is 45 degrees in a square frame
        // of any size but atan(0.5) in a 200 x 100 one.
        var result = await Import(GradientHatches(
            (0, 0, 100, 100, "LINEAR", Math.PI / 4, 0), (200, 0, 50, 50, "LINEAR", Math.PI / 4, 0), (300, 0, 200, 100, "LINEAR", Math.PI / 4, 0)));
        var shapes = result.Document.Entities.Values.OfType<CadRegion>().OrderBy(region => region.Bounds.MinX)
            .Select(region => region.FillStyleId!.Value).ToArray();
        Assert.Equal(shapes[0], shapes[1]);
        Assert.NotEqual(shapes[0], shapes[2]);
        Assert.Equal(Math.PI / 4, ((CadGradientFillStyle)result.Document.Styles[shapes[0]]).GradientAngle, 12);
        Assert.Equal(Math.Atan(0.5), ((CadGradientFillStyle)result.Document.Styles[shapes[2]]).GradientAngle, 12);
    }

    public static TheoryData<string, string, string, int?> MalformedColours => new()
    {
        // The first colour's groups, whether that colour is reported substituted, and the colour read (null: the hatch's own)
        { "-2147483648 below the range of ACI", "463\n0\n63\n-2147483648\n", ColourSubstituted, null },
        { "-1e308 as ACI", "463\n0\n63\n-1e308\n", ColourSubstituted, null },
        { "2147483648 above the range of ACI", "463\n0\n63\n2147483648\n", ColourSubstituted, null },
        { "a true colour with its high byte set", "463\n0\n63\n5\n421\n4278190335\n", "", 0x0000FF },
        { "a true colour out of range", "463\n0\n63\n1\n421\n1e20\n", ColourSubstituted, 0xFF0000 }
    };

    [Theory]
    [MemberData(nameof(MalformedColours))]
    public async Task AMalformedGradientColourIsSubstitutedWithoutAbortingTheImport(string description, string colour, string report, int? read)
    {
        var text = Dxf([HatchText(0, 0, 100, 100, "LINEAR", 0, 0, colour + "463\n1\n63\n5\n421\n255\n")]);

        var result = await Import(text);

        var region = Assert.Single(result.Document.Entities.Values.OfType<CadRegion>());
        var first = ((CadGradientFillStyle)result.Document.Styles[region.FillStyleId!.Value]).Stops[0].Color;
        var expected = read is { } rgb ? CadColor.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : result.Document.GetLayer(LayerId.Default).Color;
        Assert.True(expected == first, $"{description}: {first}");
        if (report.Length > 0)
            Assert.Equal(1, result.Unsupported.GetValueOrDefault(report));
        else
            Assert.DoesNotContain(ColourSubstituted, result.Unsupported.Keys);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(200, true)]
    public async Task ACentredRadialGradientIsWrittenUnturnedAndIsExactOnlyOnASquare(double width, bool simplified)
    {
        // Our radial gradient does not turn, AutoCAD's spheres do: turned, a sphere's square grows. On a frame that is not
        // square AutoCAD still draws a circle where ours is stretched into an ellipse.
        var document = CadDocument.Create("radial");
        var fill = document.CreateGradientFillStyle("radial", CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Blue)],
            gradientAngle: 0.5);
        Rectangle(document, fill, width, 100);

        var (report, hatch) = await ExportHatch(document);

        Assert.Equal("SPHERICAL", Value(hatch, 470));
        Assert.Equal(0, Number(hatch, 460), 12);
        Assert.Equal(simplified, report.ContainsKey(Simplified));
    }

    public static TheoryData<string, string, double, double, bool> RadialLayouts => new()
    {
        // how the radial gradient on the 100 x 100 square is laid out, then the HATCH gradient written and whether it is exact
        { "a hemisphere whose style kept another angle", "HEMISPHERICAL", 0, 0, true },
        { "shifted as AutoCAD shifts at 45 degrees, with another angle", "SPHERICAL", Math.PI / 4, 1, true },
        { "centred at scale 1.2", "SPHERICAL", Math.Asin(1.2 * 1.2 - 1) / 2, 0, true },
        { "centred at scale 2", "SPHERICAL", 0, 0, false },
        { "moved elsewhere", "SPHERICAL", 0, 0, false }
    };

    [Theory]
    [MemberData(nameof(RadialLayouts))]
    public async Task ARadialGradientLaidOutAsAnAutoCadSphereIsWrittenAsThatSphere(string layout, string name, double angle, double shift, bool exact)
    {
        var (scale, origin, centred) = layout switch
        {
            "a hemisphere whose style kept another angle" => (2.0, new CadPointD(0, -50), false),
            "shifted as AutoCAD shifts at 45 degrees, with another angle" => (Math.Sqrt(2), new CadPointD(-50, 0), false),
            "centred at scale 1.2" => (1.2, CadPointD.Origin, true),
            "centred at scale 2" => (2.0, CadPointD.Origin, true),
            _ => (1.0, new CadPointD(7, -2), false)
        };
        var document = CadDocument.Create("radial");
        Square(document, document.CreateGradientFillStyle("radial", CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Blue)],
            gradientAngle: 1, gradientScale: scale, gradientOrigin: origin, isCentered: centred));

        var (report, hatch) = await ExportHatch(document);

        Assert.Equal(name, Value(hatch, 470));
        Assert.Equal(angle, Number(hatch, 460), 12);
        Assert.Equal(shift, Number(hatch, 461), 12);
        Assert.Equal([0x0000FF, 0xFFFFFF], Colours(hatch));
        Assert.Equal(!exact, report.ContainsKey(Simplified));
    }

    [Fact]
    public async Task ALinearGradientWhoseEndsMatchIsWrittenAsACylinder()
    {
        var document = CadDocument.Create("cylinder");
        var angle = Math.Atan(0.5);
        Rectangle(document, document.CreateGradientFillStyle("cylinder", CadGradientKind.Linear,
            [new(0, CadColor.Red), new(0.5, CadColor.Blue), new(1, CadColor.Red)], angle, Math.Cos(angle) + Math.Sin(angle)), 200, 100);
        document.AddRegion([Box(300, 0, 100, 100)], fillStyleId: document.CreateGradientFillStyle("uneven", CadGradientKind.Linear,
            [new(0, CadColor.Red), new(0.5, CadColor.Blue), new(1, CadColor.Green)]));

        var (report, hatches) = await ExportHatches(document);

        Assert.Equal("CYLINDER", Value(hatches[0], 470));
        Assert.Equal(Math.PI / 4, Number(hatches[0], 460), 12);
        Assert.Equal([0xFF0000, 0x0000FF], Colours(hatches[0]));
        // Ends of different colours: AutoCAD's two colours are the end stops.
        Assert.Equal("LINEAR", Value(hatches[1], 470));
        Assert.Equal([0xFF0000, 0x00FF00], Colours(hatches[1]));
        Assert.Equal(1, report[Simplified]);
    }

    [Fact]
    public async Task AutoCadReadsBackItsCylindersAndSpheresAfterARoundTripThroughTheAppWhenItsCoreConsoleIsConfigured()
    {
        var console = Environment.GetEnvironmentVariable("DIRECT2DCAD_ACCORECONSOLE");
        if (string.IsNullOrEmpty(console) || !File.Exists(console)) { output.WriteLine("DIRECT2DCAD_ACCORECONSOLE is not set; AutoCAD was not run."); return; }
        // name, angle, shift: AutoCAD makes each on its own 100 x 100 square; the app reads AutoCAD's DXF and writes its own.
        (string Name, double Angle, double Shift, string Back, int Colour1, int Colour2)[] gradients =
        [
            ("CYLINDER", 0.3, 0, "CYLINDER", 0xFF0000, 0x0000FF),
            ("INVCYLINDER", 0, 0, "CYLINDER", 0x0000FF, 0xFF0000),
            ("HEMISPHERICAL", 0, 0, "HEMISPHERICAL", 0xFF0000, 0x0000FF),
            ("HEMISPHERICAL", Math.PI / 2, 0, "HEMISPHERICAL", 0xFF0000, 0x0000FF),
            ("INVHEMISPHERICAL", 0.7, 0, "HEMISPHERICAL", 0x0000FF, 0xFF0000),
            ("SPHERICAL", Math.PI / 4, 1, "SPHERICAL", 0xFF0000, 0x0000FF),
            ("INVSPHERICAL", 0, 0, "SPHERICAL", 0x0000FF, 0xFF0000),
            ("LINEAR", 0.3, 0, "LINEAR", 0xFF0000, 0x0000FF)
        ];
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(directory);
        try
        {
            string Slashed(string file) => Path.Combine(directory, file).Replace('\\', '/');
            static string Lisp(double value) => value.ToString("0.0###############", CultureInfo.InvariantCulture);
            var make = new StringBuilder("_.FILEDIA\r\n0\r\n(setvar \"INSUNITS\" 4)\r\n" +
                "(defun grad (x name ang shift) (entmake (append (list '(0 . \"HATCH\") '(100 . \"AcDbEntity\") '(8 . \"0\") '(100 . \"AcDbHatch\") " +
                "'(10 0.0 0.0 0.0) '(210 0.0 0.0 1.0) '(2 . \"SOLID\") '(70 . 1) '(71 . 0) '(91 . 1) '(92 . 1) '(93 . 4) " +
                "'(72 . 1) (list 10 x 0.0 0.0) (list 11 (+ x 100.0) 0.0 0.0) '(72 . 1) (list 10 (+ x 100.0) 0.0 0.0) (list 11 (+ x 100.0) 100.0 0.0) " +
                "'(72 . 1) (list 10 (+ x 100.0) 100.0 0.0) (list 11 x 100.0 0.0) '(72 . 1) (list 10 x 100.0 0.0) (list 11 x 0.0 0.0) '(97 . 0) " +
                "'(75 . 0) '(76 . 1) '(98 . 1) '(10 0.0 0.0 0.0) '(450 . 1) '(451 . 0) (cons 460 ang) (cons 461 shift) '(452 . 0) '(462 . 1.0) " +
                "'(453 . 2) '(463 . 0.0) '(421 . 16711680) '(463 . 1.0) '(421 . 255) (cons 470 name)))))\r\n");
            for (var i = 0; i < gradients.Length; i++)
                make.Append(CultureInfo.InvariantCulture, $"(grad {Lisp(i * 150)} \"{gradients[i].Name}\" {Lisp(gradients[i].Angle)} {Lisp(gradients[i].Shift)})\r\n");
            make.Append(CultureInfo.InvariantCulture, $"(command \"_.DXFOUT\" \"{Slashed("acad.dxf")}\" \"_V\" \"2018\" \"16\")\r\n_.QUIT\r\n_Y\r\n");
            await File.WriteAllTextAsync(Path.Combine(directory, "make.scr"), make.ToString());
            var (_, made) = Run(console, ["/s", Path.Combine(directory, "make.scr"), "/l", "en-US"], 300_000);
            Assert.True(File.Exists(Path.Combine(directory, "acad.dxf")), made);

            var imported = await new CadDxfStorage().ImportAsync(Path.Combine(directory, "acad.dxf"));
            Assert.Equal(gradients.Length, imported.Document.Entities.Values.OfType<CadRegion>().Count());
            Assert.DoesNotContain(Approximated, imported.Unsupported.Keys);
            var storage = new CadDxfStorage();
            Assert.DoesNotContain(Simplified, storage.AnalyzeExport(imported.Document).Keys);
            await storage.ExportAsync(imported.Document, Path.Combine(directory, "app.dxf"), true);

            // One line per HATCH as AutoCAD reads the app's file: the first boundary point's x, name, angle, shift, colours.
            await File.WriteAllTextAsync(Path.Combine(directory, "read.scr"), $"_.FILEDIA\r\n0\r\n_.DXFIN\r\n\"{Slashed("app.dxf")}\"\r\n" +
                $"(progn (setq f (open \"{Slashed("read.txt")}\" \"w\")) (setq s (ssget \"_X\" '((0 . \"HATCH\")))) (setq i 0) " +
                "(while (< i (sslength s)) (setq d (entget (ssname s i))) " +
                "(write-line (strcat (rtos (cadr (nth 1 (vl-remove-if-not '(lambda (p) (= (car p) 10)) d))) 2 3) \" \" (cdr (assoc 470 d)) \" \" " +
                "(rtos (cdr (assoc 460 d)) 2 12) \" \" (rtos (cdr (assoc 461 d)) 2 12) " +
                "(apply 'strcat (mapcar '(lambda (p) (strcat \" \" (itoa (cdr p)))) (vl-remove-if-not '(lambda (p) (= (car p) 421)) d)))) f) " +
                "(setq i (1+ i))) (close f) (princ))\r\n_.QUIT\r\n_Y\r\n");
            var (_, read) = Run(console, ["/s", Path.Combine(directory, "read.scr"), "/l", "en-US"], 300_000);
            Assert.True(File.Exists(Path.Combine(directory, "read.txt")), read);
            var lines = await File.ReadAllLinesAsync(Path.Combine(directory, "read.txt"));
            output.WriteLine(string.Join(Environment.NewLine, lines));
            Assert.Equal(gradients.Length, lines.Length); // Fewer when AutoCAD rejected the file or a hatch.
            foreach (var parts in lines.Select(line => line.Split(' ')))
            {
                var (_, angle, shift, back, colour1, colour2) =
                    gradients[(int)Math.Floor(double.Parse(parts[0], CultureInfo.InvariantCulture) / 150 + 1e-6)];
                Assert.Equal(back, parts[1]);
                Assert.Equal(angle, double.Parse(parts[2], CultureInfo.InvariantCulture), 9);
                Assert.Equal(shift, double.Parse(parts[3], CultureInfo.InvariantCulture), 9);
                Assert.Equal([colour1, colour2], parts[4..].Select(p => int.Parse(p, CultureInfo.InvariantCulture) & 0xFFFFFF).ToArray());
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    // HATCHes of AutoCAD gradients from red (colour 1) to blue (colour 2) over boxes in millimetres.
    private static string GradientHatches(params (double X, double Y, double Width, double Height, string Name, double Angle, double Shift)[] hatches) =>
        Dxf(hatches.Select(hatch => HatchText(hatch.X, hatch.Y, hatch.Width, hatch.Height, hatch.Name, hatch.Angle, hatch.Shift,
            "463\n0\n63\n1\n421\n16711680\n463\n1\n63\n5\n421\n255\n")));

    // A gradient HATCH over one box, laid out as AutoCAD writes it, with the colour groups given.
    private static string HatchText(double x, double y, double width, double height, string name, double angle, double shift, string colours)
    {
        var text = new StringBuilder("0\nHATCH\n8\n0\n100\nAcDbHatch\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n2\nSOLID\n70\n1\n71\n0\n91\n1\n92\n2\n72\n0\n73\n1\n93\n4\n");
        text.Append(CultureInfo.InvariantCulture,
            $"10\n{x}\n20\n{y}\n10\n{x + width}\n20\n{y}\n10\n{x + width}\n20\n{y + height}\n10\n{x}\n20\n{y + height}\n");
        text.Append("97\n0\n75\n0\n76\n1\n98\n1\n10\n0\n20\n0\n");
        text.Append(CultureInfo.InvariantCulture, $"450\n1\n451\n0\n460\n{angle:R}\n461\n{shift:R}\n452\n0\n462\n1\n453\n2\n");
        return text.Append(colours).Append(CultureInfo.InvariantCulture, $"470\n{name}\n").ToString();
    }

    private static string Dxf(IEnumerable<string> entities) =>
        "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n0\nSECTION\n2\nENTITIES\n" +
        string.Concat(entities) + "0\nENDSEC\n0\nEOF\n";

    private static async Task<(IReadOnlyDictionary<string, int> Report, DxfRecord[] Hatches)> ExportHatches(CadDocument document)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        try
        {
            var storage = new CadDxfStorage();
            await storage.ExportAsync(document, path, true);
            return (storage.AnalyzeExport(document), ReadRecords(path).Where(record => record.Type == "HATCH").ToArray());
        }
        finally { File.Delete(path); }
    }
}
