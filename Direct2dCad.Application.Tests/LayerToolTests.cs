using System.Text.Json;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tests;

public sealed class LayerToolTests
{
    [Fact]
    public async Task CreateLayerAppliesDefaultsAndExplicitValues()
    {
        using var workspace = new ToolWorkspace();

        var plain = await workspace.Run("create_layer", new { name = "  Walls " });
        var styled = await workspace.Run("create_layer", new { name = "Doors", color = "#FF0000", line_weight = 0.5, drawing_priority = 9 });

        Assert.Equal("Walls", plain.GetProperty("Name").GetString());
        Assert.Equal("#FF00FF00", plain.GetProperty("color").GetString());
        Assert.Equal(CadLineWeight.Default.Value, plain.GetProperty("line_weight").GetDouble());
        Assert.True(plain.GetProperty("visible").GetBoolean());
        Assert.False(plain.GetProperty("locked").GetBoolean());
        Assert.Equal("#FFFF0000", styled.GetProperty("color").GetString());
        Assert.Equal(0.5, styled.GetProperty("line_weight").GetDouble());
        Assert.Equal(9, styled.GetProperty("drawing_priority").GetInt32());
        Assert.Equal(0, styled.GetProperty("entity_count").GetInt32());
        Assert.Equal(3, workspace.Document.Layers.Count);
    }

    [Fact]
    public async Task ListLayersOrdersByPriorityThenNewestFirst()
    {
        using var workspace = new ToolWorkspace();
        await workspace.Run("create_layer", new { name = "Low", drawing_priority = -5 });
        await workspace.Run("create_layer", new { name = "High", drawing_priority = 50 });
        await workspace.Run("create_layer", new { name = "Tie", drawing_priority = 50 });

        var listed = await workspace.Run("list_layers", new { });

        Assert.Equal(4, listed.GetProperty("count").GetInt32());
        Assert.Equal(new[] { "Tie", "High", "DefaultLayer", "Low" }.Take(2),
            listed.GetProperty("layers").EnumerateArray().Select(layer => layer.GetProperty("Name").GetString()).Take(2));
        Assert.Equal("Low", listed.GetProperty("layers")[3].GetProperty("Name").GetString());
    }

    [Fact]
    public async Task RenameLayerResolvesByNameOrIdAndIsUndoable()
    {
        using var workspace = new ToolWorkspace();
        var created = await workspace.Run("create_layer", new { name = "Walls" });
        var id = created.GetProperty("id").GetInt64();

        var byName = await workspace.Run("rename_layer", new { layer = "WALLS", new_name = " Partitions " });
        Assert.Equal("Partitions", byName.GetProperty("Name").GetString());
        var byId = await workspace.Run("rename_layer", new { layer = id.ToString(), new_name = "Shell" });
        Assert.Equal("Shell", byId.GetProperty("Name").GetString());

        // Each mutating tool call creates its own undo/redo step.
        await workspace.Run("undo", new { });
        Assert.Equal("Partitions", workspace.Document.GetLayer(new LayerId(id)).Name);
        await workspace.Run("undo", new { });
        Assert.Equal("Walls", workspace.Document.GetLayer(new LayerId(id)).Name);
        await workspace.Run("undo", new { });
        Assert.False(workspace.Document.Layers.ContainsKey(new LayerId(id)));
        await workspace.Run("redo", new { });
        Assert.Equal("Walls", workspace.Document.GetLayer(new LayerId(id)).Name);
        await workspace.Run("redo", new { });
        Assert.Equal("Partitions", workspace.Document.GetLayer(new LayerId(id)).Name);
        await workspace.Run("redo", new { });
        Assert.Equal("Shell", workspace.Document.GetLayer(new LayerId(id)).Name);
        var missing = await workspace.Run("rename_layer", new { layer = "Nope", new_name = "X" }, success: false);
        Assert.Contains("Layer not found: Nope", missing.GetProperty("error").GetString());
    }

    [Fact]
    public async Task DeleteLayerRequiresBothConfirmationsAndReportsTheDeletedEntities()
    {
        using var workspace = new ToolWorkspace();
        var created = await workspace.Run("create_layer", new { name = "Temp" });
        var layerId = new LayerId(created.GetProperty("id").GetInt64());
        workspace.Document.AddLine(CadPointD.Origin, new CadPointD(1, 0), layerId);
        workspace.Document.AddLine(CadPointD.Origin, new CadPointD(0, 1), layerId);

        await workspace.Run("delete_layer", new { layer = "Temp", delete_entities = false, confirm = true }, success: false);
        await workspace.Run("delete_layer", new { layer = "Temp", delete_entities = true, confirm = false }, success: false);
        await workspace.Run("delete_layer", new { layer = "Temp", delete_entities = true }, success: false);
        Assert.True(workspace.Document.Layers.ContainsKey(layerId));

        var deleted = await workspace.Run("delete_layer", new { layer = "Temp", delete_entities = true, confirm = true });

        Assert.Equal(layerId.Value, deleted.GetProperty("deleted_layer_id").GetInt64());
        Assert.Equal("Temp", deleted.GetProperty("deleted_layer_name").GetString());
        Assert.Equal(2, deleted.GetProperty("deleted_entity_count").GetInt32());
        Assert.Equal(1, deleted.GetProperty("remaining_layer_count").GetInt32());
        Assert.False(workspace.Document.Layers.ContainsKey(layerId));
    }

