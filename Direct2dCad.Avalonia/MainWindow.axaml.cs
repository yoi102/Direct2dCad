using AvalonDock.Core;
using Avalonia;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Input;
using Direct2dCad.ViewModels.Services.Platform;
using global::Avalonia.Controls;
using global::Avalonia.Controls.ApplicationLifetimes;

namespace Direct2dCad.Avalonia;

public partial class MainWindow : Window
{
    private readonly MainView _shell = null!;
    private bool _closed;

    internal MainView ShellView => _shell;
    internal MainViewModel Model => _shell.Model;
    internal NativeDockShell NativeDock => _shell.NativeDock;
    internal Task? PendingExitConfirmation => _shell.PendingExitConfirmation;
    internal bool IsAutoHideVisible => _shell.IsAutoHideVisible;

    public MainWindow()
    {
        ConfigureIntegratedTitleBar();
        InitializeComponent();
        ExtendIntegratedTitleBar();
    }

    internal MainWindow(MainViewModel model, SnackbarService messages, IToolboxLayoutSettingsStore settings, IDialogService dialogs, CloudWorkspaceService? cloud = null)
    {
        ConfigureIntegratedTitleBar();
        InitializeComponent();
        ExtendIntegratedTitleBar();
        DataContext = model;

        if (Services.CanvasInputTrace.Enabled)
            Title = "Direct2dCad · " + (Environment.GetEnvironmentVariable("DIRECT2DCAD_CANVAS_PROBE_TITLE") ?? "右键诊断");

        _shell = new MainView(model, messages, settings, dialogs, new MainViewHostOptions
        {
            AllowFloatingDockWindows = true,
            ShowWindowCaptionReserve = true,
            ShowTopmostToggle = true,
            EnableRecoveryCapture = true,
            EnableUpdateCheck = true,
            TitleText = Services.CanvasInputTrace.Enabled ? (Title ?? "Direct2dCad") : "Direct2dCad",
            GetScreens = () => Screens?.All ?? [],
            ShowApplicationMenu = screenPoint => WindowsSystemMenu.Show(this, new PixelPoint((int)Math.Round(screenPoint.X), (int)Math.Round(screenPoint.Y))),
            OpenCloudWorkspace = cloud is null ? null : () => _ = cloud.OpenDialogAsync(model)
        });
        Content = _shell;
        RegisterShellNames();
        global::Avalonia.Input.DragDrop.SetAllowDrop(this, true);
        AddHandler(global::Avalonia.Input.DragDrop.DragEnterEvent, (_, e) => _shell.HandleFileDragOver(e), global::Avalonia.Interactivity.RoutingStrategies.Bubble);
        AddHandler(global::Avalonia.Input.DragDrop.DragOverEvent, (_, e) => _shell.HandleFileDragOver(e), global::Avalonia.Interactivity.RoutingStrategies.Bubble);
        AddHandler(global::Avalonia.Input.DragDrop.DropEvent, (_, e) => _shell.HandleFileDrop(e), global::Avalonia.Interactivity.RoutingStrategies.Bubble);

        Opened += (_, _) => _shell.OnHostOpened();
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _shell.Shutdown();
        };
    }

    private void RegisterShellNames()
    {
        if (NameScope.GetNameScope(_shell) is { } shellScope)
            NameScope.SetNameScope(this, shellScope);
    }

    private void ConfigureIntegratedTitleBar()
    {
        Win32Properties.AddWindowStylesCallback(this, static (style, exStyle) => (style & ~0x00400000u, exStyle));
    }

    private void ExtendIntegratedTitleBar()
    {
        WindowDecorationsTheme = (global::Avalonia.Styling.ControlTheme)Resources["CadMainWindowDecorations"]!;
        ExtendClientAreaToDecorationsHint = true;
    }

    internal static MainWindow? Of(Visual? visual)
    {
        for (var window = visual is null ? null : TopLevel.GetTopLevel(visual) as Window; window is not null; window = window.Owner as Window)
            if (window is MainWindow main) return main;
        return null;
    }

    internal static IReadOnlyList<string> GetDroppedFiles(global::Avalonia.Input.IDataTransfer? data) => MainView.GetDroppedFiles(data);
    internal void ShowNotification(string text) => _shell.ShowNotification(text);
    internal void FocusCanvas() => _shell.FocusCanvas();
    internal void RefreshLocalizedPanels() => _shell.RefreshLocalizedPanels();
    internal Control? ToolView(IToolbox tool) => _shell.ToolView(tool);
    internal bool IsAutoHidden(IToolbox tool) => _shell.IsAutoHidden(tool);
    internal void SetAutoHidden(IToolbox tool, bool hidden) => _shell.SetAutoHidden(tool, hidden);
    internal void ShowAutoTool(IToolbox tool) => _shell.ShowAutoTool(tool);
    internal void HideAutoTool() => _shell.HideAutoTool();
    internal void DockTool(IToolbox tool, DockZone zone) => _shell.DockTool(tool, zone);
    internal void FloatTool(IToolbox tool) => _shell.FloatTool(tool);
    internal void ConfigureFloatingShortcuts(Window window) => _shell.ConfigureFloatingShortcuts(window);
    internal bool MovePane(CadPane? current, bool backwards) => _shell.MovePane(current, backwards);
    internal CadPane? PaneOf(Visual? element) => _shell.PaneOf(element);
    internal Task<bool> ConfirmApplicationExitAsync() => Model.ConfirmApplicationExitAsync();

    internal void CloseForSmoke(int exitCode)
    {
        _closed = true;
        _shell.Shutdown();
        if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
            lifetime.Shutdown(exitCode);
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closed)
            return;
        if (!Model.ApplicationExit.OnClosing(_shell.SaveLayoutForExitAsync, CloseAfterExitConfirmed, ReportExitFailure))
            e.Cancel = true;
    }

    private void CloseAfterExitConfirmed()
    {
        _closed = true;
        Close();
    }

    private void ReportExitFailure(Exception ex)
    {
        AppCrashLog.Write(ex, "Exit confirmation");
        ShowNotification(ex.Message);
    }
}
