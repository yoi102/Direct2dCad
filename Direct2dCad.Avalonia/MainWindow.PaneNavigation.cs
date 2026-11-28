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
/// F6 / Shift+F6: moves keyboard focus between the canvas, the command line, the active tool panel and the AI panel,
/// in the shared <see cref="CadPaneNavigation"/> order (the WPF host has the same keys).
/// </summary>
public partial class MainWindow
{
    private WeakReference<Control>? _lastToolPanel;

    static MainWindow()
    {
        // Class handlers cover the main window and every floating tool window without per-window wiring.
        KeyDownEvent.AddClassHandler<Window>((window, e) => Of(window)?.NavigatePanes(window, e), RoutingStrategies.Tunnel);
        GotFocusEvent.AddClassHandler<Window>((window, e) => Of(window)?.RememberToolPanel(e.Source as Visual));
    }

    /// <summary>
    /// The main window <paramref name="visual"/> belongs to: its own window, or the main window that owns it, as it owns
    /// the floating tool windows and the dialogs. Null for a visual that is not shown or whose window has no main window.
    /// </summary>
    internal static MainWindow? Of(Visual? visual)
    {
        for (var window = visual is null ? null : TopLevel.GetTopLevel(visual) as Window; window is not null; window = window.Owner as Window)
            if (window is MainWindow main) return main;
        return null;
    }

    private void NavigatePanes(Window source, KeyEventArgs e)
    {
        if (e.Handled || AvaloniaShortcuts.Find(CadShortcutScope.Application, e.Key, e.KeyModifiers) is not
            { Action: CadShortcutAction.NextPane or CadShortcutAction.PreviousPane } shortcut) return;
        var current = PaneOf(e.Source as Visual);
        // Dialogs and other non-dock owned windows keep F6 to themselves; floating dock HostWindows stay in pane navigation.
        if (!ReferenceEquals(source, this) && current is null)
        {
            if (source is global::Dock.Avalonia.Controls.HostWindow)
                current = PaneOfHostWindow(source);
            else
                return;
        }
        e.Handled = true;
        if (RootDialog.IsOpen || CurrentEditor is { Canvas.IsRadialMenuActive: true }) return;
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

        // A pane that cannot take focus (a tool panel with nothing focusable in it) is skipped, so F6 never stalls.
        var from = current;
        for (var attempt = 0; attempt < targets.Count; attempt++)
        {
            if (CadPaneNavigation.Next(from, backwards, targets.ContainsKey) is not { } pane) return false;
            if (pane == CadPane.ToolPanel ? TryFocusToolPanel(toolPanels) : TryFocusPane(pane, targets[pane])) return true;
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

    /// <summary>The pane that contains <paramref name="element"/>, if any.</summary>
    internal CadPane? PaneOf(Visual? element)
    {
        if (element is null) return null;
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
        if (focused is null || _toolMenuItems.Count == 0) return;
        var panels = ToolPanels(shownOnly: false).ToArray();
        if (focused.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(panels.Contains) is { } panel) _lastToolPanel = new(panel);
    }

    private Views.EditorView? CurrentEditor => Documents.SelectedItem is TabItem { Content: Views.EditorView editor } ? editor : null;

    private Control? View(IToolbox tool) => _toolMenuItems.ContainsKey(tool) ? ToolView(tool) : null;

    /// <summary>The docked tool views other than the command line and the AI panel, which have their own panes.</summary>
    private IEnumerable<Control> ToolPanels(bool shownOnly) => _toolMenuItems.Keys
        .Where(tool => !ReferenceEquals(tool, _model.CommandLine) && !ReferenceEquals(tool, _model.AiAssistant))
        .Select(View).OfType<Control>().Where(view => !shownOnly || IsShown(view));

    private static bool IsShown(Control control) => control.IsEffectivelyVisible && TopLevel.GetTopLevel(control) is not null;
}
