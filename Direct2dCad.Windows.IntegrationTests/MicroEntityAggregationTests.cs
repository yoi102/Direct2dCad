using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Handles;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class MicroEntityAggregationTests
{
    private const int Width = 240;
    private const int Height = 200;
    private static readonly CadScreenRect Region = new(60, 50, 100, 80);

    [Fact]
    public void PartialRedrawsOfAnAggregatedViewKeepItsDensity()
    {
        // A full frame drawn directly draws one sub-pixel entity per 2-pixel cell; partial redraws drew them all,
        // leaving a denser patch until the next full frame.
        var (document, _) = Dust();
        using var host = Host(document);
        host.Render(CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.MicroEntityCandidateCount > host.RenderStatistics.MicroEntityRepresentativeCount,
            $"full frame not aggregated: {host.RenderStatistics.MicroEntityCandidateCount} candidates, {host.RenderStatistics.MicroEntityRepresentativeCount} drawn");
        var full = host.CaptureBackBufferPixels();

        host.Render(CadRenderInvalidation.FromScreenRect(Region));

        var different = CountDifferent(full, host.CaptureBackBufferPixels(), Region, exclude: null);
        Assert.True(different <= Region.Width * Region.Height / 200, $"{different} pixels differ");
    }

    [Fact]
    public void ASelectionKeepsTheDensityOfAnAggregatedView()
    {
        // Frames with a selection draw entity by entity and did not aggregate at all, so selecting one entity
        // changed the density of the whole view, and regions redrawn while it stayed selected did too.
        var (document, selected) = Dust();
        using var host = Host(document);
        host.Render(CadRenderInvalidation.Full);
        var full = host.CaptureBackBufferPixels();

        var handles = new CadHandleScene();
        handles.Replace([new CadSelectionEntityReference(selected.Id, selected.Bounds, default,
            new CadHandleStyle(CadColor.Red, CadColor.Red))]);
        host.SetHandleScene(handles);
        host.Render(CadRenderInvalidation.FromScreenRect(Region));
        var withSelection = host.CaptureBackBufferPixels();

        // The selected entity is at screen (110, 90); only its neighbourhood may change.
        var exclude = new CadScreenRect(100, 80, 20, 20);
        var different = CountDifferent(full, withSelection, Region, exclude);
        Assert.True(different <= Region.Width * Region.Height / 200, $"{different} pixels differ after selecting");

        host.Render(CadRenderInvalidation.FromScreenRect(Region));
        different = CountDifferent(withSelection, host.CaptureBackBufferPixels(), Region, exclude: null);
        Assert.True(different <= Region.Width * Region.Height / 200, $"{different} pixels differ in a redrawn region");
    }

    private static (CadDocument Document, Db.Data.Entities.CadLine Selected) Dust()
    {
        var document = CadDocument.Create("Dust");
        var random = new Random(11);
        for (var index = 0; index < 20_000; index++)
        {
            var x = random.NextDouble() * Width;
            var y = random.NextDouble() * Height;
            document.AddLine(new CadPointD(x, y), new CadPointD(x + 0.2, y + 0.1));
        }
        var selected = document.AddLine(new CadPointD(110, 110), new CadPointD(110.2, 110.1));
        return (document, selected);
    }

    [Fact]
    public void RegionsRedrawnAfterAParallelFrameKeepItsDensity()
    {
        // Parallel workers draw full frames without aggregation, but the flag left by an earlier aggregated frame
        // (with a selection, which is never drawn in parallel) made the next redrawn region aggregate: a lighter
        // patch.
        var (document, selected) = Dust();
        using var host = Host(document, parallel: true);
        var handles = new CadHandleScene();
        handles.Replace([new CadSelectionEntityReference(selected.Id, selected.Bounds, default,
            new CadHandleStyle(CadColor.Red, CadColor.Red))]);
        host.SetHandleScene(handles);
        host.Render(CadRenderInvalidation.Full);
        host.SetHandleScene(new CadHandleScene());
        host.Render(CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.ParallelFrameCount > 0, "the frame was not drawn in parallel");
        var full = host.CaptureBackBufferPixels();

        host.SetRenderOptions(Options(parallel: false));
        host.Render(CadRenderInvalidation.FromScreenRect(Region));

        var different = CountDifferent(full, host.CaptureBackBufferPixels(), Region, exclude: null);
        Assert.True(different <= Region.Width * Region.Height / 200, $"{different} pixels differ");
    }

    private static Direct2DImageRenderHost Host(CadDocument document, bool parallel = false)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1, new CadPointD(0, Height));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(Options(parallel));
        return host;
    }

    private static CadRenderOptions Options(bool parallel) => new()
    {
        DrawGrid = false,
        DrawOrigin = false,
        DrawGripHandles = false,
        IsAntialiasingEnabled = false,
        IsLevelOfDetailEnabled = true,
        IsParallelRenderingEnabled = parallel,
        ParallelRenderingWorkerCount = 2,
        ParallelRenderingEntityThreshold = 2
    };

    private static int CountDifferent(byte[] expected, byte[] actual, CadScreenRect region, CadScreenRect? exclude)
    {
        var count = 0;
        for (var y = region.Y; y < region.Y + region.Height; y++)
        {
            for (var x = region.X; x < region.X + region.Width; x++)
            {
                if (exclude is { } skip && x >= skip.X && x < skip.X + skip.Width && y >= skip.Y && y < skip.Y + skip.Height)
                    continue;
                var index = (y * Width + x) * 4;
                if (Math.Abs(expected[index] - actual[index]) > 8 ||
                    Math.Abs(expected[index + 1] - actual[index + 1]) > 8 ||
                    Math.Abs(expected[index + 2] - actual[index + 2]) > 8)
                {
                    count++;
                }
            }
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
