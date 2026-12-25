using Microsoft.EntityFrameworkCore;

namespace Direct2dCad.Server.Data;

public sealed class CadCloudDbContext(DbContextOptions<CadCloudDbContext> options) : DbContext(options)
{
    public DbSet<CloudUserEntity> Users => Set<CloudUserEntity>();
    public DbSet<RefreshTokenEntity> RefreshTokens => Set<RefreshTokenEntity>();
    public DbSet<CloudWorkspaceEntity> Workspaces => Set<CloudWorkspaceEntity>();
    public DbSet<WorkspaceMemberEntity> WorkspaceMembers => Set<WorkspaceMemberEntity>();
    public DbSet<WorkspaceInvitationEntity> WorkspaceInvitations => Set<WorkspaceInvitationEntity>();
    public DbSet<CloudDrawingEntity> Drawings => Set<CloudDrawingEntity>();
    public DbSet<DrawingRevisionEntity> DrawingRevisions => Set<DrawingRevisionEntity>();
    public DbSet<DrawingLockEntity> DrawingLocks => Set<DrawingLockEntity>();
    public DbSet<DrawingShareLinkEntity> DrawingShareLinks => Set<DrawingShareLinkEntity>();
    public DbSet<WorkspaceApiKeyEntity> WorkspaceApiKeys => Set<WorkspaceApiKeyEntity>();
    public DbSet<DrawingCommentEntity> DrawingComments => Set<DrawingCommentEntity>();
    public DbSet<AuditLogEntity> AuditLogs => Set<AuditLogEntity>();
    public DbSet<PasswordResetTokenEntity> PasswordResetTokens => Set<PasswordResetTokenEntity>();
    public DbSet<WorkspaceAiConfigEntity> WorkspaceAiConfigs => Set<WorkspaceAiConfigEntity>();
    public DbSet<AiUsageLogEntity> AiUsageLogs => Set<AiUsageLogEntity>();
    public DbSet<BillingEventEntity> BillingEvents => Set<BillingEventEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CloudUserEntity>(entity =>
        {
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Email).HasMaxLength(256).IsRequired();
            entity.Property(u => u.NormalizedEmail).HasMaxLength(256).IsRequired();
            entity.Property(u => u.DisplayName).HasMaxLength(128).IsRequired();
            entity.Property(u => u.PasswordHash).HasMaxLength(256).IsRequired();
            entity.HasIndex(u => u.NormalizedEmail).IsUnique();
        });

        modelBuilder.Entity<RefreshTokenEntity>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
            entity.Property(t => t.ReplacedByTokenHash).HasMaxLength(64);
            entity.Property(t => t.CreatedByIp).HasMaxLength(64);
            entity.Property(t => t.UserAgent).HasMaxLength(256);
            entity.HasIndex(t => t.TokenHash).IsUnique();
            entity.HasIndex(t => t.UserId);
            entity.HasOne(t => t.User)
                .WithMany(u => u.RefreshTokens)
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CloudWorkspaceEntity>(entity =>
        {
            entity.HasKey(w => w.Id);
            entity.Property(w => w.Slug).HasMaxLength(96).IsRequired();
            entity.Property(w => w.Name).HasMaxLength(128).IsRequired();
            entity.HasIndex(w => w.Slug).IsUnique();
        });

        modelBuilder.Entity<WorkspaceMemberEntity>(entity =>
        {
            entity.HasKey(m => new { m.WorkspaceId, m.UserId });
            entity.HasOne(m => m.Workspace)
                .WithMany(w => w.Members)
                .HasForeignKey(m => m.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(m => m.User)
                .WithMany(u => u.Memberships)
                .HasForeignKey(m => m.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceInvitationEntity>(entity =>
        {
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Email).HasMaxLength(256).IsRequired();
            entity.Property(i => i.NormalizedEmail).HasMaxLength(256).IsRequired();
            entity.Property(i => i.Token).HasMaxLength(96).IsRequired();
            entity.Property(i => i.InvitedByName).HasMaxLength(128).IsRequired();
            entity.HasIndex(i => i.Token).IsUnique();
            entity.HasIndex(i => new { i.WorkspaceId, i.NormalizedEmail });
            entity.HasOne(i => i.Workspace)
                .WithMany(w => w.Invitations)
                .HasForeignKey(i => i.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CloudDrawingEntity>(entity =>
        {
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Name).HasMaxLength(200).IsRequired();
            entity.Property(d => d.Description).HasMaxLength(1000);
            entity.Property(d => d.CurrentBlobSha256).HasMaxLength(64).IsRequired();
            entity.Property(d => d.UpdatedByName).HasMaxLength(128).IsRequired();
            entity.Property(d => d.DeletedByName).HasMaxLength(128);
            entity.HasIndex(d => new { d.WorkspaceId, d.UpdatedAtUtc });
            entity.HasIndex(d => new { d.WorkspaceId, d.DeletedAtUtc });
            entity.HasQueryFilter(d => d.DeletedAtUtc == null);
            entity.HasOne(d => d.Workspace)
                .WithMany(w => w.Drawings)
                .HasForeignKey(d => d.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DrawingRevisionEntity>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.Property(r => r.BlobSha256).HasMaxLength(64).IsRequired();
            entity.Property(r => r.Comment).HasMaxLength(500);
            entity.Property(r => r.CreatedByName).HasMaxLength(128).IsRequired();
            entity.HasIndex(r => new { r.DrawingId, r.Version }).IsUnique();
            entity.HasOne(r => r.Drawing)
                .WithMany(d => d.Revisions)
                .HasForeignKey(r => r.DrawingId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(r => r.Drawing.DeletedAtUtc == null);
        });

        modelBuilder.Entity<DrawingLockEntity>(entity =>
        {
            entity.HasKey(l => l.DrawingId);
            entity.Property(l => l.HolderDisplayName).HasMaxLength(128).IsRequired();
            entity.HasOne(l => l.Drawing)
                .WithOne(d => d.Lock)
                .HasForeignKey<DrawingLockEntity>(l => l.DrawingId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(l => l.Drawing.DeletedAtUtc == null);
        });

        modelBuilder.Entity<DrawingShareLinkEntity>(entity =>
        {
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Token).HasMaxLength(96).IsRequired();
            entity.Property(s => s.Label).HasMaxLength(160);
            entity.Property(s => s.PasswordHash).HasMaxLength(256);
            entity.Property(s => s.CreatedByName).HasMaxLength(128).IsRequired();
            entity.HasIndex(s => s.Token).IsUnique();
            entity.HasIndex(s => new { s.WorkspaceId, s.DrawingId });
            entity.HasOne(s => s.Drawing)
                .WithMany(d => d.ShareLinks)
                .HasForeignKey(s => s.DrawingId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(s => s.Drawing.DeletedAtUtc == null);
        });

        modelBuilder.Entity<WorkspaceApiKeyEntity>(entity =>
        {
            entity.HasKey(k => k.Id);
            entity.Property(k => k.Name).HasMaxLength(128).IsRequired();
            entity.Property(k => k.KeyPrefix).HasMaxLength(24).IsRequired();
            entity.Property(k => k.KeyHash).HasMaxLength(64).IsRequired();
            entity.Property(k => k.CreatedByName).HasMaxLength(128).IsRequired();
            entity.HasIndex(k => k.KeyHash).IsUnique();
            entity.HasIndex(k => k.WorkspaceId);
            entity.HasOne(k => k.Workspace)
                .WithMany(w => w.ApiKeys)
                .HasForeignKey(k => k.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DrawingCommentEntity>(entity =>
        {
            entity.HasKey(c => c.Id);
            entity.Property(c => c.AuthorName).HasMaxLength(128).IsRequired();
            entity.Property(c => c.Body).HasMaxLength(2000).IsRequired();
            entity.Property(c => c.ResolvedByName).HasMaxLength(128);
            entity.HasIndex(c => new { c.DrawingId, c.CreatedAtUtc });
            entity.HasOne(c => c.Drawing)
                .WithMany(d => d.Comments)
                .HasForeignKey(c => c.DrawingId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(c => c.Drawing.DeletedAtUtc == null);
        });

        modelBuilder.Entity<AuditLogEntity>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.ActorEmail).HasMaxLength(256).IsRequired();
            entity.Property(a => a.Action).HasMaxLength(64).IsRequired();
            entity.Property(a => a.ResourceType).HasMaxLength(64).IsRequired();
            entity.Property(a => a.ResourceId).HasMaxLength(128);
            entity.Property(a => a.Summary).HasMaxLength(512).IsRequired();
            entity.Property(a => a.IpAddress).HasMaxLength(64);
            entity.HasIndex(a => new { a.WorkspaceId, a.CreatedAtUtc });
            entity.HasIndex(a => a.Action);
        });

        modelBuilder.Entity<PasswordResetTokenEntity>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(t => t.TokenHash).IsUnique();
            entity.HasIndex(t => t.UserId);
            entity.HasOne(t => t.User)
                .WithMany()
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceAiConfigEntity>(entity =>
        {
            entity.HasKey(c => c.WorkspaceId);
            entity.Property(c => c.Provider).HasMaxLength(64).IsRequired();
            entity.Property(c => c.Endpoint).HasMaxLength(512).IsRequired();
            entity.Property(c => c.Model).HasMaxLength(160).IsRequired();
            entity.Property(c => c.ApiKey).HasMaxLength(512);
            entity.HasOne(c => c.Workspace)
                .WithOne()
                .HasForeignKey<WorkspaceAiConfigEntity>(c => c.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AiUsageLogEntity>(entity =>
        {
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Provider).HasMaxLength(64).IsRequired();
            entity.Property(u => u.Model).HasMaxLength(160).IsRequired();
            entity.Property(u => u.Operation).HasMaxLength(48).IsRequired();
            entity.HasIndex(u => new { u.WorkspaceId, u.CreatedAtUtc });
        });

        modelBuilder.Entity<BillingEventEntity>(entity =>
        {
            entity.HasKey(b => b.Id);
            entity.Property(b => b.ExternalEventId).HasMaxLength(128).IsRequired();
            entity.Property(b => b.EventType).HasMaxLength(64).IsRequired();
            entity.Property(b => b.Currency).HasMaxLength(16).IsRequired();
            entity.Property(b => b.Status).HasMaxLength(32).IsRequired();
            entity.Property(b => b.Summary).HasMaxLength(512).IsRequired();
            entity.HasIndex(b => new { b.WorkspaceId, b.CreatedAtUtc });
        });
    }
}
