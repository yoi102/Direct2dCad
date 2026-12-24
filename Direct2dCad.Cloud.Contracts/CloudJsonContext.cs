using System.Text.Json.Serialization;

namespace Direct2dCad.Cloud.Contracts;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RegisterRequest))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(UserProfileDto))]
[JsonSerializable(typeof(WorkspaceDto))]
[JsonSerializable(typeof(IReadOnlyList<WorkspaceDto>))]
[JsonSerializable(typeof(AuthResponse))]
[JsonSerializable(typeof(CreateWorkspaceRequest))]
[JsonSerializable(typeof(AddWorkspaceMemberRequest))]
[JsonSerializable(typeof(WorkspaceMemberDto))]
[JsonSerializable(typeof(IReadOnlyList<WorkspaceMemberDto>))]
[JsonSerializable(typeof(DrawingLockDto))]
[JsonSerializable(typeof(DrawingSummaryDto))]
[JsonSerializable(typeof(IReadOnlyList<DrawingSummaryDto>))]
[JsonSerializable(typeof(DrawingRevisionDto))]
[JsonSerializable(typeof(IReadOnlyList<DrawingRevisionDto>))]
[JsonSerializable(typeof(CreateDrawingRequest))]
[JsonSerializable(typeof(SaveDrawingResponse))]
[JsonSerializable(typeof(RestoreRevisionRequest))]
[JsonSerializable(typeof(DrawingPresenceDto))]
[JsonSerializable(typeof(IReadOnlyList<DrawingPresenceDto>))]
[JsonSerializable(typeof(DrawingChangedEvent))]
[JsonSerializable(typeof(DrawingLockChangedEvent))]
[JsonSerializable(typeof(DrawingPresenceChangedEvent))]
[JsonSerializable(typeof(CloudApiErrorDto))]
[JsonSerializable(typeof(ServerCapabilitiesDto))]
public partial class CloudJsonContext : JsonSerializerContext;
