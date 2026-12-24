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
}

public sealed class CloudWorkspaceEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public List<WorkspaceMemberEntity> Members { get; set; } = [];
    public List<CloudDrawingEntity> Drawings { get; set; } = [];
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

    public CloudWorkspaceEntity Workspace { get; set; } = null!;
    public List<DrawingRevisionEntity> Revisions { get; set; } = [];
    public DrawingLockEntity? Lock { get; set; }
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
