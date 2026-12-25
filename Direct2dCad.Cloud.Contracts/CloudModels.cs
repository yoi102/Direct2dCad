using System.Text.Json.Serialization;

namespace Direct2dCad.Cloud.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<WorkspaceRole>))]
public enum WorkspaceRole
{
    Viewer = 0,
    Editor = 1,
    Owner = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<WorkspacePlanTier>))]
public enum WorkspacePlanTier
{
    Free = 0,
    Pro = 1,
    Team = 2,
    Enterprise = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<CloudExportFormat>))]
public enum CloudExportFormat
{
    D2cad,
    Pdf,
    Svg,
    Dxf,
    Png
}

public sealed record RegisterRequest(string Email, string DisplayName, string Password);

public sealed record LoginRequest(string Email, string Password);

public sealed record RefreshTokenRequest(string RefreshToken);

public sealed record LogoutRequest(string? RefreshToken = null, bool RevokeAll = false);

public sealed record UserProfileDto(
    Guid Id,
    string Email,
    string DisplayName,
    DateTimeOffset CreatedAtUtc);

public sealed record WorkspaceDto(
    Guid Id,
    string Slug,
    string Name,
    WorkspaceRole Role,
    DateTimeOffset CreatedAtUtc,
    WorkspacePlanTier PlanTier = WorkspacePlanTier.Free);

public sealed record AuthResponse(
    string AccessToken,
    DateTimeOffset ExpiresAtUtc,
    UserProfileDto User,
    IReadOnlyList<WorkspaceDto> Workspaces,
    string? RefreshToken = null,
    DateTimeOffset? RefreshExpiresAtUtc = null);

public sealed record CreateWorkspaceRequest(string Name);

public sealed record UpdateWorkspaceRequest(string Name);

public sealed record UpdateProfileRequest(string DisplayName);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword, bool RevokeOtherSessions = true);

public sealed record UserSessionDto(
    Guid Id,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string? IpAddress,
    string? UserAgent,
    bool IsActive);

public sealed record CreateApiKeyRequest(string Name, WorkspaceRole Role = WorkspaceRole.Editor, int? ExpiresInDays = null);

public sealed record WorkspaceApiKeyDto(
    Guid Id,
    Guid WorkspaceId,
    string Name,
    string KeyPrefix,
    WorkspaceRole Role,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset? LastUsedAtUtc,
    string CreatedByName);

public sealed record CreatedWorkspaceApiKeyDto(
    WorkspaceApiKeyDto Key,
    string SecretKey);

public sealed record UpdateDrawingRequest(string Name, string? Description = null);

public sealed record DuplicateDrawingRequest(string? Name = null);

public sealed record CreateDrawingCommentRequest(string Body, double? WorldX = null, double? WorldY = null);

public sealed record UpdateDrawingCommentRequest(string? Body = null, bool? IsResolved = null);

