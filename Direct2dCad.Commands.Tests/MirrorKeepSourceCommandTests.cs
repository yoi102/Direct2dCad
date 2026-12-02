using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class MirrorKeepSourceCommandTests
{
    [Fact]
    public void KeepingTheSourceAddsMirroredCopiesThatUndoErasesAndRedoBringsBack()
    {
        var document = CadDocument.Create("mirror");
        var line = document.AddLine(new(10, 5), new(20, 15));
        var arc = document.AddArc(new(30, 0), 5, 0.2, 1.1);
        var command = new MirrorEntitiesCommand([line.Id, arc.Id], CadPointD.Origin, Math.PI / 2, keepSource: true);

        command.Execute(document);

        Assert.Equal(2, command.CreatedEntityIds.Count);
        Assert.True(line.Start.NearEquals(new(10, 5)));
        var copy = Assert.IsType<CadLine>(document.GetEntity(command.CreatedEntityIds[0]));
        Assert.True(copy.Start.NearEquals(new(-10, 5), 1e-9));
        Assert.True(copy.End.NearEquals(new(-20, 15), 1e-9));
        var arcCopy = Assert.IsType<CadArc>(document.GetEntity(command.CreatedEntityIds[1]));
        Assert.True(arcCopy.Center.NearEquals(new(-30, 0), 1e-9));

        command.Undo(document);
        Assert.All(command.CreatedEntityIds, id => Assert.True(document.GetEntity(id).IsErased));
        Assert.False(line.IsErased);

        var ids = command.CreatedEntityIds.ToArray();
        command.Execute(document);
        Assert.Equal(ids, command.CreatedEntityIds);
        Assert.False(copy.IsErased);
        Assert.True(copy.Start.NearEquals(new(-10, 5), 1e-9));
    }

    [Fact]
    public void KeepingTheSourceNeedsOnlyALayerThatTakesTheCopy()
    {
        // As COPYOBJ: a locked entity is not changed by mirroring a copy of it, but nothing can go on a locked layer.
        var document = CadDocument.Create("mirror");
        var lockedEntity = document.AddLine(new(0, 0), new(10, 0));
        lockedEntity.SetLocked(true);
        var layer = document.CreateLayer("Locked", CadColor.Red, CadLineWeight.Default);
        var onLockedLayer = document.AddLine(new(0, 5), new(10, 5), layer);
        document.GetLayer(layer).SetLocked(true);

        var keep = new MirrorEntitiesCommand([lockedEntity.Id], CadPointD.Origin, 0, keepSource: true);
        keep.Execute(document);
        Assert.Single(keep.CreatedEntityIds);
        Assert.Throws<InvalidOperationException>(() =>
            new MirrorEntitiesCommand([lockedEntity.Id], CadPointD.Origin, 0).Execute(document));

        var entities = document.Entities.Count;
        var error = Assert.Throws<InvalidOperationException>(() =>
            new MirrorEntitiesCommand([onLockedLayer.Id], CadPointD.Origin, 0, keepSource: true).Execute(document));
        Assert.Contains("locked", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(entities, document.Entities.Count);
    }

    [Fact]
    public void AMirrorThatFailsAfterPastingLeavesNoErasedCopiesBehind()
    {
        // The axis angle passes every check, but twice it overflows, so the arc copy refuses its mirrored angles after
        // the copies were pasted. Only the paste's undo ran, which erases the copies; erased entities are saved.
        var document = CadDocument.Create("mirror");
        var line = document.AddLine(new(0, 0), new(10, 0));
        var arc = document.AddArc(new(5, 5), 2, 0.1, 1.0);
        var entities = document.Entities.Keys.ToHashSet();
        var command = new MirrorEntitiesCommand([line.Id, arc.Id], CadPointD.Origin, 1e308, keepSource: true);

        Assert.ThrowsAny<ArgumentException>(() => command.Execute(document));

        Assert.Equal(entities, document.Entities.Keys.ToHashSet());
        Assert.Empty(command.CreatedEntityIds);
        Assert.Equal(CadDocumentChangeSet.Empty, command.Undo(document));
    }

    [Fact]
    public void CopiesGoIntoTheGivenOwnerBlock()
    {
        var document = CadDocument.Create("mirror");
        var block = document.CreateBlockDefinition("Edited", CadPointD.Origin);
        var line = document.AddLine(new(1, 0), new(2, 0));
        document.MoveEntityToBlock(line.Id, block);
        var command = new MirrorEntitiesCommand([line.Id], CadPointD.Origin, Math.PI / 2, keepSource: true, ownerBlockId: block);

        command.Execute(document);

        var copy = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(block, copy.OwnerBlockId);
        Assert.Equal(2, document.GetBlock(block).EntityIds.Count);
    }

    [Fact]
    public void KeepingAnErasedSourceIsRefused()
    {
        var document = CadDocument.Create("mirror");
        var line = document.AddLine(new(1, 0), new(2, 0));
        line.Erase();

        Assert.Throws<InvalidOperationException>(() =>
            new MirrorEntitiesCommand([line.Id], CadPointD.Origin, 0, keepSource: true).Execute(document));
        Assert.Single(document.Entities);
    }
}
