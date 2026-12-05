using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor.Commands;
using Direct2dCad.Rendering;

namespace Direct2dCad.Editor.Tests;

public sealed class Pass2ViewportOverflowTests
{
    [Fact]
    public void CadViewport_RejectsOverflowingOffsetAtomicallyWithoutPoisoningState()
    {
        var viewport = new CadViewport();
        viewport.SetSize(800, 600);
        viewport.SetView(2.0, new CadPointD(100, 200));

        var previousZoom = viewport.Zoom;
        var previousOffset = viewport.Offset;
        var previousBounds = viewport.VisibleWorldBounds;

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            viewport.SetView(1e-6, new CadPointD(1e305, 0)));
        Assert.Equal(previousZoom, viewport.Zoom);
        Assert.Equal(previousOffset, viewport.Offset);
        Assert.Equal(previousBounds, viewport.VisibleWorldBounds);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            viewport.PanScreen(new CadVectorD(double.PositiveInfinity, 0)));
        Assert.Equal(previousOffset, viewport.Offset);
        Assert.True(double.IsFinite(viewport.VisibleWorldBounds.MinX) && double.IsFinite(viewport.VisibleWorldBounds.MaxX));
    }

    [Fact]
    public void FitViewportBoundsCommand_HandlesHugeSymmetricCoordinatesWithoutNaN()
    {
        var document = CadDocument.Create("HugeBounds");
        var editor = new CadEditor(document);
        editor.Viewport.SetSize(800, 600);

        var hugeBounds = CadRectD.FromLTRB(-1e290, -1e290, 1e290, 1e290);
        editor.Execute(new FitViewportBoundsCommand(hugeBounds));

        Assert.True(double.IsFinite(editor.Viewport.Zoom));
        Assert.True(double.IsFinite(editor.Viewport.Offset.X));
        Assert.True(double.IsFinite(editor.Viewport.Offset.Y));
        Assert.True(double.IsFinite(editor.Viewport.VisibleWorldBounds.MinX));
        Assert.True(double.IsFinite(editor.Viewport.VisibleWorldBounds.MaxX));
    }
}
