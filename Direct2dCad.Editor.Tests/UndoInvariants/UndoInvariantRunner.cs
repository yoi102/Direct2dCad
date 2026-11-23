using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.IO;

namespace Direct2dCad.Editor.Tests.UndoInvariants;

internal enum InvariantKind
{
    FailedCommandChangedDocument,
    FailedCommandChangedHistory,
    UndoAllDiffersFromOriginal,
    RedoAllDiffersFromExecuted,
    UndoRedoCycleDrift,
    UndoOrRedoThrew,
    HistoryNotFullyUndoable,
    SaveLoadDiffers,
}

internal sealed record InvariantFailure(InvariantKind Kind, int FailingStep, string Message);

internal sealed record UndoInvariantOptions
{
    public int UndoRedoCycles { get; init; } = 3;
    /// <summary>Every Nth seed also saves and reloads the document at a random point.</summary>
    public int SaveLoadEvery { get; init; } = 4;
}

/// <summary>Runs one generated command sequence and checks the undo/redo invariants on it.</summary>
internal sealed class UndoInvariantRunner
{
    private readonly int _seed;
    private readonly UndoInvariantOptions _options;
    private readonly StringBuilder _log = new();
    private readonly Dictionary<string, int> _succeeded = [];
    private readonly Dictionary<string, int> _failed = [];

    private UndoInvariantRunner(int seed, UndoInvariantOptions options)
    {
        _seed = seed;
        _options = options;
    }

    public string Log => _log.ToString();
    public IReadOnlyDictionary<string, int> Succeeded => _succeeded;
    public IReadOnlyDictionary<string, int> Failed => _failed;

    public static int SequenceLength(int seed) => 10 + new Random(seed).Next(21);

    public static (InvariantFailure? Failure, UndoInvariantRunner Runner) Run(
        int seed,
        IReadOnlyList<int> steps,
        UndoInvariantOptions? options = null)
    {
        var runner = new UndoInvariantRunner(seed, options ?? new UndoInvariantOptions());
        return (runner.Execute(steps), runner);
    }

