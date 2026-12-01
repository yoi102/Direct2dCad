using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Entities;

public abstract class CadEntity : IEquatable<CadEntity>
{
    private CadDocument? _ownerDocument;

    public EntityId Id { get; }
    public string Name { get; private set; }
    public LayerId LayerId { get; private set; }

    /// <summary>
    /// The BlockDefinition this entity belongs to. ModelSpace is itself a BlockDefinition.
    /// </summary>
    public BlockId OwnerBlockId { get; private set; }

    public bool IsLocked { get; private set; }
    public bool IsErased { get; private set; }
    public bool IsVisible { get; private set; } = true;
    public CadLineWeight? LineWeight { get; private set; }
    public CadColorSource ColorSource { get; private set; } = CadColorSource.ByLayer;
    public bool UseLayerColor => ColorSource == CadColorSource.ByLayer;
    public bool UseLayerLineWeight { get; private set; } = true;
    public CadStrokeStyle StrokeStyle { get; private set; } = CadStrokeStyle.Default;
    public int ZIndex { get; private set; }

    public abstract CadRectD Bounds { get; }

    protected CadEntity(EntityId id, LayerId layerId, BlockId ownerBlockId, string name = "")
    {
        Id = id;
        LayerId = layerId;
        OwnerBlockId = ownerBlockId;
        Name = name ?? string.Empty;
    }

    internal void Rename(string name) => Name = name ?? string.Empty;

    internal void SetLocked(bool locked) => IsLocked = locked;

    internal void SetVisible(bool visible) => IsVisible = visible;

    internal void SetLineWeight(CadLineWeight? lineWeight)
    {
        if (lineWeight is { IsByLayer: true })
        {
            UseLayerLineWeight = true;
            return;
        }

        LineWeight = lineWeight;
        UseLayerLineWeight = lineWeight is null;
    }

    internal void SetLineWeightState(CadLineWeight? lineWeight, bool useLayerLineWeight)
    {
        LineWeight = lineWeight is { IsByLayer: true } ? null : lineWeight;
        // No weight with useLayerLineWeight false is a real state: the entity takes the
        // weight of its graphic style. Only an explicit by-layer weight forces the layer.
        UseLayerLineWeight = useLayerLineWeight || lineWeight is { IsByLayer: true };
    }

    internal void SetUseLayerColor(bool useLayerColor) =>
        ColorSource = useLayerColor ? CadColorSource.ByLayer : CadColorSource.Explicit;

    internal void SetColorSource(CadColorSource colorSource)
    {
        if (!Enum.IsDefined(colorSource))
            throw new ArgumentOutOfRangeException(nameof(colorSource));

        ColorSource = colorSource;
    }

    internal void SetUseLayerLineWeight(bool useLayerLineWeight) => UseLayerLineWeight = useLayerLineWeight;

    internal void SetStrokeStyle(CadStrokeStyle strokeStyle) => StrokeStyle = strokeStyle;

    internal void SetZIndex(int zIndex) => ZIndex = zIndex;

    internal void AttachDocument(CadDocument? document) => _ownerDocument = document;

    internal void Erase()
    {
        if (IsErased)
            return;

        IsErased = true;
        _ownerDocument?.OnEntityErasedChanged(this, isErased: true);
    }

    internal void Restore()
    {
        if (!IsErased)
            return;

        IsErased = false;
        _ownerDocument?.OnEntityErasedChanged(this, isErased: false);
    }

    internal void ChangeLayerInternal(LayerId layerId) => LayerId = layerId;

    internal void ChangeOwnerInternal(BlockId ownerBlockId) => OwnerBlockId = ownerBlockId;

    public bool Equals(CadEntity? other) => other is not null && Id.Equals(other.Id);

    public override bool Equals(object? obj) => obj is CadEntity other && Equals(other);

    public override int GetHashCode() => Id.GetHashCode();
}
