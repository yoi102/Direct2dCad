using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Start;

namespace Direct2dCad.Browser.Services;

[JsonSerializable(typeof(CadUserSettings))]
[JsonSerializable(typeof(Dictionary<string, CadDocumentWorkspaceSettings>))]
[JsonSerializable(typeof(Dictionary<string, CadToolboxState>))]
[JsonSerializable(typeof(AiAssistantSettings))]
[JsonSerializable(typeof(string[]))]
[JsonSourceGenerationOptions(WriteIndented = false)]
internal sealed partial class BrowserSettingsJsonContext : JsonSerializerContext;

[SupportedOSPlatform("browser")]
internal static class BrowserStorageHelper
{
    public static T? Read<T>(string key, JsonTypeInfo<T> typeInfo)
    {
        var json = BrowserInterop.StorageGet(key);
        if (string.IsNullOrWhiteSpace(json))
            return default;
        try { return JsonSerializer.Deserialize(json, typeInfo); }
        catch { return default; }
    }

    public static void Write<T>(string key, T value, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            var json = JsonSerializer.Serialize(value, typeInfo);
            BrowserInterop.StorageSet(key, json);
        }
        catch { /* Ignore quota or private-mode storage denials. */ }
    }
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserUserSettingsStore : IUserSettingsStore
{
    private const string Key = "direct2dcad.web.user-settings.v1";

    public CadUserSettings Load() =>
        BrowserStorageHelper.Read(Key, BrowserSettingsJsonContext.Default.CadUserSettings) ?? new CadUserSettings();

    public void Save(CadUserSettings settings) =>
        BrowserStorageHelper.Write(Key, settings, BrowserSettingsJsonContext.Default.CadUserSettings);
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserWorkspaceSettingsStore : IWorkspaceSettingsStore
{
    private const string Key = "direct2dcad.web.workspace-settings.v1";
    private Dictionary<string, CadDocumentWorkspaceSettings>? _cache;

    private Dictionary<string, CadDocumentWorkspaceSettings> Map =>
        _cache ??= BrowserStorageHelper.Read(Key, BrowserSettingsJsonContext.Default.DictionaryStringCadDocumentWorkspaceSettings)
            ?? new Dictionary<string, CadDocumentWorkspaceSettings>(StringComparer.OrdinalIgnoreCase);

    public CadDocumentWorkspaceSettings LoadDocument(string documentFilePath)
    {
        if (string.IsNullOrWhiteSpace(documentFilePath))
            return new CadDocumentWorkspaceSettings();
        return Map.TryGetValue(documentFilePath, out var existing) ? existing : new CadDocumentWorkspaceSettings();
    }

    public void SaveDocument(string documentFilePath, CadDocumentWorkspaceSettings settings)
    {
        if (string.IsNullOrWhiteSpace(documentFilePath))
            return;
        Map[documentFilePath] = settings;
        BrowserStorageHelper.Write(Key, Map, BrowserSettingsJsonContext.Default.DictionaryStringCadDocumentWorkspaceSettings);
    }
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserToolboxLayoutSettingsStore : IToolboxLayoutSettingsStore
{
    private const string Key = "direct2dcad.web.toolbox-layout.v1";
    private Dictionary<string, CadToolboxState>? _cache;

    private Dictionary<string, CadToolboxState> Map =>
        _cache ??= BrowserStorageHelper.Read(Key, BrowserSettingsJsonContext.Default.DictionaryStringCadToolboxState)
            ?? new Dictionary<string, CadToolboxState>(StringComparer.OrdinalIgnoreCase);

    public CadToolboxState? Load(string contentId) =>
        Map.TryGetValue(contentId, out var state) ? state : null;

    public void Save(IEnumerable<KeyValuePair<string, CadToolboxState>> toolboxes)
    {
        foreach (var (id, state) in toolboxes)
            Map[id] = state;
        BrowserStorageHelper.Write(Key, Map, BrowserSettingsJsonContext.Default.DictionaryStringCadToolboxState);
    }
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserAiAssistantSettingsStore : IAiAssistantSettingsStore
{
    private const string Key = "direct2dcad.web.ai-settings.v1";

    public AiAssistantSettings Load() =>
        BrowserStorageHelper.Read(Key, BrowserSettingsJsonContext.Default.AiAssistantSettings) ?? new AiAssistantSettings();

    public void Save(AiAssistantSettings settings) =>
        BrowserStorageHelper.Write(Key, settings, BrowserSettingsJsonContext.Default.AiAssistantSettings);
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserRecentFilesStore : IRecentFilesStore
{
    private const string Key = "direct2dcad.web.recent-files.v1";

    public IReadOnlyList<string> Load() =>
        BrowserStorageHelper.Read(Key, BrowserSettingsJsonContext.Default.StringArray) ?? [];

    public void Save(IReadOnlyList<string> files) =>
        BrowserStorageHelper.Write(Key, [.. files], BrowserSettingsJsonContext.Default.StringArray);
}

[SupportedOSPlatform("browser")]
internal static class BrowserDockLayoutStore
{
    private const string Key = "direct2dcad.web.dock-layout.v2";

    public static NativeDockState? Load() =>
        BrowserStorageHelper.Read(Key, SettingsJsonContext.Default.NativeDockState);

    public static void Save(NativeDockState state) =>
        BrowserStorageHelper.Write(Key, state, SettingsJsonContext.Default.NativeDockState);
}
