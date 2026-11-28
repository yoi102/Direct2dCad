using System.Runtime.ExceptionServices;
using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Editor;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using MessagePipe;

namespace Direct2dCad.ViewModels.Services.Interactions;

public sealed class CadOleSessionController : IDisposable
{
    private readonly IOleHostService _oleHostService;
    private readonly Action<EntityId> _invalidateView;
    private readonly IDisposable _subscription;
    private Guid _oleEditSessionId = Guid.NewGuid();
    private readonly HashSet<EntityId> _openOleEditEntityIds = [];
    private CadEditor _editor;
    private bool _isApplyingOleHostUpdate;
    private bool _disposed;
    private bool _isClearingSessions;
    private readonly SynchronizationContext? _owner = SynchronizationContext.Current;
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    internal static readonly TimeSpan DefaultOwnerDrawTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _ownerDrawTimeout;

    public CadOleSessionController(CadEditor editor, IOleHostService host,
        ISubscriber<CadOleObjectUpdatedMessage> updates, Action<EntityId> invalidateView, TimeSpan? ownerDrawTimeout = null)
    {
        _ownerDrawTimeout = ownerDrawTimeout ?? DefaultOwnerDrawTimeout;
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _oleHostService = host ?? throw new ArgumentNullException(nameof(host));
        _invalidateView = invalidateView ?? throw new ArgumentNullException(nameof(invalidateView));
        _subscription = (updates ?? throw new ArgumentNullException(nameof(updates))).Subscribe(OnOleObjectUpdated);
        _editor.DocumentCommands.DocumentChanged += OnDocumentChanged;
    }

    public CadOleImportData? LoadFromClipboard() => _oleHostService.LoadFromClipboard();

