using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Entities;

public sealed class CadEllipseArc : Curve, ICadGraphicStyledEntity
{
    private const double TwoPi = Math.PI * 2.0;
    private const double Epsilon = 1e-12;
    private CadPointD _startPoint;
    private CadPointD _endPoint;
    private CadRectD _bounds;

    public CadPointD Center { get; private set; }
    public double RadiusX { get; private set; }
    public double RadiusY { get; private set; }
    public double RotationRadians { get; private set; }
    public CadMatrixD GeometryTransform => CadMatrixD.CreateRotation(RotationRadians, Center);
    public CadPointD ToLocal(CadPointD point) => CadMatrixD.CreateRotation(-RotationRadians, Center).TransformPoint(point);
    internal void SetRotation(double angle)
    {
        if (!double.IsFinite(angle)) throw new ArgumentOutOfRangeException(nameof(angle));
        RotationRadians = angle; RebuildDerivedGeometry();
    }
    public double StartAngleRadians { get; private set; }
    public double SweepAngleRadians { get; private set; }
    public StyleId? GraphicStyleId { get; private set; }

    public double EndAngleRadians => StartAngleRadians + SweepAngleRadians;
    public CadPointD StartPoint => _startPoint;
    public CadPointD EndPoint => _endPoint;
    public override bool IsClosed => false;
    public override double Length => CadCurveMeasurements.Measure(this).Length;

    public override CadCurveOrientation Orientation =>
        SweepAngleRadians < 0
            ? CadCurveOrientation.Clockwise
            : CadCurveOrientation.CounterClockwise;

    public override CadRectD Bounds => _bounds;

    internal CadEllipseArc(
        EntityId id,
        LayerId layerId,
        BlockId ownerBlockId,
        CadPointD center,
        double radiusX,
        double radiusY,
        double startAngleRadians,
        double sweepAngleRadians,
        string name = "")
        : base(id, layerId, ownerBlockId, name)
    {
        Center = center;
        RadiusX = GuardRadius(radiusX, nameof(radiusX));
        RadiusY = GuardRadius(radiusY, nameof(radiusY));
        StartAngleRadians = GuardAngle(startAngleRadians, nameof(startAngleRadians));
        SweepAngleRadians = GuardSweepAngle(sweepAngleRadians);
        RebuildDerivedGeometry();
    }

    public double StartAngleDegrees => CadArc.RadiansToDegrees(StartAngleRadians);
    public double SweepAngleDegrees => CadArc.RadiansToDegrees(SweepAngleRadians);
    public double EndAngleDegrees => CadArc.RadiansToDegrees(EndAngleRadians);

    public CadPointD GetPointAtAngle(double angleRadians)
    {
        return GeometryTransform.TransformPoint(new CadPointD(
            Center.X + Math.Cos(angleRadians) * RadiusX,
            Center.Y + Math.Sin(angleRadians) * RadiusY));
    }

    internal void SetCenter(CadPointD center)
    {
        Center = center;
        RebuildDerivedGeometry();
    }

    internal void SetGeometry(
        CadPointD center,
        double radiusX,
        double radiusY,
        double startAngleRadians,
        double sweepAngleRadians)
    {
        // Validate before assigning so a rejected value leaves the arc unchanged.
        var checkedRadiusX = GuardRadius(radiusX, nameof(radiusX));
        var checkedRadiusY = GuardRadius(radiusY, nameof(radiusY));
        var checkedStart = GuardAngle(startAngleRadians, nameof(startAngleRadians));
        var checkedSweep = GuardSweepAngle(sweepAngleRadians);
        Center = center;
        RadiusX = checkedRadiusX;
        RadiusY = checkedRadiusY;
        StartAngleRadians = checkedStart;
        SweepAngleRadians = checkedSweep;
        RebuildDerivedGeometry();
    }

    internal void SetGraphicStyleInternal(StyleId? styleId) => GraphicStyleId = styleId;
    void ICadGraphicStyledEntity.SetGraphicStyleInternal(StyleId? styleId) => SetGraphicStyleInternal(styleId);

    private CadRectD CalculateBounds()
    {
        var bounds = CadRectD.Empty
            .ExpandToInclude(StartPoint)
            .ExpandToInclude(EndPoint);

        var c = Math.Cos(RotationRadians); var s = Math.Sin(RotationRadians);
        var x = Math.Atan2(-RadiusY * s, RadiusX * c); var y = Math.Atan2(RadiusY * c, RadiusX * s);
        foreach (var angle in new[] { x, x + Math.PI, y, y + Math.PI })
        {
            if (ContainsAngle(angle))
                bounds = bounds.ExpandToInclude(GetPointAtAngle(angle));
        }

        return bounds;
    }

    private void RebuildDerivedGeometry()
    {
        _startPoint = GetPointAtAngle(StartAngleRadians);
        _endPoint = GetPointAtAngle(EndAngleRadians);
        _bounds = CalculateBounds();
    }

    private bool ContainsAngle(double angleRadians)
    {
        var start = NormalizeAngle(StartAngleRadians);
        var target = NormalizeAngle(angleRadians);

        if (SweepAngleRadians > 0)
            return NormalizePositive(target - start) <= SweepAngleRadians + Epsilon;

        return NormalizePositive(start - target) <= -SweepAngleRadians + Epsilon;
    }

    private double ApproximateLength()
    {
        var steps = Math.Max(8, (int)Math.Ceiling(Math.Abs(SweepAngleRadians) / (Math.PI / 24.0)));
        var length = 0.0;
        var previous = StartPoint;

        for (var i = 1; i <= steps; i++)
        {
            var angle = StartAngleRadians + SweepAngleRadians * i / steps;
            var next = GetPointAtAngle(angle);
            length += previous.DistanceTo(next);
            previous = next;
        }

        return length;
    }

    private static double NormalizeAngle(double radians)
    {
        var result = radians % TwoPi;
        return result < 0 ? result + TwoPi : result;
    }

    private static double NormalizePositive(double radians)
    {
        var result = radians % TwoPi;
        return result < 0 ? result + TwoPi : result;
    }

    private static double GuardRadius(double radius, string paramName)
    {
        return radius <= 0 || double.IsNaN(radius) || double.IsInfinity(radius)
            ? throw new ArgumentOutOfRangeException(paramName)
            : radius;
    }

    private static double GuardAngle(double angle, string paramName)
    {
        return double.IsNaN(angle) || double.IsInfinity(angle)
            ? throw new ArgumentOutOfRangeException(paramName)
            : angle;
    }

    private static double GuardSweepAngle(double sweepAngle)
    {
        if (double.IsNaN(sweepAngle) || double.IsInfinity(sweepAngle))
            throw new ArgumentOutOfRangeException(nameof(sweepAngle));

        if (Math.Abs(sweepAngle) <= Epsilon)
            throw new ArgumentOutOfRangeException(nameof(sweepAngle), "Sweep angle cannot be zero.");

        if (Math.Abs(sweepAngle) - TwoPi > Epsilon)
            throw new ArgumentOutOfRangeException(nameof(sweepAngle), "Sweep angle cannot be greater than 2*pi.");

        return sweepAngle;
    }
}
