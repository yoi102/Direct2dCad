using System.Text.Json;
using System.Text.Json.Serialization;

namespace Direct2dCad.Avalonia.Services;

[JsonSerializable(typeof(CloudConnectionSettings))]
internal sealed partial class DesktopCloudJsonContext : JsonSerializerContext;

internal sealed class DesktopCloudStorageStore : ICadCloudStorageStore
{
    public string DefaultServerUrl => "http://127.0.0.1:5290";

    private static string SessionPath => SettingsPath.Location.GetPath("cloud-session.json");

    public CloudConnectionSettings Load()
    {
        var path = SessionPath;
        if (File.Exists(path))
        {
            try
            {
                var raw = File.ReadAllText(path);
                if (JsonSerializer.Deserialize(raw, DesktopCloudJsonContext.Default.CloudConnectionSettings) is { } saved)
                    return saved;
            }
            catch
            {
                // Ignore corrupted session file.
            }
        }
        return new CloudConnectionSettings(DefaultServerUrl);
    }

    public void Save(CloudConnectionSettings settings)
    {
        try
        {
            var path = SessionPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(settings, DesktopCloudJsonContext.Default.CloudConnectionSettings);
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            AppCrashLog.Write(ex, "Cloud session save");
        }
    }

    public async Task SaveExportedFileAsync(string fileName, string mimeType, byte[] bytes, CancellationToken ct = default)
    {
        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");
        if (!Directory.Exists(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Direct2dCad-CloudExports");
        Directory.CreateDirectory(baseDir);

        var safeName = string.IsNullOrWhiteSpace(fileName) ? "export.bin" : Path.GetFileName(fileName.Trim());
        foreach (var ch in Path.GetInvalidFileNameChars())
            safeName = safeName.Replace(ch, '_');

        var target = Path.Combine(baseDir, safeName);
        if (File.Exists(target))
        {
            var stem = Path.GetFileNameWithoutExtension(safeName);
            var ext = Path.GetExtension(safeName);
            target = Path.Combine(baseDir, $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
        }
        await File.WriteAllBytesAsync(target, bytes, ct);
    }
}
