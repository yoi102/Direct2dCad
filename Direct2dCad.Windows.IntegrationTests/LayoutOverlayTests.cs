using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class LayoutOverlayTests
{
    private const int Width = 240;
    private const int Height = 200;

    // Paper (x, y) is at screen (2x, 200 - 2y). The viewport covers paper (5..65, 5..25), screen (10..130,
    // 150..190), and is turned a quarter: model (0, -27) shows at paper (62, 15), screen (124, 170).
    private static (CadDocument Document, LayoutId Layout, LayoutViewportId Viewport) RotatedLayout()
    {
        var document = CadDocument.Create("Rotated viewport");
        var layoutId = document.CreateLayout("paper", 120, 100, createDefaultViewport: false);
        var viewportId = document.AddLayoutViewport(
            layoutId, CadRectD.FromXYWH(5, 5, 60, 20), CadPointD.Origin, 1, Math.PI / 2);
        return (document, layoutId, viewportId);
    }

    [Fact]
    public void GripsNearTheEdgeOfARotatedViewportAreDrawn()
    {
        // The model viewport behind a layout viewport is not rotated; grips were culled by where it puts them.
        var (document, layoutId, viewportId) = RotatedLayout();
        using var host = Host(document, layoutId, viewportId);
        var handles = new CadHandleScene();
        handles.Replace([new CadGripHandle(default, new CadPointD(0, -27), CadHandleType.Vertex,
            new CadHandleStyle(CadColor.Red, CadColor.Red, Size: 8))]);
        host.SetHandleScene(handles);

        host.Render(CadRenderInvalidation.Full);

        Assert.True(CountRed(host.CaptureBackBufferPixels(), 114, 160, 134, 180) > 20, "the grip was not drawn");
    }

    [Fact]
    public void AnInfiniteCrossSpansARotatedViewport()
    {
        var (document, layoutId, viewportId) = RotatedLayout();
        using var host = Host(document, layoutId, viewportId);
        var preview = new CadTransientScene();
        preview.Replace([new CadTransientInfiniteCross(CadPointD.Origin, new CadTransientStyle(CadColor.Red, 1))]);
        host.SetTransientScene(preview);

        host.Render(CadRenderInvalidation.Full);

        // The model's vertical line shows across the viewport at screen y = 170, from x = 10 to 130.
        var pixels = host.CaptureBackBufferPixels();
        var covered = 0;
        for (var x = 12; x < 128; x++)
        {
            if (CountRed(pixels, x, 167, x + 1, 174) > 0)
                covered++;
        }
        Assert.True(covered >= 112, $"the cross covers {covered} of 116 columns");
    }

    [Fact]
    public void CompositePathPreviewsAreDrawnInALayoutWithoutAnActiveViewport()
    {
        // Preparation, which made the preview's path geometry, only reaches the active layout viewport.
        var (document, layoutId, _) = RotatedLayout();
        using var host = Host(document, layoutId, activeViewport: null);
        var preview = new CadTransientScene();
        preview.Replace([new CadTransientCompositePath(
            new CadPointD(80, 40),
            [
                new CadCompositeLineSegment(new CadPointD(100, 40)),
                new CadCompositeLineSegment(new CadPointD(100, 60)),
                new CadCompositeLineSegment(new CadPointD(80, 60))
            ],
            true,
            CadRectD.FromXYWH(80, 40, 20, 20),
            new CadTransientStyle(CadColor.Red, 1, FillColor: CadColor.Red))]);
        host.SetTransientScene(preview);

        host.Render(CadRenderInvalidation.Full);

        // Paper (80..100, 40..60) is screen (160..200, 80..120).
        Assert.InRange(CountRed(host.CaptureBackBufferPixels(), 160, 80, 200, 120), 40 * 40 * 8 / 10, 40 * 40);
    }

    private static Direct2DImageRenderHost Host(
        CadDocument document,
        LayoutId layoutId,
        LayoutViewportId? activeViewport)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(2, new CadPointD(0, Height));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            ActiveLayoutId = layoutId,
            ActiveLayoutViewportId = activeViewport,
            ActiveOwnerBlockId = activeViewport is null
                ? document.GetLayout(layoutId).PaperSpaceBlockId
                : BlockId.ModelSpace,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = true,
            IsAntialiasingEnabled = false,
            IsLevelOfDetailEnabled = false
        });
        return host;
    }

    private static int CountRed(byte[] bgra, int left, int top, int right, int bottom)
    {
        var count = 0;
        for (var y = Math.Max(0, top); y < Math.Min(Height, bottom); y++)
        {
            for (var x = Math.Max(0, left); x < Math.Min(Width, right); x++)
            {
                var index = (y * Width + x) * 4;
                if (bgra[index + 2] > 200 && bgra[index + 1] < 80 && bgra[index] < 80)
                    count++;
            }
        }
        return count;
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth { get; private set; } = Width;
        public int SurfaceHeight { get; private set; } = Height;
        public void SetSize(int width, int height) => (SurfaceWidth, SurfaceHeight) = (width, height);
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
