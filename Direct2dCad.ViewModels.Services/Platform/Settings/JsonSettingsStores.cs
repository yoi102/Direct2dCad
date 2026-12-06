using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Client.Common.Settings;

namespace Direct2dCad.ViewModels.Services.Platform;

/// <summary>The directory a desktop front-end keeps its settings files in.</summary>
/// <remarks>
/// <see cref="DirectoryEnvironmentVariable"/> overrides every front-end's default (tests and portable runs use it).
/// Each front-end keeps its own default so existing installations find their files where they already are.
/// </remarks>
public sealed class CadSettingsLocation
{
    public const string DirectoryEnvironmentVariable = "DIRECT2DCAD_SETTINGS_DIRECTORY";

    public CadSettingsLocation(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
    }

    public string Directory { get; }

    /// <summary>True when <see cref="DirectoryEnvironmentVariable"/> chose this location.</summary>
    public bool IsOverridden { get; private init; }

    public string GetPath(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        return Path.Combine(Directory, fileName);
    }

    public static CadSettingsLocation Resolve(string defaultDirectory)
    {
        var configured = Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
        return string.IsNullOrWhiteSpace(configured)
            ? new CadSettingsLocation(defaultDirectory)
            : new CadSettingsLocation(configured) { IsOverridden = true };
    }

    /// <summary>
    /// Where crash logs and the running log go: <paramref name="defaultDirectory"/>, machine-local diagnostics that do
    /// not roam with the settings, or <c>logs</c> in the directory <see cref="DirectoryEnvironmentVariable"/> names, so
    /// an isolated run keeps its logs beside its settings.
    /// </summary>
    public static string ResolveLogsDirectory(string defaultDirectory) =>
        ResolveLogsDirectory(defaultDirectory, Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable));

    /// <param name="defaultDirectory">The logs folder when the settings directory is not overridden.</param>
    /// <param name="configuredSettingsDirectory">The value of <see cref="DirectoryEnvironmentVariable"/>, if any.</param>
    public static string ResolveLogsDirectory(string defaultDirectory, string? configuredSettingsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultDirectory);
        return string.IsNullOrWhiteSpace(configuredSettingsDirectory)
            ? Path.GetFullPath(defaultDirectory)
            : new CadSettingsLocation(configuredSettingsDirectory).GetPath("logs");
    }
}

/// <summary>How a settings file read ended.</summary>
public enum CadSettingsReadStatus
{
    /// <summary>There is no file yet.</summary>
    Missing,
    Loaded,
    /// <summary>The file did not parse; it was copied to <see cref="CadSettingsReadResult{T}.BackupPath"/> first, so
    /// saving defaults over it loses nothing.</summary>
    Corrupt,
    /// <summary>The file exists but stayed locked or inaccessible, or could not be backed up: it must not be
    /// overwritten with defaults.</summary>
    Unreadable,
}

public readonly record struct CadSettingsReadResult<T>(CadSettingsReadStatus Status, T? Value, Exception? Error = null,
    string? BackupPath = null);

/// <summary>Source-generated JSON reads and crash-safe writes for settings files (NativeAOT-safe).</summary>
public static class CadSettingsFile
{
    // An antivirus scan or a sync client holds a file for a moment; together about 0.6 s.
    private static readonly int[] RetryDelaysMilliseconds = [20, 40, 80, 160, 320];

    /// <summary>The file's value, or <see langword="default"/> when it is missing, unreadable or malformed.</summary>
    /// <remarks>A malformed file is backed up first when <paramref name="backUpCorrupt"/> is true; see <see cref="TryRead{T}(string, JsonTypeInfo{T})"/>.</remarks>
    public static T? Read<T>(string path, JsonTypeInfo<T> typeInfo, bool backUpCorrupt = true) =>
        TryRead(path, typeInfo, null, backUpCorrupt).Value;

