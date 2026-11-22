using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class RenderHostNativeLifetimeTests
{
    [Fact]
    public void DisposingAHostAfterEveryRetainedRecorderRanReleasesItsDevice()
    {
        // Each recorder saves and restores the context target. Any reference left on the target keeps the
        // whole device, with every texture and cache on it, alive after the document closes.
        var document = CadDocument.Create("Native lifetime");
        var definition = document.CreateBlockDefinition("Mark", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(-.4, -.4), new(.4, .4)).Id, definition);
        var lines = new List<CadLine>();
        for (var i = 0; i < 1200; i++)
        {
            if (i % 4 == 0)
                document.AddBlockReference(definition, new(i % 40 + .5, i / 40 + .5));
            else
                lines.Add(document.AddLine(new(i % 40, i / 40), new(i % 40 + .5, i / 40 + .3)));
        }

        var viewport = new CadViewport();
        viewport.SetSize(96, 96);
        viewport.SetView(1, new(48 - 20, 48 + 15));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(96, 96);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
            IsBackgroundChunkRecordingEnabled = false
        });
        var transient = new CadTransientScene();
        transient.Replace([new CadTransientGroup(
            lines.Take(300).Select(line => (CadTransientItem)new CadTransientEntityReference(line.Id, default, CadTransientStyle.Construction)).ToArray(),
            CadMatrixD.CreateTranslation(1, 1))]);
        host.SetTransientScene(transient);

        var watch = Stopwatch.StartNew();
        while (host.PrepareRenderCacheStep())
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("The render caches did not become ready.");
        host.Render(CadRenderInvalidation.Full);
        var statistics = host.RenderStatistics;
        Assert.True(statistics.SceneTileCacheBytes > 0, "tile recorder did not run");
        Assert.True(statistics.CommandListCacheBytes > 0, "chunk recorder did not run");
        Assert.True(statistics.BlockDefinitionCacheBytes > 0, "block definition recorder did not run");
        Assert.True(statistics.TransientGroupCacheBytes > 0, "transient group recorder did not run");

        var target = (ImageSourceDirect2DResource)typeof(Direct2DImageRenderHost)
            .GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(host)!;
        // Hold one reference of our own on the raw device; the host's wrappers are disposed with it.
        var device = target.D3DDevice!.NativePointer;
        Marshal.AddRef(device);
        host.Dispose();
        Assert.Equal(0, Marshal.Release(device));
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
