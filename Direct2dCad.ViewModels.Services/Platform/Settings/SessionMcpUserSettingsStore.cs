using Direct2dCad.Client.Common.Settings;

namespace Direct2dCad.ViewModels.Services.Platform;

/// <summary>
/// Keeps MCP settings supplied for one launch (<c>--mcp-port</c>, <c>--mcp-token</c>,
/// <c>DIRECT2DCAD_MCP_TOKEN</c>, or a start by the MCP stdio bridge) out of the saved user
/// settings. Listener overrides (<c>IsEnabled</c>/<c>Port</c>) and access-token overrides are
/// tracked independently so changing the port or enabling MCP (including through
/// <c>set_application_settings</c>) never writes a launch-only environment token to disk, while
/// explicitly changing or generating the token in the settings dialog saves it and ends the
/// token override.
/// </summary>
public sealed class SessionMcpUserSettingsStore(IUserSettingsStore inner) : IUserSettingsStore
{
    private readonly object _gate = new();
    private CadMcpUserSettings? _saved;
    private (bool IsEnabled, int Port)? _sessionListener;
    private string? _sessionToken;

    /// <summary>True while any launch-only MCP override (listener or token) is still in effect.</summary>
    public bool HasSessionOverride
    {
        get { lock (_gate) return _sessionListener is not null || _sessionToken is not null; }
    }

    public CadUserSettings Load()
    {
        var settings = inner.Load();
        lock (_gate)
        {
            _saved = Copy(settings.Mcp);
            if (_sessionListener is { } listener)
            {
                settings.Mcp.IsEnabled = listener.IsEnabled;
                settings.Mcp.Port = listener.Port;
            }
            if (_sessionToken is { } token)
                settings.Mcp.AccessToken = token;
        }
        return settings;
    }

    /// <summary>Makes <paramref name="effective"/> the MCP section for this session only.</summary>
    public void UseForSession(CadMcpUserSettings effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        lock (_gate)
        {
            _saved ??= Copy(inner.Load().Mcp);
            _sessionListener = effective.IsEnabled != _saved.IsEnabled || effective.Port != _saved.Port
                ? (effective.IsEnabled, effective.Port)
                : null;
            var effectiveToken = NormalizeToken(effective.AccessToken);
            var savedToken = NormalizeToken(_saved.AccessToken);
            _sessionToken = !string.Equals(effectiveToken, savedToken, StringComparison.Ordinal)
                ? effectiveToken
                : null;
        }
    }

    public void Save(CadUserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            if (_sessionListener is null && _sessionToken is null)
            {
                inner.Save(settings);
                _saved = Copy(settings.Mcp);
                return;
            }

            var keepSavedListener = _sessionListener is { } listener &&
                settings.Mcp.IsEnabled == listener.IsEnabled &&
                settings.Mcp.Port == listener.Port;
            var keepSavedToken = _sessionToken is not null &&
                string.Equals(NormalizeToken(settings.Mcp.AccessToken), _sessionToken, StringComparison.Ordinal);

            var stored = settings.Clone();
            if (keepSavedListener)
            {
                stored.Mcp.IsEnabled = _saved!.IsEnabled;
                stored.Mcp.Port = _saved.Port;
            }
            if (keepSavedToken)
                stored.Mcp.AccessToken = _saved!.AccessToken;

            inner.Save(stored);
            _saved = Copy(stored.Mcp);
            if (!keepSavedListener)
                _sessionListener = null;
            if (!keepSavedToken)
                _sessionToken = null;
        }
    }

    private static string NormalizeToken(string? token) => token?.Trim() ?? string.Empty;

    private static CadMcpUserSettings Copy(CadMcpUserSettings source) =>
        new() { IsEnabled = source.IsEnabled, Port = source.Port, AccessToken = source.AccessToken };
}
