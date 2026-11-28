using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Start;
using MessagePipe;

namespace Direct2dCad.ViewModels;

/// <summary>One entry of the welcome page's recent-files list.</summary>
public sealed record RecentFileItemViewModel(string Path)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;
    public bool IsDxf => CadStartFiles.GetKind(Path) == CadStartFileKind.Dxf;
}

/// <summary>
/// The welcome page: start a drawing, open one, reopen a recent one, or explore the sample. It also keeps the
/// recent-files list, from every drawing opened (by the user or a tool) and every drawing saved under a new path.
/// </summary>
public sealed partial class WelcomeViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly ISnackbarService _snackbar;
    private readonly RecentFileList _recentFiles;
    private readonly IDisposable _summarySubscription;
    // The path each tab was last recorded under: edits republish the summary, and only a new path is news.
    private readonly ConditionalWeakTable<EditorTabViewModel, string> _recordedPaths = new();

    public WelcomeViewModel(MainViewModel main, ISnackbarService snackbar,
        ISubscriber<EditorTabDocumentSummaryChangedMessage> documentSummaries, IRecentFilesStore? recentFilesStore = null)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        _snackbar = snackbar ?? throw new ArgumentNullException(nameof(snackbar));
        ArgumentNullException.ThrowIfNull(documentSummaries);
        _recentFiles = new RecentFileList(recentFilesStore ?? new InMemoryRecentFilesStore());
        _recentFiles.Changed += (_, _) => RefreshRecentFiles();
        RefreshRecentFiles();
        _main.FileOpened += OnFileOpened;
        _summarySubscription = documentSummaries.Subscribe(OnDocumentSummaryChanged);
    }

    public ObservableCollection<RecentFileItemViewModel> RecentFiles { get; } = [];

    public bool HasRecentFiles => RecentFiles.Count > 0;

    internal RecentFileList RecentFileList => _recentFiles;

    [RelayCommand]
    private void NewDrawing() => _main.NewCommand.Execute(null);

    [RelayCommand]
    private Task OpenAsync() => _main.OpenFileCommand.ExecuteAsync(null);

    [RelayCommand]
    private void OpenSample() => _main.OpenSampleDrawing();

    [RelayCommand]
    private async Task OpenRecentAsync(RecentFileItemViewModel? item)
    {
        if (item is null) return;
        // Entries are not probed on every start; one whose file is gone leaves the list when it is chosen.
        if (!File.Exists(item.Path))
        {
            _recentFiles.Remove(item.Path);
            _snackbar.Enqueue(string.Format(CadUiText.Get("StartRecentFileMissingFormat"), item.FileName), level: CadMessageLevel.Warning);
            return;
        }
        await _main.OpenFileAtAsync(item.Path);
    }

    [RelayCommand(CanExecute = nameof(HasRecentFiles))]
    private void ClearRecent() => _recentFiles.Clear();

    private void OnFileOpened(object? sender, string path) => _recentFiles.Add(path);

    private void OnDocumentSummaryChanged(EditorTabDocumentSummaryChangedMessage message)
    {
        if (message.EditorTabViewModel is not EditorTabViewModel tab || string.IsNullOrWhiteSpace(tab.CurrentFilePath)) return;
        if (_recordedPaths.TryGetValue(tab, out var recorded) && string.Equals(recorded, tab.CurrentFilePath, StringComparison.Ordinal)) return;
        _recordedPaths.AddOrUpdate(tab, tab.CurrentFilePath);
        _recentFiles.Add(tab.CurrentFilePath);
    }

    private void RefreshRecentFiles()
    {
        RecentFiles.Clear();
        foreach (var path in _recentFiles.Paths)
            RecentFiles.Add(new RecentFileItemViewModel(path));
        OnPropertyChanged(nameof(HasRecentFiles));
        ClearRecentCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _main.FileOpened -= OnFileOpened;
        _summarySubscription.Dispose();
    }
}
