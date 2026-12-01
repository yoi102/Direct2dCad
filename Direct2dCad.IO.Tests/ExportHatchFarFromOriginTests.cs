using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Export;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// SVG and PDF export draw pattern lines through <see cref="CadExportGeometryHelper.BuildHatchPatternSegments"/>.
/// Survey drawings in millimetres sit around 5e9 units from the origin, which is more 1 mm pattern lines than an int
/// can count.
/// </summary>
public sealed class ExportHatchFarFromOriginTests
{
    [Fact]
    public void PatternLinesFarBelowTheOriginStillCoverTheRegion()
    {
        // The line numbers saturated at int.MinValue, so one line was drawn about 2e9 units away from the region.
        var segments = Build(-5e9, out var bounds);

        Assert.InRange(segments.Count, 10, 401);
        AssertLinesCross(segments, bounds);
    }

    [Fact]
    public async Task PatternLinesFarAboveTheOriginEndAndCoverTheRegion()
    {
        // The line numbers saturated at int.MaxValue and the loop counter wrapped around, adding lines until memory
        // ran out.
        CadRectD bounds = default;
        var segments = await Task.Run(() => Build(5e9, out bounds)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.InRange(segments.Count, 10, 401);
        AssertLinesCross(segments, bounds);
    }

    private static List<(CadPointD Start, CadPointD End)> Build(double y, out CadRectD bounds)
    {
        var document = CadDocument.Create("far");
        var pattern = document.GetHatchPattern(document.CreateHatchPattern("lines", CadHatchPatternLines.Horizontal(1)));
        bounds = CadRectD.FromLTRB(1000, y, 1010, y + 10);
        return CadExportGeometryHelper.BuildHatchPatternSegments(bounds, pattern, scale: 1, angleRadians: 0);
    }

    private static void AssertLinesCross(List<(CadPointD Start, CadPointD End)> segments, CadRectD bounds)
    {
        // Horizontal lines one unit apart, each spanning the region.
        Assert.All(segments, s => Assert.InRange(s.Start.Y, bounds.MinY - 20, bounds.MaxY + 20));
        Assert.All(segments, s => Assert.True(s.Start.X <= bounds.MinX && s.End.X >= bounds.MaxX));
        Assert.Contains(segments, s => s.Start.Y > bounds.MinY && s.Start.Y < bounds.MaxY);
    }
}
