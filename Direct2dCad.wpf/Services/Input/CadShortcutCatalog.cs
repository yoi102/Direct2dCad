using System.ComponentModel;
using System.Windows.Input;

namespace Direct2dCad.wpf.Services.Input;

/// <summary>Observable display strings for menu <c>InputGestureText</c> bindings; refreshes automatically when shortcuts change.</summary>
public sealed class CadShortcutDisplay : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    internal CadShortcutDisplay()
    {
        CadShortcuts.Changed += (_, _) => NotifyAll();
        Direct2dCad.Lang.CadUiText.Track(this, static display => display.NotifyAll());
    }

    private void NotifyAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    private static string ToolTipWithShortcut(string resourceKey, string shortcutId)
    {
        var label = Direct2dCad.Lang.CadUiText.Get(resourceKey);
        var gesture = CadShortcuts.GetDisplayGesture(shortcutId);
        return string.IsNullOrEmpty(gesture) ? label : $"{label} ({gesture})";
    }

    public string New => CadShortcuts.NewGesture;
    public string Open => CadShortcuts.OpenGesture;
    public string Save => CadShortcuts.SaveGesture;
    public string SaveAs => CadShortcuts.SaveAsGesture;
    public string Print => CadShortcuts.PrintGesture;
    public string CloseDocument => CadShortcuts.CloseDocumentGesture;
    public string OpenSettings => CadShortcuts.OpenSettingsGesture;
    public string DrawingRecovery => CadShortcuts.GetDisplayGesture("toolbox.drawing-assistant");
    public string GridToolTip => ToolTipWithShortcut("Grid", "canvas.ToggleGridDisplay");
    public string GridSnapToolTip => ToolTipWithShortcut("GridSnap", "canvas.ToggleGridSnap");
    public string ObjectSnapToolTip => ToolTipWithShortcut("ObjectSnap", "canvas.ToggleObjectSnap");
    public string OrthoToolTip => ToolTipWithShortcut("Ortho", "canvas.ToggleOrtho");
    public string PolarToolTip => ToolTipWithShortcut("Polar", "canvas.TogglePolar");
    public string FitToolTip => ToolTipWithShortcut("Fit", "canvas.FitToWindow");
}

/// <summary>
/// WPF view of the shared <see cref="CadShortcuts"/> catalog: maps WPF keys onto <see cref="CadKey"/>. The gesture
/// strings stay here so XAML can keep binding them with <c>x:Static keys:CadShortcutCatalog.*Gesture</c>.
/// </summary>
public static class CadShortcutCatalog
{
    public static CadShortcutDisplay Display { get; } = new();

    public static IReadOnlyList<CadShortcut> All => CadShortcuts.All;

    public static CadShortcut? Find(CadShortcutScope scope, Key key, ModifierKeys modifiers) =>
        CadShortcuts.Find(scope, ToCadKey(key), ToCadModifiers(modifiers));

    public static string NewGesture => CadShortcuts.NewGesture;
    public static string OpenGesture => CadShortcuts.OpenGesture;
    public static string SaveGesture => CadShortcuts.SaveGesture;
    public static string SaveAsGesture => CadShortcuts.SaveAsGesture;
    public static string PrintGesture => CadShortcuts.PrintGesture;
    public static string CloseDocumentGesture => CadShortcuts.CloseDocumentGesture;
    public static string OpenSettingsGesture => CadShortcuts.OpenSettingsGesture;

    public static CadKey ToCadKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => CadKey.A + (key - Key.A),
        >= Key.D0 and <= Key.D9 => CadKey.D0 + (key - Key.D0),
        >= Key.NumPad0 and <= Key.NumPad9 => CadKey.D0 + (key - Key.NumPad0),
        >= Key.F1 and <= Key.F12 => CadKey.F1 + (key - Key.F1),
        Key.Escape => CadKey.Escape,
        Key.Enter => CadKey.Enter,
        Key.Back => CadKey.Back,
        Key.Delete => CadKey.Delete,
        Key.Tab => CadKey.Tab,
        Key.Space => CadKey.Space,
        Key.Insert => CadKey.Insert,
        Key.Home => CadKey.Home,
        Key.End => CadKey.End,
        Key.PageUp => CadKey.PageUp,
        Key.PageDown => CadKey.PageDown,
        Key.Up => CadKey.Up,
        Key.Down => CadKey.Down,
        Key.Left => CadKey.Left,
        Key.Right => CadKey.Right,
        Key.Oem3 => CadKey.Backtick,
        Key.OemMinus or Key.Subtract => CadKey.Minus,
        Key.OemPlus or Key.Add => CadKey.Plus,
        Key.OemComma => CadKey.Comma,
        Key.OemPeriod or Key.Decimal => CadKey.Period,
        Key.OemQuestion or Key.Divide => CadKey.Slash,
        Key.Oem1 => CadKey.Semicolon,
        Key.OemOpenBrackets => CadKey.OpenBracket,
        Key.OemCloseBrackets => CadKey.CloseBracket,
        Key.OemPipe or Key.Oem5 => CadKey.Backslash,
        _ => CadKey.None,
    };

    public static CadKeyModifiers ToCadModifiers(ModifierKeys modifiers)
    {
        // Windows-key combinations are never catalog gestures; keep them from matching a plain gesture.
        if (modifiers.HasFlag(ModifierKeys.Windows)) return (CadKeyModifiers)(-1);
        return (modifiers.HasFlag(ModifierKeys.Control) ? CadKeyModifiers.Control : 0) |
               (modifiers.HasFlag(ModifierKeys.Shift) ? CadKeyModifiers.Shift : 0) |
               (modifiers.HasFlag(ModifierKeys.Alt) ? CadKeyModifiers.Alt : 0);
    }
}
