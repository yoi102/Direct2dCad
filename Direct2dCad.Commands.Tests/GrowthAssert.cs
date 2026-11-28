using System.Diagnostics;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// Checks how an operation's cost grows with the input instead of comparing it with a wall-clock budget, which
/// coverage instrumentation and a busy CI machine break. Linear work takes about 4x as long at 4x the size and
/// quadratic work about 16x; the check allows up to 10x.
/// </summary>
internal static class GrowthAssert
{
    private const double MaximumRatio = 10;
    private const int Repetitions = 3;
    // Below this, timer resolution and GC pauses decide the ratio; quadratic code is far slower at the large size.
    private static readonly TimeSpan NoiseFloor = TimeSpan.FromMilliseconds(50);

    /// <param name="prepare">Builds the input of the given size (not timed) and returns the timed operation.</param>
    public static void RoughlyLinear(int size, Func<int, Action> prepare, string operation)
    {
        Measure(prepare, Math.Max(1, size / 8)); // JIT and first-use costs
        var small = Measure(prepare, size);
        var large = Measure(prepare, size * 4);
        Assert.True(large < NoiseFloor || large.Ticks < small.Ticks * MaximumRatio,
            $"{operation} took {small.TotalMilliseconds:F1} ms at {size:N0} and {large.TotalMilliseconds:F1} ms at " +
            $"{size * 4:N0}: {large.Ticks / (double)Math.Max(1, small.Ticks):F1}x for 4x the size (linear is about 4x, quadratic 16x).");
    }

    private static TimeSpan Measure(Func<int, Action> prepare, int size)
    {
        var best = TimeSpan.MaxValue;
        for (var run = 0; run < Repetitions; run++)
        {
            var operation = prepare(size);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var started = Stopwatch.GetTimestamp();
            operation();
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed < best) best = elapsed;
        }
        return best;
    }
}
