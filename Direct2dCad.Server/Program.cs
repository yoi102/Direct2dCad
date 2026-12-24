using Direct2dCad.Cloud.Contracts;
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

builder.Services.AddSingleton<ICadBlobStore, LocalFileBlobStore>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<ServerCadRenderService>();
builder.Services.AddSingleton<DrawingPresenceTracker>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();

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

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<CadCloudDbContext>();
    db.Database.EnsureCreated();
}

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

app.MapCloudApiEndpoints();
app.MapHub<CollaborationHub>(CloudHubEvents.HubPath);

ConfigureStaticWebClient(app);

app.Run();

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

    // Serve pre-compressed Brotli (.br) and Gzip (.gz) static assets produced by dotnet publish
    // with zero runtime CPU compression cost while preserving the original asset MIME type.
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
                effectivePath.StartsWith("/fonts/", StringComparison.OrdinalIgnoreCase))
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
            context.Request.Path.StartsWithSegments("/hubs"))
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

    return null;
}

public partial class Program;
