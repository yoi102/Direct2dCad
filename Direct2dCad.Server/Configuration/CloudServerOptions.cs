using Direct2dCad.Cloud.Contracts;

namespace Direct2dCad.Server.Configuration;

public sealed class CloudServerOptions
{
    public const string SectionName = "CadCloud";

    /// <summary>Database provider: <c>Sqlite</c> (default zero-config) or <c>PostgreSQL</c>.</summary>
    public string DatabaseProvider { get; set; } = "Sqlite";

    /// <summary>Connection string for the selected database provider.</summary>
    public string ConnectionString { get; set; } = "Data Source=data/direct2dcad-cloud.db";

    /// <summary>Root directory for content-addressed drawing blobs and cached thumbnails.</summary>
    public string BlobStorageRoot { get; set; } = "data/blobs";

    /// <summary>Blob storage backend: <c>Local</c> (default filesystem) or <c>S3</c> (AWS S3 / MinIO / Cloudflare R2).</summary>
    public string BlobStorageProvider { get; set; } = "Local";
    public string? S3Endpoint { get; set; }
    public string S3Bucket { get; set; } = "direct2dcad-blobs";
    public string S3Region { get; set; } = "us-east-1";
    public string? S3AccessKey { get; set; }
    public string? S3SecretKey { get; set; }
    public bool S3ForcePathStyle { get; set; } = true;
    public string S3KeyPrefix { get; set; } = "direct2dcad";

    /// <summary>Allows external sites to embed public share pages (<c>/s/{token}?embed=1</c>) in iframes.</summary>
    public bool AllowPublicShareEmbedding { get; set; } = true;

    /// <summary>
    /// Optional path to a custom static web root folder. When omitted, the built-in native SaaS web
    /// portal in <c>Direct2dCad.Server/wwwroot</c> is served automatically from the same origin.
    /// </summary>
    public string? StaticWebRoot { get; set; }

    public string JwtIssuer { get; set; } = "Direct2dCad.Server";
    public string JwtAudience { get; set; } = "Direct2dCad.Clients";

    /// <summary>
    /// Symmetric signing key (at least 32 bytes / base64 or UTF-8). If omitted, a cryptographically random
    /// 256-bit key is generated and persisted beside the data directory on first startup.
    /// </summary>
    public string? JwtSigningKey { get; set; }

    public int JwtExpirationMinutes { get; set; } = 60;
    public int RefreshTokenExpirationDays { get; set; } = 30;
    public int DefaultLockTtlSeconds { get; set; } = 300;
    public int MaxLockTtlSeconds { get; set; } = 3600;
    public long MaxUploadBytes { get; set; } = 100L * 1024 * 1024;
    public bool AllowSelfRegistration { get; set; } = true;
    public string[] CorsAllowedOrigins { get; set; } = [];

    /// <summary>
    /// When enabled (e.g. local single-node quick-start), seeds a default demo user and sample CAD drawing
    /// if the email does not already exist, and exposes the demo login hint on the sign-in screen.
    /// Keep <c>false</c> in commercial production deployments.
    /// </summary>
    public bool SeedDemoAccount { get; set; }
    public string DemoAccountEmail { get; set; } = "demo@direct2dcad.local";
    public string DemoAccountPassword { get; set; } = "demo1234";
    public string DemoAccountDisplayName { get; set; } = "Demo Engineer";

    /// <summary>Enables ASP.NET Core fixed-window API rate limiting for auth, API, and export endpoints.</summary>
    public bool EnableRateLimiting { get; set; } = true;
    public int AuthRequestsPerMinute { get; set; } = 40;
    public int ApiRequestsPerMinute { get; set; } = 600;
    public int ExportRequestsPerMinute { get; set; } = 60;

    /// <summary>Enables strict HTTP security headers (CSP, X-Content-Type-Options, X-Frame-Options, Referrer-Policy).</summary>
    public bool EnableSecurityHeaders { get; set; } = true;

    /// <summary>Default Free plan quota overrides (mostly useful for custom deployments and automated tests).</summary>
    public int FreeMaxDrawings { get; set; } = 25;
    public long FreeMaxStorageBytes { get; set; } = 100L * 1024 * 1024;
    public int FreeMaxMembers { get; set; } = 3;
    public int FreeMaxShareLinks { get; set; } = 5;

    /// <summary>Optional SMTP settings for transactional password reset &amp; team invitation emails.</summary>
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 587;
    public string? SmtpUsername { get; set; }
    public string? SmtpPassword { get; set; }
    public string SmtpFromAddress { get; set; } = "no-reply@direct2dcad.local";
    public bool SmtpUseSsl { get; set; } = true;
    public int RecycleBinRetentionDays { get; set; } = 30;

    /// <summary>Optional Stripe-compatible billing webhook secret; when empty, local simulated checkout is enabled.</summary>
    public string? StripeWebhookSecret { get; set; }

    /// <summary>Server-managed AI defaults &amp; per-plan daily AI request quotas (workspaces may override via BYOK).</summary>
    public string DefaultAiProvider { get; set; } = "builtin";
    public string? DefaultAiEndpoint { get; set; }
    public string? DefaultAiModel { get; set; }
    public string? DefaultAiApiKey { get; set; }
    public int FreeDailyAiLimit { get; set; } = 30;
    public int ProDailyAiLimit { get; set; } = 300;
    public int TeamDailyAiLimit { get; set; } = 2_000;
    public int EnterpriseDailyAiLimit { get; set; } = 50_000;

    public int GetDailyAiLimitForPlan(WorkspacePlanTier tier) => tier switch
    {
        WorkspacePlanTier.Free => Math.Max(1, FreeDailyAiLimit),
        WorkspacePlanTier.Pro => Math.Max(1, ProDailyAiLimit),
        WorkspacePlanTier.Team => Math.Max(1, TeamDailyAiLimit),
        WorkspacePlanTier.Enterprise => Math.Max(1, EnterpriseDailyAiLimit),
        _ => 30
    };

    public WorkspaceQuotaLimits GetQuotaForPlan(WorkspacePlanTier tier) => tier switch
    {
        WorkspacePlanTier.Free => new WorkspaceQuotaLimits(
            Math.Max(1, FreeMaxDrawings),
            Math.Max(1024, FreeMaxStorageBytes),
            Math.Max(1, FreeMaxMembers),
            Math.Max(1, FreeMaxShareLinks)),
        WorkspacePlanTier.Pro => new WorkspaceQuotaLimits(500, 2L * 1024 * 1024 * 1024, 10, 50),
        WorkspacePlanTier.Team => new WorkspaceQuotaLimits(5_000, 20L * 1024 * 1024 * 1024, 50, 500),
        WorkspacePlanTier.Enterprise => new WorkspaceQuotaLimits(100_000, 500L * 1024 * 1024 * 1024, 1_000, 10_000),
        _ => new WorkspaceQuotaLimits(25, 100L * 1024 * 1024, 3, 5)
    };
}

public readonly record struct WorkspaceQuotaLimits(
    int MaxDrawings,
    long MaxStorageBytes,
    int MaxMembers,
    int MaxShareLinks);
