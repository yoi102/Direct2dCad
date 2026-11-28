using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Entities;

public sealed class CadCircle : Curve, ICadGraphicStyledEntity, ICadFillStyledEntity
{
    public CadPointD Center { get; private set; }
    public double Radius { get; private set; }

    public override bool IsClosed => true;

    public StyleId? GraphicStyleId { get; private set; }

    public StyleId? FillStyleId { get; private set; }

    public override double Length => 2 * Math.PI * Radius;

    public override CadRectD Bounds => CadRectD.FromLTRB(
        Center.X - Radius,
        Center.Y - Radius,
        Center.X + Radius,
        Center.Y + Radius);

    internal CadCircle(
        EntityId id,
        LayerId layerId,
        BlockId ownerBlockId,
        CadPointD center,
        double radius,
        string name = "")
        : base(id, layerId, ownerBlockId, name)
    {
        Center = center;
        Radius = GuardRadius(radius);
    }

    internal void SetCenter(CadPointD center) => Center = center;

    internal void SetRadius(double radius) => Radius = GuardRadius(radius);

    internal void SetGeometry(CadPointD center, double radius)
    {
        // Validate before assigning so a rejected value leaves the circle unchanged.
        var checkedRadius = GuardRadius(radius);
        Center = center;
        Radius = checkedRadius;
    }

    private static double GuardRadius(double radius)
    {
        return radius <= 0 || double.IsNaN(radius) || double.IsInfinity(radius)
            ? throw new ArgumentOutOfRangeException(nameof(radius))
            : radius;
    }

    internal void SetGraphicStyleInternal(StyleId? styleId) => GraphicStyleId = styleId;
    void ICadGraphicStyledEntity.SetGraphicStyleInternal(StyleId? styleId) => SetGraphicStyleInternal(styleId);

    internal void SetFillStyleInternal(StyleId? styleId) => FillStyleId = styleId;
    void ICadFillStyledEntity.SetFillStyleInternal(StyleId? styleId) => SetFillStyleInternal(styleId);
}
