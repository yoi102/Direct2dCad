using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Direct2dCad.Lang;

namespace Direct2dCad.wpf.Views;

/// <summary>
/// Interaction logic for MainRibbonView.xaml
/// </summary>
public partial class MainRibbonView : UserControl
{
    private static readonly IReadOnlyDictionary<string, string> ToolModeResourceKeys =
        CadShortcuts.Definitions
            .Where(d => !string.IsNullOrEmpty(d.ToolMode))
            .ToDictionary(d => d.ToolMode!, d => d.ResourceKey, StringComparer.Ordinal);

    public MainRibbonView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        CadUiText.Track(this, static view => view.PostRefreshToolTips());
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CadShortcuts.Changed += OnShortcutsChanged;
        RefreshToolButtonToolTips();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CadShortcuts.Changed -= OnShortcutsChanged;
    }

    private void OnShortcutsChanged(object? sender, EventArgs e) => PostRefreshToolTips();

    private void PostRefreshToolTips()
    {
        if (Dispatcher.CheckAccess())
            RefreshToolButtonToolTips();
        else
            Dispatcher.BeginInvoke(RefreshToolButtonToolTips);
    }

    private void RefreshToolButtonToolTips()
    {
        foreach (var button in EnumerateLogicalButtons(this))
        {
            if (button.CommandParameter is string toolMode &&
                ToolModeResourceKeys.TryGetValue(toolMode, out var resourceKey))
            {
                var label = CadUiText.Get(resourceKey);
                var gesture = CadShortcuts.ForToolMode(toolMode)?.DisplayGesture;
                button.ToolTip = string.IsNullOrEmpty(gesture) ? label : $"{label} ({gesture})";
            }
        }
    }

    private static IEnumerable<ButtonBase> EnumerateLogicalButtons(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is ButtonBase button)
                yield return button;
            foreach (var descendant in EnumerateLogicalButtons(child))
                yield return descendant;
        }
    }

    private void RibbonDropDownButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            RefreshMenuShortcutGestures(menu);
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private static void RefreshMenuShortcutGestures(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            var shortcutId = AutomationProperties.GetAutomationId(item) switch
            {
                "NewBlankDocumentMenuItem" => "app.New",
                "OpenNativeDocumentMenuItem" => "app.Open",
                "SaveDocumentMenuItem" => "app.Save",
                "SaveAsDocumentMenuItem" => "app.SaveAs",
                _ => null
            };
            if (shortcutId is not null)
                item.InputGestureText = CadShortcuts.GetDisplayGesture(shortcutId);
        }
    }

    private void RibbonDropDownButton_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && sender is Button { ContextMenu: { } menu })
        {
            RibbonDropDownButton_OnClick(sender, e);
            menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.IsEnabled)?.Focus();
            e.Handled = true;
        }
    }
}
