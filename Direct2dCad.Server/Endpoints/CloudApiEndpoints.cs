using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Server.Configuration;
using Direct2dCad.Server.Data;
using Direct2dCad.Server.Realtime;
using Direct2dCad.Server.Security;
using Direct2dCad.Server.Services;
using Direct2dCad.Server.Storage;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Direct2dCad.Server.Endpoints;

public static class CloudApiEndpoints
{
    private static readonly Regex NonSlugChars = new(@"[^a-z0-9]+", RegexOptions.Compiled);

    public static WebApplication MapCloudApiEndpoints(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok", utc = DateTimeOffset.UtcNow }))
            .AllowAnonymous();

        var api = app.MapGroup("/api/v1");

        api.MapGet("/capabilities", (IOptions<CloudServerOptions> opts) =>
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.2.2";
            return Results.Ok(new ServerCapabilitiesDto(
                "Direct2dCad.Server",
                version,
                opts.Value.DatabaseProvider,
                opts.Value.AllowSelfRegistration,
                RealtimeEnabled: true,
                ExportFormats: ["d2cad", "pdf", "svg", "dxf", "png"]));
        }).AllowAnonymous();

        MapAuthEndpoints(api.MapGroup("/auth"));
        MapWorkspaceEndpoints(api.MapGroup("/workspaces").RequireAuthorization());
        MapDrawingEndpoints(api.MapGroup("/workspaces/{workspaceId:guid}/drawings").RequireAuthorization());

