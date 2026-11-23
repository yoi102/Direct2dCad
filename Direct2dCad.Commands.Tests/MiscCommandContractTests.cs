using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class MiscCommandContractTests
{
    [Fact]
    public void TransformConstructorsRejectInvalidArgumentsImmediately()
    {
        Assert.Throws<ArgumentException>(() => new RotateEntitiesCommand([], CadPointD.Origin, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RotateEntitiesCommand([new EntityId(1)], CadPointD.Origin, double.NaN));
        Assert.Throws<ArgumentException>(() => new ScaleEntitiesCommand([], CadPointD.Origin, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScaleEntitiesCommand([new EntityId(1)], CadPointD.Origin, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScaleEntitiesCommand([new EntityId(1)], CadPointD.Origin, double.PositiveInfinity));
        Assert.Throws<ArgumentException>(() => new MirrorEntitiesCommand([], CadPointD.Origin, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MirrorEntitiesCommand([new EntityId(1)], CadPointD.Origin, double.NaN));
    }

    [Fact]
    public void TransformsRejectLockedEntitiesWithoutChangingAnySelectedEntity()
    {
        var document = CadDocument.Create("Locked transforms");
        var free = document.AddLine(new CadPointD(1, 1), new CadPointD(4, 5));
        var locked = document.AddLine(new CadPointD(2, 2), new CadPointD(6, 2));
        locked.SetLocked(true);
        ICadCommand[] commands =
        [
            new RotateEntitiesCommand([free.Id, locked.Id], CadPointD.Origin, 1),
            new ScaleEntitiesCommand([free.Id, locked.Id], CadPointD.Origin, 2),
            new MirrorEntitiesCommand([free.Id, locked.Id], CadPointD.Origin, 0.3),
            new MoveEntitiesCommand([free.Id, locked.Id], new CadVectorD(1, 1))
        ];

        foreach (var command in commands)
            Assert.Throws<InvalidOperationException>(() => command.Execute(document));

        Assert.Equal(new CadPointD(1, 1), free.Start);
        Assert.Equal(new CadPointD(2, 2), locked.Start);
    }

    [Fact]
    public void TransformChangeSetsReportTheChangedGeometryOfEveryEntity()
    {
        var document = CadDocument.Create("Changes");
        var a = document.AddLine(new CadPointD(1, 1), new CadPointD(4, 5));
        var b = document.AddCircle(new CadPointD(3, 3), 1);
        (ICadCommand Command, CadEntityChangeKind Kind)[] commands =
        [
            (new RotateEntitiesCommand([a.Id, b.Id], CadPointD.Origin, 1), CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation),
            (new ScaleEntitiesCommand([a.Id, b.Id], CadPointD.Origin, 2), CadEntityChangeKind.Geometry),
            (new MirrorEntitiesCommand([a.Id, b.Id], CadPointD.Origin, 0.3), CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation)
        ];

        foreach (var (command, kind) in commands)
        {
            foreach (var changes in new[] { command.Execute(document), command.Undo(document) })
            {
                Assert.Equal(new[] { a.Id, b.Id }.Order(), changes.EntityChanges.Select(change => change.EntityId).Order());
                Assert.All(changes.EntityChanges, change =>
                    Assert.Equal(kind, change.Kind));
            }
        }
    }

    [Fact]
    public void ScaleRedoAppliesTheSamePlannedGeometry()
    {
        var document = CadDocument.Create("Scale redo");
        var line = document.AddLine(new CadPointD(1, 1), new CadPointD(4, 5));
        var command = new ScaleEntitiesCommand([line.Id], new CadPointD(1, 1), 3);

        command.Execute(document);
        command.Undo(document);
        command.Execute(document);

        Assert.Equal(new CadPointD(1, 1), line.Start);
        Assert.Equal(new CadPointD(10, 13), line.End);
    }

    [Fact]
    public void DuplicateCopiesIntoTheSourceLayerOnlyWhenItAcceptsNewEntities()
    {
        var document = CadDocument.Create("Duplicate");
        var layer = document.CreateLayer("Locked", CadColor.Green, CadLineWeight.Default);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(5, 0), layer);
        var command = new DuplicateEntitiesCommand([line.Id], new CadVectorD(0, 3));
        Assert.Empty(command.CreatedEntityIds);
        document.GetLayer(layer).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => command.Execute(document));
        Assert.Single(document.Entities);

        document.GetLayer(layer).SetLocked(false);
        command.Execute(document);
        var copy = (CadLine)document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(layer, copy.LayerId);
        Assert.Equal(BlockId.ModelSpace, copy.OwnerBlockId);
        Assert.Equal(new CadPointD(0, 3), copy.Start);
    }

    [Fact]
    public void DuplicateSkipsErasedOrMissingSourcesInTheLayerCheck()
    {
        var document = CadDocument.Create("Duplicate erased");
        var layer = document.CreateLayer("Locked", CadColor.Green, CadLineWeight.Default);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(5, 0));
        var erased = document.AddLine(new CadPointD(0, 1), new CadPointD(5, 1), layer);
        erased.Erase();
        document.GetLayer(layer).SetLocked(true);
        var command = new DuplicateEntitiesCommand([line.Id, erased.Id, new EntityId(99999)], new CadVectorD(0, 3));

        command.Execute(document);

        var copy = (CadLine)document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(new CadPointD(0, 3), copy.Start);
    }

    [Fact]
    public void AddDimensionChecksTheLayerReportsChangesAndRedoRefreshesTheAssociation()
    {
        var document = CadDocument.Create("Dimension");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(100, 0));
        var definition = Definition(line);
        var locked = document.CreateLayer("Locked", CadColor.Green, CadLineWeight.Default);
        document.GetLayer(locked).SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new AddDimensionCommand(definition, locked).Execute(document));
        document.GetLayer(LayerId.Default).SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new AddDimensionCommand(definition).Execute(document));
        document.GetLayer(LayerId.Default).SetLocked(false);
        var command = new AddDimensionCommand(definition);
        Assert.False(command.Undo(document).DocumentChanged);

        var executed = command.Execute(document);
        var dimension = (CadDimension)document.GetEntity(command.CreatedEntityId!.Value);
        Assert.Equal(CadEntityChangeKind.Created | CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, Assert.Single(executed.EntityChanges).Kind);
        Assert.Equal(100, dimension.Measurement, 9);

        Assert.Equal(CadEntityChangeKind.Deleted, Assert.Single(command.Undo(document).EntityChanges).Kind);
        Assert.True(dimension.IsErased);
        line.SetGeometry(CadPointD.Origin, new CadPointD(60, 0));

        command.Execute(document);
        Assert.Same(dimension, document.GetEntity(command.CreatedEntityId!.Value));
        Assert.False(dimension.IsErased);
        Assert.Equal(60, dimension.Measurement, 9);
    }

    [Fact]
    public void SetDimensionReplacesTheDefinitionUndoRestoresItAndLockedDimensionsAreRejected()
    {
        var document = CadDocument.Create("Set dimension");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(100, 0));
        var dimension = document.AddDimension(Definition(line));
        var moved = dimension.Definition with { Placement = new CadPointD(50, 30) };
        var command = new SetDimensionCommand(dimension.Id, moved);

        Assert.False(command.Undo(document).DocumentChanged);
        var executed = command.Execute(document);
        Assert.Equal(new CadPointD(50, 30), dimension.Definition.Placement);
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, Assert.Single(executed.EntityChanges).Kind);
        var undone = command.Undo(document);
        Assert.Equal(new CadPointD(50, 10), dimension.Definition.Placement);
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, Assert.Single(undone.EntityChanges).Kind);

        dimension.SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new SetDimensionCommand(dimension.Id, moved).Execute(document));
        Assert.Equal(new CadPointD(50, 10), dimension.Definition.Placement);
    }

    [Fact]
    public void AddCompositePathAppliesDisplayProperties()
    {
        var document = CadDocument.Create("Composite");
        var command = new AddCompositePathCommand(
            new CadPointD(0, 0), [new CadCompositeLineSegment(new CadPointD(5, 0))],
            name: "Path", lineWeight: new CadLineWeight(0.4), zIndex: 3, isVisible: false);

        command.Execute(document);

        var path = (CadCompositePath)document.GetEntity(command.CreatedEntityId!.Value);
        Assert.Equal("Path", path.Name);
        Assert.Equal(new CadLineWeight(0.4), path.LineWeight);
        Assert.Equal(3, path.ZIndex);
        Assert.False(path.IsVisible);
        Assert.Throws<ArgumentException>(() => new AddCompositePathCommand(CadPointD.Origin, []));
    }

    [Fact]
    public void SetCompositePathGeometryRejectsALockedPath()
    {
        var document = CadDocument.Create("Composite lock");
        var path = document.AddCompositePath(CadPointD.Origin, [new CadCompositeLineSegment(new CadPointD(5, 0))]);
        path.SetLocked(true);

        Assert.Throws<InvalidOperationException>(() =>
            new SetCompositePathGeometryCommand(path.Id, CadPointD.Origin, [new CadCompositeLineSegment(new CadPointD(9, 9))], false).Execute(document));

        Assert.Equal(new CadPointD(5, 0), ((CadCompositeLineSegment)path.Segments[0]).End);
    }

    [Fact]
    public void SetTextInvertedMarginFactorValidatesSetsAndUndoes()
    {
        var document = CadDocument.Create("Margin");
        var text = document.AddText("A", CadPointD.Origin, 2);
        var shape = document.AddShapeText("B", new CadPointD(5, 0), 2);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        var before = (text.InvertedMarginFactor, shape.InvertedMarginFactor);
        var command = new SetTextInvertedMarginFactorCommand([text.Id, shape.Id], 0.4);

        var executed = command.Execute(document);
        Assert.Equal(0.4, text.InvertedMarginFactor);
        Assert.Equal(0.4, shape.InvertedMarginFactor);
        Assert.All(executed.EntityChanges, change => Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, change.Kind));
        var undone = command.Undo(document);
        Assert.Equal(before, (text.InvertedMarginFactor, shape.InvertedMarginFactor));
        Assert.All(undone.EntityChanges, change => Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, change.Kind));

        _ = new SetTextInvertedMarginFactorCommand(text.Id, 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetTextInvertedMarginFactorCommand(text.Id, -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetTextInvertedMarginFactorCommand(text.Id, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetTextInvertedMarginFactorCommand(text.Id, double.PositiveInfinity));
        Assert.Throws<ArgumentException>(() => new SetTextInvertedMarginFactorCommand([], 0.1));
        Assert.Throws<NotSupportedException>(() => new SetTextInvertedMarginFactorCommand([text.Id, line.Id], 0.7).Execute(document));
        Assert.Equal(before.Item1, text.InvertedMarginFactor);
        text.SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new SetTextInvertedMarginFactorCommand(text.Id, 0.7).Execute(document));
        Assert.Equal(before.Item1, text.InvertedMarginFactor);
    }

    private static CadDimensionDefinition Definition(CadLine line) => new(
        CadDimensionKind.Aligned,
        [
            new(line.Start, new(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineStart)),
            new(line.End, new(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineEnd))
        ],
        new CadPointD(50, 10),
        new());
}
