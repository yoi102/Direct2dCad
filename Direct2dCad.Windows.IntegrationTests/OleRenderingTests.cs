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

    [Fact]
    public void BlockInsertsAtSlightlyDifferentScalesOfOneOleObjectSettle()
    {
        // Their bitmaps are about the same size but, each side rounded up on its own, not the same shape. Each
        // used to replace the other, and the host refreshed and asked the OLE server to draw without end.
        var (document, blockId) = OleBlock(10, 7);
        document.AddBlockReference(blockId, new CadPointD(5, 5), scaleX: 1.0, scaleY: 1.0);
        document.AddBlockReference(blockId, new CadPointD(25, 5), scaleX: 1.2, scaleY: 1.2);
        var requests = 0;
        using var host = Host(document, Viewport(4.13), () => requests++);

        Assert.True(Settle(host) < 10, "rendering never settled");
        var settled = requests;
        for (var frame = 0; frame < 3; frame++)
            host.Render(CadRenderInvalidation.Full);

        Assert.Equal(settled, requests);
    }

    [Fact]
    public void AnOleServerFailingAtTwoSizesIsNotAskedAgainAndAgain()
    {
        // One failed size was remembered per object, so two failing sizes took turns being retried.
        var (document, blockId) = OleBlock(10, 10);
        document.AddBlockReference(blockId, new CadPointD(5, 5), scaleX: 1, scaleY: 1);
        document.AddBlockReference(blockId, new CadPointD(20, 5), scaleX: 3, scaleY: 3);
        var requests = 0;
        using var host = Host(document, Viewport(4), () => requests++, draw: _ => null);

        Assert.True(Settle(host) < 10, "rendering never settled");
        var settled = requests;
        for (var frame = 0; frame < 3; frame++)
            host.Render(CadRenderInvalidation.Full);

        Assert.Equal(settled, requests);
    }

    [Fact]
    public void TwoViewsOfDifferentPartsOfALargeOleObjectKeepEachOthersTiles()
    {
        // Each draw kept only the tiles it showed, so two inserts showing different ends of one object larger
        // than a tile dropped each other's tiles, and the host rebuilt them without end.
        var (document, blockId) = OleBlock(2500, 50);
        document.AddBlockReference(blockId, new CadPointD(-2300, 20), scaleX: 1, scaleY: 1);
        document.AddBlockReference(blockId, new CadPointD(100, 100), scaleX: 1, scaleY: 1);
        var requests = 0;
        using var host = Host(document, Viewport(1), () => requests++);

        Assert.True(Settle(host) < 10, "rendering never settled");
        var settled = requests;
        for (var frame = 0; frame < 3; frame++)
            host.Render(CadRenderInvalidation.Full);

        Assert.Equal(settled, requests);
        Assert.True(CountRed(host.CaptureBackBufferPixels()) > 2 * 140 * 50 * 8 / 10);
    }

    [Fact]
    public void OneShotRendersDrawOleObjectsInsideBlocks()
    {
        // Print, export and view capture render a single frame, which drew a placeholder in their place.
        var (document, blockId) = OleBlock(10, 10);
        document.AddBlockReference(blockId, new CadPointD(20, 10), scaleX: 2, scaleY: 2);
        var viewport = Viewport(4);

        var frame = Direct2DOffscreenRenderer.Render(document, viewport,
            new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false, IsLevelOfDetailEnabled = false },
            Width, Height, Red);

        Assert.InRange(CountRed(frame.Pixels), 80 * 80 * 8 / 10, 80 * 80 * 12 / 10);
    }

    [Fact]
    public void PanPreviewsOverBudgetKeepTheOleBitmapsTheyDraw()
    {
        // Previews prepared OLE bitmaps before the frame started, so they counted as unused and a view over
        // budget released them, asking the OLE server to draw them again for every preview frame.
        var document = CadDocument.Create("OLE preview");
        // In the middle of the view, away from the strips a pan exposes.
        document.AddOleObject(CadRectD.FromXYWH(40, 30, 40, 30), [1, 2, 3]);
        var viewport = Viewport(2);
        var requests = 0;
        using var host = Host(document, viewport, () => requests++, budget: new CadRenderResourceBudget(4096, 4096));
        host.Render(CadRenderInvalidation.Full);
        var first = requests;

        Assert.True(host.BeginViewportInteraction());
        for (var step = 1; step <= 3; step++)
        {
            viewport.SetView(viewport.Zoom, new CadPointD(viewport.Offset.X + 6, viewport.Offset.Y));
            Assert.True(host.RenderViewportInteractionPreview());
        }
        host.EndViewportInteraction();

        Assert.True(first > 0);
        Assert.Equal(first, requests);
    }

    private static (CadDocument Document, BlockId Block) OleBlock(double width, double height)
    {
        var document = CadDocument.Create("OLE block");
        var ole = document.AddOleObject(CadRectD.FromXYWH(0, 0, width, height), [1, 2, 3]);
        var blockId = document.CreateBlockDefinition("Holder", CadPointD.Origin);
        document.MoveEntityToBlock(ole.Id, blockId);
        return (document, blockId);
    }

    private static CadViewport Viewport(double zoom)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(zoom, new CadPointD(0, Height));
        return viewport;
    }

    // Renders as the host would: a frame, then (when it asked for one) a preparation step and a refresh.
    // Returns the number of frames rendered before one needed nothing.
    private static int Settle(Direct2DImageRenderHost host)
    {
        var requested = 0;
        host.RenderCacheBuildRequested += (_, _) => requested++;
        for (var frame = 1; frame <= 20; frame++)
        {
            var before = requested;
            host.Render(CadRenderInvalidation.Full);
            if (requested == before)
                return frame;
            Prepare(host);
        }
        return int.MaxValue;
    }

    private static CadOleRenderData? Red(CadOleRenderRequest request)
    {
        var pixels = new byte[request.PixelWidth * request.PixelHeight * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 2] = 255;
            pixels[index + 3] = 255;
        }
        return new CadOleRenderData(request.PixelWidth, request.PixelHeight, request.PixelWidth * 4, pixels);
    }

    private static Direct2DImageRenderHost Host(
        CadDocument document,
        CadViewport viewport,
        Action onRequest,
        LayoutId? layoutId = null,
        Func<CadOleRenderRequest, CadOleRenderData?>? draw = null,
        CadRenderResourceBudget? budget = null)
    {
        var host = budget is null ? new Direct2DImageRenderHost() : new Direct2DImageRenderHost(null, budget);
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
            return (draw ?? Red)(request)!;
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
