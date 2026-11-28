using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Direct2dCad.ViewModels.Settings.UserSettings;
using Direct2dCad.wpf.Services.Input;

namespace Direct2dCad.wpf.Views.Settings.UserSettings;

public partial class ShortcutsUserSettingsView : UserControl
{
    private Window? _hostWindow;
    private readonly KeyEventHandler _previewKeyDownHandler;

    public ShortcutsUserSettingsView()
    {
        InitializeComponent();
        _previewKeyDownHandler = OnHostPreviewKeyDown;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        DetachHost();
        _hostWindow = Window.GetWindow(this);
        _hostWindow?.AddHandler(Keyboard.PreviewKeyDownEvent, _previewKeyDownHandler, handledEventsToo: false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHost();
        if (DataContext is ShortcutsUserSettingsViewModel viewModel)
            viewModel.CancelRecordingCommand.Execute(null);
    }

    private void DetachHost()
    {
        if (_hostWindow is not null)
        {
            _hostWindow.RemoveHandler(Keyboard.PreviewKeyDownEvent, _previewKeyDownHandler);
            _hostWindow = null;
        }
    }

    private void OnHostPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not ShortcutsUserSettingsViewModel { RecordingItem: not null } viewModel)
            return;

        if (e.Key is Key.ImeProcessed or Key.DeadCharProcessed)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (IsModifierKey(key))
        {
            e.Handled = true;
            return;
        }

        var cadKey = CadShortcutCatalog.ToCadKey(key);
        var cadModifiers = CadShortcutCatalog.ToCadModifiers(Keyboard.Modifiers);
        if (viewModel.TryCaptureGesture(cadKey, cadModifiers))
            e.Handled = true;
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin or
        Key.System;
}
