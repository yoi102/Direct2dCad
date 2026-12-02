using System.Text.Json;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tests;

/// <summary>explode_entities, purge_unused, match_properties, mirror with keep_source, and hatch fills that keep values.</summary>
public sealed class EntityOperationToolTests
{
    [Fact]
    public async Task ExplodeReportsExplodedCreatedAndSkippedIdsAsOneUndoStep()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var polyline = await Created(workspace, "add_polyline", new { points = new[] { new { x = 0, y = 0 }, new { x = 10, y = 0 }, new { x = 10, y = 10 } } });
        var circle = await Created(workspace, "add_circle", new { center_x = 30, center_y = 0, radius = 2 });
        var commands = workspace.Session.CadEditor.DocumentCommands;
        var before = commands.CreateUndoHistorySnapshot();

        var result = await workspace.Run("explode_entities", new { entity_ids = new[] { polyline, circle } });

        Assert.Equal([polyline], Ids(result, "exploded_entity_ids"));
        Assert.Equal([circle], Ids(result, "skipped_entity_ids"));
        var created = Ids(result, "created_entity_ids");
        Assert.Equal(2, created.Length);
        Assert.All(created, id => Assert.IsType<CadLine>(workspace.Document.GetEntity(new EntityId(id))));
        Assert.True(workspace.Document.GetEntity(new EntityId(polyline)).IsErased);
        Assert.Equal(created.Order(), workspace.Session.CadEditor.Selection.EntityIds.Select(id => id.Value).Order());

