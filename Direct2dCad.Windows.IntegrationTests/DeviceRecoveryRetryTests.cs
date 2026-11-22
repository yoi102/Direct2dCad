using System.Diagnostics;
using System.Reflection;
using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class DeviceRecoveryRetryTests
{
    [Fact]
    public void ADeviceThatCannotBeRecreatedAtOnceIsRetriedUntilDrawingResumes()
    {
        // Right after a driver reset the new device can fail to be created. The host must keep the view
        // recoverable and retry, instead of staying blank until the application restarts.
        var loseDevice = false;
        using var host = new Direct2DImageRenderHost(context =>
            loseDevice ? Vortice.Direct2D1.ResultCode.RecreateTarget : context.EndDraw());
        var imageSource = new CountingImageSource();
        host.AttachImageSource(imageSource);
        host.SetSize(64, 64);
        var document = CadDocument.Create("Device recovery");
        document.AddLine(new(-20, -20), new(20, 20));
        var viewport = new CadViewport();
        viewport.SetSize(64, 64);
        viewport.SetView(1, new(32, 32));
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false });
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(1, imageSource.PresentCount);

        var target = (ImageSourceDirect2DResource)typeof(Direct2DImageRenderHost)
            .GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(host)!;
        var deviceAvailable = false;
        target.FailDeviceCreationForTesting = () => !deviceAvailable;
        loseDevice = true;
        host.Render(CadRenderInvalidation.Full);
        loseDevice = false;

        Assert.True(target.NeedsDeviceRecovery);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(1, imageSource.PresentCount);
        Assert.True(host.PrepareRenderCacheStep());
        Assert.True(host.IsRenderCachePreparationWaiting);

        deviceAvailable = true;
        var watch = Stopwatch.StartNew();
        while (target.NeedsDeviceRecovery || host.PrepareRenderCacheStep())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "The device was not recovered.");
            Thread.Sleep(20);
            host.PrepareRenderCacheStep();
        }

        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(2, imageSource.PresentCount);
        Assert.Contains(host.CaptureBackBufferPixels().Where((_, index) => index % 4 != 3), value => value > 0);
    }

    [Fact]
    public void ResizingWhileTheDeviceIsStillLostTakesEffectOnRecovery()
    {
        // Docking a laptop resets the driver and changes the window size and DPI at the same moment. With no
        // device to create a surface on, the new size must be kept for recovery instead of throwing out of
        // the window's size or DPI handler.
        var loseDevice = false;
        using var host = new Direct2DImageRenderHost(context =>
            loseDevice ? Vortice.Direct2D1.ResultCode.RecreateTarget : context.EndDraw());
        host.AttachImageSource(new CountingImageSource());
        host.SetSize(64, 64);
        var document = CadDocument.Create("Device recovery resize");
        document.AddLine(new(-20, -20), new(20, 20));
        var viewport = new CadViewport();
        viewport.SetSize(64, 64);
        viewport.SetView(1, new(32, 32));
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false });
        host.Render(CadRenderInvalidation.Full);

        var target = (ImageSourceDirect2DResource)typeof(Direct2DImageRenderHost)
            .GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(host)!;
        var deviceAvailable = false;
        target.FailDeviceCreationForTesting = () => !deviceAvailable;
        loseDevice = true;
        host.Render(CadRenderInvalidation.Full);
        loseDevice = false;
        Assert.True(target.NeedsDeviceRecovery);

        viewport.SetSize(96, 80);
        host.SetSize(96, 80, 1.5);
        host.SetSize(96, 80);

        deviceAvailable = true;
        var watch = Stopwatch.StartNew();
        while (target.NeedsDeviceRecovery || host.PrepareRenderCacheStep())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "The device was not recovered.");
            Thread.Sleep(20);
            host.PrepareRenderCacheStep();
        }

        host.Render(CadRenderInvalidation.Full);
        Assert.Equal((96, 80), (host.TargetWidth, host.TargetHeight));
        Assert.Equal((144, 120), (host.TargetPixelWidth, host.TargetPixelHeight));
        Assert.Equal(144 * 120 * 4, host.CaptureBackBufferPixels().Length);
    }

    private sealed class CountingImageSource : ID3D11ImageSource
    {
        public int PresentCount { get; private set; }
        public int SurfaceWidth => 64;
        public int SurfaceHeight => 64;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null)
        {
            presentAction();
            PresentCount++;
        }
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
