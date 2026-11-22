using System.Diagnostics;
using Direct2dCad.ChangeTracking;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Collection("Native zoom pixel comparisons")]
public sealed class LevelOfDetailInvalidationTests
{
    private const int Width = 1100;
    private const int Height = 800;

    [Fact]
    public void EditingALongPolylineRefreshesOnlyTheRecordingsItTouches()
    {
        // Simplified geometry for a polyline of more than 16 points is rebuilt after every edit. When it
        // arrives, only the recordings showing that polyline may be refreshed, not every retained cache.
        var document = CadDocument.Create("Long polyline edit");
        for (var i = 0; i < 2_000; i++)
            document.AddLine(new(i % 50 * 20 + .3, i / 50 * 20 + .3), new(i % 50 * 20 + 13.9, i / 50 * 20 + 8.6));
        var polyline = document.AddPolyline(Enumerable.Range(0, 64)
            .Select(i => new CadPointD(420.3 + i * 3, 380.2 + i % 2 * 7)).ToArray());
        using var host = CreateHost(document);
        PrepareAll(host);
        host.Render(CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.TileReplayCount > 0);

        polyline.ReplacePoints(polyline.Points.Select(point => point + new CadVectorD(0, 3)).ToArray());
        host.ApplyChanges(document, CadDocumentChangeSet.ForEntities([polyline.Id], CadEntityChangeKind.Geometry));
        var smallestTileCache = long.MaxValue;
        var watch = Stopwatch.StartNew();
        bool pending;
        do
        {
            pending = host.PrepareRenderCacheStep();
            host.Render(CadRenderInvalidation.Full);
            smallestTileCache = Math.Min(smallestTileCache, host.RenderStatistics.SceneTileCacheBytes);
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("The caches did not settle after the edit.");
        }
        while (pending);

        Assert.True(smallestTileCache > 0, "The edit cleared every tile.");
        using var fresh = CreateHost(document);
        PrepareAll(fresh);
        fresh.Render(CadRenderInvalidation.Full);
        Assert.Equal(fresh.CaptureBackBufferPixels(), host.CaptureBackBufferPixels());
    }

    private static Direct2DImageRenderHost CreateHost(CadDocument document)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1, new(Width / 2.0 - 500, Height / 2.0 + 400));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
            IsAntialiasingEnabled = false, IsLevelOfDetailEnabled = true, IsBackgroundChunkRecordingEnabled = false
        });
        return host;
    }

    private static void PrepareAll(Direct2DImageRenderHost host)
    {
        var watch = Stopwatch.StartNew();
        while (host.PrepareRenderCacheStep())
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("The caches did not become ready.");
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => Width;
        public int SurfaceHeight => Height;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
