using System.Collections.Concurrent;
using System.Diagnostics;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using SharpGen.Runtime;
using Vortice.Mathematics;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The snapshot and base-scene caches used to swallow every exception and report "no snapshot", so a
/// coding defect looked like a lost device and was quietly retried every frame. Only native graphics
/// failures may fall back now; anything else is logged and reaches the caller.
/// </summary>
[Collection(TraceCaptureCollection.Name)]
public sealed class RenderFailureReviewTests
{
    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void ADefectWhileCapturingTheBaseSceneIsLoggedAndNotSwallowed()
    {
        using var target = CreateDrawnTarget();
        var marker = $"base scene defect {Guid.NewGuid():N}";
        target.BeforeSnapshotCopyForTesting = () => throw new InvalidOperationException(marker);
        using var trace = new TraceCapture();

        var error = Assert.Throws<InvalidOperationException>(() => target.CaptureBaseScene(null));

        Assert.Equal(marker, error.Message);
        Assert.False(target.HasBaseSceneSnapshot);
        Assert.Contains(trace.Messages, message => message.Contains(marker, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void ADefectWhileRestoringTheBaseSceneOrCapturingASnapshotIsNotSwallowed()
    {
        using var target = CreateDrawnTarget();
        Assert.True(target.CaptureBaseScene(null));
        target.BeforeSnapshotCopyForTesting = () => throw new InvalidOperationException("restore defect");

        Assert.Throws<InvalidOperationException>(() => target.RestoreBaseScene(null));
        Assert.False(target.HasBaseSceneSnapshot);
        Assert.Throws<InvalidOperationException>(() => target.CaptureFrameSnapshot());
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void ALostDeviceWhileCopyingStillFallsBackWithoutLogging()
    {
        using var target = CreateDrawnTarget();
        target.BeforeSnapshotCopyForTesting = () => throw new SharpGenException(Vortice.DXGI.ResultCode.DeviceRemoved);
        using var trace = new TraceCapture();

        Assert.False(target.CaptureBaseScene(null));
        Assert.False(target.CaptureFrameSnapshot());

        Assert.False(target.HasBaseSceneSnapshot);
        Assert.DoesNotContain(trace.Messages, message => message.Contains("Direct2D", StringComparison.Ordinal));
        target.BeforeSnapshotCopyForTesting = null;
        Assert.True(target.CaptureBaseScene(null));
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void ReleaseStepsLogDefectsButKeepDeviceLossQuiet()
    {
        var marker = $"release defect {Guid.NewGuid():N}";
        using var trace = new TraceCapture();

        Direct2DFailureFilter.Release(marker, static text => throw new InvalidOperationException(text), "test release");
        Direct2DFailureFilter.Release(0, static _ => throw new SharpGenException(Vortice.DXGI.ResultCode.DeviceReset), "quiet release");
        Direct2DFailureFilter.Release(0, static _ => throw new ObjectDisposedException("slot"), "quiet release");

        Assert.Contains(trace.Messages, message => message.Contains(marker, StringComparison.Ordinal));
        Assert.DoesNotContain(trace.Messages, message => message.Contains("quiet release", StringComparison.Ordinal));
        Assert.False(Direct2DFailureFilter.IsGraphicsFailure(new NullReferenceException(), "test"));
        Assert.True(Direct2DFailureFilter.IsGraphicsFailure(new SharpGenException(Vortice.DXGI.ResultCode.DeviceRemoved), "test"));
    }

    private static ImageSourceDirect2DResource CreateDrawnTarget()
    {
        var target = new ImageSourceDirect2DResource();
        target.SetTarget(new RecordingImageSource(96, 64));
        target.DrawFrame(context => context.Clear(new Color4(0.1f, 0.2f, 0.3f, 1.0f)));
        return target;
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

    private sealed class RecordingImageSource(int width, int height) : ID3D11ImageSource
    {
        public int SurfaceWidth { get; private set; } = width;
        public int SurfaceHeight { get; private set; } = height;
        public void SetSize(int width, int height) { SurfaceWidth = width; SurfaceHeight = height; }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TraceCaptureCollection
{
    public const string Name = "Render failure trace capture";
}
