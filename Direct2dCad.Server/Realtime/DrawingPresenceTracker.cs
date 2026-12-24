using System.Collections.Concurrent;
using Direct2dCad.Cloud.Contracts;

namespace Direct2dCad.Server.Realtime;

public sealed class DrawingPresenceTracker
{
    private sealed class ConnectionEntry
    {
        public required string ConnectionId { get; init; }
        public required Guid WorkspaceId { get; init; }
        public required Guid DrawingId { get; init; }
        public required Guid UserId { get; init; }
        public required string DisplayName { get; init; }
        public DateTimeOffset JoinedAtUtc { get; init; } = DateTimeOffset.UtcNow;
        public double? CursorWorldX { get; set; }
        public double? CursorWorldY { get; set; }
        public string? ActiveTool { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, ConnectionEntry> _byConnection = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, HashSet<string>> _byDrawing = new();

    public IReadOnlyList<DrawingPresenceDto> Join(
        string connectionId,
        Guid workspaceId,
        Guid drawingId,
        Guid userId,
        string displayName,
        out (Guid WorkspaceId, Guid DrawingId)? leftPrevious)
    {
        lock (_gate)
        {
            leftPrevious = RemoveConnectionLocked(connectionId);

            var entry = new ConnectionEntry
            {
                ConnectionId = connectionId,
                WorkspaceId = workspaceId,
                DrawingId = drawingId,
                UserId = userId,
                DisplayName = displayName
            };
            _byConnection[connectionId] = entry;
            var group = _byDrawing.GetOrAdd(drawingId, _ => new HashSet<string>(StringComparer.Ordinal));
            group.Add(connectionId);
            return SnapshotLocked(drawingId);
        }
    }

    public (Guid WorkspaceId, Guid DrawingId, IReadOnlyList<DrawingPresenceDto> Remaining)? Leave(string connectionId)
    {
        lock (_gate)
        {
            var removed = RemoveConnectionLocked(connectionId);
            if (removed is null)
                return null;
            return (removed.Value.WorkspaceId, removed.Value.DrawingId, SnapshotLocked(removed.Value.DrawingId));
        }
    }

    public (Guid WorkspaceId, Guid DrawingId, IReadOnlyList<DrawingPresenceDto> Collaborators)? UpdateCursor(
        string connectionId,
        Guid drawingId,
        double worldX,
        double worldY,
        string? activeTool)
    {
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var entry) || entry.DrawingId != drawingId)
                return null;
            entry.CursorWorldX = double.IsFinite(worldX) ? worldX : null;
            entry.CursorWorldY = double.IsFinite(worldY) ? worldY : null;
            entry.ActiveTool = string.IsNullOrWhiteSpace(activeTool) ? null : activeTool.Trim();
            return (entry.WorkspaceId, entry.DrawingId, SnapshotLocked(drawingId));
        }
    }

    public IReadOnlyList<DrawingPresenceDto> GetCollaborators(Guid drawingId)
    {
        lock (_gate)
            return SnapshotLocked(drawingId);
    }

    private (Guid WorkspaceId, Guid DrawingId)? RemoveConnectionLocked(string connectionId)
    {
        if (!_byConnection.Remove(connectionId, out var entry))
            return null;

        if (_byDrawing.TryGetValue(entry.DrawingId, out var group))
        {
            group.Remove(connectionId);
            if (group.Count == 0)
                _byDrawing.TryRemove(entry.DrawingId, out _);
        }
        return (entry.WorkspaceId, entry.DrawingId);
    }

    private IReadOnlyList<DrawingPresenceDto> SnapshotLocked(Guid drawingId)
    {
        if (!_byDrawing.TryGetValue(drawingId, out var connections) || connections.Count == 0)
            return [];

        var list = new List<DrawingPresenceDto>(connections.Count);
        foreach (var id in connections)
        {
            if (_byConnection.TryGetValue(id, out var entry))
            {
                list.Add(new DrawingPresenceDto(
                    entry.UserId,
                    entry.DisplayName,
                    entry.JoinedAtUtc,
                    entry.CursorWorldX,
                    entry.CursorWorldY,
                    entry.ActiveTool));
            }
        }
        return list;
    }
}
