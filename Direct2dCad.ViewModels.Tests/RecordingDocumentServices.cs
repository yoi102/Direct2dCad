using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Db.Cad;
using Direct2dCad.IO;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Tests;

internal sealed class RecordingDialogService : IDialogService
{
    public UnsavedDocumentDialogResult CloseResult { get; set; } = UnsavedDocumentDialogResult.Cancel;
    public GridSpacingPresetDialogResult? GridResult { get; set; }
    public int CloseRequests { get; private set; }
    public bool ConfirmationResult { get; set; }
    public CadFileConflictChoice? FileConflictChoice { get; set; }
    public int FileConflictRequests { get; private set; }
    public async Task<CadFileConflictChoice> ShowFileConflictDialogAsync(string path,string dialogIdentifier=ViewServiceIdentifiers.RootDialogHost)
    {FileConflictRequests++;return FileConflictChoice ?? (await ShowOrReplaceMessageDialogWithCancelAsync(path,dialogIdentifier:dialogIdentifier) ? CadFileConflictChoice.Overwrite : CadFileConflictChoice.Cancel);}
    public Task<bool>? PendingConfirmation { get; set; }
    public int OpenProgressCount { get; private set; }
    public List<string> Errors { get; } = [];
    public IReadOnlyList<UnsavedDocumentInfo> UnsavedDocuments { get; private set; } = [];
    public IUserSettingsDialogViewModel? UserSettings { get; private set; }
    public IDocumentSettingsDialogViewModel? DocumentSettings { get; private set; }
    public void Close(string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost) { }
    public Task ShowOrReplaceMessageDialogAsync(string message, string header = "", string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost)
    {
        Errors.Add(message);
        return Task.CompletedTask;
    }
    public Task<bool> ShowOrReplaceMessageDialogWithCancelAsync(string message, string header = "", string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost) => PendingConfirmation ?? Task.FromResult(ConfirmationResult);
    public IDisposable ShowProgressBarDialog(string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost)
    {
        OpenProgressCount++;
        return new ProgressScope(this);
    }
    public bool ExitConfirmationResult { get; set; }
    public Task<bool> ShowExitConfirmation(string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost) => Task.FromResult(ExitConfirmationResult);
    public Task<UnsavedDocumentDialogResult> ShowUnsavedDocumentDialogAsync(string documentName, string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost)
    {
        CloseRequests++;
        return Task.FromResult(CloseResult);
    }
    public Task<UnsavedDocumentDialogResult> ShowUnsavedDocumentsDialogAsync(IReadOnlyList<UnsavedDocumentInfo> documents, string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost)
    {
        CloseRequests++;
        UnsavedDocuments = documents;
        return Task.FromResult(CloseResult);
    }
    public Task<GridSpacingPresetDialogResult?> ShowGridSpacingPresetDialogAsync(GridSpacingPresetDialogRequest request, string dialogIdentifier = ViewServiceIdentifiers.DocumentSettingsDialogHost) => Task.FromResult(GridResult);
    public CreateBlockDialogResult? CreateBlockResult { get; set; }
    public List<CreateBlockDialogRequest> CreateBlockRequests { get; } = [];
    public Task<CreateBlockDialogResult?> ShowCreateBlockDialogAsync(CreateBlockDialogRequest request, string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost)
    {
        CreateBlockRequests.Add(request);
        return Task.FromResult(CreateBlockResult);
    }
    public Task<AiAssistantSettingsDialogResult?> ShowAiAssistantSettingsDialogAsync(AiAssistantSettingsDialogRequest request, string dialogIdentifier = ViewServiceIdentifiers.RootDialogHost) => Task.FromResult<AiAssistantSettingsDialogResult?>(null);
    public void ShowDocumentSettingsDialog(IDocumentSettingsDialogViewModel viewModel) => DocumentSettings = viewModel;
    public void ShowUserSettingsDialog(IUserSettingsDialogViewModel viewModel) => UserSettings = viewModel;

    private sealed class ProgressScope(RecordingDialogService owner) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner.OpenProgressCount--;
        }
    }
}

internal sealed class RecordingWorkspaceStore : IWorkspaceSettingsStore
{
    public CadDocumentWorkspaceSettings LoadDocument(string documentFilePath) => new();
    public void SaveDocument(string documentFilePath, CadDocumentWorkspaceSettings settings) { }
}

internal sealed class RecordingFileDialogs : IFileDialogService
{
    public string? SavePath { get; set; }
    public string? OpenPath { get; set; }
    public string? SaveAsD2cad(string fileName) => SavePath;
    public string? OpenD2cadFile() => OpenPath;
    public string? OpenFile() => null;
    public string? ImagePath { get; set; }
    public string? OpenImageFile() => ImagePath;
}

internal sealed class RecordingDocumentWriter : ICadDocumentWriter
{
    public Exception? Failure { get; set; }
    public int Writes { get; private set; }
    /// <summary>The drawing name each write stored.</summary>
    public List<string> StoredNames { get; } = [];
    public Task SaveAsync(CadDocument document, string filePath, CadSnapshotCaptureOptions capture,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Failure is not null) return Task.FromException(Failure);
        Assert.True(capture.IsCurrent());
        Writes++;
        StoredNames.Add(capture.DocumentName ?? document.Name);
        return Task.CompletedTask;
    }
}
