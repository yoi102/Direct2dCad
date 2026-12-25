using System.Data;
using System.Text.RegularExpressions;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.Server.Configuration;
using Direct2dCad.Server.Security;
using Direct2dCad.Server.Services;
using Direct2dCad.Server.Storage;
using Microsoft.EntityFrameworkCore;

namespace Direct2dCad.Server.Data;

/// <summary>
/// Safely initializes and idempotently upgrades existing SQLite / PostgreSQL databases created by
/// earlier versions of <c>Direct2dCad.Server</c> (without losing user accounts or drawings), and
/// optionally seeds a local quick-start demo account with a sample CAD drawing.
/// </summary>
public static partial class CloudDatabaseInitializer
{
    public static async Task InitializeAsync(
        CadCloudDbContext db,
        ICadBlobStore blobStore,
        CloudServerOptions options,
        ILogger logger,
        CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);
        await UpgradeLegacySchemaIfNeededAsync(db, options, logger, ct);
        await SeedDemoAccountIfEnabledAsync(db, blobStore, options, logger, ct);
    }

    private static async Task UpgradeLegacySchemaIfNeededAsync(
        CadCloudDbContext db,
        CloudServerOptions options,
        ILogger logger,
        CancellationToken ct)
    {
        var isSqlite = db.Database.IsSqlite();
        var isNpgsql = db.Database.IsNpgsql();
        if (!isSqlite && !isNpgsql)
            return;

        // 1. Add any newly introduced columns on pre-existing tables (e.g., Phase 0 Workspaces missing PlanTier/Quotas).
        var existingWorkspaceCols = await GetTableColumnsAsync(db, "Workspaces", isSqlite, ct);
        if (existingWorkspaceCols.Count > 0)
        {
            var free = options.GetQuotaForPlan(WorkspacePlanTier.Free);
            var requiredWorkspaceCols = new (string Name, string SqliteType, string PgType)[]
            {
                ("PlanTier", "INTEGER NOT NULL DEFAULT 0", "integer NOT NULL DEFAULT 0"),
                ("MaxDrawings", $"INTEGER NOT NULL DEFAULT {free.MaxDrawings}", $"integer NOT NULL DEFAULT {free.MaxDrawings}"),
                ("MaxStorageBytes", $"INTEGER NOT NULL DEFAULT {free.MaxStorageBytes}", $"bigint NOT NULL DEFAULT {free.MaxStorageBytes}"),
                ("MaxMembers", $"INTEGER NOT NULL DEFAULT {free.MaxMembers}", $"integer NOT NULL DEFAULT {free.MaxMembers}"),
                ("MaxShareLinks", $"INTEGER NOT NULL DEFAULT {free.MaxShareLinks}", $"integer NOT NULL DEFAULT {free.MaxShareLinks}")
            };

            foreach (var (colName, sqliteType, pgType) in requiredWorkspaceCols)
            {
                if (existingWorkspaceCols.Contains(colName))
                    continue;
                var colDef = isSqlite ? sqliteType : pgType;
                var alterSql = $"ALTER TABLE \"Workspaces\" ADD COLUMN \"{colName}\" {colDef};";
                logger.LogInformation("Upgrading legacy Workspaces table: adding column {Column}.", colName);
                await db.Database.ExecuteSqlRawAsync(alterSql, ct);
            }
        }

        // 1b. Add soft-delete Recycle Bin columns on pre-existing Drawings tables.
        var existingDrawingCols = await GetTableColumnsAsync(db, "Drawings", isSqlite, ct);
        if (existingDrawingCols.Count > 0)
        {
            var requiredDrawingCols = new (string Name, string SqliteType, string PgType)[]
            {
                ("DeletedAtUtc", "TEXT NULL", "timestamp with time zone NULL"),
                ("DeletedByName", "TEXT NULL", "character varying(128) NULL")
            };
            foreach (var (colName, sqliteType, pgType) in requiredDrawingCols)
            {
                if (existingDrawingCols.Contains(colName))
                    continue;
                var colDef = isSqlite ? sqliteType : pgType;
                var alterSql = $"ALTER TABLE \"Drawings\" ADD COLUMN \"{colName}\" {colDef};";
                logger.LogInformation("Upgrading legacy Drawings table: adding column {Column}.", colName);
                await db.Database.ExecuteSqlRawAsync(alterSql, ct);
            }
        }

        // 2. Idempotently create any tables or indexes added after initial EnsureCreated().
        var createScript = db.Database.GenerateCreateScript();
        foreach (var rawStatement in createScript.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var stmt = rawStatement.Trim();
            if (string.IsNullOrWhiteSpace(stmt))
                continue;

            var idempotent = MakeCreateIdempotent(stmt);
            if (idempotent is null)
                continue;

            await db.Database.ExecuteSqlRawAsync(idempotent, ct);
        }
    }

    private static string? MakeCreateIdempotent(string statement)
    {
        if (statement.StartsWith("CREATE TABLE ", StringComparison.OrdinalIgnoreCase))
        {
            return CreateTableRegex().Replace(statement, "CREATE TABLE IF NOT EXISTS ", 1);
        }
        if (statement.StartsWith("CREATE UNIQUE INDEX ", StringComparison.OrdinalIgnoreCase))
        {
            return CreateUniqueIndexRegex().Replace(statement, "CREATE UNIQUE INDEX IF NOT EXISTS ", 1);
        }
        if (statement.StartsWith("CREATE INDEX ", StringComparison.OrdinalIgnoreCase))
        {
            return CreateIndexRegex().Replace(statement, "CREATE INDEX IF NOT EXISTS ", 1);
        }
        return null;
    }

    private static async Task<HashSet<string>> GetTableColumnsAsync(
        CadCloudDbContext db,
        string tableName,
        bool isSqlite,
        CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose)
            await conn.OpenAsync(ct);

        try
        {
            using var cmd = conn.CreateCommand();
            if (isSqlite)
            {
                cmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (!reader.IsDBNull(1))
                        result.Add(reader.GetString(1));
                }
            }
            else
            {
                cmd.CommandText = "SELECT column_name FROM information_schema.columns WHERE lower(table_name) = lower(@t);";
                var p = cmd.CreateParameter();
                p.ParameterName = "@t";
                p.Value = tableName;
                cmd.Parameters.Add(p);
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (!reader.IsDBNull(0))
                        result.Add(reader.GetString(0));
                }
            }
        }
        finally
        {
            if (shouldClose)
                await conn.CloseAsync();
        }

        return result;
    }

    private static async Task SeedDemoAccountIfEnabledAsync(
        CadCloudDbContext db,
        ICadBlobStore blobStore,
        CloudServerOptions options,
        ILogger logger,
        CancellationToken ct)
    {
        if (!options.SeedDemoAccount)
            return;

        var email = (options.DemoAccountEmail ?? string.Empty).Trim();
        var password = options.DemoAccountPassword ?? string.Empty;
        var displayName = string.IsNullOrWhiteSpace(options.DemoAccountDisplayName)
            ? "Demo Engineer"
            : options.DemoAccountDisplayName.Trim();

        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || password.Length < 6)
            return;

        var normalized = email.ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == normalized, ct))
            return;

        var now = DateTimeOffset.UtcNow;
        var user = new CloudUserEntity
        {
            Email = email,
            NormalizedEmail = normalized,
            DisplayName = displayName,
            PasswordHash = PasswordHasher.Hash(password),
            CreatedAtUtc = now
        };
        var workspace = new CloudWorkspaceEntity
        {
            Name = "Demo CAD Workspace",
            Slug = "demo-cad-workspace-" + Guid.NewGuid().ToString("N")[..6],
            CreatedByUserId = user.Id,
            CreatedAtUtc = now
        };
        WorkspaceGovernance.ApplyPlanQuotas(workspace, WorkspacePlanTier.Free, options);

        var membership = new WorkspaceMemberEntity
        {
            WorkspaceId = workspace.Id,
            UserId = user.Id,
            Role = WorkspaceRole.Owner,
            JoinedAtUtc = now
        };

        var (sampleBytes, entityCount) = await CreateDemoSampleDrawingAsync(ct);
        var sha = await blobStore.PutBlobAsync(sampleBytes, ct);
        var drawing = new CloudDrawingEntity
        {
            WorkspaceId = workspace.Id,
            Name = "Sample-Flange-DN50",
            Description = "Preloaded engineering demo flange with centerlines and bolt pattern",
            CurrentVersion = 1,
            CurrentBlobSha256 = sha,
            SizeBytes = sampleBytes.LongLength,
            EntityCount = entityCount,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            UpdatedByUserId = user.Id,
            UpdatedByName = displayName
        };
        var rev = new DrawingRevisionEntity
        {
            DrawingId = drawing.Id,
            Version = 1,
            BlobSha256 = sha,
            SizeBytes = sampleBytes.LongLength,
            EntityCount = entityCount,
            Comment = "Initial sample CAD drawing",
            CreatedAtUtc = now,
            CreatedByUserId = user.Id,
            CreatedByName = displayName
        };

        db.Users.Add(user);
        db.Workspaces.Add(workspace);
        db.WorkspaceMembers.Add(membership);
        db.Drawings.Add(drawing);
        db.DrawingRevisions.Add(rev);
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Seeded default local demo account {Email} with sample drawing '{DrawingName}'.", email, drawing.Name);
    }

    private static async Task<(byte[] Bytes, int EntityCount)> CreateDemoSampleDrawingAsync(CancellationToken ct)
    {
        var doc = CadDocument.Create("Sample-Flange-DN50");
        var centerLt = doc.CreateLineType("Center", [12.0, 3.0, 2.5, 3.0], "Center line");
        var dashedLt = doc.CreateLineType("Dashed", [8.0, 4.0], "Dashed line");

        var axisLayer = doc.CreateLayer("Centerlines", CadColor.FromRgb(56, 189, 248), new CadLineWeight(0.18));
        var annotLayer = doc.CreateLayer("Annotations", CadColor.FromRgb(251, 191, 36), new CadLineWeight(0.18));
        var centerStyle = doc.CreateGraphicStyle("CenterAxisStyle", CadColor.FromRgb(56, 189, 248), new CadLineWeight(0.18), centerLt);
        var pitchStyle = doc.CreateGraphicStyle("PitchCircleStyle", CadColor.FromRgb(148, 163, 184), new CadLineWeight(0.20), dashedLt);

        // Outer flange housing & main center bore
        doc.AddRectangle(CadRectD.FromXYWH(-85, -65, 170, 130), 8, 8, LayerId.Default, null, null, "FlangePlate");
        doc.AddCircle(new CadPointD(0, 0), 48, LayerId.Default, null, null, "OuterRim");
        doc.AddCircle(new CadPointD(0, 0), 22, LayerId.Default, null, null, "CenterBore");
        doc.AddCircle(new CadPointD(0, 0), 36, axisLayer, pitchStyle, null, "BoltPitchCircle");

        // 4-bolt flange mounting pattern
        for (var i = 0; i < 4; i++)
        {
            var angle = Math.PI / 4 + i * Math.PI / 2;
            var bx = Math.Cos(angle) * 36;
            var by = Math.Sin(angle) * 36;
            doc.AddCircle(new CadPointD(bx, by), 5.5, LayerId.Default, null, null, $"BoltHole-{i + 1}");
        }

        // Cross centerlines
        doc.AddLine(new CadPointD(-100, 0), new CadPointD(100, 0), axisLayer, centerStyle, "HorizontalAxis");
        doc.AddLine(new CadPointD(0, -80), new CadPointD(0, 80), axisLayer, centerStyle, "VerticalAxis");

        // Label
        doc.AddText("DN50 FLANGE · 4x M10", new CadPointD(-72, 48), 7, 0, annotLayer, null, null, "TitleNote");

        using var ms = new MemoryStream();
        await new CadDocumentStorage().SaveAsync(doc, ms, ct);
        return (ms.ToArray(), doc.Entities.Values.Count(e => !e.IsErased));
    }

    [GeneratedRegex(@"^CREATE\s+TABLE\s+(?!IF\s+NOT\s+EXISTS\s+)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTableRegex();

    [GeneratedRegex(@"^CREATE\s+UNIQUE\s+INDEX\s+(?!IF\s+NOT\s+EXISTS\s+)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateUniqueIndexRegex();

    [GeneratedRegex(@"^CREATE\s+INDEX\s+(?!IF\s+NOT\s+EXISTS\s+)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateIndexRegex();
}