        // One undo step restores the polyline and the previous history.
        workspace.Session.CadEditor.UndoDocument();
        Assert.True(commands.UndoHistoryEquals(before));
        Assert.False(workspace.Document.GetEntity(new EntityId(polyline)).IsErased);
        Assert.All(created, id => Assert.True(workspace.Document.GetEntity(new EntityId(id)).IsErased));
    }

    [Fact]
    public async Task ExplodeFailsWithoutEditsWhenNothingCanExplodeOrAnEntityIsLocked()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var circle = await Created(workspace, "add_circle", new { center_x = 0, center_y = 0, radius = 2 });
        var rectangle = await Created(workspace, "add_rectangle", new { min_x = 0, min_y = 0, max_x = 4, max_y = 2 });
        await workspace.Run("set_entity_common_properties", new { entity_ids = new[] { rectangle }, locked = true });
        var undo = workspace.Session.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();

        var none = await workspace.Run("explode_entities", new { entity_ids = new[] { circle } }, success: false);
        Assert.Contains("entity_ids", none.GetProperty("error").GetString());
        await workspace.Run("explode_entities", new { entity_ids = new[] { rectangle } }, success: false);

        Assert.False(workspace.Document.GetEntity(new EntityId(rectangle)).IsErased);
        Assert.True(workspace.Session.CadEditor.DocumentCommands.UndoHistoryEquals(undo));
    }

    [Fact]
    public async Task PurgeRemovesUnusedItemsButKeepsTheDrawingLayerAndCountsEachKind()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        await workspace.Run("create_layer", new { name = "Unused" });
        await workspace.Run("create_layer", new { name = "Current" });
        await workspace.Run("set_drawing_layer", new { layer = "Current" });
        workspace.Document.CreateSolidFillStyle("Spare", CadColor.Blue);
        var line = await Created(workspace, "add_line", new { x1 = 0, y1 = 0, x2 = 10, y2 = 0, layer = "DefaultLayer" });
        var block = await workspace.Run("create_block", new { entity_ids = new[] { line }, name = "Spare block", base_x = 0, base_y = 0 });
        var reference = block.GetProperty("reference_entity_id").GetInt64();
        await workspace.Run("delete_entities", new { entity_ids = new[] { reference }, confirm = true });
        var commands = workspace.Session.CadEditor.DocumentCommands;
        var undo = commands.CreateUndoHistorySnapshot();

        await workspace.Run("purge_unused", new { }, success: false);
        Assert.True(commands.UndoHistoryEquals(undo));

        var purged = await workspace.Run("purge_unused", new { confirm = true });

        Assert.True(purged.GetProperty("changed").GetBoolean());
        var counts = purged.GetProperty("purged");
        Assert.Equal(1, counts.GetProperty("blocks").GetInt32());
        Assert.Equal(1, counts.GetProperty("layers").GetInt32());
        Assert.True(counts.GetProperty("styles").GetInt32() >= 1);
        Assert.Equal(purged.GetProperty("purged_count").GetInt32(), counts.EnumerateObject().Sum(count => count.Value.GetInt32()));
        Assert.DoesNotContain(workspace.Document.Layers.Values, layer => layer.Name == "Unused");
        Assert.Contains(workspace.Document.Layers.Values, layer => layer.Name == "Current");
        Assert.DoesNotContain(workspace.Document.Blocks.Values, block => block.Name == "Spare block");
        var purgedHistory = commands.CreateUndoHistorySnapshot();

        // Nothing left to purge: no undo step, and the result says nothing changed.
        var again = await workspace.Run("purge_unused", new { confirm = true });
        Assert.False(again.GetProperty("changed").GetBoolean());
        Assert.Equal(0, again.GetProperty("purged_count").GetInt32());
        Assert.True(commands.UndoHistoryEquals(purgedHistory));

        workspace.Session.CadEditor.UndoDocument();
        Assert.True(commands.UndoHistoryEquals(undo));
        Assert.Contains(workspace.Document.Layers.Values, layer => layer.Name == "Unused");
        Assert.Contains(workspace.Document.Blocks.Values, block => block.Name == "Spare block");
    }

    [Fact]
    public async Task PurgeKeepsWhatTheHostSessionProtects()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var kept = workspace.Document.CreateSolidFillStyle("Drawing default fill", CadColor.Red);
        var spare = workspace.Document.CreateSolidFillStyle("Spare", CadColor.Blue);
        workspace.Session.PurgeProtectedStyleIds = [kept];

        await workspace.Run("purge_unused", new { confirm = true });

        Assert.True(workspace.Document.Styles.ContainsKey(kept));
        Assert.False(workspace.Document.Styles.ContainsKey(spare));
    }

    [Fact]
    public async Task MatchPropertiesCopiesTheSourceAppearanceOnceAndReportsNoChangeWhenTargetsMatch()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        await workspace.Run("create_layer", new { name = "Walls" });
        var source = await Created(workspace, "add_circle", new
        {
            center_x = 0, center_y = 0, radius = 5, layer = "Walls", color = "#FF0000", line_weight = 0.7,
            fill = new { mode = "solid", color = "#00FF00" }
        });
        var target = await Created(workspace, "add_rectangle", new { min_x = 10, min_y = 0, max_x = 20, max_y = 5 });
        // A locked source may still be read.
        await workspace.Run("set_entity_common_properties", new { entity_ids = new[] { source }, locked = true });
        var commands = workspace.Session.CadEditor.DocumentCommands;
        var undo = commands.CreateUndoHistorySnapshot();

        var matched = await workspace.Run("match_properties", new { source_entity_id = source, target_entity_ids = new[] { target } });

        Assert.True(matched.GetProperty("changed").GetBoolean());
        Assert.Equal([target], Ids(matched, "changed_entity_ids"));
        var from = workspace.Document.GetEntity(new EntityId(source));
        var to = workspace.Document.GetEntity(new EntityId(target));
        Assert.Equal(from.LayerId, to.LayerId);
        Assert.Equal(from.GetGraphicStyleId(), to.GetGraphicStyleId());
        Assert.Equal(from.GetFillStyleId(), to.GetFillStyleId());
        Assert.Equal(from.LineWeight, to.LineWeight);
        var matchedHistory = commands.CreateUndoHistorySnapshot();

        var again = await workspace.Run("match_properties", new { source_entity_id = source, target_entity_ids = new[] { target, source } });
        Assert.False(again.GetProperty("changed").GetBoolean());
        Assert.True(commands.UndoHistoryEquals(matchedHistory));

        workspace.Session.CadEditor.UndoDocument();
        Assert.True(commands.UndoHistoryEquals(undo));
        Assert.NotEqual(from.LayerId, workspace.Document.GetEntity(new EntityId(target)).LayerId);
    }

    [Fact]
    public async Task MatchPropertiesRefusesLockedTargetsAndATargetListOfOnlyTheSource()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        await workspace.Run("create_layer", new { name = "Walls" });
        var source = await Created(workspace, "add_circle", new { center_x = 0, center_y = 0, radius = 5, layer = "Walls" });
        var target = await Created(workspace, "add_line", new { x1 = 10, y1 = 0, x2 = 20, y2 = 0 });
        await workspace.Run("set_entity_common_properties", new { entity_ids = new[] { target }, locked = true });
        var undo = workspace.Session.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();

        await workspace.Run("match_properties", new { source_entity_id = source, target_entity_ids = new[] { target } }, success: false);
        var onlySource = await workspace.Run("match_properties", new { source_entity_id = source, target_entity_ids = new[] { source } }, success: false);

        Assert.Contains("target_entity_ids", onlySource.GetProperty("error").GetString());
        Assert.Equal(LayerId.Default, workspace.Document.GetEntity(new EntityId(target)).LayerId);
        Assert.True(workspace.Session.CadEditor.DocumentCommands.UndoHistoryEquals(undo));
    }

    [Fact]
    public async Task MirrorWithKeepSourceAddsMirroredCopiesAndLeavesTheOriginals()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var line = await Created(workspace, "add_line", new { x1 = 1, y1 = 0, x2 = 5, y2 = 2 });
        var commands = workspace.Session.CadEditor.DocumentCommands;
        var undo = commands.CreateUndoHistorySnapshot();

        var result = await workspace.Run("transform_entities", new
        {
            entity_ids = new[] { line }, operation = "mirror", axis_x = 0, axis_y = 0, axis_angle_degrees = 90, keep_source = true
        });

        var original = Assert.IsType<CadLine>(workspace.Document.GetEntity(new EntityId(line)));
        Assert.Equal(new CadPointD(1, 0), original.Start);
        var copyId = Assert.Single(Ids(result, "created_entity_ids"));
        var copy = Assert.IsType<CadLine>(workspace.Document.GetEntity(new EntityId(copyId)));
        Assert.Equal(-1, copy.Start.X, 9);
        Assert.Equal(-5, copy.End.X, 9);
        Assert.Equal([copyId], workspace.Session.CadEditor.Selection.EntityIds.Select(id => id.Value));

        workspace.Session.CadEditor.UndoDocument();
        Assert.True(commands.UndoHistoryEquals(undo));
        Assert.True(workspace.Document.GetEntity(new EntityId(copyId)).IsErased);

        // keep_source is only for mirror; without it, mirror still moves the original.
        await workspace.Run("transform_entities", new { entity_ids = new[] { line }, operation = "move", delta_x = 1, delta_y = 0, keep_source = true }, success: false);
        await workspace.Run("transform_entities", new { entity_ids = new[] { line }, operation = "mirror", axis_x = 0, axis_y = 0, axis_angle_degrees = 90 });
        Assert.Equal(-1, original.Start.X, 9);
    }

    [Fact]
    public async Task HatchArgumentsLeftOutKeepTheEntityCurrentHatch()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var document = workspace.Document;
        var pattern = document.CreateHatchPattern("Mesh", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 4), [])]);
        var green = CadColor.FromRgb(0, 200, 0);
        var annotative = document.CreateHatchFillStyle("Annotative mesh", pattern, green, 2.0, Math.PI / 6, new CadPointD(1, 2), isAnnotative: true);
        var circle = await Created(workspace, "add_circle", new { center_x = 0, center_y = 0, radius = 5 });
        await workspace.Run("set_entity_fill", new { entity_ids = new[] { circle }, mode = "style", style = "Annotative mesh" });

        // Re-applying hatch with nothing to change keeps the entity's own style.
        var same = await workspace.Run("set_entity_fill", new { entity_ids = new[] { circle }, mode = "hatch" });
        Assert.False(same.GetProperty("changed").GetBoolean());
        Assert.Equal(annotative, document.GetEntity(new EntityId(circle)).GetFillStyleId());

        await workspace.Run("set_entity_fill", new { entity_ids = new[] { circle }, mode = "hatch", scale = 3 });

        var hatch = Assert.IsType<CadHatchFillStyle>(document.Styles[document.GetEntity(new EntityId(circle)).GetFillStyleId()!.Value]);
        Assert.Equal(3, hatch.HatchScale);
        Assert.Equal(pattern, hatch.PatternId);
        Assert.Equal(green, hatch.ForegroundColor);
        Assert.Equal(Math.PI / 6, hatch.HatchAngle, 12);
        Assert.Equal(new CadPointD(1, 2), hatch.HatchOrigin);
        Assert.True(hatch.IsAnnotative);
    }

    [Fact]
    public async Task HatchOnEntitiesWithDifferentHatchesKeepsEachOnesValues()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var document = workspace.Document;
        var first = await Created(workspace, "add_circle", new { center_x = 0, center_y = 0, radius = 5, fill = new { mode = "hatch", pattern = "Grid", color = "#FF0000" } });
        var second = await Created(workspace, "add_circle", new { center_x = 20, center_y = 0, radius = 5, fill = new { mode = "hatch", pattern = "Brick", color = "#0000FF" } });
        // A solid fill's colour is the current colour a new hatch keeps too.
        var third = await Created(workspace, "add_circle", new { center_x = 40, center_y = 0, radius = 5, fill = new { mode = "solid", color = "#00FF00" } });

        var result = await workspace.Run("set_entity_fill", new { entity_ids = new[] { first, second, third }, mode = "hatch", angle_degrees = 45 });

        CadHatchFillStyle Hatch(long id) => Assert.IsType<CadHatchFillStyle>(document.Styles[document.GetEntity(new EntityId(id)).GetFillStyleId()!.Value]);
        string Pattern(long id) => document.HatchPatterns[Hatch(id).PatternId].Name;
        Assert.Equal("Grid", Pattern(first));
        Assert.Equal(CadColor.FromRgb(255, 0, 0), Hatch(first).ForegroundColor);
        Assert.Equal("Brick", Pattern(second));
        Assert.Equal(CadColor.FromRgb(0, 0, 255), Hatch(second).ForegroundColor);
        Assert.Equal("ANSI31", Pattern(third));
        Assert.Equal(CadColor.FromRgb(0, 255, 0), Hatch(third).ForegroundColor);
        Assert.All(new[] { first, second, third }, id => Assert.Equal(Math.PI / 4, Hatch(id).HatchAngle, 12));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("fill_style_id").ValueKind);
        Assert.Equal(3, result.GetProperty("fill_style_ids").GetArrayLength());

        workspace.Session.CadEditor.UndoDocument();
        Assert.Equal(0, Hatch(first).HatchAngle);
        Assert.IsType<CadGradientFillStyle>(document.Styles[document.GetEntity(new EntityId(third)).GetFillStyleId()!.Value]);
    }

    [Fact]
    public async Task EditingToolsRefuseALockedEntityWithoutChangingIt()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var circle = await Created(workspace, "add_circle", new { center_x = 0, center_y = 0, radius = 5 });
        await workspace.Run("set_entity_common_properties", new { entity_ids = new[] { circle }, locked = true });
        var undo = workspace.Session.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();

        var refused = await workspace.Run("transform_entities", new { entity_ids = new[] { circle }, operation = "move", delta_x = 10, delta_y = 0 }, success: false);

        Assert.Contains("lock", refused.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CadPointD.Origin, Assert.IsType<CadCircle>(workspace.Document.GetEntity(new EntityId(circle))).Center);
        Assert.True(workspace.Session.CadEditor.DocumentCommands.UndoHistoryEquals(undo));
    }

    private static async Task<long> Created(LayerToolTests.ToolWorkspace workspace, string tool, object args) =>
        (await workspace.Run(tool, args)).GetProperty("created_entity_id").GetInt64();

    private static long[] Ids(JsonElement result, string name) =>
        result.GetProperty(name).EnumerateArray().Select(id => id.GetInt64()).ToArray();
}
