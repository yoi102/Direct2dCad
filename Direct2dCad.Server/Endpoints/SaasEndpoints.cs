using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Server.Configuration;
using Direct2dCad.Server.Data;
using Direct2dCad.Server.Security;
using Direct2dCad.Server.Services;
using Direct2dCad.Server.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Direct2dCad.Server.Endpoints;

public static class SaasEndpoints
{
    public static WebApplication MapSaasEndpoints(this WebApplication app)
    {
        MapReadinessEndpoint(app);
        MapOpenApiEndpoint(app);

        var api = app.MapGroup("/api/v1");
        MapAccountSecurityEndpoints(api.MapGroup("/auth").RequireAuthorization().RequireRateLimiting("api"));
        MapWorkspaceSaasEndpoints(api.MapGroup("/workspaces").RequireAuthorization().RequireRateLimiting("api"));
        MapDrawingSaasEndpoints(api.MapGroup("/workspaces/{workspaceId:guid}/drawings").RequireAuthorization().RequireRateLimiting("api"));
        MapInvitationAcceptEndpoint(api.MapGroup("/invitations").RequireAuthorization().RequireRateLimiting("api"));
        MapShareManagementEndpoints(api.MapGroup("/workspaces/{workspaceId:guid}/drawings/{drawingId:guid}/shares").RequireAuthorization().RequireRateLimiting("api"));
        MapPublicShareEndpoints(api.MapGroup("/shares").AllowAnonymous());

        return app;
    }

