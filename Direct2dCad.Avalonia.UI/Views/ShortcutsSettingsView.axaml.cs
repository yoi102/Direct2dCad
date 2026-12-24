using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.ViewModels.Settings.UserSettings;

namespace Direct2dCad.Avalonia.Views;

public partial class ShortcutsSettingsView : UserControl
{
    private TopLevel? _host;

    public ShortcutsSettingsView()
    {
        AvaloniaXamlLoader.Load(this);
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachHost();
        _host = TopLevel.GetTopLevel(this);
        _host?.AddHandler(InputElement.KeyDownEvent, OnHostKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachHost();
        if (DataContext is ShortcutsUserSettingsViewModel viewModel)
            viewModel.CancelRecordingCommand.Execute(null);
    }

    private void DetachHost()
    {
        if (_host is not null)
        {
            _host.RemoveHandler(InputElement.KeyDownEvent, OnHostKeyDown);
            _host = null;
        }
    }

    private void OnHostKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ShortcutsUserSettingsViewModel { RecordingItem: not null } viewModel)
            return;

        if (IsModifierKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        var cadKey = AvaloniaShortcuts.ToCadKey(e.Key);
        var cadModifiers = AvaloniaShortcuts.ToCadModifiers(e.KeyModifiers);
        if (viewModel.TryCaptureGesture(cadKey, cadModifiers))
            e.Handled = true;
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin;
}
