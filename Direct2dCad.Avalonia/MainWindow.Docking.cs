using AvalonDock.Core;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.ViewModels.Toolboxes;

namespace Direct2dCad.Avalonia;

public partial class MainWindow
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

    private void SaveDockWindows()
    {
        if (_nativeDock is not null)
            SettingsPath.Write("dock-native.json", _nativeDock.Capture(), SettingsJsonContext.Default.NativeDockState);
    }
}
