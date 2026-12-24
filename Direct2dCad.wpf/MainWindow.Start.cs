using System.Windows;
using System.Windows.Threading;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Start;
using Direct2dCad.wpf.Services.Application;

namespace Direct2dCad.wpf;

/// <summary>The welcome page and opening drawings or DXF files dropped anywhere on the window.</summary>
public partial class MainWindow
{
    private void InitializeStart(WelcomeViewModel welcome)
    {
        WelcomePage.DataContext = welcome;
        AllowDrop = true;
        // Preview: text boxes and the canvas would otherwise claim the drag before the window sees it.
        PreviewDragEnter += OnFileDragOver;
        PreviewDragOver += OnFileDragOver;
        PreviewDrop += OnFileDrop;
    }

    private void OnFileDragOver(object sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) != true) return;
        e.Effects = GetDroppedFiles(e.Data).Count > 0 && CanOpenDroppedFiles()
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFileDrop(object sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) != true) return;
        var files = GetDroppedFiles(e.Data);
        e.Handled = true;
        if (files.Count == 0 || !CanOpenDroppedFiles())
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Copy;
        Activate();
        // Let the drag source (Explorer) finish first; a DXF import may still ask for its unit.
        Dispatcher.InvokeAsync(async () =>
        {
            try { await _viewModel.OpenFilesAsync(files); }
            catch (Exception exception) { WpfCrashLog.Write(exception, "Drop"); }
        }, DispatcherPriority.Background);
    }

    private bool CanOpenDroppedFiles() => !RootDialogHost.IsOpen && !_viewModel.ApplicationExit.IsConfirming;

    internal static IReadOnlyList<string> GetDroppedFiles(IDataObject? data) =>
        data?.GetDataPresent(DataFormats.FileDrop) == true && data.GetData(DataFormats.FileDrop) is string[] paths
            ? CadStartFiles.FilterDroppedFiles(paths)
            : [];
}
