using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;

namespace Direct2dCad.Cloud.Contracts;

/// <summary>
/// Cross-platform SignalR collaboration client connecting to <c>/hubs/collaboration</c> for live drawing presence,
/// cursor tracking, revision notifications, and lock updates.
/// </summary>
public sealed class CadCloudRealtimeClient : IAsyncDisposable
{
    private readonly HubConnection _connection;
    private (Guid WorkspaceId, Guid DrawingId)? _joinedDrawing;

    public CadCloudRealtimeClient(
        Uri serverBaseUri,
        Func<Task<string?>> accessTokenProvider,
        Action<HttpConnectionOptions>? configureConnection = null)
    {
        ArgumentNullException.ThrowIfNull(serverBaseUri);
        ArgumentNullException.ThrowIfNull(accessTokenProvider);

        var hubUri = new Uri(serverBaseUri, CloudHubEvents.HubPath.TrimStart('/'));
        _connection = new HubConnectionBuilder()
            .WithUrl(hubUri, options =>
            {
                options.AccessTokenProvider = accessTokenProvider;
                configureConnection?.Invoke(options);
            })
            .WithAutomaticReconnect()
            .Build();

        _connection.On<DrawingPresenceChangedEvent>(CloudHubEvents.PresenceUpdated, e => PresenceUpdated?.Invoke(e));
        _connection.On<DrawingChangedEvent>(CloudHubEvents.DrawingChanged, e => DrawingChanged?.Invoke(e));
        _connection.On<DrawingLockChangedEvent>(CloudHubEvents.LockChanged, e => LockChanged?.Invoke(e));
        _connection.On<DrawingScenePatchEvent>(CloudHubEvents.ScenePatch, e => ScenePatchReceived?.Invoke(e));

        _connection.Reconnecting += ex =>
        {
            ConnectionStateChanged?.Invoke(_connection.State, ex);
            return Task.CompletedTask;
        };
        _connection.Reconnected += async _ =>
        {
            ConnectionStateChanged?.Invoke(_connection.State, null);
            if (_joinedDrawing is { } joined)
            {
                try
                {
                    await _connection.InvokeAsync("JoinDrawing", joined.WorkspaceId, joined.DrawingId);
                }
                catch
                {
                    // Best-effort re-join after reconnect.
                }
            }
        };
        _connection.Closed += ex =>
        {
            ConnectionStateChanged?.Invoke(_connection.State, ex);
            return Task.CompletedTask;
        };
    }

    public HubConnectionState State => _connection.State;

    public event Action<DrawingPresenceChangedEvent>? PresenceUpdated;
    public event Action<DrawingChangedEvent>? DrawingChanged;
    public event Action<DrawingLockChangedEvent>? LockChanged;
    public event Action<DrawingScenePatchEvent>? ScenePatchReceived;
    public event Action<HubConnectionState, Exception?>? ConnectionStateChanged;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_connection.State == HubConnectionState.Disconnected)
        {
            await _connection.StartAsync(ct);
            ConnectionStateChanged?.Invoke(_connection.State, null);
        }
    }

    public async Task<IReadOnlyList<DrawingPresenceDto>> JoinDrawingAsync(
        Guid workspaceId,
        Guid drawingId,
        CancellationToken ct = default)
    {
        await StartAsync(ct);
        var collaborators = await _connection.InvokeAsync<IReadOnlyList<DrawingPresenceDto>>(
            "JoinDrawing",
            workspaceId,
            drawingId,
            ct);
        _joinedDrawing = (workspaceId, drawingId);
        return collaborators;
    }

    public async Task LeaveDrawingAsync(Guid drawingId, CancellationToken ct = default)
    {
        if (_joinedDrawing?.DrawingId == drawingId)
            _joinedDrawing = null;
        if (_connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("LeaveDrawing", drawingId, ct);
    }

    public Task UpdateCursorAsync(
        Guid drawingId,
        double worldX,
        double worldY,
        string? activeTool,
        CancellationToken ct = default) =>
        _connection.State == HubConnectionState.Connected
            ? _connection.SendAsync("UpdateCursor", drawingId, worldX, worldY, activeTool, ct)
            : Task.CompletedTask;

    public Task BroadcastScenePatchAsync(
        Guid drawingId,
        string op,
        IReadOnlyList<CadSceneEntityDto>? upsertedEntities = null,
        IReadOnlyList<long>? deletedEntityIds = null,
        IReadOnlyList<CadSceneLayerDto>? layers = null,
        CancellationToken ct = default) =>
        _connection.State == HubConnectionState.Connected
            ? _connection.SendAsync("BroadcastScenePatch", drawingId, op, upsertedEntities, deletedEntityIds, layers, ct)
            : Task.CompletedTask;

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
