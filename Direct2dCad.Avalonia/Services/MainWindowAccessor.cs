namespace Direct2dCad.Avalonia.Services;

/// <summary>
/// The application's main window, for the services that need an owner for their dialogs, a native owner handle, the
/// clipboard or the root dialog host. Views find their main window through <see cref="MainWindow.Of"/> instead.
/// </summary>
internal interface IMainWindowAccessor
{
    /// <summary>The main window, or null before the application has created it (and always in the offscreen GPU probe).</summary>
    MainWindow? Window { get; }

    /// <summary>The main window's native handle for Win32 owner and clipboard calls, or 0 when there is none.</summary>
    nint OwnerHandle { get; }
}

internal sealed class MainWindowAccessor : IMainWindowAccessor
{
    public MainWindow? Window { get; private set; }
    public nint OwnerHandle => Window?.TryGetPlatformHandle()?.Handle ?? 0;

    /// <summary>Called once by the application when it creates the main window.</summary>
    internal void Attach(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (Window is not null) throw new InvalidOperationException("The main window is already attached.");
        Window = window;
    }
}
