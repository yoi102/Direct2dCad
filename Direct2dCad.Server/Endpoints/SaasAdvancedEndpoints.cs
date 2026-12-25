using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Server.AI;
using Direct2dCad.Server.Configuration;
using Direct2dCad.Server.Data;
using Direct2dCad.Server.Security;
using Direct2dCad.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Direct2dCad.Server.Endpoints;

/// <summary>
/// Maps advanced SaaS &amp; AI endpoints:
/// - Forgot / Reset Password (with SMTP or dev outbox token)
/// - Drawing Recycle Bin (list trash, restore, permanent delete)
/// - Billing Checkout, Invoice History, and HMAC-verified Stripe-compatible Webhook
/// - Workspace AI BYOK Settings, AI CAD Copilot Chat/Vision, DRC Audit, and Engineering BOM
/// </summary>
public static class SaasAdvancedEndpoints
{
    public static WebApplication MapSaasAdvancedEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1");
        MapPasswordResetEndpoints(api.MapGroup("/auth"));
        MapRecycleBinEndpoints(api.MapGroup("/workspaces/{workspaceId:guid}/drawings").RequireAuthorization().RequireRateLimiting("api"));
        MapBillingEndpoints(api);
        MapAiEndpoints(api);
        return app;
    }

    private static void MapPasswordResetEndpoints(RouteGroupBuilder auth)
    {
        auth.MapPost("/forgot-password", async (
            ForgotPasswordRequest request,
            HttpContext http,
            CadCloudDbContext db,
            CloudEmailSender emailSender,
            CancellationToken ct) =>
        {
            var normalized = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(normalized) || !normalized.Contains('@'))
                return Err(StatusCodes.Status400BadRequest, "invalid_email", "A valid email address is required.");

            var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalized, ct);
            if (user is null)
            {
                // Always return 200 to prevent account enumeration.
                return Results.Ok(new ForgotPasswordResponse(Sent: true, DevResetToken: null));
            }

            var rawToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            var hash = JwtTokenService.HashToken(rawToken);
            var now = DateTimeOffset.UtcNow;

            db.PasswordResetTokens.Add(new PasswordResetTokenEntity
            {
                UserId = user.Id,
                TokenHash = hash,
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(30)
            });
            WorkspaceGovernance.RecordAudit(
                db, http, null, user.Id, user.Email,
                "auth.password_reset_requested", "User", user.Id.ToString("D"),
                "Requested password reset token");
            await db.SaveChangesAsync(ct);

            var sentViaSmtp = await emailSender.SendAsync(
                user.Email,
                "Direct2dCad Cloud — Password Reset",
                $"Use this one-time password reset token (valid 30 minutes): {rawToken}",
                ct);

            return Results.Ok(new ForgotPasswordResponse(
                Sent: true,
                DevResetToken: sentViaSmtp ? null : rawToken));
        }).AllowAnonymous().RequireRateLimiting("auth");

        auth.MapPost("/reset-password", async (
            ResetPasswordRequest request,
            HttpContext http,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var rawToken = (request.Token ?? string.Empty).Trim();
            var newPassword = request.NewPassword ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawToken))
                return Err(StatusCodes.Status400BadRequest, "invalid_token", "Reset token is required.");
            if (newPassword.Length < 6)
                return Err(StatusCodes.Status400BadRequest, "weak_password", "New password must be at least 6 characters long.");

            var hash = JwtTokenService.HashToken(rawToken);
            var now = DateTimeOffset.UtcNow;
            var tokenEntity = await db.PasswordResetTokens
                .Include(t => t.User)
                .FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
            if (tokenEntity is null || tokenEntity.UsedAtUtc is not null || tokenEntity.ExpiresAtUtc <= now)
                return Err(StatusCodes.Status400BadRequest, "invalid_reset_token", "Password reset token is invalid or expired.");

            tokenEntity.UsedAtUtc = now;
            tokenEntity.User.PasswordHash = PasswordHasher.Hash(newPassword);

            var activeRefresh = await db.RefreshTokens
                .Where(t => t.UserId == tokenEntity.UserId && t.RevokedAtUtc == null)
                .ToListAsync(ct);
            foreach (var rt in activeRefresh)
                rt.RevokedAtUtc = now;

            WorkspaceGovernance.RecordAudit(
                db, http, null, tokenEntity.UserId, tokenEntity.User.Email,
                "auth.password_reset_completed", "User", tokenEntity.UserId.ToString("D"),
                "Completed password reset and revoked all active sessions");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("auth");
    }

    private static void MapRecycleBinEndpoints(RouteGroupBuilder drawings)
    {
        drawings.MapGet("/trash", async (
            Guid workspaceId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            IOptions<CloudServerOptions> options,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Err(StatusCodes.Status403Forbidden, "forbidden", "Access denied to this workspace.");

            var retention = Math.Max(1, options.Value.RecycleBinRetentionDays);
            var deleted = await db.Drawings
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(d => d.WorkspaceId == workspaceId && d.DeletedAtUtc != null)
                .ToListAsync(ct);

            var result = deleted
                .OrderByDescending(d => d.DeletedAtUtc)
                .Select(d => new DeletedDrawingSummaryDto(
                    d.Id,
                    d.WorkspaceId,
                    d.Name,
                    d.Description,
                    d.CurrentVersion,
                    d.EntityCount,
                    d.SizeBytes,
                    d.DeletedAtUtc!.Value,
                    d.DeletedAtUtc!.Value.AddDays(retention),
                    d.DeletedByName ?? d.UpdatedByName))
                .ToList();

            return Results.Ok(result);
        });

        drawings.MapPost("/{drawingId:guid}/restore-trash", async (
            Guid workspaceId,
            Guid drawingId,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Err(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required to restore drawings.");

            var drawing = await db.Drawings
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId && d.DeletedAtUtc != null, ct);
            if (drawing is null)
                return Err(StatusCodes.Status404NotFound, "drawing_not_found", "Deleted drawing not found in Recycle Bin.");

            var ws = await db.Workspaces.AsNoTracking().FirstAsync(w => w.Id == workspaceId, ct);
            var activeSizes = await db.Drawings.AsNoTracking()
                .Where(d => d.WorkspaceId == workspaceId)
                .Select(d => d.SizeBytes)
                .ToListAsync(ct);
            if (activeSizes.Count >= ws.MaxDrawings)
                return Err(StatusCodes.Status402PaymentRequired, "quota_exceeded", $"Workspace drawing limit ({ws.MaxDrawings}) reached.");
            if (activeSizes.Sum() + drawing.SizeBytes > ws.MaxStorageBytes)
                return Err(StatusCodes.Status402PaymentRequired, "quota_exceeded", "Workspace storage quota exceeded.");

            drawing.DeletedAtUtc = null;
            drawing.DeletedByName = null;
            drawing.UpdatedAtUtc = DateTimeOffset.UtcNow;

            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, principal.GetUserId(), principal.GetEmail(),
                "drawing.restored_trash", "Drawing", drawing.Id.ToString("D"),
                $"Restored drawing '{drawing.Name}' from Recycle Bin");
            await db.SaveChangesAsync(ct);

            return Results.Ok(new DrawingSummaryDto(
                drawing.Id, drawing.WorkspaceId, drawing.Name, drawing.Description,
                drawing.CurrentVersion, drawing.SizeBytes, drawing.EntityCount,
                drawing.CreatedAtUtc, drawing.UpdatedAtUtc, drawing.UpdatedByName, null,
                $"/api/v1/workspaces/{workspaceId:D}/drawings/{drawing.Id:D}/thumbnail?v={drawing.CurrentVersion}"));
        });

        drawings.MapDelete("/{drawingId:guid}/permanent", async (
            Guid workspaceId,
            Guid drawingId,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role is null || role < WorkspaceRole.Editor)
                return Err(StatusCodes.Status403Forbidden, "editor_required", "Editor or Owner permissions are required.");

            var drawing = await db.Drawings
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (drawing is null)
                return Err(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var name = drawing.Name;
            db.Drawings.Remove(drawing);
            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, principal.GetUserId(), principal.GetEmail(),
                "drawing.purged", "Drawing", drawingId.ToString("D"),
                $"Permanently deleted drawing '{name}'");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static void MapBillingEndpoints(RouteGroupBuilder api)
    {
        var wsBilling = api.MapGroup("/workspaces/{workspaceId:guid}/billing").RequireAuthorization().RequireRateLimiting("api");

        wsBilling.MapPost("/checkout", async (
            Guid workspaceId,
            CreateCheckoutRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            IOptions<CloudServerOptions> options,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role != WorkspaceRole.Owner)
                return Err(StatusCodes.Status403Forbidden, "owner_required", "Only workspace Owners can manage billing.");

            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (ws is null)
                return Err(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var amountCents = request.TargetPlan switch
            {
                WorkspacePlanTier.Pro => 1900L,
                WorkspacePlanTier.Team => 4900L,
                WorkspacePlanTier.Enterprise => 19900L,
                _ => 0L
            };
            var sessionId = "cs_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            var simulated = string.IsNullOrWhiteSpace(options.Value.StripeWebhookSecret);

            if (simulated)
            {
                WorkspaceGovernance.ApplyPlanQuotas(ws, request.TargetPlan, options.Value);
                db.BillingEvents.Add(new BillingEventEntity
                {
                    WorkspaceId = workspaceId,
                    ExternalEventId = sessionId,
                    EventType = "checkout.session.completed",
                    PlanTier = request.TargetPlan,
                    AmountCents = amountCents,
                    Currency = "USD",
                    Status = "paid",
                    Summary = $"Subscribed to {request.TargetPlan} plan (${amountCents / 100.0:F2}/mo)",
                    CreatedAtUtc = DateTimeOffset.UtcNow
                });
                WorkspaceGovernance.RecordAudit(
                    db, http, workspaceId, principal.GetUserId(), principal.GetEmail(),
                    "billing.plan_upgraded", "Workspace", workspaceId.ToString("D"),
                    $"Completed checkout for {request.TargetPlan} plan");
                await db.SaveChangesAsync(ct);
            }

            var url = request.SuccessUrl ?? $"/billing/complete?session={sessionId}";
            return Results.Ok(new CheckoutSessionDto(sessionId, url, request.TargetPlan, "USD", amountCents, simulated));
        });

        wsBilling.MapGet("/events", async (
            Guid workspaceId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Err(StatusCodes.Status403Forbidden, "forbidden", "Access denied to this workspace.");

            var items = await db.BillingEvents.AsNoTracking()
                .Where(b => b.WorkspaceId == workspaceId)
                .ToListAsync(ct);

            return Results.Ok(items
                .OrderByDescending(b => b.CreatedAtUtc)
                .Take(50)
                .Select(b => new BillingEventDto(b.Id, b.EventType, b.PlanTier, b.AmountCents, b.Currency, b.Status, b.Summary, b.CreatedAtUtc))
                .ToList());
        });

        // Stripe-compatible HMAC-SHA256 verified billing webhook
        api.MapPost("/billing/webhook", async (
            HttpContext http,
            CadCloudDbContext db,
            IOptions<CloudServerOptions> options,
            CancellationToken ct) =>
        {
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var payload = await reader.ReadToEndAsync(ct);

            var secret = options.Value.StripeWebhookSecret;
            if (!string.IsNullOrWhiteSpace(secret))
            {
                var sigHeader = http.Request.Headers["Stripe-Signature"].ToString();
                if (!VerifyStripeSignature(payload, sigHeader, secret))
                    return Err(StatusCodes.Status401Unauthorized, "invalid_signature", "Webhook signature verification failed.");
            }

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var eventId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
            var eventType = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "checkout.session.completed" : "checkout.session.completed";
            var wsIdStr = root.TryGetProperty("workspaceId", out var wsEl) ? wsEl.GetString() : null;
            var planStr = root.TryGetProperty("planTier", out var plEl) ? plEl.GetString() : null;
            var amount = root.TryGetProperty("amountCents", out var amtEl) && amtEl.TryGetInt64(out var a) ? a : 0L;

            if (!Guid.TryParse(wsIdStr, out var workspaceId) ||
                !Enum.TryParse<WorkspacePlanTier>(planStr, ignoreCase: true, out var targetPlan))
            {
                return Err(StatusCodes.Status400BadRequest, "invalid_webhook_payload", "Expected workspaceId and planTier in webhook body.");
            }

            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (ws is null)
                return Err(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var duplicate = await db.BillingEvents.AsNoTracking().AnyAsync(b => b.ExternalEventId == eventId, ct);
            if (!duplicate)
            {
                WorkspaceGovernance.ApplyPlanQuotas(ws, targetPlan, options.Value);
                db.BillingEvents.Add(new BillingEventEntity
                {
                    WorkspaceId = workspaceId,
                    ExternalEventId = eventId,
                    EventType = eventType,
                    PlanTier = targetPlan,
                    AmountCents = amount,
                    Currency = "USD",
                    Status = "paid",
                    Summary = $"Webhook {eventType}: switched to {targetPlan}",
                    CreatedAtUtc = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(ct);
            }

            return Results.Ok(new { received = true, eventId });
        }).AllowAnonymous();
    }

    private static void MapAiEndpoints(RouteGroupBuilder api)
    {
        var wsAi = api.MapGroup("/workspaces/{workspaceId:guid}/ai").RequireAuthorization().RequireRateLimiting("api");

        wsAi.MapGet("/settings", async (
            Guid workspaceId,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CadAiCopilotService aiService,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Err(StatusCodes.Status403Forbidden, "forbidden", "Access denied to this workspace.");

            var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (ws is null)
                return Err(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var dto = await aiService.GetSettingsAsync(db, ws, ct);
            return Results.Ok(dto);
        });

        wsAi.MapPut("/settings", async (
            Guid workspaceId,
            UpdateWorkspaceAiSettingsRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CadAiCopilotService aiService,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role != WorkspaceRole.Owner)
                return Err(StatusCodes.Status403Forbidden, "owner_required", "Only workspace Owners can configure AI provider settings.");

            var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (ws is null)
                return Err(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var provider = string.IsNullOrWhiteSpace(request.Provider) ? "builtin" : request.Provider.Trim().ToLowerInvariant();
            var preset = CadAiCopilotService.GetProviderPreset(provider);
            var existing = await db.WorkspaceAiConfigs.FirstOrDefaultAsync(c => c.WorkspaceId == workspaceId, ct);
            if (existing is null)
            {
                existing = new WorkspaceAiConfigEntity { WorkspaceId = workspaceId };
                db.WorkspaceAiConfigs.Add(existing);
            }

            existing.Provider = provider;
            existing.Endpoint = string.IsNullOrWhiteSpace(request.Endpoint) ? preset.Endpoint : request.Endpoint.Trim();
            existing.Model = string.IsNullOrWhiteSpace(request.Model) ? preset.Model : request.Model.Trim();
            if (request.ClearApiKey)
                existing.ApiKey = null;
            else if (!string.IsNullOrWhiteSpace(request.ApiKey))
                existing.ApiKey = request.ApiKey.Trim();
            existing.UpdatedAtUtc = DateTimeOffset.UtcNow;

            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, principal.GetUserId(), principal.GetEmail(),
                "ai.settings_updated", "Workspace", workspaceId.ToString("D"),
                $"Updated workspace AI provider to {existing.Provider} ({existing.Model})");
            await db.SaveChangesAsync(ct);

            var updated = await aiService.GetSettingsAsync(db, ws, ct);
            return Results.Ok(updated);
        });

        var drawingAi = api.MapGroup("/workspaces/{workspaceId:guid}/drawings/{drawingId:guid}/ai")
            .RequireAuthorization()
            .RequireRateLimiting("api");

        drawingAi.MapPost("/chat", async (
            Guid workspaceId,
            Guid drawingId,
            CadAiChatRequest request,
            HttpContext http,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CadAiCopilotService aiService,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Err(StatusCodes.Status403Forbidden, "forbidden", "Access denied to this workspace.");

            var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, ct);
            if (ws is null)
                return Err(StatusCodes.Status404NotFound, "workspace_not_found", "Workspace not found.");

            var exists = await db.Drawings.AsNoTracking().AnyAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (!exists)
                return Err(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            var (resp, errCode, errMsg, errStatus) = await aiService.ChatAsync(
                db, ws, principal.GetUserId(), drawingId, role >= WorkspaceRole.Editor, request, ct);
            if (resp is null)
                return Err(errStatus, errCode ?? "ai_error", errMsg ?? "AI request failed.");

            WorkspaceGovernance.RecordAudit(
                db, http, workspaceId, principal.GetUserId(), principal.GetEmail(),
                "ai.chat", "Drawing", drawingId.ToString("D"),
                $"AI Copilot ({resp.ProviderUsed}): {resp.ToolReceipts.Count} tool call(s)");
            await db.SaveChangesAsync(ct);
            return Results.Ok(resp);
        });

        drawingAi.MapPost("/audit", async (
            Guid workspaceId,
            Guid drawingId,
            CadAuditRequest request,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CadAiCopilotService aiService,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Err(StatusCodes.Status403Forbidden, "forbidden", "Access denied to this workspace.");

            var exists = await db.Drawings.AsNoTracking().AnyAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (!exists)
                return Err(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            return Results.Ok(aiService.RunAudit(request));
        });

        drawingAi.MapPost("/bom", async (
            Guid workspaceId,
            Guid drawingId,
            CadAuditRequest request,
            ClaimsPrincipal principal,
            CadCloudDbContext db,
            CadAiCopilotService aiService,
            CancellationToken ct) =>
        {
            var role = await CloudApiEndpoints.ResolveWorkspaceRoleAsync(db, principal, workspaceId, ct);
            if (role is null)
                return Err(StatusCodes.Status403Forbidden, "forbidden", "Access denied to this workspace.");

            var exists = await db.Drawings.AsNoTracking().AnyAsync(d => d.Id == drawingId && d.WorkspaceId == workspaceId, ct);
            if (!exists)
                return Err(StatusCodes.Status404NotFound, "drawing_not_found", "Drawing not found.");

            return Results.Ok(aiService.ComputeBom(request));
        });
    }

    internal static bool VerifyStripeSignature(string payload, string sigHeader, string secret)
    {
        if (string.IsNullOrWhiteSpace(sigHeader))
            return false;
        string? timestamp = null;
        string? sigV1 = null;
        foreach (var part in sigHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "t") timestamp = kv[1];
            else if (kv[0] == "v1") sigV1 = kv[1];
        }
        if (string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(sigV1))
            return false;

        var signedPayload = $"{timestamp}.{payload}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(signedPayload)));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(sigV1.ToLowerInvariant()));
    }

    private static IResult Err(int statusCode, string code, string message) =>
        Results.Json(new CloudApiErrorDto(code, message), statusCode: statusCode);
}
