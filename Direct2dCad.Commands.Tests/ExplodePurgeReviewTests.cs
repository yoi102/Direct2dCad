using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class ExplodePurgeReviewTests
{
    [Theory]
    [InlineData(-1.0, 1.0)]
    [InlineData(1.0, -1.0)]
    public void ExplodeRefusesABlockMirroredOnOneAxisThatHoldsText(double scaleX, double scaleY)
    {
        // The block draws its label reversed; an exploded CadText cannot be reversed and came out upside down.
        var document = CadDocument.Create("mirror");
        var blockId = document.CreateBlockDefinition("Door", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(10, 0)).Id, blockId);
        document.MoveEntityToBlock(document.AddText("A1", new(1, 1), 2.5).Id, blockId);
        var reference = document.AddBlockReference(blockId, new(50, 0), scaleX: scaleX, scaleY: scaleY);
        var entityCount = document.Entities.Count;

        var error = Assert.Throws<NotSupportedException>(() => new ExplodeEntitiesCommand([reference.Id]).Execute(document));

        Assert.Contains("mirrored block 'Door'", error.Message);
        Assert.False(reference.IsErased);
        Assert.Equal(entityCount, document.Entities.Count);
    }

    [Fact]
    public void ExplodeRefusesAMirroredBlockWithAnImageButKeepsMirroredLines()
    {
        var document = CadDocument.Create("mirror");
        var imageBlock = document.CreateBlockDefinition("Logo", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddImage(CadRectD.FromXYWH(0, 0, 4, 2), 2, 2, 8, new byte[16]).Id, imageBlock);
        var imageReference = document.AddBlockReference(imageBlock, CadPointD.Origin, scaleX: -1);
        Assert.Throws<NotSupportedException>(() => new ExplodeEntitiesCommand([imageReference.Id]).Execute(document));

        // Curves have an exact mirrored form, so a mirrored block of lines still explodes.
        var lineBlock = document.CreateBlockDefinition("Swing", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(1, 0), new(10, 0)).Id, lineBlock);
        var lineReference = document.AddBlockReference(lineBlock, new(100, 0), scaleX: -1);
        var command = new ExplodeEntitiesCommand([lineReference.Id]);
        command.Execute(document);
        var line = Assert.IsType<CadLine>(document.GetEntity(Assert.Single(command.CreatedEntityIds)));
        Assert.True(line.Start.NearEquals(new(99, 0), 1e-9));
        Assert.True(line.End.NearEquals(new(90, 0), 1e-9));
    }

    [Fact]
    public void ExplodeOfABlockMirroredOnBothAxesTurnsTextHalfATurn()
    {
        // Mirroring both axes is a rotation, which text can represent exactly.
        var document = CadDocument.Create("mirror");
        var blockId = document.CreateBlockDefinition("Tag", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddText("A1", new(1, 1), 2.5).Id, blockId);
        var reference = document.AddBlockReference(blockId, new(50, 0), scaleX: -1, scaleY: -1);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var text = Assert.IsType<CadText>(document.GetEntity(Assert.Single(command.CreatedEntityIds)));
        Assert.True(text.Position.NearEquals(new(49, -1), 1e-9));
        Assert.Equal(Math.PI, Math.Abs(Math.IEEERemainder(text.RotationRadians, 2 * Math.PI)), 9);
    }

    [Fact]
    public void AFailedExplodeLeavesNoErasedCopiesInTheDocument()
    {
        // OLE objects cannot rotate, so exploding a rotated block that holds one fails after its children were
        // pasted. The rollback only erased the copies, and erased entities are still saved with the drawing.
        var document = CadDocument.Create("ole");
        var blockId = document.CreateBlockDefinition("Panel", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(10, 0)).Id, blockId);
        document.MoveEntityToBlock(document.AddOleObject(CadRectD.FromLTRB(1, 0, 3, 1), new byte[4096]).Id, blockId);
        var reference = document.AddBlockReference(blockId, new(20, 0), rotationRadians: Math.PI / 6);
        var before = document.Entities.Keys.ToHashSet();

        Assert.Throws<NotSupportedException>(() => new ExplodeEntitiesCommand([reference.Id]).Execute(document));

        Assert.False(reference.IsErased);
        Assert.Equal(before, document.Entities.Keys.ToHashSet());
    }

    [Fact]
    public void ExplodingManyBlockReferencesAllocatesInProportionToThem()
    {
        // The change sets were combined once per reference, each time copying every earlier change: 2,000
        // references allocated about 2.4 GB and 8,000 about 36 GB, in execute, undo and redo alike.
        var document = CadDocument.Create("many");
        var blockId = document.CreateBlockDefinition("Bolt", CadPointD.Origin);
        for (var i = 0; i < 6; i++)
            document.MoveEntityToBlock(document.AddLine(new(i, 0), new(i, 1)).Id, blockId);
        var references = Enumerable.Range(0, 2000)
            .Select(i => document.AddBlockReference(blockId, new(i * 10, 0), refreshBounds: false).Id).ToArray();
        document.RefreshBlockReferenceBounds();
        var command = new ExplodeEntitiesCommand(references);

        var before = GC.GetAllocatedBytesForCurrentThread();
        command.Execute(document);
        command.Undo(document);
        command.Execute(document);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(12_000, command.CreatedEntityIds.Count);
        Assert.True(allocated < 400L * 1024 * 1024, $"Explode, undo and redo allocated {allocated / (1024 * 1024)} MB.");
    }

    [Fact]
    public void UndoingAPurgeOfManyBlocksRefreshesBlockBoundsOnce()
    {
        // Each restored block walked every block reference in the document: 500 purged blocks next to 5,000
        // references allocated about 250 MB on undo.
        var document = CadDocument.Create("blocks");
        var used = document.CreateBlockDefinition("Used", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(1, 1)).Id, used);
        for (var i = 0; i < 5000; i++)
            document.AddBlockReference(used, new(i, 0), refreshBounds: false);
        for (var i = 0; i < 500; i++)
            document.MoveEntityToBlock(document.AddLine(new(0, 0), new(1, 1)).Id, document.CreateBlockDefinition($"Unused {i}", CadPointD.Origin));
        document.RefreshBlockReferenceBounds();
        var purge = new PurgeDocumentCommand();
        purge.Execute(document);
        Assert.Equal(500, purge.PurgedBlockCount);

        var before = GC.GetAllocatedBytesForCurrentThread();
        purge.Undo(document);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(501, document.Blocks.Values.Count(b => !b.IsSystem));
        Assert.True(allocated < 40L * 1024 * 1024, $"Undo allocated {allocated / (1024 * 1024)} MB.");
    }

    [Fact]
    public void PurgeKeepsTheBuiltInDefaultGraphicStyle()
    {
        // Delete Style refuses to remove it; PURGE removed it whenever nothing drew with it, and loading recreated
        // it, so every reopened drawing reported one purged style.
        var document = CadDocument.Create("purge");
        Assert.True(document.Styles.ContainsKey(StyleId.DefaultGraphic));

        var purge = new PurgeDocumentCommand();
        purge.Execute(document);

        Assert.True(document.Styles.ContainsKey(StyleId.DefaultGraphic));
        Assert.Equal(0, purge.PurgedStyleCount);
    }

    [Fact]
    public void PurgeKeepsProtectedStylesAndUndoRestoresTheRest()
    {
        var document = CadDocument.Create("purge");
        var drawingFill = document.CreateSolidFillStyle("Next circle fill", CadColor.Red);
        var unusedFill = document.CreateSolidFillStyle("Unused fill", CadColor.Blue);

        var purge = new PurgeDocumentCommand(protectedStyleIds: [drawingFill]);
        purge.Execute(document);

        Assert.True(document.Styles.ContainsKey(drawingFill));
        Assert.False(document.Styles.ContainsKey(unusedFill));
        Assert.Equal(1, purge.PurgedStyleCount);

        purge.Undo(document);
        Assert.True(document.Styles.ContainsKey(unusedFill));
    }
}
