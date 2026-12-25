using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.Server.Storage;
using Microsoft.Data.Sqlite;

namespace Direct2dCad.Server.Tests;

public sealed class SaasPlatformIntegrationTests
{
    [Fact]
    public async Task RefreshTokenRotationReplayDetectionAndLogoutWork()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var reg = await api.RegisterAsync(new RegisterRequest("token@saas.test", "TokenUser", "secret123"));
        Assert.False(string.IsNullOrWhiteSpace(reg.RefreshToken));
        Assert.NotNull(reg.RefreshExpiresAtUtc);

        var token1 = reg.RefreshToken!;
        var rotated = await api.RefreshTokenAsync(token1);
        Assert.False(string.IsNullOrWhiteSpace(rotated.AccessToken));
        Assert.False(string.IsNullOrWhiteSpace(rotated.RefreshToken));
        Assert.NotEqual(token1, rotated.RefreshToken);
        var token2 = rotated.RefreshToken!;

        // Replaying the already-rotated token1 triggers replay protection and revokes all active tokens (including token2).
        var replay = await Assert.ThrowsAsync<CloudApiException>(() => api.RefreshTokenAsync(token1));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal("refresh_token_revoked", replay.ErrorCode);

        var revokedAfterReplay = await Assert.ThrowsAsync<CloudApiException>(() => api.RefreshTokenAsync(token2));
        Assert.Equal(HttpStatusCode.Unauthorized, revokedAfterReplay.StatusCode);

        // Fresh login issues a new token that logout(revokeAll: true) invalidates cleanly.
        var fresh = await api.LoginAsync(new LoginRequest("token@saas.test", "secret123"));
        Assert.False(string.IsNullOrWhiteSpace(fresh.RefreshToken));
        await api.LogoutAsync(fresh.RefreshToken, revokeAll: true);

        var afterLogout = await Assert.ThrowsAsync<CloudApiException>(() => api.RefreshTokenAsync(fresh.RefreshToken!));
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    [Fact]
    public async Task WorkspaceQuotasEnforceLimitsAndPlanUpgradeUnlocksCapacity()
    {
        using var server = new CloudTestServer(extraConfig: new Dictionary<string, string?>
        {
            ["CadCloud:FreeMaxDrawings"] = "2",
            ["CadCloud:FreeMaxMembers"] = "2",
            ["CadCloud:FreeMaxShareLinks"] = "1"
        });
        using var owner = server.CreateApiClient();
        using var teammate1 = server.CreateApiClient();
        using var teammate2 = server.CreateApiClient();

        var ownerAuth = await owner.RegisterAsync(new RegisterRequest("quota-owner@saas.test", "Owner", "secret123"));
        await teammate1.RegisterAsync(new RegisterRequest("quota-m1@saas.test", "Member1", "secret123"));
        await teammate2.RegisterAsync(new RegisterRequest("quota-m2@saas.test", "Member2", "secret123"));
        var wsId = ownerAuth.Workspaces[0].Id;

        var d1 = await owner.CreateDrawingAsync(wsId, new CreateDrawingRequest("Drawing-1"));
        await owner.CreateDrawingAsync(wsId, new CreateDrawingRequest("Drawing-2"));

        // 3rd drawing hits Free drawing quota (402 PaymentRequired / quota_exceeded).
        var thirdDrawing = await Assert.ThrowsAsync<CloudApiException>(() =>
            owner.CreateDrawingAsync(wsId, new CreateDrawingRequest("Drawing-3")));
        Assert.Equal(HttpStatusCode.PaymentRequired, thirdDrawing.StatusCode);
        Assert.Equal("quota_exceeded", thirdDrawing.ErrorCode);

        // 2nd share link hits Free share quota.
        await owner.CreateShareLinkAsync(wsId, d1.Id, new CreateShareLinkRequest("Share-1"));
        var secondShare = await Assert.ThrowsAsync<CloudApiException>(() =>
            owner.CreateShareLinkAsync(wsId, d1.Id, new CreateShareLinkRequest("Share-2")));
        Assert.Equal(HttpStatusCode.PaymentRequired, secondShare.StatusCode);

        // 2nd invited member hits Free member quota (owner + m1 = 2).
        await owner.AddOrUpdateMemberAsync(wsId, new AddWorkspaceMemberRequest("quota-m1@saas.test", WorkspaceRole.Editor));
        var thirdMember = await Assert.ThrowsAsync<CloudApiException>(() =>
            owner.AddOrUpdateMemberAsync(wsId, new AddWorkspaceMemberRequest("quota-m2@saas.test", WorkspaceRole.Viewer)));
        Assert.Equal(HttpStatusCode.PaymentRequired, thirdMember.StatusCode);

        // Non-owner cannot upgrade plan.
        var nonOwnerUpgrade = await Assert.ThrowsAsync<CloudApiException>(() =>
            teammate1.UpdateWorkspacePlanAsync(wsId, WorkspacePlanTier.Pro));
        Assert.Equal(HttpStatusCode.Forbidden, nonOwnerUpgrade.StatusCode);

        // Owner upgrades to Pro -> quotas expand and previously blocked actions now succeed.
        var upgraded = await owner.UpdateWorkspacePlanAsync(wsId, WorkspacePlanTier.Pro);
        Assert.Equal(WorkspacePlanTier.Pro, upgraded.PlanTier);
        Assert.Equal(500, upgraded.MaxDrawings);
        Assert.Equal(2, upgraded.DrawingCount);
        Assert.Equal(2, upgraded.MemberCount);
        Assert.Equal(1, upgraded.ActiveShareLinkCount);

        var d3 = await owner.CreateDrawingAsync(wsId, new CreateDrawingRequest("Drawing-3"));
        Assert.Equal("Drawing-3", d3.Name);
        var share2 = await owner.CreateShareLinkAsync(wsId, d1.Id, new CreateShareLinkRequest("Share-2"));
        Assert.False(string.IsNullOrWhiteSpace(share2.Token));
        await owner.AddOrUpdateMemberAsync(wsId, new AddWorkspaceMemberRequest("quota-m2@saas.test", WorkspaceRole.Viewer));
    }

