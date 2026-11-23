using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class BlockAndLayoutHistoryTests
{
    [Fact]
    public void CreateBlockKeepsDrawOrderInsideTheBlockAndUndoRestoresItInTheOwner()
    {
        var document = CadDocument.Create("Order");
        var a = document.AddLine(CadPointD.Origin, new CadPointD(1, 0)).Id;
        var b = document.AddLine(CadPointD.Origin, new CadPointD(2, 0)).Id;
        var c = document.AddLine(CadPointD.Origin, new CadPointD(3, 0)).Id;
        var d = document.AddLine(CadPointD.Origin, new CadPointD(4, 0)).Id;
        // Selected top-most first, which is the opposite of the drawing order.
        var command = new CreateBlockCommand([d, b], "Part", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default);

        command.Execute(document);
        var blockId = Assert.IsType<BlockId>(command.CreatedBlockId);
        Assert.Equal([b, d], document.GetBlock(blockId).EntityIds);

        command.Undo(document);
        Assert.Equal([a, b, c, d], LiveEntities(document, BlockId.ModelSpace));

        command.Execute(document);
        Assert.Equal([b, d], document.GetBlock(blockId).EntityIds);
        Assert.Equal([a, c, command.CreatedReferenceId!.Value], LiveEntities(document, BlockId.ModelSpace));

        command.Undo(document);
        Assert.Equal([a, b, c, d], LiveEntities(document, BlockId.ModelSpace));
    }

    [Fact]
    public void UndoOfCreateBlockKeepsEntitiesThatLaterCommandsAddedToTheBlock()
    {
        var document = CadDocument.Create("Later entities");
        var seed = document.AddLine(CadPointD.Origin, new CadPointD(1, 0)).Id;
        var create = new CreateBlockCommand([seed], "Part", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default);
        create.Execute(document);
        var blockId = create.CreatedBlockId!.Value;
        // An entity drawn inside the block by a later command that has since been undone.
        var drawn = document.AddLine(CadPointD.Origin, new CadPointD(0, 1));
        document.MoveEntityToBlock(drawn.Id, blockId);
        drawn.Erase();

        create.Undo(document);
        Assert.False(document.Blocks.ContainsKey(blockId));

        create.Execute(document);
        Assert.Same(drawn, document.GetEntity(drawn.Id));
        Assert.Equal([seed, drawn.Id], document.GetBlock(blockId).EntityIds);
    }

    [Fact]
    public void UndoOfRemoveLayoutViewportPutsItBackInItsSlot()
    {
        var document = CadDocument.Create("Viewports");
        var layout = document.GetLayout(LayoutId.Default);
        var second = new AddLayoutViewportCommand(LayoutId.Default, CadRectD.FromXYWH(20, 20, 50, 40), CadPointD.Origin, 2);
        var third = new AddLayoutViewportCommand(LayoutId.Default, CadRectD.FromXYWH(80, 20, 50, 40), CadPointD.Origin, 4);
        second.Execute(document);
        third.Execute(document);
        var order = layout.Viewports.Select(viewport => viewport.Id).ToArray();
        Assert.Equal(3, order.Length);

        var remove = new RemoveLayoutViewportCommand(LayoutId.Default, order[1]);
        remove.Execute(document);
        Assert.Equal([order[0], order[2]], layout.Viewports.Select(viewport => viewport.Id));

        remove.Undo(document);
        Assert.Equal(order, layout.Viewports.Select(viewport => viewport.Id));
    }

    [Fact]
    public void UndoOfCreateLayoutRemovesItsPaperSpaceBlockAndRedoKeepsEntityIds()
    {
        var document = CadDocument.Create("Layouts");
        var blockCount = document.Blocks.Count;
        var create = new CreateLayoutCommand("Sheet B");
        create.Execute(document);
        var layoutId = create.CreatedLayoutId!.Value;
        var paperSpace = document.GetLayout(layoutId).PaperSpaceBlockId;
        // A title line drawn on the new sheet by a later command that has been undone.
        var title = document.AddLine(CadPointD.Origin, new CadPointD(100, 0));
        document.MoveEntityToBlock(title.Id, paperSpace);
        title.Erase();

        create.Undo(document);
        Assert.Equal(blockCount, document.Blocks.Count);
        Assert.False(document.Blocks.ContainsKey(paperSpace));
        Assert.False(document.Entities.ContainsKey(title.Id));

        create.Execute(document);
        Assert.Equal(paperSpace, document.GetLayout(layoutId).PaperSpaceBlockId);
        Assert.Same(title, document.GetEntity(title.Id));
        Assert.Equal([title.Id], document.GetBlock(paperSpace).EntityIds);
    }

    private static EntityId[] LiveEntities(CadDocument document, BlockId blockId) =>
        document.GetBlock(blockId).EntityIds.Where(id => !document.GetEntity(id).IsErased).ToArray();
}
