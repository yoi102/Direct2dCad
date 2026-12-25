using System.Net.Http.Headers;
using System.Text.Json;

namespace Direct2dCad.Cloud.Contracts;

/// <summary>
/// Cross-platform HTTP client for <c>Direct2dCad.Server</c>. Works identically in Browser WebAssembly,
/// Desktop Avalonia, and automated tests.
/// </summary>
public sealed class CadCloudApiClient : IDisposable
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = CloudJsonContext.Default
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private string? _accessToken;
    private string? _apiKey;

    public CadCloudApiClient(string baseUrl, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new ArgumentException("Server base URL cannot be empty.", nameof(baseUrl));
        var normalized = baseUrl.Trim().TrimEnd('/') + "/";
        BaseUri = new Uri(normalized, UriKind.Absolute);
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        if (_http.BaseAddress is null)
            _http.BaseAddress = BaseUri;
    }

    public Uri BaseUri { get; }
    public string? AccessToken => _accessToken;
    public string? ApiKey => _apiKey;
    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(_accessToken) || !string.IsNullOrWhiteSpace(_apiKey);

    public void SetAccessToken(string? token) =>
        _accessToken = string.IsNullOrWhiteSpace(token) ? null : token.Trim();

    public void SetApiKey(string? apiKey) =>
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    public Task<ServerCapabilitiesDto> GetCapabilitiesAsync(CancellationToken ct = default) =>
        SendJsonAsync<ServerCapabilitiesDto>(HttpMethod.Get, "api/v1/capabilities", null, ct);

    public async Task<AuthResponse> RegisterAsync(RegisterRequest request, CancellationToken ct = default)
    {
        var response = await SendJsonAsync<AuthResponse>(HttpMethod.Post, "api/v1/auth/register", request, ct);
        SetAccessToken(response.AccessToken);
        return response;
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        var response = await SendJsonAsync<AuthResponse>(HttpMethod.Post, "api/v1/auth/login", request, ct);
        SetAccessToken(response.AccessToken);
        return response;
    }

    public Task<AuthResponse> GetMeAsync(CancellationToken ct = default) =>
        SendJsonAsync<AuthResponse>(HttpMethod.Get, "api/v1/auth/me", null, ct);

    public async Task<AuthResponse> RefreshTokenAsync(string refreshToken, CancellationToken ct = default)
    {
        var response = await SendJsonAsync<AuthResponse>(
            HttpMethod.Post,
            "api/v1/auth/refresh",
            new RefreshTokenRequest(refreshToken),
            ct);
        SetAccessToken(response.AccessToken);
        return response;
    }

    public async Task LogoutAsync(string? refreshToken = null, bool revokeAll = false, CancellationToken ct = default)
    {
        using var request = CreateRequest(HttpMethod.Post, "api/v1/auth/logout");
        request.Content = JsonContent.Create(new LogoutRequest(refreshToken, revokeAll), options: JsonOptions);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        SetAccessToken(null);
    }

    public Task<ServerReadinessDto> GetReadinessAsync(CancellationToken ct = default) =>
        SendJsonAsync<ServerReadinessDto>(HttpMethod.Get, "readyz", null, ct);

    public Task<UserProfileDto> UpdateProfileAsync(UpdateProfileRequest request, CancellationToken ct = default) =>
        SendJsonAsync<UserProfileDto>(HttpMethod.Patch, "api/v1/auth/profile", request, ct);

    public async Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Post, "api/v1/auth/change-password");
        req.Content = JsonContent.Create(request, options: JsonOptions);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
    }

    public Task<IReadOnlyList<UserSessionDto>> ListSessionsAsync(CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<UserSessionDto>>(HttpMethod.Get, "api/v1/auth/sessions", null, ct);

    public async Task RevokeSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Delete, $"api/v1/auth/sessions/{sessionId:D}");
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
    }

    public Task<WorkspaceDto> UpdateWorkspaceAsync(Guid workspaceId, UpdateWorkspaceRequest request, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceDto>(HttpMethod.Patch, $"api/v1/workspaces/{workspaceId:D}", request, ct);

    public Task<CreatedWorkspaceApiKeyDto> CreateApiKeyAsync(Guid workspaceId, CreateApiKeyRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CreatedWorkspaceApiKeyDto>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/api-keys", request, ct);

    public Task<IReadOnlyList<WorkspaceApiKeyDto>> ListApiKeysAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<WorkspaceApiKeyDto>>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/api-keys", null, ct);

    public async Task RevokeApiKeyAsync(Guid workspaceId, Guid apiKeyId, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Delete, $"api/v1/workspaces/{workspaceId:D}/api-keys/{apiKeyId:D}");
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
    }

    public Task<DrawingSummaryDto> UpdateDrawingAsync(Guid workspaceId, Guid drawingId, UpdateDrawingRequest request, CancellationToken ct = default) =>
        SendJsonAsync<DrawingSummaryDto>(HttpMethod.Patch, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}", request, ct);

    public Task<DrawingSummaryDto> DuplicateDrawingAsync(Guid workspaceId, Guid drawingId, DuplicateDrawingRequest? request = null, CancellationToken ct = default) =>
        SendJsonAsync<DrawingSummaryDto>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/duplicate", request ?? new DuplicateDrawingRequest(), ct);

    public Task<IReadOnlyList<DrawingCommentDto>> ListCommentsAsync(Guid workspaceId, Guid drawingId, CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<DrawingCommentDto>>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/comments", null, ct);

    public Task<DrawingCommentDto> CreateCommentAsync(Guid workspaceId, Guid drawingId, CreateDrawingCommentRequest request, CancellationToken ct = default) =>
        SendJsonAsync<DrawingCommentDto>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/comments", request, ct);

    public Task<DrawingCommentDto> UpdateCommentAsync(Guid workspaceId, Guid drawingId, Guid commentId, UpdateDrawingCommentRequest request, CancellationToken ct = default) =>
        SendJsonAsync<DrawingCommentDto>(HttpMethod.Patch, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/comments/{commentId:D}", request, ct);

    public async Task DeleteCommentAsync(Guid workspaceId, Guid drawingId, Guid commentId, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Delete, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/comments/{commentId:D}");
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
    }

    public async Task<IReadOnlyList<DrawingCommentDto>> GetPublicShareCommentsAsync(string token, string? shareAccessToken = null, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, $"api/v1/shares/{Uri.EscapeDataString(token)}/comments");
        if (!string.IsNullOrWhiteSpace(shareAccessToken))
            req.Headers.Add("X-Share-Token", shareAccessToken);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<IReadOnlyList<DrawingCommentDto>>(JsonOptions, ct))!;
    }

    public Task<ForgotPasswordResponse> ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken ct = default) =>
        SendJsonAsync<ForgotPasswordResponse>(HttpMethod.Post, "api/v1/auth/forgot-password", request, ct);

    public async Task ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Post, "api/v1/auth/reset-password");
        req.Content = JsonContent.Create(request, options: JsonOptions);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
    }

    public Task<IReadOnlyList<DeletedDrawingSummaryDto>> ListTrashDrawingsAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<DeletedDrawingSummaryDto>>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/drawings/trash", null, ct);

    public Task<DrawingSummaryDto> RestoreDrawingFromTrashAsync(Guid workspaceId, Guid drawingId, CancellationToken ct = default) =>
        SendJsonAsync<DrawingSummaryDto>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/restore-trash", null, ct);

    public async Task PermanentlyDeleteDrawingAsync(Guid workspaceId, Guid drawingId, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Delete, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/permanent");
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
    }

    public Task<CheckoutSessionDto> CreateCheckoutSessionAsync(Guid workspaceId, CreateCheckoutRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CheckoutSessionDto>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/billing/checkout", request, ct);

    public Task<IReadOnlyList<BillingEventDto>> ListBillingEventsAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<BillingEventDto>>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/billing/events", null, ct);

    public Task<WorkspaceAiSettingsDto> GetWorkspaceAiSettingsAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceAiSettingsDto>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/ai/settings", null, ct);

    public Task<WorkspaceAiSettingsDto> UpdateWorkspaceAiSettingsAsync(Guid workspaceId, UpdateWorkspaceAiSettingsRequest request, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceAiSettingsDto>(HttpMethod.Put, $"api/v1/workspaces/{workspaceId:D}/ai/settings", request, ct);

    public Task<CadAiChatResponse> SendAiChatAsync(Guid workspaceId, Guid drawingId, CadAiChatRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CadAiChatResponse>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/ai/chat", request, ct);

    public Task<CadAuditResponse> RunAiAuditAsync(Guid workspaceId, Guid drawingId, CadAuditRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CadAuditResponse>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/ai/audit", request, ct);

    public Task<CadBomResponse> ComputeAiBomAsync(Guid workspaceId, Guid drawingId, CadAuditRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CadBomResponse>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/ai/bom", request, ct);

    public Task<IReadOnlyList<WorkspaceDto>> ListWorkspacesAsync(CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<WorkspaceDto>>(HttpMethod.Get, "api/v1/workspaces", null, ct);

    public Task<WorkspaceDto> CreateWorkspaceAsync(CreateWorkspaceRequest request, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceDto>(HttpMethod.Post, "api/v1/workspaces", request, ct);

    public Task<WorkspaceUsageDto> GetWorkspaceUsageAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceUsageDto>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/usage", null, ct);

    public Task<WorkspaceUsageDto> UpdateWorkspacePlanAsync(Guid workspaceId, WorkspacePlanTier planTier, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceUsageDto>(
            HttpMethod.Patch,
            $"api/v1/workspaces/{workspaceId:D}/plan",
            new UpdateWorkspacePlanRequest(planTier),
            ct);

    public Task<IReadOnlyList<WorkspaceMemberDto>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<WorkspaceMemberDto>>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/members", null, ct);

    public Task<WorkspaceMemberDto> AddOrUpdateMemberAsync(Guid workspaceId, AddWorkspaceMemberRequest request, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceMemberDto>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/members", request, ct);

    public Task<WorkspaceMemberDto> UpdateMemberRoleAsync(Guid workspaceId, Guid memberUserId, WorkspaceRole role, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceMemberDto>(
            HttpMethod.Patch,
            $"api/v1/workspaces/{workspaceId:D}/members/{memberUserId:D}",
            new UpdateMemberRoleRequest(role),
            ct);

    public async Task RemoveMemberAsync(Guid workspaceId, Guid memberUserId, CancellationToken ct = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"api/v1/workspaces/{workspaceId:D}/members/{memberUserId:D}");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public Task<WorkspaceInvitationDto> CreateInvitationAsync(Guid workspaceId, CreateInvitationRequest request, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceInvitationDto>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/invitations", request, ct);

    public Task<IReadOnlyList<WorkspaceInvitationDto>> ListInvitationsAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<WorkspaceInvitationDto>>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/invitations", null, ct);

    public async Task RevokeInvitationAsync(Guid workspaceId, Guid invitationId, CancellationToken ct = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"api/v1/workspaces/{workspaceId:D}/invitations/{invitationId:D}");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public Task<WorkspaceDto> AcceptInvitationAsync(string token, CancellationToken ct = default) =>
        SendJsonAsync<WorkspaceDto>(HttpMethod.Post, $"api/v1/invitations/{Uri.EscapeDataString(token)}/accept", null, ct);

    public Task<IReadOnlyList<AuditLogEntryDto>> ListAuditLogsAsync(
        Guid workspaceId,
        int limit = 50,
        string? action = null,
        CancellationToken ct = default)
    {
        var url = $"api/v1/workspaces/{workspaceId:D}/audit-logs?limit={limit}";
        if (!string.IsNullOrWhiteSpace(action))
            url += $"&action={Uri.EscapeDataString(action)}";
        return SendJsonAsync<IReadOnlyList<AuditLogEntryDto>>(HttpMethod.Get, url, null, ct);
    }

    public Task<CadSceneDocumentDto> GetDrawingSceneAsync(
        Guid workspaceId,
        Guid drawingId,
        int? version = null,
        CancellationToken ct = default)
    {
        var url = $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/scene" +
                  (version is { } v ? $"?version={v}" : string.Empty);
        return SendJsonAsync<CadSceneDocumentDto>(HttpMethod.Get, url, null, ct);
    }

    public Task<SaveDrawingResponse> SaveDrawingSceneAsync(
        Guid workspaceId,
        Guid drawingId,
        SaveCadSceneRequest request,
        CancellationToken ct = default) =>
        SendJsonAsync<SaveDrawingResponse>(
            HttpMethod.Put,
            $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/scene",
            request,
            ct);

    public Task<DrawingShareLinkDto> CreateShareLinkAsync(
        Guid workspaceId,
        Guid drawingId,
        CreateShareLinkRequest request,
        CancellationToken ct = default) =>
        SendJsonAsync<DrawingShareLinkDto>(
            HttpMethod.Post,
            $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/shares",
            request,
            ct);

    public Task<IReadOnlyList<DrawingShareLinkDto>> ListShareLinksAsync(
        Guid workspaceId,
        Guid drawingId,
        CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<DrawingShareLinkDto>>(
            HttpMethod.Get,
            $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/shares",
            null,
            ct);

    public async Task RevokeShareLinkAsync(Guid workspaceId, Guid drawingId, Guid shareId, CancellationToken ct = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/shares/{shareId:D}");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public Task<PublicShareInfoDto> GetPublicShareInfoAsync(string token, CancellationToken ct = default) =>
        SendJsonAsync<PublicShareInfoDto>(HttpMethod.Get, $"api/v1/shares/{Uri.EscapeDataString(token)}", null, ct);

    public Task<UnlockShareResponse> UnlockPublicShareAsync(string token, string password, CancellationToken ct = default) =>
        SendJsonAsync<UnlockShareResponse>(
            HttpMethod.Post,
            $"api/v1/shares/{Uri.EscapeDataString(token)}/unlock",
            new UnlockShareRequest(password),
            ct);

    public async Task<CadSceneDocumentDto> GetPublicShareSceneAsync(
        string token,
        string? shareAccessToken = null,
        CancellationToken ct = default)
    {
        using var request = CreateRequest(HttpMethod.Get, $"api/v1/shares/{Uri.EscapeDataString(token)}/scene");
        if (!string.IsNullOrWhiteSpace(shareAccessToken))
            request.Headers.Add("X-Share-Token", shareAccessToken);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<CadSceneDocumentDto>(JsonOptions, ct))!;
    }

    public async Task<byte[]> GetPublicShareThumbnailAsync(
        string token,
        string? shareAccessToken = null,
        int width = 480,
        int height = 320,
        bool darkTheme = true,
        CancellationToken ct = default)
    {
        var theme = darkTheme ? "dark" : "light";
        using var request = CreateRequest(
            HttpMethod.Get,
            $"api/v1/shares/{Uri.EscapeDataString(token)}/thumbnail?width={width}&height={height}&theme={theme}");
        if (!string.IsNullOrWhiteSpace(shareAccessToken))
            request.Headers.Add("X-Share-Token", shareAccessToken);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<(byte[] Bytes, string ContentType, string FileName)> ExportPublicShareAsync(
        string token,
        CloudExportFormat format,
        string? shareAccessToken = null,
        CancellationToken ct = default)
    {
        var formatSegment = format.ToString().ToLowerInvariant();
        using var request = CreateRequest(HttpMethod.Get, $"api/v1/shares/{Uri.EscapeDataString(token)}/export/{formatSegment}");
        if (!string.IsNullOrWhiteSpace(shareAccessToken))
            request.Headers.Add("X-Share-Token", shareAccessToken);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                       ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                       ?? $"shared.{formatSegment}";
        return (bytes, contentType, fileName);
    }

    public Task<IReadOnlyList<DrawingSummaryDto>> ListDrawingsAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<DrawingSummaryDto>>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/drawings", null, ct);

    public Task<DrawingSummaryDto> GetDrawingAsync(Guid workspaceId, Guid drawingId, CancellationToken ct = default) =>
        SendJsonAsync<DrawingSummaryDto>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}", null, ct);

    public Task<DrawingSummaryDto> CreateDrawingAsync(Guid workspaceId, CreateDrawingRequest request, CancellationToken ct = default) =>
        SendJsonAsync<DrawingSummaryDto>(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/drawings", request, ct);

    public async Task<DrawingSummaryDto> ImportDxfDrawingAsync(
        Guid workspaceId,
        string name,
        byte[] dxfBytes,
        string? sourceUnit = null,
        CancellationToken ct = default)
    {
        var query = $"name={Uri.EscapeDataString(name)}";
        if (!string.IsNullOrWhiteSpace(sourceUnit))
            query += $"&unit={Uri.EscapeDataString(sourceUnit)}";
        using var request = CreateRequest(HttpMethod.Post, $"api/v1/workspaces/{workspaceId:D}/drawings/import-dxf?{query}");
        request.Content = new ByteArrayContent(dxfBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dxf");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<DrawingSummaryDto>(JsonOptions, ct))!;
    }

    public async Task<(byte[] Content, int Version)> DownloadDrawingContentAsync(
        Guid workspaceId,
        Guid drawingId,
        int? version = null,
        CancellationToken ct = default)
    {
        var url = $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/content" +
                  (version is { } v ? $"?version={v}" : string.Empty);
        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var resolvedVersion = version ?? ParseVersionHeader(response);
        return (bytes, resolvedVersion);
    }

    public async Task<SaveDrawingResponse> UploadDrawingContentAsync(
        Guid workspaceId,
        Guid drawingId,
        byte[] d2cadBytes,
        int expectedVersion,
        string? comment = null,
        CancellationToken ct = default)
    {
        var url = $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/content?expectedVersion={expectedVersion}";
        if (!string.IsNullOrWhiteSpace(comment))
            url += $"&comment={Uri.EscapeDataString(comment)}";
        using var request = CreateRequest(HttpMethod.Put, url);
        request.Content = new ByteArrayContent(d2cadBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<SaveDrawingResponse>(JsonOptions, ct))!;
    }

    public Task<IReadOnlyList<DrawingRevisionDto>> ListRevisionsAsync(Guid workspaceId, Guid drawingId, CancellationToken ct = default) =>
        SendJsonAsync<IReadOnlyList<DrawingRevisionDto>>(HttpMethod.Get, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/revisions", null, ct);

    public Task<SaveDrawingResponse> RestoreRevisionAsync(
        Guid workspaceId,
        Guid drawingId,
        int version,
        string? comment = null,
        CancellationToken ct = default) =>
        SendJsonAsync<SaveDrawingResponse>(
            HttpMethod.Post,
            $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/revisions/{version}/restore",
            new RestoreRevisionRequest(comment),
            ct);

    public async Task DeleteDrawingAsync(Guid workspaceId, Guid drawingId, CancellationToken ct = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public Task<DrawingLockDto> AcquireLockAsync(Guid workspaceId, Guid drawingId, int ttlSeconds = 300, CancellationToken ct = default) =>
        SendJsonAsync<DrawingLockDto>(
            HttpMethod.Post,
            $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/lock?ttlSeconds={ttlSeconds}",
            null,
            ct);

    public async Task ReleaseLockAsync(Guid workspaceId, Guid drawingId, CancellationToken ct = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/lock");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task<byte[]> GetThumbnailAsync(
        Guid workspaceId,
        Guid drawingId,
        int width = 480,
        int height = 320,
        bool darkTheme = true,
        CancellationToken ct = default)
    {
        var theme = darkTheme ? "dark" : "light";
        using var request = CreateRequest(
            HttpMethod.Get,
            $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/thumbnail?width={width}&height={height}&theme={theme}");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<(byte[] Bytes, string ContentType, string FileName)> ExportDrawingAsync(
        Guid workspaceId,
        Guid drawingId,
        CloudExportFormat format,
        int? width = null,
        int? height = null,
        bool darkTheme = false,
        CancellationToken ct = default)
    {
        var formatSegment = format.ToString().ToLowerInvariant();
        var url = $"api/v1/workspaces/{workspaceId:D}/drawings/{drawingId:D}/export/{formatSegment}?theme={(darkTheme ? "dark" : "light")}";
        if (width is { } w) url += $"&width={w}";
        if (height is { } h) url += $"&height={h}";
        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                       ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                       ?? $"drawing.{formatSegment}";
        return (bytes, contentType, fileName);
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string relativeUrl, object? body, CancellationToken ct)
    {
        using var request = CreateRequest(method, relativeUrl);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: JsonOptions);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct))!;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativeUrl)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseUri, relativeUrl));
        if (!string.IsNullOrWhiteSpace(_accessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        else if (!string.IsNullOrWhiteSpace(_apiKey))
            request.Headers.Add("X-Api-Key", _apiKey);
        return request;
    }

    private static int ParseVersionHeader(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-Cad-Version", out var values) &&
            int.TryParse(values.FirstOrDefault(), out var version))
        {
            return version;
        }
        if (response.Headers.ETag?.Tag is { } tag)
        {
            var trimmed = tag.Trim('"', 'v', 'V');
            if (int.TryParse(trimmed, out var etagVersion))
                return etagVersion;
        }
        return 1;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        CloudApiErrorDto? error = null;
        string? raw = null;
        try
        {
            raw = await response.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(raw))
                error = JsonSerializer.Deserialize<CloudApiErrorDto>(raw, JsonOptions);
        }
        catch
        {
            // Fall back to HTTP status text.
        }

        throw new CloudApiException(
            response.StatusCode,
            error?.Code ?? response.StatusCode.ToString(),
            error?.Message ?? (string.IsNullOrWhiteSpace(raw) ? $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})" : raw),
            error?.CurrentVersion,
            error?.ActiveLock);
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
