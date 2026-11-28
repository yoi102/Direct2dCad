using Direct2dCad.Db.Cad;
using Direct2dCad.Editor;
using Direct2dCad.ViewModels.Services.Documents;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>Startup and close logic both desktop hosts share through <see cref="MainViewModel"/>.</summary>
public sealed class HostParityReviewTests
{
    [Fact]
    public async Task StartupOpensTheRecoveryPanelWhenAnEarlierSessionLeftCopies()
    {
        var directory = Path.Combine(Path.GetTempPath(), "RecoveryStartup-" + Guid.NewGuid());
        try
        {
            var abandoned = new CadEditor(CadDocument.Create("Left by a crash"));
            abandoned.AddLine(default, new(10, 10));
            using (var earlier = new CadRecoveryStore(directory)) await earlier.SaveAsync(abandoned, "");

            using var store = new CadRecoveryStore(directory, trackSession: true);
            using var context = new MainWindowTestContext(store);
            Assert.False(context.ViewModel.HasRecoveryEntries);

            context.ViewModel.ShowRecoveryAtStartup();

            Assert.Equal(abandoned.Document.Id.ToString(), Assert.Single(context.ViewModel.RecoveryEntries).DocumentId);
            Assert.True(context.ViewModel.DrawingRecovery.IsOpen);
            Assert.True(context.ViewModel.DrawingRecovery.IsOpenByDefault);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void StartupClosesTheRecoveryPanelWhenThereIsNothingToRecover()
    {
        using var context = new MainWindowTestContext();
        context.ViewModel.DrawingRecovery.IsOpen = true;

        context.ViewModel.ShowRecoveryAtStartup();

        Assert.Empty(context.ViewModel.RecoveryEntries);
        Assert.False(context.ViewModel.DrawingRecovery.IsOpen);
        Assert.False(context.ViewModel.DrawingRecovery.IsOpenByDefault);
    }

    [Fact]
    public async Task CloseOtherDrawingsKeepsOnlyTheChosenOne()
    {
        using var context = new MainWindowTestContext();
        var first = context.AddDocument("First", saved: true).Tab;
        var kept = context.AddDocument("Kept", saved: true).Tab;
        var third = context.AddDocument("Third", saved: true).Tab;
        Assert.True(context.ViewModel.CloseOtherEditorDocumentsCommand.CanExecute(kept));

        await context.ViewModel.CloseOtherEditorDocumentsCommand.ExecuteAsync(kept);

        Assert.Same(kept, Assert.Single(context.Layout.Documents.OfType<EditorTabViewModel>()));
        Assert.False(context.ViewModel.CloseOtherEditorDocumentsCommand.CanExecute(kept));
        Assert.DoesNotContain(first, context.Layout.Documents);
        Assert.DoesNotContain(third, context.Layout.Documents);
    }

    [Fact]
    public async Task CloseAllDrawingsStopsAtTheFirstCancelledPrompt()
    {
        using var context = new MainWindowTestContext();
        var saved = context.AddDocument("Saved", saved: true).Tab;
        var modified = context.AddDocument("Modified", saved: true).Tab;
        modified.CadDocumentViewModel.CadEditor.AddLine(default, new(5, 5));
        var after = context.AddDocument("After", saved: true).Tab;
        context.Dialogs.CloseResult = UnsavedDocumentDialogResult.Cancel;

        await context.ViewModel.CloseAllEditorDocumentsCommand.ExecuteAsync(null);

        Assert.DoesNotContain(saved, context.Layout.Documents);
        Assert.Contains(modified, context.Layout.Documents);
        Assert.Contains(after, context.Layout.Documents);
        Assert.True(modified.IsModified);

        context.Dialogs.CloseResult = UnsavedDocumentDialogResult.Discard;
        await context.ViewModel.CloseAllEditorDocumentsCommand.ExecuteAsync(null);
        Assert.Empty(context.Layout.Documents.OfType<EditorTabViewModel>());
    }
}
