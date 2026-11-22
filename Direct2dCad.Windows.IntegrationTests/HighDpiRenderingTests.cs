using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The view is laid out in DIPs and rendered at the monitor's physical pixels. Every bitmap cache must hold
/// physical pixels too, or the compositor-free path shows it stretched (blurry) or at the wrong size.
/// </summary>
[Collection("Native zoom pixel comparisons")]
public sealed class HighDpiRenderingTests
{
    private const int Width = 160, Height = 120;

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [Trait("Category", "WindowsIntegration")]
    public void TargetHoldsPhysicalPixelsForItsDipSize(double scale)
    {
        var source = new ImageSource();
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(source);
        host.SetSize(161, 121, scale);
        var viewport = Viewport(161, 121);
        host.SetScene(Lines(10), viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        host.Render(CadRenderInvalidation.Full);

        var pixelWidth = (int)Math.Ceiling(161 * scale - 1e-3);
        var pixelHeight = (int)Math.Ceiling(121 * scale - 1e-3);
        Assert.Equal(161, host.TargetWidth);
        Assert.Equal(121, host.TargetHeight);
        Assert.Equal(pixelWidth, host.TargetPixelWidth);
        Assert.Equal(pixelHeight, host.TargetPixelHeight);
        Assert.Equal((pixelWidth, pixelHeight), (source.SurfaceWidth, source.SurfaceHeight));
        Assert.Equal(pixelWidth * pixelHeight * 4, host.CaptureBackBufferPixels().Length);
        // A partial frame reports its dirty region in surface pixels.
        host.Render(CadRenderInvalidation.FromScreenRect(new CadScreenRect(11, 7, 21, 13)), baseSceneChanged: false);
        var dirty = Assert.Single(source.LastDirtyRects!);
        Assert.True(dirty.X <= (int)Math.Floor(11 * scale) && dirty.X + dirty.Width >= (int)Math.Ceiling(32 * scale));
        Assert.True(dirty.Y <= (int)Math.Floor(7 * scale) && dirty.Y + dirty.Height >= (int)Math.Ceiling(20 * scale));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [Trait("Category", "WindowsIntegration")]
    public void SceneTilesMatchImmediateRenderingAtPhysicalResolution(double scale)
    {
        // At zoom 1 the tiles are built at exactly the view scale, so replaying them must reproduce the
        // immediately drawn pixels. Tiles held at 96 DPI would be stretched to the physical size instead.
        var document = Lines(1400);
        byte[] Render(bool tiles, out CadRenderStatistics statistics)
        {
            using var host = Host(document, Viewport(Width, Height), scale);
            if (tiles)
                Prepare(host);
            host.Render(CadRenderInvalidation.Full);
            statistics = host.RenderStatistics;
            return host.CaptureBackBufferPixels();
        }

        var immediate = Render(tiles: false, out var immediateStatistics);
        var tiled = Render(tiles: true, out var tiledStatistics);
        Assert.True(immediateStatistics.EntitySubmissionCount > 0);
        Assert.True(tiledStatistics.TileReplayCount > 0);
        Assert.Equal(0, tiledStatistics.EntitySubmissionCount);
        var different = CountDifferentPixels(immediate, tiled);
        Assert.True(different <= immediate.Length / 4 / 500, $"{different} pixels differ at scale {scale}.");
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [Trait("Category", "WindowsIntegration")]
    public void SettledViewsAreDrawnFromTilesOnTheirOwnPixelGrid(double scale)
    {
        // A wheel notch zooms 1.1x, never onto a tile zoom step, and zooming at the cursor leaves a fractional
        // offset: the step's tiles are then resampled and every one-pixel line smears over two dimmer pixels.
        // Once the view settles, tiles at its exact zoom and pixel phase must replace them.
        var document = Lines(1400);
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1.1, new(80.3, 60.7));
        byte[] Render(bool tiles, out CadRenderStatistics statistics)
        {
            using var host = Host(document, viewport, scale, antialiasing: true);
            if (tiles)
                Prepare(host);
            host.Render(CadRenderInvalidation.Full);
            statistics = host.RenderStatistics;
            return host.CaptureBackBufferPixels();
        }

        var immediate = Render(tiles: false, out _);
        var tiled = Render(tiles: true, out var tiledStatistics);
        Assert.True(tiledStatistics.TileReplayCount > 0);
        Assert.Equal(0, tiledStatistics.EntitySubmissionCount);
        AssertNotResampled(immediate, tiled, $"scale {scale}");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void APanAfterTheViewSettledKeepsItsAlignedTilesAndDrawsTheExposedStripDirectly()
    {
        // A pan by whole pixels keeps the pixel phase, so the aligned tiles still fit; only the tile it exposes
        // has none yet. Falling back to the zoom step's tiles would blur the whole view until it is built.
        var document = Lines(3000, spread: 900);
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1.1, new(80.3, 60.7));
        using var host = Host(document, viewport, 1.0, antialiasing: true);
        Prepare(host);
        // Into the next column of 512-pixel tiles, and down into one row: the view keeps one aligned tile and
        // lacks one, which is drawn from its chunks.
        viewport.SetView(1.1, new(80.3 - 500, 60.7 + 70));
        host.Render(CadRenderInvalidation.Full);
        var panned = host.CaptureBackBufferPixels();
        Assert.True(host.RenderStatistics.TileReplayCount > 0);

        using var immediate = Host(document, viewport, 1.0, antialiasing: true);
        immediate.Render(CadRenderInvalidation.Full);
        AssertNotResampled(immediate.CaptureBackBufferPixels(), panned, "after the pan");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void BudgetTrimmingAfterTheViewSettlesDoesNotRebuildItsTiles()
    {
        // Once the aligned tiles are complete, the step's prefetch ring is no longer needed. Trimming used to
        // take it, turn the step profile pending again, drop the aligned tiles' protection, and rebuild both in
        // turn on every interaction while memory stayed short.
        var document = Lines(1400);
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1.1, new(80.3, 60.7));
        using var host = Host(document, viewport, 1.0, antialiasing: true);
        Prepare(host);
        host.Render(CadRenderInvalidation.Full);

        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var renderer = typeof(Direct2DImageRenderHost).GetField("_renderer", flags)!.GetValue(host)!;
        renderer.GetType().GetMethod("TrimRetainedCaches", flags)!.Invoke(renderer, [0L, false]);

        Assert.False(host.PrepareRenderCacheStep(), "Trimming what the settled view does not need made it rebuild.");
        host.Render(CadRenderInvalidation.Full);
        using var immediate = Host(document, viewport, 1.0, antialiasing: true);
        immediate.Render(CadRenderInvalidation.Full);
        AssertNotResampled(immediate.CaptureBackBufferPixels(), host.CaptureBackBufferPixels(), "after trimming");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void AlignedTilesDoNotWaitForChunksOutsideTheView()
    {
        // The aligned tiles replay only the chunks the view shows. Waiting for the whole drawing to be recorded at
        // the new zoom step kept a large drawing resampled long after its visible part was ready. The lines are
        // added row by row, as drawings usually are, so chunks (consecutive in draw order) are local.
        var document = CadDocument.Create("Large drawing");
        document.GetLayer(LayerId.Default).SetColor(CadColor.White);
        for (var row = 0; row < 200; row++)
        for (var column = 0; column < 300; column++)
            document.AddLine(new(column * 20 - 80, row * 20 - 60), new(column * 20 - 67, row * 20 - 52));
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1.1, new(80.3, 60.7));
        using var host = Host(document, viewport, 1.0, antialiasing: true);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var renderer = typeof(Direct2DImageRenderHost).GetField("_renderer", flags)!.GetValue(host)!;
        var tileCache = renderer.GetType().GetField("_tileCache", flags)!.GetValue(renderer)!;
        var alignedComplete = tileCache.GetType().GetField("_alignedProfileComplete", flags)!;

        var pending = true;
        for (var step = 0; step < 4000 && pending && !(bool)alignedComplete.GetValue(tileCache)!; step++)
            pending = host.PrepareRenderCacheStep();

        Assert.True((bool)alignedComplete.GetValue(tileCache)!, "The aligned tiles were never completed.");
        Assert.True(host.PrepareRenderCacheStep(), "Nothing was left to record: the aligned tiles waited for every chunk.");
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [Trait("Category", "WindowsIntegration")]
    public void PartialFramesMatchAFullRedrawAtFractionalScales(double scale)
    {
        // Dirty rectangles are in DIPs; at 125% and 150% their edges fall inside physical pixels. The clip,
        // the restored base scene and the presented region must cover the same pixels, or trails remain.
        var document = Lines(60);
        var viewport = Viewport(Width, Height);
        var scene = new CadTransientScene();
        var style = new CadTransientStyle(CadColor.FromRgb(255, 214, 92), 1.25);
        using var host = Host(document, viewport, scale);
        host.SetTransientScene(scene);
        CadPointD[] positions = [new(-50, 30), new(41, -27), new(-33, -21), new(37, 25), new(3, 1)];

        scene.Replace(Marker(positions[0], style));
        host.Render(CadRenderInvalidation.Full, baseSceneChanged: true);
        var previous = CrossDamage(viewport, positions[0]);
        foreach (var position in positions.Skip(1))
        {
            scene.Replace(Marker(position, style));
            var current = CrossDamage(viewport, position);
            host.Render(previous.UnionPreservingCoverage(current), baseSceneChanged: false);
            previous = current;
        }

        var partial = host.CaptureBackBufferPixels();
        var partialPresented = host.CapturePresentedPixels();
        host.Render(CadRenderInvalidation.Full, baseSceneChanged: false);
        Assert.Equal(host.CaptureBackBufferPixels(), partial);
        Assert.Equal(host.CapturePresentedPixels(), partialPresented);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [Trait("Category", "WindowsIntegration")]
    public void EntityEditsRedrawnInPartialFramesMatchAFullRedraw(double scale)
    {
        // Here the dirty regions redraw the base scene itself (background and entities), not only overlays.
        var document = Lines(60);
        var moving = document.AddLine(new(-30, -10), new(-12, 14));
        var viewport = Viewport(Width, Height);
        using var host = Host(document, viewport, scale);
        host.Render(CadRenderInvalidation.Full);
        CadVectorD[] steps = [new(9.3, 2.1), new(-4.7, 7.9), new(13.1, -6.6), new(-2.2, -3.3)];
        foreach (var step in steps)
        {
            var before = moving.Bounds;
            moving.SetGeometry(moving.Start + step, moving.End + step);
            host.ApplyChanges(document, Direct2dCad.ChangeTracking.CadDocumentChangeSet.ForEntity(
                moving.Id, Direct2dCad.ChangeTracking.CadEntityChangeKind.Geometry));
            host.Render(CadRenderInvalidation.FromWorldBounds(viewport, before.Union(moving.Bounds), Width, Height));
        }

        var partial = host.CaptureBackBufferPixels();
        var partialPresented = host.CapturePresentedPixels();
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(host.CaptureBackBufferPixels(), partial);
        Assert.Equal(host.CapturePresentedPixels(), partialPresented);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [Trait("Category", "WindowsIntegration")]
    public void PanPreviewDrawsTheSnapshotAtItsOwnSize(double scale)
    {
        // The interaction snapshot is a copy of the physical back buffer. Drawn back at 96 DPI it would be
        // scaled by the monitor factor; it must land pixel for pixel, shifted by the pan.
        var document = Lines(120);
        var viewport = Viewport(Width, Height);
        using var host = Host(document, viewport, scale);
        host.Render(CadRenderInvalidation.Full);
        Assert.True(host.BeginViewportInteraction());
        // A shift of whole physical pixels at every tested scale.
        viewport.SetView(1, new(viewport.Offset.X + 8, viewport.Offset.Y + 4));
        Assert.True(host.RenderViewportInteractionPreview());
        var preview = host.CaptureBackBufferPixels();
        host.EndViewportInteraction();

        using var reference = Host(document, viewport, scale);
        reference.Render(CadRenderInvalidation.Full);
        var expected = reference.CaptureBackBufferPixels();
        var different = CountDifferentPixels(expected, preview);
        Assert.True(different <= expected.Length / 4 / 200, $"{different} pixels differ at scale {scale}.");
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [Trait("Category", "WindowsIntegration")]
    public void PanPreviewStaysUnderTheCursorOverManyOnePixelSteps(double scale)
    {
        // A slow drag moves one physical pixel per frame, a fraction of a DIP. Rounded to whole DIPs, the
        // nearest-neighbour snapshot moved by a rounded number of pixels while the next snapshot was recorded
        // at the exact offset, so the preview fell further behind the view every frame.
        var document = Lines(120);
        var viewport = Viewport(Width, Height);
        using var host = Host(document, viewport, scale);
        host.Render(CadRenderInvalidation.Full);
        Assert.True(host.BeginViewportInteraction());
        for (var step = 1; step <= 24; step++)
        {
            viewport.SetView(1, new(80 + step / scale, 60 + step / scale));
            Assert.True(host.RenderViewportInteractionPreview());
        }
        var preview = host.CaptureBackBufferPixels();
        host.EndViewportInteraction();

        using var reference = Host(document, viewport, scale);
        reference.Render(CadRenderInvalidation.Full);
        var expected = reference.CaptureBackBufferPixels();
        var different = CountDifferentPixels(expected, preview);
        Assert.True(different <= expected.Length / 4 / 200, $"{different} pixels differ at scale {scale}.");
    }

    [Theory]
    [InlineData(1.25, 160.8, 120.8, 201, 151)]
    [InlineData(1.5, 482 / 3.0, 361 / 3.0, 241, 181)]
    [InlineData(1.0, 160.4, 120.6, 161, 121)]
    [Trait("Category", "WindowsIntegration")]
    public void SurfaceHasExactlyThePixelsOfAFractionalLayoutSize(
        double scale, double width, double height, int pixelWidth, int pixelHeight)
    {
        // Layout rounds a control to whole pixels, so at 125% it is often a fraction of a DIP wide. Its
        // surface must have exactly the pixels it covers: one more would be resampled into it and blur.
        var source = new ImageSource();
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(source);
        host.SetSize(width, height, scale);
        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        viewport.SetView(1, new(80, 60));
        host.SetScene(Lines(10), viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        host.Render(CadRenderInvalidation.Full);
        host.Render(CadRenderInvalidation.FromScreenRect(new CadScreenRect(150, 110, 11, 11)), baseSceneChanged: false);

        Assert.Equal(((int)Math.Ceiling(width), (int)Math.Ceiling(height)), (host.TargetWidth, host.TargetHeight));
        Assert.Equal((pixelWidth, pixelHeight), (host.TargetPixelWidth, host.TargetPixelHeight));
        Assert.Equal((pixelWidth, pixelHeight), (source.SurfaceWidth, source.SurfaceHeight));
        Assert.Equal(pixelWidth * pixelHeight * 4, host.CaptureBackBufferPixels().Length);
        var dirty = Assert.Single(source.LastDirtyRects!);
        Assert.True(dirty.X + dirty.Width <= pixelWidth && dirty.Y + dirty.Height <= pixelHeight);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [Trait("Category", "WindowsIntegration")]
    public void PartialFramesThroughASelectionMatchAFullRedraw(double scale)
    {
        // Around a selection the tiles are cut away and the region is redrawn, clipped to the dirty area. The
        // dirty rectangle's left edge (11 DIPs) falls inside a physical pixel; that pixel is cleared, so the
        // redrawn area must include it too, or the selected line shows a one-pixel gap.
        var document = Lines(1400);
        var selected = document.AddLine(new(-75, 40), new(-40, 30));
        var viewport = Viewport(Width, Height);
        using var host = Host(document, viewport, scale);
        Prepare(host);
        var handles = new CadHandleScene();
        handles.Replace([new CadSelectionEntityReference(selected.Id, selected.Bounds, CadVectorD.Zero,
            new(CadColor.FromRgb(30, 200, 255), CadColor.Transparent, Size: 0, StrokeWidth: 3))]);
        host.SetHandleScene(handles);
        host.Render(CadRenderInvalidation.Full);
        var full = host.CaptureBackBufferPixels();
        Assert.True(host.RenderStatistics.TileReplayCount > 0);

        host.Render(CadRenderInvalidation.FromScreenRect(new CadScreenRect(11, 13, 23, 21)));
        Assert.Equal(full, host.CaptureBackBufferPixels());
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [Trait("Category", "WindowsIntegration")]
    public void HatchTilesAreRasterizedAtPhysicalResolution(double scale)
    {
        // A tile rasterized at 96 DPI and stretched would spread each line over several soft pixels.
        static CadDocument Hatched(CadHatchLineDefinition line)
        {
            var document = CadDocument.Create("hatch");
            document.GetLayer(LayerId.Default).SetColor(CadColor.Transparent);
            var pattern = document.CreateHatchPattern("pattern", [line]);
            var fill = document.CreateHatchFillStyle("fill", pattern, CadColor.Green);
            document.AddPolyline([new(-60, -45), new(60, -45), new(60, 45), new(-60, 45)], true, fillStyleId: fill);
            return document;
        }

        byte[] Render(CadDocument document, double renderScale, out CadRenderStatistics statistics)
        {
            using var host = Host(document, Viewport(Width, Height), renderScale, antialiasing: true);
            host.Render(CadRenderInvalidation.Full);
            statistics = host.RenderStatistics;
            return host.CaptureBackBufferPixels();
        }

        CadHatchLineDefinition solid = new(45, default, new(0, 6));
        var tiled = Render(Hatched(solid), scale, out var tiledStatistics);
        Render(Hatched(solid), 1.0, out var standardStatistics);
        // A dashed family with a gap far below a pixel draws the same lines through the line path.
        var drawn = Render(Hatched(new(45, default, new(0, 6), [1000, -1e-4])), scale, out var drawnStatistics);
        Assert.True(tiledStatistics.HatchTileCacheBytes > 0);
        Assert.Equal(0, drawnStatistics.HatchTileCacheBytes);
        // The tile holds scale x scale as many pixels as at 96 DPI.
        var pixelRatio = tiledStatistics.HatchTileCacheBytes / (double)standardStatistics.HatchTileCacheBytes;
        Assert.True(Math.Abs(pixelRatio / (scale * scale) - 1) < 0.3, $"Tile pixel ratio {pixelRatio:F2} at scale {scale}.");
        // Lines stay one DIP wide, as on the line path: same ink.
        long tiledInk = 0, drawnInk = 0;
        for (var i = 1; i < tiled.Length; i += 4)
        {
            tiledInk += tiled[i];
            drawnInk += drawn[i];
        }
        var inkRatio = tiledInk / (double)drawnInk;
        Assert.True(inkRatio is > 0.8 and < 1.25, $"Ink ratio {inkRatio:F3}.");
    }

    private static CadDocument Lines(int count, double spread = 150)
    {
        var document = CadDocument.Create("High DPI");
        document.GetLayer(LayerId.Default).SetColor(CadColor.White);
        var random = new Random(11);
        for (var i = 0; i < count; i++)
        {
            var start = new CadPointD(random.NextDouble() * spread - spread / 2, random.NextDouble() * spread * 110 / 150 - spread * 55 / 150);
            var angle = random.NextDouble() * Math.PI * 2;
            var length = 2 + random.NextDouble() * 18;
            document.AddLine(start, start + new CadVectorD(Math.Cos(angle), Math.Sin(angle)) * length);
        }
        document.AddText("Ag", new(-60, 40), 9);
        return document;
    }

    private static CadViewport Viewport(int width, int height)
    {
        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        // Whole DIPs that are also whole physical pixels at every tested scale.
        viewport.SetView(1, new(80, 60));
        return viewport;
    }

    /// <summary>A small X, so a move dirties two small regions and the host draws a partial frame.</summary>
    private static IReadOnlyList<CadTransientItem> Marker(CadPointD center, CadTransientStyle style) =>
    [
        new CadTransientLine(new(center.X - 7, center.Y - 7), new(center.X + 7, center.Y + 7), style),
        new CadTransientLine(new(center.X - 7, center.Y + 7), new(center.X + 7, center.Y - 7), style)
    ];

    private static CadRenderInvalidation CrossDamage(CadViewport viewport, CadPointD center)
    {
        const int padding = 12;
        var screen = viewport.WorldToScreen(center);
        var x = (int)Math.Round(screen.X);
        var y = (int)Math.Round(screen.Y);
        return CadRenderInvalidation.FromScreenRectsPreservingCoverage(
        [
            new CadScreenRect(x - padding - 7, y - padding - 7, (padding + 7) * 2, (padding + 7) * 2)
        ]);
    }

    /// <summary>
    /// Resampled tiles smear each one-pixel line over two dimmer pixels: most fully lit pixels disappear and many
    /// differ clearly. Tiles drawn 1:1 keep them; replayed chunks may still differ from direct drawing in a few
    /// antialiased edge pixels, which is why this does not demand identical frames.
    /// </summary>
    private static void AssertNotResampled(byte[] immediate, byte[] tiled, string view)
    {
        int Lit(byte[] pixels) { var lit = 0; for (var i = 0; i < pixels.Length; i += 4) if (pixels[i] > 200) lit++; return lit; }
        var litRatio = Lit(tiled) / (double)Lit(immediate);
        var different = 0;
        for (var i = 0; i < immediate.Length; i += 4)
            if (Math.Abs(immediate[i] - tiled[i]) > 24)
                different++;
        Assert.True(litRatio is > 0.9 and < 1.2, $"Lit pixels {litRatio:P0} of direct drawing ({view}).");
        Assert.True(different <= immediate.Length / 4 / 20, $"{different} pixels differ clearly ({view}).");
    }

    private static int CountDifferentPixels(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        var different = 0;
        for (var i = 0; i < expected.Length; i += 4)
            if (Math.Abs(expected[i] - actual[i]) > 8 ||
                Math.Abs(expected[i + 1] - actual[i + 1]) > 8 ||
                Math.Abs(expected[i + 2] - actual[i + 2]) > 8)
                different++;
        return different;
    }

    private static CadRenderOptions Options(bool antialiasing = false) => new()
    {
        DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
        IsAntialiasingEnabled = antialiasing, IsTextAntialiasingEnabled = false, IsLevelOfDetailEnabled = false,
        EnableGeometryRealizations = false
    };

    private static Direct2DImageRenderHost Host(CadDocument document, CadViewport viewport, double scale, bool antialiasing = false)
    {
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height, scale);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(Options(antialiasing));
        return host;
    }

    private static void Prepare(Direct2DImageRenderHost host)
    {
        var pending = true;
        for (var step = 0; step < 2000 && pending; step++)
        {
            pending = host.PrepareRenderCacheStep();
            if (pending) Thread.Sleep(1);
        }
        Assert.False(pending);
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth { get; private set; } = Width;
        public int SurfaceHeight { get; private set; } = Height;
        public IReadOnlyList<IntRect>? LastDirtyRects { get; private set; }
        public void SetSize(int width, int height) => (SurfaceWidth, SurfaceHeight) = (width, height);
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null)
        {
            presentAction();
            LastDirtyRects = dirtyRects?.ToArray();
        }
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
