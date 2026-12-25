using Direct2dCad.Cloud.Contracts;

namespace Direct2dCad.Server.Data;

public sealed class CloudUserEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = string.Empty;
    public string NormalizedEmail { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public List<WorkspaceMemberEntity> Memberships { get; set; } = [];
    public List<RefreshTokenEntity> RefreshTokens { get; set; } = [];
}

public sealed class RefreshTokenEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
    public string? ReplacedByTokenHash { get; set; }
    public string? CreatedByIp { get; set; }
    public string? UserAgent { get; set; }

    public CloudUserEntity User { get; set; } = null!;
}

public sealed class CloudWorkspaceEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public WorkspacePlanTier PlanTier { get; set; } = WorkspacePlanTier.Free;
    public int MaxDrawings { get; set; } = 25;
    public long MaxStorageBytes { get; set; } = 100L * 1024 * 1024;
    public int MaxMembers { get; set; } = 3;
    public int MaxShareLinks { get; set; } = 5;
    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public List<WorkspaceMemberEntity> Members { get; set; } = [];
    public List<CloudDrawingEntity> Drawings { get; set; } = [];
    public List<WorkspaceInvitationEntity> Invitations { get; set; } = [];
    public List<WorkspaceApiKeyEntity> ApiKeys { get; set; } = [];
}

public sealed class WorkspaceMemberEntity
{
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
    public WorkspaceRole Role { get; set; } = WorkspaceRole.Editor;
    public DateTimeOffset JoinedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public CloudWorkspaceEntity Workspace { get; set; } = null!;
    public CloudUserEntity User { get; set; } = null!;
}

public sealed class WorkspaceInvitationEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string NormalizedEmail { get; set; } = string.Empty;
    public WorkspaceRole Role { get; set; } = WorkspaceRole.Editor;
    public string Token { get; set; } = string.Empty;
    public Guid InvitedByUserId { get; set; }
    public string InvitedByName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? AcceptedAtUtc { get; set; }
    public Guid? AcceptedByUserId { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }

    public CloudWorkspaceEntity Workspace { get; set; } = null!;
}

public sealed class CloudDrawingEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int CurrentVersion { get; set; } = 1;
    public string CurrentBlobSha256 { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public int EntityCount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public Guid UpdatedByUserId { get; set; }
    public string UpdatedByName { get; set; } = string.Empty;
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public string? DeletedByName { get; set; }

    public CloudWorkspaceEntity Workspace { get; set; } = null!;
    public List<DrawingRevisionEntity> Revisions { get; set; } = [];
    public DrawingLockEntity? Lock { get; set; }
    public List<DrawingShareLinkEntity> ShareLinks { get; set; } = [];
    public List<DrawingCommentEntity> Comments { get; set; } = [];
}

public sealed class DrawingRevisionEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DrawingId { get; set; }
    public int Version { get; set; }
    public string BlobSha256 { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public int EntityCount { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public Guid CreatedByUserId { get; set; }
    public string CreatedByName { get; set; } = string.Empty;

    public CloudDrawingEntity Drawing { get; set; } = null!;
}

public sealed class DrawingLockEntity
{
    public Guid DrawingId { get; set; }
    public Guid HolderUserId { get; set; }
    public string HolderDisplayName { get; set; } = string.Empty;
    public DateTimeOffset AcquiredAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }

    public CloudDrawingEntity Drawing { get; set; } = null!;
}

public sealed class DrawingShareLinkEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid DrawingId { get; set; }
    public string Token { get; set; } = string.Empty;
    public string? Label { get; set; }
    public string? PasswordHash { get; set; }
    public bool AllowExport { get; set; } = true;
    public int ViewCount { get; set; }
    public Guid CreatedByUserId { get; set; }
    public string CreatedByName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public DateTimeOffset? LastAccessedAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }

    public CloudDrawingEntity Drawing { get; set; } = null!;
}

public sealed class WorkspaceApiKeyEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string KeyPrefix { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public WorkspaceRole Role { get; set; } = WorkspaceRole.Editor;
    public Guid CreatedByUserId { get; set; }
    public string CreatedByName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public DateTimeOffset? LastUsedAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }

    public CloudWorkspaceEntity Workspace { get; set; } = null!;
}

public sealed class DrawingCommentEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid DrawingId { get; set; }
    public Guid AuthorUserId { get; set; }
    public string AuthorName { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public double? WorldX { get; set; }
    public double? WorldY { get; set; }
    public bool IsResolved { get; set; }
    public string? ResolvedByName { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public CloudDrawingEntity Drawing { get; set; } = null!;
}

public sealed class AuditLogEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? WorkspaceId { get; set; }
    public Guid? ActorUserId { get; set; }
    public string ActorEmail { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string ResourceType { get; set; } = string.Empty;
    public string? ResourceId { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? IpAddress { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PasswordResetTokenEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? UsedAtUtc { get; set; }

    public CloudUserEntity User { get; set; } = null!;
}

public sealed class WorkspaceAiConfigEntity
{
    public Guid WorkspaceId { get; set; }
    public string Provider { get; set; } = "builtin";
    public string Endpoint { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string? ApiKey { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public CloudWorkspaceEntity Workspace { get; set; } = null!;
}

public sealed class AiUsageLogEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
    public Guid? DrawingId { get; set; }
    public string Provider { get; set; } = "builtin";
    public string Model { get; set; } = string.Empty;
    public string Operation { get; set; } = "chat";
    public int ToolCallCount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class BillingEventEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string ExternalEventId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public WorkspacePlanTier PlanTier { get; set; } = WorkspacePlanTier.Free;
    public long AmountCents { get; set; }
    public string Currency { get; set; } = "USD";
    public string Status { get; set; } = "paid";
    public string Summary { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
