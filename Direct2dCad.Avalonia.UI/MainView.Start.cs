using CommunityToolkit.Mvvm.DependencyInjection;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Start;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Platform.Storage;
using global::Avalonia.Threading;

namespace Direct2dCad.Avalonia;

internal interface ICadDroppedFile : IDisposable
{
    string Name { get; }
    Uri? Path { get; }
    string? TryGetLocalPath();
    Task<Stream> OpenReadAsync();
}

/// <summary>The welcome page and opening drawings or DXF files dropped anywhere on the workspace.</summary>
public partial class MainView
{
    internal readonly record struct DroppedFileEntry(string? LocalPath, ICadDroppedFile? StagedFile);
    internal readonly record struct DroppedFileInspection(IReadOnlyList<DroppedFileEntry> Entries, bool HasOpaqueFileDrag);

    private void InitializeStart()
    {
        WelcomePage.DataContext = Ioc.Default.GetService<WelcomeViewModel>();
        DragDrop.SetAllowDrop(this, true);
        // Avalonia's DragDrop events use Bubble routing only (they never Tunnel).
        AddHandler(DragDrop.DragEnterEvent, OnFileDragOver, RoutingStrategies.Bubble);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Bubble);
        AddHandler(DragDrop.DropEvent, OnFileDrop, RoutingStrategies.Bubble);
    }

    private void OnFileDragOver(object? sender, DragEventArgs e) => HandleFileDragOver(e);

    private void OnFileDrop(object? sender, DragEventArgs e) => HandleFileDrop(e);

    internal void HandleFileDragOver(DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
            return;
        var inspection = InspectDroppedFiles(e.DataTransfer, allowStagedFiles: _hostOptions.StageDroppedFileAsync is not null);
        e.DragEffects = (inspection.Entries.Count > 0 || inspection.HasOpaqueFileDrag) && CanOpenDroppedFiles()
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    internal void HandleFileDrop(DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
            return;
        var inspection = InspectDroppedFiles(e.DataTransfer, allowStagedFiles: _hostOptions.StageDroppedFileAsync is not null);
        e.Handled = true;
        if (inspection.Entries.Count == 0 || !CanOpenDroppedFiles())
        {
            e.DragEffects = DragDropEffects.None;
            DisposeStagedFiles(inspection.Entries);
            return;
        }
        e.DragEffects = DragDropEffects.Copy;
        (TopLevel.GetTopLevel(this) as Window)?.Activate();
        var entries = inspection.Entries;
        Dispatcher.UIThread.Post(async () =>
        {
            try { await OpenDroppedEntriesAsync(entries); }
            catch (Exception exception) { AppCrashLog.Write(exception, "Drop"); }
        }, DispatcherPriority.Background);
    }

    internal async Task OpenDroppedEntriesAsync(IReadOnlyList<DroppedFileEntry> entries)
    {
        if (!CanOpenDroppedFiles())
        {
            DisposeStagedFiles(entries);
            return;
        }

        var paths = new List<string>(entries.Count);
        try
        {
            foreach (var entry in entries)
            {
                if (entry.LocalPath is { } localPath)
                {
                    paths.Add(localPath);
                    continue;
                }
                if (entry.StagedFile is { } storageFile && _hostOptions.StageDroppedFileAsync is { } stageFileAsync)
                {
                    try
                    {
                        var stagedPath = await stageFileAsync(storageFile, CancellationToken.None);
                        if (CadStartFiles.IsOpenablePath(stagedPath))
                            paths.Add(Path.GetFullPath(stagedPath!.Trim()));
                    }
                    catch (Exception exception)
                    {
                        AppCrashLog.Write(exception, "Drop");
                        ShowNotification(exception.Message);
                    }
                }
            }
        }
        finally
        {
            DisposeStagedFiles(entries);
        }

        if (paths.Count > 0 && !_closed)
            await _model.OpenFilesAsync(paths);
    }

    private static void DisposeStagedFiles(IReadOnlyList<DroppedFileEntry> entries)
    {
        foreach (var entry in entries)
        {
            try { entry.StagedFile?.Dispose(); }
            catch { /* Best-effort cleanup for platform storage handles. */ }
        }
    }

    private bool CanOpenDroppedFiles() => _model is not null && !_closed && !RootDialog.IsOpen && !_model.ApplicationExit.IsConfirming;

    internal static IReadOnlyList<string> GetDroppedFiles(IDataTransfer? data) =>
        data?.TryGetFiles() is { } items ? CadStartFiles.FilterDroppedFiles(items.Select(item => item.TryGetLocalPath())) : [];

    internal static DroppedFileInspection InspectDroppedFiles(IDataTransfer? data, bool allowStagedFiles)
    {
        if (data is null)
            return new([], false);

        var rawItems = data.TryGetFiles();
        var wrapped = rawItems?.Select(item => item is null ? null : (ICadDroppedFile)new StorageDroppedItem(item));
        return InspectDroppedItems(wrapped, data.Contains(DataFormat.File), allowStagedFiles);
    }

    internal static DroppedFileInspection InspectDroppedItems(
        IEnumerable<ICadDroppedFile?>? items,
        bool advertisesFileFormat,
        bool allowStagedFiles)
    {
        var hasAnyRawItem = false;
        var entries = new List<DroppedFileEntry>();
        var seenLocalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (items is not null)
        {
            foreach (var item in items)
            {
                if (item is null)
                    continue;
                hasAnyRawItem = true;

                var localPath = item.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    if (CadStartFiles.IsOpenablePath(localPath))
                    {
                        var fullPath = Path.GetFullPath(localPath.Trim());
                        if (seenLocalPaths.Add(fullPath))
                            entries.Add(new(fullPath, null));
                    }
                    continue;
                }

                // Sandboxed hosts (e.g. WebAssembly browsers) expose dropped files without local paths.
                // Never fall back to staging for a file:// URI that failed local-path validation.
                if (allowStagedFiles &&
                    item is not StorageDroppedItem { IsFile: false } &&
                    item.Path is not { IsAbsoluteUri: true, IsFile: true } &&
                    CadStartFiles.GetKind(item.Name) != CadStartFileKind.None)
                {
                    entries.Add(new(null, item));
                }
            }
        }

        // During browser HTML5 dragover protected mode, DataTransfer advertises Files without exposing
        // individual File handles until drop.
        var hasOpaqueFileDrag = allowStagedFiles && !hasAnyRawItem && advertisesFileFormat;
        return new(entries, hasOpaqueFileDrag);
    }

    private sealed class StorageDroppedItem(IStorageItem item) : ICadDroppedFile
    {
        public bool IsFile => item is IStorageFile;
        public string Name => item.Name;
        public Uri? Path => item.Path;
        public string? TryGetLocalPath() => item.TryGetLocalPath();
        public Task<Stream> OpenReadAsync() =>
            item is IStorageFile file
                ? file.OpenReadAsync()
                : throw new InvalidOperationException("Dropped item is not a readable file.");
        public void Dispose() => item.Dispose();
    }
}
