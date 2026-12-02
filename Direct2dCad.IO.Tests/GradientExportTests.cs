using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// SVG and PDF gradient fills lie where the screen and print put them (CadGradientFillLayout): the unit square
/// stretched over the entity's frame, turning with a rotated rectangle and with a mirrored or rotated block. SVG used
/// the bounding box of the transformed path, which does not turn; PDF drew every gradient in its first colour.
/// </summary>
public sealed partial class GradientExportTests
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    public static TheoryData<string, double, double, double, double, double> LinearCases => new()
    {
        // case, angle, expected start (x, y) and end (x, y) in world units
        { "left to right", 0, 0, 10, 40, 10 },
        { "a quarter turn runs bottom to top", Math.PI / 2, 20, 0, 20, 20 },
        { "turned with the rectangle", 0, 20, -10, 20, 30 },
        { "mirrored with the block", 0, 100, 10, 60, 10 }
    };

    [Theory]
    [MemberData(nameof(LinearCases))]
    public void SvgPlacesALinearGradientOnTheEntitysFrame(string arrangement, double angle, double startX, double startY, double endX, double endY)
    {
        var doc = LinearDocument(arrangement, angle, out var content);

        var svg = VectorExportFidelityReviewTests.ExportSvg(doc);

        var gradient = Assert.Single(svg.Descendants(Svg + "linearGradient"));
        var toSvg = SvgGradientTransform(svg, gradient);
        var start = toSvg.TransformPoint(new CadPointD(Number(gradient, "x1"), Number(gradient, "y1")));
        var end = toSvg.TransformPoint(new CadPointD(Number(gradient, "x2"), Number(gradient, "y2")));
        AssertNear(SvgPoint(content, startX, startY), start, arrangement + " start");
        AssertNear(SvgPoint(content, endX, endY), end, arrangement + " end");
        var stops = gradient.Elements(Svg + "stop").Select(s => (string?)s.Attribute("stop-color")).ToArray();
        Assert.Equal(["#FF0000", "#0000FF"], stops, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void SvgPlacesARadialGradientOnTheTurnedEllipse()
    {
        // The last stop lies on the ellipse itself, turned with it; the bounding box of the turned ellipse holds an
        // upright one.
        var doc = CadDocument.Create("radial");
        var fill = doc.CreateGradientFillStyle("radial", CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Blue)]);
        var ellipse = doc.AddEllipse(new CadPointD(10, 5), 10, 5, fillStyleId: fill);
        ellipse.SetRotation(0.6);
        var (cos, sin) = (Math.Cos(0.6), Math.Sin(0.6));

        var svg = VectorExportFidelityReviewTests.ExportSvg(doc);

        var gradient = Assert.Single(svg.Descendants(Svg + "radialGradient"));
        var toSvg = SvgGradientTransform(svg, gradient);
        var center = new CadPointD(Number(gradient, "cx", 0.5), Number(gradient, "cy", 0.5));
        var radius = Number(gradient, "r", 0.5);
        var bounds = ellipse.Bounds;
        AssertNear(SvgPoint(bounds, 10, 5), toSvg.TransformPoint(center), "centre");
        AssertNear(SvgPoint(bounds, 10 + 10 * cos, 5 + 10 * sin), toSvg.TransformPoint(new CadPointD(center.X + radius, center.Y)), "end on the major axis");
        AssertNear(SvgPoint(bounds, 10 - 5 * sin, 5 + 5 * cos), toSvg.TransformPoint(new CadPointD(center.X, center.Y + radius)), "end on the minor axis");
    }

    [Theory]
    [MemberData(nameof(LinearCases))]
    public void PdfShadesALinearGradientOnTheEntitysFrame(string arrangement, double angle, double startX, double startY, double endX, double endY)
    {
        var doc = LinearDocument(arrangement, angle, out var content);
        // An unfilled frame around the content tells where world units land on the page.
        doc.AddPolyline([new(content.MinX, content.MinY), new(content.MaxX, content.MinY), new(content.MaxX, content.MaxY), new(content.MinX, content.MaxY)], true);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, options: new(CompressStreams: false) { IncludeBackground = false });
        var page = pdf.PageContents()[0];
        var toPage = PageMapping(page, content);

        var (shading, unitToPage) = Shading(pdf, page);
        Assert.Contains("/ShadingType 2", shading, StringComparison.Ordinal);
        Assert.Contains("/C0 [1 0 0] /C1 [0 0 1]", shading, StringComparison.Ordinal);
        var coords = Numbers(Regex.Match(shading, @"/Coords \[([^\]]*)\]").Groups[1].Value);
        AssertNear(toPage.TransformPoint(new CadPointD(startX, startY)), unitToPage.TransformPoint(new CadPointD(coords[0], coords[1])), arrangement + " start");
        AssertNear(toPage.TransformPoint(new CadPointD(endX, endY)), unitToPage.TransformPoint(new CadPointD(coords[2], coords[3])), arrangement + " end");
        // The gradient is painted through the entity's path, not filled with its first colour.
        Assert.Contains(" W n ", page, StringComparison.Ordinal);
        Assert.DoesNotContain("1 0 0 rg", page, StringComparison.Ordinal);
    }

    [Fact]
    public void PdfShadesARadialGradientWithEveryStop()
    {
        var doc = CadDocument.Create("radial");
        var fill = doc.CreateGradientFillStyle("radial", CadGradientKind.Radial,
            [new(0, CadColor.White), new(0.3, CadColor.Red), new(0.3, CadColor.Green), new(1, CadColor.Blue)]);
        var circle = doc.AddCircle(new CadPointD(10, 10), 10, fillStyleId: fill);
        doc.AddPolyline([new(0, 0), new(20, 0), new(20, 20), new(0, 20)], true);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, options: new(CompressStreams: false) { IncludeBackground = false });
        var page = pdf.PageContents()[0];
        var toPage = PageMapping(page, circle.Bounds);

        var (shading, unitToPage) = Shading(pdf, page);
        Assert.Contains("/ShadingType 3", shading, StringComparison.Ordinal);
        // Three intervals less the hard edge at 0.3, stitched.
        Assert.Contains("/FunctionType 3", shading, StringComparison.Ordinal);
        Assert.Contains("/Bounds [0.3]", shading, StringComparison.Ordinal);
        Assert.Contains("/C0 [1 1 1] /C1 [1 0 0]", shading, StringComparison.Ordinal);
        Assert.Contains("/C0 [0 1 0] /C1 [0 0 1]", shading, StringComparison.Ordinal);
        var coords = Numbers(Regex.Match(shading, @"/Coords \[([^\]]*)\]").Groups[1].Value);
        AssertNear(toPage.TransformPoint(new CadPointD(10, 10)), unitToPage.TransformPoint(new CadPointD(coords[3], coords[4])), "centre");
        AssertNear(toPage.TransformPoint(new CadPointD(20, 10)), unitToPage.TransformPoint(new CadPointD(coords[3] + coords[5], coords[4])), "edge");
    }

    [Fact]
    public void PdfMasksAGradientWhoseStopsDifferInOpacity()
    {
        var doc = CadDocument.Create("fading");
        var fill = doc.CreateGradientFillStyle("fading", CadGradientKind.Linear,
            [new(0, CadColor.FromArgb(255, 255, 0, 0)), new(1, CadColor.FromArgb(0, 255, 0, 0))]);
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 40, 20), fillStyleId: fill);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, options: new(CompressStreams: false) { IncludeBackground = false });
        var page = pdf.PageContents()[0];

        var state = Regex.Match(page, @"/(GM\d+) gs /Sh\d+ sh");
        Assert.True(state.Success, page);
        var stateId = ResourceId(pdf, "ExtGState", state.Groups[1].Value);
        var mask = Regex.Match(pdf.Body(stateId), @"/SMask << /Type /Mask /S /Luminosity /G (\d+) 0 R >>");
        Assert.True(mask.Success, pdf.Body(stateId));
        var form = int.Parse(mask.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Contains("/Group << /S /Transparency /CS /DeviceGray >>", pdf.Body(form), StringComparison.Ordinal);
        Assert.Equal("/A sh\n", System.Text.Encoding.ASCII.GetString(pdf.StreamData(form)));
        var alpha = int.Parse(Regex.Match(pdf.Body(form), @"/A (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Contains("/ColorSpace /DeviceGray", pdf.Body(alpha), StringComparison.Ordinal);
        Assert.Contains("/C0 [1] /C1 [0]", pdf.Body(alpha), StringComparison.Ordinal);
    }

    private static CadDocument LinearDocument(string arrangement, double angle, out CadRectD content)
    {
        var doc = CadDocument.Create(arrangement);
        var fill = doc.CreateGradientFillStyle("linear", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)], gradientAngle: angle);
        var frame = CadRectD.FromXYWH(0, 0, 40, 20);
        switch (arrangement)
        {
            case "turned with the rectangle":
                doc.AddRectangle(frame, fillStyleId: fill).SetRotation(Math.PI / 2);
                break;
            case "mirrored with the block":
                var block = doc.CreateBlockDefinition("gradient", CadPointD.Origin);
                var child = doc.AddRectangle(frame, fillStyleId: fill);
                doc.MoveEntityToBlock(child.Id, block);
                doc.AddBlockReference(block, new CadPointD(100, 0), scaleX: -1);
                break;
            default:
                doc.AddRectangle(frame, fillStyleId: fill);
                break;
        }
        content = arrangement switch
        {
            "turned with the rectangle" => CadRectD.FromXYWH(10, -10, 20, 40),
            "mirrored with the block" => CadRectD.FromXYWH(60, 0, 40, 20),
            _ => frame
        };
        return doc;
    }

    // Model space SVG: millimetres, y down, a 5 mm margin around the content.
    private static CadPointD SvgPoint(CadRectD content, double x, double y) =>
        new(x - (content.MinX - 5), content.MaxY + 5 - y);

    // Maps gradient coordinates to SVG user space: by gradientTransform in user space, or stretched over the bounding
    // box of the path that uses the gradient for objectBoundingBox (the default).
    private static CadMatrixD SvgGradientTransform(XDocument svg, XElement gradient)
    {
        var transform = CadMatrixD.Identity;
        if (Regex.Match((string?)gradient.Attribute("gradientTransform") ?? "", @"matrix\(([^)]*)\)") is { Success: true } match)
        {
            var m = Numbers(match.Groups[1].Value);
            transform = new CadMatrixD(m[0], m[1], m[2], m[3], m[4], m[5]);
        }
        if ((string?)gradient.Attribute("gradientUnits") == "userSpaceOnUse")
            return transform;

        var path = Assert.Single(svg.Descendants(Svg + "path"),
            p => (string?)p.Attribute("fill") == $"url(#{(string?)gradient.Attribute("id")})");
        var points = Regex.Matches((string)path.Attribute("d")!, @"(-?[\d.]+) (-?[\d.]+)")
            .Select(m => new CadPointD(Parse(m.Groups[1].Value), Parse(m.Groups[2].Value))).ToArray();
        var minX = points.Min(p => p.X);
        var minY = points.Min(p => p.Y);
        return transform * new CadMatrixD(points.Max(p => p.X) - minX, 0, 0, points.Max(p => p.Y) - minY, minX, minY);
    }

    // The world-to-page mapping, from the unfilled frame drawn around the content.
    private static CadMatrixD PageMapping(string page, CadRectD content)
    {
        var frame = Regex.Matches(page, @"(-?[\d.]+) (-?[\d.]+) [ml] ").Select(m => (X: Parse(m.Groups[1].Value), Y: Parse(m.Groups[2].Value))).ToArray();
        var frameOnly = frame[^4..];
        var minX = frameOnly.Min(p => p.X);
        var maxX = frameOnly.Max(p => p.X);
        var minY = frameOnly.Min(p => p.Y);
        var scale = (maxX - minX) / content.Width;
        return new CadMatrixD(scale, 0, 0, scale, minX - content.MinX * scale, minY - content.MinY * scale);
    }

    private static (string Shading, CadMatrixD UnitToPage) Shading(PdfTestFile pdf, string page)
    {
        var paint = Regex.Match(page,
            @"(-?[\d.]+) (-?[\d.]+) (-?[\d.]+) (-?[\d.]+) (-?[\d.]+) (-?[\d.]+) cm (?:/G[SM]\d+ gs )?/(Sh\d+) sh");
        Assert.True(paint.Success, page);
        var m = Enumerable.Range(1, 6).Select(i => Parse(paint.Groups[i].Value)).ToArray();
        return (pdf.Body(ResourceId(pdf, "Shading", paint.Groups[7].Value)), new CadMatrixD(m[0], m[1], m[2], m[3], m[4], m[5]));
    }

    private static int ResourceId(PdfTestFile pdf, string kind, string name)
    {
        var page = Assert.Single(pdf.PageDictionaries());
        var match = Regex.Match(page, $@"/{kind} <<[^>]*/{name} (\d+) 0 R");
        Assert.True(match.Success, page);
        return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    // A percentage is a fraction of the bounding box (objectBoundingBox).
    private static double Number(XElement element, string name, double fallback = 0) =>
        (string?)element.Attribute(name) is { } text
            ? text.EndsWith('%') ? Parse(text[..^1]) / 100 : Parse(text)
            : fallback;

    private static double[] Numbers(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToArray();

    private static double Parse(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private static void AssertNear(CadPointD expected, CadPointD actual, string what) =>
        Assert.True(Math.Abs(expected.X - actual.X) < 0.01 && Math.Abs(expected.Y - actual.Y) < 0.01,
            $"{what}: expected ({expected.X:F3}, {expected.Y:F3}), got ({actual.X:F3}, {actual.Y:F3}).");
}
