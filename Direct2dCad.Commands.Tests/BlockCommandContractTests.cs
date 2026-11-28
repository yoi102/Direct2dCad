using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class BlockCommandContractTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateBlockRejectsBlankNamesAndEmptySelections(string name)
    {
        Assert.Throws<ArgumentException>(() =>
            new CreateBlockCommand([new EntityId(1)], name, CadPointD.Origin, BlockId.ModelSpace, LayerId.Default));
        Assert.Throws<ArgumentException>(() =>
            new CreateBlockCommand([], "Valve", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default));
    }

    [Fact]
    public void CreateBlockTrimsTheNameNamesTheReferenceAndReportsStructureChanges()
    {
        var document = CadDocument.Create("Block");
        var line = document.AddLine(new CadPointD(1, 1), new CadPointD(10, 5));
        var command = new CreateBlockCommand([line.Id], "  Valve  ", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default);

        var executed = command.Execute(document);

        var blockId = command.CreatedBlockId!.Value;
        Assert.Equal("Valve", document.GetBlock(blockId).Name);
        var reference = (CadBlockReference)document.GetEntity(command.CreatedReferenceId!.Value);
        Assert.Equal("Valve", reference.Name);
        Assert.True(CadRectD.FromLTRB(1, 1, 10, 5).NearEquals(reference.Bounds, 1e-9));
        Assert.True(executed.AffectsDocumentStructure);
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Metadata | CadEntityChangeKind.DrawOrder, Kind(executed, line.Id));
        Assert.Equal(CadEntityChangeKind.Created | CadEntityChangeKind.Geometry, Kind(executed, reference.Id));

        var undone = command.Undo(document);
        Assert.True(undone.AffectsDocumentStructure);
        Assert.Equal(CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility, Kind(undone, reference.Id));
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Metadata | CadEntityChangeKind.DrawOrder, Kind(undone, line.Id));

        var named = new CreateBlockCommand([line.Id], "Pump", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default, "Pump #1");
        named.Execute(document);
        Assert.Equal("Pump #1", document.GetEntity(named.CreatedReferenceId!.Value).Name);
    }

    [Fact]
    public void CreateBlockRejectsLockedEntitiesLockedLayersAndForeignOwnersWithoutCreatingABlock()
    {
        var document = CadDocument.Create("Block errors");
        var line = document.AddLine(new CadPointD(1, 1), new CadPointD(10, 5));
        var locked = document.AddLine(new CadPointD(1, 2), new CadPointD(10, 6));
        locked.SetLocked(true);
        var lockedLayer = document.CreateLayer("Locked", CadColor.Green, CadLineWeight.Default);
        document.GetLayer(lockedLayer).SetLocked(true);
        var other = document.CreateBlockDefinition("Other", CadPointD.Origin);
        var inOther = document.AddLine(new CadPointD(0, 0), new CadPointD(1, 0));
        document.MoveEntityToBlock(inOther.Id, other);
        var blocks = document.Blocks.Count;

        Assert.Throws<InvalidOperationException>(() =>
            new CreateBlockCommand([line.Id, locked.Id], "A", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default).Execute(document));
        Assert.Throws<InvalidOperationException>(() =>
            new CreateBlockCommand([line.Id], "B", CadPointD.Origin, BlockId.ModelSpace, lockedLayer).Execute(document));
        Assert.Throws<InvalidOperationException>(() =>
            new CreateBlockCommand([line.Id, inOther.Id], "C", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default).Execute(document));

        Assert.Equal(blocks, document.Blocks.Count);
        Assert.Equal(BlockId.ModelSpace, line.OwnerBlockId);
    }

    [Fact]
    public void CreateBlockUndoFailsWhileAnotherReferenceUsesTheBlock()
    {
        var document = CadDocument.Create("Referenced");
        var line = document.AddLine(new CadPointD(1, 1), new CadPointD(10, 5));
        var command = new CreateBlockCommand([line.Id], "Valve", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default);
        command.Execute(document);
        document.AddBlockReference(command.CreatedBlockId!.Value, new CadPointD(50, 50));

        Assert.Throws<InvalidOperationException>(() => command.Undo(document));

        Assert.False(document.GetEntity(command.CreatedReferenceId!.Value).IsErased);
        Assert.Equal(command.CreatedBlockId, line.OwnerBlockId);
    }

    [Fact]
    public void InsertBlockReferencePlacesAScaledReferenceAndUndoRedoReuseIt()
    {
        var document = CadDocument.Create("Insert");
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var child = document.AddLine(CadPointD.Origin, new CadPointD(4, 1));
        document.MoveEntityToBlock(child.Id, blockId);
        var command = new InsertBlockReferenceCommand(blockId, BlockId.ModelSpace, new CadPointD(10, 10), LayerId.Default, scaleX: 2, scaleY: 2, name: "Ref");

        Assert.False(command.Undo(document).DocumentChanged);
        var executed = command.Execute(document);

        var reference = (CadBlockReference)document.GetEntity(command.CreatedEntityId!.Value);
        Assert.Equal("Ref", reference.Name);
        Assert.True(CadRectD.FromLTRB(10, 10, 18, 12).NearEquals(reference.Bounds, 1e-9));
        Assert.Equal(CadEntityChangeKind.Created | CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, Kind(executed, reference.Id));

        Assert.Equal(CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility, Kind(command.Undo(document), reference.Id));
        Assert.True(reference.IsErased);
        command.Execute(document);
        Assert.Equal(reference.Id, command.CreatedEntityId);
        Assert.False(reference.IsErased);
    }

    [Fact]
    public void InsertBlockReferenceRejectsALockedLayer()
    {
        var document = CadDocument.Create("Insert locked");
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var layer = document.CreateLayer("Locked", CadColor.Green, CadLineWeight.Default);
        document.GetLayer(layer).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() =>
            new InsertBlockReferenceCommand(blockId, BlockId.ModelSpace, CadPointD.Origin, layer).Execute(document));

        Assert.Empty(document.Entities);
    }

    [Theory]
    [InlineData(double.NaN, 0, 0, 1, 1)]
    [InlineData(0, double.PositiveInfinity, 0, 1, 1)]
    [InlineData(0, 0, double.NaN, 1, 1)]
    [InlineData(0, 0, 0, 0, 1)]
    [InlineData(0, 0, 0, 1e-10, 1)]
    [InlineData(0, 0, 0, double.NaN, 1)]
    [InlineData(0, 0, 0, 1, 0)]
    [InlineData(0, 0, 0, 1, -1e-10)]
    [InlineData(0, 0, 0, 1, double.PositiveInfinity)]
    public void SetBlockReferenceTransformRejectsInvalidValuesWithoutChanges(double x, double y, double rotation, double scaleX, double scaleY)
    {
        var (document, reference) = CreateReference();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SetBlockReferenceTransformCommand(reference.Id, new CadPointD(x, y), rotation, scaleX, scaleY).Execute(document));

        Assert.Equal(new CadPointD(2, 3), reference.Position);
        Assert.Equal(1, reference.ScaleX);
        Assert.Equal(1, reference.ScaleY);
        Assert.Equal(0, reference.RotationRadians);
    }

    [Fact]
    public void SetBlockReferenceTransformKeepsTheOriginalAcrossRedoAndChecksAccess()
    {
        var (document, reference) = CreateReference();
        var command = new SetBlockReferenceTransformCommand(reference.Id, new CadPointD(20, 30), 0.5, -2, 3);

        command.Execute(document);
        command.Undo(document);
        command.Execute(document);
        Assert.Equal(new CadPointD(20, 30), reference.Position);
        command.Undo(document);

        Assert.Equal(new CadPointD(2, 3), reference.Position);
        Assert.Equal(0, reference.RotationRadians);
        Assert.Equal(1, reference.ScaleX);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        Assert.Throws<InvalidOperationException>(() => new SetBlockReferenceTransformCommand(line.Id, CadPointD.Origin, 0, 1, 1).Execute(document));
        reference.SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new SetBlockReferenceTransformCommand(reference.Id, CadPointD.Origin, 0, 1, 1).Execute(document));
        Assert.Equal(new CadPointD(2, 3), reference.Position);
    }

    [Fact]
    public void SetBlockReferenceDefinitionSwapsDefinitionsAndKeepsTheOriginalAcrossRedo()
    {
        var (document, reference) = CreateReference();
        var original = reference.DefinitionBlockId;
        var other = document.CreateBlockDefinition("Other", CadPointD.Origin);
        var child = document.AddLine(CadPointD.Origin, new CadPointD(1, 8));
        document.MoveEntityToBlock(child.Id, other);
        var command = new SetBlockReferenceDefinitionCommand(reference.Id, other);

        Assert.False(command.Undo(document).DocumentChanged);
        var executed = command.Execute(document);
        Assert.Equal(other, reference.DefinitionBlockId);
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Metadata, Kind(executed, reference.Id));
        command.Undo(document);
        command.Execute(document);
        command.Undo(document);
        Assert.Equal(original, reference.DefinitionBlockId);

        reference.SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new SetBlockReferenceDefinitionCommand(reference.Id, other).Execute(document));
        Assert.Equal(original, reference.DefinitionBlockId);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        Assert.Throws<InvalidOperationException>(() => new SetBlockReferenceDefinitionCommand(line.Id, other).Execute(document));
    }

    [Fact]
    public void BlockRenameAndBasePointKeepTheOriginalAcrossRedo()
    {
        var (document, reference) = CreateReference();
        var blockId = reference.DefinitionBlockId;
        var rename = new RenameBlockCommand(blockId, "Renamed");
        var basePoint = new SetBlockDefinitionBasePointCommand(blockId, new CadPointD(5, 5));

        Assert.False(rename.Undo(document).DocumentChanged);
        Assert.Equal(CadDocumentTableChangeKind.BlockMetadata, rename.Execute(document).TableChanges);
        rename.Undo(document);
        rename.Execute(document);
        rename.Undo(document);
        Assert.Equal("Symbol", document.GetBlock(blockId).Name);

        Assert.True(basePoint.Execute(document).AffectsDocumentStructure);
        Assert.Equal(new CadPointD(5, 5), document.GetBlock(blockId).BasePoint);
        basePoint.Undo(document);
        basePoint.Execute(document);
        basePoint.Undo(document);
        Assert.Equal(CadPointD.Origin, document.GetBlock(blockId).BasePoint);
    }

    [Fact]
    public void CreateEntitiesInOwnerClearsResolvedBlockReferenceFlagWhenAddingToBlockDefinition()
    {
        var (document, reference) = CreateReference();
        var blockId = reference.DefinitionBlockId;
        var inner = new AddLineCommand(new CadPointD(0, 0), new CadPointD(20, 0));
        var command = new CreateEntitiesInOwnerCommand(inner, blockId);

        var executed = command.Execute(document);
        Assert.False(executed.HasResolvedBlockReferenceChanges);

        var undone = command.Undo(document);
        Assert.False(undone.HasResolvedBlockReferenceChanges);
    }

    private static (CadDocument Document, CadBlockReference Reference) CreateReference()
    {
        var document = CadDocument.Create("Reference");
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var child = document.AddLine(CadPointD.Origin, new CadPointD(4, 1));
        document.MoveEntityToBlock(child.Id, blockId);
        return (document, document.AddBlockReference(blockId, new CadPointD(2, 3)));
    }

    private static CadEntityChangeKind Kind(CadDocumentChangeSet changes, EntityId id) =>
        Assert.Single(changes.EntityChanges, change => change.EntityId == id).Kind;
}
