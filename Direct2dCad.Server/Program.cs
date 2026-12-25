using System.Threading.RateLimiting;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Server.AI;
using Direct2dCad.Server.Configuration;
using Direct2dCad.Server.Data;
using Direct2dCad.Server.Endpoints;
using Direct2dCad.Server.Realtime;
using Direct2dCad.Server.Security;
using Direct2dCad.Server.Services;
using Direct2dCad.Server.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<CloudServerOptions>(builder.Configuration.GetSection(CloudServerOptions.SectionName));
var initialOptions = builder.Configuration.GetSection(CloudServerOptions.SectionName).Get<CloudServerOptions>() ?? new CloudServerOptions();

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Limits.MaxRequestBodySize = Math.Max(1024 * 1024, initialOptions.MaxUploadBytes);
});

builder.Services.AddDbContext<CadCloudDbContext>((sp, dbOptions) =>
{
    var opts = sp.GetRequiredService<IOptions<CloudServerOptions>>().Value;
    var env = sp.GetRequiredService<IHostEnvironment>();
    if (string.Equals(opts.DatabaseProvider, "PostgreSQL", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(opts.DatabaseProvider, "Postgres", StringComparison.OrdinalIgnoreCase))
    {
        dbOptions.UseNpgsql(opts.ConnectionString);
    }
    else
    {
        var conn = ResolveSqliteConnectionString(opts.ConnectionString, env.ContentRootPath);
        dbOptions.UseSqlite(conn);
    }
});

builder.Services.AddSingleton<ICadBlobStore>(sp =>
{
    var opts = sp.GetRequiredService<IOptions<CloudServerOptions>>();
    if (string.Equals(opts.Value.BlobStorageProvider, "S3", StringComparison.OrdinalIgnoreCase))
        return new S3CompatibleBlobStore(opts);
    return new LocalFileBlobStore(opts, sp.GetRequiredService<IHostEnvironment>());
});
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<ServerCadRenderService>();
builder.Services.AddSingleton<ServerCadSceneService>();
builder.Services.AddSingleton<CloudEmailSender>();
builder.Services.AddSingleton<CadAiCopilotService>();
builder.Services.AddSingleton<DrawingPresenceTracker>();

const string compositeAuthScheme = "JwtOrApiKey";
builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = compositeAuthScheme;
        options.DefaultChallengeScheme = compositeAuthScheme;
    })
    .AddPolicyScheme(compositeAuthScheme, "JWT Bearer or Workspace API Key", policy =>
    {
        policy.ForwardDefaultSelector = context =>
            context.Request.Headers.ContainsKey(ApiKeyAuthDefaults.HeaderName)
                ? ApiKeyAuthDefaults.Scheme
                : JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer()
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthDefaults.Scheme, _ => { });

builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<JwtTokenService>((jwtOptions, tokenService) =>
    {
        jwtOptions.TokenValidationParameters = tokenService.CreateValidationParameters();
        jwtOptions.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments(CloudHubEvents.HubPath))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddSignalR();

builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.OnRejected = async (context, ct) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        }
        else
        {
            context.HttpContext.Response.Headers.RetryAfter = "60";
        }
        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        await context.HttpContext.Response.WriteAsJsonAsync(
            new CloudApiErrorDto("rate_limited", "Too many requests. Please retry shortly."),
            ct);
    };

    limiter.AddPolicy("auth", httpContext =>
    {
        var opts = httpContext.RequestServices.GetRequiredService<IOptions<CloudServerOptions>>().Value;
        return CreateRateLimitPartition(httpContext, "auth", opts.EnableRateLimiting, opts.AuthRequestsPerMinute);
    });

    limiter.AddPolicy("api", httpContext =>
    {
        var opts = httpContext.RequestServices.GetRequiredService<IOptions<CloudServerOptions>>().Value;
        return CreateRateLimitPartition(httpContext, "api", opts.EnableRateLimiting, opts.ApiRequestsPerMinute);
    });

    limiter.AddPolicy("export", httpContext =>
    {
        var opts = httpContext.RequestServices.GetRequiredService<IOptions<CloudServerOptions>>().Value;
        return CreateRateLimitPartition(httpContext, "export", opts.EnableRateLimiting, opts.ExportRequestsPerMinute);
    });
});

