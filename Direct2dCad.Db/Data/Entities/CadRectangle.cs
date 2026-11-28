using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Entities;

public sealed class CadRectangle : Curve, ICadGraphicStyledEntity, ICadFillStyledEntity
{
    private CadRectD _bounds;
    private double _cornerRadiusX;
    private double _cornerRadiusY;
    public double RotationRadians { get; private set; }
    public CadRectD FrameBounds => _bounds;
    public CadMatrixD GeometryTransform => CadMatrixD.CreateRotation(RotationRadians, _bounds.Center);
    public CadPointD ToLocal(CadPointD point) => CadMatrixD.CreateRotation(-RotationRadians, _bounds.Center).TransformPoint(point);
    internal void SetRotation(double angle) => RotationRadians = double.IsFinite(angle) ? angle : throw new ArgumentOutOfRangeException(nameof(angle));

    public override bool IsClosed => true;

    public override double Length
    {
        get
        {
            if (!HasRoundedCorners)
                return 2 * (FrameBounds.Width + FrameBounds.Height);

            return CadCurveMeasurements.Measure(this).Length;
        }
    }

    public override CadRectD Bounds => RotationRadians == 0 ? _bounds : _bounds.Transform(GeometryTransform);

    public double CornerRadiusX => _cornerRadiusX;

    public double CornerRadiusY => _cornerRadiusY;

    public bool HasRoundedCorners => CornerRadiusX > 0 && CornerRadiusY > 0;

    public StyleId? GraphicStyleId { get; private set; }

    public StyleId? FillStyleId { get; private set; }

    internal CadRectangle(
        EntityId id,
        LayerId layerId,
        BlockId ownerBlockId,
        CadRectD bounds,
        double cornerRadiusX = 0,
        double cornerRadiusY = 0,
        string name = "")
        : base(id, layerId, ownerBlockId, name)
    {
        _bounds = GuardBounds(bounds);
        SetCornerRadius(cornerRadiusX, cornerRadiusY);
    }

    internal void SetBounds(CadRectD bounds)
    {
        _bounds = GuardBounds(bounds);
        NormalizeCornerRadius();
    }

    internal void SetGeometry(CadPointD firstCorner, CadPointD oppositeCorner)
    {
        SetBounds(CadRectD.FromLTRB(
            firstCorner.X,
            firstCorner.Y,
            oppositeCorner.X,
            oppositeCorner.Y));
    }

    internal void SetCornerRadius(double radiusX, double radiusY)
    {
        _cornerRadiusX = GuardRadius(radiusX, nameof(radiusX));
        _cornerRadiusY = GuardRadius(radiusY, nameof(radiusY));
        NormalizeCornerRadius();
    }

    internal void SetCornerRadiusX(double radiusX)
    {
        _cornerRadiusX = GuardRadius(radiusX, nameof(radiusX));
        NormalizeCornerRadius();
    }

    internal void SetCornerRadiusY(double radiusY)
    {
        _cornerRadiusY = GuardRadius(radiusY, nameof(radiusY));
        NormalizeCornerRadius();
    }

    internal void SetGraphicStyleInternal(StyleId? styleId) => GraphicStyleId = styleId;
    void ICadGraphicStyledEntity.SetGraphicStyleInternal(StyleId? styleId) => SetGraphicStyleInternal(styleId);

    internal void SetFillStyleInternal(StyleId? styleId) => FillStyleId = styleId;
    void ICadFillStyledEntity.SetFillStyleInternal(StyleId? styleId) => SetFillStyleInternal(styleId);

    private static CadRectD GuardBounds(CadRectD bounds)
    {
        return bounds.IsEmpty ||
               bounds.Width <= 0 ||
               bounds.Height <= 0 ||
               double.IsNaN(bounds.Width) ||
               double.IsNaN(bounds.Height) ||
               double.IsInfinity(bounds.Width) ||
               double.IsInfinity(bounds.Height)
            ? throw new ArgumentOutOfRangeException(nameof(bounds))
            : bounds;
    }

    private void NormalizeCornerRadius()
    {
        if (_bounds.IsEmpty)
        {
            _cornerRadiusX = 0;
            _cornerRadiusY = 0;
            return;
        }

        _cornerRadiusX = Math.Clamp(_cornerRadiusX, 0, _bounds.Width * 0.5);
        _cornerRadiusY = Math.Clamp(_cornerRadiusY, 0, _bounds.Height * 0.5);
    }

    private static double GuardRadius(double radius, string paramName)
    {
        return radius < 0 || double.IsNaN(radius) || double.IsInfinity(radius)
            ? throw new ArgumentOutOfRangeException(paramName)
            : radius;
    }

    private static double EstimateEllipsePerimeter(double radiusX, double radiusY)
    {
        if (radiusX <= 0 || radiusY <= 0)
            return 0;

        var a = Math.Max(radiusX, radiusY);
        var b = Math.Min(radiusX, radiusY);
        var h = Math.Pow(a - b, 2) / Math.Pow(a + b, 2);
        return Math.PI * (a + b) * (1 + (3 * h) / (10 + Math.Sqrt(4 - 3 * h)));
    }
}
