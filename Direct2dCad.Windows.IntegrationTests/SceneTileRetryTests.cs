using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class SceneTileRetryTests
{
    [Fact]
    public void AWellBuiltScaleOutlivesTheSparseScalesAZoomGestureStarts()
    {
        // Every wheel step starts a scale with a tile or two. The fully built scale from before the gesture
        // goes unused while the gesture is out of its resampling range, and must still be there when the
        // gesture comes back.
        var target = new ImageSourceDirect2DResource();
        using var styles = new Direct2DStyleResourceCache();
        using var text = new Direct2DTextFormatResourceCache();
        var statistics = new Direct2DRenderStatisticsCollector();
        styles.Reset(target.Factory, target.Context);
        text.Reset(target.DwriteFactory);
        using var resources = new Direct2DResourceCache(styles, text, statistics, target.Factory, target.DwriteFactory, target.Context);
        try
        {
            var document = CadDocument.Create("Zoom gesture scales");
            for (var i = 0; i < 1200; i++)
                document.AddLine(new(i % 40 * 4, i / 40 * 4), new(i % 40 * 4 + 2.5, i / 40 * 4 + 1));
            resources.RebuildAll(document);
            var options = new CadRenderOptions { DrawGrid = false, DrawOrigin = false, AllowApproximateTileScaleFallback = true };
            using var tiles = new Direct2DSceneTileCache(resources, statistics);
            static bool DrawScene(Vortice.Direct2D1.ID2D1DeviceContext context, CadDocument scene, CadViewport view, CadRenderOptions renderOptions) => true;
            CadViewport View(double zoom)
            {
                var viewport = new CadViewport();
                viewport.SetSize(256, 256);
                viewport.SetView(zoom, new(128 - 80 * zoom, 128 + 60 * zoom));
                return viewport;
            }

            var built = View(1);
            for (var step = 0; step < 200 && !tiles.CanDrawCompletely(built, options); step++)
                tiles.Prepare(target.Context!, document, built, options, 1200, DrawScene, buildStep: true);
            Assert.True(tiles.CanDrawCompletely(built, options));

            for (var gestureStep = 0; gestureStep < 10; gestureStep++)
                tiles.Prepare(target.Context!, document, View(4 * Math.Pow(1.1, gestureStep)), options, 1200, DrawScene, buildStep: true);

            Assert.True(tiles.CanDrawCompletely(View(1.3), options));
        }
        finally
        {
            target.Dispose();
        }
    }

    [Fact]
    public void TilesThatFailedWhileTheirChunksWereNotReadyAreRetried()
    {
        // After a large zoom the chunks a tile replays need many build steps, so the first tile builds
        // fail. Those failures are transient and must not keep the view off its tiles for good.
        var target = new ImageSourceDirect2DResource();
        using var styles = new Direct2DStyleResourceCache();
        using var text = new Direct2DTextFormatResourceCache();
        var statistics = new Direct2DRenderStatisticsCollector();
        styles.Reset(target.Factory, target.Context);
        text.Reset(target.DwriteFactory);
        using var resources = new Direct2DResourceCache(styles, text, statistics, target.Factory, target.DwriteFactory, target.Context);
        try
        {
            var document = CadDocument.Create("Tile retry");
            for (var i = 0; i < 1200; i++)
                document.AddLine(new(i % 40, i / 40), new(i % 40 + .5, i / 40));
            resources.RebuildAll(document);
            var viewport = new CadViewport();
            viewport.SetSize(96, 96);
            viewport.SetView(1, new(48, 48));
            var options = new CadRenderOptions { DrawGrid = false, DrawOrigin = false };
            using var tiles = new Direct2DSceneTileCache(resources, statistics);
            var chunksReady = false;
            bool DrawScene(Vortice.Direct2D1.ID2D1DeviceContext context, CadDocument scene, CadViewport view, CadRenderOptions renderOptions) =>
                chunksReady;

            for (var step = 0; step < 12; step++)
                tiles.Prepare(target.Context!, document, viewport, options, 1200, DrawScene, buildStep: true);
            Assert.False(tiles.CanDrawCompletely(viewport, options));

            chunksReady = true;
            for (var step = 0; step < 600 && !tiles.CanDrawCompletely(viewport, options); step++)
                tiles.Prepare(target.Context!, document, viewport, options, 1200, DrawScene, buildStep: true);
            Assert.True(tiles.CanDrawCompletely(viewport, options));
        }
        finally
        {
            target.Dispose();
        }
    }
}
