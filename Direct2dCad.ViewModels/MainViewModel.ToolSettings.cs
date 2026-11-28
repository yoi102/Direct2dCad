using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Localization;

namespace Direct2dCad.ViewModels;

public partial class MainViewModel
{
    internal JsonElement GetApplicationSettingsForTools()
    {
        var mcpStatus = _mcpService?.Status;
        var settings = JsonSerializer.SerializeToNode(_userSettings, CadToolSettingsJsonContext.Default.CadUserSettings)!;
        // The MCP access token is a secret that guards the tools themselves: agents never read it.
        (settings["mcp"] as JsonObject)?.Remove("access_token");
        var result = new JsonObject
        {
            ["settings"] = settings,
            ["radial_actions"] = new JsonArray(Enum.GetNames<CadRadialMenuAction>().Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
            ["shortcut_ids"] = new JsonArray(Direct2dCad.ViewModels.Services.Input.CadShortcuts.Definitions.Select(d => (JsonNode?)JsonValue.Create(d.Id)).ToArray()),
            ["mcp_service"] = new JsonObject
            {
                ["available"] = _mcpService is not null,
                ["state"] = mcpStatus?.State.ToString(),
                ["endpoint"] = mcpStatus?.Endpoint?.AbsoluteUri,
                ["error"] = mcpStatus?.Error,
                ["requires_access_token"] = !string.IsNullOrEmpty(_userSettings.Mcp.AccessToken)
            }
        };
        return JsonSerializer.SerializeToElement(result, CadToolSettingsJsonContext.Default.JsonObject);
    }

    internal async Task<JsonElement> SetApplicationSettingsForToolsAsync(JsonElement patch, bool reset)
    {
        var settings = reset ? CadUserSettings.CreateDefault() : _userSettings.Clone();
        if (reset)
        {
            // A reset restores preferences; it must not switch off the listener the caller is using.
            // A patch in the same call can still change MCP explicitly.
            settings.Mcp.IsEnabled = _userSettings.Mcp.IsEnabled;
            settings.Mcp.Port = _userSettings.Mcp.Port;
        }
        var merged = JsonSerializer.SerializeToNode(settings, CadToolSettingsJsonContext.Default.CadUserSettings)!.AsObject();
        static void Merge(JsonObject destination, JsonObject source)
        {
            foreach (var property in source)
            {
                if (property.Value is JsonObject child && destination[property.Key] is JsonObject existing) Merge(existing, child);
                else destination[property.Key] = property.Value?.DeepClone();
            }
        }
        Merge(merged, JsonNode.Parse(patch.GetRawText())!.AsObject());
        settings = merged.Deserialize(CadToolSettingsJsonContext.Default.CadUserSettings)!;
        // Neither a patch nor a reset may remove or replace the token from inside the tools it protects.
        settings.Mcp.AccessToken = _userSettings.Mcp.AccessToken;
        settings.Normalize();
        if (Direct2dCad.ViewModels.Services.Input.CadShortcuts.Validate(settings.Shortcuts) is { } shortcutError)
            throw new InvalidOperationException(shortcutError);

        // A changed MCP port is bound before anything is saved. If it cannot be bound, the caller keeps its
        // working listener and the saved settings still name the port that works.
        var current = _userSettings.Mcp;
        var mcpChanged = settings.Mcp.IsEnabled != current.IsEnabled || settings.Mcp.Port != current.Port;
        if (_mcpService is not null && mcpChanged &&
            await _mcpService.PrepareAsync(settings.Mcp.IsEnabled, settings.Mcp.Port, settings.Mcp.AccessToken) is { } error)
        {
            throw new InvalidOperationException(
                $"MCP cannot listen on port {settings.Mcp.Port}: {error} The settings were not saved, and MCP keeps its current listener.");
        }
        try
        {
            _userSettingsStore.Save(settings);
        }
        catch when (_mcpService is not null && mcpChanged)
        {
            // Reapplying the settings in effect closes the listener bound for the ones that were not saved.
            CadTaskObserver.Observe(_mcpService.ConfigureAsync(current.IsEnabled, current.Port, current.AccessToken),
                CadTaskObserver.LogTo(_snackbarService, CadFailedOperation.ConfigureMcp));
            throw;
        }
        ApplyUserSettings(settings);
        return GetApplicationSettingsForTools();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    UseStringEnumConverter = true, IgnoreReadOnlyProperties = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(CadUserSettings))]
[JsonSerializable(typeof(JsonObject))]
internal partial class CadToolSettingsJsonContext : JsonSerializerContext;
