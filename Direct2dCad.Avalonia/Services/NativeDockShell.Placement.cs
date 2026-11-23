using Avalonia.Platform;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.Avalonia.Services;

internal sealed partial class NativeDockShell
{
    /// <summary>The screens connected now; restored floating windows are kept on one of them.</summary>
    internal Func<IReadOnlyList<Screen>>? Screens { get; set; }

    // Dock stores a floating window's position in physical pixels (Window.Position) and its size in
    // DIPs (Window.Width/Height), so the size is scaled to pixels for the screen test.
    private (double X, double Y, double Width, double Height) PlaceOnScreen(double x, double y, double width, double height)
    {
        var screens = Screens?.Invoke();
        if (screens is not { Count: > 0 }) return (x, y, width, height);
        var scale = (screens.FirstOrDefault(screen => screen.IsPrimary) ?? screens[0]).Scaling;
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        var window = new CadWindowBounds(x, y, width * scale, height * scale);
        var placed = CadFloatingWindowPlacement.EnsureReachable(window, screens.Select(screen => new CadScreenWorkArea(
            new(screen.WorkingArea.X, screen.WorkingArea.Y, screen.WorkingArea.Width, screen.WorkingArea.Height), screen.IsPrimary)).ToArray());
        return placed == window ? (x, y, width, height) : (placed.X, placed.Y, placed.Width / scale, placed.Height / scale);
    }
}