    /// <summary>
    /// Reads the file, retrying briefly while it is locked. A file that does not parse is copied to
    /// <c>&lt;name&gt;.corrupt-&lt;timestamp&gt;.json</c> beside it before <see cref="CadSettingsReadStatus.Corrupt"/>
    /// is returned.
    /// </summary>
    public static CadSettingsReadResult<T> TryRead<T>(string path, JsonTypeInfo<T> typeInfo) =>
        TryRead(path, typeInfo, null, backUpCorrupt: true);

    /// <param name="beforeRetry">Called with the attempt number before each wait for a locked file (tests).</param>
    internal static CadSettingsReadResult<T> TryRead<T>(string path, JsonTypeInfo<T> typeInfo, Action<int>? beforeRetry, bool backUpCorrupt = true)
    {
        string text;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return new(CadSettingsReadStatus.Missing, default);
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
                break;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(CadSettingsReadStatus.Missing, default);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt >= RetryDelaysMilliseconds.Length)
                {
                    System.Diagnostics.Trace.TraceWarning($"Settings file '{path}' could not be read: {exception.Message}");
                    return new(CadSettingsReadStatus.Unreadable, default, exception);
                }
                beforeRetry?.Invoke(attempt);
                Thread.Sleep(RetryDelaysMilliseconds[attempt]);
            }
        }

        try
        {
            var value = JsonSerializer.Deserialize(text, typeInfo);
            if (value is not null) return new(CadSettingsReadStatus.Loaded, value);
            var emptyError = new JsonException("The settings file holds no value.");
            return backUpCorrupt ? BackUpCorrupt<T>(path, emptyError) : new(CadSettingsReadStatus.Corrupt, default, emptyError);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException)
        {
            return backUpCorrupt ? BackUpCorrupt<T>(path, exception) : new(CadSettingsReadStatus.Corrupt, default, exception);
        }
    }

    private static CadSettingsReadResult<T> BackUpCorrupt<T>(string path, Exception error)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var prefix = $"{Path.GetFileNameWithoutExtension(path)}.corrupt-";
        var stem = Path.Combine(directory, $"{prefix}{DateTime.Now:yyyyMMdd-HHmmss}");
        var backup = stem + ".json";
        try
        {
            // Every load until the next save sees the same broken file; one copy of it is enough.
            var contents = File.ReadAllBytes(path);
            if (Directory.EnumerateFiles(directory, prefix + "*.json")
                    .FirstOrDefault(existing => File.ReadAllBytes(existing).AsSpan().SequenceEqual(contents)) is { } previous)
                return new(CadSettingsReadStatus.Corrupt, default, error, previous);
            for (var index = 2; File.Exists(backup); index++) backup = $"{stem}-{index}.json";
            File.Copy(path, backup, overwrite: false);
            System.Diagnostics.Trace.TraceWarning($"Settings file '{path}' is malformed ({error.Message}); kept a copy at '{backup}'.");
            return new(CadSettingsReadStatus.Corrupt, default, error, backup);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Settings file '{path}' is malformed and could not be backed up: {exception.Message}");
            return new(CadSettingsReadStatus.Unreadable, default, exception);
        }
    }

    /// <summary>The refusal to replace a settings file that could not be read with this session's defaults.</summary>
    internal static IOException CreateWriteRefusal(string path, Exception? cause) => new(
        $"The settings file '{path}' could not be read when it was loaded, so it was left unchanged instead of being " +
        $"replaced with default settings. Close the program that is using it and restart.{(cause is null ? "" : " " + cause.Message)}", cause);

    /// <summary>
    /// Writes beside the target, flushes it to disk and swaps it in, so a crash or power loss mid-save cannot leave a
    /// truncated file that the next start would silently replace with defaults.
    /// </summary>
    public static void WriteAtomically<T>(string path, T value, JsonTypeInfo<T> typeInfo)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            System.IO.Directory.CreateDirectory(directory);

        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(value, typeInfo);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}

