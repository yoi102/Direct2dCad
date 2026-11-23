using System.Text.Json;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tests;

public sealed class MeasurementToolTests
{
    [Fact]
    public async Task PointPathSegmentsReportTheirIndicesAndDownwardAngles()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();

        var result = await workspace.Run("measure_geometry", new { points = new[] { new { x = 0, y = 0 }, new { x = 4, y = -3 }, new { x = 4, y = -9 } } });

        var segments = result.GetProperty("points")[0].GetProperty("segments");
        Assert.Equal((0, 1), (segments[0].GetProperty("start_index").GetInt32(), segments[0].GetProperty("end_index").GetInt32()));
        Assert.Equal((1, 2), (segments[1].GetProperty("start_index").GetInt32(), segments[1].GetProperty("end_index").GetInt32()));
        Assert.Equal(Math.Atan2(-3, 4) * 180 / Math.PI, segments[0].GetProperty("angle_degrees").GetDouble(), 9);
        Assert.Equal(-90, segments[1].GetProperty("angle_degrees").GetDouble(), 9);
    }

    [Fact]
    public async Task CircleChordUsesTheGivenAnglesInDegrees()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var circle = workspace.Document.AddCircle(new CadPointD(10, 10), 5);

        var chord = await workspace.Run("measure_geometry", new
        {
            operation = "chord",
            entity_ids = new[] { circle.Id.Value },
            start_angle_degrees = 0,
            end_angle_degrees = 90
        });

        Assert.False(chord.GetProperty("approximate").GetBoolean());
        Assert.Equal((15.0, 10.0), Point(chord.GetProperty("start")));
        Assert.Equal((10.0, 15.0), Point(chord.GetProperty("end")));
        Assert.Equal(5 * Math.Sqrt(2), chord.GetProperty("distance_millimeters").GetDouble(), 9);
        Assert.Equal(135, chord.GetProperty("angle_degrees").GetDouble(), 9);
    }

    [Fact]
    public async Task ChordOfALineIsExactAndOfASplineIsApproximate()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var line = workspace.Document.AddLine(new CadPointD(1, 1), new CadPointD(1, 6));
        var spline = workspace.Document.AddSpline([new(0, 0), new(5, 5), new(10, 0)]);

        var lineChord = await workspace.Run("measure_geometry", new { operation = "chord", entity_ids = new[] { line.Id.Value } });
        var splineChord = await workspace.Run("measure_geometry", new { operation = "chord", entity_ids = new[] { spline.Id.Value } });

        Assert.False(lineChord.GetProperty("approximate").GetBoolean());
        Assert.Equal(5, lineChord.GetProperty("distance_millimeters").GetDouble(), 9);
        Assert.Equal(90, lineChord.GetProperty("angle_degrees").GetDouble(), 9);
        Assert.True(splineChord.GetProperty("approximate").GetBoolean());
        Assert.Equal(10, splineChord.GetProperty("distance_millimeters").GetDouble(), 6);
        await workspace.Run("measure_geometry", new { operation = "chord", entity_ids = new[] { line.Id.Value, spline.Id.Value } }, success: false);
    }

    [Fact]
    public async Task NearestPointAndIntersectionsFlagApproximationOnlyWhenACurveIsTessellated()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var line = workspace.Document.AddLine(new CadPointD(-10, 1), new CadPointD(20, 1));
        var other = workspace.Document.AddLine(new CadPointD(2, -10), new CadPointD(2, 10));
        var spline = workspace.Document.AddSpline([new(0, 0), new(5, 5), new(10, 0)]);

        var exact = await workspace.Run("measure_geometry", new { operation = "nearest_point", entity_ids = new[] { line.Id.Value, other.Id.Value }, point = new { x = 3, y = 4 } });
        var mixed = await workspace.Run("measure_geometry", new { operation = "nearest_point", entity_ids = new[] { line.Id.Value, spline.Id.Value }, point = new { x = 30, y = 1 } });
        var crossings = await workspace.Run("measure_geometry", new { operation = "intersections", entity_ids = new[] { line.Id.Value, other.Id.Value, spline.Id.Value } });
        var exactCrossings = await workspace.Run("measure_geometry", new { operation = "intersections", entity_ids = new[] { line.Id.Value, other.Id.Value } });

        Assert.False(exact.GetProperty("approximate").GetBoolean());
        Assert.Equal(0, exact.GetProperty("distance_error_bound_millimeters").GetDouble());
        Assert.Equal((2.0, 4.0), Point(exact.GetProperty("projected_point")));
        Assert.Equal(1, exact.GetProperty("distance_millimeters").GetDouble(), 9);
        Assert.True(mixed.GetProperty("approximate").GetBoolean());
        Assert.True(mixed.GetProperty("distance_error_bound_millimeters").GetDouble() > 0);
        Assert.Equal((20.0, 1.0), Point(mixed.GetProperty("projected_point")));
        Assert.True(crossings.GetProperty("approximate").GetBoolean());
        Assert.True(crossings.GetProperty("curve_tessellation_error_bound_millimeters").GetDouble() > 0);
        Assert.Equal(4, crossings.GetProperty("points").GetArrayLength());
        Assert.False(exactCrossings.GetProperty("approximate").GetBoolean());
        Assert.Equal((2.0, 1.0), Point(Assert.Single(exactCrossings.GetProperty("points").EnumerateArray())));
    }

    [Fact]
    public async Task AdvancedMeasurementsFallBackToTheSelection()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var line = workspace.Document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        workspace.Session.SelectEntities([line.Id]);

        var nearest = await workspace.Run("measure_geometry", new { operation = "nearest_point", point = new { x = 4, y = 3 } });

        Assert.Equal((4.0, 0.0), Point(nearest.GetProperty("projected_point")));
        await workspace.Run("measure_geometry", new { operation = "volume" }, success: false);
    }

    private static (double X, double Y) Point(JsonElement point) =>
        (Math.Round(point.GetProperty("x").GetDouble(), 9), Math.Round(point.GetProperty("y").GetDouble(), 9));
}
