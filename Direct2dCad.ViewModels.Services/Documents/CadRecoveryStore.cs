using System.Text.Json;
using Direct2dCad.Editor;
using Direct2dCad.IO;

namespace Direct2dCad.ViewModels.Services.Documents;

public sealed record CadRecoveryEntry(string DocumentId, string Name, string SourcePath, DateTimeOffset SavedAt,
    string SnapshotName, long DocumentVersion)
{
    public string? SessionId { get; init; }
    public string DisplayName => $"{Name} · {SavedAt.ToLocalTime():g}";
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime LocalSavedAt => SavedAt.LocalDateTime;
}

/// <summary>Independent recovery files never become an ordinary save destination.</summary>
public sealed class CadRecoveryStore : IDisposable
{
    public string DirectoryPath { get; }
    public int RetainedVersions { get; init; } = 3;
    public long MaximumBytes { get; init; } = 256L * 1024 * 1024;
    private readonly CadDocumentStorage _storage = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly string? _sessionId;
    private FileStream? _sessionLease;
    private bool _sessionCompleted;

    public CadRecoveryStore(string? directoryPath = null, bool trackSession = false)
    {
        if (directoryPath is null)
        {
            var requestedDirectory = Environment.GetEnvironmentVariable("DIRECT2DCAD_RECOVERY_DIRECTORY");
            directoryPath = string.IsNullOrWhiteSpace(requestedDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Direct2dCad", "Recovery")
                : requestedDirectory;
        }

        DirectoryPath = Path.GetFullPath(directoryPath);
        _sessionId = trackSession ? Guid.NewGuid().ToString("N") : null;
    }

    private string Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("Invalid recovery file name.");
        if (Path.GetFileName(name) != name) throw new InvalidDataException("Invalid recovery file name.");
        var path = Path.GetFullPath(Path.Combine(DirectoryPath, name));
        var prefix = Path.EndsInDirectorySeparator(DirectoryPath)
            ? DirectoryPath
            : DirectoryPath + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Recovery path is outside its storage directory.");
        return path;
    }

