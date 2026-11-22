using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class OleRenderingTests
{
    private const int Width = 240;
    private const int Height = 200;

    [Fact]
    public void OleObjectsInsideBlocksAppearOnceTheFollowingPreparationStepBuiltThem()
    {
        // Frame preparation builds bitmaps only for OLE objects the view shows directly, and frames do not build
        // them. One inside a block used never to be drawn at all on screen.
        var document = CadDocument.Create("OLE in a block");
        var ole = document.AddOleObject(CadRectD.FromXYWH(0, 0, 10, 10), [1, 2, 3]);
        var blockId = document.CreateBlockDefinition("Holder", CadPointD.Origin);
        document.MoveEntityToBlock(ole.Id, blockId);
        document.AddBlockReference(blockId, new CadPointD(20, 10), scaleX: 2, scaleY: 2);
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(4, new CadPointD(20, 180));
        var requests = 0;
        using var host = Host(document, viewport, () => requests++);
        var buildRequested = 0;
        host.RenderCacheBuildRequested += (_, _) => buildRequested++;

        host.Render(CadRenderInvalidation.Full);
        Assert.True(buildRequested > 0, "the frame did not ask for the OLE bitmap to be built");
        Prepare(host);
        Assert.True(requests > 0, "the preparation step did not ask the OLE server to draw");
        host.Render(CadRenderInvalidation.Full);

        // The block maps the object to 80 x 80 pixels.
        Assert.InRange(CountRed(host.CaptureBackBufferPixels()), 80 * 80 * 8 / 10, 80 * 80 * 12 / 10);
    }

    [Fact]
    public void AnOleObjectInTwoLayoutViewportsAtDifferentScalesKeepsABitmapForEach()
    {
        // The cache held one bitmap per object, so each viewport replaced the other's on every frame.
        var document = CadDocument.Create("OLE in two viewports");
        var layoutId = document.CreateLayout("paper", 120, 100, createDefaultViewport: false);
        document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(5, 5, 50, 50), CadPointD.Origin, 1);
        document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(60, 5, 55, 55), CadPointD.Origin, 8);
        document.AddOleObject(CadRectD.FromXYWH(-3, -3, 6, 6), [1, 2, 3]);
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(2, new CadPointD(0, Height));
        var requests = 0;
        using var host = Host(document, viewport, () => requests++, layoutId);

        host.Render(CadRenderInvalidation.Full);
        Prepare(host);
        host.Render(CadRenderInvalidation.Full);
        Assert.True(requests > 0);
        var settled = requests;
        host.Render(CadRenderInvalidation.Full);
        host.Render(CadRenderInvalidation.Full);

        Assert.Equal(settled, requests);
        // 6 model units: 12 pixels in the first viewport, 96 in the second.
        Assert.InRange(CountRed(host.CaptureBackBufferPixels()), (12 * 12 + 96 * 96) * 8 / 10, (12 * 12 + 96 * 96) * 12 / 10);
    }

    private static Direct2DImageRenderHost Host(
        CadDocument document,
        CadViewport viewport,
        Action onRequest,
        LayoutId? layoutId = null)
    {
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            ActiveLayoutId = layoutId,
            ActiveOwnerBlockId = layoutId is { } id ? document.GetLayout(id).PaperSpaceBlockId : BlockId.ModelSpace,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsLevelOfDetailEnabled = false
        });
        host.SetOleDrawCallback(request =>
        {
            onRequest();
            var pixels = new byte[request.PixelWidth * request.PixelHeight * 4];
            for (var index = 0; index < pixels.Length; index += 4)
            {
                pixels[index + 2] = 255;
                pixels[index + 3] = 255;
            }
            return new CadOleRenderData(request.PixelWidth, request.PixelHeight, request.PixelWidth * 4, pixels);
        });
        return host;
    }

    private static int CountRed(byte[] bgra)
    {
        var count = 0;
        for (var index = 0; index < bgra.Length; index += 4)
        {
            if (bgra[index + 2] > 200 && bgra[index + 1] < 60 && bgra[index] < 60)
                count++;
        }
        return count;
    }

    private static void Prepare(Direct2DImageRenderHost host)
    {
        var pending = true;
        for (var step = 0; step < 2000 && pending; step++)
            pending = host.PrepareRenderCacheStep();
        Assert.False(pending);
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
