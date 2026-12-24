using Direct2dCad.ViewModels.Services.Input;
using global::Avalonia.Input;

namespace Direct2dCad.Avalonia.Services;

/// <summary>Avalonia view of the shared <see cref="CadShortcuts"/> catalog (the WPF host has the same adapter).</summary>
internal static class AvaloniaShortcuts
{
    public static CadShortcut? Find(CadShortcutScope scope, Key key, KeyModifiers modifiers) =>
        CadShortcuts.Find(scope, ToCadKey(key), ToCadModifiers(modifiers));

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

    public static Key FromCadKey(CadKey key) => key switch
    {
        >= CadKey.A and <= CadKey.Z => Key.A + (key - CadKey.A),
        >= CadKey.D0 and <= CadKey.D9 => Key.D0 + (key - CadKey.D0),
        >= CadKey.F1 and <= CadKey.F12 => Key.F1 + (key - CadKey.F1),
        CadKey.Escape => Key.Escape,
        CadKey.Enter => Key.Enter,
        CadKey.Back => Key.Back,
        CadKey.Delete => Key.Delete,
        CadKey.Tab => Key.Tab,
        CadKey.Space => Key.Space,
        CadKey.Insert => Key.Insert,
        CadKey.Home => Key.Home,
        CadKey.End => Key.End,
        CadKey.PageUp => Key.PageUp,
        CadKey.PageDown => Key.PageDown,
        CadKey.Up => Key.Up,
        CadKey.Down => Key.Down,
        CadKey.Left => Key.Left,
        CadKey.Right => Key.Right,
        CadKey.Backtick => Key.Oem3,
        CadKey.Minus => Key.OemMinus,
        CadKey.Plus => Key.OemPlus,
        CadKey.Comma => Key.OemComma,
        CadKey.Period => Key.OemPeriod,
        CadKey.Slash => Key.OemQuestion,
        CadKey.Semicolon => Key.Oem1,
        CadKey.OpenBracket => Key.OemOpenBrackets,
        CadKey.CloseBracket => Key.OemCloseBrackets,
        CadKey.Backslash => Key.OemPipe,
        _ => Key.None,
    };

    public static CadKeyModifiers ToCadModifiers(KeyModifiers modifiers)
    {
        // Meta (Windows-key) combinations are never catalog gestures; keep them from matching a plain gesture.
        if (modifiers.HasFlag(KeyModifiers.Meta)) return (CadKeyModifiers)(-1);
        return (modifiers.HasFlag(KeyModifiers.Control) ? CadKeyModifiers.Control : 0) |
               (modifiers.HasFlag(KeyModifiers.Shift) ? CadKeyModifiers.Shift : 0) |
               (modifiers.HasFlag(KeyModifiers.Alt) ? CadKeyModifiers.Alt : 0);
    }

    public static KeyGesture? ToKeyGesture(CadShortcut? shortcut)
    {
        if (shortcut is null)
            return null;
        var key = FromCadKey(shortcut.Key);
        if (key == Key.None)
            return null;
        var modifiers =
            (shortcut.Modifiers.HasFlag(CadKeyModifiers.Control) ? KeyModifiers.Control : KeyModifiers.None) |
            (shortcut.Modifiers.HasFlag(CadKeyModifiers.Shift) ? KeyModifiers.Shift : KeyModifiers.None) |
            (shortcut.Modifiers.HasFlag(CadKeyModifiers.Alt) ? KeyModifiers.Alt : KeyModifiers.None);
        return new KeyGesture(key, modifiers);
    }
}
