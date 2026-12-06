namespace Direct2dCad.Rendering.Direct2D.Hosting;

/// <summary>
/// When the render host may draw again after frames failed on a lost device. The first failure is retried at once,
/// as a recreated device usually draws. Each further consecutive failure (the device is recreated, but its frames keep
/// failing) waits <see cref="InitialDelay"/>, doubling up to <see cref="MaximumDelay"/>: the host used to recreate the
/// device and fail again in a tight loop. A frame that draws ends the wait. Times come from the caller's clock.
/// </summary>
internal sealed class Direct2DFrameFailureBackoff
{
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan MaximumDelay = TimeSpan.FromSeconds(5);
    private TimeSpan _retryAt;

    /// <summary>Failed frames since the last frame that drew.</summary>
    public int ConsecutiveFailures { get; private set; }

    /// <summary>How long the next frame waits after the last failure; zero while failures are retried at once.</summary>
    public TimeSpan Delay { get; private set; }

    /// <summary>Whether a frame must still wait at <paramref name="now"/>.</summary>
    public bool IsWaiting(TimeSpan now) => Delay > TimeSpan.Zero && now < _retryAt;

    /// <summary>Records a frame that failed at <paramref name="now"/>; returns the state it entered, if it changed.</summary>
    public Direct2DFrameFailureChange RecordFailure(TimeSpan now)
    {
        var wasWaiting = Delay > TimeSpan.Zero;
        ConsecutiveFailures++;
        Delay = ConsecutiveFailures == 1 ? TimeSpan.Zero
            : !wasWaiting ? InitialDelay
            : Delay * 2 < MaximumDelay ? Delay * 2 : MaximumDelay;
        _retryAt = now + Delay;
        if (ConsecutiveFailures == 1)
            return Direct2DFrameFailureChange.DeviceLost;
        return wasWaiting ? Direct2DFrameFailureChange.None : Direct2DFrameFailureChange.BackoffStarted;
    }

    /// <summary>Records a frame that drew; returns how many failed frames it ended (zero when none had failed).</summary>
    public int RecordSuccess()
    {
        var failures = ConsecutiveFailures;
        ConsecutiveFailures = 0;
        Delay = TimeSpan.Zero;
        _retryAt = TimeSpan.Zero;
        return failures;
    }
}

internal enum Direct2DFrameFailureChange
{
    None,
    /// <summary>The first failed frame: the device was lost.</summary>
    DeviceLost,
    /// <summary>The second consecutive failed frame: the next frames wait.</summary>
    BackoffStarted
}
