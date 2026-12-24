using AvalonDock.Core;
using Avalonia.Controls;
using Direct2dCad.Avalonia.Services;

namespace Direct2dCad.Avalonia;

public partial class MainView
{
    private NativeDockShell? _nativeDock;
    private IToolbox? _autoShownTool;
    internal NativeDockShell NativeDock => _nativeDock!;
    internal Control? ToolView(IToolbox tool) =>
        _nativeDock is not null && _nativeDock.Tools.TryGetValue(tool, out var model) ? model.View : null;
    internal bool IsAutoHidden(IToolbox tool) => _nativeDock!.IsPinned(tool);
    internal bool IsAutoHideVisible => _nativeDock!.Root.PinnedDock is not null;

    private void InitializeDockChrome((IToolbox Tool, Control View)[] tools)
    {
        DockHost.Children.Remove(Documents);
        Documents.DataContext = _model;
        _nativeDock = new NativeDockShell(
            Documents,
            tools,
            _hostOptions.AllowFloatingDockWindows ? ConfigureFloatingShortcuts : null,
            initializeDefaults: true,
            allowFloatingWindows: _hostOptions.AllowFloatingDockWindows)
        {
            Screens = _hostOptions.GetScreens ?? (() => [])
        };
        var reset = new MenuItem();
        Loc.Track(reset, MenuItem.HeaderProperty, Direct2dCad.Lang.LangKeys.ResetDockLayout);
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(reset, "ResetDockLayout");
        reset.Click += (_, _) => { _nativeDock.ResetLayout(); _autoShownTool = null; UpdateToolPanels(); SaveDockWindows(); };
        PanelsMenu.Items.Add(new Separator());
        PanelsMenu.Items.Add(reset);

        var saved = _hostOptions.LoadDockState is not null
            ? _hostOptions.LoadDockState()
            : (!OperatingSystem.IsBrowser() ? SettingsPath.Read("dock-native.json", SettingsJsonContext.Default.NativeDockState) : null);
        if (saved is { Version: >= 2 })
        {
            try { _nativeDock.Restore(saved); }
            catch (InvalidDataException) { /* Invalid layouts use the default six-zone layout. */ }
        }
        else if (saved is not null && !OperatingSystem.IsBrowser() && !File.Exists(SettingsPath.Get("dock-native.pre-vs.json")))
        {
            SettingsPath.Write("dock-native.pre-vs.json", saved, SettingsJsonContext.Default.NativeDockState);
        }
        DockHost.Children.Add(_nativeDock.Control);
    }

    private void RefreshDockChrome()
    {
        if (_nativeDock is not null)
        {
            _nativeDock.Document.Title = Direct2dCad.Lang.CadUiText.Get("Documents");
            foreach (var (tool, model) in _nativeDock.Tools)
                model.Title = _toolTitles.TryGetValue(tool, out var title) ? title : tool.Title ?? model.Id;
        }
    }

    internal void SetAutoHidden(IToolbox tool, bool hidden) => _nativeDock!.Pin(tool, hidden);
    internal void ShowAutoTool(IToolbox tool) { _autoShownTool = tool; _nativeDock!.Preview(tool); }
    internal void HideAutoTool() { _nativeDock?.HidePreview(); _autoShownTool = null; }

    internal void ConfigureFloatingShortcuts(Window window)
    {
        CadConfirmationKeys.Attach(window);
        window.AddHandler(KeyDownEvent, HandleShortcut, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
        window.AddHandler(KeyDownEvent, ConfirmPanel, global::Avalonia.Interactivity.RoutingStrategies.Bubble);
        window.AddHandler(KeyDownEvent, CancelPanel, global::Avalonia.Interactivity.RoutingStrategies.Bubble);
    }
}
