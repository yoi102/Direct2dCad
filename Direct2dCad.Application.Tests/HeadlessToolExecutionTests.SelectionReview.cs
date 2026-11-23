using Direct2dCad.Application.Tools;
using Direct2dCad.Db;

namespace Direct2dCad.Application.Tests;

public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public async Task AreaSelectionToolsNeverPickHiddenOrFrozenEntitiesSoAFollowingDeleteKeepsThem()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Hidden content").Session;
        var document = session.CadEditor.Document;
        var executor = new CadWorkspaceToolExecutor(workspace);
        async Task<long> Add(object arguments) =>
            (await Execute(executor, "add_line", arguments)).GetProperty("result").GetProperty("created_entity_id").GetInt64();
        await Execute(executor, "create_layer", new { name = "Hidden" });
        await Execute(executor, "create_layer", new { name = "Frozen" });
        await Execute(executor, "create_layer", new { name = "Locked" });
        var hidden = await Add(new { x1 = 0, y1 = 0, x2 = 10, y2 = 0 });
        var frozen = await Add(new { x1 = 0, y1 = 10, x2 = 10, y2 = 10 });
        var locked = await Add(new { x1 = 0, y1 = 20, x2 = 10, y2 = 20 });
        var invisible = await Add(new { x1 = 0, y1 = 30, x2 = 10, y2 = 30 });
        var shown = await Add(new { x1 = 0, y1 = 40, x2 = 10, y2 = 40 });
        await Execute(executor, "change_entity_layer", new { entity_ids = new[] { hidden }, layer = "Hidden" });
        await Execute(executor, "change_entity_layer", new { entity_ids = new[] { frozen }, layer = "Frozen" });
        await Execute(executor, "change_entity_layer", new { entity_ids = new[] { locked }, layer = "Locked" });
        await Execute(executor, "set_entity_common_properties", new { entity_ids = new[] { invisible }, visible = false });
        await Execute(executor, "set_layer_properties", new { layer = "Hidden", visible = false });
        await Execute(executor, "set_layer_properties", new { layer = "Frozen", frozen = true });
        await Execute(executor, "set_layer_properties", new { layer = "Locked", locked = true });

        // Locked layers stay selectable, as they are for a click.
        long[] expected = [locked, shown];
        Assert.Equal(expected, SelectedIds(await Execute(executor, "select_by_bounds", new { min_x = -5, min_y = -5, max_x = 15, max_y = 45 })));
        Assert.Equal(expected, SelectedIds(await Execute(executor, "select_by_bounds",
            new { min_x = -5, min_y = -5, max_x = 15, max_y = 45, require_contained = true })));
        var around = new[] { new { x = -60, y = 20 }, new { x = 5, y = -60 }, new { x = 70, y = 20 }, new { x = 5, y = 100 } };
        Assert.Equal(expected, SelectedIds(await Execute(executor, "select_by_polygon", new { points = around })));
        Assert.Equal(expected, SelectedIds(await Execute(executor, "select_by_polygon", new { points = around, require_contained = true })));

        await Execute(executor, "set_layer_properties", new { layer = "Locked", locked = false });
        await Execute(executor, "delete_entities", new { confirm = true });
        foreach (var id in new[] { hidden, frozen, invisible })
            Assert.False(document.GetEntity(new EntityId(id)).IsErased);
        Assert.True(document.GetEntity(new EntityId(shown)).IsErased);
    }
}
