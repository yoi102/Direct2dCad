using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang.Strings;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Toolboxes;
using MessagePipe;

namespace Direct2dCad.ViewModels.Tests;

public sealed class LayersToolboxBehaviorTests
{
    [Fact]
    public void AddLayerCreatesAUniqueBottomLayerAndUndoRemovesItFromTheList()
    {
        using var fixture = new Fixture();
        fixture.Document.CreateLayer("Layer 1", CadColor.Red, CadLineWeight.Default);
        fixture.Toolbox.Attach(fixture.Context.Document);

        fixture.Toolbox.AddLayerCommand.Execute(null);

        var added = fixture.Toolbox.SelectedLayer!;
        Assert.Equal("Layer 2", added.Name);
        // A new layer gets the lowest drawing priority, so it is listed (and drawn) last.
        Assert.Same(added, fixture.Toolbox.Layers[^1]);
        Assert.True(fixture.Document.Layers.ContainsKey(added.LayerId));
        Assert.Equal(fixture.Toolbox.Layers.Count, fixture.Document.Layers.Count);

        fixture.Editor.Undo();
        fixture.Context.Publish();
        Assert.False(fixture.Document.Layers.ContainsKey(added.LayerId));
        Assert.DoesNotContain(fixture.Toolbox.Layers, item => item.LayerId == added.LayerId);
        Assert.NotNull(fixture.Toolbox.SelectedLayer);
    }

    [Fact]
    public void RenameIsUndoableAndUndoUpdatesTheItem()
    {
        using var fixture = new Fixture();
        var layerId = fixture.Document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        fixture.Toolbox.Attach(fixture.Context.Document);
        var item = fixture.Item(layerId);

        item.Name = "Doors";

        Assert.Equal("Doors", fixture.Document.GetLayer(layerId).Name);
        fixture.Editor.Undo();
        fixture.Context.Publish();
        Assert.Equal("Walls", fixture.Document.GetLayer(layerId).Name);
        Assert.Equal("Walls", fixture.Item(layerId).Name);
    }

    [Fact]
    public void DuplicateRenameWarnsLeavesTheDocumentAloneAndShowsTheRealName()
    {
        using var fixture = new Fixture();
        fixture.Document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        var doors = fixture.Document.CreateLayer("Doors", CadColor.Blue, CadLineWeight.Default);
        fixture.Toolbox.Attach(fixture.Context.Document);
        var item = fixture.Item(doors);
        fixture.Toolbox.SelectedLayer = item;
        var history = fixture.Editor.CreateDocumentHistorySnapshot();

        item.Name = "WALLS";

        Assert.True(fixture.Editor.DocumentHistoryEquals(history));
        Assert.Equal("Doors", fixture.Document.GetLayer(doors).Name);
        var warning = Assert.Single(fixture.Snackbar.Messages);
        Assert.Equal(Strings.LayerNameAlreadyExists, warning.Content);
        Assert.Equal(CadMessageLevel.Warning, warning.Level);
        // The rejected text must not stay in the list as if it had been applied.
        Assert.Equal("Doors", fixture.Item(doors).Name);
    }

    [Fact]
    public void BlankRenameIsRejectedAndTheItemShowsTheRealName()
    {
        using var fixture = new Fixture();
        var layerId = fixture.Document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        fixture.Toolbox.Attach(fixture.Context.Document);
        var item = fixture.Item(layerId);
        fixture.Toolbox.SelectedLayer = item;
        var history = fixture.Editor.CreateDocumentHistorySnapshot();

        item.Name = "   ";

        Assert.True(fixture.Editor.DocumentHistoryEquals(history));
        Assert.Equal("Walls", fixture.Document.GetLayer(layerId).Name);
        Assert.Equal("Walls", fixture.Item(layerId).Name);
    }

    [Fact]
    public async Task DeletingALayerInUseNeedsConfirmationAndUndoRestoresItsEntities()
    {
        using var fixture = new Fixture();
        var layerId = fixture.Document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        var line = fixture.Document.AddLine(CadPointD.Origin, new CadPointD(10, 0), layerId);
        fixture.Toolbox.Attach(fixture.Context.Document);
        fixture.Toolbox.SelectedLayer = fixture.Item(layerId);
        Assert.Equal(1, fixture.Item(layerId).EntityCount);

        fixture.Dialogs.ConfirmationResult = false;
        await fixture.Toolbox.DeleteSelectedLayerCommand.ExecuteAsync(null);
        Assert.True(fixture.Document.Layers.ContainsKey(layerId));
        Assert.False(line.IsErased);

        fixture.Dialogs.ConfirmationResult = true;
        await fixture.Toolbox.DeleteSelectedLayerCommand.ExecuteAsync(null);
        Assert.False(fixture.Document.Layers.ContainsKey(layerId));
        Assert.True(line.IsErased);
        Assert.DoesNotContain(fixture.Toolbox.Layers, item => item.LayerId == layerId);
        Assert.NotNull(fixture.Toolbox.SelectedLayer);

        fixture.Editor.Undo();
        fixture.Context.Publish();
        Assert.True(fixture.Document.Layers.ContainsKey(layerId));
        Assert.False(line.IsErased);
        Assert.Equal(1, fixture.Item(layerId).EntityCount);
    }

