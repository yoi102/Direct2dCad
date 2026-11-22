using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class ParallelWorkerResourceTrimTests
{
    [Theory]
    [InlineData(CadParallelRenderingMode.SharedDeviceContexts)]
    [InlineData(CadParallelRenderingMode.MultipleDevices)]
    public void WorkersReleaseResourcesForPartsOfTheDrawingTheyNoLongerDraw(CadParallelRenderingMode mode)
    {
        // Each worker keeps the resources of the entities it draws. Without trimming, moving around a large
        // drawing slowly gives every worker its own copy of the whole document's geometry.
        var document = CadDocument.Create("Parallel trim");
        foreach (var originX in new[] { 0.0, 100_000.0 })
            for (var i = 0; i < 1_000; i++)
                document.AddLine(new(originX + i % 40 * 2, i / 40 * 2), new(originX + i % 40 * 2 + 1.2, i / 40 * 2 + .7));
        var viewport = new CadViewport();
        viewport.SetSize(200, 200);
        void Look(double originX) => viewport.SetView(2, new(100 - (originX + 40) * 2, 100 + 25 * 2));
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(200, 200);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
            IsParallelRenderingEnabled = true, ParallelRenderingMode = mode,
            ParallelRenderingWorkerCount = 2, ParallelRenderingEntityThreshold = 2
        });

        Look(0);
        host.Render(CadRenderInvalidation.Full);
        var firstArea = host.ParallelPreparedResourceCount;
        Assert.True(firstArea >= 1_000, "The workers did not draw the first area.");

        Look(100_000);
        for (var frame = 0; frame < 70; frame++)
            host.Render(CadRenderInvalidation.Full);
        Assert.True(host.ParallelPreparedResourceCount < firstArea * 3 / 2,
            $"Workers still hold {host.ParallelPreparedResourceCount} entity resources after leaving an area of {firstArea}.");
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => 200;
        public int SurfaceHeight => 200;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
