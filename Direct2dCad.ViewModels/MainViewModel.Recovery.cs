using System.Collections.ObjectModel;
using AvalonDock.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.IO;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Localization;
using Direct2dCad.ViewModels.Services.Documents;
using Direct2dCad.ViewModels.Start;

namespace Direct2dCad.ViewModels;

public partial class MainViewModel
{
    private readonly CadRecoveryStore _recoveryStore;
    public ObservableCollection<CadRecoveryEntry> RecoveryEntries { get; } = [];
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearAllRecoveryCommand))]
    public partial bool HasRecoveryEntries { get; private set; }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenRecoveryCopyCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearRecoveryEntryCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearAllRecoveryCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenRecoveryFolderCommand))]
    public partial bool IsRecoveryActionRunning { get; private set; }
    public CadLongOperation OpenOperation { get; } = new();

    public void RefreshRecoveryEntries()
    {
        try
        {
            RecoveryEntries.Clear();
            foreach (var entry in _recoveryStore.ListRecoverable().GroupBy(e => e.DocumentId).Select(g => g.First()))
                RecoveryEntries.Add(entry);
            HasRecoveryEntries = RecoveryEntries.Count > 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _snackbarService.Enqueue($"{CadUiText.Get(LangKeys.RecoveryCleanupFailed)}: {ex.Message}");
        }
    }

    /// <summary>
    /// The hosts' startup step, once the window and its saved layout are up: lists the copies an earlier session left
    /// and opens the Recovery panel only when there are any (nothing else needs that dock at startup).
    /// </summary>
    public void ShowRecoveryAtStartup()
    {
        RefreshRecoveryEntries();
        DrawingRecovery.IsOpenByDefault = HasRecoveryEntries;
        DrawingRecovery.IsOpen = HasRecoveryEntries;
    }

    public async Task CaptureRecoveryCopiesAsync()
    {
        foreach (var tab in _dockLayoutService.Documents.OfType<EditorTabViewModel>().ToArray())
            await tab.TryWriteRecoveryAsync(_recoveryStore);
    }

    /// <summary>Deletes this session's recovery copies; only for when the application is certain to close.</summary>
    private async Task CompleteRecoverySessionAsync()
    {
        foreach (var document in _dockLayoutService.Documents.OfType<EditorTabViewModel>().ToArray())
            await document.CompleteRecoveryCloseAsync();
        try { await _recoveryStore.CompleteSessionAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _snackbarService.Enqueue($"{CadUiText.Get(LangKeys.RecoveryCleanupFailed)}: {ex.Message}");
        }
        RefreshRecoveryEntries();
    }

    private bool CanClearAllRecovery() => HasRecoveryEntries && !IsRecoveryActionRunning;
    private bool CanUseRecoveryEntry(CadRecoveryEntry? entry) => entry is not null && !IsRecoveryActionRunning;

    [RelayCommand(CanExecute = nameof(CanClearAllRecovery))]
    private Task ClearAllRecoveryAsync() => ClearRecoveryAsync(null);

    [RelayCommand(CanExecute = nameof(CanUseRecoveryEntry))]
    private Task ClearRecoveryEntryAsync(CadRecoveryEntry? entry) => entry is null ? Task.CompletedTask : ClearRecoveryAsync(entry.DocumentId);

    private async Task ClearRecoveryAsync(string? documentId)
    {
        if (IsRecoveryActionRunning) return;
        try { await ClearRecoveryCopiesForToolsAsync(documentId, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _snackbarService.Enqueue($"{CadUiText.Get(LangKeys.RecoveryCleanupFailed)}: {ex.Message}");
        }
    }

    internal async Task ClearRecoveryCopiesForToolsAsync(string? documentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsRecoveryActionRunning) throw new InvalidOperationException("A recovery operation is already running.");
        IsRecoveryActionRunning = true;
        try { await _recoveryStore.RemoveRecoverableAsync(documentId); }
        finally
        {
            RefreshRecoveryEntries();
            IsRecoveryActionRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseRecoveryEntry))]
    private async Task OpenRecoveryCopyAsync(CadRecoveryEntry? entry)
    {
        if (entry is null || IsRecoveryActionRunning || OpenOperation.IsRunning) return;
        try { await OpenRecoveryCopyForToolsAsync(entry, CancellationToken.None); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await _dialogService.ShowOrReplaceMessageDialogAsync(
                CadErrorMessages.Describe(CadFailedOperation.OpenDrawing, ex), CadUiText.Get(LangKeys.RecoveryDrawings));
        }
    }

    internal IReadOnlyList<CadRecoveryEntry> GetRecoveryCopiesForTools() => _recoveryStore.ListRecoverable();

    internal async Task<EditorTabViewModel> OpenRecoveryCopyForToolsAsync(CadRecoveryEntry entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsRecoveryActionRunning || OpenOperation.IsRunning) throw new InvalidOperationException("A recovery operation is already running.");
        IsRecoveryActionRunning = true;
        try
        {
            var existing = _dockLayoutService.Documents.OfType<EditorTabViewModel>()
                .FirstOrDefault(tab => tab.RecoverySourceDocumentId == entry.DocumentId);
            if (existing is not null)
            {
                ActivateEditorDocument(existing);
                return existing;
            }
            var document = await OpenOperation.RunAsync(
                CadUiText.Get(LangKeys.OpeningDrawing), token => _recoveryStore.LoadAsync(entry, token), cancellationToken);
            document.AssignIndependentIdentity();
            document.Rename(CadDocumentNames.Recovered(entry.Name));
            // The copy stores who named the drawing it was taken from; this name is the program's.
            CadDocumentNameOrigin.Set(document, CadDocumentNameSource.Program);
            var tab = _dockLayoutService.OpenOrActivateDocument<EditorTabViewModel>(_ => false, () => _editorTabFactory.Create(result =>
            {
                result.Load(document, "");
                result.AttachRecoverySource(_recoveryStore, entry, RefreshRecoveryEntries);
            }));
            CurrentEditorTabViewModel = tab;
            DocumentExplorer.RefreshDocuments();
            return tab;
        }
        finally { IsRecoveryActionRunning = false; }
    }
}