    private static void MapOpenApiEndpoint(WebApplication app)
    {
        app.MapGet("/api/v1/openapi.json", () =>
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.2.2";
            return Results.Ok(new
            {
                openapi = "3.1.0",
                info = new
                {
                    title = "Direct2dCad Cloud SaaS API",
                    version,
                    description = "Multi-tenant 2D CAD SaaS API with JWT & API Key auth, vector scene bridge, Skia rendering, DXF/PDF/SVG export, share links, review comments, and SignalR collaboration."
                },
                components = new
                {
                    securitySchemes = new
                    {
                        bearerAuth = new { type = "http", scheme = "bearer", bearerFormat = "JWT" },
                        apiKeyAuth = new { type = "apiKey", @in = "header", name = ApiKeyAuthDefaults.HeaderName }
                    }
                },
                paths = new Dictionary<string, object>
                {
                    ["/healthz"] = new { get = new { summary = "Liveness probe" } },
                    ["/readyz"] = new { get = new { summary = "Readiness probe (DB, BlobStore, CAD Engine)" } },
                    ["/api/v1/capabilities"] = new { get = new { summary = "Server capabilities & export formats" } },
                    ["/api/v1/auth/register"] = new { post = new { summary = "Register user + default personal workspace" } },
                    ["/api/v1/auth/login"] = new { post = new { summary = "Authenticate & issue JWT + Refresh Token" } },
                    ["/api/v1/auth/refresh"] = new { post = new { summary = "Rotate refresh token with replay detection" } },
                    ["/api/v1/auth/logout"] = new { post = new { summary = "Revoke current or all sessions" } },
                    ["/api/v1/auth/profile"] = new { patch = new { summary = "Update display name" } },
                    ["/api/v1/auth/change-password"] = new { post = new { summary = "Change password and rotate sessions" } },
                    ["/api/v1/auth/sessions"] = new { get = new { summary = "List active user sessions" } },
                    ["/api/v1/workspaces"] = new { get = new { summary = "List user workspaces" }, post = new { summary = "Create workspace" } },
                    ["/api/v1/workspaces/{workspaceId}"] = new { patch = new { summary = "Rename workspace" } },
                    ["/api/v1/workspaces/{workspaceId}/usage"] = new { get = new { summary = "Plan tier & quota usage" } },
                    ["/api/v1/workspaces/{workspaceId}/plan"] = new { patch = new { summary = "Switch subscription plan" } },
                    ["/api/v1/workspaces/{workspaceId}/members"] = new { get = new { summary = "List members" }, post = new { summary = "Add/update member" } },
                    ["/api/v1/workspaces/{workspaceId}/invitations"] = new { get = new { summary = "List pending invites" }, post = new { summary = "Create email invite link" } },
                    ["/api/v1/workspaces/{workspaceId}/api-keys"] = new { get = new { summary = "List scoped API keys" }, post = new { summary = "Create scoped X-Api-Key" } },
                    ["/api/v1/workspaces/{workspaceId}/audit-logs"] = new { get = new { summary = "Query workspace audit trail" } },
                    ["/api/v1/workspaces/{workspaceId}/drawings"] = new { get = new { summary = "List drawings" }, post = new { summary = "Create empty drawing" } },
                    ["/api/v1/workspaces/{workspaceId}/drawings/{drawingId}"] = new { get = new { summary = "Get drawing summary" }, patch = new { summary = "Rename / update description" }, delete = new { summary = "Delete drawing" } },
                    ["/api/v1/workspaces/{workspaceId}/drawings/{drawingId}/duplicate"] = new { post = new { summary = "Duplicate drawing" } },
                    ["/api/v1/workspaces/{workspaceId}/drawings/{drawingId}/scene"] = new { get = new { summary = "Extract lightweight vector JSON scene" }, put = new { summary = "Commit HTML5 Canvas edits to native .d2cad" } },
                    ["/api/v1/workspaces/{workspaceId}/drawings/{drawingId}/comments"] = new { get = new { summary = "List pinned CAD review comments" }, post = new { summary = "Create world-pinned review comment" } },
                    ["/api/v1/workspaces/{workspaceId}/drawings/{drawingId}/shares"] = new { get = new { summary = "List share links" }, post = new { summary = "Create public or password-protected share link" } },
                    ["/api/v1/shares/{token}"] = new { get = new { summary = "Anonymous share metadata" } },
                    ["/api/v1/shares/{token}/unlock"] = new { post = new { summary = "Unlock password-protected share" } },
                    ["/api/v1/shares/{token}/scene"] = new { get = new { summary = "Anonymous read-only CAD vector scene" } },
                    ["/api/v1/shares/{token}/comments"] = new { get = new { summary = "Read-only review comments for shared drawing" } },
                    ["/api/v1/shares/{token}/export/{format}"] = new { get = new { summary = "Anonymous export when allowed" } }
                }
            });
        }).AllowAnonymous();
    }

    private static void MapReadinessEndpoint(WebApplication app)
    {
        app.MapGet("/readyz", async (
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadRenderService renderService,
            CancellationToken ct) =>
        {
            var checks = new Dictionary<string, ReadinessCheckDto>(StringComparer.Ordinal);
            var overallHealthy = true;

            var sw = Stopwatch.StartNew();
            try
            {
                var canConnect = await db.Database.CanConnectAsync(ct);
                sw.Stop();
                checks["database"] = new ReadinessCheckDto(canConnect ? "ok" : "unhealthy", sw.ElapsedMilliseconds);
                if (!canConnect) overallHealthy = false;
            }
            catch (Exception ex)
            {
                sw.Stop();
                checks["database"] = new ReadinessCheckDto("unhealthy", sw.ElapsedMilliseconds, ex.Message);
                overallHealthy = false;
            }

            sw.Restart();
            try
            {
                var probeKey = "readyz-probe";
                await blobStore.PutCacheAsync(probeKey, [1, 2, 3, 4], ct);
                var readBack = await blobStore.TryReadCacheAsync(probeKey, ct);
                sw.Stop();
                var ok = readBack is { Length: 4 };
                checks["blobStore"] = new ReadinessCheckDto(ok ? "ok" : "unhealthy", sw.ElapsedMilliseconds);
                if (!ok) overallHealthy = false;
            }
            catch (Exception ex)
            {
                sw.Stop();
                checks["blobStore"] = new ReadinessCheckDto("unhealthy", sw.ElapsedMilliseconds, ex.Message);
                overallHealthy = false;
            }

            sw.Restart();
            try
            {
                var (sampleBytes, _) = await renderService.CreateEmptyDrawingBytesAsync("readyz", ct);
                sw.Stop();
                var ok = sampleBytes.Length > 0;
                checks["cadEngine"] = new ReadinessCheckDto(ok ? "ok" : "unhealthy", sw.ElapsedMilliseconds);
                if (!ok) overallHealthy = false;
            }
            catch (Exception ex)
            {
                sw.Stop();
                checks["cadEngine"] = new ReadinessCheckDto("unhealthy", sw.ElapsedMilliseconds, ex.Message);
                overallHealthy = false;
            }

            var payload = new ServerReadinessDto(overallHealthy ? "ready" : "degraded", DateTimeOffset.UtcNow, checks);
            return overallHealthy
                ? Results.Ok(payload)
                : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();
    }

    private static void MapAccountSecurityEndpoints(RouteGroupBuilder group)
    {
        group.MapPatch("/profile", async (
            UpdateProfileRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (principal.IsApiKeyPrincipal())
                return Error(StatusCodes.Status403Forbidden, "user_session_required", "Profile changes require a user session.");

            var name = (request.DisplayName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
                return Error(StatusCodes.Status400BadRequest, "invalid_display_name", "Display name must be between 1 and 128 characters.");

            var userId = principal.GetUserId();
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null)
                return Error(StatusCodes.Status404NotFound, "user_not_found", "User not found.");

            user.DisplayName = name;
            WorkspaceGovernance.RecordAudit(
                db, http, null, userId, user.Email,
                "auth.profile_updated", "User", userId.ToString("D"),
                $"Updated display name to '{name}'");
            await db.SaveChangesAsync(ct);

            return Results.Ok(new UserProfileDto(user.Id, user.Email, user.DisplayName, user.CreatedAtUtc));
        });

        group.MapPost("/change-password", async (
            ChangePasswordRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (principal.IsApiKeyPrincipal())
                return Error(StatusCodes.Status403Forbidden, "user_session_required", "Password changes require a user session.");

            var nextPassword = request.NewPassword ?? string.Empty;
            if (nextPassword.Length < 6)
                return Error(StatusCodes.Status400BadRequest, "weak_password", "New password must be at least 6 characters long.");

            var userId = principal.GetUserId();
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null)
                return Error(StatusCodes.Status404NotFound, "user_not_found", "User not found.");

            if (!PasswordHasher.Verify(request.CurrentPassword ?? string.Empty, user.PasswordHash))
                return Error(StatusCodes.Status401Unauthorized, "invalid_credentials", "Current password is incorrect.");

            var now = DateTimeOffset.UtcNow;
            user.PasswordHash = PasswordHasher.Hash(nextPassword);
            if (request.RevokeOtherSessions)
            {
                var tokens = await db.RefreshTokens
                    .Where(t => t.UserId == userId && t.RevokedAtUtc == null)
                    .ToListAsync(ct);
                foreach (var t in tokens)
                    t.RevokedAtUtc = now;
            }

            WorkspaceGovernance.RecordAudit(
                db, http, null, userId, user.Email,
                "auth.password_changed", "User", userId.ToString("D"),
                "Changed account password");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapGet("/sessions", async (
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (principal.IsApiKeyPrincipal())
                return Error(StatusCodes.Status403Forbidden, "user_session_required", "Sessions require a user login.");

            var userId = principal.GetUserId();
            var now = DateTimeOffset.UtcNow;
            var sessions = await db.RefreshTokens
                .AsNoTracking()
                .Where(t => t.UserId == userId)
                .ToListAsync(ct);

            var result = sessions
                .OrderByDescending(t => t.CreatedAtUtc)
                .Take(25)
                .Select(t => new UserSessionDto(
                    t.Id,
                    t.CreatedAtUtc,
                    t.ExpiresAtUtc,
                    t.CreatedByIp,
                    t.UserAgent,
                    t.RevokedAtUtc is null && t.ExpiresAtUtc > now))
                .ToList();
            return Results.Ok(result);
        });

        group.MapDelete("/sessions/{sessionId:guid}", async (
            Guid sessionId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (principal.IsApiKeyPrincipal())
                return Error(StatusCodes.Status403Forbidden, "user_session_required", "Sessions require a user login.");

            var userId = principal.GetUserId();
            var session = await db.RefreshTokens
                .FirstOrDefaultAsync(t => t.Id == sessionId && t.UserId == userId, ct);
            if (session is null)
                return Error(StatusCodes.Status404NotFound, "session_not_found", "Session not found.");

            session.RevokedAtUtc ??= DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static void MapWorkspaceSaasEndpoints(RouteGroupBuilder group)
    {
        group.MapPatch("/{workspaceId:guid}", async (
            Guid workspaceId,
            UpdateWorkspaceRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can rename workspaces.");

            var name = (request.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
                return Error(StatusCodes.Status400BadRequest, "invalid_workspace_name", "Workspace name must be between 1 and 128 characters.");

            var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (workspace is null)
                return Error(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var prevName = workspace.Name;
            workspace.Name = name;
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, principal.GetUserId(), principal.GetEmail(),
                "workspace.renamed", "Workspace", workspaceId.ToString("D"),
                $"Renamed workspace from '{prevName}' to '{name}'");
            await db.SaveChangesAsync(ct);

            return Results.Ok(new WorkspaceDto(workspace.Id, workspace.Slug, workspace.Name, WorkspaceRole.Owner, workspace.CreatedAtUtc, workspace.PlanTier));
        });

        group.MapGet("/{workspaceId:guid}/usage", async (
            Guid workspaceId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (await GetRoleAsync(db, principal, workspaceId, ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (workspace is null)
                return Error(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var usage = await WorkspaceGovernance.ComputeUsageAsync(db, workspace, ct);
            return Results.Ok(usage);
        });

        group.MapPatch("/{workspaceId:guid}/plan", async (
            Guid workspaceId,
            UpdateWorkspacePlanRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            IOptions<CloudServerOptions> options,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can change the subscription plan.");

            if (!Enum.IsDefined(request.PlanTier))
                return Error(StatusCodes.Status400BadRequest, "invalid_plan", "Unsupported subscription plan tier.");

            var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (workspace is null)
                return Error(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var previousPlan = workspace.PlanTier;
            WorkspaceGovernance.ApplyPlanQuotas(workspace, request.PlanTier, options.Value);
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, userId, principal.GetEmail(),
                "workspace.plan_changed", "Workspace", workspaceId.ToString("D"),
                $"Changed plan from {previousPlan} to {request.PlanTier}");
            await db.SaveChangesAsync(ct);

            var usage = await WorkspaceGovernance.ComputeUsageAsync(db, workspace, ct);
            return Results.Ok(usage);
        });

        group.MapPost("/{workspaceId:guid}/api-keys", async (
            Guid workspaceId,
            CreateApiKeyRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (principal.IsApiKeyPrincipal())
                return Error(StatusCodes.Status403Forbidden, "user_session_required", "API keys cannot mint new API keys.");

            var actorId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can manage API keys.");

            var name = (request.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
                return Error(StatusCodes.Status400BadRequest, "invalid_key_name", "API key name must be between 1 and 128 characters.");

            var now = DateTimeOffset.UtcNow;
            var secret = "d2dc_" + JwtTokenService.GenerateOpaqueToken(28);
            var prefix = secret[..Math.Min(12, secret.Length)];
            var keyEntity = new WorkspaceApiKeyEntity
            {
                WorkspaceId = workspaceId,
                Name = name,
                KeyPrefix = prefix,
                KeyHash = JwtTokenService.HashToken(secret),
                Role = Enum.IsDefined(request.Role) ? request.Role : WorkspaceRole.Editor,
                CreatedByUserId = actorId,
                CreatedByName = principal.GetDisplayName(),
                CreatedAtUtc = now,
                ExpiresAtUtc = request.ExpiresInDays is { } d && d > 0 ? now.AddDays(Math.Clamp(d, 1, 365 * 3)) : null
            };
            db.WorkspaceApiKeys.Add(keyEntity);
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, actorId, principal.GetEmail(),
                "apikey.created", "ApiKey", keyEntity.Id.ToString("D"),
                $"Created API key '{name}' ({prefix}..., role {keyEntity.Role})");
            await db.SaveChangesAsync(ct);

            return Results.Created(
                $"/api/v1/workspaces/{workspaceId:D}/api-keys/{keyEntity.Id:D}",
                new CreatedWorkspaceApiKeyDto(ToApiKeyDto(keyEntity), secret));
        });

        group.MapGet("/{workspaceId:guid}/api-keys", async (
            Guid workspaceId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can view API keys.");

            var keys = await db.WorkspaceApiKeys
                .AsNoTracking()
                .Where(k => k.WorkspaceId == workspaceId && k.RevokedAtUtc == null)
                .ToListAsync(ct);

            var result = keys
                .OrderByDescending(k => k.CreatedAtUtc)
                .Select(ToApiKeyDto)
                .ToList();
            return Results.Ok(result);
        });

        group.MapDelete("/{workspaceId:guid}/api-keys/{apiKeyId:guid}", async (
            Guid workspaceId,
            Guid apiKeyId,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var actorId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can revoke API keys.");

            var entity = await db.WorkspaceApiKeys
                .FirstOrDefaultAsync(k => k.Id == apiKeyId && k.WorkspaceId == workspaceId, ct);
            if (entity is null)
                return Error(StatusCodes.Status404NotFound, "api_key_not_found", "API key not found.");

            entity.RevokedAtUtc = DateTimeOffset.UtcNow;
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, actorId, principal.GetEmail(),
                "apikey.revoked", "ApiKey", entity.Id.ToString("D"),
                $"Revoked API key '{entity.Name}' ({entity.KeyPrefix}...)");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapPatch("/{workspaceId:guid}/members/{memberUserId:guid}", async (
            Guid workspaceId,
            Guid memberUserId,
            UpdateMemberRoleRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var actorId = principal.GetUserId();
            var actorRole = await GetRoleAsync(db, principal, workspaceId, ct);
            if (actorRole != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can update member roles.");

            if (!Enum.IsDefined(request.Role))
                return Error(StatusCodes.Status400BadRequest, "invalid_role", "Unsupported workspace role.");

            var member = await db.WorkspaceMembers
                .Include(m => m.User)
                .FirstOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == memberUserId, ct);
            if (member is null)
                return Error(StatusCodes.Status404NotFound, "member_not_found", "Workspace member not found.");

            if (member.Role == WorkspaceRole.Owner && request.Role != WorkspaceRole.Owner)
            {
                var ownerCount = await db.WorkspaceMembers.CountAsync(
                    m => m.WorkspaceId == workspaceId && m.Role == WorkspaceRole.Owner, ct);
                if (ownerCount <= 1)
                    return Error(StatusCodes.Status409Conflict, "last_owner", "A workspace must retain at least one owner.");
            }

            var prevRole = member.Role;
            member.Role = request.Role;
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, actorId, principal.GetEmail(),
                "member.role_updated", "Member", memberUserId.ToString("D"),
                $"Changed {member.User.Email} role from {prevRole} to {request.Role}");
            await db.SaveChangesAsync(ct);

            return Results.Ok(new WorkspaceMemberDto(
                member.UserId,
                member.User.Email,
                member.User.DisplayName,
                member.Role,
                member.JoinedAtUtc));
        });

        group.MapDelete("/{workspaceId:guid}/members/{memberUserId:guid}", async (
            Guid workspaceId,
            Guid memberUserId,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var actorId = principal.GetUserId();
            var actorRole = await GetRoleAsync(db, principal, workspaceId, ct);
            if (actorRole is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            if (actorId != memberUserId && actorRole != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can remove other members.");

            var member = await db.WorkspaceMembers
                .Include(m => m.User)
                .FirstOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == memberUserId, ct);
            if (member is null)
                return Error(StatusCodes.Status404NotFound, "member_not_found", "Workspace member not found.");

            if (member.Role == WorkspaceRole.Owner)
            {
                var ownerCount = await db.WorkspaceMembers.CountAsync(
                    m => m.WorkspaceId == workspaceId && m.Role == WorkspaceRole.Owner, ct);
                if (ownerCount <= 1)
                    return Error(StatusCodes.Status409Conflict, "last_owner", "Cannot remove the last owner of a workspace.");
            }

            db.WorkspaceMembers.Remove(member);
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, actorId, principal.GetEmail(),
                "member.removed", "Member", memberUserId.ToString("D"),
                $"Removed {member.User.Email} from workspace");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapPost("/{workspaceId:guid}/invitations", async (
            Guid workspaceId,
            CreateInvitationRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var actorId = principal.GetUserId();
            var actorRole = await GetRoleAsync(db, principal, workspaceId, ct);
            if (actorRole != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can invite new members.");

            var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (workspace is null)
                return Error(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var email = (request.Email ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || email.Length > 256)
                return Error(StatusCodes.Status400BadRequest, "invalid_email", "A valid email address is required.");

            var memberCount = await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == workspaceId, ct);
            if (memberCount >= workspace.MaxMembers)
            {
                return Error(
                    StatusCodes.Status402PaymentRequired,
                    "quota_exceeded",
                    $"Workspace member limit ({workspace.MaxMembers}) reached on {workspace.PlanTier} plan. Upgrade your plan to invite more teammates.");
            }

            var now = DateTimeOffset.UtcNow;
            var expiresInHours = Math.Clamp(request.ExpiresInHours <= 0 ? 168 : request.ExpiresInHours, 1, 24 * 30);
            var invitation = new WorkspaceInvitationEntity
            {
                WorkspaceId = workspaceId,
                Email = email,
                NormalizedEmail = email.ToLowerInvariant(),
                Role = Enum.IsDefined(request.Role) ? request.Role : WorkspaceRole.Editor,
                Token = JwtTokenService.GenerateOpaqueToken(24),
                InvitedByUserId = actorId,
                InvitedByName = principal.GetDisplayName(),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddHours(expiresInHours)
            };

            db.WorkspaceInvitations.Add(invitation);
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, actorId, principal.GetEmail(),
                "invitation.created", "Invitation", invitation.Id.ToString("D"),
                $"Invited {email} as {invitation.Role}");
            await db.SaveChangesAsync(ct);

            return Results.Created(
                $"/api/v1/workspaces/{workspaceId:D}/invitations/{invitation.Id:D}",
                ToInvitationDto(invitation, workspace.Name));
        });

        group.MapGet("/{workspaceId:guid}/invitations", async (
            Guid workspaceId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var actorRole = await GetRoleAsync(db, principal, workspaceId, ct);
            if (actorRole != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can view pending invitations.");

            var now = DateTimeOffset.UtcNow;
            var invitations = await db.WorkspaceInvitations
                .AsNoTracking()
                .Include(i => i.Workspace)
                .Where(i => i.WorkspaceId == workspaceId && i.RevokedAtUtc == null && i.AcceptedAtUtc == null)
                .ToListAsync(ct);

            var active = invitations
                .Where(i => i.ExpiresAtUtc > now)
                .OrderByDescending(i => i.CreatedAtUtc)
                .Select(i => ToInvitationDto(i, i.Workspace.Name))
                .ToList();
            return Results.Ok(active);
        });

        group.MapDelete("/{workspaceId:guid}/invitations/{invitationId:guid}", async (
            Guid workspaceId,
            Guid invitationId,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var actorId = principal.GetUserId();
            var actorRole = await GetRoleAsync(db, principal, workspaceId, ct);
            if (actorRole != WorkspaceRole.Owner)
                return Error(StatusCodes.Status403Forbidden, "owner_required", "Only workspace owners can revoke invitations.");

            var invitation = await db.WorkspaceInvitations
                .FirstOrDefaultAsync(i => i.Id == invitationId && i.WorkspaceId == workspaceId, ct);
            if (invitation is null)
                return Error(StatusCodes.Status404NotFound, "invitation_not_found", "Invitation not found.");

            invitation.RevokedAtUtc = DateTimeOffset.UtcNow;
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, actorId, principal.GetEmail(),
                "invitation.revoked", "Invitation", invitation.Id.ToString("D"),
                $"Revoked invitation for {invitation.Email}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapGet("/{workspaceId:guid}/audit-logs", async (
            Guid workspaceId,
            int? limit,
            string? action,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (await GetRoleAsync(db, principal, workspaceId, ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var take = Math.Clamp(limit ?? 50, 1, 200);
            var query = db.AuditLogs
                .AsNoTracking()
                .Where(a => a.WorkspaceId == workspaceId);
            if (!string.IsNullOrWhiteSpace(action))
                query = query.Where(a => a.Action == action.Trim());

            var items = await query.ToListAsync(ct);
            var result = items
                .OrderByDescending(a => a.CreatedAtUtc)
                .Take(take)
                .Select(a => new AuditLogEntryDto(
                    a.Id,
                    a.WorkspaceId,
                    a.ActorUserId,
                    a.ActorEmail,
                    a.Action,
                    a.ResourceType,
                    a.ResourceId,
                    a.Summary,
                    a.IpAddress,
                    a.CreatedAtUtc))
                .ToList();
            return Results.Ok(result);
        });
    }

    private static void MapDrawingSaasEndpoints(RouteGroupBuilder group)
    {
        group.MapPatch("/{drawingId:guid}", async (
            Guid workspaceId,
            Guid drawingId,
            UpdateDrawingRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to update drawings.");

            var name = (request.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
                return Error(StatusCodes.Status400BadRequest, "invalid_drawing_name", "Drawing name must be between 1 and 200 characters.");

            var drawing = await db.Drawings
                .Include(d => d.Lock)
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var prevName = drawing.Name;
            drawing.Name = name;
            drawing.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            drawing.UpdatedAtUtc = DateTimeOffset.UtcNow;
            drawing.UpdatedByUserId = userId;
            drawing.UpdatedByName = principal.GetDisplayName();

            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, userId, principal.GetEmail(),
                "drawing.updated", "Drawing", drawing.Id.ToString("D"),
                $"Renamed drawing '{prevName}' to '{name}'");
            await db.SaveChangesAsync(ct);

            var now = DateTimeOffset.UtcNow;
            var activeLock = drawing.Lock is not null && drawing.Lock.ExpiresAtUtc > now
                ? new DrawingLockDto(drawing.Id, drawing.Lock.HolderUserId, drawing.Lock.HolderDisplayName, drawing.Lock.AcquiredAtUtc, drawing.Lock.ExpiresAtUtc)
                : null;
            return Results.Ok(new DrawingSummaryDto(
                drawing.Id,
                drawing.WorkspaceId,
                drawing.Name,
                drawing.Description,
                drawing.CurrentVersion,
                drawing.SizeBytes,
                drawing.EntityCount,
                drawing.CreatedAtUtc,
                drawing.UpdatedAtUtc,
                drawing.UpdatedByName,
                activeLock,
                $"/api/v1/workspaces/{drawing.WorkspaceId:D}/drawings/{drawing.Id:D}/thumbnail?v={drawing.CurrentVersion}"));
        });

        group.MapPost("/{drawingId:guid}/duplicate", async (
            Guid workspaceId,
            Guid drawingId,
            DuplicateDrawingRequest? request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to duplicate drawings.");

            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (workspace is null)
                return Error(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var source = await db.Drawings.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (source is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var sizes = await db.Drawings.AsNoTracking()
                .Where(d => d.WorkspaceId == workspaceId)
                .Select(d => d.SizeBytes)
                .ToListAsync(ct);
            if (sizes.Count >= workspace.MaxDrawings || sizes.Sum() + source.SizeBytes > workspace.MaxStorageBytes)
                return Error(StatusCodes.Status402PaymentRequired, "quota_exceeded", $"Workspace quota reached on {workspace.PlanTier} plan.");

            var now = DateTimeOffset.UtcNow;
            var displayName = principal.GetDisplayName();
            var copyName = string.IsNullOrWhiteSpace(request?.Name) ? $"{source.Name} (Copy)" : request.Name.Trim();
            if (copyName.Length > 200)
                copyName = copyName[..200];

            var clone = new CloudDrawingEntity
            {
                WorkspaceId = workspaceId,
                Name = copyName,
                Description = source.Description,
                CurrentVersion = 1,
                CurrentBlobSha256 = source.CurrentBlobSha256,
                SizeBytes = source.SizeBytes,
                EntityCount = source.EntityCount,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                UpdatedByUserId = userId,
                UpdatedByName = displayName
            };
            db.Drawings.Add(clone);
            db.DrawingRevisions.Add(new DrawingRevisionEntity
            {
                DrawingId = clone.Id,
                Version = 1,
                BlobSha256 = source.CurrentBlobSha256,
                SizeBytes = source.SizeBytes,
                EntityCount = source.EntityCount,
                Comment = $"Duplicated from '{source.Name}' v{source.CurrentVersion}",
                CreatedAtUtc = now,
                CreatedByUserId = userId,
                CreatedByName = displayName
            });
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, userId, principal.GetEmail(),
                "drawing.duplicated", "Drawing", clone.Id.ToString("D"),
                $"Duplicated '{source.Name}' as '{clone.Name}'");
            await db.SaveChangesAsync(ct);

            return Results.Created(
                $"/api/v1/workspaces/{workspaceId:D}/drawings/{clone.Id:D}",
                new DrawingSummaryDto(
                    clone.Id,
                    clone.WorkspaceId,
                    clone.Name,
                    clone.Description,
                    clone.CurrentVersion,
                    clone.SizeBytes,
                    clone.EntityCount,
                    clone.CreatedAtUtc,
                    clone.UpdatedAtUtc,
                    clone.UpdatedByName,
                    null,
                    $"/api/v1/workspaces/{clone.WorkspaceId:D}/drawings/{clone.Id:D}/thumbnail?v={clone.CurrentVersion}"));
        });

        group.MapGet("/{drawingId:guid}/comments", async (
            Guid workspaceId,
            Guid drawingId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (await GetRoleAsync(db, principal, workspaceId, ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var exists = await db.Drawings.AsNoTracking().AnyAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (!exists)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var comments = await db.DrawingComments
                .AsNoTracking()
                .Where(c => c.DrawingId == drawingId && c.WorkspaceId == workspaceId)
                .ToListAsync(ct);

            var sorted = comments
                .OrderBy(c => c.CreatedAtUtc)
                .Select(ToCommentDto)
                .ToList();
            return Results.Ok(sorted);
        });

        group.MapPost("/{drawingId:guid}/comments", async (
            Guid workspaceId,
            Guid drawingId,
            CreateDrawingCommentRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var body = (request.Body ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(body) || body.Length > 2000)
                return Error(StatusCodes.Status400BadRequest, "invalid_comment", "Comment text must be between 1 and 2000 characters.");

            var exists = await db.Drawings.AsNoTracking().AnyAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (!exists)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var now = DateTimeOffset.UtcNow;
            var userId = principal.GetUserId();
            var comment = new DrawingCommentEntity
            {
                WorkspaceId = workspaceId,
                DrawingId = drawingId,
                AuthorUserId = userId,
                AuthorName = principal.GetDisplayName(),
                Body = body,
                WorldX = request.WorldX is { } wx && double.IsFinite(wx) ? wx : null,
                WorldY = request.WorldY is { } wy && double.IsFinite(wy) ? wy : null,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.DrawingComments.Add(comment);
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, userId, principal.GetEmail(),
                "comment.created", "Drawing", drawingId.ToString("D"),
                $"Added review comment: {(body.Length > 80 ? body[..80] + "..." : body)}");
            await db.SaveChangesAsync(ct);

            return Results.Created(
                $"/api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/comments/{comment.Id:D}",
                ToCommentDto(comment));
        });

        group.MapPatch("/{drawingId:guid}/comments/{commentId:guid}", async (
            Guid workspaceId,
            Guid drawingId,
            Guid commentId,
            UpdateDrawingCommentRequest request,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var comment = await db.DrawingComments
                .FirstOrDefaultAsync(c => c.Id == commentId && c.DrawingId == drawingId && c.WorkspaceId == workspaceId, ct);
            if (comment is null)
                return Error(StatusCodes.Status404NotFound, "comment_not_found", "Comment not found.");

            if (request.Body is not null)
            {
                if (comment.AuthorUserId != userId && role < WorkspaceRole.Owner)
                    return Error(StatusCodes.Status403Forbidden, "author_required", "Only the comment author or workspace owner can edit comment text.");
                var clean = request.Body.Trim();
                if (string.IsNullOrWhiteSpace(clean) || clean.Length > 2000)
                    return Error(StatusCodes.Status400BadRequest, "invalid_comment", "Comment text must be between 1 and 2000 characters.");
                comment.Body = clean;
            }

            if (request.IsResolved is { } resolved)
            {
                comment.IsResolved = resolved;
                comment.ResolvedByName = resolved ? principal.GetDisplayName() : null;
            }

            comment.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToCommentDto(comment));
        });

        group.MapDelete("/{drawingId:guid}/comments/{commentId:guid}", async (
            Guid workspaceId,
            Guid drawingId,
            Guid commentId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var comment = await db.DrawingComments
                .FirstOrDefaultAsync(c => c.Id == commentId && c.DrawingId == drawingId && c.WorkspaceId == workspaceId, ct);
            if (comment is null)
                return Error(StatusCodes.Status404NotFound, "comment_not_found", "Comment not found.");

            if (comment.AuthorUserId != userId && role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "delete_denied", "Only the comment author or an editor/owner can delete this comment.");

            db.DrawingComments.Remove(comment);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static void MapInvitationAcceptEndpoint(RouteGroupBuilder group)
    {
        group.MapPost("/{token}/accept", async (
            string token,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var invitation = await db.WorkspaceInvitations
                .Include(i => i.Workspace)
                .FirstOrDefaultAsync(i => i.Token == token, ct);
            if (invitation is null || invitation.RevokedAtUtc is not null || invitation.AcceptedAtUtc is not null)
                return Error(StatusCodes.Status404NotFound, "invitation_invalid", "Invitation is invalid or has already been used.");
            if (invitation.ExpiresAtUtc <= now)
                return Error(StatusCodes.Status410Gone, "invitation_expired", "Invitation has expired.");

            var userId = principal.GetUserId();
            var userEmail = principal.GetEmail().Trim().ToLowerInvariant();
            if (!string.Equals(invitation.NormalizedEmail, userEmail, StringComparison.OrdinalIgnoreCase))
            {
                return Error(
                    StatusCodes.Status403Forbidden,
                    "invitation_email_mismatch",
                    $"This invitation was issued for {invitation.Email}. Sign in with that account to accept.");
            }

            var existingMember = await db.WorkspaceMembers
                .FirstOrDefaultAsync(m => m.WorkspaceId == invitation.WorkspaceId && m.UserId == userId, ct);
            if (existingMember is null)
            {
                var currentCount = await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == invitation.WorkspaceId, ct);
                if (currentCount >= invitation.Workspace.MaxMembers)
                {
                    return Error(
                        StatusCodes.Status402PaymentRequired,
                        "quota_exceeded",
                        $"Workspace has reached its member limit ({invitation.Workspace.MaxMembers}).");
                }

                existingMember = new WorkspaceMemberEntity
                {
                    WorkspaceId = invitation.WorkspaceId,
                    UserId = userId,
                    Role = invitation.Role,
                    JoinedAtUtc = now
                };
                db.WorkspaceMembers.Add(existingMember);
            }
            else if (invitation.Role > existingMember.Role)
            {
                existingMember.Role = invitation.Role;
            }

            invitation.AcceptedAtUtc = now;
            invitation.AcceptedByUserId = userId;
            WorkspaceGovernance.RecordAudit(
                db, http, invitation.WorkspaceId, userId, principal.GetEmail(),
                "invitation.accepted", "Invitation", invitation.Id.ToString("D"),
                $"{principal.GetEmail()} joined workspace as {existingMember.Role}");
            await db.SaveChangesAsync(ct);

            var ws = invitation.Workspace;
            return Results.Ok(new WorkspaceDto(ws.Id, ws.Slug, ws.Name, existingMember.Role, ws.CreatedAtUtc, ws.PlanTier));
        });
    }

    private static void MapShareManagementEndpoints(RouteGroupBuilder group)
    {
        group.MapPost("", async (
            Guid workspaceId,
            Guid drawingId,
            CreateShareLinkRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to share drawings.");

            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (workspace is null)
                return Error(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var drawing = await db.Drawings.AsNoTracking().FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Error(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var now = DateTimeOffset.UtcNow;
            var activeShares = await db.DrawingShareLinks
                .AsNoTracking()
                .Where(s => s.WorkspaceId == workspaceId && s.RevokedAtUtc == null)
                .Select(s => s.ExpiresAtUtc)
                .ToListAsync(ct);
            if (activeShares.Count(exp => exp is null || exp > now) >= workspace.MaxShareLinks)
            {
                return Error(
                    StatusCodes.Status402PaymentRequired,
                    "quota_exceeded",
                    $"Active share link limit ({workspace.MaxShareLinks}) reached on {workspace.PlanTier} plan.");
            }

            var share = new DrawingShareLinkEntity
            {
                WorkspaceId = workspaceId,
                DrawingId = drawingId,
                Token = JwtTokenService.GenerateOpaqueToken(18),
                Label = string.IsNullOrWhiteSpace(request.Label) ? null : request.Label.Trim(),
                PasswordHash = string.IsNullOrWhiteSpace(request.Password) ? null : PasswordHasher.Hash(request.Password),
                AllowExport = request.AllowExport,
                CreatedByUserId = userId,
                CreatedByName = principal.GetDisplayName(),
                CreatedAtUtc = now,
                ExpiresAtUtc = request.ExpiresInHours is { } h && h > 0 ? now.AddHours(Math.Clamp(h, 1, 24 * 365)) : null
            };
            db.DrawingShareLinks.Add(share);
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, userId, principal.GetEmail(),
                "share.created", "ShareLink", share.Id.ToString("D"),
                $"Created {(share.PasswordHash is null ? "public" : "password-protected")} share link for '{drawing.Name}'");
            await db.SaveChangesAsync(ct);

            return Results.Created(
                $"/api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/shares/{share.Id:D}",
                ToShareDto(share));
        });

        group.MapGet("", async (
            Guid workspaceId,
            Guid drawingId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            if (await GetRoleAsync(db, principal, workspaceId, ct) is null)
                return Error(StatusCodes.Status403Forbidden, "workspace_access_denied", "You do not have access to this workspace.");

            var now = DateTimeOffset.UtcNow;
            var shares = await db.DrawingShareLinks
                .AsNoTracking()
                .Where(s => s.WorkspaceId == workspaceId && s.DrawingId == drawingId && s.RevokedAtUtc == null)
                .ToListAsync(ct);

            var active = shares
                .Where(s => s.ExpiresAtUtc is null || s.ExpiresAtUtc > now)
                .OrderByDescending(s => s.CreatedAtUtc)
                .Select(ToShareDto)
                .ToList();
            return Results.Ok(active);
        });

        group.MapDelete("/{shareId:guid}", async (
            Guid workspaceId,
            Guid drawingId,
            Guid shareId,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var role = await GetRoleAsync(db, principal, workspaceId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Error(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to revoke share links.");

            var share = await db.DrawingShareLinks
                .FirstOrDefaultAsync(s => s.Id == shareId && s.WorkspaceId == workspaceId && s.DrawingId == drawingId, ct);
            if (share is null)
                return Error(StatusCodes.Status404NotFound, "share_not_found", "Share link not found.");

            share.RevokedAtUtc = DateTimeOffset.UtcNow;
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, userId, principal.GetEmail(),
                "share.revoked", "ShareLink", share.Id.ToString("D"),
                $"Revoked share link ({share.Label ?? share.Token[..Math.Min(8, share.Token.Length)]})");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static void MapPublicShareEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/{token}", async (
            string token,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var (share, error) = await ResolveActiveShareAsync(db, token, ct);
            if (error is not null)
                return error;

            var d = share!.Drawing;
            return Results.Ok(new PublicShareInfoDto(
                share.Token,
                d.Name,
                d.Workspace.Name,
                d.CurrentVersion,
                d.EntityCount,
                share.Label,
                share.PasswordHash is not null,
                share.AllowExport,
                d.UpdatedAtUtc,
                share.ExpiresAtUtc));
        }).RequireRateLimiting("api");

        group.MapPost("/{token}/unlock", async (
            string token,
            UnlockShareRequest request,
            CadCloudDbContext db,
            JwtTokenService jwt,
            CancellationToken ct) =>
        {
            var (share, error) = await ResolveActiveShareAsync(db, token, ct);
            if (error is not null)
                return error;

            if (share!.PasswordHash is not null &&
                !PasswordHasher.Verify(request.Password ?? string.Empty, share.PasswordHash))
            {
                return Error(StatusCodes.Status401Unauthorized, "invalid_share_password", "Incorrect share password.");
            }

            var (accessToken, expiresAt) = jwt.IssueShareToken(share.Id, share.DrawingId);
            return Results.Ok(new UnlockShareResponse(accessToken, expiresAt));
        }).RequireRateLimiting("auth");

        group.MapGet("/{token}/scene", async (
            string token,
            HttpContext http,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadSceneService sceneService,
            JwtTokenService jwt,
            CancellationToken ct) =>
        {
            var (share, error) = await ResolveAuthorizedShareAsync(db, http, jwt, token, ct);
            if (error is not null)
                return error;

            var bytes = await blobStore.TryReadBlobAsync(share!.Drawing.CurrentBlobSha256, ct);
            if (bytes is null)
                return Error(StatusCodes.Status500InternalServerError, "blob_missing", "Stored drawing content could not be found.");

            share.ViewCount++;
            share.LastAccessedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);

            var scene = await sceneService.ExtractSceneAsync(
                bytes,
                share.DrawingId,
                share.WorkspaceId,
                share.Drawing.Name,
                share.Drawing.CurrentVersion,
                canEdit: false,
                ct);
            return Results.Ok(scene);
        }).RequireRateLimiting("api");

        group.MapGet("/{token}/comments", async (
            string token,
            HttpContext http,
            CadCloudDbContext db,
            JwtTokenService jwt,
            CancellationToken ct) =>
        {
            var (share, error) = await ResolveAuthorizedShareAsync(db, http, jwt, token, ct);
            if (error is not null)
                return error;

            var comments = await db.DrawingComments
                .AsNoTracking()
                .Where(c => c.DrawingId == share!.DrawingId)
                .ToListAsync(ct);

            return Results.Ok(comments.OrderBy(c => c.CreatedAtUtc).Select(ToCommentDto).ToList());
        }).RequireRateLimiting("api");

        group.MapGet("/{token}/thumbnail", async (
            string token,
            int? width,
            int? height,
            string? theme,
            HttpContext http,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadRenderService renderService,
            JwtTokenService jwt,
            CancellationToken ct) =>
        {
            var (share, error) = await ResolveAuthorizedShareAsync(db, http, jwt, token, ct);
            if (error is not null)
                return error;

            var w = Math.Clamp(width ?? 640, 64, 2048);
            var h = Math.Clamp(height ?? 400, 64, 2048);
            var darkTheme = !string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
            var etag = $"\"pub-thumb-{share!.Drawing.CurrentBlobSha256[..16]}-{w}x{h}-{(darkTheme ? "d" : "l")}\"";
            if (string.Equals(http.Request.Headers.IfNoneMatch.ToString(), etag, StringComparison.Ordinal))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            var bytes = await blobStore.TryReadBlobAsync(share.Drawing.CurrentBlobSha256, ct);
            if (bytes is null)
                return Error(StatusCodes.Status500InternalServerError, "blob_missing", "Stored drawing content could not be found.");

            var png = await renderService.RenderThumbnailPngAsync(bytes, share.Drawing.CurrentBlobSha256, w, h, darkTheme, ct);
            http.Response.Headers.ETag = etag;
            http.Response.Headers.CacheControl = share.PasswordHash is null ? "public, max-age=3600" : "private, max-age=300";
            return Results.File(png, "image/png");
        }).RequireRateLimiting("api");

        group.MapGet("/{token}/export/{format}", async (
            string token,
            string format,
            int? width,
            int? height,
            string? theme,
            HttpContext http,
            CadCloudDbContext db,
            ICadBlobStore blobStore,
            ServerCadRenderService renderService,
            JwtTokenService jwt,
            CancellationToken ct) =>
        {
            var (share, error) = await ResolveAuthorizedShareAsync(db, http, jwt, token, ct);
            if (error is not null)
                return error;

            if (!share!.AllowExport)
                return Error(StatusCodes.Status403Forbidden, "export_disabled", "Downloading and exporting is disabled for this share link.");

            if (!Enum.TryParse<CloudExportFormat>(format, ignoreCase: true, out var parsedFormat))
                return Error(StatusCodes.Status400BadRequest, "unsupported_format", $"Unsupported export format '{format}'.");

            var bytes = await blobStore.TryReadBlobAsync(share.Drawing.CurrentBlobSha256, ct);
            if (bytes is null)
                return Error(StatusCodes.Status500InternalServerError, "blob_missing", "Stored drawing content could not be found.");

            var darkTheme = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase);
            var (exportedBytes, contentType, fileName) = await renderService.ExportAsync(
                bytes,
                share.Drawing.Name,
                parsedFormat,
                width ?? 1600,
                height ?? 1000,
                darkTheme,
                ct);
            return Results.File(exportedBytes, contentType, fileName);
        }).RequireRateLimiting("export");
    }

    private static async Task<(DrawingShareLinkEntity? Share, IResult? Error)> ResolveActiveShareAsync(
        CadCloudDbContext db,
        string token,
        CancellationToken ct)
    {
        var share = await db.DrawingShareLinks
            .Include(s => s.Drawing)
            .ThenInclude(d => d.Workspace)
            .FirstOrDefaultAsync(s => s.Token == token, ct);
        if (share is null || share.RevokedAtUtc is not null)
            return (null, Error(StatusCodes.Status404NotFound, "share_not_found", "Share link not found or has been revoked."));
        if (share.ExpiresAtUtc is { } exp && exp <= DateTimeOffset.UtcNow)
            return (null, Error(StatusCodes.Status410Gone, "share_expired", "Share link has expired."));
        return (share, null);
    }

    private static async Task<(DrawingShareLinkEntity? Share, IResult? Error)> ResolveAuthorizedShareAsync(
        CadCloudDbContext db,
        HttpContext http,
        JwtTokenService jwt,
        string token,
        CancellationToken ct)
    {
        var (share, error) = await ResolveActiveShareAsync(db, token, ct);
        if (error is not null)
            return (null, error);

        if (share!.PasswordHash is not null)
        {
            var shareAccessToken = http.Request.Headers["X-Share-Token"].FirstOrDefault()
                                   ?? http.Request.Query["shareToken"].FirstOrDefault();
            var rawPassword = http.Request.Headers["X-Share-Password"].FirstOrDefault();
            var tokenValid = jwt.TryValidateShareToken(shareAccessToken, share.Id, share.DrawingId);
            var passwordValid = !string.IsNullOrEmpty(rawPassword) && PasswordHasher.Verify(rawPassword, share.PasswordHash);
            if (!tokenValid && !passwordValid)
            {
                return (null, Error(
                    StatusCodes.Status401Unauthorized,
                    "share_password_required",
                    "This share link is password-protected. Unlock it first."));
            }
        }

        return (share, null);
    }

    private static Task<WorkspaceRole?> GetRoleAsync(
        CadCloudDbContext db,
        ClaimsPrincipal principal,
        Guid workspaceId,
        CancellationToken ct) =>
        CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);

    private static WorkspaceApiKeyDto ToApiKeyDto(WorkspaceApiKeyEntity entity) => new(
        entity.Id,
        entity.WorkspaceId,
        entity.Name,
        entity.KeyPrefix,
        entity.Role,
        entity.CreatedAtUtc,
        entity.ExpiresAtUtc,
        entity.LastUsedAtUtc,
        entity.CreatedByName);

    private static DrawingCommentDto ToCommentDto(DrawingCommentEntity c) => new(
        c.Id,
        c.DrawingId,
        c.AuthorUserId,
        c.AuthorName,
        c.Body,
        c.WorldX,
        c.WorldY,
        c.IsResolved,
        c.ResolvedByName,
        c.CreatedAtUtc,
        c.UpdatedAtUtc);

    private static WorkspaceInvitationDto ToInvitationDto(WorkspaceInvitationEntity inv, string workspaceName) => new(
        inv.Id,
        inv.WorkspaceId,
        workspaceName,
        inv.Email,
        inv.Role,
        inv.Token,
        inv.CreatedAtUtc,
        inv.ExpiresAtUtc,
        inv.InvitedByName,
        inv.AcceptedAtUtc);

    private static DrawingShareLinkDto ToShareDto(DrawingShareLinkEntity share) => new(
        share.Id,
        share.DrawingId,
        share.Token,
        $"/s/{share.Token}",
        share.Label,
        share.PasswordHash is not null,
        share.AllowExport,
        share.ViewCount,
        share.CreatedAtUtc,
        share.ExpiresAtUtc,
        share.LastAccessedAtUtc,
        share.CreatedByName);

    private static IResult Error(int statusCode, string code, string message) =>
        Results.Json(new CloudApiErrorDto(code, message), statusCode: statusCode);
}
