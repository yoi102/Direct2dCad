using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Entities;

public sealed class CadEllipse : Curve, ICadGraphicStyledEntity, ICadFillStyledEntity
{
    public CadPointD Center { get; private set; }
    public double RadiusX { get; private set; }
    public double RadiusY { get; private set; }
    public double RotationRadians { get; private set; }
    public CadMatrixD GeometryTransform => CadMatrixD.CreateRotation(RotationRadians, Center);
    public CadPointD ToLocal(CadPointD point) => CadMatrixD.CreateRotation(-RotationRadians, Center).TransformPoint(point);
    public CadPointD GetPointAtAngle(double angle) =>
        GeometryTransform.TransformPoint(new(Center.X + RadiusX * Math.Cos(angle), Center.Y + RadiusY * Math.Sin(angle)));
    internal void SetRotation(double angle) => RotationRadians = double.IsFinite(angle) ? angle : throw new ArgumentOutOfRangeException(nameof(angle));

    public override bool IsClosed => true;

    public StyleId? GraphicStyleId { get; private set; }

    public StyleId? FillStyleId { get; private set; }

    public override double Length
    {
        get
        {
            return CadCurveMeasurements.Measure(this).Length;
        }
    }

    public override CadRectD Bounds
    {
        get
        {
            var c = Math.Cos(RotationRadians); var s = Math.Sin(RotationRadians);
            var max = Math.Max(RadiusX, RadiusY);
            var rx = RadiusX / max; var ry = RadiusY / max;
            var x = max * Math.Sqrt(rx * rx * c * c + ry * ry * s * s);
            var y = max * Math.Sqrt(rx * rx * s * s + ry * ry * c * c);
            return CadRectD.FromLTRB(Center.X - x, Center.Y - y, Center.X + x, Center.Y + y);
        }
    }

    internal CadEllipse(
        EntityId id,
        LayerId layerId,
        BlockId ownerBlockId,
        CadPointD center,
        double radiusX,
        double radiusY,
        string name = "")
        : base(id, layerId, ownerBlockId, name)
    {
        Center = center;
        RadiusX = GuardRadius(radiusX, nameof(radiusX));
        RadiusY = GuardRadius(radiusY, nameof(radiusY));
    }

    internal void SetCenter(CadPointD center) => Center = center;

    internal void SetRadiusX(double radiusX) => RadiusX = GuardRadius(radiusX, nameof(radiusX));

    internal void SetRadiusY(double radiusY) => RadiusY = GuardRadius(radiusY, nameof(radiusY));

    internal void SetGeometry(CadPointD center, double radiusX, double radiusY)
    {
        // Validate before assigning so a rejected value leaves the ellipse unchanged.
        var checkedRadiusX = GuardRadius(radiusX, nameof(radiusX));
        var checkedRadiusY = GuardRadius(radiusY, nameof(radiusY));
        Center = center;
        RadiusX = checkedRadiusX;
        RadiusY = checkedRadiusY;
    }

    internal void SetGraphicStyleInternal(StyleId? styleId) => GraphicStyleId = styleId;
    void ICadGraphicStyledEntity.SetGraphicStyleInternal(StyleId? styleId) => SetGraphicStyleInternal(styleId);

    internal void SetFillStyleInternal(StyleId? styleId) => FillStyleId = styleId;
    void ICadFillStyledEntity.SetFillStyleInternal(StyleId? styleId) => SetFillStyleInternal(styleId);

    private static double GuardRadius(double radius, string paramName)
    {
        return radius <= 0 || double.IsNaN(radius) || double.IsInfinity(radius)
            ? throw new ArgumentOutOfRangeException(paramName)
            : radius;
    }
}
