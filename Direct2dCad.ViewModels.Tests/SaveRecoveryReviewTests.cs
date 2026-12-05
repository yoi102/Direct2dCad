using Direct2dCad.Db.Cad;
using Direct2dCad.IO;
using Direct2dCad.ViewModels.Services.Documents;
using Direct2dCad.ViewModels.Services.Platform;
using Microsoft.Extensions.Time.Testing;

namespace Direct2dCad.ViewModels.Tests;

public sealed class SaveRecoveryReviewTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SaveRecoveryReview-" + Guid.NewGuid().ToString("N"));

    public SaveRecoveryReviewTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    /// <summary>A drawing saved at <c>original.d2cad</c>, edited, then changed on disk by someone else.</summary>
    private (EditorTabViewModel Tab, string Original) CreateExternallyChangedTab(CadToolboxTestContext context,
        RecordingDialogService dialog, ICadDocumentWriter writer)
    {
        var original = Path.Combine(_directory, "original.d2cad");
        new CadDocumentStorage().Save(context.Document.CadEditor.Document, original);
        var tab = context.CreateEditorTab(dialog, new RecordingFileDialogs(), writer);
        tab.Load(context.Document.CadEditor.Document, original);
        context.Document.CadEditor.AddLine(default, new(10, 0));
        File.WriteAllText(original, "external change");
        return (tab, original);
    }

    [Fact]
    public async Task FailureInTheRetryAfterOverwriteIsShownInsteadOfThrown()
    {
        using var context = new CadToolboxTestContext();
        var dialog = new RecordingDialogService { FileConflictChoice = CadFileConflictChoice.Overwrite };
        var writer = new RecordingDocumentWriter { Failure = new IOException("Disk full") };
        var (tab, original) = CreateExternallyChangedTab(context, dialog, writer);
        using var _ = tab;

        await tab.SaveFileCommand.ExecuteAsync(null);

        Assert.Equal(1, dialog.FileConflictRequests);
        // The dialog leads with what to do; the engine text follows as the detail line.
        Assert.EndsWith("Disk full", Assert.Single(dialog.Errors));
        Assert.True(tab.IsModified);
        Assert.Equal("external change", File.ReadAllText(original));
        Assert.False(await tab.SaveForCloseAsync()); // The close flow gets false, not the exception.
        Assert.Equal(2, dialog.Errors.Count);
    }

    [Fact]
    public async Task ASecondConflictAfterOverwriteAsksAgain()
    {
        using var context = new CadToolboxTestContext();
        var dialog = new RecordingDialogService { FileConflictChoice = CadFileConflictChoice.Overwrite };
        var writer = new ConflictOnceWriter(new CadDocumentStorage());
        var (tab, original) = CreateExternallyChangedTab(context, dialog, writer);
        using var _ = tab;

        await tab.SaveFileCommand.ExecuteAsync(null);

        Assert.Equal(2, dialog.FileConflictRequests);
        Assert.Empty(dialog.Errors);
        Assert.False(tab.IsModified);
        Assert.Single(new CadDocumentStorage().Load(original).Entities);
    }

    [Fact]
    public async Task ToolSavesStillReceiveTheFailure()
    {
        using var context = new CadToolboxTestContext();
        var dialog = new RecordingDialogService { FileConflictChoice = CadFileConflictChoice.Overwrite };
        var writer = new RecordingDocumentWriter();
        var (tab, original) = CreateExternallyChangedTab(context, dialog, writer);
        using var _ = tab;

        await Assert.ThrowsAsync<CadFileConflictException>(() => tab.SaveForToolAsync(original, new(), default));
        writer.Failure = new IOException("Disk full");
        await Assert.ThrowsAsync<IOException>(() => tab.SaveToFileForWorkspaceToolAsync(Path.Combine(_directory, "new.d2cad"), default));
        Assert.Equal(0, dialog.FileConflictRequests);
        Assert.Empty(dialog.Errors);
    }

    [Fact]
    public async Task SaveForToolWithExplicitCurrentPathWithoutOverwriteRefusesToOverwriteExistingFile()
    {
        using var context = new CadToolboxTestContext();
        var original = Path.Combine(_directory, "open-drawing.d2cad");
        context.Document.CadEditor.AddLine(default, new(10, 0));
        new CadDocumentStorage().Save(context.Document.CadEditor.Document, original);
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new CadDocumentStorage());
        tab.Load(new CadDocumentStorage().Load(original), original);

        // Mutate in memory; passing the open document's own path without overwrite=true must NOT silently overwrite it.
        tab.CadDocumentViewModel.CadEditor.AddLine(new(0, 5), new(20, 5));
        await Assert.ThrowsAsync<CadFileConflictException>(() => tab.SaveForToolAsync(original, new(), default));
        Assert.True(tab.IsModified);
        Assert.Single(new CadDocumentStorage().Load(original).Entities);

        // Explicit overwrite=true succeeds.
        Assert.True(await tab.SaveForToolAsync(original, new(Overwrite: true), default));
        Assert.False(tab.IsModified);
        Assert.Equal(2, new CadDocumentStorage().Load(original).Entities.Count);
    }

    [Fact]
    public async Task SavingADrawingRemovesTheCopiesACrashedSessionLeftOfIt()
    {
        using var context = new CadToolboxTestContext();
        var recovery = Path.Combine(_directory, "Recovery");
        var original = Path.Combine(_directory, "original.d2cad");
        new CadDocumentStorage().Save(context.Document.CadEditor.Document, original);
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new CadDocumentStorage());
        tab.Load(context.Document.CadEditor.Document, original);
        context.Document.CadEditor.AddLine(default, new(10, 0));
        var crashed = new CadRecoveryStore(recovery, trackSession: true);
        await crashed.SaveAsync(context.Document.CadEditor, original);
        crashed.Dispose(); // The earlier session ended without completing; the user reopened the original.
        using var store = new CadRecoveryStore(recovery, trackSession: true);
        tab.UseRecoveryStore(store);
        Assert.Single(store.ListRecoverable());

        await tab.SaveFileCommand.ExecuteAsync(null);

        Assert.False(tab.IsModified);
        Assert.Empty(store.List());
        Assert.Empty(Directory.GetFiles(recovery, "*.session"));
    }

    [Fact]
    public async Task ExitThatFailsBeforeClosingKeepsRecoveryCopiesAndKeepsWritingThem()
    {
        using var store = new CadRecoveryStore(Path.Combine(_directory, "Recovery"), trackSession: true);
        using var context = new MainWindowTestContext(store);
        context.Dialogs.ExitConfirmationResult = true;
        context.Dialogs.CloseResult = UnsavedDocumentDialogResult.Discard;
        var (tab, _) = context.AddDocument("Unsaved");
        tab.CadDocumentViewModel.CadEditor.AddLine(default, new(10, 10));
        await store.SaveAsync(tab.CadDocumentViewModel.CadEditor, "");
        var exit = context.ViewModel.ApplicationExit;
        Exception? reported = null;
        var closed = false;

        // Discard was chosen, then the host's layout save failed (disk full): the window stays open.
        Assert.False(exit.OnClosing(() => throw new IOException("Disk full"), () => closed = true, e => reported = e));
        await exit.Pending!;
        Assert.IsType<IOException>(reported);
        Assert.False(closed);
        Assert.False(exit.IsAuthorized);
        Assert.Single(store.List());

        // The idle threshold before a recovery copy is written has passed, on the tab's clock.
        tab.RecoveryClock = new FakeTimeProvider(tab.CadDocumentViewModel.LastInteractionAtUtc + EditorTabViewModel.RecoveryIdleDelay);
        await tab.TryWriteRecoveryAsync(store);
        Assert.Equal(2, store.List().Count);

        Assert.False(exit.OnClosing(() => Task.CompletedTask, () => closed = true, e => reported = e));
        await exit.Pending!;
        Assert.True(closed);
        Assert.Empty(store.List());
    }

    [Fact]
    public void LoadFailureShowsTheReadersOwnMessageInsteadOfTheSerializerWrapper()
    {
        var wrapped = new InvalidOperationException("Failed to deserialize CadDocumentData value.",
            new InvalidDataException("outer", new InvalidDataException("Entity 7 refers to a missing layer.")));
        Assert.Equal("Entity 7 refers to a missing layer.", MainViewModel.DescribeLoadFailure(wrapped));
        Assert.Equal("Access denied", MainViewModel.DescribeLoadFailure(new IOException("Access denied", new InvalidOperationException("x"))));
    }

    /// <summary>Someone else writes the file once more between the Overwrite choice and the write.</summary>
    private sealed class ConflictOnceWriter(ICadDocumentWriter inner) : ICadDocumentWriter
    {
        private bool _conflicted;
        public Task SaveAsync(CadDocument document, string filePath, CadSnapshotCaptureOptions capture,
            CancellationToken cancellationToken = default)
        {
            if (_conflicted) return inner.SaveAsync(document, filePath, capture, cancellationToken);
            _conflicted = true;
            File.WriteAllText(filePath, "second external change");
            return Task.FromException(new CadFileConflictException(CadFileRevision.Capture(filePath)));
        }
    }
}