[JsonSerializable(typeof(CadUserSettings))]
[JsonSerializable(typeof(CadWorkspaceSettings))]
[JsonSerializable(typeof(CadToolboxLayoutSettings))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
internal sealed partial class CadSettingsJsonContext : JsonSerializerContext;

// The AI assistant file has always been camelCase in the WPF host; reading is case-insensitive, so files the
// Avalonia host wrote with PascalCase names still load.
[JsonSerializable(typeof(AiAssistantSettings))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
internal sealed partial class CadAiSettingsJsonContext : JsonSerializerContext;

public sealed class JsonUserSettingsStore : IUserSettingsStore
{
    private readonly string _filePath;
    private readonly string? _fallbackFilePath;
    // Set once a load could not read the file: what this session holds started from defaults, so saving it would
    // replace every stored preference (and the MCP token).
    private volatile Exception? _loadFailure;

    /// <param name="fallbackFilePath">Read when <paramref name="filePath"/> does not exist yet (first run of a host
    /// that can adopt another host's preferences); never written.</param>
    public JsonUserSettingsStore(string filePath, string? fallbackFilePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
        _fallbackFilePath = fallbackFilePath;
    }

    public CadUserSettings Load()
    {
        var read = CadSettingsFile.TryRead(_filePath, CadSettingsJsonContext.Default.CadUserSettings);
        if (read.Status == CadSettingsReadStatus.Unreadable)
            _loadFailure = read.Error ?? new IOException("The settings file could not be read.");
        var settings = read.Value;
        if (read.Status == CadSettingsReadStatus.Missing && _fallbackFilePath is not null)
            settings = CadSettingsFile.Read(_fallbackFilePath, CadSettingsJsonContext.Default.CadUserSettings, backUpCorrupt: false);
        settings ??= CadUserSettings.CreateDefault();
        settings.Normalize();
        return settings;
    }

    /// <exception cref="IOException">Also when the file could not be read at load time; it is then left unchanged.</exception>
    public void Save(CadUserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_loadFailure is { } failure)
            throw CadSettingsFile.CreateWriteRefusal(_filePath, failure);
        settings.Normalize();
        CadSettingsFile.WriteAtomically(_filePath, settings, CadSettingsJsonContext.Default.CadUserSettings);
    }
}

/// <param name="fallbackFilePath">Read while <paramref name="filePath"/> does not exist yet (another host's file, as for
/// <see cref="JsonUserSettingsStore"/>); never written.</param>
public sealed class JsonWorkspaceSettingsStore(string filePath, string? fallbackFilePath = null) : IWorkspaceSettingsStore
{
    private readonly object _syncRoot = new();
    private CadWorkspaceSettings? _settings;

    public CadDocumentWorkspaceSettings LoadDocument(string documentFilePath)
    {
        var key = NormalizeDocumentPath(documentFilePath);
        lock (_syncRoot)
        {
            return GetOrLoad().Documents.TryGetValue(key, out var settings)
                ? settings.Clone()
                : new CadDocumentWorkspaceSettings();
        }
    }

    public void SaveDocument(string documentFilePath, CadDocumentWorkspaceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var key = NormalizeDocumentPath(documentFilePath);
        lock (_syncRoot)
        {
            var workspace = GetOrLoad(forWrite: true);
            var copy = settings.Clone();
            copy.Normalize();
            workspace.Documents[key] = copy;
            workspace.Normalize();
            CadSettingsFile.WriteAtomically(filePath, workspace, CadSettingsJsonContext.Default.CadWorkspaceSettings);
        }
    }

    // A file that could not be read is never cached: every drawing's entry is in it, so the next access reads it again
    // and a save merges into it, or is refused while it is still unreadable.
    private CadWorkspaceSettings GetOrLoad(bool forWrite = false)
    {
        if (_settings is not null)
            return _settings;
        var read = CadSettingsFile.TryRead(filePath, CadSettingsJsonContext.Default.CadWorkspaceSettings);
        if (read.Status == CadSettingsReadStatus.Unreadable)
            return forWrite ? throw CadSettingsFile.CreateWriteRefusal(filePath, read.Error) : new CadWorkspaceSettings();
        var settings = read.Value ?? (read.Status == CadSettingsReadStatus.Missing && fallbackFilePath is not null
            ? CadSettingsFile.Read(fallbackFilePath, CadSettingsJsonContext.Default.CadWorkspaceSettings, backUpCorrupt: false) : null) ?? new CadWorkspaceSettings();
        settings.Normalize();
        return _settings = settings;
    }

    private static string NormalizeDocumentPath(string documentFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentFilePath);
        return Path.GetFullPath(documentFilePath);
    }
}

