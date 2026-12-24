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

/// <summary>The welcome page and opening drawings or DXF files dropped anywhere on the workspace.</summary>
public partial class MainView
{
    private void InitializeStart()
    {
        WelcomePage.DataContext = Ioc.Default.GetService<WelcomeViewModel>();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, OnFileDrop, RoutingStrategies.Tunnel);
    }

    private void OnFileDragOver(object? sender, DragEventArgs e)
    {
        if (GetDroppedFiles(e.DataTransfer).Count == 0)
            return;
        e.DragEffects = CanOpenDroppedFiles() ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFileDrop(object? sender, DragEventArgs e)
    {
        var files = GetDroppedFiles(e.DataTransfer);
        if (files.Count == 0)
            return;
        e.Handled = true;
        if (!CanOpenDroppedFiles())
            return;
        (TopLevel.GetTopLevel(this) as Window)?.Activate();
        Dispatcher.UIThread.Post(async () =>
        {
            try { await _model.OpenFilesAsync(files); }
            catch (Exception exception) { AppCrashLog.Write(exception, "Drop"); }
        }, DispatcherPriority.Background);
    }

    private bool CanOpenDroppedFiles() => _model is not null && !_closed && !RootDialog.IsOpen && !_model.ApplicationExit.IsConfirming;

    internal static IReadOnlyList<string> GetDroppedFiles(IDataTransfer? data) =>
        data?.TryGetFiles() is { } items ? CadStartFiles.FilterDroppedFiles(items.Select(item => item.TryGetLocalPath())) : [];
}
