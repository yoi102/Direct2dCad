using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Entities;

public sealed class CadBlockReference : CadEntity, ICadGraphicStyledEntity
{
    private CadRectD _resolvedBounds;

    public BlockId DefinitionBlockId { get; private set; }
    public CadPointD Position { get; private set; }
    public double RotationRadians { get; private set; }
    public double ScaleX { get; private set; }
    public double ScaleY { get; private set; }

    public override CadRectD Bounds => _resolvedBounds.IsEmpty
        ? CadRectD.FromLTRB(Position.X, Position.Y, Position.X, Position.Y)
        : _resolvedBounds;
    public StyleId? GraphicStyleId { get; private set; }

    internal CadBlockReference(
        EntityId id,
        LayerId layerId,
        BlockId ownerBlockId,
        BlockId definitionBlockId,
        CadPointD position,
        double rotationRadians = 0,
        double scaleX = 1.0,
        double scaleY = 1.0,
        string name = "")
        : base(id, layerId, ownerBlockId, name)
    {
        DefinitionBlockId = definitionBlockId;
        Position = GuardFinite(position, nameof(position));
        RotationRadians = GuardFinite(rotationRadians, nameof(rotationRadians));
        ScaleX = GuardNonZero(scaleX, nameof(scaleX));
        ScaleY = GuardNonZero(scaleY, nameof(scaleY));
        _resolvedBounds = CadRectD.Empty;
    }

    internal void SetDefinitionBlockInternal(BlockId definitionBlockId) => DefinitionBlockId = definitionBlockId;

    internal void SetPosition(CadPointD position) => Position = GuardFinite(position, nameof(position));

    internal void SetRotation(double rotationRadians) => RotationRadians = GuardFinite(rotationRadians, nameof(rotationRadians));

    internal void SetScale(double scaleX, double scaleY)
    {
        ScaleX = GuardNonZero(scaleX, nameof(scaleX));
        ScaleY = GuardNonZero(scaleY, nameof(scaleY));
    }

    internal bool SetResolvedBounds(CadRectD bounds)
    {
        if (_resolvedBounds.NearEquals(bounds))
            return false;

        _resolvedBounds = bounds;
        return true;
    }

    private static double GuardNonZero(double value, string paramName)
    {
        return !double.IsFinite(value) || Math.Abs(value) <= 1e-9
            ? throw new ArgumentOutOfRangeException(paramName)
            : value;
    }

    private static double GuardFinite(double value, string paramName) =>
        double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(paramName);

    private static CadPointD GuardFinite(CadPointD point, string paramName) =>
        double.IsFinite(point.X) && double.IsFinite(point.Y)
            ? point
            : throw new ArgumentOutOfRangeException(paramName);

    internal void SetGraphicStyleInternal(StyleId? styleId) => GraphicStyleId = styleId;
    void ICadGraphicStyledEntity.SetGraphicStyleInternal(StyleId? styleId) => SetGraphicStyleInternal(styleId);
}