        return app;
    }

    private static void MapAuthEndpoints(RouteGroupBuilder group)
    {
        group.MapPost("/register", async (
            RegisterRequest request,
            CadCloudDbContext db,
            JwtTokenService jwt,
            IOptions<CloudServerOptions> options,
            CancellationToken ct) =>
        {
            if (!options.Value.AllowSelfRegistration)
                return Error(StatusCodes.Status403Forbidden, "registration_disabled", "Self-registration is disabled on this server.");

            var email = (request.Email ?? string.Empty).Trim();
            var displayName = (request.DisplayName ?? string.Empty).Trim();
            var password = request.Password ?? string.Empty;

            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || email.Length > 256)
                return Error(StatusCodes.Status400BadRequest, "invalid_email", "A valid email address is required.");
            if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 128)
                return Error(StatusCodes.Status400BadRequest, "invalid_display_name", "Display name must be between 1 and 128 characters.");
            if (password.Length < 6)
                return Error(StatusCodes.Status400BadRequest, "weak_password", "Password must be at least 6 characters long.");

            var normalizedEmail = email.ToLowerInvariant();
            if (await db.Users.AnyAsync(u => u.NormalizedEmail == normalizedEmail, ct))
                return Error(StatusCodes.Status409Conflict, "email_exists", "An account with this email already exists.");

            var now = DateTimeOffset.UtcNow;
            var user = new CloudUserEntity
            {
                Email = email,
                NormalizedEmail = normalizedEmail,
                DisplayName = displayName,
                PasswordHash = PasswordHasher.Hash(password),
                CreatedAtUtc = now
            };
            var personalWorkspace = new CloudWorkspaceEntity
            {
                Name = $"{displayName}'s Workspace",
                Slug = GenerateSlug(displayName),
                CreatedByUserId = user.Id,
                CreatedAtUtc = now
            };
            var membership = new WorkspaceMemberEntity
            {
                WorkspaceId = personalWorkspace.Id,
                UserId = user.Id,
                Role = WorkspaceRole.Owner,
                JoinedAtUtc = now
            };

            db.Users.Add(user);
            db.Workspaces.Add(personalWorkspace);
            db.WorkspaceMembers.Add(membership);
            await db.SaveChangesAsync(ct);

            var (token, expiresAt) = jwt.IssueToken(user);
            var workspaces = new[]
            {
                new WorkspaceDto(personalWorkspace.Id, personalWorkspace.Slug, personalWorkspace.Name, WorkspaceRole.Owner, personalWorkspace.CreatedAtUtc)
            };
            return Results.Created("/api/v1/auth/me", new AuthResponse(
                token,
                expiresAt,
                new UserProfileDto(user.Id, user.Email, user.DisplayName, user.CreatedAtUtc),
                workspaces));
        }).AllowAnonymous();

        group.MapPost("/login", async (
            LoginRequest request,
            CadCloudDbContext db,
            JwtTokenService jwt,
            CancellationToken ct) =>
        {
            var normalizedEmail = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
            var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);
            if (user is null || !PasswordHasher.Verify(request.Password ?? string.Empty, user.PasswordHash))
                return Error(StatusCodes.Status401Unauthorized, "invalid_credentials", "Invalid email or password.");

            var (token, expiresAt) = jwt.IssueToken(user);
            var workspaces = await LoadUserWorkspacesAsync(db, user.Id, ct);
            return Results.Ok(new AuthResponse(
                token,
                expiresAt,
                new UserProfileDto(user.Id, user.Email, user.DisplayName, user.CreatedAtUtc),
                workspaces));
        }).AllowAnonymous();

        group.MapGet("/me", async (
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            JwtTokenService jwt,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null)
                return Error(StatusCodes.Status401Unauthorized, "user_not_found", "User account no longer exists.");

            var (token, expiresAt) = jwt.IssueToken(user);
            var workspaces = await LoadUserWorkspacesAsync(db, user.Id, ct);
            return Results.Ok(new AuthResponse(
                token,
                expiresAt,
                new UserProfileDto(user.Id, user.Email, user.DisplayName, user.CreatedAtUtc),
                workspaces));
        }).RequireAuthorization();
    }

    private static void MapWorkspaceEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("", async (ClaimsPrincipal principal, CadCloudDbContext db, CancellationToken ct) =>
        {
            var workspaces = await LoadUserWorkspacesAsync(db, principal.GetUserId(), ct);
            return Results.Ok(workspaces);
        });

        group.MapPost("", async (
            CreateWorkspaceRequest request,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var name = (request.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
                return Error(StatusCodes.Status400BadRequest, "invalid_workspace_name", "Workspace name must be between 1 and 128 characters.");

            var userId = principal.GetUserId();
            var now = DateTimeOffset.UtcNow;
            var workspace = new CloudWorkspaceEntity
            {
                Name = name,
                Slug = GenerateSlug(name),
                CreatedByUserId = userId,
                CreatedAtUtc = now
            };
            db.Workspaces.Add(workspace);
            db.WorkspaceMembers.Add(new WorkspaceMemberEntity
            {
                WorkspaceId = workspace.Id,
                UserId = userId,
                Role = WorkspaceRole.Owner,
                JoinedAtUtc = now
            });
            await db.SaveChangesAsync(ct);

            var dto = new WorkspaceDto(workspace.Id, workspace.Slug, workspace.Name, WorkspaceRole.Owner, workspace.CreatedAtUtc);
            return Results.Created($"/api/v1/workspaces/{workspace.Id:D}", dto);
        });

        group.MapGet("/{workspaceId:guid}/members", async (
            Guid workspaceId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var role = await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct);
            if (role is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var members = await db.WorkspaceMembers
                .AsNoTracking()
                .Where(m => m.WorkspaceId == workspaceId)
                .Include(m => m.User)
                .OrderByDescending(m => m.Role)
                .ThenBy(m => m.User.DisplayName)
                .Select(m => new WorkspaceMemberDto(m.UserId, m.User.Email, m.User.DisplayName, m.Role, m.JoinedAtUtc))
                .ToListAsync(ct);
            return Results.Ok(members);
        });

        group.MapPost("/{workspaceId:guid}/members", async (
            Guid workspaceId,
            AddWorkspaceMemberRequest request,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var role = await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct);
            if (role != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can manage members.");

            var normalizedEmail = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
            var targetUser = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);
            if (targetUser is null)
                return Error(StatusCodes.Status404NotFound, "user_not_found", $"No user found with email '{request.Email}'.");

            var existing = await db.WorkspaceMembers
                .FirstOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == targetUser.Id, ct);
            if (existing is null)
            {
                existing = new WorkspaceMemberEntity
                {
                    WorkspaceId = workspaceId,
                    UserId = targetUser.Id,
                    Role = request.Role,
                    JoinedAtUtc = DateTimeOffset.UtcNow
                };
                db.WorkspaceMembers.Add(existing);
            }
            else
            {
                existing.Role = request.Role;
            }
            await db.SaveChangesAsync(ct);

            return Results.Ok(new WorkspaceMemberDto(
                targetUser.Id,
                targetUser.Email,
                targetUser.DisplayName,
                existing.Role,
                existing.JoinedAtUtc));
        });
    }

    private static void MapDrawingEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("", async (
            Guid workspaceId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var now = DateTimeOffset.UtcNow;
            var drawings = await db.Drawings
                .AsNoTracking()
                .Where(d => d.WorkspaceId == workspaceId)
                .Include(d => d.Lock)
                .ToListAsync(ct);

            var sorted = drawings
                .OrderByDescending(d => d.UpdatedAtUtc)
                .Select(d => ToSummaryDto(d, now))
                .ToList();
            return Results.Ok(sorted);
        });

        group.MapPost("", async (
            Guid workspaceId,
            CreateDrawingRequest request,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadRenderService renderService,
            CancellationToken ct) =>
        {
            var role = await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to create drawings.");

            var name = (request.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
                return Error(StatusCodes.Status400BadRequest, "invalid_drawing_name", "Drawing name must be between 1 and 200 characters.");

            var (bytes, entityCount) = await renderService.CreateEmptyDrawingBytesAsync(name, ct);
            var sha256 = await blobStore.PutBlobAsync(bytes, ct);
            var now = DateTimeOffset.UtcNow;
            var userId = principal.GetUserId();
            var displayName = principal.GetDisplayName();

            var drawing = new CloudDrawingEntity
            {
                WorkspaceId = workspaceId,
                Name = name,
                Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
                CurrentVersion = 1,
                CurrentBlobSha256 = sha256,
                SizeBytes = bytes.Length,
                EntityCount = entityCount,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                UpdatedByUserId = userId,
                UpdatedByName = displayName
            };
            db.Drawings.Add(drawing);
            db.DrawingRevisions.Add(new DrawingRevisionEntity
            {
                DrawingId = drawing.Id,
                Version = 1,
                BlobSha256 = sha256,
                SizeBytes = bytes.Length,
                EntityCount = entityCount,
                Comment = "Initial drawing",
                CreatedAtUtc = now,
                CreatedByUserId = userId,
                CreatedByName = displayName
            });
            await db.SaveChangesAsync(ct);

            var dto = ToSummaryDto(drawing, now);
            return Results.Created($"/api/v1/workspaces/{workspaceId:D}/drawings/{drawing.Id:D}", dto);
        });

        group.MapPost("/import-dxf", async (
            Guid workspaceId,
            string? name,
            string? unit,
            HttpRequest httpRequest,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadRenderService renderService,
            IOptions<CloudServerOptions> options,
            CancellationToken ct) =>
        {
            var role = await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to import drawings.");

            var dxfBytes = await ReadBodyBytesAsync(httpRequest, options.Value.MaxUploadBytes, ct);
            if (dxfBytes is null)
                return Error(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Uploaded DXF exceeds the server size limit.");

            CadUnit? parsedUnit = Enum.TryParse<CadUnit>(unit, ignoreCase: true, out var u) ? u : CadUnit.Millimeter;

            byte[] d2cadBytes;
            int entityCount;
            int importedCount;
            try
            {
                (d2cadBytes, entityCount, importedCount, _) = await renderService.ImportDxfToD2cadAsync(dxfBytes, parsedUnit, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_dxf", ex.Message);
            }

            var sha256 = await blobStore.PutBlobAsync(d2cadBytes, ct);
            var now = DateTimeOffset.UtcNow;
            var userId = principal.GetUserId();
            var displayName = principal.GetDisplayName();
            var resolvedName = string.IsNullOrWhiteSpace(name) ? "Imported DXF" : name.Trim();

            var drawing = new CloudDrawingEntity
            {
                WorkspaceId = workspaceId,
                Name = resolvedName,
                CurrentVersion = 1,
                CurrentBlobSha256 = sha256,
                SizeBytes = d2cadBytes.Length,
                EntityCount = entityCount,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                UpdatedByUserId = userId,
                UpdatedByName = displayName
            };
            db.Drawings.Add(drawing);
            db.DrawingRevisions.Add(new DrawingRevisionEntity
            {
                DrawingId = drawing.Id,
                Version = 1,
                BlobSha256 = sha256,
                SizeBytes = d2cadBytes.Length,
                EntityCount = entityCount,
                Comment = $"Imported from DXF ({importedCount} entities)",
                CreatedAtUtc = now,
                CreatedByUserId = userId,
                CreatedByName = displayName
            });
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/v1/workspaces/{workspaceId:D}/drawings/{drawing.Id:D}", ToSummaryDto(drawing, now));
        });

        group.MapGet("/{drawingId:guid}", async (
            Guid workspaceId,
            Guid drawingId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var drawing = await db.Drawings
                .AsNoTracking()
                .Include(d => d.Lock)
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            return Results.Ok(ToSummaryDto(drawing, DateTimeOffset.UtcNow));
        });

        group.MapGet("/{drawingId:guid}/content", async (
            Guid workspaceId,
            Guid drawingId,
            int? version,
            HttpResponse httpResponse,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            CancellationToken ct) =>
        {
            if (await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var drawing = await db.Drawings
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            string sha256;
            int resolvedVersion;
            if (version is { } targetVersion && targetVersion != drawing.CurrentVersion)
            {
                var rev = await db.DrawingRevisions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.DrawingId == drawingId && r.Version == targetVersion, ct);
                if (rev is null)
                    return Error(StatusCodes.Status404NotFound, "revision_not_found", $"Revision v{targetVersion} does not exist.");
                sha256 = rev.BlobSha256;
                resolvedVersion = rev.Version;
            }
            else
            {
                sha256 = drawing.CurrentBlobSha256;
                resolvedVersion = drawing.CurrentVersion;
            }

            var bytes = await blobStore.TryReadBlobAsync(sha256, ct);
            if (bytes is null)
                return Error(StatusCodes.Status500InternalServerError, "blob_missing", "Stored drawing content could not be found.");

            httpResponse.Headers["X-Cad-Version"] = resolvedVersion.ToString();
            httpResponse.Headers.ETag = $"\"v{resolvedVersion}\"";
            return Results.File(bytes, "application/octet-stream", $"{SanitizeFileName(drawing.Name)}.d2cad");
        });

        group.MapPut("/{drawingId:guid}/content", async (
            Guid workspaceId,
            Guid drawingId,
            int? expectedVersion,
            string? comment,
            HttpRequest httpRequest,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadRenderService renderService,
            IHubContext<CollaborationHub> hubContext,
            IOptions<CloudServerOptions> options,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var displayName = principal.GetDisplayName();
            var role = await GetMembershipRoleAsync(db, workspaceId, userId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to save drawings.");

            var drawing = await db.Drawings
                .Include(d => d.Lock)
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var now = DateTimeOffset.UtcNow;
            var activeLock = ResolveActiveLock(drawing.Lock, now);
            if (activeLock is not null && activeLock.HolderUserId != userId)
            {
                return Error(
                    StatusCodes.Status423Locked,
                    "drawing_locked",
                    $"Drawing is currently locked by {activeLock.HolderDisplayName}.",
                    currentVersion: drawing.CurrentVersion,
                    activeLock: activeLock);
            }

            if (expectedVersion is { } expected && expected != drawing.CurrentVersion)
            {
                return Error(
                    StatusCodes.Status409Conflict,
                    "version_conflict",
                    $"Version conflict: expected v{expected}, but server has v{drawing.CurrentVersion}.",
                    currentVersion: drawing.CurrentVersion,
                    activeLock: activeLock);
            }

            var bytes = await ReadBodyBytesAsync(httpRequest, options.Value.MaxUploadBytes, ct);
            if (bytes is null)
                return Error(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Drawing payload exceeds server size limit.");

            int entityCount;
            try
            {
                (entityCount, _) = await renderService.InspectAndValidateD2cadAsync(bytes, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_d2cad", $"Invalid .d2cad payload: {ex.Message}");
            }

            var sha256 = await blobStore.PutBlobAsync(bytes, ct);
            var nextVersion = drawing.CurrentVersion + 1;

            drawing.CurrentVersion = nextVersion;
            drawing.CurrentBlobSha256 = sha256;
            drawing.SizeBytes = bytes.Length;
            drawing.EntityCount = entityCount;
            drawing.UpdatedAtUtc = now;
            drawing.UpdatedByUserId = userId;
            drawing.UpdatedByName = displayName;

            if (drawing.Lock is not null && drawing.Lock.HolderUserId == userId)
                drawing.Lock.ExpiresAtUtc = now.AddSeconds(options.Value.DefaultLockTtlSeconds);

            db.DrawingRevisions.Add(new DrawingRevisionEntity
            {
                DrawingId = drawing.Id,
                Version = nextVersion,
                BlobSha256 = sha256,
                SizeBytes = bytes.Length,
                EntityCount = entityCount,
                Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
                CreatedAtUtc = now,
                CreatedByUserId = userId,
                CreatedByName = displayName
            });

            await db.SaveChangesAsync(ct);

            await hubContext.Clients.Group(CollaborationHub.DrawingGroup(drawing.Id)).SendAsync(
                CloudHubEvents.DrawingChanged,
                new DrawingChangedEvent(workspaceId, drawing.Id, nextVersion, userId, displayName, now, comment),
                ct);

            return Results.Ok(new SaveDrawingResponse(drawing.Id, nextVersion, sha256, bytes.Length, entityCount, now));
        });

        group.MapGet("/{drawingId:guid}/revisions", async (
            Guid workspaceId,
            Guid drawingId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var exists = await db.Drawings.AsNoTracking().AnyAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (!exists)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var revisions = await db.DrawingRevisions
                .AsNoTracking()
                .Where(r => r.DrawingId == drawingId)
                .OrderByDescending(r => r.Version)
                .Select(r => new DrawingRevisionDto(
                    r.Version,
                    r.SizeBytes,
                    r.EntityCount,
                    r.BlobSha256,
                    r.Comment,
                    r.CreatedAtUtc,
                    r.CreatedByName))
                .ToListAsync(ct);
            return Results.Ok(revisions);
        });

        group.MapPost("/{drawingId:guid}/revisions/{version:int}/restore", async (
            Guid workspaceId,
            Guid drawingId,
            int version,
            RestoreRevisionRequest? request,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            IHubContext<CollaborationHub> hubContext,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var displayName = principal.GetDisplayName();
            var role = await GetMembershipRoleAsync(db, workspaceId, userId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to restore revisions.");

            var drawing = await db.Drawings
                .Include(d => d.Lock)
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var now = DateTimeOffset.UtcNow;
            var activeLock = ResolveActiveLock(drawing.Lock, now);
            if (activeLock is not null && activeLock.HolderUserId != userId)
            {
                return Error(
                    StatusCodes.Status423Locked,
                    "drawing_locked",
                    $"Drawing is currently locked by {activeLock.HolderDisplayName}.",
                    currentVersion: drawing.CurrentVersion,
                    activeLock: activeLock);
            }

            var targetRevision = await db.DrawingRevisions
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.DrawingId == drawingId && r.Version == version, ct);
            if (targetRevision is null)
                return Error(StatusCodes.Status404NotFound, "revision_not_found", $"Revision v{version} not found.");

            var nextVersion = drawing.CurrentVersion + 1;
            var restoreComment = string.IsNullOrWhiteSpace(request?.Comment)
                ? $"Restored from v{version}"
                : request.Comment.Trim();

            drawing.CurrentVersion = nextVersion;
            drawing.CurrentBlobSha256 = targetRevision.BlobSha256;
            drawing.SizeBytes = targetRevision.SizeBytes;
            drawing.EntityCount = targetRevision.EntityCount;
            drawing.UpdatedAtUtc = now;
            drawing.UpdatedByUserId = userId;
            drawing.UpdatedByName = displayName;

            db.DrawingRevisions.Add(new DrawingRevisionEntity
            {
                DrawingId = drawing.Id,
                Version = nextVersion,
                BlobSha256 = targetRevision.BlobSha256,
                SizeBytes = targetRevision.SizeBytes,
                EntityCount = targetRevision.EntityCount,
                Comment = restoreComment,
                CreatedAtUtc = now,
                CreatedByUserId = userId,
                CreatedByName = displayName
            });
            await db.SaveChangesAsync(ct);

            await hubContext.Clients.Group(CollaborationHub.DrawingGroup(drawing.Id)).SendAsync(
                CloudHubEvents.DrawingChanged,
                new DrawingChangedEvent(workspaceId, drawing.Id, nextVersion, userId, displayName, now, restoreComment),
                ct);

            return Results.Ok(new SaveDrawingResponse(
                drawing.Id,
                nextVersion,
                targetRevision.BlobSha256,
                targetRevision.SizeBytes,
                targetRevision.EntityCount,
                now));
        });

        group.MapDelete("/{drawingId:guid}", async (
            Guid workspaceId,
            Guid drawingId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetMembershipRoleAsync(db, workspaceId, userId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to delete drawings.");

            var drawing = await db.Drawings
                .Include(d => d.Lock)
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var activeLock = ResolveActiveLock(drawing.Lock, DateTimeOffset.UtcNow);
            if (activeLock is not null && activeLock.HolderUserId != userId && role != WorkspaceRole.Owner)
            {
                return Error(
                    StatusCodes.Status423Locked,
                    "drawing_locked",
                    $"Drawing is currently locked by {activeLock.HolderDisplayName}.",
                    activeLock: activeLock);
            }

            db.Drawings.Remove(drawing);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapPost("/{drawingId:guid}/lock", async (
            Guid workspaceId,
            Guid drawingId,
            int? ttlSeconds,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            IHubContext<CollaborationHub> hubContext,
            IOptions<CloudServerOptions> options,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var displayName = principal.GetDisplayName();
            var role = await GetMembershipRoleAsync(db, workspaceId, userId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to lock drawings.");

            var drawing = await db.Drawings
                .Include(d => d.Lock)
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var now = DateTimeOffset.UtcNow;
            var activeLock = ResolveActiveLock(drawing.Lock, now);
            if (activeLock is not null && activeLock.HolderUserId != userId)
            {
                return Error(
                    StatusCodes.Status423Locked,
                    "drawing_locked",
                    $"Drawing is already locked by {activeLock.HolderDisplayName}.",
                    activeLock: activeLock);
            }

            var ttl = Math.Clamp(
                ttlSeconds ?? options.Value.DefaultLockTtlSeconds,
                1,
                Math.Max(60, options.Value.MaxLockTtlSeconds));
            var expiresAt = now.AddSeconds(ttl);

            if (drawing.Lock is null)
            {
                drawing.Lock = new DrawingLockEntity
                {
                    DrawingId = drawing.Id,
                    HolderUserId = userId,
                    HolderDisplayName = displayName,
                    AcquiredAtUtc = now,
                    ExpiresAtUtc = expiresAt
                };
                db.DrawingLocks.Add(drawing.Lock);
            }
            else
            {
                drawing.Lock.HolderUserId = userId;
                drawing.Lock.HolderDisplayName = displayName;
                if (activeLock is null)
                    drawing.Lock.AcquiredAtUtc = now;
                drawing.Lock.ExpiresAtUtc = expiresAt;
            }

            await db.SaveChangesAsync(ct);
            var dto = new DrawingLockDto(drawing.Id, userId, displayName, drawing.Lock.AcquiredAtUtc, drawing.Lock.ExpiresAtUtc);

            await hubContext.Clients.Group(CollaborationHub.DrawingGroup(drawing.Id)).SendAsync(
                CloudHubEvents.LockChanged,
                new DrawingLockChangedEvent(workspaceId, drawing.Id, dto),
                ct);

            return Results.Ok(dto);
        });

        group.MapDelete("/{drawingId:guid}/lock", async (
            Guid workspaceId,
            Guid drawingId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            IHubContext<CollaborationHub> hubContext,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetMembershipRoleAsync(db, workspaceId, userId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to unlock drawings.");

            var drawing = await db.Drawings
                .Include(d => d.Lock)
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            if (drawing.Lock is not null)
            {
                var activeLock = ResolveActiveLock(drawing.Lock, DateTimeOffset.UtcNow);
                if (activeLock is not null && activeLock.HolderUserId != userId && role != WorkspaceRole.Owner)
                {
                    return Error(
                        StatusCodes.Status403Forbidden,
                        "lock_held_by_other",
                        $"Only {activeLock.HolderDisplayName} or a workspace owner can release this lock.",
                        activeLock: activeLock);
                }

                db.DrawingLocks.Remove(drawing.Lock);
                await db.SaveChangesAsync(ct);

                await hubContext.Clients.Group(CollaborationHub.DrawingGroup(drawing.Id)).SendAsync(
                    CloudHubEvents.LockChanged,
                    new DrawingLockChangedEvent(workspaceId, drawing.Id, null),
                    ct);
            }

            return Results.NoContent();
        });

        group.MapGet("/{drawingId:guid}/thumbnail", async (
            Guid workspaceId,
            Guid drawingId,
            int? width,
            int? height,
            string? theme,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadRenderService renderService,
            CancellationToken ct) =>
        {
            if (await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var drawing = await db.Drawings
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var bytes = await blobStore.TryReadBlobAsync(drawing.CurrentBlobSha256, ct);
            if (bytes is null)
                return Error(StatusCodes.Status500InternalServerError, "blob_missing", "Stored drawing content could not be found.");

            var darkTheme = !string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
            var png = await renderService.RenderThumbnailPngAsync(
                bytes,
                drawing.CurrentBlobSha256,
                width ?? 480,
                height ?? 320,
                darkTheme,
                ct);
            return Results.File(png, "image/png");
        });

        group.MapGet("/{drawingId:guid}/export/{format}", async (
            Guid workspaceId,
            Guid drawingId,
            string format,
            int? width,
            int? height,
            string? theme,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadRenderService renderService,
            CancellationToken ct) =>
        {
            if (await GetMembershipRoleAsync(db, workspaceId, principal.GetUserId(), ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            if (!Enum.TryParse<CloudExportFormat>(format, ignoreCase: true, out var parsedFormat))
                return Error(StatusCodes.Status400BadRequest, "unsupported_format", $"Unsupported export format '{format}'. Use d2cad, pdf, svg, dxf, or png.");

            var drawing = await db.Drawings
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var bytes = await blobStore.TryReadBlobAsync(drawing.CurrentBlobSha256, ct);
            if (bytes is null)
                return Error(StatusCodes.Status500InternalServerError, "blob_missing", "Stored drawing content could not be found.");

            var darkTheme = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase);
            var (exportedBytes, contentType, fileName) = await renderService.ExportAsync(
                bytes,
                drawing.Name,
                parsedFormat,
                width ?? 1600,
                height ?? 1000,
                darkTheme,
                ct);
            return Results.File(exportedBytes, contentType, fileName);
        });
    }

    private static async Task<List<WorkspaceDto>> LoadUserWorkspacesAsync(
        CadCloudDbContext db,
        Guid userId,
        CancellationToken ct)
    {
        var list = await db.WorkspaceMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId)
            .Include(m => m.Workspace)
            .Select(m => new WorkspaceDto(
                m.WorkspaceId,
                m.Workspace.Slug,
                m.Workspace.Name,
                m.Role,
                m.Workspace.CreatedAtUtc))
            .ToListAsync(ct);
        return list.OrderBy(w => w.CreatedAtUtc).ToList();
    }

    private static async Task<WorkspaceRole?> GetMembershipRoleAsync(
        CadCloudDbContext db,
        Guid workspaceId,
        Guid userId,
        CancellationToken ct)
    {
        var member = await db.WorkspaceMembers
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId, ct);
        return member?.Role;
    }

    private static DrawingLockDto? ResolveActiveLock(DrawingLockEntity? entity, DateTimeOffset now)
    {
        if (entity is null || entity.ExpiresAtUtc <= now)
            return null;
        return new DrawingLockDto(entity.DrawingId, entity.HolderUserId, entity.HolderDisplayName, entity.AcquiredAtUtc, entity.ExpiresAtUtc);
    }

    private static DrawingSummaryDto ToSummaryDto(CloudDrawingEntity entity, DateTimeOffset now) => new(
        entity.Id,
        entity.WorkspaceId,
        entity.Name,
        entity.Description,
        entity.CurrentVersion,
        entity.SizeBytes,
        entity.EntityCount,
        entity.CreatedAtUtc,
        entity.UpdatedAtUtc,
        entity.UpdatedByName,
        ResolveActiveLock(entity.Lock, now),
        $"/api/v1/workspaces/{entity.WorkspaceId:D}/drawings/{entity.Id:D}/thumbnail?v={entity.CurrentVersion}");

    private static async Task<byte[]?> ReadBodyBytesAsync(HttpRequest request, long maxBytes, CancellationToken ct)
    {
        if (request.ContentLength is { } declared && declared > maxBytes)
            return null;

        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await request.Body.ReadAsync(buffer, ct);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static IResult Error(
        int statusCode,
        string code,
        string message,
        int? currentVersion = null,
        DrawingLockDto? activeLock = null) =>
        Results.Json(new CloudApiErrorDto(code, message, currentVersion, activeLock), statusCode: statusCode);

    private static string GenerateSlug(string name)
    {
        var baseSlug = NonSlugChars.Replace(name.ToLowerInvariant(), "-").Trim('-');
        if (string.IsNullOrWhiteSpace(baseSlug))
            baseSlug = "workspace";
        if (baseSlug.Length > 48)
            baseSlug = baseSlug[..48].Trim('-');
        return $"{baseSlug}-{Guid.NewGuid().ToString("N")[..8]}";
    }

    private static string SanitizeFileName(string name)
    {
        var clean = string.IsNullOrWhiteSpace(name) ? "drawing" : name.Trim();
        foreach (var ch in Path.GetInvalidFileNameChars())
            clean = clean.Replace(ch, '_');
        return string.IsNullOrWhiteSpace(clean) ? "drawing" : clean;
    }
}
