using AvalonDock.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.Avalonia;

/// <summary>
/// F6 / Shift+F6 pane navigation shared across Desktop (main window + floating windows) and Browser single-view hosts.
/// </summary>
public partial class MainView
{
    private WeakReference<Control>? _lastToolPanel;

    static MainView()
    {
        KeyDownEvent.AddClassHandler<TopLevel>((topLevel, e) => Of(topLevel)?.NavigatePanes(topLevel, e), RoutingStrategies.Tunnel);
        GotFocusEvent.AddClassHandler<TopLevel>((topLevel, e) => Of(topLevel)?.RememberToolPanel(e.Source as Visual));
    }

    internal static MainView? Of(Visual? visual)
    {
        if (visual is null)
            return null;
        if (visual.FindAncestorOfType<MainView>(includeSelf: true) is { } direct)
            return direct;
        if (TopLevel.GetTopLevel(visual) is { } topLevel)
        {
            if (topLevel.FindDescendantOfType<MainView>() is { } inTopLevel)
                return inTopLevel;
            for (var window = (topLevel as Window)?.Owner as Window; window is not null; window = window.Owner as Window)
            {
                if (window.FindDescendantOfType<MainView>() is { } owned)
                    return owned;
            }
        }
        return null;
    }

    private void NavigatePanes(TopLevel source, KeyEventArgs e)
    {
        if (e.Handled || AvaloniaShortcuts.Find(CadShortcutScope.Application, e.Key, e.KeyModifiers) is not
            { Action: CadShortcutAction.NextPane or CadShortcutAction.PreviousPane } shortcut)
            return;

        var current = PaneOf(e.Source as Visual);
        var myTopLevel = TopLevel.GetTopLevel(this);
        if (!ReferenceEquals(source, myTopLevel) && current is null)
        {
            if (source is global::Dock.Avalonia.Controls.HostWindow hostWindow)
                current = PaneOfHostWindow(hostWindow);
            else
                return;
        }
        e.Handled = true;
        if (RootDialog.IsOpen || CurrentEditor is { Canvas.IsRadialMenuActive: true })
            return;
        MovePane(current, shortcut.Action == CadShortcutAction.PreviousPane);
    }

    internal bool MovePane(CadPane? current, bool backwards)
    {
        var targets = new Dictionary<CadPane, Control>();
        if (CurrentEditor is { } editor && IsShown(editor.Canvas)) targets[CadPane.Canvas] = editor.Canvas;
        if (View(_model.CommandLine)?.FindControl<TextBox>("Input") is { } input && IsShown(input)) targets[CadPane.CommandLine] = input;
        var toolPanels = OrderedToolPanels();
        if (toolPanels.Length > 0) targets[CadPane.ToolPanel] = toolPanels[0];
        if (View(_model.AiAssistant)?.FindControl<TextBox>("Prompt") is { } prompt && IsShown(prompt)) targets[CadPane.AiAssistant] = prompt;

        var from = current;
        for (var attempt = 0; attempt < targets.Count; attempt++)
        {
            if (CadPaneNavigation.Next(from, backwards, targets.ContainsKey) is not { } pane)
                return false;
            if (pane == CadPane.ToolPanel ? TryFocusToolPanel(toolPanels) : TryFocusPane(pane, targets[pane]))
                return true;
            from = pane;
        }
        return false;
    }

    private Control[] OrderedToolPanels()
    {
        var panels = ToolPanels(shownOnly: true).ToArray();
        if (_lastToolPanel?.TryGetTarget(out var last) == true && panels.Contains(last))
            return [last, .. panels.Where(panel => !ReferenceEquals(panel, last))];
        return panels;
    }

    private static bool TryFocusToolPanel(IReadOnlyList<Control> panels)
    {
        foreach (var panel in panels)
        {
            var focusables = panel.GetVisualDescendants().OfType<InputElement>()
                .Where(element => element is { Focusable: true, IsEffectivelyEnabled: true, IsEffectivelyVisible: true } &&
                    KeyboardNavigation.GetIsTabStop(element))
                .ToArray();
            if (focusables.Length == 0)
                continue;
            (TopLevel.GetTopLevel(panel) as Window)?.Activate();
            foreach (var element in focusables)
            {
                if (element.Focus(NavigationMethod.Tab))
                    return true;
            }
        }
        return false;
    }

    private CadPane PaneOfHostWindow(Window host)
    {
        if (View(_model.CommandLine) is { } commandLine && IsShown(commandLine) && ReferenceEquals(TopLevel.GetTopLevel(commandLine), host))
            return CadPane.CommandLine;
        if (View(_model.AiAssistant) is { } assistant && IsShown(assistant) && ReferenceEquals(TopLevel.GetTopLevel(assistant), host))
            return CadPane.AiAssistant;
        return CadPane.ToolPanel;
    }

    private bool TryFocusPane(CadPane pane, Control target)
    {
        if (pane == CadPane.Canvas) { FocusCanvas(); return target.IsFocused; }
        (TopLevel.GetTopLevel(target) as Window)?.Activate();
        return target.Focus(NavigationMethod.Tab);
    }

    internal CadPane? PaneOf(Visual? element)
    {
        if (element is null)
            return null;
        var commandLine = View(_model.CommandLine);
        var assistant = View(_model.AiAssistant);
        var panels = ToolPanels(shownOnly: false).ToArray();
        foreach (var visual in element.GetSelfAndVisualAncestors())
        {
            if (visual is Controls.CadCanvas or Views.EditorView) return CadPane.Canvas;
            if (ReferenceEquals(visual, commandLine)) return CadPane.CommandLine;
            if (ReferenceEquals(visual, assistant)) return CadPane.AiAssistant;
            if (visual is Control control && panels.Contains(control)) return CadPane.ToolPanel;
        }
        return null;
    }

    private void RememberToolPanel(Visual? focused)
    {
        if (focused is null || _toolMenuItems.Count == 0)
            return;
        var panels = ToolPanels(shownOnly: false).ToArray();
        if (focused.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(panels.Contains) is { } panel)
            _lastToolPanel = new(panel);
    }

    private Views.EditorView? CurrentEditor => Documents.SelectedItem is TabItem { Content: Views.EditorView editor } ? editor : null;

    private Control? View(IToolbox tool) => _toolMenuItems.ContainsKey(tool) ? ToolView(tool) : null;

    private IEnumerable<Control> ToolPanels(bool shownOnly) => _toolMenuItems.Keys
        .Where(tool => !ReferenceEquals(tool, _model.CommandLine) && !ReferenceEquals(tool, _model.AiAssistant))
        .Select(View).OfType<Control>().Where(view => !shownOnly || IsShown(view));

    private static bool IsShown(Control control) => control.IsEffectivelyVisible && TopLevel.GetTopLevel(control) is not null;
}
