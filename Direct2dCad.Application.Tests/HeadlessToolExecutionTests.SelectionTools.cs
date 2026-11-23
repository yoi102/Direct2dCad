using System.Text.Json;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;

namespace Direct2dCad.Application.Tests;

/// <summary>Selection by bounds, polygon and filter, the drawing layer, and the editor selection history.</summary>
public sealed partial class HeadlessToolExecutionTests
{
    private static long[] SelectedIds(JsonElement result) => result.GetProperty("result").GetProperty("selected_entity_ids")
        .EnumerateArray().Select(id => id.GetInt64()).Order().ToArray();

    [Fact]
    public async Task SelectByBoundsAndPolygonPickIntersectingOrContainedEntities()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Areas").Session;
        var document = session.CadEditor.Document;
        var executor = new CadWorkspaceToolExecutor(workspace);
        // Area selection searches the editor's spatial index, which only editor commands keep current.
        async Task<long> Add(string tool, object arguments) =>
            (await Execute(executor, tool, arguments)).GetProperty("result").GetProperty("created_entity_id").GetInt64();
        var left = await Add("add_line", new { x1 = 0, y1 = 0, x2 = 10, y2 = 0 });
        var right = await Add("add_line", new { x1 = 20, y1 = 0, x2 = 30, y2 = 0 });
        var circle = await Add("add_circle", new { center_x = 5, center_y = 20, radius = 5 });

        var crossing = await Execute(executor, "select_by_bounds", new { min_x = 5, min_y = -1, max_x = 25, max_y = 1 });
        Assert.Equal(new[] { left, right }, SelectedIds(crossing));
        Assert.Equal(2, crossing.GetProperty("result").GetProperty("count").GetInt32());
        var contained = await Execute(executor, "select_by_bounds", new { min_x = -1, min_y = -1, max_x = 25, max_y = 1, require_contained = true });
        Assert.Equal(new[] { left }, SelectedIds(contained));
        var added = await Execute(executor, "select_by_bounds", new { min_x = 0, min_y = 14, max_x = 10, max_y = 26, mode = "add" });
        Assert.Equal(new[] { left, circle }, SelectedIds(added));
        await Execute(executor, "select_by_bounds", new { min_x = 0, min_y = 0, max_x = 0, max_y = 10 }, success: false);
        Assert.Equal(new[] { left, circle }, session.CadEditor.Selection.EntityIds.Select(id => id.Value).Order());

        var triangle = new[] { new { x = -20, y = 10 }, new { x = 30, y = 10 }, new { x = 5, y = 60 } };
        Assert.Equal(new[] { circle }, SelectedIds(await Execute(executor, "select_by_polygon", new { points = triangle, require_contained = true })));
        var everything = new[] { new { x = -50, y = -50 }, new { x = 50, y = -50 }, new { x = 50, y = 50 }, new { x = -50, y = 50 } };
        Assert.Equal(new[] { left, right, circle }, SelectedIds(await Execute(executor, "select_by_polygon", new { points = everything })));
        Assert.Equal(new[] { left, right }, SelectedIds(await Execute(executor, "select_by_polygon", new { points = triangle, mode = "Remove" })));
        await Execute(executor, "select_by_polygon", new { points = triangle.Take(2).ToArray() }, success: false);