    private InvariantFailure? Execute(IReadOnlyList<int> steps)
    {
        var document = UndoInvariantFixture.CreateDocument();
        var editor = new CadEditor(document);
        UndoInvariantFixture.MeasureText(editor);
        var generator = new UndoCommandGenerator(editor, UndoInvariantFixture.CreateClipboardSource());
        var original = CanonicalDocumentSnapshot.Capture(document);
        var originalIds = document.Entities.Keys.ToHashSet();
        var saveLoadStep = _seed % _options.SaveLoadEvery == 0 && steps.Count > 0
            ? steps[new Random(_seed).Next(steps.Count)]
            : -1;

        var current = original;
        foreach (var step in steps)
        {
            var planned = generator.Next(new Random(unchecked(_seed * 7919 + step * 104729 + 17)), step);
            var history = editor.CreateDocumentHistorySnapshot();
            var couldRedo = editor.DocumentCommands.CanRedo;
            try
            {
                planned.Run();
            }
            catch (Exception exception)
            {
                Count(_failed, planned.Kind);
                _log.AppendLine($"  [{step}] {planned.Kind} {planned.Description} -> threw {exception.GetType().Name}: {exception.Message}");
                // (d) A failed command must leave no trace.
                UndoInvariantFixture.MeasureText(editor);
                var after = CanonicalDocumentSnapshot.Capture(document);
                if (!after.ContentEquals(current))
                {
                    return new InvariantFailure(InvariantKind.FailedCommandChangedDocument, step,
                        $"{planned.Kind} ({planned.Description}) threw {exception.GetType().Name}: {exception.Message}\n" +
                        CanonicalDocumentSnapshot.Describe(current, after));
                }
                if (!editor.DocumentHistoryEquals(history) || editor.DocumentCommands.CanRedo != couldRedo ||
                    !editor.DocumentCommands.IsHistoryHealthy)
                {
                    return new InvariantFailure(InvariantKind.FailedCommandChangedHistory, step,
                        $"{planned.Kind} ({planned.Description}) threw {exception.GetType().Name} but changed the history.");
                }
                continue;
            }

            Count(_succeeded, planned.Kind);
            _log.AppendLine($"  [{step}] {planned.Kind} {planned.Description}" + (planned.ExpectFailure ? " (succeeded)" : ""));
            UndoInvariantFixture.MeasureText(editor);
            current = CanonicalDocumentSnapshot.Capture(document);

            if (step == saveLoadStep && SaveAndReload(document, step) is { } ioFailure)
                return ioFailure;
        }

        var executed = current;
        var redoPendingAtEnd = editor.DocumentCommands.CanRedo;
        var lastStep = steps.Count > 0 ? steps[^1] : -1;

        // (a) Undo everything: the document is back to the original. Entities created in
        // this run stay behind only as erased tombstones (redo needs their ids).
        if (UndoAll(editor, lastStep, out var undoCount) is { } undoFailure)
            return undoFailure;
        var tombstones = document.Entities.Values
            .Where(entity => !originalIds.Contains(entity.Id) && entity.IsErased)
            .Select(entity => entity.Id)
            .ToHashSet();
        var undone = CanonicalDocumentSnapshot.Capture(document, tombstones);
        if (!undone.ContentEquals(original))
        {
            return new InvariantFailure(InvariantKind.UndoAllDiffersFromOriginal, lastStep,
                CanonicalDocumentSnapshot.Describe(original, undone));
        }
        var undoneExact = CanonicalDocumentSnapshot.Capture(document);

        // (b) Redo as many steps as were undone: the document equals the executed state, ids
        // included. (Steps the sequence itself undid at the end stay on the redo stack.)
        if (RedoSteps(editor, lastStep, undoCount) is { } redoFailure)
            return redoFailure;
        if (editor.DocumentCommands.CanRedo != redoPendingAtEnd)
            return new InvariantFailure(InvariantKind.RedoAllDiffersFromExecuted, lastStep, "The redo stack differs from the end of the sequence.");
        var redone = CanonicalDocumentSnapshot.Capture(document);
        if (!redone.ContentEquals(executed))
        {
            return new InvariantFailure(InvariantKind.RedoAllDiffersFromExecuted, lastStep,
                CanonicalDocumentSnapshot.Describe(executed, redone));
        }

        // (c) Further cycles must not drift, not even in the tombstones.
        for (var cycle = 2; cycle <= _options.UndoRedoCycles; cycle++)
        {
            if (UndoAll(editor, lastStep, out var cycleUndoCount) is { } cycleUndoFailure)
                return cycleUndoFailure;
            var again = CanonicalDocumentSnapshot.Capture(document);
            if (!again.ContentEquals(undoneExact))
            {
                return new InvariantFailure(InvariantKind.UndoRedoCycleDrift, lastStep,
                    $"undo-all of cycle {cycle} differs from the first:\n" + CanonicalDocumentSnapshot.Describe(undoneExact, again));
            }
            if (cycleUndoCount != undoCount)
                return new InvariantFailure(InvariantKind.UndoRedoCycleDrift, lastStep, $"Cycle {cycle} needed {cycleUndoCount} undo steps, not {undoCount}.");
            if (RedoSteps(editor, lastStep, undoCount) is { } cycleRedoFailure)
                return cycleRedoFailure;
            again = CanonicalDocumentSnapshot.Capture(document);
            if (!again.ContentEquals(executed))
            {
                return new InvariantFailure(InvariantKind.UndoRedoCycleDrift, lastStep,
                    $"redo-all of cycle {cycle} differs from the executed state:\n" + CanonicalDocumentSnapshot.Describe(executed, again));
            }
        }

        return null;
    }

