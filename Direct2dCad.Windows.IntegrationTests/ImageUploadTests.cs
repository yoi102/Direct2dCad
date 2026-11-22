using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class ImageUploadTests
{
    private const int Width = 240;
    private const int Height = 200;

    [Fact]
    public void ImagesLargerThanTheDeviceAllowsAreDrawnReduced()
    {
        // Direct2D refuses bitmaps over its maximum size (16384 pixels a side on most hardware), which failed
        // the whole frame.
        var document = CadDocument.Create("Wide image");
        document.AddImage(CadRectD.FromXYWH(0, 0, 200, 20), 40_000, 4, 160_000, Green(40_000, 4));
        using var host = Host(document, Viewport());

        host.Render(CadRenderInvalidation.Full);

        Assert.InRange(CountGreen(host.CaptureBackBufferPixels()), 200 * 20 * 9 / 10, 200 * 20 * 11 / 10);
    }

    [Fact]
    public void PreviewImagesLargerThanTheDeviceAllowsAreDrawnReduced()
    {
        var document = CadDocument.Create("Wide preview");
        using var host = Host(document, Viewport());
        var preview = new CadTransientScene();
        preview.Replace([new CadTransientImage(
            CadRectD.FromXYWH(0, 0, 200, 20), 40_000, 4, 160_000, Green(40_000, 4), CadTransientStyle.PastePreview)]);
        host.SetTransientScene(preview);

        host.Render(CadRenderInvalidation.Full);

        Assert.InRange(CountGreen(host.CaptureBackBufferPixels()), 200 * 20 * 9 / 10, 200 * 20 * 11 / 10);
    }

    [Fact]
    public void AViewOverItsBudgetKeepsTheImagesItDraws()
    {
        // Over budget, every frame released the view's own images, only to upload them again for the next.
        var document = CadDocument.Create("Image over budget");
        document.AddImage(CadRectD.FromXYWH(0, 0, 100, 100), 512, 512, 2048, Green(512, 512));
        using var host = Host(document, Viewport(), new CadRenderResourceBudget(4096, 4096));

        for (var frame = 0; frame < 3; frame++)
        {
            host.Render(CadRenderInvalidation.Full);
            Assert.True(host.RenderStatistics.ImageBitmapCacheBytes > 0, $"frame {frame} released the image it drew");
            Assert.InRange(CountGreen(host.CaptureBackBufferPixels()), 100 * 100 * 9 / 10, 100 * 100 * 11 / 10);
        }
    }

    [Fact]
    public void AViewOverItsBudgetDoesNotAskOleServersToDrawEveryFrame()
    {
        var document = CadDocument.Create("OLE over budget");
        document.AddOleObject(CadRectD.FromXYWH(0, 0, 100, 100), [1, 2, 3]);
        using var host = Host(document, Viewport(), new CadRenderResourceBudget(4096, 4096));
        var requests = 0;
        host.SetOleDrawCallback(request =>
        {
            requests++;
            return new CadOleRenderData(request.PixelWidth, request.PixelHeight, request.PixelWidth * 4,
                Green(request.PixelWidth, request.PixelHeight));
        });

        host.Render(CadRenderInvalidation.Full);
        var first = requests;
        host.Render(CadRenderInvalidation.Full);
        host.Render(CadRenderInvalidation.Full);

        Assert.True(first > 0);
        Assert.Equal(first, requests);
        Assert.InRange(CountGreen(host.CaptureBackBufferPixels()), 100 * 100 * 9 / 10, 100 * 100 * 11 / 10);
    }

    private static CadViewport Viewport()
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1, new CadPointD(20, 180));
        return viewport;
    }

    private static Direct2DImageRenderHost Host(
        CadDocument document,
        CadViewport viewport,
        CadRenderResourceBudget? budget = null)
    {
        var host = budget is null ? new Direct2DImageRenderHost() : new Direct2DImageRenderHost(null, budget);
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsLevelOfDetailEnabled = false
        });
        return host;
    }

    private static byte[] Green(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 1] = 255;
            pixels[index + 3] = 255;
        }
        return pixels;
    }

    private static int CountGreen(byte[] bgra)
    {
        var count = 0;
        for (var index = 0; index < bgra.Length; index += 4)
        {
            if (bgra[index + 1] > 200 && bgra[index] < 60 && bgra[index + 2] < 60)
                count++;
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
