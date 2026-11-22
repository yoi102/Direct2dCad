using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class LayoutTileTests
{
    private const int Width = 320;
    private const int Height = 240;

    [Fact]
    public void LayoutViewportsAreDrawnFromTheirOwnTilesAndMatchDirectDrawing()
    {
        // Model space in a layout was drawn from chunk recordings on every frame (135-350 ms on large drawings).
        // Each unrotated viewport now has its own tiles, at its own scale.
        var (document, layoutId, _) = Layout(rotation: 0);
        using var tiled = Host(document, layoutId);
        tiled.Render(CadRenderInvalidation.Full);
        Prepare(tiled);
        tiled.Render(CadRenderInvalidation.Full);
        var statistics = tiled.RenderStatistics;

        Assert.True(statistics.TileReplayCount > 0, "no tiles were drawn");
        Assert.Equal(0, statistics.EntitySubmissionCount);
        Assert.Equal(0, statistics.CommandListReplayCount);
        using var direct = Host(document, layoutId);
        direct.Render(CadRenderInvalidation.Full);
        AssertClose(direct.CaptureBackBufferPixels(), tiled.CaptureBackBufferPixels(), "tiles");
    }

    [Fact]
    public void EditsReachTheTilesOfLayoutViewports()
    {
        var (document, layoutId, _) = Layout(rotation: 0);
        var line = document.AddLine(new CadPointD(-20, 0), new CadPointD(20, 0));
        using var host = Host(document, layoutId);
        host.Render(CadRenderInvalidation.Full);
        Prepare(host);
        host.Render(CadRenderInvalidation.Full);

        line.SetStart(new CadPointD(-20, 15));
        line.SetEnd(new CadPointD(20, -15));
        host.ApplyChanges(document, CadDocumentChangeSet.ForEntity(line.Id, CadEntityChangeKind.Geometry));
        host.Render(CadRenderInvalidation.Full);

        using var fresh = Host(document, layoutId);
        fresh.Render(CadRenderInvalidation.Full);
        AssertClose(fresh.CaptureBackBufferPixels(), host.CaptureBackBufferPixels(), "after an edit");
    }

    [Fact]
    public void SmallRedrawsOfRotatedViewportsAreDrawnDirectly()
    {
        // Rotated viewports cannot use tiles. A small redrawn region replayed every chunk it touched, each
        // rasterizing all of its content; drawing the region's entities is far cheaper.
        var (document, layoutId, _) = Layout(rotation: 0.3);
        using var host = Host(document, layoutId);
        host.Render(CadRenderInvalidation.Full);
        Prepare(host);
        host.Render(CadRenderInvalidation.Full);
        var full = host.CaptureBackBufferPixels();

        host.Render(CadRenderInvalidation.FromScreenRect(new CadScreenRect(100, 80, 24, 16)));

        Assert.Equal(0, host.RenderStatistics.CommandListReplayCount);
        Assert.True(host.RenderStatistics.EntitySubmissionCount > 0);
        AssertClose(full, host.CaptureBackBufferPixels(), "small redraw");
    }

    [Fact]
    public void LayoutViewportsDrawOnlyWhatTheZoomedPaperShows()
    {
        // Culling used the whole viewport, so a paper view zoomed onto one corner still drew everything in it.
        var (document, layoutId, _) = Layout(rotation: 0.3);
        var viewport = PaperView();
        using var host = Host(document, layoutId, viewport);
        host.Render(CadRenderInvalidation.Full);
        var all = host.RenderStatistics.VisibleEntityCount;

        viewport.SetView(16, new CadPointD(-16 * 20, Height + 16 * 20));
        host.Render(CadRenderInvalidation.Full);

        Assert.True(host.RenderStatistics.VisibleEntityCount < all / 4,
            $"{host.RenderStatistics.VisibleEntityCount} of {all} entities were drawn");
    }

    // A grid of short lines in model space, shown by two viewports at different scales.
    private static (CadDocument Document, LayoutId Layout, LayoutViewportId First) Layout(double rotation)
    {
        var document = CadDocument.Create("Layout tiles");
        for (var x = -40; x < 40; x++)
        for (var y = -30; y < 30; y++)
            document.AddLine(new CadPointD(x, y), new CadPointD(x + 0.6, y + 0.4));
        var layoutId = document.CreateLayout("paper", 160, 120, createDefaultViewport: false);
        var first = document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(5, 5, 70, 110), CadPointD.Origin, 1, rotation);
        document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(85, 5, 70, 110), new CadPointD(10, 5), 2.5, rotation);
        return (document, layoutId, first);
    }

    private static CadViewport PaperView()
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(2, new CadPointD(0, Height));
        return viewport;
    }

    private static Direct2DImageRenderHost Host(CadDocument document, LayoutId layoutId, CadViewport? viewport = null)
    {
        viewport ??= PaperView();
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            ActiveLayoutId = layoutId,
            ActiveOwnerBlockId = document.GetLayout(layoutId).PaperSpaceBlockId,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsLevelOfDetailEnabled = false
        });
        return host;
    }

    // Tiles replay chunks and differ from direct drawing only in anti-aliasing at a few edge pixels.
    private static void AssertClose(byte[] expected, byte[] actual, string label)
    {
        var different = 0;
        for (var index = 0; index < expected.Length; index += 4)
        {
            if (Math.Abs(expected[index] - actual[index]) + Math.Abs(expected[index + 1] - actual[index + 1]) +
                Math.Abs(expected[index + 2] - actual[index + 2]) > 96)
            {
                different++;
            }
        }
        Assert.True(different <= Width * Height / 200, $"{label}: {different} pixels differ");
    }

    private static void Prepare(Direct2DImageRenderHost host)
    {
        var steps = 0;
        while (steps < 2000 && host.PrepareRenderCacheStep())
            steps++;
        Assert.True(steps < 2000, "preparation never finished");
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
