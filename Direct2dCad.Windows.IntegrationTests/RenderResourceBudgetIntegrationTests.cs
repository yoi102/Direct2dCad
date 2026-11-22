using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Windows.IntegrationTests;

[Collection("Native zoom pixel comparisons")]
public sealed class RenderResourceBudgetIntegrationTests
{
    [Fact]
    public void GridAndTransientCommandListsParticipateInTheBudget()
    {
        var document = CadDocument.Create("Grid and transient cache");
        document.ViewSettings.Grid.Type = CadGridType.Dots;
        var scene = CreateTransientLines(document);
        var viewport = new CadViewport();
        viewport.SetSize(96, 96);
        viewport.SetView(1, new(48, 48));
        var options = new CadRenderOptions { DrawGrid = true, DrawOrigin = false, DrawGripHandles = false };
        using var reference = CreateHost(document, viewport, new CadRenderResourceBudget());
        reference.SetTransientScene(scene);
        reference.SetRenderOptions(options);
        PrepareAll(reference);
        reference.Render();
        Assert.True(reference.RenderStatistics.GridTileCacheBytes > 0);
        Assert.True(reference.RenderStatistics.TransientGroupCacheBytes > 0);

        using var constrained = CreateHost(document, viewport, new CadRenderResourceBudget(1_024, 1_024));
        constrained.SetTransientScene(scene);
        constrained.SetRenderOptions(options);
        PrepareAll(constrained);
        constrained.Render();
        Assert.Equal(reference.CaptureBackBufferPixels(), constrained.CaptureBackBufferPixels());
        Assert.InRange(constrained.ResourceStatistics.EstimatedRetainedCacheBytes, 0, 1_024);
        Assert.Equal(0, constrained.RenderStatistics.GridTileCacheBytes);
        Assert.Equal(0, constrained.RenderStatistics.TransientGroupCacheBytes);
    }

    [Fact]
    public void ANewSceneCanBuildCachesAfterPreviousSceneExceededItsQuota()
    {
        var large = CadDocument.Create("Oversized image");
        large.AddImage(CadRectD.FromXYWH(-20, -20, 40, 40), 512, 512, 2048, new byte[512 * 512 * 4]);
        var viewport = new CadViewport();
        viewport.SetSize(96, 96);
        viewport.SetView(1, new(48, 48));
        using var host = CreateHost(large, viewport, new CadRenderResourceBudget(128 * 1024, 128 * 1024));
        host.Render();
        Assert.True(host.RenderStatistics.GpuCacheEvictionCount > 0);
        PrepareAll(host);

        var small = CadDocument.Create("Small new scene");
        var transient = CreateTransientLines(small);
        host.SetScene(small, viewport, prepareResourcesInBackground: false);
        host.SetTransientScene(transient);
        PrepareAll(host);
        host.Render();
        Assert.True(host.RenderStatistics.TransientGroupCacheBytes > 0);
        Assert.InRange(host.ResourceStatistics.EstimatedRetainedCacheBytes, 1, 128 * 1024);
    }

    [Fact]
    public void MovingAroundUnderAQuotaReplacesOldTilesInsteadOfWipingTheCache()
    {
        var document = CadDocument.Create("Tile history");
        for (var i = 0; i < 21_000; i++)
            document.AddLine(new(i % 150 * 20, i / 150 * 20), new(i % 150 * 20 + 9, i / 150 * 20 + 6));
        var viewport = new CadViewport();
        viewport.SetSize(96, 96);
        void Look(CadPointD centre) => viewport.SetView(1, new(48 - centre.X, 48 + centre.Y));
        CadPointD[] tour = [new(400, 400), new(2400, 400), new(400, 2400), new(2400, 2400), new(1400, 1400), new(400, 400)];

        // The quota holds one view's caches with room to spare, but not the whole tour.
        long workingSet;
        using (var reference = CreateHost(document, viewport, new CadRenderResourceBudget()))
        {
            Look(tour[0]);
            PrepareAll(reference);
            reference.Render(CadRenderInvalidation.Full);
            workingSet = reference.ResourceStatistics.EstimatedRetainedCacheBytes;
        }
        var quota = workingSet * 3 / 2;
        using var host = CreateHost(document, viewport, new CadRenderResourceBudget(quota * 4, quota));
        foreach (var centre in tour)
        {
            Look(centre);
            PrepareAll(host);
            host.Render(CadRenderInvalidation.Full);
            AssertDrawnFromTiles($"The view at {centre}");
            Assert.InRange(host.ResourceStatistics.EstimatedRetainedCacheBytes, 1, quota);

            // The prefetch ring was kept and built too: a small pan needs no new tiles.
            Look(new(centre.X + 300, centre.Y));
            host.Render(CadRenderInvalidation.Full);
            AssertDrawnFromTiles($"A small pan from {centre}");
        }

        void AssertDrawnFromTiles(string view)
        {
            var statistics = host.RenderStatistics;
            Assert.True(statistics.TileReplayCount > 0 && statistics.EntitySubmissionCount == 0,
                $"{view} was not drawn from tiles.");
        }
    }

