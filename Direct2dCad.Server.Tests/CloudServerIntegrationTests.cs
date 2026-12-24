using System.Net;
using System.Text;
using Direct2dCad.Cloud.Contracts;

namespace Direct2dCad.Server.Tests;

public sealed class CloudServerIntegrationTests
{
    [Fact]
    public async Task CapabilitiesAndAuthLifecycleWorkEndToEnd()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var caps = await api.GetCapabilitiesAsync();
        Assert.Equal("Direct2dCad.Server", caps.Product);
        Assert.True(caps.RealtimeEnabled);
        Assert.Contains("pdf", caps.ExportFormats);
        Assert.Contains("png", caps.ExportFormats);

        // Unauthenticated requests are rejected with 401.
        var unauth = await Assert.ThrowsAsync<CloudApiException>(() => api.ListWorkspacesAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Register creates a user + default personal workspace.
        var reg = await api.RegisterAsync(new RegisterRequest("alice@cad.test", "Alice", "secret123"));
        Assert.False(string.IsNullOrWhiteSpace(reg.AccessToken));
        Assert.Equal("Alice", reg.User.DisplayName);
        Assert.Single(reg.Workspaces);
        Assert.Equal(WorkspaceRole.Owner, reg.Workspaces[0].Role);

        // Duplicate registration fails with 409.
        using var anon = server.CreateApiClient();
        var dup = await Assert.ThrowsAsync<CloudApiException>(() =>
            anon.RegisterAsync(new RegisterRequest("ALICE@cad.test", "Alice2", "secret123")));
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);

        // Wrong password fails with 401.
        var badLogin = await Assert.ThrowsAsync<CloudApiException>(() =>
            anon.LoginAsync(new LoginRequest("alice@cad.test", "wrong-pass")));
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

