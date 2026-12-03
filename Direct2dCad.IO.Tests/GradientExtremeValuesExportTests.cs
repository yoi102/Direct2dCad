using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// The screen, PDF and SVG place a gradient by the same matrix (CadGradientFillLayout), bounded to what single
/// precision holds, and write it with seven significant digits however small it is. A gradient_scale of 1e300 made
/// the matrices overflow and 1e-6 on a small shape made PDF's 4-decimal and SVG's 8-decimal matrices singular or
/// wrong, so each output drew something else.
/// </summary>
public sealed partial class GradientExportTests
{
    [Theory]
    [InlineData(1e-6)]
    [InlineData(3e-5)]
    [InlineData(1e300)]
    public void PdfPlacesAnExtremelyScaledGradientByTheBoundedMatrixToSevenDigits(double scale)
    {
        var doc = CadDocument.Create("extreme");
        var fill = doc.CreateGradientFillStyle("extreme", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)],
            gradientAngle: 0.3, gradientScale: scale, gradientOrigin: new CadPointD(1.5, -0.75), isCentered: false);
        var content = CadRectD.FromXYWH(0, 0, 12.3456, 6.5432);
        var rectangle = doc.AddRectangle(content, fillStyleId: fill);
        doc.AddPolyline([new(content.MinX, content.MinY), new(content.MaxX, content.MinY), new(content.MaxX, content.MaxY), new(content.MinX, content.MaxY)], true);

        var pdf = VectorExportFidelityReviewTests.ExportPdf(doc, options: new(CompressStreams: false) { IncludeBackground = false });
        var page = pdf.PageContents()[0];
        var (_, written) = Shading(pdf, page);

        var expected = CadGradientFillLayout.GetGradientToOwner(rectangle, doc.GetStyle<CadGradientFillStyle>(fill)) *
                       PageMapping(page, content);
        AssertSameFactors(expected, written, "PDF cm");
        // The page mapping read back from the frame's 4-decimal corners holds about seven digits.
        Assert.True(Math.Abs(expected.OffsetX - written.OffsetX) <= 0.01 + 2e-6 * Math.Abs(expected.OffsetX) &&
                    Math.Abs(expected.OffsetY - written.OffsetY) <= 0.01 + 2e-6 * Math.Abs(expected.OffsetY),
            $"PDF cm offset: expected {expected}, written {written}.");
    }

    [Theory]
    [InlineData(1e-6, 0.0)]
    [InlineData(1e300, 0.0)]
    [InlineData(0.5, 1e300)]
    public void SvgPlacesAnExtremeGradientByTheBoundedMatrixToSevenDigits(double scale, double offset)
    {
        var doc = CadDocument.Create("extreme");
        var fill = doc.CreateGradientFillStyle("extreme", CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Blue)],
            gradientScale: scale, gradientOrigin: new CadPointD(offset, -offset), isCentered: false);
        var content = CadRectD.FromXYWH(0, 0, 12.3456, 6.5432);
        var rectangle = doc.AddRectangle(content, fillStyleId: fill);

        var svg = VectorExportFidelityReviewTests.ExportSvg(doc);
        var written = SvgGradientTransform(svg, Assert.Single(svg.Descendants(Svg + "radialGradient")));

        // Model space SVG: millimetres, y down, 5 mm around the content.
        var toSvg = new CadMatrixD(1, 0, 0, -1, -(content.MinX - 5), content.MaxY + 5);
        var expected = CadGradientFillLayout.GetGradientToOwner(rectangle, doc.GetStyle<CadGradientFillStyle>(fill)) * toSvg;
        AssertSameFactors(expected, written, "SVG gradientTransform");
        Assert.True(Math.Abs(expected.OffsetX - written.OffsetX) <= 1e-4 * Math.Max(1, Math.Abs(expected.OffsetX)) &&
                    Math.Abs(expected.OffsetY - written.OffsetY) <= 1e-4 * Math.Max(1, Math.Abs(expected.OffsetY)),
            $"SVG offset: expected {expected}, written {written}.");
        Assert.True(Math.Abs(expected.OffsetX) < 2e9, "The offset is drawn bounded.");
    }

    private static void AssertSameFactors(CadMatrixD expected, CadMatrixD written, string what)
    {
        var largest = new[] { expected.M11, expected.M12, expected.M21, expected.M22 }.Max(Math.Abs);
        Assert.True(largest is > 0 and < 1e12, $"{what}: the placement is bounded ({expected}).");
        foreach (var (e, w) in new[] { (expected.M11, written.M11), (expected.M12, written.M12), (expected.M21, written.M21), (expected.M22, written.M22) })
            Assert.True(Math.Abs(e - w) <= 2e-6 * largest, $"{what}: expected {expected}, written {written}.");
        Assert.True(Math.Abs(written.M11 * written.M22 - written.M12 * written.M21) > 0, $"{what} is singular: {written}.");
    }
}