        // Only the active space is searched.
        await Execute(executor, "activate_space", new { space = "paper", layout_id = document.Layouts.Values.Single().Id.Value });
        Assert.Empty(SelectedIds(await Execute(executor, "select_by_polygon", new { points = everything })));
    }

    [Fact]
    public async Task SelectByFilterCombinesLayerNameVisibilityAndLockState()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Filters").Session;
        var document = session.CadEditor.Document;
        var notes = document.CreateLayer("Notes", CadColor.Red, CadLineWeight.Default);
        var left = document.AddLine(new(0, 0), new(10, 0), name: "Left edge").Id.Value;
        var right = document.AddLine(new(20, 0), new(30, 0), notes, name: "Right edge").Id.Value;
        var circle = document.AddCircle(new(5, 20), 5, name: "Hole").Id.Value;
        var executor = new CadWorkspaceToolExecutor(workspace);
        await Execute(executor, "set_entity_common_properties", new { entity_ids = new[] { right }, visible = false });
        await Execute(executor, "set_entity_common_properties", new { entity_ids = new[] { circle }, locked = true });

        Assert.Equal(new[] { right }, SelectedIds(await Execute(executor, "select_by_filter", new { layer = "notes" })));
        Assert.Equal(new[] { right }, SelectedIds(await Execute(executor, "select_by_filter", new { layer = notes.Value.ToString() })));
        Assert.Equal(new[] { left, right }, SelectedIds(await Execute(executor, "select_by_filter", new { name_contains = "EDGE" })));
        Assert.Equal(new[] { right }, SelectedIds(await Execute(executor, "select_by_filter", new { visible = false })));
        Assert.Equal(new[] { circle }, SelectedIds(await Execute(executor, "select_by_filter", new { locked = true })));
        Assert.Equal(new[] { left }, SelectedIds(await Execute(executor, "select_by_filter", new { type = "Line", visible = true })));
        Assert.Equal(new[] { left, circle }, SelectedIds(await Execute(executor, "select_by_filter", new { type = "circle", mode = "toggle" })));
        Assert.Equal(new[] { left }, SelectedIds(await Execute(executor, "select_by_filter", new { type = "circle", mode = "Toggle" })));

        await Execute(executor, "select_by_filter", new { }, success: false);
        await Execute(executor, "select_by_filter", new { layer = "Missing" }, success: false);
        Assert.Equal(new[] { left }, session.CadEditor.Selection.EntityIds.Select(id => id.Value));
    }

    [Fact]
    public async Task DrawingLayerViewportAndSelectionHistoryToolsUseTheActiveSpace()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Layers and views").Session;
        var document = session.CadEditor.Document;
        var parts = document.CreateLayer("Parts", CadColor.Blue, CadLineWeight.Default);
        var line = document.AddLine(new(0, 0), new(100, 50)).Id.Value;
        var executor = new CadWorkspaceToolExecutor(workspace);

        var drawingLayer = (await Execute(executor, "set_drawing_layer", new { layer = "parts" })).GetProperty("result");
        Assert.Equal(parts.Value, drawingLayer.GetProperty("layer_id").GetInt64());
        Assert.Equal("Parts", drawingLayer.GetProperty("layer").GetString());
        Assert.Equal(parts, session.DrawingLayerId);
        var created = (await Execute(executor, "add_line", new { x1 = 0, y1 = 0, x2 = 1, y2 = 1 })).GetProperty("result").GetProperty("created_entity_id").GetInt64();
        Assert.Equal(parts, document.GetEntity(new EntityId(created)).LayerId);
        await Execute(executor, "set_drawing_layer", new { layer = "Missing" }, success: false);
        Assert.Equal(parts, session.DrawingLayerId);

        await Execute(executor, "set_viewport", new { operation = "zoom_entity", entity_id = line });
        Assert.True(session.CadEditor.Viewport.VisibleWorldBounds.Contains(document.GetEntity(new EntityId(line)).Bounds));
        await Execute(executor, "set_viewport", new { operation = "fit_bounds", entity_id = line, padding = 0 });
        var missing = await Execute(executor, "set_viewport", new { operation = "zoom_entity", entity_id = 987654 }, success: false);
        Assert.Contains("active drawing space", missing.GetProperty("error").GetString());

        await Execute(executor, "select_entities", new { entity_ids = new[] { line } });
        Assert.Empty(SelectedIds(await Execute(executor, "clear_selection", new { })));
        var undone = await Execute(executor, "undo_view", new { });
        Assert.Equal("undo_view", undone.GetProperty("result").GetProperty("action").GetString());
        Assert.Equal(new[] { line }, SelectedIds(undone));
        var redone = await Execute(executor, "redo_view", new { });
        Assert.Equal("redo_view", redone.GetProperty("result").GetProperty("action").GetString());
        Assert.Empty(SelectedIds(redone));
    }
}
