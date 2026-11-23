using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Editor.Tests.UndoInvariants;

/// <summary>Editor and document defects found by the undo/redo invariant tests.</summary>
public sealed class UndoInvariantRegressionTests
{
    // Undoing a creation only erases the entity so redo can bring back its id. A failed tool
    // operation is rolled back and never redone, so its new entities stayed in the document,
    // and in every saved file, as orphans.
    [Fact]
    public void FailedAtomicBatchLeavesNoCreatedEntityBehind()
    {
        var document = CadDocument.Create("Atomic");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 0));
        var editor = new CadEditor(document);
        var batch = Guid.NewGuid();

        Assert.Throws<InvalidOperationException>(() => editor.DocumentCommands.ExecuteAtomicBatch<bool>(batch, () =>
        {
            editor.ExecuteInBatch(new MoveEntitiesCommand([line.Id], new CadVectorD(1, 1)), batch);
            editor.ExecuteCreationInBatch(new AddCircleCommand(CadPointD.Origin, 2), batch);
            throw new InvalidOperationException("Tool failed.");
        }));

        Assert.Equal([line.Id], document.Entities.Keys);
        Assert.Equal([line.Id], document.GetBlock(BlockId.ModelSpace).EntityIds);
        Assert.False(editor.DocumentCommands.CanUndo);
    }

    [Fact]
    public void FailedCommandRangeLeavesNoCreatedEntityBehind()
    {
        var document = CadDocument.Create("Range");
        var editor = new CadEditor(document);

        Assert.ThrowsAny<Exception>(() => editor.ExecuteRange(
        [
            new AddLineCommand(CadPointD.Origin, new CadPointD(1, 0)),
            new SetCircleGeometryCommand(new EntityId(12345), CadPointD.Origin, 1),
        ]));

        Assert.Empty(document.Entities);
        Assert.Empty(document.GetBlock(BlockId.ModelSpace).EntityIds);
    }

    // A block created while editing another block leaves an erased reference to it inside
    // the outer block. Undo detaches both blocks; redoing the outer block then failed
    // because that tombstone pointed at the still-detached inner block.
    [Fact]
    public void RedoRestoresABlockCreatedInsideAnotherBlock()
    {
        var document = CadDocument.Create("Nested");
        var a = document.AddLine(CadPointD.Origin, new CadPointD(1, 0));
        var b = document.AddCircle(CadPointD.Origin, 1);
        var editor = new CadEditor(document);
        var outer = editor.CreateBlock([a.Id, b.Id], "Outer", CadPointD.Origin, LayerId.Default);
        editor.ActiveOwnerBlockId = outer.CreatedBlockId!.Value;
        var inner = editor.CreateBlock([a.Id], "Inner", CadPointD.Origin, LayerId.Default);
        editor.ActiveOwnerBlockId = BlockId.ModelSpace;

        editor.Undo();
        editor.Undo();
        editor.Redo();
        editor.Redo();

        Assert.Equal(outer.CreatedBlockId, document.GetEntity(b.Id).OwnerBlockId);
        Assert.Equal(inner.CreatedBlockId, document.GetEntity(a.Id).OwnerBlockId);
        Assert.False(document.GetEntity(inner.CreatedReferenceId!.Value).IsErased);
        Assert.False(editor.DocumentCommands.CanRedo);
    }
}
