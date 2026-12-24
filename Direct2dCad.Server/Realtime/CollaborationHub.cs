using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Server.Data;
using Direct2dCad.Server.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Direct2dCad.Server.Realtime;

[Authorize]
public sealed class CollaborationHub(
    CadCloudDbContext db,
    DrawingPresenceTracker presence) : Hub
{
    public static string DrawingGroup(Guid drawingId) => $"drawing:{drawingId:D}";

    public async Task<IReadOnlyList<DrawingPresenceDto>> JoinDrawing(Guid workspaceId, Guid drawingId)
    {
        var userId = Context.User!.GetUserId();
        var displayName = Context.User!.GetDisplayName();

        var isMember = await db.WorkspaceMembers
            .AsNoTracking()
            .AnyAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId);
        if (!isMember)
            throw new HubException("Access denied to this workspace.");

        var drawingExists = await db.Drawings
            .AsNoTracking()
            .AnyAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId);
        if (!drawingExists)
            throw new HubException("Drawing not found in this workspace.");

        var collaborators = presence.Join(
            Context.ConnectionId,
            workspaceId,
            drawingId,
            userId,
            displayName,
            out var previous);

        if (previous is { } prev && prev.DrawingId != drawingId)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, DrawingGroup(prev.DrawingId));
            var prevRemaining = presence.GetCollaborators(prev.DrawingId);
            await Clients.Group(DrawingGroup(prev.DrawingId)).SendAsync(
                CloudHubEvents.PresenceUpdated,
                new DrawingPresenceChangedEvent(prev.WorkspaceId, prev.DrawingId, prevRemaining));
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, DrawingGroup(drawingId));
        await Clients.Group(DrawingGroup(drawingId)).SendAsync(
            CloudHubEvents.PresenceUpdated,
            new DrawingPresenceChangedEvent(workspaceId, drawingId, collaborators));

        return collaborators;
    }

    public async Task LeaveDrawing(Guid drawingId)
    {
        var left = presence.Leave(Context.ConnectionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, DrawingGroup(drawingId));
        if (left is { } info)
        {
            await Clients.Group(DrawingGroup(info.DrawingId)).SendAsync(
                CloudHubEvents.PresenceUpdated,
                new DrawingPresenceChangedEvent(info.WorkspaceId, info.DrawingId, info.Remaining));
        }
    }

    public async Task UpdateCursor(Guid drawingId, double worldX, double worldY, string? activeTool)
    {
        var updated = presence.UpdateCursor(Context.ConnectionId, drawingId, worldX, worldY, activeTool);
        if (updated is { } info)
        {
            await Clients.OthersInGroup(DrawingGroup(info.DrawingId)).SendAsync(
                CloudHubEvents.PresenceUpdated,
                new DrawingPresenceChangedEvent(info.WorkspaceId, info.DrawingId, info.Collaborators));
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var left = presence.Leave(Context.ConnectionId);
        if (left is { } info)
        {
            await Clients.Group(DrawingGroup(info.DrawingId)).SendAsync(
                CloudHubEvents.PresenceUpdated,
                new DrawingPresenceChangedEvent(info.WorkspaceId, info.DrawingId, info.Remaining));
        }
        await base.OnDisconnectedAsync(exception);
    }
}
