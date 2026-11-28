using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Direct2dCad.ViewModels;
using Direct2dCad.wpf.Controls;
using Direct2dCad.wpf.Views;
using Direct2dCad.wpf.Views.Toolboxes;

namespace Direct2dCad.wpf.Services.Input;

/// <summary>
/// F6 / Shift+F6: moves keyboard focus between the canvas, the command line, the active tool panel and the AI panel,
/// in the shared <see cref="CadPaneNavigation"/> order, across the main window and its floating windows.
/// </summary>
internal static class CadPaneNavigator
{
    private static WeakReference<UserControl>? _lastToolPanel;

    /// <summary>Remembers the tool panel that last had keyboard focus; F6 returns to it.</summary>
    internal static void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is UserControl panel && IsToolPanel(panel)) _lastToolPanel = new(panel);
    }

    internal static bool Move(Window owner, DependencyObject? focusedElement, bool backwards)
    {
        var (windows, roots) = CollectRoots(owner);
        var targets = new Dictionary<CadPane, UIElement>();
        if (FindCanvas(owner, roots) is { } canvas) targets[CadPane.Canvas] = canvas;
        if (Visible<CommandLineToolboxView>(roots).FirstOrDefault() is { } terminal) targets[CadPane.CommandLine] = terminal.CommandInput;
        var toolPanels = OrderedToolPanels(roots);
        if (toolPanels.Length > 0) targets[CadPane.ToolPanel] = toolPanels[0];
        if (Visible<AiAssistantToolboxView>(roots).FirstOrDefault() is { } assistant) targets[CadPane.AiAssistant] = assistant.PromptTextBox;

        // A pane that cannot take focus (a tool panel with nothing focusable in it) is skipped, so F6 never stalls.
        var from = PaneOf(focusedElement);
        for (var attempt = 0; attempt < targets.Count; attempt++)
        {
            if (CadPaneNavigation.Next(from, backwards, targets.ContainsKey) is not { } pane) return false;
            if (pane == CadPane.ToolPanel)
            {
                foreach (var panel in toolPanels)
                {
                    if (FindFirstFocusable(panel) is { } focusable)
                    {
                        ActivateOwningWindow(panel, windows);
                        if (focusable.Focus() || FocusFirst(panel)) return true;
                    }
                }
            }
            else
            {
                var target = targets[pane];
                if (target is { Focusable: true, IsEnabled: true, IsVisible: true })
                {
                    ActivateOwningWindow(target, windows);
                    if (target.Focus()) return true;
                }
            }
            from = pane;
        }
        return false;
    }

    /// <summary>The pane that contains <paramref name="element"/>, if any.</summary>
    internal static CadPane? PaneOf(DependencyObject? element)
    {
        for (var current = element; current is not null; current = Parent(current))
        {
            switch (current)
            {
                case CadCanvas or CadDocumentView: return CadPane.Canvas;
                case CommandLineToolboxView: return CadPane.CommandLine;
                case AiAssistantToolboxView: return CadPane.AiAssistant;
                case UserControl panel when IsToolPanel(panel): return CadPane.ToolPanel;
            }
        }
        return null;
    }

    /// <summary>A docked tool view (layers, blocks, properties, ...); the command line and the AI panel have their own pane.</summary>
    internal static bool IsToolPanel(UserControl control) =>
        control.GetType().Namespace == typeof(CommandLineToolboxView).Namespace &&
        control is not (CommandLineToolboxView or AiAssistantToolboxView);

    private static CadCanvas? FindCanvas(Window owner, IEnumerable<DependencyObject> roots)
    {
        var canvases = Visible<CadCanvas>(roots).ToArray();
        var document = (owner.DataContext as MainViewModel)?.CurrentEditorTabViewModel?.CadDocumentViewModel;
        return canvases.FirstOrDefault(canvas => ReferenceEquals(canvas.DocumentViewModel, document)) ?? canvases.FirstOrDefault();
    }

    private static UserControl[] OrderedToolPanels(IEnumerable<DependencyObject> roots)
    {
        var panels = Visible<UserControl>(roots).Where(IsToolPanel).ToArray();
        if (_lastToolPanel?.TryGetTarget(out var last) == true && panels.Contains(last))
            return [last, .. panels.Where(panel => !ReferenceEquals(panel, last))];
        return panels;
    }

    private static void ActivateOwningWindow(DependencyObject target, IReadOnlyList<Window> windows)
    {
        if (Window.GetWindow(target) is { } direct)
        {
            direct.Activate();
            return;
        }
        if (target is Visual visual && PresentationSource.FromVisual(visual) is HwndSource { IsDisposed: false } source)
        {
            var rootHandle = GetAncestor(source.Handle, 2 /* GA_ROOT */);
            if (rootHandle != IntPtr.Zero)
            {
                foreach (var window in windows)
                {
                    if (new WindowInteropHelper(window).Handle == rootHandle)
                    {
                        window.Activate();
                        return;
                    }
                }
            }
        }
    }

    private static UIElement? FindFirstFocusable(UIElement panel) =>
        Descendants(panel).OfType<UIElement>().FirstOrDefault(element =>
            element is { Focusable: true, IsEnabled: true, IsVisible: true } && KeyboardNavigation.GetIsTabStop(element));

    private static bool FocusFirst(UIElement panel)
    {
        foreach (var element in Descendants(panel).OfType<UIElement>())
            if (element is { Focusable: true, IsEnabled: true, IsVisible: true } && KeyboardNavigation.GetIsTabStop(element) &&
                element.Focus())
                return true;
        return false;
    }

    private static IEnumerable<T> Visible<T>(IEnumerable<DependencyObject> roots) where T : UIElement =>
        roots.SelectMany(Descendants).OfType<T>().Where(element => element.IsVisible);

    private static (List<Window> Windows, DependencyObject[] Roots) CollectRoots(Window owner)
    {
        var windows = new List<Window> { owner };
        var router = CadWindowShortcutRouter.Resolve(owner);
        if (router is not null && System.Windows.Application.Current is { } application && application.CheckAccess())
            foreach (Window window in application.Windows)
                if (window != owner && ReferenceEquals(CadWindowShortcutRouter.Resolve(window), router)) windows.Add(window);
        var roots = new List<DependencyObject>(windows);

        // AvalonDock can host floating content in a child HWND with its own presentation source (see CadEscapeHandler).
        var handles = windows.Select(window => new WindowInteropHelper(window).Handle).Where(handle => handle != IntPtr.Zero).ToHashSet();
        foreach (var source in PresentationSource.CurrentSources.OfType<HwndSource>())
            if (!source.IsDisposed && source.Dispatcher == owner.Dispatcher && source.RootVisual is { } root and not Window &&
                handles.Contains(GetAncestor(source.Handle, 2 /* GA_ROOT */)))
                roots.Add(root);
        return (windows, roots.ToArray());
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        yield return parent;
        if (parent is not Visual) yield break;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    private static DependencyObject? Parent(DependencyObject element) =>
        (element is Visual ? VisualTreeHelper.GetParent(element) : null) ??
        (element is FrameworkContentElement content ? content.Parent : null) ?? LogicalTreeHelper.GetParent(element);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);
}
