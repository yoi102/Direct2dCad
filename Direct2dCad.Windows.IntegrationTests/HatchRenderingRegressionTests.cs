using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Collection("Native zoom pixel comparisons")]
public sealed class HatchRenderingRegressionTests
{
    private const int Size = 160;

    // A solid 45-degree family is what ANSI31 is. A 1000-unit dash with a gap far below a pixel draws the same
    // lines, but dashed diagonal families cannot be tiled, so it takes the line-drawing path.
    private static readonly CadHatchLineDefinition SolidDiagonal = new(45, default, new(0, 4));
    private static readonly CadHatchLineDefinition DashedDiagonal = new(45, default, new(0, 4), [1000, -1e-4]);

    [Theory]
    [InlineData(45, 2.0)]
    [InlineData(135, 1.0)]
    [InlineData(30, 1.5)]
    [Trait("Category", "WindowsIntegration")]
    public void DiagonalHatchUsesTheTileCacheAndMatchesTheLineDrawnFill(double angle, double zoom)
    {
        var tiled = Render(Hatched(new(angle, default, new(0, 4))), zoom, out var tiledStatistics);
        var drawn = Render(Hatched(new(angle, default, new(0, 4), [1000, -1e-4])), zoom, out var drawnStatistics);

        Assert.True(tiledStatistics.HatchTileCacheBytes > 0, "A solid diagonal family must be tiled.");
        Assert.Equal(0, drawnStatistics.HatchTileCacheBytes);
        AssertSameLines(drawn, tiled);
    }

    [Theory]
    [InlineData(45, 2.0)]
    [InlineData(135, 1.5)]
    [Trait("Category", "WindowsIntegration")]
    public void DashedDiagonalHatchUsesTheTileCacheAndMatchesTheLineDrawnFill(double angle, double zoom)
    {
        // A dashed 45-degree family whose spacing is its dash period times sqrt(2)/2 repeats every period * 0.707
        // horizontally and every spacing vertically. A gap longer by a ten-thousandth breaks that period (so the
        // fill takes the line path) without visibly moving any dash.
        var spacing = 6 * Math.Sqrt(2) / 2;
        var tiled = Render(Hatched(new(angle, default, new(0, spacing), [4, -2])), zoom, out var tiledStatistics);
        var drawn = Render(Hatched(new(angle, default, new(0, spacing), [4, -2.0001])), zoom, out var drawnStatistics);

        Assert.True(tiledStatistics.HatchTileCacheBytes > 0, "A dashed diagonal family with a lattice period must be tiled.");
        Assert.Equal(0, drawnStatistics.HatchTileCacheBytes);
        AssertSameLines(drawn, tiled);
    }

    [Theory]
    [InlineData(4.0)]
    [InlineData(0.5)]
    [Trait("Category", "WindowsIntegration")]
    public void ScaledBlockHatchDrawsOnePixelLinesOnBothPaths(double referenceScale)
    {
        // The line-drawing path used to size lines by the view zoom alone, so a block scaled by four drew
        // four-pixel lines while the tile path, which uses the full transform, drew one-pixel lines.
        CadDocument Document(CadHatchLineDefinition line)
        {
            var document = Blank();
            var pattern = document.CreateHatchPattern("pattern", [line]);
            var fill = document.CreateHatchFillStyle("fill", pattern, CadColor.Green, hatchScale: 1 / referenceScale);
            var definition = document.CreateBlockDefinition("Hatched", CadPointD.Origin);
            var size = 120 / referenceScale;
            var polyline = document.AddPolyline([new(0, 0), new(size, 0), new(size, size * .8), new(0, size * .8)], true, fillStyleId: fill);
            document.MoveEntityToBlock(polyline.Id, definition);
            document.AddBlockReference(definition, new(20, 20), scaleX: referenceScale, scaleY: referenceScale);
            return document;
        }

        var tiled = Render(Document(SolidDiagonal), 1, out var tiledStatistics, centered: false);
        var drawn = Render(Document(DashedDiagonal), 1, out _, centered: false);
        Assert.True(tiledStatistics.HatchTileCacheBytes > 0);
        AssertSameLines(drawn, tiled);
    }

    private static CadDocument Blank()
    {
        var document = CadDocument.Create("hatch");
        // Only the hatch lines should reach the image.
        document.GetLayer(LayerId.Default).SetColor(CadColor.Transparent);
        return document;
    }

    private static CadDocument Hatched(CadHatchLineDefinition line)
    {
        var document = Blank();
        var pattern = document.CreateHatchPattern("pattern", [line]);
        var fill = document.CreateHatchFillStyle("fill", pattern, CadColor.Green);
        document.AddPolyline([new(-60, -50), new(60, -50), new(60, 50), new(-60, 50)], true, fillStyleId: fill);
        return document;
    }

    private static byte[] Render(CadDocument document, double zoom, out CadRenderStatistics statistics, bool centered = true)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Size, Size);
        // Centered scenes sit around the world origin; the others start at it, in the bottom-left corner.
        viewport.SetView(zoom, centered ? new(Size / 2.0, Size / 2.0) : new(0, Size));
        using var host = Host(document, viewport);
        Prepare(host);
        host.Render(CadRenderInvalidation.Full);
        statistics = host.RenderStatistics;
        return host.CaptureBackBufferPixels();
    }

    /// <summary>
    /// Both paths antialias differently, so compare where lines are rather than exact values: total ink within
    /// 20%, and almost no pixel that one path paints strongly while the other leaves it empty.
    /// </summary>
    private static void AssertSameLines(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        long expectedInk = 0, actualInk = 0;
        int inked = 0, misplaced = 0;
        for (var i = 0; i < expected.Length; i += 4)
        {
            int e = expected[i + 1], a = actual[i + 1];
            expectedInk += e;
            actualInk += a;
            if (Math.Max(e, a) >= 64) inked++;
            if (e >= 160 && a < 16 || a >= 160 && e < 16) misplaced++;
        }

        Assert.True(expectedInk > 0 && inked > 500, $"Expected visible hatch lines (inked {inked}).");
        var ratio = actualInk / (double)expectedInk;
        Assert.True(ratio is > 0.8 and < 1.25, $"Ink ratio {ratio:F3} (expected {expectedInk}, actual {actualInk}).");
        Assert.True(misplaced <= inked * 0.03, $"{misplaced} of {inked} inked pixels misplaced.");
    }

    private static CadRenderOptions Options() => new()
    {
        DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
        IsAntialiasingEnabled = true, IsLevelOfDetailEnabled = false,
        EnableGeometryRealizations = false, IsBackgroundChunkRecordingEnabled = false
    };

    private static Direct2DImageRenderHost Host(CadDocument document, CadViewport viewport)
    {
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Size, Size);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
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
        public int SurfaceWidth => Size;
        public int SurfaceHeight => Size;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
