namespace Direct2dCad.Rendering.Direct2D.Hosting;

/// <summary>
/// When the render host may draw again after frames failed on a lost device. The first failure is retried at once,
/// as a recreated device usually draws. Each further consecutive failure (the device is recreated, but its frames keep
/// failing) waits <see cref="InitialDelay"/>, doubling up to <see cref="MaximumDelay"/>: the host used to recreate the
/// device and fail again in a tight loop. A frame that draws ends the wait. Cache preparation that fails on the device
/// counts as a failed frame, and so does a view preview, which the host also counts in a second instance for previews
/// alone. A new device, image surface or graphics mode starts over (<see cref="Reset"/>), and a resized view is drawn
/// at once (<see cref="EndWait"/>). Times come from the caller's clock.
/// </summary>
internal sealed class Direct2DFrameFailureBackoff
{
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan MaximumDelay = TimeSpan.FromSeconds(5);
    private TimeSpan _retryAt;
    private int _failuresSinceDraw;

    /// <summary>Failed frames since the last frame that drew or the last <see cref="Reset"/>.</summary>
    public int ConsecutiveFailures { get; private set; }

    /// <summary>How long the next frame waits after the last failure; zero while failures are retried at once.</summary>
    public TimeSpan Delay { get; private set; }

    /// <summary>Whether a frame must still wait at <paramref name="now"/>.</summary>
    public bool IsWaiting(TimeSpan now) => Delay > TimeSpan.Zero && now < _retryAt;

    /// <summary>Records a frame that failed at <paramref name="now"/>; returns the state it entered, if it changed.</summary>
    public Direct2DFrameFailureChange RecordFailure(TimeSpan now)
    {
        var wasWaiting = Delay > TimeSpan.Zero;
        _failuresSinceDraw++;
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
        var failures = _failuresSinceDraw;
        _failuresSinceDraw = 0;
        Reset();
        return failures;
    }

    /// <summary>
    /// Starts over on a new device or image surface, which the old one's failures say nothing about: its first failure
    /// is retried at once again. The failures still count in what <see cref="RecordSuccess"/> returns.
    /// </summary>
    public void Reset()
    {
        ConsecutiveFailures = 0;
        Delay = TimeSpan.Zero;
        _retryAt = TimeSpan.Zero;
    }

    /// <summary>
    /// Lets the next frame draw at once (the view was resized) but keeps the failures, so a device whose frames still
    /// fail waits longer instead of being recreated at every step of a resize.
    /// </summary>
    public void EndWait() => _retryAt = TimeSpan.Zero;
}

internal enum Direct2DFrameFailureChange
{
    None,
    /// <summary>The first failed frame: the device was lost.</summary>
    DeviceLost,
    /// <summary>The second consecutive failed frame: the next frames wait.</summary>
    BackoffStarted
}