    public void BeginEdit(CadOleObject entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!CadEntityAccessPolicy.IsEditable(_editor.Document, entity))
            return;
        _openOleEditEntityIds.Add(entity.Id);
        try
        {
            _oleHostService.BeginEdit(_oleEditSessionId, entity.Id, entity.CopyOleBytes(),
                string.IsNullOrWhiteSpace(entity.Name) ? entity.SourceName : entity.Name);
        }
        catch
        {
            _openOleEditEntityIds.Remove(entity.Id);
            throw;
        }
    }

    public void ReplaceEditor(CadEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ClearSessions();
        _editor.DocumentCommands.DocumentChanged -= OnDocumentChanged;
        _editor = editor;
        _oleEditSessionId = Guid.NewGuid();
        _editor.DocumentCommands.DocumentChanged += OnDocumentChanged;
    }

    private void OnDocumentChanged(object? sender, CadDocumentChangeSet changes)
    {
        CloseStaleOleEditSessions();
        CloseReplacedOleEditSessions(changes);
        ReleaseChangedOleRenderSessions(changes);
    }

    private void OnOleObjectUpdated(CadOleObjectUpdatedMessage message)
    {
        if (_disposed || _isClearingSessions || message.SessionId != _oleEditSessionId ||
            (message.IsPersisted && !_openOleEditEntityIds.Contains(message.EntityId)) ||
            !_editor.Document.TryGetEntity(message.EntityId, out var entity) ||
            entity is not CadOleObject oleObject ||
            !CadEntityAccessPolicy.IsEditable(_editor.Document, oleObject))
        {
            return;
        }

        if (!message.IsPersisted)
        {
            _invalidateView(message.EntityId);
            return;
        }

        if (message.Data is null || !HasOleDataChanged(oleObject, message.Data))
            return;

        // Storage changes are a document command; view-only changes are redrawn from the active OLE session.
        _isApplyingOleHostUpdate = true;
        try
        {
            _editor.SetOleObjectData(
                message.EntityId,
                message.Data.OleBytes,
                message.Data.ContentType,
                message.Data.SourceName);
        }
        finally
        {
            _isApplyingOleHostUpdate = false;
        }
    }

    /// <summary>
    /// Draws one OLE tile. Print, print preview and view capture render on their own STA threads,
    /// but OLE objects and the host's render-session cache belong to the thread that owns this
    /// controller (the UI thread), so those calls are marshalled there. The caller is blocked only
    /// while the UI thread runs the draw; if the UI thread does not respond in time the tile is skipped.
    /// </summary>
    public CadOleRenderData? Draw(CadOleRenderRequest request)
    {
        if (_disposed)
            return null;
        if (_owner is null || Environment.CurrentManagedThreadId == _ownerThreadId)
            return DrawOnOwner(request);

        const int pending = 0, running = 1, abandoned = 2;
        var state = pending;
        CadOleRenderData? result = null;
        ExceptionDispatchInfo? failure = null;
        // Not disposed when the draw is abandoned: a draw already running still sets it when it ends.
        var completed = new ManualResetEventSlim();
        _owner.Post(_ =>
        {
            if (Interlocked.CompareExchange(ref state, running, pending) != pending)
                return;
            try { result = DrawOnOwner(request); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
            finally { completed.Set(); }
        }, null);
        // Still queued: marking it abandoned makes the owner skip it. Already running (an OLE server can
        // hang mid-draw): it cannot be stopped, so wait once more, bounded, then skip the tile and drop
        // its late result instead of blocking the print thread for good.
        if (!completed.Wait(_ownerDrawTimeout) &&
            (Interlocked.CompareExchange(ref state, abandoned, pending) == pending || !completed.Wait(_ownerDrawTimeout)))
            return null;

        completed.Dispose();
        failure?.Throw();
        return result;
    }

    private CadOleRenderData? DrawOnOwner(CadOleRenderRequest request)
    {
        if (_disposed)
            return null;
        var drawData = _oleHostService.DrawOleObject(
            _oleEditSessionId,
            new CadOleDrawRequest(
                request.RenderKey.EntityId,
                request.RenderKey.RenderId,
                request.OleBytes,
                request.FullPixelWidth,
                request.FullPixelHeight,
                request.RegionX,
                request.RegionY,
                request.PixelWidth,
                request.PixelHeight));

        return drawData is null
            ? null
            : new CadOleRenderData(
                drawData.PixelWidth,
                drawData.PixelHeight,
                drawData.Stride,
                drawData.Pixels);
    }

    private static bool HasOleDataChanged(CadOleObject oleObject, CadOleImportData updated)
    {
        return !oleObject.OleMemory.Span.SequenceEqual(updated.OleBytes) ||
               !string.Equals(oleObject.ContentType, updated.ContentType, StringComparison.Ordinal) ||
               !string.Equals(oleObject.SourceName, updated.SourceName, StringComparison.Ordinal);
    }

    public void Release(CadOleRenderKey renderKey)
    {
        if (_disposed)
            return;
        if (_owner is not null && Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            _owner.Post(_ => Release(renderKey), null);
            return;
        }
        if (renderKey.EntityId is { } entityId)
            _oleHostService.ReleaseRenderSession(_oleEditSessionId, entityId);
        else
            _oleHostService.ReleaseTransientRenderSession(_oleEditSessionId, renderKey.RenderId);
    }

    private void CloseReplacedOleEditSessions(CadDocumentChangeSet changes)
    {
        if (_isApplyingOleHostUpdate || _openOleEditEntityIds.Count == 0)
            return;

        foreach (var change in changes.EntityChanges)
        {
            if ((change.Kind & CadEntityChangeKind.EmbeddedData) == 0 ||
                !_openOleEditEntityIds.Remove(change.EntityId))
            {
                continue;
            }

            _oleHostService.EndEditSession(_oleEditSessionId, change.EntityId);
        }
    }

    private void ReleaseChangedOleRenderSessions(CadDocumentChangeSet changes)
    {
        foreach (var change in changes.EntityChanges)
        {
            if (!ShouldReleaseOleRenderSession(change))
                continue;

            _oleHostService.ReleaseRenderSession(_oleEditSessionId, change.EntityId);
        }
    }

    private bool ShouldReleaseOleRenderSession(CadEntityChange change)
    {
        if ((change.Kind & CadEntityChangeKind.Deleted) != 0)
            return true;

        if ((change.Kind & CadEntityChangeKind.Appearance) == 0)
            return false;

        return _editor.Document.TryGetEntity(change.EntityId, out var entity) &&
               entity is CadOleObject;
    }

    private void CloseStaleOleEditSessions()
    {
        if (_openOleEditEntityIds.Count == 0)
            return;

        foreach (var entityId in _openOleEditEntityIds.ToArray())
        {
            if (_editor.Document.TryGetEntity(entityId, out var entity) &&
                entity is CadOleObject &&
                CadEntityAccessPolicy.IsEditable(_editor.Document, entity))
            {
                continue;
            }

            _openOleEditEntityIds.Remove(entityId);
            _oleHostService.EndEditSession(_oleEditSessionId, entityId);
        }
    }

    private void ClearSessions()
    {
        // Remove ownership first: closing an OLE server may synchronously publish a save.
        _isClearingSessions = true;
        _openOleEditEntityIds.Clear();
        try
        {
            try { _oleHostService.EndEditSessions(_oleEditSessionId); }
            finally { _oleHostService.ReleaseRenderSessions(_oleEditSessionId); }
        }
        finally { _isClearingSessions = false; }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _editor.DocumentCommands.DocumentChanged -= OnDocumentChanged;
        try { _subscription.Dispose(); }
        finally { ClearSessions(); }
    }
}
