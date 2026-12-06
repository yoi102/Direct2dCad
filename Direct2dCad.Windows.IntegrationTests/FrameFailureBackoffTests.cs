using System.Collections.Concurrent;
using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// After a lost device was recreated, frames that kept failing on it were retried at once, recreating the device again
/// in a tight loop (the only wait was for a device that could not be created). The host now retries the first failure
/// at once, as before, then waits 250 ms, doubling up to 5 s, until a frame draws; it logs one line per change.
/// </summary>
[Collection(TraceCaptureCollection.Name)]
public sealed class FrameFailureBackoffTests
{
    private static readonly TimeSpan Start = TimeSpan.FromSeconds(100);

    [Fact]
    public void TheFirstFailureRetriesAtOnceThenTheWaitDoublesUpToItsCap()
    {
        var backoff = new Direct2DFrameFailureBackoff();

        Assert.Equal(Direct2DFrameFailureChange.DeviceLost, backoff.RecordFailure(Start));
        Assert.Equal(TimeSpan.Zero, backoff.Delay);
        Assert.False(backoff.IsWaiting(Start));

        Assert.Equal(Direct2DFrameFailureChange.BackoffStarted, backoff.RecordFailure(Start));
        Assert.Equal(TimeSpan.FromMilliseconds(250), backoff.Delay);
        Assert.True(backoff.IsWaiting(Start + TimeSpan.FromMilliseconds(249)));
        Assert.False(backoff.IsWaiting(Start + TimeSpan.FromMilliseconds(250)));

        var now = Start;
        var delays = new List<double>();
        for (var failure = 0; failure < 6; failure++)
        {
            now += backoff.Delay;
            Assert.Equal(Direct2DFrameFailureChange.None, backoff.RecordFailure(now));
            delays.Add(backoff.Delay.TotalMilliseconds);
            Assert.True(backoff.IsWaiting(now));
        }

        Assert.Equal(new double[] { 500, 1000, 2000, 4000, 5000, 5000 }, delays);
        Assert.Equal(8, backoff.ConsecutiveFailures);
    }

    [Fact]
    public void AFrameThatDrawsEndsTheWait()
    {
        var backoff = new Direct2DFrameFailureBackoff();
        Assert.Equal(0, backoff.RecordSuccess());
        backoff.RecordFailure(Start);
        backoff.RecordFailure(Start);
        backoff.RecordFailure(Start);

        Assert.Equal(3, backoff.RecordSuccess());

        Assert.False(backoff.IsWaiting(Start));
        Assert.Equal(TimeSpan.Zero, backoff.Delay);
        // The next loss starts over: retried at once.
        Assert.Equal(Direct2DFrameFailureChange.DeviceLost, backoff.RecordFailure(Start));
        Assert.False(backoff.IsWaiting(Start));
    }

    [Fact]
    public void ANewDeviceOrSurfaceStartsOverButItsFailuresStillCountForTheRecovery()
    {
        var backoff = new Direct2DFrameFailureBackoff();
        backoff.RecordFailure(Start);
        backoff.RecordFailure(Start);
        backoff.RecordFailure(Start);
        Assert.True(backoff.IsWaiting(Start));

        backoff.Reset();

        Assert.False(backoff.IsWaiting(Start));
        Assert.Equal(TimeSpan.Zero, backoff.Delay);
        Assert.Equal(Direct2DFrameFailureChange.DeviceLost, backoff.RecordFailure(Start));
        Assert.False(backoff.IsWaiting(Start));
        Assert.Equal(4, backoff.RecordSuccess());
    }

