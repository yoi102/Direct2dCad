using Direct2dCad.Db.Cad;
using Direct2dCad.Editor;
using Direct2dCad.ViewModels.Services.Documents;

namespace Direct2dCad.ViewModels.Services.Tests;

/// <summary>Recovery copies a crashed session left must not outlive the drawing being saved again.</summary>
public sealed class RecoveryStoreReviewTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "RecoveryReview-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static CadEditor CreateEditor(string name)
    {
        var editor = new CadEditor(CadDocument.Create(name));
        editor.AddLine(default, new(10, 0));
        return editor;
    }

    private string[] SessionMarkers() => Directory.GetFiles(_directory, "*.session").Select(Path.GetFileName).ToArray()!;

    [Fact]
    public async Task SavingRemovesCopiesThatDeadSessionsLeftOfTheSameDrawingButNotLiveOnes()
    {
        var editor = CreateEditor("Shared");
        var id = editor.Document.Id.ToString();
        var crashed = new CadRecoveryStore(_directory, trackSession: true);
        await crashed.SaveAsync(editor, "");
        crashed.Dispose(); // What process termination leaves: copies and a released lease marker.
        using var otherLive = new CadRecoveryStore(_directory, trackSession: true);
        await otherLive.SaveAsync(editor, "");
        using var current = new CadRecoveryStore(_directory, trackSession: true);
        await current.SaveAsync(editor, "");
        var other = CreateEditor("Other");
        var crashedOther = new CadRecoveryStore(_directory, trackSession: true);
        await crashedOther.SaveAsync(other, "");
        crashedOther.Dispose();
        Assert.Equal(4, current.List().Count);

        // Closing keeps what a crashed session left; saving makes it older than the file.
        await current.RemoveDocumentAsync(id);
        Assert.Equal(3, current.List().Count);
        await current.SaveAsync(editor, "");
        await current.RemoveDocumentAsync(id, includeAbandoned: true);

        var remaining = current.List();
        Assert.Equal(2, remaining.Count);
        Assert.Contains(remaining, e => e.DocumentId == id); // The live session's copy.
        Assert.Contains(remaining, e => e.DocumentId == other.Document.Id.ToString());
        Assert.Equal(other.Document.Id.ToString(), Assert.Single(current.ListRecoverable()).DocumentId);
        // The crashed session's marker went with its last copy; the other crashed session still has one.
        Assert.Equal(3, SessionMarkers().Length);
    }

    [Fact]
    public async Task DeadSessionMarkersWithoutCopiesAreRemovedAndLiveOnesKept()
    {
        var crashed = new CadRecoveryStore(_directory, trackSession: true);
        await crashed.SaveAsync(CreateEditor("Crashed"), "");
        crashed.Dispose();
        using var live = new CadRecoveryStore(_directory, trackSession: true);
        await live.SaveAsync(CreateEditor("Live"), "");
        Assert.Equal(2, SessionMarkers().Length);

        var observer = new CadRecoveryStore(_directory);
        await observer.RemoveRecoverableAsync();
        var marker = Assert.Single(SessionMarkers());
        Assert.Equal(Assert.Single(observer.List()).SessionId + ".session", marker);

        // A marker whose copies were removed by other means goes at the next listing.
        var orphan = new CadRecoveryStore(_directory, trackSession: true);
        var entry = await orphan.SaveAsync(CreateEditor("Orphan"), "");
        orphan.Dispose();
        observer.Remove(entry);
        Assert.Single(observer.List());
        Assert.Single(SessionMarkers());
    }

    [Fact]
    public async Task CopyOlderThanItsSourceFileIsNotOfferedButCanBeCleared()
    {
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "drawing.d2cad");
        await File.WriteAllTextAsync(source, "saved drawing");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(-10));
        var store = new CadRecoveryStore(Path.Combine(_directory, "Recovery"));
        var entry = await store.SaveAsync(CreateEditor("Drawing"), source);
        Assert.Single(store.ListRecoverable());

        // The drawing was saved after this copy was taken (by this or another program).
        File.SetLastWriteTimeUtc(source, entry.SavedAt.UtcDateTime.AddMinutes(1));
        Assert.Empty(store.ListRecoverable());
        Assert.Single(store.List());
        await store.RemoveRecoverableAsync();
        Assert.Empty(store.List());
        Assert.Equal("saved drawing", await File.ReadAllTextAsync(source));
    }

    [Fact]
    public async Task CorruptOrOrphanedMetadataDoesNotThrowInvalidDataExceptionFromListOrSave()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "orphan.d2cad.recovery.json"),
            """{"DocumentId":"1","Name":"Orphan","SourcePath":"","SavedAt":"2026-01-01T00:00:00Z","SnapshotName":"missing.d2cad","DocumentVersion":1}""");
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "oversized.d2cad.recovery.json"),
            new string(' ', 70 * 1024));
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "traversal.d2cad.recovery.json"),
            """{"DocumentId":"2","Name":"Bad","SourcePath":"","SavedAt":"2026-01-01T00:00:00Z","SnapshotName":"..\\escape.d2cad","DocumentVersion":1}""");

        var store = new CadRecoveryStore(_directory);
        Assert.Empty(store.List());
        Assert.Empty(store.ListRecoverable());
        var saved = await store.SaveAsync(CreateEditor("Healthy"), "");
        Assert.Equal(saved.SnapshotName, Assert.Single(store.List()).SnapshotName);
    }
}
