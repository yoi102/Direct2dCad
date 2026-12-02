using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// SVG and PDF lay a rotated rectangle's or ellipse's hatch out in the shape's own frame, as the screen does
/// (Direct2DEntityRenderer draws it unrotated under its rotation, Direct2DHatchRenderer anchors the pattern at the
/// frame's top-left corner plus HatchOrigin) and WPF print does (CadVectorPrintRenderer). Both exporters used the
/// unrotated bounds of the turned shape, so the pattern stood still while the shape turned.
/// </summary>
public sealed partial class RotatedHatchExportTests
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    private const double PatternAngleDegrees = 10;
    private const double HatchAngleRadians = 20 * Math.PI / 180;
    private const double RotationRadians = 35 * Math.PI / 180;
    private const double Spacing = 6;
    private static readonly CadPointD HatchOrigin = new(2, -3);

    [Theory]
    [InlineData("rectangle", "svg")]
    [InlineData("rectangle", "pdf")]
    [InlineData("ellipse", "svg")]
    [InlineData("ellipse", "pdf")]
    public void RotatedShapesExportTheirHatchTurnedAndAnchoredLikeTheScreen(string shape, string format)
    {
        var doc = CadDocument.Create("rotated-hatch");
        var radians = PatternAngleDegrees * Math.PI / 180;
        var pattern = doc.CreateHatchPattern("Slant",
        [
            new CadHatchLineDefinition(PatternAngleDegrees, CadPointD.Origin,
                new CadVectorD(-Math.Sin(radians) * Spacing, Math.Cos(radians) * Spacing))
        ]);
        var fill = doc.CreateHatchFillStyle("Slant", pattern, CadColor.Red,
            hatchAngle: HatchAngleRadians, hatchOrigin: HatchOrigin);
        CadEntity entity;
        CadRectD frame;
        CadMatrixD frameToWorld;
        if (shape == "rectangle")
        {
            var rectangle = doc.AddRectangle(CadRectD.FromXYWH(10, 5, 40, 20), fillStyleId: fill);
            rectangle.SetRotation(RotationRadians);
            (entity, frame, frameToWorld) = (rectangle, rectangle.FrameBounds, rectangle.GeometryTransform);
        }
        else
        {
            var ellipse = doc.AddEllipse(new CadPointD(30, 15), 20, 10, fillStyleId: fill);
            ellipse.SetRotation(RotationRadians);
            (entity, frame, frameToWorld) = (ellipse, CadRectD.FromCenter(ellipse.Center, 40, 20), ellipse.GeometryTransform);
        }

        var content = entity.Bounds;
        // An unfilled outline of the content tells where world units land on the PDF page.
        doc.AddPolyline([new(content.MinX, content.MinY), new(content.MaxX, content.MinY), new(content.MaxX, content.MaxY), new(content.MinX, content.MaxY)], true);

        var segments = format == "svg" ? SvgHatchSegments(doc, content) : PdfHatchSegments(doc, content);

        Assert.NotEmpty(segments);
        // The screen anchors the pattern at the frame's top-left corner plus HatchOrigin, in the shape's frame.
        var anchor = frameToWorld.TransformPoint(new CadPointD(frame.MinX + HatchOrigin.X, frame.MaxY + HatchOrigin.Y));
        var expectedAngle = radians + HatchAngleRadians + RotationRadians;
        var normal = new CadVectorD(-Math.Sin(expectedAngle), Math.Cos(expectedAngle));
        foreach (var (start, end) in segments)
        {
            var angle = Math.Atan2(end.Y - start.Y, end.X - start.X);
            var angleError = Math.Abs(Math.IEEERemainder(angle - expectedAngle, Math.PI));
            Assert.True(angleError < 1e-3,
                $"{shape} {format}: a line runs at {angle * 180 / Math.PI:F2} degrees, expected {expectedAngle * 180 / Math.PI:F2}.");
            var lineNumber = (start - anchor).Dot(normal) / Spacing;
            Assert.True(Math.Abs(lineNumber - Math.Round(lineNumber)) < 1e-3,
                $"{shape} {format}: a line lies {lineNumber:F4} spacings from the screen's anchor.");
        }
    }

    // Model space SVG: millimetres, y down, a 5 mm margin around the content.
    private static List<(CadPointD Start, CadPointD End)> SvgHatchSegments(CadDocument doc, CadRectD content)
    {
        var svg = VectorExportFidelityReviewTests.ExportSvg(doc);
        var hatch = Assert.Single(svg.Descendants(Svg + "path"), p => (string?)p.Attribute("stroke") == "#FF0000");
        var points = SvgPointRegex().Matches((string)hatch.Attribute("d")!)
            .Select(m => new CadPointD(Parse(m.Groups[1].Value) + content.MinX - 5, content.MaxY + 5 - Parse(m.Groups[2].Value)))
            .ToArray();
        return Pairs(points);
    }

    private static List<(CadPointD Start, CadPointD End)> PdfHatchSegments(CadDocument doc, CadRectD content)
    {
        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, options: new(CompressStreams: false) { IncludeBackground = false });
        var page = pdf.PageContents()[0];
        var outline = PdfPointRegex().Matches(page).Select(m => new CadPointD(Parse(m.Groups[1].Value), Parse(m.Groups[2].Value))).ToArray()[^4..];
        var minX = outline.Min(p => p.X);
        var minY = outline.Min(p => p.Y);
        var scale = (outline.Max(p => p.X) - minX) / content.Width;
        var block = Regex.Match(page, @"w 0 J\n(.*?)S\n", RegexOptions.Singleline);
        Assert.True(block.Success, page);
        var points = PdfPointRegex().Matches(block.Groups[1].Value)
            .Select(m => new CadPointD(
                (Parse(m.Groups[1].Value) - minX) / scale + content.MinX,
                (Parse(m.Groups[2].Value) - minY) / scale + content.MinY))
            .ToArray();
        return Pairs(points);
    }

    private static List<(CadPointD Start, CadPointD End)> Pairs(CadPointD[] points)
    {
        Assert.True(points.Length % 2 == 0);
        var segments = new List<(CadPointD, CadPointD)>(points.Length / 2);
        for (var i = 0; i < points.Length; i += 2)
            segments.Add((points[i], points[i + 1]));
        return segments;
    }

    private static double Parse(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"[ML]\s*(-?[\d.]+)[ ,](-?[\d.]+)")]
    private static partial Regex SvgPointRegex();

    [GeneratedRegex(@"(-?[\d.]+) (-?[\d.]+) [ml] ")]
    private static partial Regex PdfPointRegex();
}
