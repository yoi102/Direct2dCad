using AvalonDock.Core;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.ViewModels.Toolboxes;

namespace Direct2dCad.Avalonia;

public partial class MainView
{
    private readonly Dictionary<IToolbox, string> _toolTitles = [];

    internal void DockTool(IToolbox tool, DockZone zone) => _nativeDock!.Dock(tool, zone);

    internal void FloatTool(IToolbox tool) => _nativeDock!.Float(tool);

    internal void RefreshLocalizedPanels()
    {
        foreach (var (tool, menu) in _toolMenuItems)
        {
            var key = tool switch
            {
                DocumentExplorerToolboxViewModel => "Documents",
                LayersToolboxViewModel => "Layers",
                BlocksToolboxViewModel => "Blocks",
                EntityPropertiesToolboxViewModel => "Property",
                DrawingRecoveryToolboxViewModel => "DrawingRecovery",
                EntitySearchToolboxViewModel => "EntitySearch",
                SelectionFilterToolboxViewModel => "SelectionFilter",
                CommandLineToolboxViewModel => "Terminal",
                MessageToolboxViewModel => "Messages",
                _ => "AiAssistant"
            };
            var localized = Direct2dCad.Lang.CadUiText.Get(key);
            _toolTitles[tool] = localized;
            menu.Header = localized;
        }
        RefreshDockChrome();
        RefreshStatus();
        RefreshShortcutGestures();
    }

    internal void SaveDockWindows()
    {
        if (_nativeDock is null)
            return;
        var state = _nativeDock.Capture();
        if (_hostOptions.SaveDockState is not null)
            _hostOptions.SaveDockState(state);
        else if (!OperatingSystem.IsBrowser())
            SettingsPath.Write("dock-native.json", state, SettingsJsonContext.Default.NativeDockState);
    }
}
