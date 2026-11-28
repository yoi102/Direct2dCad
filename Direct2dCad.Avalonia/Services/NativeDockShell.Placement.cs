using Avalonia.Platform;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.Avalonia.Services;

internal sealed partial class NativeDockShell
{
    internal readonly record struct ScreenArea(double X, double Y, double Width, double Height, double Scaling, bool IsPrimary);

    /// <summary>The screens connected now; restored floating windows are kept on one of them.</summary>
    internal Func<IReadOnlyList<Screen>>? Screens { get; set; }

    // Dock stores a floating window's position in physical pixels (Window.Position) and its size in
    // DIPs (Window.Width/Height). Evaluate placement in each monitor's own DIP space so mixed-DPI
    // setups keep exact grab thresholds and secondary-monitor window sizes.
    private (double X, double Y, double Width, double Height) PlaceOnScreen(double x, double y, double width, double height)
    {
        var screens = Screens?.Invoke();
        if (screens is not { Count: > 0 }) return (x, y, width, height);
        return PlaceOnScreen(
            x, y, width, height,
            screens.Select(screen => new ScreenArea(
                screen.WorkingArea.X, screen.WorkingArea.Y, screen.WorkingArea.Width, screen.WorkingArea.Height, screen.Scaling, screen.IsPrimary)).ToArray());
    }

    internal static (double X, double Y, double Width, double Height) PlaceOnScreen(
        double x, double y, double width, double height, IReadOnlyList<ScreenArea> screens)
    {
        if (screens.Count == 0) return (x, y, width, height);
        if (double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(width) && double.IsFinite(height))
        {
            foreach (var screen in screens)
            {
                var scale = ValidScale(screen.Scaling);
                var windowInDips = new CadWindowBounds(x / scale, y / scale, width, height);
                var areaInDips = new CadScreenWorkArea(
                    new(screen.X / scale, screen.Y / scale, screen.Width / scale, screen.Height / scale), screen.IsPrimary);
                if (CadFloatingWindowPlacement.EnsureReachable(windowInDips, [areaInDips]) == windowInDips)
                    return (x, y, width, height);
            }
        }

        var target = ChooseTargetScreen(x, y, width, height, screens);
        var targetScale = ValidScale(target.Scaling);
        var targetWindow = new CadWindowBounds(x / targetScale, y / targetScale, width, height);
        var targetArea = new CadScreenWorkArea(
            new(target.X / targetScale, target.Y / targetScale, target.Width / targetScale, target.Height / targetScale), target.IsPrimary);
        var placed = CadFloatingWindowPlacement.EnsureReachable(targetWindow, [targetArea]);
        return (placed.X * targetScale, placed.Y * targetScale, placed.Width, placed.Height);
    }

    private static ScreenArea ChooseTargetScreen(double x, double y, double width, double height, IReadOnlyList<ScreenArea> screens)
    {
        var primary = screens.FirstOrDefault(screen => screen.IsPrimary, screens[0]);
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return primary;
        var primaryScale = ValidScale(primary.Scaling);
        var centerX = x + (double.IsFinite(width) && width > 0 ? width * primaryScale / 2 : 0);
        var centerY = y + (double.IsFinite(height) && height > 0 ? height * primaryScale / 2 : 0);
        return screens.OrderBy(screen => DistanceSquared(centerX, centerY, screen)).First();
    }

    private static double DistanceSquared(double px, double py, ScreenArea area)
    {
        var dx = px < area.X ? area.X - px : px > area.X + area.Width ? px - (area.X + area.Width) : 0;
        var dy = py < area.Y ? area.Y - py : py > area.Y + area.Height ? py - (area.Y + area.Height) : 0;
        return dx * dx + dy * dy;
    }

    private static double ValidScale(double scaling) => double.IsFinite(scaling) && scaling > 0 ? scaling : 1.0;
}