    [Fact]
    public async Task InvitationsAndMemberRoleGovernanceWorkEndToEnd()
    {
        using var server = new CloudTestServer();
        using var owner = server.CreateApiClient();
        using var invitee = server.CreateApiClient();
        using var stranger = server.CreateApiClient();

        var ownerAuth = await owner.RegisterAsync(new RegisterRequest("inv-owner@saas.test", "Owner", "secret123"));
        var inviteeAuth = await invitee.RegisterAsync(new RegisterRequest("inv-user@saas.test", "Invitee", "secret123"));
        await stranger.RegisterAsync(new RegisterRequest("stranger@saas.test", "Stranger", "secret123"));
        var wsId = ownerAuth.Workspaces[0].Id;

        var inv = await owner.CreateInvitationAsync(wsId, new CreateInvitationRequest("inv-user@saas.test", WorkspaceRole.Editor));
        Assert.False(string.IsNullOrWhiteSpace(inv.Token));
        Assert.Equal(WorkspaceRole.Editor, inv.Role);

        var pending = await owner.ListInvitationsAsync(wsId);
        Assert.Single(pending);

        // Wrong user email cannot accept another person's invitation.
        var wrongUser = await Assert.ThrowsAsync<CloudApiException>(() => stranger.AcceptInvitationAsync(inv.Token));
        Assert.Equal(HttpStatusCode.Forbidden, wrongUser.StatusCode);
        Assert.Equal("invitation_email_mismatch", wrongUser.ErrorCode);

        // Invitee accepts -> joins workspace as Editor.
        var joined = await invitee.AcceptInvitationAsync(inv.Token);
        Assert.Equal(wsId, joined.Id);
        Assert.Equal(WorkspaceRole.Editor, joined.Role);

        // Cannot demote or remove the last owner.
        var demoteLastOwner = await Assert.ThrowsAsync<CloudApiException>(() =>
            owner.UpdateMemberRoleAsync(wsId, ownerAuth.User.Id, WorkspaceRole.Editor));
        Assert.Equal(HttpStatusCode.Conflict, demoteLastOwner.StatusCode);
        Assert.Equal("last_owner", demoteLastOwner.ErrorCode);

        // Update invitee role to Viewer, then remove.
        var updated = await owner.UpdateMemberRoleAsync(wsId, inviteeAuth.User.Id, WorkspaceRole.Viewer);
        Assert.Equal(WorkspaceRole.Viewer, updated.Role);

        await owner.RemoveMemberAsync(wsId, inviteeAuth.User.Id);
        var remaining = await owner.ListMembersAsync(wsId);
        Assert.Single(remaining);

        // Revoked invitation cannot be accepted.
        var inv2 = await owner.CreateInvitationAsync(wsId, new CreateInvitationRequest("inv-user@saas.test", WorkspaceRole.Viewer));
        await owner.RevokeInvitationAsync(wsId, inv2.Id);
        var revoked = await Assert.ThrowsAsync<CloudApiException>(() => invitee.AcceptInvitationAsync(inv2.Token));
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
    }

    [Fact]
    public async Task ShareLinksSupportPublicAndPasswordProtectedAnonymousViewAndExportControls()
    {
        using var server = new CloudTestServer();
        using var owner = server.CreateApiClient();
        using var anon = server.CreateApiClient();

        var ownerAuth = await owner.RegisterAsync(new RegisterRequest("share@saas.test", "Sharer", "secret123"));
        var wsId = ownerAuth.Workspaces[0].Id;
        var drawing = await owner.CreateDrawingAsync(wsId, new CreateDrawingRequest("SharedBracket"));
        var bytes = await CloudTestServer.CreateSampleD2cadBytesAsync(3);
        await owner.UploadDrawingContentAsync(wsId, drawing.Id, bytes, 1, "Initial geometry");

        // 1. Public share link with export enabled.
        var publicShare = await owner.CreateShareLinkAsync(wsId, drawing.Id, new CreateShareLinkRequest("Public Link", Password: null, AllowExport: true));
        Assert.False(publicShare.RequiresPassword);
        Assert.True(publicShare.AllowExport);

        var pubInfo = await anon.GetPublicShareInfoAsync(publicShare.Token);
        Assert.Equal("SharedBracket", pubInfo.DrawingName);
        Assert.False(pubInfo.RequiresPassword);

        var pubScene = await anon.GetPublicShareSceneAsync(publicShare.Token);
        Assert.False(pubScene.CanEdit);
        Assert.True(pubScene.Entities.Count >= 5);

        var pubThumb = await anon.GetPublicShareThumbnailAsync(publicShare.Token);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, pubThumb[..4]);

