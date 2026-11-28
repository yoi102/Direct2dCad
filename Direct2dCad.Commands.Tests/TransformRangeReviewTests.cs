using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>The transform commands check the finite range themselves, before they change anything.</summary>
public sealed class TransformRangeReviewTests
{
    private const double Limit = CadTransformFiniteGuard.CoordinateLimit;

    [Fact]
    public void CommandsRefuseOutOfRangeResultsBeforeChangingAnything()
    {
        var document = CadDocument.Create("Range");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 10));
        var circle = document.AddCircle(new CadPointD(20, 0), 5);
        var entityCount = document.Entities.Count;
        ICadCommand[] commands =
        [
            new MoveEntitiesCommand([line.Id, circle.Id], new CadVectorD(2 * Limit, 0)),
            new MoveEntitiesCommand([line.Id, circle.Id], new CadVectorD(0, 1e300)),
            new ScaleEntitiesCommand([line.Id, circle.Id], CadPointD.Origin, 5e306),
            new RotateEntitiesCommand([line.Id, circle.Id], new CadPointD(0.6 * Limit, 0), Math.PI),
            new MirrorEntitiesCommand([line.Id, circle.Id], new CadPointD(0.6 * Limit, 0), Math.PI / 2),
            new DuplicateEntitiesCommand([line.Id, circle.Id], new CadVectorD(2 * Limit, 0)),
            new ArrayEntitiesCommand([line.Id, circle.Id], 1, 3, Limit, 1),
            new ArrayEntitiesCommand([line.Id, circle.Id], new CadPointD(0.6 * Limit, 0), 4, Math.PI * 2, rotateCopies: false)
        ];

        foreach (var command in commands)
        {
            var error = Assert.Throws<CadTransformRangeException>(() => command.Execute(document));
            Assert.StartsWith($"{command.Name} would move entity {line.Id.Value} beyond the finite coordinate range", error.Message);
            Assert.Equal(line.Id, error.EntityId);
            Assert.Equal((new CadPointD(0, 0), new CadPointD(10, 10)), (line.Start, line.End));
            Assert.Equal((new CadPointD(20, 0), 5.0), (circle.Center, circle.Radius));
            Assert.Equal(entityCount, document.Entities.Count);
        }
    }

    [Fact]
    public void CommandsRefuseRotatedFrameCollapseAndEmptyBoundsSizeUnderflow()
    {
        var document = CadDocument.Create("FrameAndSizes");
        var rotated = document.AddRectangle(CadRectD.FromXYWH(0, 0, 10, 1e290));
        rotated.SetRotation(Math.PI / 2);
        var emptyBlock = document.CreateBlockDefinition("Empty", CadPointD.Origin);
        var blockRef = document.AddBlockReference(emptyBlock, CadPointD.Origin, scaleX: 0.5, scaleY: 0.5);
        var emptyText = document.AddText(string.Empty, CadPointD.Origin, 0.5);

        Assert.Throws<CadTransformRangeException>(() =>
            new MoveEntitiesCommand([rotated.Id], new CadVectorD(1e300, 0)).Execute(document));
        Assert.Throws<CadTransformRangeException>(() =>
            new ScaleEntitiesCommand([blockRef.Id], CadPointD.Origin, double.Epsilon).Execute(document));
        Assert.Throws<CadTransformRangeException>(() =>
            new ScaleEntitiesCommand([blockRef.Id], CadPointD.Origin, 1e308).Execute(document));
        Assert.Throws<CadTransformRangeException>(() =>
            new ScaleEntitiesCommand([emptyText.Id], CadPointD.Origin, double.Epsilon).Execute(document));
    }

    [Fact]
    public void CreateEntitiesInOwnerCommand_PreservesNestedBlockChildrenAndPurgesOnFailure()
    {
        var document = CadDocument.Create("Owner");
        var target = document.CreateBlockDefinition("Target", CadPointD.Origin);
        var nested = document.CreateBlockDefinition("Nested", CadPointD.Origin);
        var nestedChild = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        document.MoveEntityToBlock(nestedChild.Id, nested);

        // A command that creates both a child in a new block and a top-level entity in model space:
        var create = new CreateEntitiesInOwnerCommand(new MixedOwnerCreateCommand(nested), target);
        create.Execute(document);
        Assert.Equal(target, document.GetEntity(create.Name == "Mixed" ? document.GetBlock(target).EntityIds.Single() : default).OwnerBlockId);
        Assert.Equal(nested, document.GetEntity(nestedChild.Id).OwnerBlockId);
        Assert.Equal(2, document.GetBlock(nested).EntityIds.Count);

        // Moving a self-referencing block reference into target fails atomically and purges tombstones.
        var beforeCount = document.Entities.Count;
        var cycle = new CreateEntitiesInOwnerCommand(new CyclicBlockRefCreateCommand(target), target);
        Assert.Throws<InvalidOperationException>(() => cycle.Execute(document));
        Assert.Equal(beforeCount, document.Entities.Count);
        Assert.DoesNotContain(document.Entities.Values, e => e.IsErased);
    }

    private sealed class MixedOwnerCreateCommand(BlockId nestedBlockId) : ICadCommand
    {
        private readonly List<EntityId> _created = [];
        public string Name => "Mixed";
        public CadDocumentChangeSet Execute(CadDocument document)
        {
            var top = document.AddLine(CadPointD.Origin, new CadPointD(1, 0));
            var child = document.AddCircle(CadPointD.Origin, 2);
            document.MoveEntityToBlock(child.Id, nestedBlockId);
            _created.AddRange([top.Id, child.Id]);
            return new CadDocumentChangeSet(
            [
                new CadEntityChange(top.Id, CadEntityChangeKind.Created),
                new CadEntityChange(child.Id, CadEntityChangeKind.Created)
            ]);
        }
        public CadDocumentChangeSet Undo(CadDocument document)
        {
            var changes = new List<CadEntityChange>();
            foreach (var id in _created)
            {
                document.GetEntity(id).Erase();
                changes.Add(new CadEntityChange(id, CadEntityChangeKind.Deleted));
            }
            return new CadDocumentChangeSet(changes);
        }
    }

    private sealed class CyclicBlockRefCreateCommand(BlockId targetBlockId) : ICadCommand
    {
        private readonly List<EntityId> _created = [];
        public string Name => "Cycle";
        public CadDocumentChangeSet Execute(CadDocument document)
        {
            var valid = document.AddLine(CadPointD.Origin, new CadPointD(2, 0));
            var bad = document.AddBlockReference(targetBlockId, CadPointD.Origin);
            _created.AddRange([valid.Id, bad.Id]);
            return new CadDocumentChangeSet(
            [
                new CadEntityChange(valid.Id, CadEntityChangeKind.Created),
                new CadEntityChange(bad.Id, CadEntityChangeKind.Created)
            ]);
        }
        public CadDocumentChangeSet Undo(CadDocument document)
        {
            var changes = new List<CadEntityChange>();
            foreach (var id in _created)
            {
                document.GetEntity(id).Erase();
                changes.Add(new CadEntityChange(id, CadEntityChangeKind.Deleted));
            }
            return new CadDocumentChangeSet(changes);
        }
    }
}
