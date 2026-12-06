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