        var (pubPdf, pdfType, _) = await anon.ExportPublicShareAsync(publicShare.Token, CloudExportFormat.Pdf);
        Assert.Equal("application/pdf", pdfType);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pubPdf, 0, 5));

        // View counter incremented on scene fetch.
        var listed = await owner.ListShareLinksAsync(wsId, drawing.Id);
        Assert.Equal(1, Assert.Single(listed).ViewCount);

        // 2. Password-protected share link with export disabled.
        var secretShare = await owner.CreateShareLinkAsync(wsId, drawing.Id, new CreateShareLinkRequest("Secret Review", Password: "cad-review-42", AllowExport: false));
        Assert.True(secretShare.RequiresPassword);

        var lockedScene = await Assert.ThrowsAsync<CloudApiException>(() => anon.GetPublicShareSceneAsync(secretShare.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, lockedScene.StatusCode);
        Assert.Equal("share_password_required", lockedScene.ErrorCode);

        var badPw = await Assert.ThrowsAsync<CloudApiException>(() => anon.UnlockPublicShareAsync(secretShare.Token, "wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, badPw.StatusCode);

        var unlocked = await anon.UnlockPublicShareAsync(secretShare.Token, "cad-review-42");
        var unlockedScene = await anon.GetPublicShareSceneAsync(secretShare.Token, unlocked.AccessToken);
        Assert.True(unlockedScene.Entities.Count >= 5);

        var exportBlocked = await Assert.ThrowsAsync<CloudApiException>(() =>
            anon.ExportPublicShareAsync(secretShare.Token, CloudExportFormat.Pdf, unlocked.AccessToken));
        Assert.Equal(HttpStatusCode.Forbidden, exportBlocked.StatusCode);
        Assert.Equal("export_disabled", exportBlocked.ErrorCode);

        // 3. Revoked share returns 404.
        await owner.RevokeShareLinkAsync(wsId, drawing.Id, secretShare.Id);
        var afterRevoke = await Assert.ThrowsAsync<CloudApiException>(() => anon.GetPublicShareInfoAsync(secretShare.Token));
        Assert.Equal(HttpStatusCode.NotFound, afterRevoke.StatusCode);
    }

    [Fact]
    public async Task AuditLogsCaptureAndFilterWorkspaceSecurityEvents()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var auth = await api.RegisterAsync(new RegisterRequest("audit@saas.test", "Auditor", "secret123"));
        var wsId = auth.Workspaces[0].Id;

        var drawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("AuditedPlan"));
        await api.CreateShareLinkAsync(wsId, drawing.Id, new CreateShareLinkRequest("External"));
        await api.UpdateWorkspacePlanAsync(wsId, WorkspacePlanTier.Team);

        var allLogs = await api.ListAuditLogsAsync(wsId, limit: 50);
        Assert.Contains(allLogs, l => l.Action == "auth.registered");
        Assert.Contains(allLogs, l => l.Action == "drawing.created");
        Assert.Contains(allLogs, l => l.Action == "share.created");
        Assert.Contains(allLogs, l => l.Action == "workspace.plan_changed");

        var filtered = await api.ListAuditLogsAsync(wsId, limit: 50, action: "share.created");
        Assert.Single(filtered);
        Assert.Equal("audit@saas.test", filtered[0].ActorEmail);
    }

    [Fact]
    public async Task ReadinessSecurityHeadersAndRateLimitingProtectApi()
    {
        using var server = new CloudTestServer(extraConfig: new Dictionary<string, string?>
        {
            ["CadCloud:EnableRateLimiting"] = "true",
            ["CadCloud:AuthRequestsPerMinute"] = "2"
        });
        using var api = server.CreateApiClient();
        using var raw = server.CreateRawHttpClient();

        // Readiness probe verifies DB, blob store, and CAD engine.
        var ready = await api.GetReadinessAsync();
        Assert.Equal("ready", ready.Status);
        Assert.Equal("ok", ready.Checks["database"].Status);
        Assert.Equal("ok", ready.Checks["blobStore"].Status);
        Assert.Equal("ok", ready.Checks["cadEngine"].Status);

        // Security headers are present on responses.
        var capResp = await raw.GetAsync("/api/v1/capabilities");
        Assert.Equal(HttpStatusCode.OK, capResp.StatusCode);
        Assert.Equal("nosniff", capResp.Headers.GetValues("X-Content-Type-Options").First());
        Assert.Equal("SAMEORIGIN", capResp.Headers.GetValues("X-Frame-Options").First());
        Assert.True(capResp.Headers.Contains("Content-Security-Policy"));
        Assert.True(capResp.Headers.Contains("Referrer-Policy"));

        // Auth bucket rate limit (2/min) triggers 429 + Retry-After on the 3rd attempt.
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<CloudApiException>(() =>
                api.LoginAsync(new LoginRequest("nobody@saas.test", "wrongpass")));
        }

        var rateLimited = await Assert.ThrowsAsync<CloudApiException>(() =>
            api.LoginAsync(new LoginRequest("nobody@saas.test", "wrongpass")));
        Assert.Equal(HttpStatusCode.TooManyRequests, rateLimited.StatusCode);
        Assert.Equal("rate_limited", rateLimited.ErrorCode);
    }

    [Fact]
    public async Task CadSceneBridgeRoundTripsEntitiesAndLayersThroughNativeCadDocument()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var auth = await api.RegisterAsync(new RegisterRequest("scene@saas.test", "Drafter", "secret123"));
        var wsId = auth.Workspaces[0].Id;
        var drawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("NativeWebDrawing"));

        var initialScene = await api.GetDrawingSceneAsync(wsId, drawing.Id);
        Assert.True(initialScene.CanEdit);
        Assert.Equal(1, initialScene.Version);
        Assert.NotEmpty(initialScene.Layers);

        var defaultLayer = initialScene.Layers[0];
        var layers = new List<CadSceneLayerDto>
        {
            defaultLayer,
            new(2, "Dimensions", "#FBBF24", 0.18, true, false)
        };
        var entities = new List<CadSceneEntityDto>
        {
            new(-1, "line", defaultLayer.Id, "Axis", "#38BDF8", false, 0.35, X1: 0, Y1: 0, X2: 120, Y2: 0),
            new(-2, "circle", defaultLayer.Id, "Bore", defaultLayer.ColorHex, true, 0.25, Cx: 60, Cy: 40, Radius: 22),
            new(-3, "arc", defaultLayer.Id, "Fillet", defaultLayer.ColorHex, true, 0.25, Cx: 0, Cy: 0, Radius: 30, StartAngle: 0, SweepAngle: Math.PI / 2),
            new(-4, "rectangle", defaultLayer.Id, "Plate", defaultLayer.ColorHex, true, 0.25, X: -20, Y: -15, Width: 160, Height: 90),
            new(-5, "polyline", defaultLayer.Id, "Outline", defaultLayer.ColorHex, true, 0.25, Points: [new(0, 0), new(40, 20), new(80, 10)], Closed: false),
            new(-6, "ellipse", defaultLayer.Id, "Slot", defaultLayer.ColorHex, true, 0.25, Cx: 100, Cy: 45, RadiusX: 18, RadiusY: 10),
            new(-7, "text", 2, "Label", "#FBBF24", true, 0.18, X: 10, Y: 60, Text: "REV-A", TextHeight: 8),
            new(-8, "dimension", 2, "Span", "#FBBF24", true, 0.18, DimKind: "aligned", X1: 0, Y1: 0, X2: 120, Y2: 0, Px: 60, Py: -25)
        };

        var saved = await api.SaveDrawingSceneAsync(wsId, drawing.Id, new SaveCadSceneRequest(1, "Web Canvas commit", layers, entities));
        Assert.Equal(2, saved.Version);
        Assert.Equal(8, saved.EntityCount);

        // Stale version conflict is rejected with 409.
        var conflict = await Assert.ThrowsAsync<CloudApiException>(() =>
            api.SaveDrawingSceneAsync(wsId, drawing.Id, new SaveCadSceneRequest(1, "Stale", layers, entities)));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        // Reloading the scene reconstructs all layers & entities from the saved native .d2cad binary.
        var reloaded = await api.GetDrawingSceneAsync(wsId, drawing.Id);
        Assert.Equal(2, reloaded.Version);
        Assert.Equal(2, reloaded.Layers.Count);
        Assert.Equal(8, reloaded.Entities.Count);
        Assert.Contains(reloaded.Entities, e => e.Kind == "line" && e.X2 == 120);
        Assert.Contains(reloaded.Entities, e => e.Kind == "circle" && e.Radius == 22);
        Assert.Contains(reloaded.Entities, e => e.Kind == "text" && e.Text == "REV-A");
        Assert.Contains(reloaded.Entities, e => e.Kind == "dimension");

        // Saved .d2cad works with headless Skia thumbnail rendering and DXF export.
        var thumb = await api.GetThumbnailAsync(wsId, drawing.Id, 320, 200, darkTheme: true);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, thumb[..4]);

        var (dxfBytes, _, _) = await api.ExportDrawingAsync(wsId, drawing.Id, CloudExportFormat.Dxf);
        var dxfText = Encoding.UTF8.GetString(dxfBytes);
        Assert.Contains("CIRCLE", dxfText);
        Assert.Contains("REV-A", dxfText);
    }

    [Fact]
    public async Task AccountProfilePasswordChangeAndSessionManagementWork()
    {
        using var server = new CloudTestServer();
        using var clientA = server.CreateApiClient();
        using var clientB = server.CreateApiClient();

        var reg = await clientA.RegisterAsync(new RegisterRequest("acct@saas.test", "Original Name", "oldPass123"));
        var loginB = await clientB.LoginAsync(new LoginRequest("acct@saas.test", "oldPass123"));
        Assert.False(string.IsNullOrWhiteSpace(reg.RefreshToken));
        Assert.False(string.IsNullOrWhiteSpace(loginB.RefreshToken));

        // Update display name and confirm persisted via /auth/me.
        var updatedProfile = await clientA.UpdateProfileAsync(new UpdateProfileRequest("Updated Engineer"));
        Assert.Equal("Updated Engineer", updatedProfile.DisplayName);
        var me = await clientA.GetMeAsync();
        Assert.Equal("Updated Engineer", me.User.DisplayName);

        // Two active refresh sessions exist; revoking one invalidates that refresh token.
        var sessions = await clientA.ListSessionsAsync();
        Assert.Equal(2, sessions.Count(s => s.IsActive));
        await clientA.RevokeSessionAsync(sessions[0].Id);
        var afterOneRevoke = await clientA.ListSessionsAsync();
        Assert.Equal(1, afterOneRevoke.Count(s => s.IsActive));

        // Change password rejects wrong current password, succeeds with correct password and revokes sessions.
        var wrongPw = await Assert.ThrowsAsync<CloudApiException>(() =>
            clientA.ChangePasswordAsync(new ChangePasswordRequest("wrongPass", "newStrongPass456", RevokeOtherSessions: true)));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPw.StatusCode);

        await clientA.ChangePasswordAsync(new ChangePasswordRequest("oldPass123", "newStrongPass456", RevokeOtherSessions: true));

        var remainingActive = await clientA.ListSessionsAsync();
        Assert.DoesNotContain(remainingActive, s => s.IsActive);

        // Old password no longer works; new password logs in cleanly.
        var oldLoginFail = await Assert.ThrowsAsync<CloudApiException>(() =>
            clientB.LoginAsync(new LoginRequest("acct@saas.test", "oldPass123")));
        Assert.Equal(HttpStatusCode.Unauthorized, oldLoginFail.StatusCode);

        var newLogin = await clientB.LoginAsync(new LoginRequest("acct@saas.test", "newStrongPass456"));
        Assert.Equal("Updated Engineer", newLogin.User.DisplayName);
    }

    [Fact]
    public async Task WorkspaceRenameAndDrawingRenameDuplicateRespectQuotas()
    {
        using var server = new CloudTestServer(extraConfig: new Dictionary<string, string?>
        {
            ["CadCloud:FreeMaxDrawings"] = "2"
        });
        using var api = server.CreateApiClient();

        var auth = await api.RegisterAsync(new RegisterRequest("rename@saas.test", "Owner", "secret123"));
        var wsId = auth.Workspaces[0].Id;

        var renamedWs = await api.UpdateWorkspaceAsync(wsId, new UpdateWorkspaceRequest("Precision Robotics CAD"));
        Assert.Equal("Precision Robotics CAD", renamedWs.Name);

        var drawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("Bracket-A", "Initial"));
        var bytes = await CloudTestServer.CreateSampleD2cadBytesAsync(2);
        await api.UploadDrawingContentAsync(wsId, drawing.Id, bytes, 1, "Geometry v2");

        var renamedDrawing = await api.UpdateDrawingAsync(wsId, drawing.Id, new UpdateDrawingRequest("Bracket-A-Rev2", "Updated desc"));
        Assert.Equal("Bracket-A-Rev2", renamedDrawing.Name);
        Assert.Equal("Updated desc", renamedDrawing.Description);

        // Duplicate clones latest drawing content & entity count.
        var duplicate = await api.DuplicateDrawingAsync(wsId, drawing.Id, new DuplicateDrawingRequest("Bracket-B"));
        Assert.Equal("Bracket-B", duplicate.Name);
        Assert.Equal(renamedDrawing.EntityCount, duplicate.EntityCount);
        Assert.Equal(1, duplicate.CurrentVersion);

        var dupScene = await api.GetDrawingSceneAsync(wsId, duplicate.Id);
        Assert.Equal(renamedDrawing.EntityCount, dupScene.Entities.Count);

        // Second duplicate hits FreeMaxDrawings=2 quota (402 PaymentRequired).
        var quotaHit = await Assert.ThrowsAsync<CloudApiException>(() =>
            api.DuplicateDrawingAsync(wsId, drawing.Id, new DuplicateDrawingRequest("Bracket-C")));
        Assert.Equal(HttpStatusCode.PaymentRequired, quotaHit.StatusCode);
        Assert.Equal("quota_exceeded", quotaHit.ErrorCode);
    }

    [Fact]
    public async Task WorkspaceScopedApiKeysAuthenticateEnforceIsolationAndRevoke()
    {
        using var server = new CloudTestServer();
        using var owner = server.CreateApiClient();
        using var botClient = server.CreateApiClient();

        var auth = await owner.RegisterAsync(new RegisterRequest("keys@saas.test", "Owner", "secret123"));
        var wsA = auth.Workspaces[0].Id;
        var wsB = (await owner.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace B"))).Id;

        var drawingA = await owner.CreateDrawingAsync(wsA, new CreateDrawingRequest("KeyedDrawing"));
        await owner.CreateDrawingAsync(wsB, new CreateDrawingRequest("SecretWorkspaceBDrawing"));

        // Create a Viewer-scoped key for Workspace A.
        var viewerKey = await owner.CreateApiKeyAsync(wsA, new CreateApiKeyRequest("ReadOnly CI", WorkspaceRole.Viewer, ExpiresInDays: 30));
        Assert.StartsWith("d2dc_", viewerKey.SecretKey);
        Assert.Equal(WorkspaceRole.Viewer, viewerKey.Key.Role);

        botClient.SetApiKey(viewerKey.SecretKey);

        // Allowed: list & read drawings in Workspace A.
        var listA = await botClient.ListDrawingsAsync(wsA);
        Assert.Single(listA);
        Assert.Equal(drawingA.Id, listA[0].Id);

        // Forbidden: Viewer key cannot create drawings in Workspace A.
        var viewerCreate = await Assert.ThrowsAsync<CloudApiException>(() =>
            botClient.CreateDrawingAsync(wsA, new CreateDrawingRequest("ShouldFail")));
        Assert.Equal(HttpStatusCode.Forbidden, viewerCreate.StatusCode);

        // Forbidden: Workspace A key MUST NOT access Workspace B even though the owner owns both.
        var crossWorkspace = await Assert.ThrowsAsync<CloudApiException>(() => botClient.ListDrawingsAsync(wsB));
        Assert.Equal(HttpStatusCode.Forbidden, crossWorkspace.StatusCode);

        // LastUsedAtUtc was recorded.
        var listedKeys = await owner.ListApiKeysAsync(wsA);
        Assert.Single(listedKeys);
        Assert.NotNull(listedKeys[0].LastUsedAtUtc);

        // Revoking the key immediately rejects subsequent requests with 401.
        await owner.RevokeApiKeyAsync(wsA, viewerKey.Key.Id);
        var afterRevoke = await Assert.ThrowsAsync<CloudApiException>(() => botClient.ListDrawingsAsync(wsA));
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);

        // Editor-scoped key can create drawings in Workspace A.
        var editorKey = await owner.CreateApiKeyAsync(wsA, new CreateApiKeyRequest("ERP Sync", WorkspaceRole.Editor));
        botClient.SetApiKey(editorKey.SecretKey);
        var createdByKey = await botClient.CreateDrawingAsync(wsA, new CreateDrawingRequest("AutoCreatedByKey"));
        Assert.Equal("AutoCreatedByKey", createdByKey.Name);
    }

    [Fact]
    public async Task PinnedReviewCommentsLifecycleAndPublicShareVisibilityWork()
    {
        using var server = new CloudTestServer();
        using var owner = server.CreateApiClient();
        using var anon = server.CreateApiClient();

        var auth = await owner.RegisterAsync(new RegisterRequest("comments@saas.test", "Reviewer", "secret123"));
        var wsId = auth.Workspaces[0].Id;
        var drawing = await owner.CreateDrawingAsync(wsId, new CreateDrawingRequest("ReviewedAssembly"));

        var c1 = await owner.CreateCommentAsync(wsId, drawing.Id, new CreateDrawingCommentRequest("Verify M6 bolt clearance", WorldX: 42.5, WorldY: -18.25));
        var c2 = await owner.CreateCommentAsync(wsId, drawing.Id, new CreateDrawingCommentRequest("General title block note"));
        Assert.Equal(42.5, c1.WorldX);
        Assert.Equal(-18.25, c1.WorldY);
        Assert.False(c1.IsResolved);
        Assert.Null(c2.WorldX);

        var resolved = await owner.UpdateCommentAsync(wsId, drawing.Id, c1.Id, new UpdateDrawingCommentRequest(Body: "Verify M6 bolt clearance (checked)", IsResolved: true));
        Assert.True(resolved.IsResolved);
        Assert.Equal("Verify M6 bolt clearance (checked)", resolved.Body);

        // Public share exposes read-only comments; password-protected share requires X-Share-Token.
        var pubShare = await owner.CreateShareLinkAsync(wsId, drawing.Id, new CreateShareLinkRequest("Public Review"));
        var pubComments = await anon.GetPublicShareCommentsAsync(pubShare.Token);
        Assert.Equal(2, pubComments.Count);
        Assert.Contains(pubComments, c => c.Id == c1.Id && c.IsResolved && c.WorldX == 42.5);

        var lockedShare = await owner.CreateShareLinkAsync(wsId, drawing.Id, new CreateShareLinkRequest("Locked Review", Password: "pin-password"));
        var denied = await Assert.ThrowsAsync<CloudApiException>(() => anon.GetPublicShareCommentsAsync(lockedShare.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        var unlocked = await anon.UnlockPublicShareAsync(lockedShare.Token, "pin-password");
        var unlockedComments = await anon.GetPublicShareCommentsAsync(lockedShare.Token, unlocked.AccessToken);
        Assert.Equal(2, unlockedComments.Count);

        await owner.DeleteCommentAsync(wsId, drawing.Id, c2.Id);
        var remaining = await owner.ListCommentsAsync(wsId, drawing.Id);
        Assert.Single(remaining);
    }

    [Fact]
    public async Task CadSceneBridgePreservesLineTypesExpandsDxfBlocksAndFlattensCompositePaths()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var auth = await api.RegisterAsync(new RegisterRequest("cadbridge@saas.test", "CAD Engineer", "secret123"));
        var wsId = auth.Workspaces[0].Id;

        // 1. Round-trip dashed, center, and dotted linetypes through SaveDrawingSceneAsync -> .d2cad -> GetDrawingSceneAsync.
        var ltDrawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("LineTypeCheck"));
        var init = await api.GetDrawingSceneAsync(wsId, ltDrawing.Id);
        var layerId = init.Layers[0].Id;

        var styledEntities = new List<CadSceneEntityDto>
        {
            new(-1, "line", layerId, "HiddenEdge", "#94A3B8", false, 0.30, X1: 0, Y1: 0, X2: 100, Y2: 0, LineType: "dashed"),
            new(-2, "line", layerId, "CenterAxis", "#38BDF8", false, 0.20, X1: 50, Y1: -40, X2: 50, Y2: 40, LineType: "center"),
            new(-3, "circle", layerId, "PitchCircle", "#FBBF24", false, 0.25, Cx: 50, Cy: 0, Radius: 25, LineType: "dotted")
        };

        await api.SaveDrawingSceneAsync(wsId, ltDrawing.Id, new SaveCadSceneRequest(1, "Styled linetypes", init.Layers, styledEntities));
        var reloaded = await api.GetDrawingSceneAsync(wsId, ltDrawing.Id);
        Assert.Equal(3, reloaded.Entities.Count);
        Assert.Equal("dashed", reloaded.Entities.Single(e => e.Name == "HiddenEdge").LineType);
        Assert.Equal("center", reloaded.Entities.Single(e => e.Name == "CenterAxis").LineType);
        Assert.Equal("dotted", reloaded.Entities.Single(e => e.Name == "PitchCircle").LineType);

        // 2. Flatten CadCompositePath (mixed line + arc segments) cleanly into a vector curve.
        var compDoc = CadDocument.Create("CompositeDoc");
        compDoc.AddCompositePath(
            new CadPointD(0, 0),
            [
                new CadCompositeLineSegment(new CadPointD(40, 0)),
                new CadCompositeArcSegment(new CadPointD(40, 10), Math.PI / 2)
            ],
            closed: false,
            name: "CamProfile");
        using var compStream = new MemoryStream();
        await new CadDocumentStorage().SaveAsync(compDoc, compStream);
        var compDrawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("CompositeUpload"));
        await api.UploadDrawingContentAsync(wsId, compDrawing.Id, compStream.ToArray(), 1, "Composite path");
        var compScene = await api.GetDrawingSceneAsync(wsId, compDrawing.Id);
        var curve = Assert.Single(compScene.Entities);
        Assert.Equal("curve", curve.Kind);
        Assert.True(curve.Points is { Count: >= 5 });

        // 3. Import a DXF file containing a BLOCK definition and an INSERT block reference -> expanded into scene geometry.
        const string dxfWithBlock = """
            0
            SECTION
            2
            BLOCKS
            0
            BLOCK
            8
            0
            2
            BOLT_HEAD
            70
            0
            10
            0.0
            20
            0.0
            30
            0.0
            0
            LINE
            8
            0
            10
            -10.0
            20
            0.0
            11
            10.0
            21
            0.0
            0
            CIRCLE
            8
            0
            10
            0.0
            20
            0.0
            40
            6.0
            0
            ENDBLK
            0
            ENDSEC
            0
            SECTION
            2
            ENTITIES
            0
            INSERT
            8
            0
            2
            BOLT_HEAD
            10
            100.0
            20
            50.0
            41
            2.0
            42
            2.0
            50
            0.0
            0
            ENDSEC
            0
            EOF
            """;
        var importedBlock = await api.ImportDxfDrawingAsync(wsId, "DxfBlockTest", Encoding.UTF8.GetBytes(dxfWithBlock));
        var blockScene = await api.GetDrawingSceneAsync(wsId, importedBlock.Id);
        Assert.True(blockScene.Entities.Count >= 2, $"Expected expanded block entities, got {blockScene.Entities.Count}");
        Assert.All(blockScene.Entities, e => Assert.True(e.ReadOnlyGeometry));
        // Expanded line from (-10,0)->(10,0) scaled x2 at (100,50) becomes (80,50)->(120,50).
        var expandedLine = Assert.Single(blockScene.Entities, e => e.Kind == "line");
        Assert.Equal(80.0, expandedLine.X1!.Value, 2);
        Assert.Equal(50.0, expandedLine.Y1!.Value, 2);
        Assert.Equal(120.0, expandedLine.X2!.Value, 2);
        Assert.Equal(50.0, expandedLine.Y2!.Value, 2);
    }

    [Fact]
    public async Task OpenApiSpecEmbeddableShareCspAndS3SigV4SigningWork()
    {
        using var server = new CloudTestServer();
        using var raw = server.CreateRawHttpClient();

        // OpenAPI 3.1.0 document is served without auth.
        var specResp = await raw.GetAsync("/api/v1/openapi.json");
        Assert.Equal(HttpStatusCode.OK, specResp.StatusCode);
        using var specDoc = JsonDocument.Parse(await specResp.Content.ReadAsStringAsync());
        Assert.Equal("3.1.0", specDoc.RootElement.GetProperty("openapi").GetString());
        Assert.True(specDoc.RootElement.GetProperty("paths").TryGetProperty("/api/v1/workspaces/{workspaceId}/api-keys", out _));
        Assert.True(specDoc.RootElement.GetProperty("paths").TryGetProperty("/api/v1/workspaces/{workspaceId}/drawings/{drawingId}/comments", out _));

        // Share route /s/* uses frame-ancestors * and omits X-Frame-Options so external iframe embeds work.
        var shareResp = await raw.GetAsync("/s/test-embed-token?embed=1");
        Assert.False(shareResp.Headers.Contains("X-Frame-Options"));
        var csp = shareResp.Headers.GetValues("Content-Security-Policy").First();
        Assert.Contains("frame-ancestors *", csp);

        // S3 AWS Signature Version 4 signing produces deterministic, well-formed authorization headers.
        var payload = Encoding.UTF8.GetBytes("direct2dcad-s3-blob-test");
        var fixedTime = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        using var req1 = new HttpRequestMessage(HttpMethod.Put, "https://minio.internal:9000/cad-blobs/blobs/ab/sample.d2cad");
        using var req2 = new HttpRequestMessage(HttpMethod.Put, "https://minio.internal:9000/cad-blobs/blobs/ab/sample.d2cad");

        S3CompatibleBlobStore.SignRequestV4(req1, payload, "AKIAEXAMPLE", "SecretKeyExample123", "us-east-1", fixedTime);
        S3CompatibleBlobStore.SignRequestV4(req2, payload, "AKIAEXAMPLE", "SecretKeyExample123", "us-east-1", fixedTime);

        var auth1 = req1.Headers.GetValues("Authorization").Single();
        var auth2 = req2.Headers.GetValues("Authorization").Single();
        Assert.Equal(auth1, auth2);
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAEXAMPLE/20261225/us-east-1/s3/aws4_request,", auth1);
        Assert.Contains("SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=", auth1);
        Assert.Equal("20261225T120000Z", req1.Headers.GetValues("x-amz-date").Single());
    }

    [Fact]
    public async Task LegacyPhase0SqliteDatabaseUpgradesSeamlesslyAndDemoAccountSeedsCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "d2dcad-legacy-upgrade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var legacyDbPath = Path.Combine(tempDir, "legacy.db");

        try
        {
            // Simulate a Phase 0 pre-SaaS SQLite database (no PlanTier/quota columns, no RefreshTokens/AuditLogs/etc.).
            await using (var conn = new SqliteConnection($"Data Source={legacyDbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "Users" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
                        "Email" TEXT NOT NULL,
                        "NormalizedEmail" TEXT NOT NULL,
                        "DisplayName" TEXT NOT NULL,
                        "PasswordHash" TEXT NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL
                    );
                    CREATE TABLE "Workspaces" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Workspaces" PRIMARY KEY,
                        "Slug" TEXT NOT NULL,
                        "Name" TEXT NOT NULL,
                        "CreatedByUserId" TEXT NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL
                    );
                    CREATE TABLE "WorkspaceMembers" (
                        "WorkspaceId" TEXT NOT NULL,
                        "UserId" TEXT NOT NULL,
                        "Role" INTEGER NOT NULL,
                        "JoinedAtUtc" TEXT NOT NULL,
                        CONSTRAINT "PK_WorkspaceMembers" PRIMARY KEY ("WorkspaceId", "UserId")
                    );
                    CREATE TABLE "Drawings" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Drawings" PRIMARY KEY,
                        "WorkspaceId" TEXT NOT NULL,
                        "Name" TEXT NOT NULL,
                        "Description" TEXT NULL,
                        "CurrentVersion" INTEGER NOT NULL,
                        "CurrentBlobSha256" TEXT NOT NULL,
                        "SizeBytes" INTEGER NOT NULL,
                        "EntityCount" INTEGER NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "UpdatedAtUtc" TEXT NOT NULL,
                        "UpdatedByUserId" TEXT NOT NULL,
                        "UpdatedByName" TEXT NOT NULL
                    );
                    CREATE TABLE "DrawingRevisions" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_DrawingRevisions" PRIMARY KEY,
                        "DrawingId" TEXT NOT NULL,
                        "Version" INTEGER NOT NULL,
                        "BlobSha256" TEXT NOT NULL,
                        "SizeBytes" INTEGER NOT NULL,
                        "EntityCount" INTEGER NOT NULL,
                        "Comment" TEXT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "CreatedByUserId" TEXT NOT NULL,
                        "CreatedByName" TEXT NOT NULL
                    );
                    CREATE TABLE "DrawingLocks" (
                        "DrawingId" TEXT NOT NULL CONSTRAINT "PK_DrawingLocks" PRIMARY KEY,
                        "HolderUserId" TEXT NOT NULL,
                        "HolderDisplayName" TEXT NOT NULL,
                        "AcquiredAtUtc" TEXT NOT NULL,
                        "ExpiresAtUtc" TEXT NOT NULL
                    );
                    INSERT INTO "Users" ("Id", "Email", "NormalizedEmail", "DisplayName", "PasswordHash", "CreatedAtUtc")
                    VALUES ('11111111-1111-1111-1111-111111111111', 'legacy@cad.local', 'legacy@cad.local', 'Legacy User', 'unused', '2026-12-24T00:00:00+00:00');
                    INSERT INTO "Workspaces" ("Id", "Slug", "Name", "CreatedByUserId", "CreatedAtUtc")
                    VALUES ('22222222-2222-2222-2222-222222222222', 'legacy-ws', 'Legacy Workspace', '11111111-1111-1111-1111-111111111111', '2026-12-24T00:00:00+00:00');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // Boot Direct2dCad.Server against that legacy DB with SeedDemoAccount enabled.
            using var server = new CloudTestServer(extraConfig: new Dictionary<string, string?>
            {
                ["CadCloud:ConnectionString"] = $"Data Source={legacyDbPath}",
                ["CadCloud:SeedDemoAccount"] = "true"
            });
            using var api = server.CreateApiClient();

            // 1. Registering a new account against the upgraded legacy DB succeeds cleanly (no 500!).
            var reg = await api.RegisterAsync(new RegisterRequest("newuser@saas.test", "New User", "secret123"));
            Assert.Equal("newuser@saas.test", reg.User.Email);
            Assert.False(string.IsNullOrWhiteSpace(reg.RefreshToken));
            var wsId = reg.Workspaces[0].Id;

            var logs = await api.ListAuditLogsAsync(wsId);
            Assert.Contains(logs, l => l.Action == "auth.registered");

            // 2. Default local demo account is advertised in capabilities, logs in, and ships with a sample drawing.
            var caps = await api.GetCapabilitiesAsync();
            Assert.Equal("demo@direct2dcad.local", caps.DemoAccountEmail);
            Assert.Equal("demo1234", caps.DemoAccountPassword);

            using var demoApi = server.CreateApiClient();
            var demoAuth = await demoApi.LoginAsync(new LoginRequest(caps.DemoAccountEmail!, caps.DemoAccountPassword!));
            Assert.Equal("Demo Engineer", demoAuth.User.DisplayName);
            var demoWsId = Assert.Single(demoAuth.Workspaces).Id;
            var demoDrawings = await demoApi.ListDrawingsAsync(demoWsId);
            var sample = Assert.Single(demoDrawings);
            Assert.Equal("Sample-Flange-DN50", sample.Name);
            Assert.True(sample.EntityCount >= 9);

            var sampleScene = await demoApi.GetDrawingSceneAsync(demoWsId, sample.Id);
            Assert.Equal(sample.EntityCount, sampleScene.Entities.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best effort cleanup
            }
        }
    }

    [Fact]
    public async Task PasswordResetTokenLifecycleUpdatesPasswordAndRevokesSessions()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var reg = await api.RegisterAsync(new RegisterRequest("reset-me@saas.test", "Reset User", "OldPass123!"));
        var oldRefresh = reg.RefreshToken!;

        // 1. Request password reset token (SMTP unconfigured -> dev outbox returns DevResetToken).
        var forgot = await api.ForgotPasswordAsync(new ForgotPasswordRequest("reset-me@saas.test"));
        Assert.True(forgot.Sent);
        Assert.False(string.IsNullOrWhiteSpace(forgot.DevResetToken));

        // 2. Complete password reset with token.
        await api.ResetPasswordAsync(new ResetPasswordRequest(forgot.DevResetToken!, "NewPass456!"));

        // 3. Old password fails, old refresh session is revoked, and token cannot be reused.
        var oldLogin = await Assert.ThrowsAsync<CloudApiException>(() =>
            api.LoginAsync(new LoginRequest("reset-me@saas.test", "OldPass123!")));
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

        var oldRefreshErr = await Assert.ThrowsAsync<CloudApiException>(() => api.RefreshTokenAsync(oldRefresh));
        Assert.Equal(HttpStatusCode.Unauthorized, oldRefreshErr.StatusCode);

        var reuseErr = await Assert.ThrowsAsync<CloudApiException>(() =>
            api.ResetPasswordAsync(new ResetPasswordRequest(forgot.DevResetToken!, "AnotherPass789!")));
        Assert.Equal(HttpStatusCode.BadRequest, reuseErr.StatusCode);

        // 4. New password works cleanly.
        var login = await api.LoginAsync(new LoginRequest("reset-me@saas.test", "NewPass456!"));
        Assert.Equal("reset-me@saas.test", login.User.Email);
    }

    [Fact]
    public async Task RecycleBinSoftDeleteRestoreQuotaAndPermanentPurgeWork()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var reg = await api.RegisterAsync(new RegisterRequest("trash@saas.test", "Trash Tester", "secret123"));
        var wsId = reg.Workspaces[0].Id;

        var d1 = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("Bracket-A", "Soft delete target"));
        var d2 = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("Bracket-B", "Kept active"));

        // Soft-delete d1 -> hidden from active list, visible in Recycle Bin with 30-day purge deadline.
        await api.DeleteDrawingAsync(wsId, d1.Id);
        var active = await api.ListDrawingsAsync(wsId);
        Assert.Single(active);
        Assert.Equal(d2.Id, active[0].Id);

        var trash = await api.ListTrashDrawingsAsync(wsId);
        var deleted = Assert.Single(trash);
        Assert.Equal(d1.Id, deleted.Id);
        Assert.True(deleted.PurgeAtUtc > deleted.DeletedAtUtc.AddDays(25));

        // Restore d1 from Trash -> reappears in active list and its scene remains intact.
        var restored = await api.RestoreDrawingFromTrashAsync(wsId, d1.Id);
        Assert.Equal(d1.Id, restored.Id);
        Assert.Empty(await api.ListTrashDrawingsAsync(wsId));
        Assert.Equal(2, (await api.ListDrawingsAsync(wsId)).Count);
        var restoredScene = await api.GetDrawingSceneAsync(wsId, d1.Id);
        Assert.Equal("Bracket-A", restoredScene.Name);

        // Soft-delete again and permanently purge -> gone from both active and trash.
        await api.DeleteDrawingAsync(wsId, d1.Id);
        await api.PermanentlyDeleteDrawingAsync(wsId, d1.Id);
        Assert.Empty(await api.ListTrashDrawingsAsync(wsId));
        Assert.Single(await api.ListDrawingsAsync(wsId));
    }

    [Fact]
    public async Task BillingCheckoutAndHmacSignedWebhookUpdatePlanAndRecordInvoices()
    {
        // Part 1: Simulated checkout mode (no StripeWebhookSecret configured) immediately upgrades plan & records billing event.
        using (var simServer = new CloudTestServer())
        using (var api = simServer.CreateApiClient())
        {
            var reg = await api.RegisterAsync(new RegisterRequest("billing-sim@saas.test", "Sim Owner", "secret123"));
            var wsId = reg.Workspaces[0].Id;

            var checkout = await api.CreateCheckoutSessionAsync(wsId, new CreateCheckoutRequest(WorkspacePlanTier.Pro));
            Assert.True(checkout.SimulatedMode);
            Assert.Equal(WorkspacePlanTier.Pro, checkout.TargetPlan);
            Assert.True(checkout.AmountCents > 0);

            var usage = await api.GetWorkspaceUsageAsync(wsId);
            Assert.Equal(WorkspacePlanTier.Pro, usage.PlanTier);

            var events = await api.ListBillingEventsAsync(wsId);
            var ev = Assert.Single(events);
            Assert.Equal(WorkspacePlanTier.Pro, ev.PlanTier);
            Assert.Equal("paid", ev.Status);
        }

        // Part 2: Live webhook mode enforces Stripe-Signature HMAC-SHA256 verification and idempotency.
        const string webhookSecret = "whsec_direct2dcad_test_secret_2026";
        using var liveServer = new CloudTestServer(extraConfig: new Dictionary<string, string?>
        {
            ["CadCloud:StripeWebhookSecret"] = webhookSecret
        });
        using var liveApi = liveServer.CreateApiClient();
        using var raw = liveServer.CreateRawHttpClient();

        var reg2 = await liveApi.RegisterAsync(new RegisterRequest("billing-live@saas.test", "Live Owner", "secret123"));
        var ws2Id = reg2.Workspaces[0].Id;

        var checkout2 = await liveApi.CreateCheckoutSessionAsync(ws2Id, new CreateCheckoutRequest(WorkspacePlanTier.Team));
        Assert.False(checkout2.SimulatedMode);

        var webhookPayload = JsonSerializer.Serialize(new
        {
            id = "evt_team_upgrade_001",
            type = "checkout.session.completed",
            workspaceId = ws2Id.ToString("D"),
            planTier = "Team",
            amountCents = 4900
        });

        // Unsigned or invalid signature is rejected with 401.
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/billing/webhook")
        {
            Content = new StringContent(webhookPayload, Encoding.UTF8, "application/json")
        })
        {
            badReq.Headers.Add("Stripe-Signature", "t=1700000000,v1=deadbeef");
            using var badResp = await raw.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
        }

        // Valid HMAC-SHA256 signature upgrades workspace to Team and records exactly 1 event even on replay.
        const string ts = "1735000000";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(webhookSecret));
        var sig = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ts}.{webhookPayload}")));
        var sigHeader = $"t={ts},v1={sig}";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var okReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/billing/webhook")
            {
                Content = new StringContent(webhookPayload, Encoding.UTF8, "application/json")
            };
            okReq.Headers.Add("Stripe-Signature", sigHeader);
            using var okResp = await raw.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        var liveUsage = await liveApi.GetWorkspaceUsageAsync(ws2Id);
        Assert.Equal(WorkspacePlanTier.Team, liveUsage.PlanTier);
        var liveEvents = await liveApi.ListBillingEventsAsync(ws2Id);
        Assert.Single(liveEvents);
        Assert.Equal(4900, liveEvents[0].AmountCents);
    }

    [Fact]
    public async Task AiCopilotParametricGenerationDrcAuditBomByokSettingsAndDailyQuotaWork()
    {
        using var server = new CloudTestServer(extraConfig: new Dictionary<string, string?>
        {
            ["CadCloud:FreeDailyAiLimit"] = "2"
        });
        using var api = server.CreateApiClient();

        var reg = await api.RegisterAsync(new RegisterRequest("ai-cad@saas.test", "AI Engineer", "secret123"));
        var wsId = reg.Workspaces[0].Id;
        var drawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("AI-Flange-Test", "AI test"));

        // 1. Default AI settings use built-in zero-key parametric engine with Free daily limit = 2.
        var initialCfg = await api.GetWorkspaceAiSettingsAsync(wsId);
        Assert.Equal("builtin", initialCfg.Provider);
        Assert.Equal(0, initialCfg.DailyUsed);
        Assert.Equal(2, initialCfg.DailyLimit);

        // 2. Parametric AI Copilot generates a 6-bolt DN50 flange directly from Chinese natural language.
        var baseLayers = new[]
        {
            new CadSceneLayerDto(1, "DefaultLayer", "#4ade80", 0.25, true, false)
        };
        var chat1 = await api.SendAiChatAsync(wsId, drawing.Id, new CadAiChatRequest(
            "画一个外径 120 中心孔 44 节圆 85 的 6 孔法兰",
            baseLayers,
            Array.Empty<CadSceneEntityDto>()));
        Assert.Equal("builtin", chat1.ProviderUsed);
        Assert.Equal(1, chat1.DailyUsed);
        Assert.Equal(2, chat1.DailyLimit);
        Assert.NotEmpty(chat1.ToolReceipts);
        Assert.True(chat1.AddedEntities.Count(e => e.Kind == "circle") >= 8, "Expected outer + bore + 6 bolt holes");

        // 3. BOM & Hole Schedule accurately summarizes generated flange geometry (envelope includes extended centerlines).
        var bom = await api.ComputeAiBomAsync(
            wsId,
            drawing.Id,
            new CadAuditRequest(baseLayers.Concat(chat1.AddedLayers).ToList(), chat1.AddedEntities));
        Assert.True(bom.TotalEntities >= 8);
        Assert.True(bom.EnvelopeWidth >= 120.0, $"Expected flange envelope >= 120 mm, got {bom.EnvelopeWidth}");
        Assert.Contains(bom.HoleSchedule, h => h.Count == 6);
        Assert.Contains("Layer,Entities", bom.Csv);
        Assert.Contains("Hole Schedule", bom.Markdown);

        // 4. DRC Audit detects micro-segments, duplicates, and near-closed contours with AutoFixable flags.
        var defective = new List<CadSceneEntityDto>(chat1.AddedEntities)
        {
            new(-501, "line", 1, "Micro", "#ffffff", true, 0.25, X1: 0, Y1: 0, X2: 0.04, Y2: 0),
            new(-502, "line", 1, "Dup1", "#ffffff", true, 0.25, X1: 10, Y1: 10, X2: 50, Y2: 10),
            new(-503, "line", 1, "Dup2", "#ffffff", true, 0.25, X1: 10, Y1: 10, X2: 50, Y2: 10),
            new(-504, "polyline", 1, "GapContour", "#ffffff", true, 0.25, Closed: false,
                Points: [new(0, 0), new(30, 0), new(30, 20), new(0.2, 0.1)])
        };
        var audit = await api.RunAiAuditAsync(wsId, drawing.Id, new CadAuditRequest(baseLayers, defective));
        Assert.True(audit.Score < 100);
        Assert.Contains(audit.Issues, i => i.Code == "MICRO_SEGMENT" && i.AutoFixable);
        Assert.Contains(audit.Issues, i => i.Code == "DUPLICATE_GEOMETRY" && i.AutoFixable);
        Assert.Contains(audit.Issues, i => i.Code == "NEAR_CLOSED_POLYLINE" && i.AutoFixable);

        // 5. BYOK settings store & mask API keys cleanly, then clear key.
        var updatedCfg = await api.UpdateWorkspaceAiSettingsAsync(wsId, new UpdateWorkspaceAiSettingsRequest(
            "gemini",
            "https://generativelanguage.googleapis.com/v1beta/openai",
            "gemini-2.5-flash",
            "AIzaTestSecretKey98765"));
        Assert.Equal("gemini", updatedCfg.Provider);
        Assert.True(updatedCfg.HasApiKey);
        Assert.DoesNotContain("SecretKey", updatedCfg.MaskedApiKey ?? string.Empty);

        var resetCfg = await api.UpdateWorkspaceAiSettingsAsync(wsId, new UpdateWorkspaceAiSettingsRequest(
            "builtin", "", "direct2dcad-parametric-v1", null, ClearApiKey: true));
        Assert.False(resetCfg.HasApiKey);

        // 6. Daily AI quota enforces 402 PaymentRequired once Free limit (2/day) is exceeded.
        var chat2 = await api.SendAiChatAsync(wsId, drawing.Id, new CadAiChatRequest("画一个 100x60 安装板", baseLayers, Array.Empty<CadSceneEntityDto>()));
        Assert.Equal(2, chat2.DailyUsed);

        var quotaErr = await Assert.ThrowsAsync<CloudApiException>(() =>
            api.SendAiChatAsync(wsId, drawing.Id, new CadAiChatRequest("画一个正六边形", baseLayers, Array.Empty<CadSceneEntityDto>())));
        Assert.Equal(HttpStatusCode.PaymentRequired, quotaErr.StatusCode);
        Assert.Equal("ai_quota_exceeded", quotaErr.ErrorCode);
    }

    [Fact]
    public async Task SceneBridgePreservesSplinesHatchFillsAndRotatedRectangles()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var reg = await api.RegisterAsync(new RegisterRequest("fidelity@saas.test", "Fidelity User", "secret123"));
        var wsId = reg.Workspaces[0].Id;
        var drawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("Native-Fidelity", "Spline + Hatch + Rotated Rect"));

        var layers = new[] { new CadSceneLayerDto(1, "DefaultLayer", "#38bdf8", 0.30, true, false) };
        var entities = new List<CadSceneEntityDto>
        {
            new(-1, "spline", 1, "SmoothContour", "#38bdf8", true, 0.30,
                Closed: true, FillPattern: "diagonal", FillColorHex: "#38bdf8", FillOpacity: 0.45,
                Points: [new(0, 0), new(60, 10), new(55, 50), new(5, 45)]),
            new(-2, "circle", 1, "SolidDisc", "#f472b6", false, 0.25,
                Cx: 120, Cy: 30, Radius: 22, FillPattern: "solid", FillColorHex: "#f472b6", FillOpacity: 0.30),
            new(-3, "rectangle", 1, "TiltedPlate", "#34d399", false, 0.25,
                X: -80, Y: -20, Width: 50, Height: 30, Rotation: Math.PI / 6.0, FillPattern: "cross", FillColorHex: "#34d399", FillOpacity: 0.50)
        };

        var saved = await api.SaveDrawingSceneAsync(wsId, drawing.Id, new SaveCadSceneRequest(1, "Fidelity save", layers, entities));
        Assert.Equal(2, saved.Version);

        // Reload scene freshly decoded from native .d2cad binary and verify every advanced attribute survived round-trip!
        var reloaded = await api.GetDrawingSceneAsync(wsId, drawing.Id);
        var spline = Assert.Single(reloaded.Entities, e => e.Kind == "spline");
        Assert.True(spline.Closed);
        Assert.Equal(4, spline.Points?.Count);
        Assert.Equal("diagonal", spline.FillPattern);

        var circle = Assert.Single(reloaded.Entities, e => e.Kind == "circle");
        Assert.Equal("solid", circle.FillPattern);
        Assert.Equal("#F472B6", circle.FillColorHex);
        Assert.InRange(circle.FillOpacity ?? 0, 0.28, 0.32);
        Assert.Equal(22.0, circle.Radius!.Value, 2);

        // Rotated rectangles are persisted as exact closed 4-vertex polylines preserving the 30° tilt and cross hatch.
        var tilted = Assert.Single(reloaded.Entities, e => e.Kind == "polyline" && e.Name == "TiltedPlate");
        Assert.True(tilted.Closed);
        Assert.Equal("cross", tilted.FillPattern);
        Assert.Equal(4, tilted.Points?.Count);
        var edgeAngle = Math.Atan2(tilted.Points![1].Y - tilted.Points[0].Y, tilted.Points[1].X - tilted.Points[0].X);
        Assert.InRange(edgeAngle, (Math.PI / 6.0) - 0.02, (Math.PI / 6.0) + 0.02);

        // Verify native SVG & DXF export work seamlessly on splines + hatches + rotated rectangles.
        var (svgBytes, _, _) = await api.ExportDrawingAsync(wsId, drawing.Id, CloudExportFormat.Svg);
        Assert.True(svgBytes.Length > 200);
        var (dxfBytes, _, _) = await api.ExportDrawingAsync(wsId, drawing.Id, CloudExportFormat.Dxf);
        Assert.True(dxfBytes.Length > 200);
    }
}