    [Fact]
    public void AResizedViewDrawsAtOnceButAFrameThatFailsAgainWaitsLonger()
    {
        var backoff = new Direct2DFrameFailureBackoff();
        backoff.RecordFailure(Start);
        backoff.RecordFailure(Start);
        backoff.RecordFailure(Start);
        Assert.Equal(TimeSpan.FromMilliseconds(500), backoff.Delay);

        backoff.EndWait();

        Assert.False(backoff.IsWaiting(Start));
        Assert.Equal(Direct2DFrameFailureChange.None, backoff.RecordFailure(Start));
        Assert.Equal(TimeSpan.FromMilliseconds(1000), backoff.Delay);
        Assert.True(backoff.IsWaiting(Start));
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void CachePreparationThatKeepsFailingOnARecreatedDeviceBacksOffWithTheFramesAndResumes()
    {
        using var host = new Direct2DImageRenderHost();
        var imageSource = new CountingImageSource();
        StartScene(host, imageSource);
        var failPreparation = true;
        var attempts = 0;
        host.BeforePrepareRenderCachesForTesting = () =>
        {
            attempts++;
            if (failPreparation)
                throw new SharpGen.Runtime.SharpGenException(Vortice.Direct2D1.ResultCode.RecreateTarget);
        };
        var deviceGeneration = host.Target.DeviceGeneration;
        using var trace = new TraceCapture();

        // The hosts' loop: steps until preparation is done or waits (or their 9 ms slice ends; here a step count, as
        // recreating a device can take longer than a slice).
        Assert.True(PrepareBatch(host, maximumSteps: 50));

        Assert.Equal(2, attempts); // The step and its immediate retry, as for frames; then the host waits.
        Assert.Equal(deviceGeneration + 2, host.Target.DeviceGeneration);
        Assert.True(host.IsRenderCachePreparationWaiting);
        // While waiting, a step neither prepares nor recreates the device, but stays pending, so it is not lost.
        Assert.True(host.PrepareRenderCacheStep());
        Assert.Equal(2, attempts);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(1, imageSource.PresentCount);

        failPreparation = false;
        Thread.Sleep(Direct2DFrameFailureBackoff.InitialDelay + TimeSpan.FromMilliseconds(50));
        var deadline = Stopwatch.StartNew();
        while (PrepareBatch(host, maximumSteps: 50) && deadline.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(5);
        Assert.True(attempts > 2);
        Assert.Equal(deviceGeneration + 2, host.Target.DeviceGeneration);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(2, imageSource.PresentCount);

        var lines = trace.Messages.Where(message => message.Contains("Rendering:", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines, line => line.Contains("graphics device was lost", StringComparison.Ordinal));
        Assert.Single(lines, line => line.Contains("keep failing", StringComparison.Ordinal));
        Assert.Single(lines, line => line.Contains("recovered", StringComparison.Ordinal) && line.Contains("2 failed frame", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void AResizedViewAReattachedSurfaceOrANewDeviceDrawsWithoutWaitingOutTheBackoff()
    {
        var failFrames = false;
        var endDraws = 0;
        using var host = new Direct2DImageRenderHost(context =>
        {
            endDraws++;
            return failFrames ? Vortice.Direct2D1.ResultCode.RecreateTarget : context.EndDraw();
        });
        var imageSource = new CountingImageSource();
        StartScene(host, imageSource);
        failFrames = true;
        endDraws = 0;
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(2, endDraws);
        Assert.True(host.IsRenderCachePreparationWaiting);

        // Resized: the frame is tried at once; failing again, it waits longer, without an immediate retry.
        host.SetSize(80, 80);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(3, endDraws);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(3, endDraws);

        // A reattached surface starts over: its first frame and the immediate retry of its failure.
        var reattached = new CountingImageSource();
        host.AttachImageSource(reattached);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(5, endDraws);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(5, endDraws);

        // So does a device that could not be created for a while: once it exists, its first failure is retried at once.
        var failDeviceCreation = true;
        host.Target.FailDeviceCreationForTesting = () => failDeviceCreation;
        Thread.Sleep(Direct2DFrameFailureBackoff.InitialDelay + TimeSpan.FromMilliseconds(50));
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(6, endDraws);
        Assert.True(host.Target.NeedsDeviceRecovery);
        failDeviceCreation = false;
        Thread.Sleep(2 * Direct2DFrameFailureBackoff.InitialDelay + TimeSpan.FromMilliseconds(50));
        host.Render(CadRenderInvalidation.Full);
        Assert.False(host.Target.NeedsDeviceRecovery);
        Assert.Equal(8, endDraws);

        // Resized while the new device's frames back off: drawn at once.
        failFrames = false;
        host.SetSize(72, 72);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(1, reattached.PresentCount);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(2, reattached.PresentCount);
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void APreviewThatKeepsFailingWhileFramesDrawBacksOffInsteadOfRecreatingTheDeviceAtEveryInput()
    {
        var failEndDraw = false;
        var failedEndDraws = 0;
        using var host = new Direct2DImageRenderHost(context =>
        {
            if (!failEndDraw) return context.EndDraw();
            failedEndDraws++;
            return Vortice.Direct2D1.ResultCode.RecreateTarget;
        });
        var imageSource = new CountingImageSource();
        var viewport = StartScene(host, imageSource);
        var deviceGeneration = host.Target.DeviceGeneration;
        using var trace = new TraceCapture();

        // A pointer move of a pan, as CadDocumentViewModel handles it: the snapshot preview, or a normal frame instead.
        bool Pan(bool failPreview)
        {
            host.BeginViewportInteraction();
            viewport.SetView(1, new(viewport.Offset.X + 2, viewport.Offset.Y));
            failEndDraw = failPreview;
            var previewed = host.RenderViewportInteractionPreview();
            failEndDraw = false;
            if (!previewed) host.Render(CadRenderInvalidation.Full);
            return previewed;
        }

        // The first failed preview and the next one recreate the device; every frame in between draws.
        Assert.False(Pan(failPreview: true));
        Assert.False(Pan(failPreview: true));
        Assert.Equal(2, failedEndDraws);
        Assert.Equal(deviceGeneration + 2, host.Target.DeviceGeneration);
        Assert.Equal(3, imageSource.PresentCount);
        // Then previews wait, and the pan is drawn with normal frames on the same device.
        for (var input = 0; input < 3; input++)
            Assert.False(Pan(failPreview: true));
        Assert.Equal(2, failedEndDraws);
        Assert.Equal(deviceGeneration + 2, host.Target.DeviceGeneration);
        Assert.Equal(6, imageSource.PresentCount);
        Assert.False(host.IsRenderCachePreparationWaiting);

        // After the wait one preview is tried; failing again, previews wait longer.
        Thread.Sleep(Direct2DFrameFailureBackoff.InitialDelay + TimeSpan.FromMilliseconds(50));
        Assert.False(Pan(failPreview: true));
        Assert.Equal(3, failedEndDraws);
        Assert.Equal(2 * Direct2DFrameFailureBackoff.InitialDelay, host.PreviewFailureBackoff.Delay);

        // A preview that draws ends the wait.
        Thread.Sleep(2 * Direct2DFrameFailureBackoff.InitialDelay + TimeSpan.FromMilliseconds(50));
        Assert.True(Pan(failPreview: false));
        Assert.Equal(0, host.PreviewFailureBackoff.ConsecutiveFailures);
        Assert.True(Pan(failPreview: false));

        var lines = trace.Messages.Where(message => message.Contains("Rendering:", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines, line => line.Contains("previews keep failing", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("frames keep failing", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void AFailedPreviewCountsAsAFailedFrameSoTheFrameAfterItWaitsWhenItFailsToo()
    {
        var failFrames = false;
        var endDraws = 0;
        using var host = new Direct2DImageRenderHost(context =>
        {
            endDraws++;
            return failFrames ? Vortice.Direct2D1.ResultCode.RecreateTarget : context.EndDraw();
        });
        var viewport = StartScene(host, new CountingImageSource());
        using var trace = new TraceCapture();
        Assert.True(host.BeginViewportInteraction());
        viewport.SetView(1, new(viewport.Offset.X + 2, viewport.Offset.Y));
        failFrames = true;
        endDraws = 0;

        Assert.False(host.RenderViewportInteractionPreview());
        host.Render(CadRenderInvalidation.Full);

        // The preview used up the immediate retry: the frame that fails after it is not retried at once but waits.
        Assert.Equal(2, endDraws);
        Assert.True(host.IsRenderCachePreparationWaiting);
        var lines = trace.Messages.Where(message => message.Contains("Rendering:", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines, line => line.Contains("graphics device was lost", StringComparison.Ordinal));
        Assert.Single(lines, line => line.Contains("frames keep failing", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void AnotherGraphicsModeStartsTheBackoffsOver()
    {
        var failFrames = false;
        using var host = new Direct2DImageRenderHost(context =>
            failFrames ? Vortice.Direct2D1.ResultCode.RecreateTarget : context.EndDraw());
        StartScene(host, new CountingImageSource());
        failFrames = true;
        host.Render(CadRenderInvalidation.Full);
        host.PreviewFailureBackoff.RecordFailure(Start);
        host.PreviewFailureBackoff.RecordFailure(Start);
        Assert.Equal(2, host.FrameFailureBackoff.ConsecutiveFailures);
        Assert.Equal(Direct2DFrameFailureBackoff.InitialDelay, host.FrameFailureBackoff.Delay);

        // The same mode keeps the device, and its failures.
        host.SetGraphicsDeviceMode(host.GraphicsDeviceMode);
        Assert.Equal(2, host.FrameFailureBackoff.ConsecutiveFailures);
        Assert.Equal(2, host.PreviewFailureBackoff.ConsecutiveFailures);

        // Another mode is another device. Creating it fails here, through the test seam, so the test does not depend
        // on the adapters of the machine (WARP is not available everywhere); the backoffs start over all the same.
        host.Target.FailDeviceCreationForTesting = () => true;
        Assert.Throws<InvalidOperationException>(() => host.SetGraphicsDeviceMode(CadGraphicsDeviceMode.Warp));
        Assert.Equal(CadGraphicsDeviceMode.Warp, host.GraphicsDeviceMode);
        Assert.Equal(0, host.FrameFailureBackoff.ConsecutiveFailures);
        Assert.Equal(TimeSpan.Zero, host.FrameFailureBackoff.Delay);
        Assert.Equal(0, host.PreviewFailureBackoff.ConsecutiveFailures);
        Assert.Equal(TimeSpan.Zero, host.PreviewFailureBackoff.Delay);
    }

    private static CadViewport StartScene(Direct2DImageRenderHost host, CountingImageSource imageSource)
    {
        host.AttachImageSource(imageSource);
        host.SetSize(64, 64);
        var document = CadDocument.Create("Frame failure backoff");
        document.AddLine(new(-20, -20), new(20, 20));
        var viewport = new CadViewport();
        viewport.SetSize(64, 64);
        viewport.SetView(1, new(32, 32));
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false });
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(1, imageSource.PresentCount);
        return viewport;
    }

    // CadCanvas.PrepareRenderCacheBatch and the Avalonia canvas's ScheduleCache loop.
    private static bool PrepareBatch(Direct2DImageRenderHost host, int maximumSteps)
    {
        var steps = 0;
        bool pending;
        do { pending = host.PrepareRenderCacheStep(); }
        while (pending && !host.IsRenderCachePreparationWaiting && ++steps < maximumSteps);
        return pending;
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void FramesThatKeepFailingOnARecreatedDeviceBackOffAndLogEachChangeOnce()
    {
        var failFrames = false;
        var endDraws = 0;
        using var host = new Direct2DImageRenderHost(context =>
        {
            endDraws++;
            return failFrames ? Vortice.Direct2D1.ResultCode.RecreateTarget : context.EndDraw();
        });
        var imageSource = new CountingImageSource();
        host.AttachImageSource(imageSource);
        host.SetSize(64, 64);
        var document = CadDocument.Create("Frame failure backoff");
        document.AddLine(new(-20, -20), new(20, 20));
        var viewport = new CadViewport();
        viewport.SetSize(64, 64);
        viewport.SetView(1, new(32, 32));
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false });
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(1, imageSource.PresentCount);
        using var trace = new TraceCapture();

        // Every recreation of the device succeeds, but every frame then fails on it.
        failFrames = true;
        endDraws = 0;
        host.Render(CadRenderInvalidation.Full);
        Assert.False(host.Target.NeedsDeviceRecovery);
        Assert.Equal(2, endDraws); // The frame and its immediate retry, as before.

        host.Render(CadRenderInvalidation.Full);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(2, endDraws);
        Assert.True(host.IsRenderCachePreparationWaiting);
        Assert.True(host.PrepareRenderCacheStep());

        Thread.Sleep(Direct2DFrameFailureBackoff.InitialDelay + TimeSpan.FromMilliseconds(50));
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(3, endDraws); // One frame, without an immediate retry while backing off.
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(3, endDraws);

        failFrames = false;
        Thread.Sleep(2 * Direct2DFrameFailureBackoff.InitialDelay + TimeSpan.FromMilliseconds(50));
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(2, imageSource.PresentCount);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(3, imageSource.PresentCount);

        var lines = trace.Messages.Where(message => message.Contains("Rendering:", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines, line => line.Contains("graphics device was lost", StringComparison.Ordinal));
        Assert.Single(lines, line => line.Contains("frames keep failing", StringComparison.Ordinal));
        Assert.Single(lines, line => line.Contains("recovered", StringComparison.Ordinal) && line.Contains("3 failed frame", StringComparison.Ordinal));
        Assert.Equal(3, lines.Length);
    }

    private sealed class TraceCapture : TraceListener
    {
        public TraceCapture() => Trace.Listeners.Add(this);

        public ConcurrentQueue<string> Messages { get; } = new();

        public override void Write(string? message) { if (message is not null) Messages.Enqueue(message); }

        public override void WriteLine(string? message) => Write(message);

        protected override void Dispose(bool disposing)
        {
            Trace.Listeners.Remove(this);
            base.Dispose(disposing);
        }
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