    [Fact]
    public async Task TheLastLayerCannotBeDeleted()
    {
        using var fixture = new Fixture();
        fixture.Toolbox.Attach(fixture.Context.Document);
        fixture.Dialogs.ConfirmationResult = true;
        var only = Assert.Single(fixture.Toolbox.Layers);
        fixture.Toolbox.SelectedLayer = only;

        Assert.False(fixture.Toolbox.DeleteSelectedLayerCommand.CanExecute(null));
        await fixture.Toolbox.DeleteSelectedLayerCommand.ExecuteAsync(null);

        Assert.True(fixture.Document.Layers.ContainsKey(only.LayerId));
        Assert.Same(only, Assert.Single(fixture.Toolbox.Layers));
    }

    [Fact]
    public async Task DeletingTheCurrentDrawingLayerFallsBackToAnExistingLayer()
    {
        using var fixture = new Fixture();
        var layerId = fixture.Document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        fixture.Context.Document.DrawingLayerId = layerId;
        fixture.Toolbox.Attach(fixture.Context.Document);
        fixture.Toolbox.SelectedLayer = fixture.Item(layerId);
        fixture.Dialogs.ConfirmationResult = true;

        await fixture.Toolbox.DeleteSelectedLayerCommand.ExecuteAsync(null);

        Assert.True(fixture.Document.Layers.ContainsKey(fixture.Context.Document.DrawingLayerId));
        Assert.NotEqual(layerId, fixture.Context.Document.DrawingLayerId);
    }

    [Theory]
    [InlineData("visible")]
    [InlineData("locked")]
    [InlineData("frozen")]
    public void VisibilityLockAndFreezeAreUndoable(string state)
    {
        using var fixture = new Fixture();
        var layerId = fixture.Document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        fixture.Toolbox.Attach(fixture.Context.Document);
        var item = fixture.Item(layerId);
        var layer = fixture.Document.GetLayer(layerId);

        switch (state)
        {
            case "visible": item.IsVisible = false; break;
            case "locked": item.IsLocked = true; break;
            case "frozen": item.IsFrozen = true; break;
        }

        Assert.Equal(state != "visible", layer.IsVisible);
        Assert.Equal(state == "locked", layer.IsLocked);
        Assert.Equal(state == "frozen", layer.IsFrozen);

        fixture.Editor.Undo();
        fixture.Context.Publish();
        Assert.True(layer.IsVisible);
        Assert.False(layer.IsLocked);
        Assert.False(layer.IsFrozen);
        Assert.True(fixture.Item(layerId).IsVisible);
        Assert.False(fixture.Item(layerId).IsLocked);
        Assert.False(fixture.Item(layerId).IsFrozen);
    }

    [Fact]
    public void ColorAndLineWeightEditsApplyAndInvalidWeightsFallBackToDefault()
    {
        using var fixture = new Fixture();
        var layerId = fixture.Document.CreateLayer("Walls", CadColor.Red, new CadLineWeight(0.5));
        fixture.Toolbox.Attach(fixture.Context.Document);
        var item = fixture.Item(layerId);
        var layer = fixture.Document.GetLayer(layerId);

        item.Color = CadColor.Blue;
        Assert.Equal(CadColor.Blue, layer.Color);

        item.LineWeight = double.NaN;
        Assert.Equal(CadLineWeight.Default, layer.LineWeight);

        // The default weight is already set, so this changes nothing and must not stay on screen.
        var history = fixture.Editor.CreateDocumentHistorySnapshot();
        fixture.Item(layerId).LineWeight = -1;
        Assert.True(fixture.Editor.DocumentHistoryEquals(history));
        Assert.Equal(CadLineWeight.Default.Value, fixture.Item(layerId).LineWeight);

        fixture.Editor.Undo();
        fixture.Editor.Undo();
        fixture.Context.Publish();
        Assert.Equal(CadColor.Red, layer.Color);
        Assert.Equal(0.5, layer.LineWeight.Value);
        Assert.Equal(CadColor.Red, fixture.Item(layerId).Color);
        Assert.Equal(0.5, fixture.Item(layerId).LineWeight);
    }

    [Fact]
    public void MovingLayersReordersPrioritiesAndRespectsTheEnds()
    {
        using var fixture = new Fixture();
        var a = fixture.Document.CreateLayer("A", CadColor.Red, CadLineWeight.Default);
        var b = fixture.Document.CreateLayer("B", CadColor.Blue, CadLineWeight.Default);
        fixture.Toolbox.Attach(fixture.Context.Document);
        var initial = fixture.Order();
        var top = fixture.Toolbox.Layers[0];
        var bottom = fixture.Toolbox.Layers[^1];

        fixture.Toolbox.SelectedLayer = top;
        Assert.False(fixture.Toolbox.MoveSelectedLayerUpCommand.CanExecute(null));
        Assert.True(fixture.Toolbox.MoveSelectedLayerDownCommand.CanExecute(null));
        fixture.Toolbox.SelectedLayer = bottom;
        Assert.False(fixture.Toolbox.MoveSelectedLayerDownCommand.CanExecute(null));

        fixture.Toolbox.MoveSelectedLayerUpCommand.Execute(null);

        var moved = fixture.Order();
        Assert.Equal(initial.Count, moved.Count);
        Assert.Equal(bottom.LayerId, moved[^2]);
        Assert.Equal(initial[^2], moved[^1]);
        Assert.Equal(bottom.LayerId, fixture.Toolbox.SelectedLayer!.LayerId);
        // The list order is the document's drawing priority order.
        Assert.Equal(moved, fixture.DocumentOrder());

        fixture.Editor.Undo();
        fixture.Context.Publish();
        Assert.Equal(initial, fixture.Order());
        Assert.Equal(initial, fixture.DocumentOrder());
        Assert.Contains(a, initial);
        Assert.Contains(b, initial);
    }