/// <param name="fallbackFilePath">Read while <paramref name="filePath"/> does not exist yet; never written.</param>
public sealed class JsonToolboxLayoutSettingsStore(string filePath, string? fallbackFilePath = null) : IToolboxLayoutSettingsStore
{
    private readonly object _syncRoot = new();
    private CadToolboxLayoutSettings? _settings;
    private Exception? _loadFailure;

    public CadToolboxState? Load(string contentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        lock (_syncRoot)
        {
            return GetOrLoad().Toolboxes.TryGetValue(contentId, out var state) ? state.Clone() : null;
        }
    }

    public void Save(IEnumerable<KeyValuePair<string, CadToolboxState>> toolboxes)
    {
        ArgumentNullException.ThrowIfNull(toolboxes);
        lock (_syncRoot)
        {
            if (_loadFailure is { } failure)
                throw CadSettingsFile.CreateWriteRefusal(filePath, failure);
            var saved = new Dictionary<string, CadToolboxState>(StringComparer.Ordinal);
            foreach (var (contentId, state) in toolboxes)
            {
                var id = contentId?.Trim();
                if (string.IsNullOrWhiteSpace(id) || state is null)
                    continue;
                saved[id] = state.Clone();
            }

            var settings = new CadToolboxLayoutSettings { Toolboxes = saved };
            settings.Normalize();
            CadSettingsFile.WriteAtomically(filePath, settings, CadSettingsJsonContext.Default.CadToolboxLayoutSettings);
            _settings = settings;
        }
    }

    private CadToolboxLayoutSettings GetOrLoad()
    {
        if (_settings is not null)
            return _settings;
        var read = CadSettingsFile.TryRead(filePath, CadSettingsJsonContext.Default.CadToolboxLayoutSettings);
        // The layout this session builds starts from defaults then; saving it would replace the stored one.
        if (read.Status == CadSettingsReadStatus.Unreadable)
            _loadFailure = read.Error ?? new IOException("The settings file could not be read.");
        var settings = read.Value ?? (read.Status == CadSettingsReadStatus.Missing && fallbackFilePath is not null
            ? CadSettingsFile.Read(fallbackFilePath, CadSettingsJsonContext.Default.CadToolboxLayoutSettings, backUpCorrupt: false) : null) ?? new CadToolboxLayoutSettings();
        settings.Normalize();
        return _settings = settings;
    }
}

public sealed class JsonAiAssistantSettingsStore : IAiAssistantSettingsStore
{
    private readonly string _filePath;
    private readonly string? _fallbackFilePath;
    private volatile Exception? _loadFailure;

    /// <param name="fallbackFilePath">Read while <paramref name="filePath"/> does not exist yet; never written.</param>
    public JsonAiAssistantSettingsStore(string filePath, string? fallbackFilePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
        _fallbackFilePath = fallbackFilePath;
    }

    public AiAssistantSettings Load()
    {
        var read = CadSettingsFile.TryRead(_filePath, CadAiSettingsJsonContext.Default.AiAssistantSettings);
        if (read.Status == CadSettingsReadStatus.Unreadable)
            _loadFailure = read.Error ?? new IOException("The settings file could not be read.");
        var settings = read.Value ?? (read.Status == CadSettingsReadStatus.Missing && _fallbackFilePath is not null
            ? CadSettingsFile.Read(_fallbackFilePath, CadAiSettingsJsonContext.Default.AiAssistantSettings, backUpCorrupt: false) : null) ?? new AiAssistantSettings();
        settings.Normalize();
        return settings;
    }

    public void Save(AiAssistantSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_loadFailure is { } failure)
            throw CadSettingsFile.CreateWriteRefusal(_filePath, failure);
        settings.Normalize();
        CadSettingsFile.WriteAtomically(_filePath, settings, CadAiSettingsJsonContext.Default.AiAssistantSettings);
    }
}
