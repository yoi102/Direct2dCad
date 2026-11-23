using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Entities;

public sealed class CadEllipse : Curve
{
    public CadPointD Center { get; private set; }
    public double RadiusX { get; private set; }
    public double RadiusY { get; private set; }
    public double RotationRadians { get; private set; }
    public CadMatrixD GeometryTransform => CadMatrixD.CreateRotation(RotationRadians, Center);
    public CadPointD ToLocal(CadPointD point) => CadMatrixD.CreateRotation(-RotationRadians, Center).TransformPoint(point);
    public CadPointD GetPointAtAngle(double angle) => GeometryTransform.TransformPoint(new(Center.X+RadiusX*Math.Cos(angle),Center.Y+RadiusY*Math.Sin(angle)));
    public void SetRotation(double angle) => RotationRadians = double.IsFinite(angle) ? angle : throw new ArgumentOutOfRangeException(nameof(angle));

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
            var c=Math.Cos(RotationRadians);var s=Math.Sin(RotationRadians);
            var x=Math.Sqrt(RadiusX*RadiusX*c*c+RadiusY*RadiusY*s*s);
            var y=Math.Sqrt(RadiusX*RadiusX*s*s+RadiusY*RadiusY*c*c);
            return CadRectD.FromLTRB(Center.X-x,Center.Y-y,Center.X+x,Center.Y+y);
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

    public void SetCenter(CadPointD center) => Center = center;

    public void SetRadiusX(double radiusX) => RadiusX = GuardRadius(radiusX, nameof(radiusX));

    public void SetRadiusY(double radiusY) => RadiusY = GuardRadius(radiusY, nameof(radiusY));

    public void SetGeometry(CadPointD center, double radiusX, double radiusY)
    {
        // Validate before assigning so a rejected value leaves the ellipse unchanged.
        var checkedRadiusX = GuardRadius(radiusX, nameof(radiusX));
        var checkedRadiusY = GuardRadius(radiusY, nameof(radiusY));
        Center = center;
        RadiusX = checkedRadiusX;
        RadiusY = checkedRadiusY;
    }

    public void SetGraphicStyleInternal(StyleId? styleId) => GraphicStyleId = styleId;

    public void SetFillStyleInternal(StyleId? styleId) => FillStyleId = styleId;

    private static double GuardRadius(double radius, string paramName)
    {
        return radius <= 0 || double.IsNaN(radius) || double.IsInfinity(radius)
            ? throw new ArgumentOutOfRangeException(paramName)
            : radius;
    }
}
