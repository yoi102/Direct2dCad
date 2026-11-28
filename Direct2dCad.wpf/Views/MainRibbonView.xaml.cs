using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Direct2dCad.wpf.Views;

/// <summary>
/// Interaction logic for MainRibbonView.xaml
/// </summary>
public partial class MainRibbonView : UserControl
{
    public MainRibbonView()
    {
        InitializeComponent();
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