    private static CadTransientScene CreateTransientLines(CadDocument document)
    {
        var references = new List<CadTransientItem>();
        for (var index = 0; index < 256; index++)
        {
            var x = -40 + index % 16 * 5;
            var y = -40 + index / 16 * 5;
            var line = document.AddLine(new(x, y), new(x + 2, y + 2));
            references.Add(new CadTransientEntityReference(line.Id, new(0, 0), CadTransientStyle.PastePreview));
        }
        var scene = new CadTransientScene();
        scene.Replace([new CadTransientGroup(references, CadMatrixD.Identity)]);
        return scene;
    }

    private static void PrepareAll(Direct2DImageRenderHost host)
    {
        var pending = true;
        for (var step = 0; step < 500 && pending; step++)
        {
            pending = host.PrepareRenderCacheStep();
            if (pending) Thread.Sleep(1);
        }
        Assert.False(pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImageEvictionPreservesRepeatedFramePixelsAndBoundsAllWorkerCaches(bool parallel)
    {
        var document = CadDocument.Create("Cache pressure");
        var pixels = new byte[64 * 64 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        { pixels[i] = (byte)(i % 251); pixels[i + 1] = 170; pixels[i + 2] = 70; pixels[i + 3] = 255; }
        document.AddImage(CadRectD.FromXYWH(-35, -20, 30, 40), 64, 64, 256, pixels);
        document.AddImage(CadRectD.FromXYWH(5, -20, 30, 40), 64, 64, 256, pixels);
        for (var i = 0; i < 12; i++) document.AddLine(new(-40, -30 + i * 5), new(40, -30 + i * 5));
        var viewport = new CadViewport();
        viewport.SetSize(96, 96);
        viewport.SetView(1, new(48, 48));
        var lowBudget = new CadRenderResourceBudget(4_096, 4_096);
        using var reference = CreateHost(document, viewport, new CadRenderResourceBudget());
        reference.Render(CadRenderInvalidation.Full);
        var expected = reference.CaptureBackBufferPixels();
        using var constrained = CreateHost(document, viewport, lowBudget);
        constrained.SetRenderOptions(new()
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
            IsParallelRenderingEnabled = parallel,
            ParallelRenderingWorkerCount = 2, ParallelRenderingEntityThreshold = 2
        });
        // Over budget, each renderer keeps only the images its last frame drew (each image once per renderer at
        // most); everything else stays within the budget.
        const long imageBytes = 64 * 64 * 4;
        var renderers = parallel ? 3 : 1;
        for (var frame = 0; frame < 3; frame++)
        {
            constrained.Render(CadRenderInvalidation.Full);
            Assert.Equal(expected, constrained.CaptureBackBufferPixels());
            Assert.InRange(constrained.ResourceStatistics.EstimatedRetainedCacheBytes, 0, 4_096 + 2 * imageBytes * renderers);
            Assert.Equal(constrained.ResourceStatistics.EstimatedRetainedCacheBytes,
                lowBudget.Statistics.EstimatedRetainedCacheBytes);
        }
        if (parallel)
            Assert.Equal(3, constrained.ResourceStatistics.RendererCount);
        var pending = true;
        for (var step = 0; step < 20 && pending; step++) pending = constrained.PrepareRenderCacheStep();
        Assert.False(pending); // Pressure must not spin forever rebuilding the same cache.
        constrained.Dispose();
        Assert.Equal(0, lowBudget.Statistics.EstimatedRetainedCacheBytes);
        Assert.Equal(0, lowBudget.Statistics.DocumentCount);
    }

    private static Direct2DImageRenderHost CreateHost(CadDocument document, CadViewport viewport,
        CadRenderResourceBudget budget)
    {
        var host = new Direct2DImageRenderHost(null, budget);
        host.AttachImageSource(new ImageSource());
        host.SetSize(96, 96);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new() { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false });
        return host;
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => 96;
        public int SurfaceHeight => 96;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
