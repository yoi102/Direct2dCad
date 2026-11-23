using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Editor.Tests;

public sealed class CreateBlockRedoTests
{
    [Fact]
    public void RedoAfterCreateBlockRestoresTheSameIdsForEverythingAddedInsideTheBlock()
    {
        var document = CadDocument.Create("Block history");
        var editor = new CadEditor(document);
        var seed = editor.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var blockId = editor.CreateBlock([seed], "Part", CadPointD.Origin, LayerId.Default).CreatedBlockId!.Value;
        editor.ActiveOwnerBlockId = blockId;
        var line = editor.AddLine(new CadPointD(0, 5), new CadPointD(10, 5));
        var circle = editor.AddCircle(new CadPointD(5, 5), 2);
        var text = editor.AddText("Tag", new CadPointD(0, 8), 2);
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(document, [seed]));
        var pasted = editor.PasteEntities(snapshot, new CadVectorD(0, 20));
        editor.MoveEntities([line], new CadVectorD(1, 1));
        var expectedOrder = new[] { seed, line, circle, text }.Concat(pasted).ToArray();
        const int commands = 6;

        for (var i = 0; i < commands; i++)
            editor.Undo();
        Assert.False(document.Blocks.ContainsKey(blockId));
        for (var i = 0; i < commands; i++)
            editor.Redo();

        Assert.False(editor.DocumentCommands.CanRedo);
        Assert.Equal(expectedOrder, document.GetBlock(blockId).EntityIds);
        Assert.All(expectedOrder, id => Assert.False(document.GetEntity(id).IsErased));
        var moved = Assert.IsType<CadLine>(document.GetEntity(line));
        Assert.Equal(new CadPointD(1, 6), moved.Start);
        Assert.Equal(new CadPointD(11, 6), moved.End);
    }
}
