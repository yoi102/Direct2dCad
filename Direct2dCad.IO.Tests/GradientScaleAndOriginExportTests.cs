using System.Globalization;
using System.Text.RegularExpressions;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// SVG and PDF apply a gradient's scale and centre as the screen does (CadGradientFillLayout): the scale multiplies
/// the gradient about its centre, and an uncentred gradient's centre moves from the frame's centre by GradientOrigin
/// along the frame's axes. Both exporters ignored them, so a scaled or moved gradient exported as a plain one.
/// </summary>
public sealed partial class GradientExportTests
{
    // A 40 x 20 rectangle at the origin; a linear gradient at half scale whose centre moved by (5, 2) runs from
    // (15, 12) to (35, 12).
    private static CadDocument ScaledOffCentreLinear(out CadRectD content)
    {
        var doc = CadDocument.Create("scaled");
        var fill = doc.CreateGradientFillStyle("scaled", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)],
            gradientScale: 0.5, gradientOrigin: new CadPointD(5, 2), isCentered: false);
        content = CadRectD.FromXYWH(0, 0, 40, 20);
        doc.AddRectangle(content, fillStyleId: fill);
        return doc;
    }

    [Fact]
    public void SvgAppliesTheScaleAndCentreOfALinearGradient()
    {
        var doc = ScaledOffCentreLinear(out var content);

        var svg = VectorExportFidelityReviewTests.ExportSvg(doc);

        var gradient = Assert.Single(svg.Descendants(Svg + "linearGradient"));
        var toSvg = SvgGradientTransform(svg, gradient);
        AssertNear(SvgPoint(content, 15, 12), toSvg.TransformPoint(new CadPointD(Number(gradient, "x1"), Number(gradient, "y1"))), "start");
        AssertNear(SvgPoint(content, 35, 12), toSvg.TransformPoint(new CadPointD(Number(gradient, "x2"), Number(gradient, "y2"))), "end");
    }

    [Fact]
    public void SvgAppliesTheScaleAndCentreOfARadialGradientAlongATurnedRectanglesAxes()
    {
        // Turned a quarter about its centre (20, 10): the frame's x axis points up, so the (5, 0) offset moves the
        // centre to (20, 15) and the last stop at twice the inscribed ellipse lies 40 further along that axis.
        var doc = CadDocument.Create("radial");
        var fill = doc.CreateGradientFillStyle("radial", CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Blue)],
            gradientScale: 2, gradientOrigin: new CadPointD(5, 0), isCentered: false);
        var rectangle = doc.AddRectangle(CadRectD.FromXYWH(0, 0, 40, 20), fillStyleId: fill);
        rectangle.SetRotation(Math.PI / 2);
        var content = rectangle.Bounds;

        var svg = VectorExportFidelityReviewTests.ExportSvg(doc);

        var gradient = Assert.Single(svg.Descendants(Svg + "radialGradient"));
        var toSvg = SvgGradientTransform(svg, gradient);
        var center = new CadPointD(Number(gradient, "cx", 0.5), Number(gradient, "cy", 0.5));
        var radius = Number(gradient, "r", 0.5);
        AssertNear(SvgPoint(content, 20, 15), toSvg.TransformPoint(center), "centre");
        AssertNear(SvgPoint(content, 20, 55), toSvg.TransformPoint(new CadPointD(center.X + radius, center.Y)), "last stop along the frame's x axis");
        AssertNear(SvgPoint(content, 0, 15), toSvg.TransformPoint(new CadPointD(center.X, center.Y + radius)), "last stop along the frame's y axis");
    }

    [Fact]
    public void PdfAppliesTheScaleAndCentreOfALinearGradient()
    {
        var doc = ScaledOffCentreLinear(out var content);
        doc.AddPolyline([new(content.MinX, content.MinY), new(content.MaxX, content.MinY), new(content.MaxX, content.MaxY), new(content.MinX, content.MaxY)], true);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, options: new(CompressStreams: false) { IncludeBackground = false });
        var page = pdf.PageContents()[0];
        var toPage = PageMapping(page, content);

        var (shading, gradientToPage) = Shading(pdf, page);
        var coords = Numbers(Regex.Match(shading, @"/Coords \[([^\]]*)\]").Groups[1].Value);
        AssertNear(toPage.TransformPoint(new CadPointD(15, 12)), gradientToPage.TransformPoint(new CadPointD(coords[0], coords[1])), "start");
        AssertNear(toPage.TransformPoint(new CadPointD(35, 12)), gradientToPage.TransformPoint(new CadPointD(coords[2], coords[3])), "end");
        // Beyond the stops the end colours continue, as on screen.
        Assert.Contains("/Extend [true true]", shading, StringComparison.Ordinal);
    }

    [Fact]
    public void PdfMaskOfASmallGradientStillCoversTheWholeShape()
    {
        // At a quarter scale the shape spans gradient space from -1.5 to 2.5; a mask box around the unit square alone
        // left the shape's outer parts unpainted.
        var doc = CadDocument.Create("fading");
        var fill = doc.CreateGradientFillStyle("fading", CadGradientKind.Linear,
            [new(0, CadColor.FromArgb(255, 255, 0, 0)), new(1, CadColor.FromArgb(0, 255, 0, 0))], gradientScale: 0.25);
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 40, 20), fillStyleId: fill);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, options: new(CompressStreams: false) { IncludeBackground = false });
        var page = pdf.PageContents()[0];

        var state = Regex.Match(page, @"/(GM\d+) gs /Sh\d+ sh");
        Assert.True(state.Success, page);
        var stateId = ResourceId(pdf, "ExtGState", state.Groups[1].Value);
        var form = int.Parse(Regex.Match(pdf.Body(stateId), @"/G (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture);
        var box = Numbers(Regex.Match(pdf.Body(form), @"/BBox \[([^\]]*)\]").Groups[1].Value);
        Assert.True(box[0] <= -1.5 && box[1] <= -1.5 && box[2] >= 2.5 && box[3] >= 2.5, pdf.Body(form));
    }
}
