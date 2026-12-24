using System.Text.Json.Serialization;

namespace Direct2dCad.Cloud.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<WorkspaceRole>))]
public enum WorkspaceRole
{
    Viewer = 0,
    Editor = 1,
    Owner = 2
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
    DateTimeOffset CreatedAtUtc);

public sealed record AuthResponse(
    string AccessToken,
    DateTimeOffset ExpiresAtUtc,
    UserProfileDto User,
    IReadOnlyList<WorkspaceDto> Workspaces);

public sealed record CreateWorkspaceRequest(string Name);

public sealed record AddWorkspaceMemberRequest(string Email, WorkspaceRole Role);

public sealed record WorkspaceMemberDto(
    Guid UserId,
    string Email,
    string DisplayName,
    WorkspaceRole Role,
    DateTimeOffset JoinedAtUtc);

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
    IReadOnlyList<string> ExportFormats);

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
}
