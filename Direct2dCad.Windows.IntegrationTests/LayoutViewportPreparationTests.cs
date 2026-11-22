using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class LayoutViewportPreparationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayoutsWithViewportsAtDifferentScalesFinishPreparing(bool withBlocks)
    {
        // The block cache planned for one view scale at a time, so each viewport's preparation replaced the
        // other's and the host prepared and refreshed for as long as the layout was shown, even without blocks.
        var document = CadDocument.Create("Two scales");
        var layoutId = document.CreateLayout("paper", 120, 100, createDefaultViewport: false);
        document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(5, 5, 50, 50), CadPointD.Origin, 1);
        document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(60, 5, 55, 55), CadPointD.Origin, 8);
        document.AddLine(new CadPointD(-3, -3), new CadPointD(3, 3));
        if (withBlocks)
        {
            var blockId = document.CreateBlockDefinition("Mark", CadPointD.Origin);
            var circle = document.AddCircle(CadPointD.Origin, 1);
            document.MoveEntityToBlock(circle.Id, blockId);
            for (var index = 0; index < 20; index++)
                document.AddBlockReference(blockId, new CadPointD(index % 5 - 2, index / 5 - 2));
        }
        var viewport = new CadViewport();
        viewport.SetSize(240, 200);
        viewport.SetView(2, new CadPointD(0, 200));
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(240, 200);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            ActiveLayoutId = layoutId,
            ActiveOwnerBlockId = document.GetLayout(layoutId).PaperSpaceBlockId,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false
        });
        host.Render(CadRenderInvalidation.Full);

        var steps = 0;
        while (steps < 200 && host.PrepareRenderCacheStep())
            steps++;

        Assert.True(steps < 200, "layout preparation never finished");
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth { get; private set; } = 240;
        public int SurfaceHeight { get; private set; } = 200;
        public void SetSize(int width, int height) => (SurfaceWidth, SurfaceHeight) = (width, height);
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