    [Fact]
    public void EditingThePriorityNumberReordersTheList()
    {
        using var fixture = new Fixture();
        fixture.Document.CreateLayer("A", CadColor.Red, CadLineWeight.Default);
        fixture.Toolbox.Attach(fixture.Context.Document);
        var bottom = fixture.Toolbox.Layers[^1];

        bottom.Priority = fixture.Toolbox.Layers.Max(item => item.Priority) + 10;

        Assert.Same(bottom, fixture.Toolbox.Layers[0]);
        Assert.Equal(fixture.Order(), fixture.DocumentOrder());
    }

    [Fact]
    public void CurrentDrawingLayerSynchronizesBetweenLayersToolboxAndDocument()
    {
        using var fixture = new Fixture();
        var walls = fixture.Document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        fixture.Toolbox.Attach(fixture.Context.Document);

        Assert.Equal(LayerId.Default, fixture.Toolbox.CurrentDrawingLayer?.LayerId);
        Assert.True(fixture.Item(LayerId.Default).IsCurrentDrawingLayer);
        Assert.False(fixture.Item(walls).IsCurrentDrawingLayer);

        // Setting via item command updates document and marks only the new active layer.
        fixture.Item(walls).SetAsCurrentCommand.Execute(null);
        Assert.Equal(walls, fixture.Context.Document.DrawingLayerId);
        Assert.Equal(walls, fixture.Toolbox.CurrentDrawingLayer?.LayerId);
        Assert.True(fixture.Item(walls).IsCurrentDrawingLayer);
        Assert.False(fixture.Item(LayerId.Default).IsCurrentDrawingLayer);

        // Changing DrawingLayerId externally (e.g. CLI / property panel) syncs back on interaction state change.
        fixture.Context.Document.DrawingLayerId = LayerId.Default;
        fixture.Context.Publish();
        Assert.Equal(LayerId.Default, fixture.Toolbox.CurrentDrawingLayer?.LayerId);
        Assert.True(fixture.Item(LayerId.Default).IsCurrentDrawingLayer);
        Assert.False(fixture.Item(walls).IsCurrentDrawingLayer);
    }

    private sealed class Fixture : IDisposable
    {
        public CadToolboxTestContext Context { get; } = new();
        public RecordingDialogService Dialogs { get; } = new();
        public RecordingSnackbarService Snackbar { get; } = new();
        public LayersToolboxViewModel Toolbox { get; }
        public Editor.CadEditor Editor => Context.Document.CadEditor;
        public CadDocument Document => Editor.Document;

        public Fixture()
        {
            Toolbox = new LayersToolboxViewModel(Context.Platform, Dialogs, Snackbar, Context.Platform,
                Context.GetService<ISubscriber<CadDocumentInteractionStateChangedMessage>>());
        }

        public LayerItemViewModel Item(LayerId layerId) => Toolbox.Layers.Single(item => item.LayerId == layerId);

        public List<LayerId> Order() => Toolbox.Layers.Select(item => item.LayerId).ToList();

        public List<LayerId> DocumentOrder() => Document.Layers.Values
            .OrderByDescending(layer => Document.DocumentSettings.LayerDrawingPriority.GetPriority(layer.Id))
            .ThenByDescending(layer => layer.Id.Value)
            .Select(layer => layer.Id)
            .ToList();

        public void Dispose()
        {
            Toolbox.Dispose();
            Context.Dispose();
        }
    }
}

internal sealed class RecordingSnackbarService : ISnackbarService
{
    public List<(object Content, CadMessageLevel Level)> Messages { get; } = [];

    public void Enqueue(object content, TimeSpan? durationOverride = null, bool promote = false,
        bool neverConsiderToBeDuplicate = false, CadMessageLevel level = CadMessageLevel.Information) =>
        Messages.Add((content, level));

    public void EnqueueInAll(object content, TimeSpan? durationOverride = null, bool promote = false,
        bool neverConsiderToBeDuplicate = false, CadMessageLevel level = CadMessageLevel.Information) =>
        Messages.Add((content, level));

    public void Enqueue(object identifier, object content, TimeSpan? durationOverride = null,
        bool promote = false, bool neverConsiderToBeDuplicate = false,
        CadMessageLevel level = CadMessageLevel.Information) =>
        Messages.Add((content, level));
}
