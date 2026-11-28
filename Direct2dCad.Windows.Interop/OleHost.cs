namespace Direct2dCad.Windows.Interop;

/// <summary>An OLE object as a host stores it: the D2CAD-OLE1 payload, the object's name and its natural aspect ratio.</summary>
public sealed record OleSnapshot(byte[] Payload, string Name, double AspectRatio);

/// <summary>One drawn tile of an OLE object: top row first, opaque BGRA.</summary>
public sealed record OleTile(int Width, int Height, int Stride, byte[] Pixels);

/// <summary>
/// The OLE sessions of one desktop host, shared by the WPF and Avalonia hosts. Sessions are keyed by the view
/// that uses them (a render session per document view, entity and transient render; an edit session per view
/// and entity). OLE objects belong to the apartment that created them and the dictionaries are not
/// synchronized, so every call must come from the thread that created the host (the UI thread). Print,
/// preview and capture threads marshal their draws there; one that does not is refused before it can create
/// or touch a session.
/// </summary>
public sealed class OleHost<TEntity> : IDisposable where TEntity : struct, IEquatable<TEntity>
{
    private const int MaximumFullPixels = 1_048_576, MaximumTilePixels = 2048;
    private readonly OleApartment _apartment;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly Action<Action> _post;
    private readonly Action<Exception>? _updateFailed;
    private readonly Dictionary<(Guid Session, TEntity? Entity, Guid Render), OleSession> _renders = [];
    private readonly Dictionary<(Guid Session, TEntity Entity), OleSession> _editors = [];
    private bool _disposed;

    /// <param name="post">Queues work to run later on this host's thread; edit updates are published through it,
    /// outside the server's COM callback.</param>
    /// <param name="updateFailed">Receives a failure to snapshot or publish an edited object.</param>
    public OleHost(Action<Action> post, Action<Exception>? updateFailed = null)
    {
        ArgumentNullException.ThrowIfNull(post);
        _post = post;
        _updateFailed = updateFailed;
        _apartment = new();
    }

    internal int SessionCount => _renders.Count + _editors.Count;

    public OleSnapshot? LoadFromClipboard()
    {
        CheckAccess();
        using var native = OleSession.FromClipboard();
        return native?.CreateSnapshot();
    }

    /// <summary>Draws a region of the object at the given full size. Sizes are clamped to the tile budget, so
    /// the tile may be smaller than asked for.</summary>
    public OleTile Draw(
        Guid session, TEntity? entity, Guid render, ReadOnlySpan<byte> payload, int fullWidth, int fullHeight, int x, int y, int width, int height)
    {
        CheckAccess();
        (fullWidth, fullHeight, x, y, width, height) = ClampRegion(fullWidth, fullHeight, x, y, width, height);
        OleSession native;
        if (entity is { } edited && _editors.TryGetValue((session, edited), out var editor)) native = editor;
        else if (!_renders.TryGetValue((session, entity, render), out native!)) _renders[(session, entity, render)] = native = Load(payload);
        return new(width, height, checked(width * 4), native.Draw(fullWidth, fullHeight, x, y, width, height));
    }

    /// <summary>Keeps the full size within bounds, the tile within the tile budget and the tile inside the object.</summary>
    public static (int FullWidth, int FullHeight, int X, int Y, int Width, int Height) ClampRegion(
        int fullWidth, int fullHeight, int x, int y, int width, int height)
    {
        fullWidth = Math.Clamp(fullWidth, 1, MaximumFullPixels); fullHeight = Math.Clamp(fullHeight, 1, MaximumFullPixels);
        width = Math.Clamp(width, 1, Math.Min(MaximumTilePixels, fullWidth)); height = Math.Clamp(height, 1, Math.Min(MaximumTilePixels, fullHeight));
        return (fullWidth, fullHeight, Math.Clamp(x, 0, fullWidth - width), Math.Clamp(y, 0, fullHeight - height), width, height);
    }

    /// <summary>Opens the object's server for editing. <paramref name="changed"/> runs on this host's thread
    /// with a snapshot when the server saved or closed the object, and with null when only its view changed.</summary>
    public void BeginEdit(Guid session, TEntity entity, ReadOnlySpan<byte> payload, string objectName, nint owner, Action<OleSnapshot?, bool> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        EndEditSession(session, entity);
        var native = Load(payload);
        if (!string.IsNullOrWhiteSpace(objectName)) native.Name = objectName;
        _editors[(session, entity)] = native;
        native.Changed = persisted =>
        {
            try
            {
                _post(() =>
                {
                    if (_disposed || !_editors.TryGetValue((session, entity), out var current) || !ReferenceEquals(current, native)) return;
                    try { changed(persisted ? native.CreateSnapshot() : null, persisted); }
                    catch (Exception exception) when (_updateFailed is not null) { _updateFailed(exception); }
                });
            }
            catch (Exception exception) when (_updateFailed is not null)
            {
                _updateFailed(exception);
            }
        };
        try { native.BeginEdit(owner); }
        catch { EndEditSession(session, entity); throw; }
    }

    public void EndEditSession(Guid session, TEntity entity)
    {
        CheckAccess();
        if (_editors.Remove((session, entity), out var native)) native.Dispose();
    }

    public void EndEditSessions(Guid session)
    {
        CheckAccess();
        foreach (var key in _editors.Keys.Where(key => key.Session == session).ToArray()) EndEditSession(key.Session, key.Entity);
    }

    /// <summary>Releases every render session of one entity in one view.</summary>
    public void ReleaseRenderSession(Guid session, TEntity entity) => Release(key => key.Session == session && key.Entity is { } owner && owner.Equals(entity));

    public void ReleaseTransientRenderSession(Guid session, Guid render) =>
        Release(key => key.Session == session && key.Entity is null && key.Render == render);

    public void ReleaseRenderSessions(Guid session) => Release(key => key.Session == session);

    public void Dispose()
    {
        if (_disposed) return;
        CheckAccess();
        _disposed = true;
        try
        {
            foreach (var native in _editors.Values.Concat(_renders.Values).ToArray())
            {
                try { native.Dispose(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
            _editors.Clear(); _renders.Clear();
        }
        finally { _apartment.Dispose(); }
    }

    private void Release(Func<(Guid Session, TEntity? Entity, Guid Render), bool> match)
    {
        CheckAccess();
        foreach (var key in _renders.Keys.Where(match).ToArray())
        {
            _renders.Remove(key, out var native);
            native!.Dispose();
        }
    }

    private static OleSession Load(ReadOnlySpan<byte> bytes)
    {
        var payload = OlePayload.Decode(bytes);
        var native = OleSession.Load(payload.Storage, payload.Aspect);
        native.Name = string.IsNullOrWhiteSpace(payload.Name) ? "OLE Object" : payload.Name;
        return native;
    }

    private void CheckAccess()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Environment.CurrentManagedThreadId != _thread)
            throw new InvalidOperationException("OLE objects can only be used on the thread that owns the OLE host (the UI thread).");
    }
}
