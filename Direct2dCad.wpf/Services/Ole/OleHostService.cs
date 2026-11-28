using System.Windows.Interop;
using System.Windows.Threading;
using Direct2dCad.Db;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.Windows.Interop;
using Direct2dCad.wpf.Services.Application;
using MessagePipe;

namespace Direct2dCad.wpf.Services.Ole;

/// <summary>
/// Adapts the shared OLE session host (Windows.Interop) to the view models. The host belongs to the thread that
/// creates this service, the UI thread: OLE objects are apartment-bound and the session caches are shared with
/// the screen renderer, so a print or capture thread is refused. CadOleSessionController marshals those draws
/// to the UI thread before they get here.
/// </summary>
internal sealed class OleHostService : IOleHostService, IDisposable
{
    private readonly IPublisher<CadOleObjectUpdatedMessage> _updatedPublisher;
    private readonly OleHost<EntityId> _host;

    public OleHostService(
        IPublisher<CadOleObjectUpdatedMessage> updatedPublisher,
        Dispatcher? dispatcher = null,
        ICadMessageLog? messageLog = null)
    {
        _updatedPublisher = updatedPublisher;
        var uiDispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;
        void OnError(Exception ex)
        {
            WpfCrashLog.Write(ex, "OLE update");
            messageLog?.Add(ex.Message, CadMessageLevel.Warning, "OLE");
        }
        // A failed snapshot of an edited object is logged rather than silently discarded; the server's save still completes.
        _host = uiDispatcher.CheckAccess()
            ? new OleHost<EntityId>(action => uiDispatcher.BeginInvoke(action), OnError)
            : uiDispatcher.Invoke(() => new OleHost<EntityId>(action => uiDispatcher.BeginInvoke(action), OnError));
    }

    public CadOleImportData? LoadFromClipboard() =>
        _host.LoadFromClipboard() is { } snapshot ? ToImportData(snapshot) : null;

    public void BeginEdit(
        Guid sessionId,
        EntityId entityId,
        byte[] oleBytes,
        string objectName)
    {
        var hwnd = System.Windows.Application.Current?.MainWindow is { } window
            ? new WindowInteropHelper(window).Handle
            : IntPtr.Zero;

        _host.BeginEdit(sessionId, entityId, oleBytes, objectName, hwnd, (snapshot, isPersisted) =>
            _updatedPublisher.Publish(new CadOleObjectUpdatedMessage(
                sessionId,
                entityId,
                snapshot is null ? null : ToImportData(snapshot),
                isPersisted)));
    }

    public CadOleDrawData? DrawOleObject(
        Guid sessionId,
        CadOleDrawRequest request)
    {
        var tile = _host.Draw(
            sessionId,
            request.EntityId,
            request.RenderId,
            request.OleBytes.Span,
            request.FullPixelWidth,
            request.FullPixelHeight,
            request.RegionX,
            request.RegionY,
            request.PixelWidth,
            request.PixelHeight);
        return new CadOleDrawData(tile.Width, tile.Height, tile.Stride, tile.Pixels);
    }

    public void EndEditSession(Guid sessionId, EntityId entityId) => _host.EndEditSession(sessionId, entityId);

    public void EndEditSessions(Guid sessionId) => _host.EndEditSessions(sessionId);

    public void ReleaseRenderSession(Guid sessionId, EntityId entityId) => _host.ReleaseRenderSession(sessionId, entityId);

    public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) => _host.ReleaseTransientRenderSession(sessionId, renderId);

    public void ReleaseRenderSessions(Guid sessionId) => _host.ReleaseRenderSessions(sessionId);

    public void Dispose() => _host.Dispose();

    private static CadOleImportData ToImportData(OleSnapshot snapshot) =>
        new(snapshot.Payload, "application/x-ole-storage", snapshot.Name, snapshot.AspectRatio);
}