public sealed record DrawingCommentDto(
    Guid Id,
    Guid DrawingId,
    Guid AuthorUserId,
    string AuthorName,
    string Body,
    double? WorldX,
    double? WorldY,
    bool IsResolved,
    string? ResolvedByName,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record UpdateWorkspacePlanRequest(WorkspacePlanTier PlanTier);

public sealed record WorkspaceUsageDto(
    Guid WorkspaceId,
    WorkspacePlanTier PlanTier,
    int DrawingCount,
    int MaxDrawings,
    long StorageBytes,
    long MaxStorageBytes,
    int MemberCount,
    int MaxMembers,
    int ActiveShareLinkCount,
    int MaxShareLinks);

public sealed record AddWorkspaceMemberRequest(string Email, WorkspaceRole Role);

public sealed record UpdateMemberRoleRequest(WorkspaceRole Role);

public sealed record WorkspaceMemberDto(
    Guid UserId,
    string Email,
    string DisplayName,
    WorkspaceRole Role,
    DateTimeOffset JoinedAtUtc);

public sealed record CreateInvitationRequest(string Email, WorkspaceRole Role, int ExpiresInHours = 168);

public sealed record WorkspaceInvitationDto(
    Guid Id,
    Guid WorkspaceId,
    string WorkspaceName,
    string Email,
    WorkspaceRole Role,
    string Token,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string InvitedByName,
    DateTimeOffset? AcceptedAtUtc = null);

public sealed record CreateShareLinkRequest(
    string? Label = null,
    string? Password = null,
    int? ExpiresInHours = null,
    bool AllowExport = true);

public sealed record DrawingShareLinkDto(
    Guid Id,
    Guid DrawingId,
    string Token,
    string SharePath,
    string? Label,
    bool RequiresPassword,
    bool AllowExport,
    int ViewCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset? LastAccessedAtUtc,
    string CreatedByName);

public sealed record PublicShareInfoDto(
    string Token,
    string DrawingName,
    string WorkspaceName,
    int Version,
    int EntityCount,
    string? Label,
    bool RequiresPassword,
    bool AllowExport,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ExpiresAtUtc);

public sealed record UnlockShareRequest(string Password);

public sealed record UnlockShareResponse(string AccessToken, DateTimeOffset ExpiresAtUtc);

public sealed record AuditLogEntryDto(
    Guid Id,
    Guid? WorkspaceId,
    Guid? ActorUserId,
    string ActorEmail,
    string Action,
    string ResourceType,
    string? ResourceId,
    string Summary,
    string? IpAddress,
    DateTimeOffset CreatedAtUtc);

public sealed record ReadinessCheckDto(string Status, long DurationMs, string? Detail = null);

public sealed record ServerReadinessDto(
    string Status,
    DateTimeOffset Utc,
    IReadOnlyDictionary<string, ReadinessCheckDto> Checks);

public sealed record DrawingLockDto(
    Guid DrawingId,
    Guid HolderUserId,
    string HolderDisplayName,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record DrawingSummaryDto(
    Guid Id,
    Guid WorkspaceId,
    string Name,
    string? Description,
    int CurrentVersion,
    long SizeBytes,
    int EntityCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string UpdatedByName,
    DrawingLockDto? ActiveLock,
    string ThumbnailUrl);

public sealed record DrawingRevisionDto(
    int Version,
    long SizeBytes,
    int EntityCount,
    string Sha256,
    string? Comment,
    DateTimeOffset CreatedAtUtc,
    string CreatedByName);

public sealed record CreateDrawingRequest(string Name, string? Description = null);

public sealed record SaveDrawingResponse(
    Guid DrawingId,
    int Version,
    string Sha256,
    long SizeBytes,
    int EntityCount,
    DateTimeOffset UpdatedAtUtc);

public sealed record RestoreRevisionRequest(string? Comment = null);

public sealed record DrawingPresenceDto(
    Guid UserId,
    string DisplayName,
    DateTimeOffset JoinedAtUtc,
    double? CursorWorldX,
    double? CursorWorldY,
    string? ActiveTool);

public sealed record DrawingChangedEvent(
    Guid WorkspaceId,
    Guid DrawingId,
    int Version,
    Guid UpdatedByUserId,
    string UpdatedByName,
    DateTimeOffset UpdatedAtUtc,
    string? Comment);

public sealed record DrawingLockChangedEvent(
    Guid WorkspaceId,
    Guid DrawingId,
    DrawingLockDto? Lock);

public sealed record DrawingPresenceChangedEvent(
    Guid WorkspaceId,
    Guid DrawingId,
    IReadOnlyList<DrawingPresenceDto> Collaborators);

public sealed record CloudApiErrorDto(
    string Code,
    string Message,
    int? CurrentVersion = null,
    DrawingLockDto? ActiveLock = null);

public sealed record ServerCapabilitiesDto(
    string Product,
    string Version,
    string DatabaseProvider,
    bool AllowsSelfRegistration,
    bool RealtimeEnabled,
    IReadOnlyList<string> ExportFormats,
    string? DemoAccountEmail = null,
    string? DemoAccountPassword = null);

public sealed class CloudApiException : Exception
{
    public System.Net.HttpStatusCode StatusCode { get; }
    public string ErrorCode { get; }
    public int? CurrentVersion { get; }
    public DrawingLockDto? ActiveLock { get; }

    public CloudApiException(
        System.Net.HttpStatusCode statusCode,
        string errorCode,
        string message,
        int? currentVersion = null,
        DrawingLockDto? activeLock = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        CurrentVersion = currentVersion;
        ActiveLock = activeLock;
    }
}

public static class CloudHubEvents
{
    public const string HubPath = "/hubs/collaboration";
    public const string PresenceUpdated = "PresenceUpdated";
    public const string DrawingChanged = "DrawingChanged";
    public const string LockChanged = "LockChanged";
    public const string ScenePatch = "ScenePatch";
}

// --- Recycle Bin, Password Reset, Billing & AI CAD Suite ---

public sealed record DeletedDrawingSummaryDto(
    Guid Id,
    Guid WorkspaceId,
    string Name,
    string? Description,
    int CurrentVersion,
    int EntityCount,
    long SizeBytes,
    DateTimeOffset DeletedAtUtc,
    DateTimeOffset PurgeAtUtc,
    string DeletedByName);

public sealed record ForgotPasswordRequest(string Email);

public sealed record ForgotPasswordResponse(bool Sent, string? DevResetToken = null);

public sealed record ResetPasswordRequest(string Token, string NewPassword);

public sealed record CreateCheckoutRequest(
    WorkspacePlanTier TargetPlan,
    string? SuccessUrl = null,
    string? CancelUrl = null);

public sealed record CheckoutSessionDto(
    string SessionId,
    string CheckoutUrl,
    WorkspacePlanTier TargetPlan,
    string Currency,
    long AmountCents,
    bool SimulatedMode);

public sealed record BillingEventDto(
    Guid Id,
    string EventType,
    WorkspacePlanTier PlanTier,
    long AmountCents,
    string Currency,
    string Status,
    string Summary,
    DateTimeOffset CreatedAtUtc);

public sealed record WorkspaceAiSettingsDto(
    string Provider,
    string Endpoint,
    string Model,
    bool HasApiKey,
    string? MaskedApiKey,
    int DailyUsed,
    int DailyLimit,
    bool VisionSupported);

public sealed record UpdateWorkspaceAiSettingsRequest(
    string Provider,
    string? Endpoint = null,
    string? Model = null,
    string? ApiKey = null,
    bool ClearApiKey = false);

public sealed record CadAiChatTurnDto(string Role, string Content);

public sealed record CadAiChatRequest(
    string Prompt,
    IReadOnlyList<CadSceneLayerDto> Layers,
    IReadOnlyList<CadSceneEntityDto> Entities,
    IReadOnlyList<long>? SelectedEntityIds = null,
    IReadOnlyList<CadAiChatTurnDto>? History = null,
    string? SketchImageDataUrl = null);

public sealed record CadAiToolReceiptDto(
    string Tool,
    string Summary,
    bool Succeeded);

public sealed record CadAiChatResponse(
    string Reply,
    string ProviderUsed,
    string ModelUsed,
    IReadOnlyList<CadAiToolReceiptDto> ToolReceipts,
    IReadOnlyList<CadSceneLayerDto> AddedLayers,
    IReadOnlyList<CadSceneEntityDto> AddedEntities,
    IReadOnlyList<CadSceneEntityDto> UpdatedEntities,
    IReadOnlyList<long> DeletedEntityIds,
    int DailyUsed,
    int DailyLimit);

public sealed record CadAuditIssueDto(
    string Id,
    string Code,
    string Severity,
    string Title,
    string Description,
    double? WorldX,
    double? WorldY,
    IReadOnlyList<long> AffectedEntityIds,
    bool AutoFixable);

public sealed record CadAuditRequest(
    IReadOnlyList<CadSceneLayerDto> Layers,
    IReadOnlyList<CadSceneEntityDto> Entities);

public sealed record CadAuditResponse(
    int Score,
    int IssueCount,
    IReadOnlyList<CadAuditIssueDto> Issues,
    string Summary);

public sealed record CadBomLayerRowDto(
    string LayerName,
    int EntityCount,
    double TotalLength,
    double TotalArea);

public sealed record CadBomHoleGroupDto(
    double Diameter,
    int Count,
    string LayerName);

public sealed record CadBomResponse(
    int TotalEntities,
    double TotalLength,
    double TotalArea,
    double EnvelopeWidth,
    double EnvelopeHeight,
    IReadOnlyList<CadBomLayerRowDto> ByLayer,
    IReadOnlyList<CadBomHoleGroupDto> HoleSchedule,
    string Csv,
    string Markdown);
