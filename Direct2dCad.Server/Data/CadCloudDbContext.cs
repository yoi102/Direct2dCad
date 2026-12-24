using Microsoft.EntityFrameworkCore;

namespace Direct2dCad.Server.Data;

public sealed class CadCloudDbContext(DbContextOptions<CadCloudDbContext> options) : DbContext(options)
{
    public DbSet<CloudUserEntity> Users => Set<CloudUserEntity>();
    public DbSet<CloudWorkspaceEntity> Workspaces => Set<CloudWorkspaceEntity>();
    public DbSet<WorkspaceMemberEntity> WorkspaceMembers => Set<WorkspaceMemberEntity>();
    public DbSet<CloudDrawingEntity> Drawings => Set<CloudDrawingEntity>();
    public DbSet<DrawingRevisionEntity> DrawingRevisions => Set<DrawingRevisionEntity>();
    public DbSet<DrawingLockEntity> DrawingLocks => Set<DrawingLockEntity>();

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

        modelBuilder.Entity<CloudDrawingEntity>(entity =>
        {
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Name).HasMaxLength(200).IsRequired();
            entity.Property(d => d.Description).HasMaxLength(1000);
            entity.Property(d => d.CurrentBlobSha256).HasMaxLength(64).IsRequired();
            entity.Property(d => d.UpdatedByName).HasMaxLength(128).IsRequired();
            entity.HasIndex(d => new { d.WorkspaceId, d.UpdatedAtUtc });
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
        });

        modelBuilder.Entity<DrawingLockEntity>(entity =>
        {
            entity.HasKey(l => l.DrawingId);
            entity.Property(l => l.HolderDisplayName).HasMaxLength(128).IsRequired();
            entity.HasOne(l => l.Drawing)
                .WithOne(d => d.Lock)
                .HasForeignKey<DrawingLockEntity>(l => l.DrawingId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
