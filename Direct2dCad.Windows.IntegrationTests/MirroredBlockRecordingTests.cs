using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Collection("Native zoom pixel comparisons")]
public sealed class MirroredBlockRecordingTests
{
    [Theory]
    [InlineData(2.0)]
    [InlineData(0.5)]
    public void MirroredBlockLinesKeepTheirWidthInRecordedContent(double zoom)
    {
        // Lines drawn straight to a surface under the mirrored view are stroked in device space. A recording
        // made under a mirrored block transform must not take that path: the recording is replayed under a
        // view transform it does not know, so a device-space width would be off by the zoom. The definition's
        // content sits far from its own origin, which keeps it out of the definition cache, so its children
        // are drawn directly into the chunk recordings.
        var document = CadDocument.Create("Mirrored block");
        var definition = document.CreateBlockDefinition("Tick", new(1_000_000, 1_000_000));
        var tick = document.AddLine(new(1_000_000 - 3, 1_000_000 - 2), new(1_000_000 + 3, 1_000_000 + 2));
        tick.SetLineWeight(new CadLineWeight(1.5));
        document.MoveEntityToBlock(tick.Id, definition);
        for (var i = 0; i < 1_200; i++)
            document.AddBlockReference(definition, new(i % 40 * 8, i / 40 * 8), scaleX: i % 2 == 0 ? -1 : 1);
        // Hiding an entity no chunk depends on sends the frame through the chunk replay path.
        var unused = document.CreateBlockDefinition("Unused", CadPointD.Origin);
        var hidden = document.AddLine(CadPointD.Origin, new(1, 1));
        document.MoveEntityToBlock(hidden.Id, unused);

        using var cached = CreateHost(document, zoom, hidden.Id);
        using var immediate = CreateHost(document, zoom, hidden.Id);
        var watch = Stopwatch.StartNew();
        while (cached.PrepareRenderCacheStep())
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("The caches did not become ready.");
        cached.Render(CadRenderInvalidation.Full);
        immediate.Render(CadRenderInvalidation.Full);

        Assert.True(cached.RenderStatistics.CommandListReplayCount > 0);
        Assert.Equal(0, immediate.RenderStatistics.CommandListReplayCount);
        Assert.Equal(immediate.CaptureBackBufferPixels(), cached.CaptureBackBufferPixels());
    }

    private static Direct2DImageRenderHost CreateHost(CadDocument document, double zoom, Db.EntityId hidden)
    {
        var viewport = new CadViewport();
        viewport.SetSize(256, 256);
        viewport.SetView(zoom, new(128 - 160 * zoom, 128 + 120 * zoom));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(256, 256);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
            IsAntialiasingEnabled = false, IsLevelOfDetailEnabled = false, EnableGeometryRealizations = false,
            KeepStrokeWidthScreenConstant = true, HiddenEntityIds = new HashSet<Db.EntityId> { hidden }
        });
        return host;
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => 256;
        public int SurfaceHeight => 256;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
