using System.Numerics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using DXGIFormat = Vortice.DXGI.Format;

namespace Direct2dCad.Windows.IntegrationTests;

[Collection("Native zoom pixel comparisons")]
public sealed class GeometryRealizationVariantTests
{
    [Fact]
    public void AlternatingStrokeWidthsKeepOneRealizationEach()
    {
        // A block child under references with different line weights, or an entity and its selection highlight,
        // strokes the same geometry at two widths in one frame. Each width used to replace the other's
        // realization, so every draw rebuilt one.
        using var target = new ImageSourceDirect2DResource();
        using var styles = new Direct2DStyleResourceCache();
        using var text = new Direct2DTextFormatResourceCache();
        styles.Reset(target.Factory, target.Context);
        text.Reset(target.DwriteFactory);
        using var resources = new Direct2DResourceCache(styles, text, new Direct2DRenderStatisticsCollector(),
            target.Factory, target.DwriteFactory, target.Context);
        var document = CadDocument.Create("Realization variants");
        var polyline = document.AddPolyline(
            Enumerable.Range(0, 32).Select(i => new CadPointD(i * 2, i % 2 * 3)).ToArray());
        resources.RebuildAll(document);
        Assert.True(resources.TryGetEntityResources(polyline.Id, out var bucket) && bucket?.Geometry is not null);

        var context = target.Context!;
        using var bitmap = context.CreateBitmap(new SizeI(128, 64), IntPtr.Zero, 0, new BitmapProperties1
        {
            PixelFormat = new PixelFormat(DXGIFormat.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
            DpiX = 96, DpiY = 96, BitmapOptions = BitmapOptions.Target
        });
        using var brush = context.CreateSolidColorBrush(new Color4(1, 0, 0, 1));
        context.Target = bitmap;
        context.Transform = Matrix3x2.CreateScale(1.5f);

        void Frame()
        {
            resources.BeginFrame(allowRealizations: true);
            context.BeginDraw();
            foreach (var width in new[] { 1f, 3f, 1f, 3f })
                resources.TryDrawStrokedGeometry(context, polyline, bucket!, bucket!.Geometry!, brush, width, null,
                    Direct2DStrokeRealizationStyleKey.Default, false);
            context.EndDraw();
        }

        Frame();
        var first = resources.CaptureGeometryRealizationStatistics();
        Assert.Equal(2, first.BuildCount);
        Assert.Equal(4, first.StrokeDrawCount);

        Frame();
        var second = resources.CaptureGeometryRealizationStatistics();
        Assert.Equal(0, second.BuildCount);
        Assert.Equal(4, second.CacheHitCount);
        Assert.Equal(4, second.StrokeDrawCount);
        context.Target = null;
    }

    [Fact]
    public void EvictingRealizationsKeepsTheRecordingsTheCurrentFrameDrew()
    {
        // Recordings keep the realizations they drew alive, so after the realization budget evicts some, the
        // recordings using them are released. Releasing the ones the current view just drew made the next frame
        // record them again, which needs the realizations again, which the budget evicts again: a loop.
        var document = CadDocument.Create("Realization eviction");
        var random = new Random(5);
        for (var i = 0; i < 1500; i++)
        {
            var start = new CadPointD(random.NextDouble() * 760 - 380, random.NextDouble() * 560 - 280);
            document.AddPolyline(Enumerable.Range(0, 6)
                .Select(j => start + new CadVectorD(j * 3, j % 2 * 2)).ToArray());
        }
        var diagonal = document.AddLine(new(-390, -290), new(390, 290));
        var viewport = new Direct2dCad.Rendering.CadViewport();
        viewport.SetSize(800, 600);
        viewport.SetView(1, new(400, 300));
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new FixedImageSource(800, 600));
        host.SetSize(800, 600);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new Direct2dCad.Rendering.CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false, IsLevelOfDetailEnabled = false,
            EnableGeometryRealizations = true
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (host.PrepareRenderCacheStep())
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The caches did not become ready.");
        // A selection spanning the view: the frame replays chunks instead of tiles.
        var handles = new Direct2dCad.Rendering.Handles.CadHandleScene();
        handles.Replace([new Direct2dCad.Rendering.Handles.CadSelectionEntityReference(diagonal.Id, diagonal.Bounds,
            CadVectorD.Zero, Direct2dCad.Rendering.Handles.CadHandleStyle.SelectionOutline)]);
        host.SetHandleScene(handles);
        host.Render(Direct2dCad.Rendering.CadRenderInvalidation.Full);
        host.Render(Direct2dCad.Rendering.CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.CommandListReplayCount > 0, "The frame did not replay chunks.");
        Assert.Equal(0, host.RenderStatistics.CommandListBuildCount);

        // The budget evicts every entity's realizations at the end of that frame.
        var renderer = typeof(Direct2DImageRenderHost)
            .GetField("_renderer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(host)!;
        var evicted = (List<EntityId>)renderer.GetType()
            .GetField("_realizationEvictedEntityIds", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(renderer)!;
        evicted.AddRange(document.Entities.Keys);
        renderer.GetType()
            .GetMethod("ReleaseRecordingsOfEvictedRealizations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(renderer, null);
        evicted.Clear();

        host.Render(Direct2dCad.Rendering.CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.CommandListReplayCount > 0, "The chunks the view drew were released.");
        Assert.Equal(0, host.RenderStatistics.CommandListBuildCount);
    }


    [Fact]
    public void EvictingRealizationsKeepsTheCurrentViewsChunksWhenTilesServeIt()
    {
        // When tiles serve the frame no chunk is replayed, so "drawn this frame" protects nothing. Releasing the
        // current view's chunks then has preparation record them again, recreating the realizations the
        // budget just evicted: with more than the budget in view, that repeats for as long as the view idles.
        var document = CadDocument.Create("Realization eviction under tiles");
        var random = new Random(9);
        for (var i = 0; i < 1500; i++)
        {
            var start = new CadPointD(random.NextDouble() * 760 - 380, random.NextDouble() * 560 - 280);
            document.AddPolyline(Enumerable.Range(0, 6)
                .Select(j => start + new CadVectorD(j * 3, j % 2 * 2)).ToArray());
        }
        var viewport = new Direct2dCad.Rendering.CadViewport();
        viewport.SetSize(800, 600);
        viewport.SetView(1, new(400, 300));
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new FixedImageSource(800, 600));
        host.SetSize(800, 600);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new Direct2dCad.Rendering.CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false, IsLevelOfDetailEnabled = false,
            EnableGeometryRealizations = true
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (host.PrepareRenderCacheStep())
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The caches did not become ready.");
        host.Render(Direct2dCad.Rendering.CadRenderInvalidation.Full);
        host.Render(Direct2dCad.Rendering.CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.TileReplayCount > 0);
        Assert.Equal(0, host.RenderStatistics.CommandListReplayCount);

        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var renderer = typeof(Direct2DImageRenderHost).GetField("_renderer", flags)!.GetValue(host)!;
        var chunks = (Direct2DCommandListChunkCache)renderer.GetType().GetField("_commandListCache", flags)!.GetValue(renderer)!;
        var recordedBytes = chunks.EstimatedBytes;
        Assert.True(recordedBytes > 0);
        var evicted = (List<EntityId>)renderer.GetType().GetField("_realizationEvictedEntityIds", flags)!.GetValue(renderer)!;
        evicted.AddRange(document.Entities.Keys);
        renderer.GetType().GetMethod("ReleaseRecordingsOfEvictedRealizations", flags)!.Invoke(renderer, null);
        evicted.Clear();

        Assert.Equal(recordedBytes, chunks.EstimatedBytes);
        Assert.False(host.PrepareRenderCacheStep(), "The current view's chunks were released and queued again.");
    }

    [Fact]
    public void TheBudgetLeavesRealizationsThatRecordingsStillHold()
    {
        // A recording in use keeps the realizations it drew. Evicting those frees nothing and the next direct draw
        // builds a second copy, so the budget skips them and its estimate stays true.
        using var target = new ImageSourceDirect2DResource();
        using var styles = new Direct2DStyleResourceCache();
        using var text = new Direct2DTextFormatResourceCache();
        styles.Reset(target.Factory, target.Context);
        text.Reset(target.DwriteFactory);
        using var resources = new Direct2DResourceCache(styles, text, new Direct2DRenderStatisticsCollector(),
            target.Factory, target.DwriteFactory, target.Context);
        var document = CadDocument.Create("Held realizations");
        var polyline = document.AddPolyline(
            Enumerable.Range(0, 32).Select(i => new CadPointD(i * 2, i % 2 * 3)).ToArray());
        resources.RebuildAll(document);
        Assert.True(resources.TryGetEntityResources(polyline.Id, out var bucket) && bucket?.Geometry is not null);
        var context = target.Context!;
        using var bitmap = context.CreateBitmap(new SizeI(128, 64), IntPtr.Zero, 0, new BitmapProperties1
        {
            PixelFormat = new PixelFormat(DXGIFormat.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
            DpiX = 96, DpiY = 96, BitmapOptions = BitmapOptions.Target
        });
        using var brush = context.CreateSolidColorBrush(new Color4(1, 0, 0, 1));
        context.Target = bitmap;
        resources.BeginFrame(allowRealizations: true);
        context.BeginDraw();
        resources.TryDrawStrokedGeometry(context, polyline, bucket!, bucket!.Geometry!, brush, 1f, null,
            Direct2DStrokeRealizationStyleKey.Default, false);
        context.EndDraw();
        context.Target = null;
        var bytes = resources.GeometryRealizationEstimatedBytes;
        Assert.True(bytes > 0);

        var evicted = new List<EntityId>();
        Assert.Equal(0, resources.EnforceGeometryRealizationBudget(0, evicted, new HashSet<EntityId> { polyline.Id }));
        Assert.Equal(bytes, resources.GeometryRealizationEstimatedBytes);
        // Nothing could be freed and nothing was added since: later frames skip the pass instead of repeating it.
        Assert.True(resources.IsGeometryRealizationBudgetSettled(0));
        Assert.Equal(1, resources.EnforceGeometryRealizationBudget(0, evicted));
        Assert.Equal([polyline.Id], evicted);
    }
    private sealed class FixedImageSource(int width, int height) : Direct2dCad.Rendering.ID3D11ImageSource
    {
        public int SurfaceWidth => width;
        public int SurfaceHeight => height;
        public void SetSize(int w, int h) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<Direct2dCad.Rendering.IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(Direct2dCad.Rendering.IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<Direct2dCad.Rendering.IntRect> dirtyRects) { }
    }
}
