namespace Direct2dCad.ViewModels.Services.Input;

/// <summary>The main panes F6 / Shift+F6 move keyboard focus between.</summary>
public enum CadPane { Canvas, CommandLine, ToolPanel, AiAssistant }

/// <summary>
/// The pane order both hosts use for <see cref="CadShortcutAction.NextPane"/> and
/// <see cref="CadShortcutAction.PreviousPane"/>. A host reports which panes are on screen and focuses the result.
/// </summary>
public static class CadPaneNavigation
{
    public static IReadOnlyList<CadPane> Order { get; } =
        Array.AsReadOnly<CadPane>([CadPane.Canvas, CadPane.CommandLine, CadPane.ToolPanel, CadPane.AiAssistant]);

    /// <summary>
    /// The next available pane after <paramref name="current"/>, wrapping around. With no current pane (focus is in
    /// the ribbon, a menu or a document tab) F6 starts at the first pane and Shift+F6 at the last. Returns
    /// <see langword="null"/> when no other pane is available.
    /// </summary>
    public static CadPane? Next(CadPane? current, bool backwards, Func<CadPane, bool> isAvailable)
    {
        ArgumentNullException.ThrowIfNull(isAvailable);
        var count = Order.Count;
        var start = current is { } pane ? IndexOf(pane) : backwards ? count : -1;
        for (var step = 1; step <= count; step++)
        {
            var candidate = Order[((start + (backwards ? -step : step)) % count + count) % count];
            if (candidate != current && isAvailable(candidate)) return candidate;
        }
        return null;
    }

    public static CadPane? Next(CadShortcutAction action, CadPane? current, Func<CadPane, bool> isAvailable) => action switch
    {
        CadShortcutAction.NextPane => Next(current, backwards: false, isAvailable),
        CadShortcutAction.PreviousPane => Next(current, backwards: true, isAvailable),
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Not a pane navigation action."),
    };

    private static int IndexOf(CadPane pane)
    {
        for (var index = 0; index < Order.Count; index++)
            if (Order[index] == pane) return index;
        throw new ArgumentOutOfRangeException(nameof(pane), pane, null);
    }
}