builder.Services.AddCors(cors =>
{
    cors.AddDefaultPolicy(policy =>
    {
        if (initialOptions.CorsAllowedOrigins.Length > 0)
        {
            policy.WithOrigins(initialOptions.CorsAllowedOrigins)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
        else
        {
            policy.SetIsOriginAllowed(_ => true)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
    });
});

var app = builder.Build();
var resolvedOptions = app.Services.GetRequiredService<IOptions<CloudServerOptions>>().Value;

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<CadCloudDbContext>();
    var blobStore = scope.ServiceProvider.GetRequiredService<ICadBlobStore>();
    var initLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Direct2dCad.Server.Startup");
    await CloudDatabaseInitializer.InitializeAsync(db, blobStore, resolvedOptions, initLogger);
}

if (resolvedOptions.EnableSecurityHeaders)
{
    app.Use(async (context, next) =>
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            var isEmbeddableShare = resolvedOptions.AllowPublicShareEmbedding &&
                                    context.Request.Path.StartsWithSegments("/s", StringComparison.OrdinalIgnoreCase);

            headers.TryAdd("X-Content-Type-Options", "nosniff");
            if (!isEmbeddableShare)
                headers.TryAdd("X-Frame-Options", "SAMEORIGIN");
            headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
            headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");
            var frameAncestors = isEmbeddableShare ? "*" : "'self'";
            headers.TryAdd(
                "Content-Security-Policy",
                $"default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self' ws: wss:; frame-ancestors {frameAncestors}");
            return Task.CompletedTask;
        });
        await next();
    });
}

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapCloudApiEndpoints();
app.MapSaasEndpoints();
app.MapSaasAdvancedEndpoints();
app.MapHub<CollaborationHub>(CloudHubEvents.HubPath);

ConfigureStaticWebClient(app);

app.Run();

static RateLimitPartition<string> CreateRateLimitPartition(
    HttpContext context,
    string bucket,
    bool enabled,
    int permitLimit)
{
    if (!enabled || permitLimit <= 0)
        return RateLimitPartition.GetNoLimiter("disabled");

    var identity = context.User.Identity?.IsAuthenticated == true
        ? context.User.GetUserId().ToString("N")
        : context.Connection.RemoteIpAddress?.ToString() ?? "local";
    var key = $"{bucket}:{identity}";
    return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = permitLimit,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true
    });
}

static string ResolveSqliteConnectionString(string connectionString, string contentRoot)
{
    var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString);
    if (!string.IsNullOrWhiteSpace(builder.DataSource) &&
        !string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
        !Path.IsPathRooted(builder.DataSource))
    {
        builder.DataSource = Path.GetFullPath(Path.Combine(contentRoot, builder.DataSource));
    }
    if (!string.IsNullOrWhiteSpace(builder.DataSource) &&
        !string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
    {
        var dir = Path.GetDirectoryName(builder.DataSource);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }
    return builder.ToString();
}