        // Valid login + /me work.
        var login = await anon.LoginAsync(new LoginRequest("alice@cad.test", "secret123"));
        Assert.Equal(reg.User.Id, login.User.Id);
        var me = await anon.GetMeAsync();
        Assert.Equal(reg.User.Email, me.User.Email);
    }

    [Fact]
    public async Task MultiTenantIsolationAndRolePermissionsAreEnforced()
    {
        using var server = new CloudTestServer();
        using var alice = server.CreateApiClient();
        using var bob = server.CreateApiClient();

        var aliceAuth = await alice.RegisterAsync(new RegisterRequest("alice@team.test", "Alice", "pass1234"));
        _ = await bob.RegisterAsync(new RegisterRequest("bob@team.test", "Bob", "pass1234"));

        var teamWs = await alice.CreateWorkspaceAsync(new CreateWorkspaceRequest("Mechanical Team"));
        var drawing = await alice.CreateDrawingAsync(teamWs.Id, new CreateDrawingRequest("Bracket-A1", "Main mounting bracket"));
        var sampleBytes = await CloudTestServer.CreateSampleD2cadBytesAsync(2);
        await alice.UploadDrawingContentAsync(teamWs.Id, drawing.Id, sampleBytes, drawing.CurrentVersion, "Add geometry");

        // Bob cannot access Alice's workspace at all.
        var deniedList = await Assert.ThrowsAsync<CloudApiException>(() => bob.ListDrawingsAsync(teamWs.Id));
        Assert.Equal(HttpStatusCode.Forbidden, deniedList.StatusCode);
        var deniedDownload = await Assert.ThrowsAsync<CloudApiException>(() => bob.DownloadDrawingContentAsync(teamWs.Id, drawing.Id));
        Assert.Equal(HttpStatusCode.Forbidden, deniedDownload.StatusCode);

        // Alice invites Bob as Viewer -> Bob can read/export but cannot write or lock.
        var added = await alice.AddOrUpdateMemberAsync(teamWs.Id, new AddWorkspaceMemberRequest("bob@team.test", WorkspaceRole.Viewer));
        Assert.Equal(WorkspaceRole.Viewer, added.Role);

        var bobDrawings = await bob.ListDrawingsAsync(teamWs.Id);
        Assert.Single(bobDrawings);
        var (_, downloadedVersion) = await bob.DownloadDrawingContentAsync(teamWs.Id, drawing.Id);
        Assert.Equal(2, downloadedVersion);

        var viewerWrite = await Assert.ThrowsAsync<CloudApiException>(() =>
            bob.UploadDrawingContentAsync(teamWs.Id, drawing.Id, sampleBytes, 2, "Unauthorized save"));
        Assert.Equal(HttpStatusCode.Forbidden, viewerWrite.StatusCode);

        var viewerLock = await Assert.ThrowsAsync<CloudApiException>(() => bob.AcquireLockAsync(teamWs.Id, drawing.Id));
        Assert.Equal(HttpStatusCode.Forbidden, viewerLock.StatusCode);

        // Promote Bob to Editor -> Bob can lock and save a revision, still cannot invite others.
        await alice.AddOrUpdateMemberAsync(teamWs.Id, new AddWorkspaceMemberRequest("bob@team.test", WorkspaceRole.Editor));
        var members = await bob.ListMembersAsync(teamWs.Id);
        Assert.Equal(2, members.Count);

        var editorInvite = await Assert.ThrowsAsync<CloudApiException>(() =>
            bob.AddOrUpdateMemberAsync(teamWs.Id, new AddWorkspaceMemberRequest(aliceAuth.User.Email, WorkspaceRole.Viewer)));
        Assert.Equal(HttpStatusCode.Forbidden, editorInvite.StatusCode);

        var saved = await bob.UploadDrawingContentAsync(teamWs.Id, drawing.Id, sampleBytes, 2, "Bob edit");
        Assert.Equal(3, saved.Version);
    }

    [Fact]
    public async Task OptimisticConcurrencyValidationAndRevisionRestoreWork()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var auth = await api.RegisterAsync(new RegisterRequest("rev@cad.test", "Engineer", "pass1234"));
        var wsId = auth.Workspaces[0].Id;

        var drawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("FloorPlan"));
        Assert.Equal(1, drawing.CurrentVersion);

        // Corrupt bytes rejected with 400.
        var corrupt = await Assert.ThrowsAsync<CloudApiException>(() =>
            api.UploadDrawingContentAsync(wsId, drawing.Id, Encoding.UTF8.GetBytes("not a d2cad file"), 1));
        Assert.Equal(HttpStatusCode.BadRequest, corrupt.StatusCode);
        Assert.Equal("invalid_d2cad", corrupt.ErrorCode);

        // Save v2 (3 lines + circle + rect = 5 entities).
        var v2Bytes = await CloudTestServer.CreateSampleD2cadBytesAsync(3);
        var v2 = await api.UploadDrawingContentAsync(wsId, drawing.Id, v2Bytes, 1, "Base layout");
        Assert.Equal(2, v2.Version);
        Assert.Equal(5, v2.EntityCount);

        // Stale expectedVersion=1 rejected with 409 Conflict carrying latest version.
        var v3Bytes = await CloudTestServer.CreateSampleD2cadBytesAsync(6);
        var conflict = await Assert.ThrowsAsync<CloudApiException>(() =>
            api.UploadDrawingContentAsync(wsId, drawing.Id, v3Bytes, 1, "Stale overwrite"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("version_conflict", conflict.ErrorCode);
        Assert.Equal(2, conflict.CurrentVersion);

        // Save v3 (6 lines + circle + rect = 8 entities).
        var v3 = await api.UploadDrawingContentAsync(wsId, drawing.Id, v3Bytes, 2, "Added 3 lines");
        Assert.Equal(3, v3.Version);
        Assert.Equal(8, v3.EntityCount);

        // Restore v2 -> creates immutable v4 with 5 entities.
        var restored = await api.RestoreRevisionAsync(wsId, drawing.Id, 2, "Roll back to base");
        Assert.Equal(4, restored.Version);
        Assert.Equal(5, restored.EntityCount);

        var revisions = await api.ListRevisionsAsync(wsId, drawing.Id);
        Assert.Equal([4, 3, 2, 1], revisions.Select(r => r.Version).ToArray());

        // Historical revision v3 content is still downloadable.
        var (v3Downloaded, ver) = await api.DownloadDrawingContentAsync(wsId, drawing.Id, version: 3);
        Assert.Equal(3, ver);
        Assert.Equal(v3Bytes, v3Downloaded);
    }

    [Fact]
    public async Task CheckoutLocksBlockConflictingEditorsAndExpire()
    {
        using var server = new CloudTestServer();
        using var alice = server.CreateApiClient();
        using var bob = server.CreateApiClient();

        var aliceAuth = await alice.RegisterAsync(new RegisterRequest("lock-a@cad.test", "Alice", "pass1234"));
        _ = await bob.RegisterAsync(new RegisterRequest("lock-b@cad.test", "Bob", "pass1234"));
        var wsId = aliceAuth.Workspaces[0].Id;
        await alice.AddOrUpdateMemberAsync(wsId, new AddWorkspaceMemberRequest("lock-b@cad.test", WorkspaceRole.Editor));

        var drawing = await alice.CreateDrawingAsync(wsId, new CreateDrawingRequest("Assembly"));
        var bytes = await CloudTestServer.CreateSampleD2cadBytesAsync(2);

        // Alice acquires a lock.
        var lockDto = await alice.AcquireLockAsync(wsId, drawing.Id, ttlSeconds: 300);
        Assert.Equal("Alice", lockDto.HolderDisplayName);

        // Bob cannot acquire or save while Alice holds the lock.
        var bobLock = await Assert.ThrowsAsync<CloudApiException>(() => bob.AcquireLockAsync(wsId, drawing.Id));
        Assert.Equal(HttpStatusCode.Locked, bobLock.StatusCode);
        Assert.Equal("Alice", bobLock.ActiveLock?.HolderDisplayName);

        var bobSave = await Assert.ThrowsAsync<CloudApiException>(() =>
            bob.UploadDrawingContentAsync(wsId, drawing.Id, bytes, 1));
        Assert.Equal(HttpStatusCode.Locked, bobSave.StatusCode);

        // Bob (Editor, not Owner) cannot force-release Alice's lock.
        var bobUnlock = await Assert.ThrowsAsync<CloudApiException>(() => bob.ReleaseLockAsync(wsId, drawing.Id));
        Assert.Equal(HttpStatusCode.Forbidden, bobUnlock.StatusCode);

        // Alice releases -> Bob acquires a 1-second lock -> expires -> Alice can take over.
        await alice.ReleaseLockAsync(wsId, drawing.Id);
        var shortLock = await bob.AcquireLockAsync(wsId, drawing.Id, ttlSeconds: 1);
        Assert.Equal("Bob", shortLock.HolderDisplayName);

        await Task.Delay(1200);

        var aliceTakeover = await alice.AcquireLockAsync(wsId, drawing.Id, ttlSeconds: 60);
        Assert.Equal("Alice", aliceTakeover.HolderDisplayName);
        var saved = await alice.UploadDrawingContentAsync(wsId, drawing.Id, bytes, 1);
        Assert.Equal(2, saved.Version);
    }

    [Fact]
    public async Task HeadlessSkiaThumbnailsServerExportsAndDxfImportWork()
    {
        using var server = new CloudTestServer();
        using var api = server.CreateApiClient();

        var auth = await api.RegisterAsync(new RegisterRequest("render@cad.test", "Renderer", "pass1234"));
        var wsId = auth.Workspaces[0].Id;

        var drawing = await api.CreateDrawingAsync(wsId, new CreateDrawingRequest("MachinePart"));
        var d2cadBytes = await CloudTestServer.CreateSampleD2cadBytesAsync(4);
        await api.UploadDrawingContentAsync(wsId, drawing.Id, d2cadBytes, 1, "With geometry");

        // Headless Skia PNG thumbnail + deterministic cache hit.
        var thumb1 = await api.GetThumbnailAsync(wsId, drawing.Id, width: 320, height: 200, darkTheme: true);
        var thumb2 = await api.GetThumbnailAsync(wsId, drawing.Id, width: 320, height: 200, darkTheme: true);
        Assert.True(thumb1.Length > 200);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, thumb1[..8]);
        Assert.Equal(thumb1, thumb2);

        // PDF vector export.
        var (pdfBytes, pdfType, pdfName) = await api.ExportDrawingAsync(wsId, drawing.Id, CloudExportFormat.Pdf);
        Assert.Equal("application/pdf", pdfType);
        Assert.EndsWith(".pdf", pdfName, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));

        // SVG vector export.
        var (svgBytes, svgType, _) = await api.ExportDrawingAsync(wsId, drawing.Id, CloudExportFormat.Svg);
        Assert.Equal("image/svg+xml", svgType);
        var svgText = Encoding.UTF8.GetString(svgBytes);
        Assert.Contains("<svg", svgText);
        Assert.Contains("</svg>", svgText);

        // PNG high-res export.
        var (pngBytes, pngType, _) = await api.ExportDrawingAsync(wsId, drawing.Id, CloudExportFormat.Png, width: 640, height: 400);
        Assert.Equal("image/png", pngType);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, pngBytes[..4]);

        // DXF export -> re-import into a brand-new cloud drawing via server-side import-dxf!
        var (dxfBytes, dxfType, _) = await api.ExportDrawingAsync(wsId, drawing.Id, CloudExportFormat.Dxf);
        Assert.Equal("application/dxf", dxfType);
        var dxfText = Encoding.UTF8.GetString(dxfBytes);
        Assert.Contains("SECTION", dxfText);
        Assert.Contains("EOF", dxfText);

        var imported = await api.ImportDxfDrawingAsync(wsId, "RoundTrippedDxf", dxfBytes, "Millimeter");
        Assert.Equal("RoundTrippedDxf", imported.Name);
        Assert.True(imported.EntityCount >= 4, $"Expected imported entities >= 4, got {imported.EntityCount}");
    }

    [Fact]
    public async Task RealtimeSignalRCollaborationBroadcastsPresenceCursorLocksAndRevisions()
    {
        using var server = new CloudTestServer();
        using var aliceApi = server.CreateApiClient();
        using var bobApi = server.CreateApiClient();

        var aliceAuth = await aliceApi.RegisterAsync(new RegisterRequest("rt-a@cad.test", "Alice", "pass1234"));
        var bobAuth = await bobApi.RegisterAsync(new RegisterRequest("rt-b@cad.test", "Bob", "pass1234"));
        var wsId = aliceAuth.Workspaces[0].Id;
        await aliceApi.AddOrUpdateMemberAsync(wsId, new AddWorkspaceMemberRequest("rt-b@cad.test", WorkspaceRole.Editor));

        var drawing = await aliceApi.CreateDrawingAsync(wsId, new CreateDrawingRequest("CollabPlan"));

        await using var aliceRt = server.CreateRealtimeClient(aliceAuth.AccessToken);
        await using var bobRt = server.CreateRealtimeClient(bobAuth.AccessToken);

        var twoUsersPresent = new TaskCompletionSource<DrawingPresenceChangedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cursorObserved = new TaskCompletionSource<DrawingPresenceChangedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lockObserved = new TaskCompletionSource<DrawingLockChangedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var revisionObserved = new TaskCompletionSource<DrawingChangedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        aliceRt.PresenceUpdated += evt =>
        {
            if (evt.Collaborators.Count >= 2)
                twoUsersPresent.TrySetResult(evt);
            if (evt.Collaborators.Any(c => c.DisplayName == "Bob" && c.ActiveTool == "Line" && c.CursorWorldX == 42.5))
                cursorObserved.TrySetResult(evt);
        };
        bobRt.LockChanged += evt =>
        {
            if (evt.Lock?.HolderDisplayName == "Alice")
                lockObserved.TrySetResult(evt);
        };
        bobRt.DrawingChanged += evt =>
        {
            if (evt.Version == 2)
                revisionObserved.TrySetResult(evt);
        };

        var initialPresence = await aliceRt.JoinDrawingAsync(wsId, drawing.Id);
        Assert.Single(initialPresence);

        var bobPresence = await bobRt.JoinDrawingAsync(wsId, drawing.Id);
        Assert.Equal(2, bobPresence.Count);

        var presenceEvent = await twoUsersPresent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, presenceEvent.Collaborators.Count);

        await bobRt.UpdateCursorAsync(drawing.Id, 42.5, 18.25, "Line");
        var cursorEvent = await cursorObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var bobCursor = Assert.Single(cursorEvent.Collaborators, c => c.DisplayName == "Bob");
        Assert.Equal(42.5, bobCursor.CursorWorldX);
        Assert.Equal(18.25, bobCursor.CursorWorldY);
        Assert.Equal("Line", bobCursor.ActiveTool);

        await aliceApi.AcquireLockAsync(wsId, drawing.Id);
        var lockEvent = await lockObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Alice", lockEvent.Lock!.HolderDisplayName);

        var bytes = await CloudTestServer.CreateSampleD2cadBytesAsync(2);
        await aliceApi.UploadDrawingContentAsync(wsId, drawing.Id, bytes, 1, "Live collab save");
        var revEvent = await revisionObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, revEvent.Version);
        Assert.Equal("Alice", revEvent.UpdatedByName);
    }

    [Fact]
    public async Task StaticWebRootServesWasmMimeTypesAndSpaFallback()
    {
        var webRoot = Path.Combine(Path.GetTempPath(), "d2dcad-static-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(webRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<!doctype html><title>Direct2dCad Web</title>");
            await File.WriteAllBytesAsync(Path.Combine(webRoot, "app.wasm"), [0x00, 0x61, 0x73, 0x6D]);

            using var server = new CloudTestServer(webRoot);
            using var http = server.CreateRawHttpClient();

            var index = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, index.StatusCode);
            Assert.Contains("Direct2dCad Web", await index.Content.ReadAsStringAsync());

            var wasm = await http.GetAsync("/app.wasm");
            Assert.Equal(HttpStatusCode.OK, wasm.StatusCode);
            Assert.Equal("application/wasm", wasm.Content.Headers.ContentType?.MediaType);

            var apiNotFound = await http.GetAsync("/api/v1/nonexistent");
            Assert.Equal(HttpStatusCode.NotFound, apiNotFound.StatusCode);
        }
        finally
        {
            if (Directory.Exists(webRoot))
                Directory.Delete(webRoot, recursive: true);
        }
    }

    [Fact]
    public async Task StaticWebRootNegotiatesBrotliAndGzipWithImmutableCacheHeaders()
    {
        var webRoot = Path.Combine(Path.GetTempPath(), "d2dcad-br-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(webRoot, "_framework"));
        Directory.CreateDirectory(Path.Combine(webRoot, "fonts"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<!doctype html><title>Web</title>");
            await File.WriteAllBytesAsync(Path.Combine(webRoot, "_framework", "app.wasm"), [0x00, 0x61, 0x73, 0x6D]);
            await File.WriteAllBytesAsync(Path.Combine(webRoot, "_framework", "app.wasm.br"), [0xDE, 0xAD, 0xBE, 0xEF]);
            await File.WriteAllBytesAsync(Path.Combine(webRoot, "_framework", "app.wasm.gz"), [0x1F, 0x8B, 0x08, 0x00]);
            await File.WriteAllBytesAsync(Path.Combine(webRoot, "fonts", "NotoSansCJK-Regular.otf"), [0x4F, 0x54, 0x54, 0x4F]);
            await File.WriteAllBytesAsync(Path.Combine(webRoot, "fonts", "NotoSansCJK-Regular.otf.br"), [0xCA, 0xFE]);

            using var server = new CloudTestServer(webRoot);
            using var http = server.CreateRawHttpClient();

            // 1. Brotli preferred over Gzip, preserving application/wasm Content-Type and immutable Cache-Control.
            using var brReq = new HttpRequestMessage(HttpMethod.Get, "/_framework/app.wasm");
            brReq.Headers.AcceptEncoding.ParseAdd("gzip, deflate, br");
            using var brResp = await http.SendAsync(brReq);
            Assert.Equal(HttpStatusCode.OK, brResp.StatusCode);
            Assert.Equal("application/wasm", brResp.Content.Headers.ContentType?.MediaType);
            Assert.Contains("br", brResp.Content.Headers.ContentEncoding);
            Assert.Contains("immutable", brResp.Headers.CacheControl?.ToString() ?? string.Empty);
            Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, await brResp.Content.ReadAsByteArrayAsync());

            // 2. Gzip fallback when client does not advertise Brotli.
            using var gzReq = new HttpRequestMessage(HttpMethod.Get, "/_framework/app.wasm");
            gzReq.Headers.AcceptEncoding.ParseAdd("gzip");
            using var gzResp = await http.SendAsync(gzReq);
            Assert.Equal(HttpStatusCode.OK, gzResp.StatusCode);
            Assert.Equal("application/wasm", gzResp.Content.Headers.ContentType?.MediaType);
            Assert.Contains("gzip", gzResp.Content.Headers.ContentEncoding);
            Assert.Equal(new byte[] { 0x1F, 0x8B, 0x08, 0x00 }, await gzResp.Content.ReadAsByteArrayAsync());

            // 3. Font served with Brotli, font/otf MIME type, and immutable caching.
            using var fontReq = new HttpRequestMessage(HttpMethod.Get, "/fonts/NotoSansCJK-Regular.otf");
            fontReq.Headers.AcceptEncoding.ParseAdd("br");
            using var fontResp = await http.SendAsync(fontReq);
            Assert.Equal(HttpStatusCode.OK, fontResp.StatusCode);
            Assert.Equal("font/otf", fontResp.Content.Headers.ContentType?.MediaType);
            Assert.Contains("br", fontResp.Content.Headers.ContentEncoding);
            Assert.Contains("immutable", fontResp.Headers.CacheControl?.ToString() ?? string.Empty);

            // 4. index.html gets no-cache so deployments take effect immediately.
            using var idxResp = await http.GetAsync("/index.html");
            Assert.Equal(HttpStatusCode.OK, idxResp.StatusCode);
            Assert.True(idxResp.Headers.CacheControl?.NoCache == true);
        }
        finally
        {
            if (Directory.Exists(webRoot))
                Directory.Delete(webRoot, recursive: true);
        }
    }
}
