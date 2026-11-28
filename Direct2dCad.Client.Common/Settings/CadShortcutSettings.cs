namespace Direct2dCad.Client.Common.Settings;

/// <summary>
/// User-owned keyboard shortcut overrides. Stores only bindings that differ from the built-in
/// defaults: an invariant gesture string (such as <c>"Ctrl+Alt+L"</c>) overrides the shortcut,
/// while an empty string explicitly disables (unbinds) it.
/// </summary>
public sealed class CadShortcutSettings
{
    public Dictionary<string, string> Bindings { get; set; } = new(StringComparer.Ordinal);

    public void Normalize()
    {
        if (Bindings is null)
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal);
            return;
        }

        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawKey, rawValue) in Bindings)
        {
            var key = rawKey?.Trim();
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
                continue;

            var value = rawValue?.Trim() ?? string.Empty;
            if (value.Length > 64)
                continue;

            normalized[key] = value;
        }

        Bindings = normalized;
    }

    public CadShortcutSettings Clone()
    {
        Normalize();
        return new CadShortcutSettings
        {
            Bindings = new Dictionary<string, string>(Bindings, StringComparer.Ordinal)
        };
    }
}
