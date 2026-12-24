using DialogHostAvalonia;
using global::Avalonia.Controls;

namespace Direct2dCad.Avalonia.Services;

/// <summary>
/// The desktop application's main window, for Windows services that need an owner window or Win32 HWND.
/// Extends the cross-platform <see cref="ICadHostAccessor"/> contract shared with the browser host.
/// </summary>
internal interface IMainWindowAccessor : ICadHostAccessor
{
    /// <summary>The main window's native handle for Win32 owner and clipboard calls, or 0 when there is none.</summary>
    nint OwnerHandle { get; }
}

internal sealed class MainWindowAccessor : IMainWindowAccessor
{
    public MainWindow? MainWindowInstance { get; private set; }
    public MainView? MainView => MainWindowInstance?.ShellView;
    public Window? Window => MainWindowInstance;
    public TopLevel? TopLevel => MainWindowInstance;
    public DialogHost? RootDialog => MainWindowInstance?.ShellView.RootDialogHost;
    public bool SupportsSecondaryWindows => MainWindowInstance is not null;
    public nint OwnerHandle => MainWindowInstance?.TryGetPlatformHandle()?.Handle ?? 0;

    internal void Attach(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (MainWindowInstance is not null)
            throw new InvalidOperationException("The main window is already attached.");
        MainWindowInstance = window;
    }

    public void ShowNotification(string message) => MainWindowInstance?.ShowNotification(message);
    public void FocusCanvas() => MainWindowInstance?.FocusCanvas();
    public void RefreshLocalizedPanels() => MainWindowInstance?.RefreshLocalizedPanels();
}