    public IReadOnlyList<CadRecoveryEntry> List()
    {
        if (!Directory.Exists(DirectoryPath)) return [];
        CleanupAbandonedFiles();
        var entries = new List<CadRecoveryEntry>();
        foreach (var file in Directory.EnumerateFiles(DirectoryPath, "*.recovery.json"))
        {
            try
            {
                if (new FileInfo(file).Length > 64 * 1024) continue;
                var entry = JsonSerializer.Deserialize(File.ReadAllText(file), RecoveryJsonContext.Default.CadRecoveryEntry);
                if (entry is not null && File.Exists(Resolve(entry.SnapshotName))) entries.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { }
        }
        return entries.OrderByDescending(e => e.SavedAt).ToArray();
    }

    /// <summary>
    /// Live sessions hold an exclusive lease; only abandoned snapshots are offered for recovery, and not one taken
    /// before its source drawing was last written, since that copy is older than the file.
    /// </summary>
    public IReadOnlyList<CadRecoveryEntry> ListRecoverable() => ListAbandoned().Where(e => !IsOlderThanSource(e)).ToArray();

    private IEnumerable<CadRecoveryEntry> ListAbandoned()
    {
        var active = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool IsRecoverable(CadRecoveryEntry entry)
        {
            if (entry.SessionId is not { } session) return true;
            if (!active.TryGetValue(session, out var running))
                active[session] = running = IsSessionActive(session);
            return !running;
        }
        return List().Where(IsRecoverable).ToArray();
    }

    private static bool IsOlderThanSource(CadRecoveryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.SourcePath)) return false;
        try
        {
            var source = new FileInfo(entry.SourcePath);
            return source.Exists && source.LastWriteTimeUtc > entry.SavedAt.UtcDateTime;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    private bool IsSessionActive(string sessionId)
    {
        if (!Guid.TryParseExact(sessionId, "N", out _)) return true;
        try
        {
            using var lease = new FileStream(Resolve(sessionId + ".session"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    public async Task<CadRecoveryEntry> SaveAsync(CadEditor editor, string sourcePath, CancellationToken token = default)
    {
        if (RetainedVersions < 1 || MaximumBytes < 1) throw new ArgumentOutOfRangeException(nameof(RetainedVersions));
        await _writes.WaitAsync(token);
        try { return await SaveCoreAsync(editor, sourcePath, token); }
        finally { _writes.Release(); }
    }
    private async Task<CadRecoveryEntry> SaveCoreAsync(CadEditor editor, string sourcePath, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_sessionCompleted, this);
        if (editor.Document.IsReadOnly) throw new InvalidOperationException(editor.Document.CompatibilityNotice);
        Directory.CreateDirectory(DirectoryPath);
        if (_sessionId is not null && _sessionLease is null)
            _sessionLease = new FileStream(Resolve(_sessionId + ".session"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var version = editor.DocumentChangeVersion;
        var id = editor.Document.Id.ToString();
        var entry = new CadRecoveryEntry(id, editor.Document.Name, sourcePath, NextSavedAt(id, sourcePath),
            $"{id}-{Guid.NewGuid():N}.d2cad", version)
        { SessionId = _sessionId };
        var target = Resolve(entry.SnapshotName);
        var metadata = Resolve(entry.SnapshotName + ".recovery.json");
        var temporaryMetadata = metadata + ".tmp";
        try
        {
            await _storage.SaveAsync(editor.Document, target,
                new CadSnapshotCaptureOptions(() => editor.DocumentChangeVersion == version,
                    async ct => await Task.Delay(1, ct))
                {
                    UpdateOrigin = false,
                    ExpectedDestination = CadFileRevision.Capture(target)
                }, token);
            token.ThrowIfCancellationRequested();
            var metadataBytes = JsonSerializer.SerializeToUtf8Bytes(entry, RecoveryJsonContext.Default.CadRecoveryEntry);
            await using (var metadataStream = new FileStream(temporaryMetadata, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await metadataStream.WriteAsync(metadataBytes, token);
                metadataStream.Flush(flushToDisk: true);
            }
            File.Move(temporaryMetadata, metadata);
        }
        catch
        {
            TryDeleteFile(target);
            throw;
        }
        finally { TryDeleteFile(temporaryMetadata); }
        Prune(id, entry.SnapshotName);
        return entry;
    }

    /// <summary>
    /// The time a copy written now is filed under. Copies are listed, offered and compared with their source file by
    /// this time: taken from the clock alone, a copy written after the clock was set back was listed below older
    /// ones (which were then offered instead of it) and could count as older than the source it was made after.
    /// It is later than every copy of the document on record and than the last write of the source.
    /// </summary>
    private DateTimeOffset NextSavedAt(string documentId, string sourcePath)
    {
        var savedAt = DateTimeOffset.UtcNow;
        foreach (var earlier in List())
        {
            if (earlier.DocumentId == documentId && earlier.SavedAt >= savedAt)
                savedAt = earlier.SavedAt.AddTicks(1);
        }
        if (string.IsNullOrWhiteSpace(sourcePath))
            return savedAt;
        try
        {
            var source = new FileInfo(sourcePath);
            if (source.Exists && source.LastWriteTimeUtc >= savedAt.UtcDateTime)
                savedAt = new DateTimeOffset(source.LastWriteTimeUtc.AddTicks(1), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return savedAt;
    }

    public Task<Direct2dCad.Db.Cad.CadDocument> LoadAsync(CadRecoveryEntry entry, CancellationToken token = default) =>
        _storage.LoadAsync(Resolve(entry.SnapshotName), token);

    public void Remove(CadRecoveryEntry entry)
    {
        File.Delete(Resolve(entry.SnapshotName + ".recovery.json"));
        File.Delete(Resolve(entry.SnapshotName));
    }
    public void RemoveDocument(string documentId)
    {
        foreach (var entry in List().Where(e => e.DocumentId == documentId)) Remove(entry);
    }

    /// <summary>Removes this session's copies of a drawing (an untracked store removes the abandoned ones).</summary>
    /// <param name="includeAbandoned">Also removes the copies dead sessions left of it: once the drawing is saved
    /// they are older than the file. A live session's copies are never touched.</param>
    public async Task RemoveDocumentAsync(string documentId, bool includeAbandoned = false)
    {
        await _writes.WaitAsync();
        try
        {
            foreach (var entry in List().Where(e => e.DocumentId == documentId &&
                (_sessionId is not null && e.SessionId == _sessionId ||
                 (_sessionId is null || includeAbandoned) && (e.SessionId is null || !IsSessionActive(e.SessionId)))))
                Remove(entry);
            CleanupAbandonedFiles();
        }
        finally { _writes.Release(); }
    }

    public async Task RemoveRecoverableAsync(string? documentId = null)
    {
        await _writes.WaitAsync();
        try
        {
            foreach (var entry in ListAbandoned().Where(e => documentId is null || e.DocumentId == documentId))
                Remove(entry);
            CleanupAbandonedFiles();
        }
        finally { _writes.Release(); }
    }

    public async Task CompleteSessionAsync()
    {
        await _writes.WaitAsync();
        try
        {
            _sessionCompleted = true;
            if (_sessionId is null) return;
            try
            {
                foreach (var entry in List().Where(e => e.SessionId == _sessionId))
                    TryRemove(entry);
            }
            finally
            {
                Dispose();
                TryDeleteFile(Resolve(_sessionId + ".session"));
            }
        }
        finally { _writes.Release(); }
    }

    // Releasing the lease alone leaves snapshots recoverable, just as process termination does.
    public void Dispose()
    {
        _sessionCompleted = true;
        _sessionLease?.Dispose();
        _sessionLease = null;
    }
    private void TryRemove(CadRecoveryEntry entry) => TryRemoveSnapshot(entry.SnapshotName);

    private void TryRemoveSnapshot(string snapshotName)
    {
        TryDeleteFile(Resolve(snapshotName + ".recovery.json"));
        TryDeleteFile(Resolve(snapshotName));
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void CleanupAbandonedFiles()
    {
        if (!Directory.Exists(DirectoryPath)) return;
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var metadata in Directory.EnumerateFiles(DirectoryPath, "*.recovery.json"))
        {
            try
            {
                if (new FileInfo(metadata).Length > 64 * 1024) throw new InvalidDataException("Recovery metadata is too large.");
                var entry = JsonSerializer.Deserialize(File.ReadAllText(metadata), RecoveryJsonContext.Default.CadRecoveryEntry);
                if (entry is null || !File.Exists(Resolve(entry.SnapshotName))) throw new InvalidDataException("Recovery snapshot is missing.");
                referenced.Add(entry.SnapshotName);
                if (entry.SessionId is { } session) sessions.Add(session);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(metadata) >= TimeSpan.FromHours(1))
                        TryDeleteFile(metadata);
                }
                catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
            }
        }
        foreach (var file in Directory.EnumerateFiles(DirectoryPath))
        {
            var name = Path.GetFileName(file);
            // A dead session's lease marker goes with its last copy; a live session holds its marker open.
            if (name.EndsWith(".session", StringComparison.OrdinalIgnoreCase))
            {
                var session = Path.GetFileNameWithoutExtension(name);
                if (session == _sessionId || sessions.Contains(session) || !Guid.TryParseExact(session, "N", out _) || IsSessionActive(session)) continue;
                try { File.Delete(Resolve(name)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                continue;
            }
            if (!(name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".d2cad", StringComparison.OrdinalIgnoreCase) && !referenced.Contains(name))) continue;
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromHours(1)) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            try { File.Delete(Resolve(name)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private void Prune(string documentId, string newest)
    {
        if (new FileInfo(Resolve(newest)).Length > MaximumBytes)
        {
            TryRemoveSnapshot(newest);
            throw new IOException("The recovery snapshot exceeds its storage budget.");
        }
        var entries = List();
        long Size() => Directory.EnumerateFiles(DirectoryPath).Sum(static p =>
        {
            try { return new FileInfo(p).Length; }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException) { return 0L; }
        });
        // By the time they were saved, which NextSavedAt keeps in the order they were written. The change version
        // is no order: it counts from zero in every editor, and two tabs can hold one document.
        foreach (var entry in entries
            .Where(e => e.DocumentId == documentId && e.SessionId == _sessionId && e.SnapshotName != newest)
            .OrderByDescending(e => e.SavedAt)
            .Skip(Math.Max(0, RetainedVersions - 1)))
        {
            TryRemove(entry);
        }
        foreach (var entry in List().Reverse())
        {
            if (Size() <= MaximumBytes) break;
            if (entry.SnapshotName == newest) continue;
            if (entry.SessionId is not null && entry.SessionId != _sessionId && IsSessionActive(entry.SessionId)) continue;
            TryRemove(entry);
        }
        if (Size() > MaximumBytes)
        {
            TryRemoveSnapshot(newest);
            throw new IOException("Recovery storage exceeds its budget, including unfinished files; retry after cleanup.");
        }
    }
}
