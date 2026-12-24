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

    /// <summary>
    /// Optional path to the published <c>Direct2dCad.Browser</c> <c>wwwroot</c> folder. When present,
    /// the server hosts the WebAssembly CAD frontend and the Cloud API from a single origin.
    /// </summary>
    public string? StaticWebRoot { get; set; }

    public string JwtIssuer { get; set; } = "Direct2dCad.Server";
    public string JwtAudience { get; set; } = "Direct2dCad.Clients";

    /// <summary>
    /// Symmetric signing key (at least 32 bytes / base64 or UTF-8). If omitted, a cryptographically random
    /// 256-bit key is generated and persisted beside the data directory on first startup.
    /// </summary>
    public string? JwtSigningKey { get; set; }

    public int JwtExpirationMinutes { get; set; } = 720;
    public int DefaultLockTtlSeconds { get; set; } = 300;
    public int MaxLockTtlSeconds { get; set; } = 3600;
    public long MaxUploadBytes { get; set; } = 100L * 1024 * 1024;
    public bool AllowSelfRegistration { get; set; } = true;
    public string[] CorsAllowedOrigins { get; set; } = [];
}
