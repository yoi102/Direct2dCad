using System.Globalization;
using System.Text;
using Xunit.Abstractions;

namespace Direct2dCad.Editor.Tests.UndoInvariants;

/// <summary>
/// Property-style safety net for undo/redo: random but reproducible command sequences on a
/// realistic drawing must undo back to the original, redo to the same result (ids included),
/// survive repeated cycles without drift, reject failing commands without side effects and
/// survive a save/load round trip.
///
/// Reproduce a reported failure with D2D_UNDO_SEED=&lt;seed&gt;; run a deeper search with
/// D2D_UNDO_SEEDS=&lt;count&gt; (and optionally D2D_UNDO_FIRST_SEED=&lt;first&gt;).
/// </summary>
public sealed class UndoRedoInvariantTests(ITestOutputHelper output)
{
    private const int DefaultSeedCount = 200;

    [Fact]
    public void RandomCommandSequencesKeepUndoRedoInvariants()
    {
        var seeds = SeedsToRun();
        var failures = new List<string>();
        var succeeded = new Dictionary<string, int>();
        var failed = new Dictionary<string, int>();
        var reportedKinds = new HashSet<InvariantKind>();

        foreach (var seed in seeds)
        {
            var steps = Enumerable.Range(0, UndoInvariantRunner.SequenceLength(seed)).ToArray();
            var (failure, runner) = UndoInvariantRunner.Run(seed, steps);
            Merge(succeeded, runner.Succeeded);
            Merge(failed, runner.Failed);
            if (seeds.Count == 1)
                output.WriteLine(runner.Log);
            if (failure is null)
                continue;

            // Shrinking is slow; shrink the first few failures of each invariant only.
            // D2D_UNDO_SURVEY=1 lists every failing seed instead, for triage of deep runs.
            if (Environment.GetEnvironmentVariable("D2D_UNDO_SURVEY") == "1")
            {
                failures.Add($"seed {seed}: {failure.Kind} at step {failure.FailingStep}: " +
                             string.Join(" | ", failure.Message.Split('\n').Take(4)));
                continue;
            }
            if (!reportedKinds.Add(failure.Kind) && failures.Count >= 3)
            {
                failures.Add($"seed {seed}: {failure.Kind} at step {failure.FailingStep} (not shrunk)");
                continue;
            }
            var (minimal, minimalFailure, log) = UndoInvariantShrinker.Shrink(seed, steps, failure);
            failures.Add(
                $"seed {seed}: {minimalFailure.Kind} after steps [{string.Join(",", minimal)}]\n" +
                $"{log}{minimalFailure.Message}");
            if (failures.Count >= 10)
                break;
        }

        output.WriteLine($"{seeds.Count} sequences. Successful steps by kind:");
        foreach (var (kind, count) in succeeded.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            output.WriteLine($"  {kind,-28} ok={count,4} failed={failed.GetValueOrDefault(kind),4}");
        foreach (var (kind, count) in failed.Where(entry => !succeeded.ContainsKey(entry.Key)))
            output.WriteLine($"  {kind,-28} ok=   0 failed={count,4}");

        Assert.True(failures.Count == 0,
            $"{failures.Count} invariant failure(s):\n\n" + string.Join("\n\n", failures));
    }

    [Fact]
    public void GeneratorExercisesEveryCommandKind()
    {
        // Guards the safety net itself: a generator change that stops producing some
        // command kind (or makes it always fail) would silently shrink coverage.
        var succeeded = new Dictionary<string, int>();
        foreach (var seed in Enumerable.Range(1, DefaultSeedCount))
        {
            var steps = Enumerable.Range(0, UndoInvariantRunner.SequenceLength(seed)).ToArray();
            var (_, runner) = UndoInvariantRunner.Run(seed, steps, new UndoInvariantOptions { UndoRedoCycles = 1, SaveLoadEvery = int.MaxValue });
            Merge(succeeded, runner.Succeeded);
        }

        var kinds = new UndoCommandGenerator(
                new CadEditor(UndoInvariantFixture.CreateDocument()),
                UndoInvariantFixture.CreateClipboardSource())
            .Kinds.Where(kind => kind != "ExpectedFailure");
        var missing = kinds.Where(kind => !succeeded.ContainsKey(kind)).ToArray();
        Assert.True(missing.Length == 0, "Never executed successfully: " + string.Join(", ", missing));
    }

    private static List<int> SeedsToRun()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("D2D_UNDO_SEED"), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var single))
            return [single];
        var count = int.TryParse(Environment.GetEnvironmentVariable("D2D_UNDO_SEEDS"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var requested) && requested > 0
            ? requested
            : DefaultSeedCount;
        var first = int.TryParse(Environment.GetEnvironmentVariable("D2D_UNDO_FIRST_SEED"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var start)
            ? start
            : 1;
        return Enumerable.Range(first, count).ToList();
    }

    private static void Merge(Dictionary<string, int> target, IReadOnlyDictionary<string, int> source)
    {
        foreach (var (kind, count) in source)
            target[kind] = target.GetValueOrDefault(kind) + count;
    }
}
