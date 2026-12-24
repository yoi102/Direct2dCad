namespace Direct2dCad.Avalonia.Views;

public partial class StatusDetails : global::Avalonia.Controls.UserControl
{
    public StatusDetails() => InitializeComponent();

    // The flyout also closes on an outside click; the button matches WPF's details popup, which its close button closes.
    private void CloseViewSettings(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) => ViewSettingsButton.Flyout?.Hide();
}
