using System.Text.Json;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tests;

/// <summary>measure_geometry: point paths, entity measures, intersections, nearest points and chords.</summary>
public sealed partial class HeadlessToolExecutionTests
{
    private static (double X, double Y) Point(JsonElement point) => (point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble());

    [Fact]
    public async Task MeasureGeometryReportsPathsAndEntityMeasures()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Measure").Session.CadEditor.Document;
        var line = document.AddLine(new(0, 0), new(10, 0)).Id.Value;
        var circle = document.AddCircle(new(5, 0), 3).Id.Value;
        var arc = document.AddArc(new(0, 0), 10, 0, Math.PI / 2).Id.Value;
        var ellipse = document.AddEllipse(new(30, 0), 4, 2).Id.Value;
        var ellipseArc = document.AddEllipseArc(new(50, 0), 4, 2, 0, Math.PI).Id.Value;
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(60, 0, 70, 10)).Id.Value;
        var executor = new CadWorkspaceToolExecutor(workspace);

        var path = (await Execute(executor, "measure_geometry", new
        {
            points = new[] { new { x = 0, y = 0 }, new { x = 3, y = 4 }, new { x = 3, y = 10 } }
        })).GetProperty("result");
        var measuredPath = Assert.Single(path.GetProperty("points").EnumerateArray());
        Assert.Equal(3, measuredPath.GetProperty("point_count").GetInt32());
        Assert.Equal(11, measuredPath.GetProperty("total_distance_millimeters").GetDouble(), 9);
        var firstSegment = measuredPath.GetProperty("segments")[0];
        Assert.Equal(5, firstSegment.GetProperty("distance_millimeters").GetDouble(), 9);
        Assert.Equal(Math.Atan2(4, 3) * 180 / Math.PI, firstSegment.GetProperty("angle_degrees").GetDouble(), 9);
        Assert.Equal(90, measuredPath.GetProperty("segments")[1].GetProperty("angle_degrees").GetDouble(), 9);
        Assert.Empty(path.GetProperty("entities").EnumerateArray());

        var entities = (await Execute(executor, "measure_geometry", new
        {
            entity_ids = new[] { line, circle, arc, ellipse, ellipseArc, rectangle }
        })).GetProperty("result").GetProperty("entities");
        var measuredLine = entities[0];
        Assert.Equal("Line", measuredLine.GetProperty("type").GetString());
        Assert.Equal(10, measuredLine.GetProperty("length_millimeters").GetDouble(), 9);
        Assert.Equal(0, measuredLine.GetProperty("angle_degrees").GetDouble(), 9);
        Assert.Equal((10.0, 0.0), Point(measuredLine.GetProperty("end")));
        var measuredCircle = entities[1];
        Assert.Equal(3, measuredCircle.GetProperty("radius_millimeters").GetDouble());
        Assert.Equal(6 * Math.PI, measuredCircle.GetProperty("circumference_millimeters").GetDouble(), 9);
        Assert.Equal(9 * Math.PI, measuredCircle.GetProperty("area_square_millimeters").GetDouble(), 6);
        Assert.True(measuredCircle.GetProperty("closed").GetBoolean());
        Assert.Equal(90, entities[2].GetProperty("sweep_angle_degrees").GetDouble(), 9);
        Assert.Equal(10 * Math.PI / 2, entities[2].GetProperty("length_millimeters").GetDouble(), 6);
        Assert.Equal((4.0, 2.0), (entities[3].GetProperty("radius_x_millimeters").GetDouble(), entities[3].GetProperty("radius_y_millimeters").GetDouble()));
        Assert.Equal(180, entities[4].GetProperty("sweep_angle_degrees").GetDouble(), 9);
        Assert.Equal("Rectangle", entities[5].GetProperty("type").GetString());
        Assert.Equal(100, entities[5].GetProperty("area_square_millimeters").GetDouble(), 9);
        Assert.Equal(40, entities[5].GetProperty("length_millimeters").GetDouble(), 9);

        // Without IDs the current selection is measured.
        await Execute(executor, "select_entities", new { entity_ids = new[] { circle } });
        var selected = (await Execute(executor, "measure_geometry", new { })).GetProperty("result").GetProperty("entities");
        Assert.Equal(circle, Assert.Single(selected.EnumerateArray()).GetProperty("entity_id").GetInt64());
    }

    [Fact]
    public async Task MeasureGeometryFindsIntersectionsNearestPointsAndChords()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Measure operations").Session.CadEditor.Document;
        var line = document.AddLine(new(0, 0), new(10, 0)).Id.Value;
        var circle = document.AddCircle(new(5, 0), 3).Id.Value;
        var arc = document.AddArc(new(0, 0), 10, 0, Math.PI / 2).Id.Value;
        var ellipse = document.AddEllipse(new(30, 0), 4, 2).Id.Value;
        var ellipseArc = document.AddEllipseArc(new(50, 0), 4, 2, 0, Math.PI).Id.Value;
        var polyline = document.AddPolyline([new(0, 20), new(10, 20), new(10, 30)]).Id.Value;
        var executor = new CadWorkspaceToolExecutor(workspace);
        async Task<JsonElement> Measure(object arguments, bool success = true) =>
            (await Execute(executor, "measure_geometry", arguments, success)).GetProperty(success ? "result" : "error");

        var hits = await Measure(new { operation = "intersections", entity_ids = new[] { line, circle } });
        Assert.False(hits.GetProperty("approximate").GetBoolean());
        var points = hits.GetProperty("points").EnumerateArray().Select(Point).OrderBy(point => point.X).ToArray();
        Assert.Equal(2, points.Length);
        Assert.Equal(2, points[0].X, 9);
        Assert.Equal(8, points[1].X, 9);
        Assert.Empty((await Measure(new { operation = "intersections", entity_ids = new[] { line, ellipseArc } })).GetProperty("points").EnumerateArray());

        var nearest = await Measure(new { operation = "nearest_point", entity_ids = new[] { line }, point = new { x = 4, y = 5 } });
        Assert.Equal((4.0, 0.0), Point(nearest.GetProperty("projected_point")));
        Assert.Equal(5, nearest.GetProperty("distance_millimeters").GetDouble(), 9);
        Assert.Equal((4.0, 5.0), Point(nearest.GetProperty("source_point")));
        var projected = await Measure(new { operation = "project_point", entity_ids = new[] { circle, line }, point = new { x = 5, y = 10 } });
        Assert.Equal("project_point", projected.GetProperty("operation").GetString());
        Assert.Equal(7, projected.GetProperty("distance_millimeters").GetDouble(), 6);
        var onEllipse = await Measure(new { operation = "nearest_point", entity_ids = new[] { ellipse }, point = new { x = 30, y = 10 } });
        Assert.Equal(8, onEllipse.GetProperty("distance_millimeters").GetDouble(), 2);

        var circleChord = await Measure(new { operation = "chord", entity_ids = new[] { circle }, start_angle_degrees = 0, end_angle_degrees = 90 });
        Assert.Equal(3 * Math.Sqrt(2), circleChord.GetProperty("distance_millimeters").GetDouble(), 9);
        Assert.Equal(135, circleChord.GetProperty("angle_degrees").GetDouble(), 9);
        Assert.Equal(10 * Math.Sqrt(2), (await Measure(new { operation = "chord", entity_ids = new[] { arc } })).GetProperty("distance_millimeters").GetDouble(), 9);
        Assert.Equal(8, (await Measure(new { operation = "chord", entity_ids = new[] { ellipseArc } })).GetProperty("distance_millimeters").GetDouble(), 9);
        var lineChord = await Measure(new { operation = "chord", entity_ids = new[] { line } });
        Assert.False(lineChord.GetProperty("approximate").GetBoolean());
        Assert.Equal(10, lineChord.GetProperty("distance_millimeters").GetDouble(), 9);
        var polylineChord = await Measure(new { operation = "chord", entity_ids = new[] { polyline } });
        Assert.True(polylineChord.GetProperty("approximate").GetBoolean());
        Assert.Equal(Math.Sqrt(200), polylineChord.GetProperty("distance_millimeters").GetDouble(), 9);

        Assert.Contains("exactly one", (await Measure(new { operation = "chord", entity_ids = new[] { line, arc } }, success: false)).GetString());
        Assert.Contains("start_angle_degrees", (await Measure(new { operation = "chord", entity_ids = new[] { circle } }, success: false)).GetString());
        Assert.Contains("point", (await Measure(new { operation = "nearest_point", entity_ids = new[] { line } }, success: false)).GetString());
        await Measure(new { operation = "area", entity_ids = new[] { line } }, success: false);
        await Measure(new { operation = "intersections" }, success: false);
    }
}
