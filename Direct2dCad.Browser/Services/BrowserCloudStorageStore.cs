using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Direct2dCad.Avalonia.Services;

namespace Direct2dCad.Browser.Services;

[JsonSerializable(typeof(CloudConnectionSettings))]
internal sealed partial class BrowserCloudJsonContext : JsonSerializerContext;

[SupportedOSPlatform("browser")]
internal sealed class BrowserCloudStorageStore : ICadCloudStorageStore
{
    private const string StorageKey = "direct2dcad:cloud-session";

    public string DefaultServerUrl
    {
        get
        {
            var origin = BrowserInterop.GetOrigin();
            return string.IsNullOrWhiteSpace(origin) || origin.StartsWith("null", StringComparison.OrdinalIgnoreCase)
                ? "http://127.0.0.1:5290"
                : origin.TrimEnd('/');
        }
    }

    public CloudConnectionSettings Load()
    {
        var raw = BrowserInterop.StorageGet(StorageKey);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                if (JsonSerializer.Deserialize(raw, BrowserCloudJsonContext.Default.CloudConnectionSettings) is { } saved)
                    return saved;
            }
            catch
            {
                // Ignore corrupted localStorage payload.
            }
        }
        return new CloudConnectionSettings(DefaultServerUrl);
    }

    public void Save(CloudConnectionSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, BrowserCloudJsonContext.Default.CloudConnectionSettings);
        BrowserInterop.StorageSet(StorageKey, json);
    }

    public Task SaveExportedFileAsync(string fileName, string mimeType, byte[] bytes, CancellationToken ct = default)
    {
        BrowserInterop.DownloadFile(fileName, mimeType, bytes);
        return Task.CompletedTask;
    }
}
