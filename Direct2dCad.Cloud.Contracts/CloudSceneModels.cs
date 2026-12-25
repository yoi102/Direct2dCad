namespace Direct2dCad.Cloud.Contracts;

public sealed record CadScenePointDto(double X, double Y);

public sealed record CadSceneSegmentDto(double X1, double Y1, double X2, double Y2);

public sealed record CadSceneBoundsDto(double MinX, double MinY, double MaxX, double MaxY);

public sealed record CadSceneLayerDto(
    long Id,
    string Name,
    string ColorHex,
    double LineWeight,
    bool IsVisible,
    bool IsLocked,
    bool IsFrozen = false);

public sealed record CadSceneEntityDto(
    long Id,
    string Kind,
    long LayerId,
    string Name,
    string ColorHex,
    bool UseLayerColor,
    double LineWeight,
    bool IsVisible = true,
    bool IsLocked = false,
    double? X1 = null,
    double? Y1 = null,
    double? X2 = null,
    double? Y2 = null,
    double? Cx = null,
    double? Cy = null,
    double? Radius = null,
    double? RadiusX = null,
    double? RadiusY = null,
    double? StartAngle = null,
    double? SweepAngle = null,
    double? Rotation = null,
    double? X = null,
    double? Y = null,
    double? Width = null,
    double? Height = null,
    double? CornerRadiusX = null,
    double? CornerRadiusY = null,
    IReadOnlyList<CadScenePointDto>? Points = null,
    bool? Closed = null,
    string? Text = null,
    double? TextHeight = null,
    string? DimKind = null,
    double? Px = null,
    double? Py = null,
    string? DisplayText = null,
    double? Measurement = null,
    IReadOnlyList<CadSceneSegmentDto>? Segments = null,
    bool ReadOnlyGeometry = false,
    string? LineType = null,
    string? FillPattern = null,
    string? FillColorHex = null,
    double? FillOpacity = null,
    string? BlockName = null,
    int? ZIndex = null);

public sealed record CadSceneDocumentDto(
    Guid DrawingId,
    Guid WorkspaceId,
    string Name,
    int Version,
    string Unit,
    bool CanEdit,
    CadSceneBoundsDto Bounds,
    IReadOnlyList<CadSceneLayerDto> Layers,
    IReadOnlyList<CadSceneEntityDto> Entities);

public sealed record SaveCadSceneRequest(
    int ExpectedVersion,
    string? Comment,
    IReadOnlyList<CadSceneLayerDto>? Layers,
    IReadOnlyList<CadSceneEntityDto> Entities);

public sealed record DrawingScenePatchEvent(
    Guid WorkspaceId,
    Guid DrawingId,
    Guid ActorUserId,
    string ActorName,
    string Op,
    IReadOnlyList<CadSceneEntityDto>? UpsertedEntities = null,
    IReadOnlyList<long>? DeletedEntityIds = null,
    IReadOnlyList<CadSceneLayerDto>? Layers = null);