    [Fact]
    public async Task SetLayerPropertiesChangesOnlyTheSuppliedProperties()
    {
        using var workspace = new ToolWorkspace();
        var created = await workspace.Run("create_layer", new { name = "Walls", color = "blue", line_weight = 0.7, drawing_priority = 3 });
        var layerId = new LayerId(created.GetProperty("id").GetInt64());
        var layer = workspace.Document.GetLayer(layerId);

        await workspace.Run("set_layer_properties", new { layer = "Walls" }, success: false);
        var colored = await workspace.Run("set_layer_properties", new { layer = "Walls", color = "#00FF00" });
        Assert.Equal("#FF00FF00", colored.GetProperty("color").GetString());
        Assert.Equal(0.7, colored.GetProperty("line_weight").GetDouble());

        var weighted = await workspace.Run("set_layer_properties", new { layer = "Walls", line_weight = 0.25 });
        Assert.Equal("#FF00FF00", weighted.GetProperty("color").GetString());
        Assert.Equal(0.25, weighted.GetProperty("line_weight").GetDouble());

        var hidden = await workspace.Run("set_layer_properties", new { layer = "Walls", visible = false });
        Assert.False(hidden.GetProperty("visible").GetBoolean());
        Assert.False(layer.IsLocked);
        Assert.False(layer.IsFrozen);
        await workspace.Run("set_layer_properties", new { layer = "Walls", locked = true });
        Assert.False(layer.IsVisible);
        Assert.True(layer.IsLocked);
        await workspace.Run("set_layer_properties", new { layer = "Walls", frozen = true });
        Assert.True(layer.IsLocked);
        Assert.True(layer.IsFrozen);

        var prioritized = await workspace.Run("set_layer_properties", new { layer = "Walls", drawing_priority = 12 });
        Assert.Equal(12, prioritized.GetProperty("drawing_priority").GetInt32());
        Assert.Equal(12, workspace.Document.DocumentSettings.LayerDrawingPriority.GetPriority(layerId));
        Assert.Equal(0.25, layer.LineWeight.Value);
    }

    [Fact]
    public async Task ReorderLayersAssignsDescendingPrioritiesAndRejectsIncompleteOrders()
    {
        using var workspace = new ToolWorkspace();
        var a = (await workspace.Run("create_layer", new { name = "A" })).GetProperty("id").GetInt64();
        var b = (await workspace.Run("create_layer", new { name = "B" })).GetProperty("id").GetInt64();

        await workspace.Run("reorder_layers", new { layer_order = new[] { "A", "B" } }, success: false);
        await workspace.Run("reorder_layers", new { layer_order = new[] { "A", "B", "Missing" } }, success: false);
        var reordered = await workspace.Run("reorder_layers", new { layer_order = new[] { "B", "1", a.ToString() } });

        Assert.Equal(new[] { "B", "DefaultLayer", "A" }, reordered.GetProperty("layers").EnumerateArray().Select(layer => layer.GetProperty("Name").GetString()));
        var priorities = workspace.Document.DocumentSettings.LayerDrawingPriority;
        Assert.Equal(2, priorities.GetPriority(new LayerId(b)));
        Assert.Equal(1, priorities.GetPriority(LayerId.Default));
        Assert.Equal(0, priorities.GetPriority(new LayerId(a)));
    }

    internal sealed class ToolWorkspace : ICadToolWorkspace, ICadWorkspaceDocument, IDisposable
    {
        private readonly CadToolWorkspaceDocument _document;
        private readonly CadWorkspaceToolExecutor _executor;

        public ToolWorkspace()
        {
            Session = new CadToolDocumentSession(CadDocument.Create("Tools"));
            _document = new("doc", Session.CadEditor.Document.Id.Value, "Tools", "", false, true, this);
            _executor = new CadWorkspaceToolExecutor(this);
        }

        public CadToolDocumentSession Session { get; }
        public CadDocument Document => Session.CadEditor.Document;
        ICadToolDocumentSession ICadWorkspaceDocument.Session => Session;

        public async Task<JsonElement> Run(string tool, object args, bool success = true)
        {
            var result = await _executor.ExecuteAsync(new(Guid.NewGuid().ToString(), tool, JsonSerializer.Serialize(args)), default);
            using var json = JsonDocument.Parse(result);
            Assert.True(success == json.RootElement.GetProperty("success").GetBoolean(), json.RootElement.GetRawText());
            if (!success || !json.RootElement.TryGetProperty("result", out var payload)) return json.RootElement.Clone();
            return payload.TryGetProperty("result", out var inner) ? inner.Clone() : payload.Clone();
        }

        public IReadOnlyList<CadToolWorkspaceDocument> GetDocuments() => [_document];
        public CadToolWorkspaceDocument? GetActiveDocument() => _document;
        public CadToolWorkspaceDocument GetRequiredDocument(string id) => id == "doc" ? _document : throw new ArgumentException("Document missing");
        public CadToolWorkspaceDocument CreateDocument(string? name) => throw new NotSupportedException();
        public bool ActivateDocument(string id) => throw new NotSupportedException();
        public Task<CadToolWorkspaceDocument> OpenDocumentAsync(string path, CancellationToken token) => throw new NotSupportedException();
        public bool RenameDocument(string id, string name) => throw new NotSupportedException();
        public Task<bool> SaveDocumentAsync(string id, string? path, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> CloseDocumentAsync(string id) => throw new NotSupportedException();
        public void Load(CadDocument document, string path) => throw new NotSupportedException();
        public Task<T> RunAsync<T>(string message, Func<CancellationToken, Task<T>> operation, CancellationToken token = default) => operation(token);
        public void Dispose() => Session.Dispose();
    }
}
