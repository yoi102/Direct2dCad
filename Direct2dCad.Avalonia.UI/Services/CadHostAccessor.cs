using DialogHostAvalonia;
using global::Avalonia.Controls;

namespace Direct2dCad.Avalonia.Services;

/// <summary>
/// Host abstraction shared by Desktop (<see cref="Window"/>) and Browser (<c>ISingleViewApplicationLifetime</c>)
/// hosts so dialogs, accessibility announcements, culture refresh, and notifications work without requiring a Win32 window.
/// </summary>
public interface ICadHostAccessor
{
    MainView? MainView { get; }
    Window? Window { get; }
    TopLevel? TopLevel { get; }
    DialogHost? RootDialog { get; }
    bool SupportsSecondaryWindows { get; }
    void ShowNotification(string message);
    void FocusCanvas();
    void RefreshLocalizedPanels();
}

/// <summary>Default cross-platform host accessor backed by a <see cref="MainView"/> (and optional desktop <see cref="Window"/>).</summary>
public class CadHostAccessor : ICadHostAccessor
{
    public MainView? MainView { get; private set; }
    public Window? Window { get; private set; }
    public TopLevel? TopLevel => Window ?? (MainView is null ? null : global::Avalonia.Controls.TopLevel.GetTopLevel(MainView));
    public DialogHost? RootDialog => MainView?.RootDialogHost;
    public virtual bool SupportsSecondaryWindows => Window is not null;

    public void AttachView(MainView view, Window? window = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        MainView = view;
        Window = window;
    }

    public void ShowNotification(string message) => MainView?.ShowNotification(message);
    public void FocusCanvas() => MainView?.FocusCanvas();
    public void RefreshLocalizedPanels() => MainView?.RefreshLocalizedPanels();
}

/// <summary>Optional platform hooks that desktop hosts register without coupling the shared UI library to Win32.</summary>
public static class CadPlatformHooks
{
    public static Func<bool> ClipboardHasAttachment { get; set; } = static () => false;
}