    private InvariantFailure? UndoAll(CadEditor editor, int lastStep, out int count)
    {
        count = 0;
        try
        {
            for (; editor.DocumentCommands.CanUndo; count++)
            {
                if (count > 10_000)
                    return new InvariantFailure(InvariantKind.HistoryNotFullyUndoable, lastStep, "Undo never finished.");
                editor.Undo();
                UndoInvariantFixture.MeasureText(editor);
            }
        }
        catch (Exception exception)
        {
            return new InvariantFailure(InvariantKind.UndoOrRedoThrew, lastStep, $"Undo threw {exception}");
        }
        return null;
    }

    private InvariantFailure? RedoSteps(CadEditor editor, int lastStep, int count)
    {
        try
        {
            for (var index = 0; index < count; index++)
            {
                if (!editor.DocumentCommands.CanRedo)
                    return new InvariantFailure(InvariantKind.HistoryNotFullyUndoable, lastStep, $"Only {index} of {count} undone steps could be redone.");
                editor.Redo();
                UndoInvariantFixture.MeasureText(editor);
            }
        }
        catch (Exception exception)
        {
            return new InvariantFailure(InvariantKind.UndoOrRedoThrew, lastStep, $"Redo threw {exception}");
        }
        return null;
    }

    // (e) What is saved is what is loaded. Erased entities are not part of a saved drawing.
    private static InvariantFailure? SaveAndReload(CadDocument document, int step)
    {
        var directory = Path.Combine(Path.GetTempPath(), "Direct2dCad.UndoInvariants");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.d2c");
        try
        {
            var storage = new CadDocumentStorage();
            CadDocument loaded;
            try
            {
                storage.Save(document, path);
                loaded = storage.Load(path);
            }
            catch (Exception exception)
            {
                return new InvariantFailure(InvariantKind.SaveLoadDiffers, step, $"Save/load threw {exception}");
            }
            // Loading may drop text metrics on purpose (older files measured some styles
            // differently); the renderer measures such text again, so do the same here.
            UndoInvariantFixture.MeasureText(new CadEditor(loaded));
            var expected = CanonicalDocumentSnapshot.Capture(document, includeErased: false, includeName: false);
            var actual = CanonicalDocumentSnapshot.Capture(loaded, includeErased: false, includeName: false);
            return actual.ContentEquals(expected)
                ? null
                : new InvariantFailure(InvariantKind.SaveLoadDiffers, step, CanonicalDocumentSnapshot.Describe(expected, actual));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void Count(Dictionary<string, int> counts, string kind) =>
        counts[kind] = counts.GetValueOrDefault(kind) + 1;
}

/// <summary>Finds a short command sequence that still breaks the same invariant.</summary>
internal static class UndoInvariantShrinker
{
    public static (IReadOnlyList<int> Steps, InvariantFailure Failure, string Log) Shrink(
        int seed,
        IReadOnlyList<int> steps,
        InvariantFailure failure,
        UndoInvariantOptions? options = null)
    {
        // The shortest failing prefix first...
        var best = steps.ToList();
        var bestFailure = failure;
        for (var length = 1; length < steps.Count; length++)
        {
            var prefix = steps.Take(length).ToList();
            if (UndoInvariantRunner.Run(seed, prefix, options).Failure is { } prefixFailure &&
                prefixFailure.Kind == failure.Kind)
            {
                best = prefix;
                bestFailure = prefixFailure;
                break;
            }
        }

        // ...then drop single earlier steps while the failure persists.
        for (var index = best.Count - 2; index >= 0; index--)
        {
            var candidate = best.Where((_, i) => i != index).ToList();
            if (UndoInvariantRunner.Run(seed, candidate, options).Failure is { } candidateFailure &&
                candidateFailure.Kind == failure.Kind)
            {
                best = candidate;
                bestFailure = candidateFailure;
            }
        }

        var (_, runner) = UndoInvariantRunner.Run(seed, best, options);
        return (best, bestFailure, runner.Log);
    }
}
