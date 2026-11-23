using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class LayerCommandContractTests
{
    [Fact]
    public void CreateLayerAppliesPropertiesAndRedoRestoresAnEditableVisibleLayer()
    {
        var document = CadDocument.Create("Create");
        var style = document.CreateGraphicStyle("Pen", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var command = new CreateLayerCommand("Walls", CadColor.Red, new CadLineWeight(0.7), style, drawingPriority: 12);

        Assert.True(command.Execute(document).AffectsDocumentStructure);
        var layerId = command.LayerId!.Value;
        var layer = document.GetLayer(layerId);
        Assert.Equal("Walls", layer.Name);
        Assert.Equal(CadColor.Red, layer.Color);
        Assert.Equal(new CadLineWeight(0.7), layer.LineWeight);
        Assert.Equal(style, layer.DefaultGraphicStyleId);
        Assert.Equal(12, document.DocumentSettings.LayerDrawingPriority.GetPriority(layerId));

        Assert.True(command.Undo(document).AffectsDocumentStructure);
        Assert.False(document.Layers.ContainsKey(layerId));
        Assert.False(document.DocumentSettings.LayerDrawingPriority.Priorities.ContainsKey(layerId));

        command.Execute(document);
        var restored = document.GetLayer(layerId);
        Assert.Equal("Walls", restored.Name);
        Assert.True(restored.IsVisible);
        Assert.False(restored.IsLocked);
        Assert.False(restored.IsFrozen);
        Assert.Equal(style, restored.DefaultGraphicStyleId);
        Assert.Equal(12, document.DocumentSettings.LayerDrawingPriority.GetPriority(layerId));
    }

    [Fact]
    public void CreateLayerWithoutPriorityGoesBelowTheLowestOtherLayer()
    {
        var document = CadDocument.Create("Priority");
        var priorities = document.DocumentSettings.LayerDrawingPriority;
        priorities.SetDefaultPriority(0);
        priorities.SetPriority(LayerId.Default, 5);
        var low = document.CreateLayer("Low", CadColor.Green, CadLineWeight.Default);
        priorities.SetPriority(low, 3);
        var command = new CreateLayerCommand("New", CadColor.Red, CadLineWeight.Default);

        command.Execute(document);

        Assert.Equal(2, priorities.GetPriority(command.LayerId!.Value));
    }

    [Fact]
    public void CreateLayerKeepsItsResolvedPriorityOnRedoEvenIfLowerLayersWereAdded()
    {
        var document = CadDocument.Create("Redo priority");
        var priorities = document.DocumentSettings.LayerDrawingPriority;
        var command = new CreateLayerCommand("New", CadColor.Red, CadLineWeight.Default);
        command.Execute(document);
        var resolved = priorities.GetPriority(command.LayerId!.Value);
        command.Undo(document);
        var lower = document.CreateLayer("Lower", CadColor.Green, CadLineWeight.Default);
        priorities.SetPriority(lower, resolved - 10);

        command.Execute(document);

        Assert.Equal(resolved, priorities.GetPriority(command.LayerId!.Value));
    }

    [Fact]
    public void CreateLayerAtTheMinimumPriorityDoesNotOverflow()
    {
        var document = CadDocument.Create("Min priority");
        document.DocumentSettings.LayerDrawingPriority.SetPriority(LayerId.Default, int.MinValue);
        var command = new CreateLayerCommand("New", CadColor.Red, CadLineWeight.Default);

        command.Execute(document);

        Assert.Equal(int.MinValue, document.DocumentSettings.LayerDrawingPriority.GetPriority(command.LayerId!.Value));
    }

    [Fact]
    public void CreateLayerUndoBeforeExecuteDoesNothing()
    {
        var document = CadDocument.Create("Undo first");
        var layers = document.Layers.Count;

        new CreateLayerCommand("New", CadColor.Red, CadLineWeight.Default).Undo(document);

        Assert.Equal(layers, document.Layers.Count);
    }

    [Fact]
    public void DeleteLayerReportsEachEntityAndUndoRestoresLayerStateAndErasedEntities()
    {
        var document = CadDocument.Create("Delete");
        var style = document.CreateGraphicStyle("Pen", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var layerId = document.CreateLayer("Notes", CadColor.Green, new CadLineWeight(0.3), style);
        var layer = document.GetLayer(layerId);
        layer.SetVisible(false);
        layer.SetFrozen(true);
        var live = document.AddLine(CadPointD.Origin, new CadPointD(10, 0), layerId);
        var alreadyErased = document.AddLine(CadPointD.Origin, new CadPointD(0, 10), layerId);
        alreadyErased.Erase();
        var other = document.AddLine(CadPointD.Origin, new CadPointD(5, 5));
        var command = new DeleteLayerCommand(layerId);

        var executed = command.Execute(document);

        Assert.True(executed.AffectsDocumentStructure);
        Assert.Equal(new[] { live.Id, alreadyErased.Id }.Order(), executed.EntityChanges.Select(change => change.EntityId).Order());
        Assert.All(executed.EntityChanges, change => Assert.Equal(CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility, change.Kind));
        Assert.True(live.IsErased);
        Assert.False(other.IsErased);

        var undone = command.Undo(document);

        var restored = document.GetLayer(layerId);
        Assert.Equal("Notes", restored.Name);
        Assert.Equal(CadColor.Green, restored.Color);
        Assert.Equal(new CadLineWeight(0.3), restored.LineWeight);
        Assert.Equal(style, restored.DefaultGraphicStyleId);
        Assert.False(restored.IsVisible);
        Assert.True(restored.IsFrozen);
        Assert.False(live.IsErased);
        Assert.True(alreadyErased.IsErased);
        Assert.False(document.DocumentSettings.LayerDrawingPriority.Priorities.ContainsKey(layerId));
        var restoredKind = Assert.Single(undone.EntityChanges, change => change.EntityId == live.Id).Kind;
        Assert.True(restoredKind.HasFlag(CadEntityChangeKind.Created), restoredKind.ToString());
        Assert.True(restoredKind.HasFlag(CadEntityChangeKind.Layer), restoredKind.ToString());
        Assert.True(restoredKind.HasFlag(CadEntityChangeKind.Geometry), restoredKind.ToString());
        Assert.True(undone.AffectsDocumentStructure);
    }

    [Fact]
    public void DeleteLayerOfAMissingLayerAndUndoBeforeExecuteAreNoOps()
    {
        var document = CadDocument.Create("Missing");
        var command = new DeleteLayerCommand(new LayerId(9999));

        Assert.False(command.Execute(document).DocumentChanged);
        Assert.False(command.Undo(document).DocumentChanged);
    }

    [Fact]
    public void DeleteLayerUndoIsANoOpWhenTheLayerAlreadyExistsAgain()
    {
        var document = CadDocument.Create("Exists");
        var layerId = document.CreateLayer("Notes", CadColor.Green, CadLineWeight.Default);
        var command = new DeleteLayerCommand(layerId);
        command.Execute(document);
        command.Undo(document);

        Assert.False(command.Undo(document).DocumentChanged);
        Assert.Equal("Notes", document.GetLayer(layerId).Name);
    }
}
