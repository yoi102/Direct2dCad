using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class ExactTransformUndoTests
{
    [Fact]
    public void MoveUndoIsBitExact()
    {
        var document = CadDocument.Create("Move");
        var line = document.AddLine(new CadPointD(0.1, 0.1), new CadPointD(1.3, 0.7));
        var command = new MoveEntitiesCommand([line.Id], new CadVectorD(0.2, 0.2));

        // (0.1 + 0.2) - 0.2 is 0.10000000000000003 in floating point.
        AssertCyclesRestoreExactly(document, command, line);
    }

    [Fact]
    public void RotateUndoDoesNotDriftOverManyCycles()
    {
        var document = CadDocument.Create("Rotate");
        var line = document.AddLine(new CadPointD(0.1, 0.7), new CadPointD(13.3, -2.9));
        var command = new RotateEntitiesCommand([line.Id], new CadPointD(0.3, 0.1), 0.7);

        AssertCyclesRestoreExactly(document, command, line);
    }

    [Fact]
    public void MirrorUndoIsBitExact()
    {
        var document = CadDocument.Create("Mirror");
        var line = document.AddLine(new CadPointD(0.1, 0.7), new CadPointD(13.3, -2.9));
        var command = new MirrorEntitiesCommand([line.Id], new CadPointD(0.3, 0.1), 0.3);

        AssertCyclesRestoreExactly(document, command, line);
    }

    [Fact]
    public void RotateRedoRepeatsTheFirstResultExactly()
    {
        var document = CadDocument.Create("Redo");
        var line = document.AddLine(new CadPointD(0.1, 0.7), new CadPointD(13.3, -2.9));
        var command = new RotateEntitiesCommand([line.Id], new CadPointD(0.3, 0.1), 0.7);
        command.Execute(document);
        var (start, end) = (line.Start, line.End);

        for (var cycle = 0; cycle < 20; cycle++)
        {
            command.Undo(document);
            command.Execute(document);
        }

        Assert.Equal(start, line.Start);
        Assert.Equal(end, line.End);
    }

    [Fact]
    public void SavedGeometryDoesNotKeepImagePixels()
    {
        var document = CadDocument.Create("Image");
        const int size = 512;
        var image = document.AddImage(CadRectD.FromXYWH(0, 0, 100, 100), size, size, size * 4, new byte[size * size * 4]);
        var command = new MoveEntitiesCommand([image.Id], new CadVectorD(5, 5));

        command.Execute(document);

        Assert.True(CadCommandPayloadEstimate.Estimate(command) < 64 * 1024);
        command.Undo(document);
        Assert.Equal(CadRectD.FromXYWH(0, 0, 100, 100), image.FrameBounds);
        Assert.Equal(size * size * 4, image.CopyPixels().Length);
    }

    private static void AssertCyclesRestoreExactly(CadDocument document, ICadCommand command, CadLine line)
    {
        var (start, end) = (line.Start, line.End);
        for (var cycle = 0; cycle < 20; cycle++)
        {
            command.Execute(document);
            command.Undo(document);
            Assert.Equal(start, line.Start);
            Assert.Equal(end, line.End);
        }
    }
}