static void ConfigureStaticWebClient(WebApplication app)
{
    var opts = app.Services.GetRequiredService<IOptions<CloudServerOptions>>().Value;
    var env = app.Environment;

    var staticRoot = ResolveStaticWebRoot(opts.StaticWebRoot, env.ContentRootPath);
    if (staticRoot is null)
        return;

    var contentTypes = new FileExtensionContentTypeProvider();
    contentTypes.Mappings[".wasm"] = "application/wasm";
    contentTypes.Mappings[".dat"] = "application/octet-stream";
    contentTypes.Mappings[".pdb"] = "application/octet-stream";
    contentTypes.Mappings[".blat"] = "application/octet-stream";
    contentTypes.Mappings[".mjs"] = "text/javascript";
    contentTypes.Mappings[".d2cad"] = "application/octet-stream";
    contentTypes.Mappings[".otf"] = "font/otf";
    contentTypes.Mappings[".ttf"] = "font/ttf";
    contentTypes.Mappings[".woff2"] = "font/woff2";

    var fileProvider = new PhysicalFileProvider(staticRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });

    // Serve pre-compressed Brotli (.br) and Gzip (.gz) static assets with zero runtime CPU
    // compression cost while preserving the original asset MIME type.
    const string originalContentTypeKey = "CadStaticOriginalContentType";
    const string contentEncodingKey = "CadStaticContentEncoding";
    const string originalPathKey = "CadStaticOriginalPath";

    app.Use(async (context, next) =>
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            var reqPath = context.Request.Path.Value;
            if (!string.IsNullOrEmpty(reqPath) &&
                !reqPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
                !reqPath.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase) &&
                !reqPath.EndsWith(".br", StringComparison.OrdinalIgnoreCase) &&
                !reqPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                var acceptEncoding = context.Request.Headers.AcceptEncoding.ToString();
                string? chosenExt = null;
                string? chosenEncoding = null;

                if (acceptEncoding.Contains("br", StringComparison.OrdinalIgnoreCase) &&
                    fileProvider.GetFileInfo(reqPath + ".br").Exists)
                {
                    chosenExt = ".br";
                    chosenEncoding = "br";
                }
                else if (acceptEncoding.Contains("gzip", StringComparison.OrdinalIgnoreCase) &&
                         fileProvider.GetFileInfo(reqPath + ".gz").Exists)
                {
                    chosenExt = ".gz";
                    chosenEncoding = "gzip";
                }

                if (chosenExt is not null && chosenEncoding is not null)
                {
                    context.Items[originalPathKey] = reqPath;
                    context.Items[contentEncodingKey] = chosenEncoding;
                    if (contentTypes.TryGetContentType(reqPath, out var originalMime))
                        context.Items[originalContentTypeKey] = originalMime;
                    context.Request.Path = reqPath + chosenExt;
                }
            }
        }
        await next();
    });

    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = fileProvider,
        ContentTypeProvider = contentTypes,
        ServeUnknownFileTypes = true,
        OnPrepareResponse = ctx =>
        {
            var http = ctx.Context;
            if (http.Items.TryGetValue(contentEncodingKey, out var encObj) && encObj is string enc)
            {
                http.Response.Headers.ContentEncoding = enc;
                http.Response.Headers.Append("Vary", "Accept-Encoding");
                if (http.Items.TryGetValue(originalContentTypeKey, out var mimeObj) && mimeObj is string mime)
                    http.Response.ContentType = mime;
            }

            var effectivePath = http.Items.TryGetValue(originalPathKey, out var origObj) && origObj is string orig
                ? orig
                : http.Request.Path.Value ?? string.Empty;

            if (effectivePath.StartsWith("/_framework/", StringComparison.OrdinalIgnoreCase) ||
                effectivePath.StartsWith("/fonts/", StringComparison.OrdinalIgnoreCase) ||
                effectivePath.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
            {
                http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
            else if (effectivePath.EndsWith("index.html", StringComparison.OrdinalIgnoreCase) ||
                     effectivePath.EndsWith("main.js", StringComparison.OrdinalIgnoreCase) ||
                     effectivePath.EndsWith("cad-interop.js", StringComparison.OrdinalIgnoreCase))
            {
                http.Response.Headers.CacheControl = "no-cache";
            }
        }
    });

    app.MapFallback(async context =>
    {
        if (context.Request.Path.StartsWithSegments("/api") ||
            context.Request.Path.StartsWithSegments("/hubs") ||
            context.Request.Path.StartsWithSegments("/healthz") ||
            context.Request.Path.StartsWithSegments("/readyz"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var indexPath = Path.Combine(staticRoot, "index.html");
        if (!File.Exists(indexPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(indexPath);
    });
}

static string? ResolveStaticWebRoot(string? configured, string contentRoot)
{
    if (!string.IsNullOrWhiteSpace(configured))
    {
        var path = Path.IsPathRooted(configured)
            ? configured
            : Path.GetFullPath(Path.Combine(contentRoot, configured));
        if (Directory.Exists(path) && File.Exists(Path.Combine(path, "index.html")))
            return path;
    }

    var localWwwroot = Path.Combine(contentRoot, "wwwroot");
    if (Directory.Exists(localWwwroot) && File.Exists(Path.Combine(localWwwroot, "index.html")))
        return localWwwroot;

    var siblingWebDist = Path.GetFullPath(Path.Combine(contentRoot, "..", "web", "dist"));
    if (Directory.Exists(siblingWebDist) && File.Exists(Path.Combine(siblingWebDist, "index.html")))
        return siblingWebDist;

    return null;
}

public partial class Program;
