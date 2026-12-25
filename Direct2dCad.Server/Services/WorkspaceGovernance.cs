using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Server.Configuration;
using Direct2dCad.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Direct2dCad.Server.Services;

public static class WorkspaceGovernance
{
    public static void ApplyPlanQuotas(CloudWorkspaceEntity workspace, WorkspacePlanTier tier, CloudServerOptions options)
    {
        var limits = options.GetQuotaForPlan(tier);
        workspace.PlanTier = tier;
        workspace.MaxDrawings = limits.MaxDrawings;
        workspace.MaxStorageBytes = limits.MaxStorageBytes;
        workspace.MaxMembers = limits.MaxMembers;
        workspace.MaxShareLinks = limits.MaxShareLinks;
    }

    public static async Task<WorkspaceUsageDto> ComputeUsageAsync(
        CadCloudDbContext db,
        CloudWorkspaceEntity workspace,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var drawings = await db.Drawings
            .AsNoTracking()
            .Where(d => d.WorkspaceId == workspace.Id)
            .Select(d => d.SizeBytes)
            .ToListAsync(ct);

        var memberCount = await db.WorkspaceMembers
            .AsNoTracking()
            .CountAsync(m => m.WorkspaceId == workspace.Id, ct);

        var activeShares = await db.DrawingShareLinks
            .AsNoTracking()
            .Where(s => s.WorkspaceId == workspace.Id && s.RevokedAtUtc == null)
            .Select(s => s.ExpiresAtUtc)
            .ToListAsync(ct);

        var activeShareCount = activeShares.Count(exp => exp is null || exp > now);

        return new WorkspaceUsageDto(
            workspace.Id,
            workspace.PlanTier,
            drawings.Count,
            workspace.MaxDrawings,
            drawings.Sum(),
            workspace.MaxStorageBytes,
            memberCount,
            workspace.MaxMembers,
            activeShareCount,
            workspace.MaxShareLinks);
    }

    public static void RecordAudit(
        CadCloudDbContext db,
        HttpContext http,
        Guid? workspaceId,
        Guid? actorUserId,
        string actorEmail,
        string action,
        string resourceType,
        string? resourceId,
        string summary)
    {
        var ip = http.Connection.RemoteIpAddress?.ToString();
        if (http.Request.Headers.TryGetValue("X-Forwarded-For", out var forwarded) &&
            !string.IsNullOrWhiteSpace(forwarded))
        {
            ip = forwarded.ToString().Split(',')[0].Trim();
        }

        db.AuditLogs.Add(new AuditLogEntity
        {
            WorkspaceId = workspaceId,
            ActorUserId = actorUserId,
            ActorEmail = string.IsNullOrWhiteSpace(actorEmail) ? "anonymous" : actorEmail.Trim(),
            Action = action,
            ResourceType = resourceType,
            ResourceId = resourceId,
            Summary = summary.Length > 500 ? summary[..500] : summary,
            IpAddress = ip is { Length: > 64 } ? ip[..64] : ip,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
    }
}
