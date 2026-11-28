using Direct2dCad.Db;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.Windows.Interop;
using global::Avalonia.Threading;
using MessagePipe;

namespace Direct2dCad.Avalonia.Services;

/// <summary>Adapts the shared OLE session host (Windows.Interop) to the view models, on the Avalonia UI thread.</summary>
internal sealed class OleHostService : IOleHostService, IDisposable
{
    private readonly IPublisher<CadOleObjectUpdatedMessage> _publisher;
    private readonly OleHost<EntityId> _host;
    private readonly IMainWindowAccessor _windows;
    public OleHostService(IPublisher<CadOleObjectUpdatedMessage> publisher, IMainWindowAccessor windows)
    {
        _publisher = publisher; _windows = windows;
        _host = new(action => Dispatcher.UIThread.Post(action), ex => _windows.Window?.ShowNotification(ex.Message));
    }
    internal static CadOleImportData ToImportData(OleSnapshot snapshot) =>
        new(snapshot.Payload, "application/x-ole-storage", snapshot.Name, snapshot.AspectRatio);
    public CadOleImportData? LoadFromClipboard() => _host.LoadFromClipboard() is { } snapshot ? ToImportData(snapshot) : null;
    public CadOleDrawData? DrawOleObject(Guid sessionId, CadOleDrawRequest request)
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
        return new(tile.Width, tile.Height, tile.Stride, tile.Pixels);
    }
    public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string name)
    {
        // The view model ignores a failed open, so this is the only place the user can learn why nothing appeared.
        try
        {
            _host.BeginEdit(
                sessionId,
                entityId,
                oleBytes,
                name,
                _windows.OwnerHandle,
                (snapshot, persisted) => _publisher.Publish(new(sessionId, entityId, snapshot is null ? null : ToImportData(snapshot), persisted)));
        }
        catch (Exception ex) { _windows.Window?.ShowNotification(ex.Message); throw; }
    }
    public void EndEditSession(Guid sessionId, EntityId entityId) => _host.EndEditSession(sessionId, entityId);
    public void EndEditSessions(Guid sessionId) => _host.EndEditSessions(sessionId);
    public void ReleaseRenderSession(Guid sessionId, EntityId entityId) => _host.ReleaseRenderSession(sessionId, entityId);
    public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) => _host.ReleaseTransientRenderSession(sessionId, renderId);
    public void ReleaseRenderSessions(Guid sessionId) => _host.ReleaseRenderSessions(sessionId);
    public void Dispose() => _host.Dispose();
#if SMOKE_TESTS
    internal CadOleImportData CreateSmokeFixture() { using var native = OleSession.CreateFixture(); return ToImportData(native.CreateSnapshot()); }
#endif
}
