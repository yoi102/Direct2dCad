namespace Direct2dCad.ViewModels.Services.Platform;

/// <summary>A window or screen rectangle in desktop coordinates (Y grows downwards).</summary>
public readonly record struct CadWindowBounds(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>The working area of one connected screen, in the same units as the window bounds.</summary>
public readonly record struct CadScreenWorkArea(CadWindowBounds Area, bool IsPrimary);

/// <summary>
/// Keeps a restored floating panel reachable. A saved position can point at a monitor that is no
/// longer connected (for example after undocking a laptop), which would open the panel off-screen.
/// </summary>
public static class CadFloatingWindowPlacement
{
    /// <summary>The top strip of a window that holds its title bar and can be dragged.</summary>
    public const double TitleBarHeight = 32;

    /// <summary>How much of that strip must lie on one screen for the window to be grabbed.</summary>
    public const double MinimumGrabWidth = 96;
    public const double MinimumGrabHeight = 16;

    public static bool IsReachable(CadWindowBounds window, IReadOnlyList<CadScreenWorkArea> screens)
    {
        ArgumentNullException.ThrowIfNull(screens);
        var titleHeight = Math.Min(TitleBarHeight, window.Height);
        foreach (var screen in screens)
        {
            var area = screen.Area;
            var visibleWidth = Math.Min(window.Right, area.Right) - Math.Max(window.X, area.X);
            var visibleHeight = Math.Min(window.Y + titleHeight, area.Bottom) - Math.Max(window.Y, area.Y);
            if (visibleWidth >= Math.Min(MinimumGrabWidth, window.Width) &&
                visibleHeight >= Math.Min(MinimumGrabHeight, titleHeight))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns <paramref name="window"/> unchanged when its title bar can be grabbed on some screen;
    /// otherwise moves it (and shrinks it if needed) inside the primary screen's working area.
    /// </summary>
    public static CadWindowBounds EnsureReachable(CadWindowBounds window, IReadOnlyList<CadScreenWorkArea> screens)
    {
        ArgumentNullException.ThrowIfNull(screens);
        var usable = screens.Where(screen => IsUsable(screen.Area)).ToArray();
        if (usable.Length == 0 || !IsUsable(window) || IsReachable(window, usable))
            return window;

        var target = usable.FirstOrDefault(screen => screen.IsPrimary, usable[0]).Area;
        var width = Math.Min(window.Width, target.Width);
        var height = Math.Min(window.Height, target.Height);
        return new(
            Math.Clamp(window.X, target.X, target.Right - width),
            Math.Clamp(window.Y, target.Y, target.Bottom - height),
            width,
            height);
    }

    private static bool IsUsable(CadWindowBounds area) => IsFinite(area) && area.Width > 0 && area.Height > 0;

    private static bool IsFinite(CadWindowBounds bounds) =>
        double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) &&
        double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height);
}
