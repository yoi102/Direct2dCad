using System.Text.Json.Serialization;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Start;

/// <summary>Where the recent-files list is kept between sessions.</summary>
public interface IRecentFilesStore
{
    IReadOnlyList<string> Load();
    void Save(IReadOnlyList<string> files);
}

/// <summary>Keeps the list for this session only (tests, and hosts that register no store).</summary>
public sealed class InMemoryRecentFilesStore : IRecentFilesStore
{
    private string[] _files = [];
    public IReadOnlyList<string> Load() => _files;
    public void Save(IReadOnlyList<string> files) => _files = [.. files];
}

/// <summary>
/// <c>recent-files.json</c> beside the user settings. It is a file of its own because several parts of the
/// application save their own copy of the user settings; a list inside them would be overwritten by stale copies.
/// </summary>
public sealed class JsonRecentFilesStore : IRecentFilesStore
{
    public const string FileName = "recent-files.json";
    private readonly string _filePath;
    private Exception? _loadFailure;

    public JsonRecentFilesStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
    }

    public IReadOnlyList<string> Load()
    {
        var read = CadSettingsFile.TryRead(_filePath, CadRecentFilesJsonContext.Default.CadRecentFilesSettings);
        // A list that could not be read must not be replaced by this session's shorter one.
        _loadFailure = read.Status == CadSettingsReadStatus.Unreadable ? read.Error ?? new IOException("The recent-files list could not be read.") : null;
        return read.Value?.Files ?? [];
    }

    /// <exception cref="IOException">Also when the file could not be read at load time; it is then left unchanged.</exception>
    public void Save(IReadOnlyList<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (_loadFailure is { } failure)
            throw new IOException($"The recent-files list '{_filePath}' could not be read when it was loaded, so it was left unchanged.", failure);
        CadSettingsFile.WriteAtomically(_filePath, new CadRecentFilesSettings { Files = [.. files] },
            CadRecentFilesJsonContext.Default.CadRecentFilesSettings);
    }
}

public sealed class CadRecentFilesSettings
{
    public int Version { get; set; } = 1;
    public List<string> Files { get; set; } = [];
}

[JsonSerializable(typeof(CadRecentFilesSettings))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
internal sealed partial class CadRecentFilesJsonContext : JsonSerializerContext;

/// <summary>
/// The most recently opened or saved drawings, newest first. Paths are compared without regard to case, at most
/// <see cref="Capacity"/> are kept. Files are not probed on every start: the welcome page removes one that no longer
/// exists when it is chosen.
/// </summary>
public sealed class RecentFileList
{
    public const int Capacity = 10;
    private readonly IRecentFilesStore _store;
    private readonly List<string> _paths = [];

    public RecentFileList(IRecentFilesStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        IReadOnlyList<string> stored;
        try { stored = store.Load(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Recent files could not be loaded: {exception.Message}");
            stored = [];
        }
        foreach (var path in stored)
            if (Normalize(path) is { } normalized && !Contains(normalized) && _paths.Count < Capacity)
                _paths.Add(normalized);
    }

    public IReadOnlyList<string> Paths => _paths;

    /// <summary>Raised after the list changed and was saved.</summary>
    public event EventHandler? Changed;

    /// <summary>Puts <paramref name="path"/> first. Returns false when it is not a drawing or DXF path, or already first.</summary>
    public bool Add(string? path)
    {
        if (Normalize(path) is not { } normalized) return false;
        if (_paths.Count > 0 && string.Equals(_paths[0], normalized, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(_paths[0], normalized, StringComparison.Ordinal)) return false;
            _paths[0] = normalized; // The file was renamed only in case; show its current spelling.
        }
        else
        {
            var index = IndexOf(normalized);
            if (index >= 0) _paths.RemoveAt(index);
            _paths.Insert(0, normalized);
            if (_paths.Count > Capacity) _paths.RemoveRange(Capacity, _paths.Count - Capacity);
        }
        Commit();
        return true;
    }

    public bool Remove(string? path)
    {
        var index = Normalize(path) is { } normalized ? IndexOf(normalized) : -1;
        if (index < 0) return false;
        _paths.RemoveAt(index);
        Commit();
        return true;
    }

    public bool Clear()
    {
        if (_paths.Count == 0) return false;
        _paths.Clear();
        Commit();
        return true;
    }

    private bool Contains(string path) => IndexOf(path) >= 0;
    private int IndexOf(string path) => _paths.FindIndex(existing => string.Equals(existing, path, StringComparison.OrdinalIgnoreCase));

    private static string? Normalize(string? path) =>
        CadStartFiles.IsOpenablePath(path) ? Path.GetFullPath(path!.Trim()) : null;

    private void Commit()
    {
        try { _store.Save(_paths); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The list still works for this session; losing an update to it is not worth interrupting the user.
            System.Diagnostics.Trace.TraceWarning($"Recent files could not be saved: {exception.Message}");
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
