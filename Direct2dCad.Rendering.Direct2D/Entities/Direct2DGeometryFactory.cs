using System.Numerics;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Direct2dCad.Rendering.Direct2D.Entities;

internal sealed class Direct2DGeometryFactory
{
    private const double TwoPi = Math.PI * 2.0;
    private const double FullCircleTolerance = 1e-9;

    public ID2D1PathGeometry CreateRegion(ID2D1Factory factory, IReadOnlyList<CadRegionContour> contours)
    {
        var geometry = factory.CreatePathGeometry();
        try
        {
            using var sink = geometry.Open();
            sink.SetFillMode(FillMode.Alternate);
            foreach (var contour in contours)
            {
                sink.BeginFigure(ToVector2(contour.Edges[0].Start), FigureBegin.Filled);
                foreach (var edge in contour.Edges)
                {
                    if (edge.IsLine) sink.AddLine(ToVector2(edge.End));
                    else
                    {
                        var count = Math.Max(1, (int)Math.Ceiling(Math.Abs(edge.Sweep) / Math.PI));
                        for (var i = 1; i <= count; i++)
                            sink.AddArc(CreateEllipseArcSegment(edge.At((double)i / count),
                                edge.RadiusX, edge.RadiusY, edge.Sweep / count, edge.Rotation));
                    }
                }
                sink.EndFigure(FigureEnd.Closed);
            }
            sink.Close();
            return geometry;
        }
        catch { geometry.Dispose(); throw; }
    }

    public ID2D1PathGeometry CreateStrokeText(ID2D1Factory factory, IReadOnlyList<CadStrokeTextSegment> segments)
    {
        var geometry = factory.CreatePathGeometry();
        try
        {
            using var sink = geometry.Open();
            foreach (var segment in segments)
            {
                sink.BeginFigure(ToVector2(segment.Start), FigureBegin.Hollow);
                sink.AddLine(ToVector2(segment.End));
                sink.EndFigure(FigureEnd.Open);
            }
            sink.Close();
            return geometry;
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    public RoundedRectangle CreateRoundedRectangle(CadRectD bounds, double radiusX, double radiusY)
    {
        return new RoundedRectangle(
            new System.Drawing.RectangleF(
                (float)bounds.MinX,
                (float)bounds.MinY,
                (float)bounds.Width,
                (float)bounds.Height),
            (float)ClampCornerRadius(radiusX, bounds.Width),
            (float)ClampCornerRadius(radiusY, bounds.Height));
    }

    public double ClampCornerRadius(double radius, double size)
    {
        return radius <= 0 || !double.IsFinite(radius) ? 0 : Math.Min(radius, size * 0.5);
    }

    public ID2D1PathGeometry CreatePolyline(
        ID2D1Factory factory,
        IReadOnlyList<CadPointD> points,
        bool closed)
    {
        var geometry = factory.CreatePathGeometry();
        try
        {
            using var sink = geometry.Open();
            sink.BeginFigure(ToVector2(points[0]), closed ? FigureBegin.Filled : FigureBegin.Hollow);
            for (var index = 1; index < points.Count; index++)
                sink.AddLine(ToVector2(points[index]));
            sink.EndFigure(closed ? FigureEnd.Closed : FigureEnd.Open);
            sink.Close();
            return geometry;
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    public ID2D1PathGeometry CreateSpline(
        ID2D1Factory factory,
        IReadOnlyList<CadPointD> fitPoints,
        bool closed) => CreateSpline(factory, CadSpline.CreateBezierSegments(fitPoints, closed), closed);

    public (ID2D1PathGeometry Geometry, int Complexity) CreateSpline(
        ID2D1Factory factory,
        CadNurbsCurve curve,
        bool closed)
    {
        try
        {
            var segments = curve.CreateDisplayBeziers();
            return (CreateSpline(factory, segments, closed), segments.Count);
        }
        catch (InvalidOperationException)
        {
            var points = curve.Tessellate().Points;
            return (CreatePolyline(factory, points, closed), points.Count);
        }
    }

    public ID2D1PathGeometry CreateSpline(ID2D1Factory factory, IReadOnlyList<CadBezierSegmentD> segments, bool closed)
    {
        var geometry = factory.CreatePathGeometry();
        if (segments.Count == 0)
            return geometry;

        try
        {
            using var sink = geometry.Open();
            sink.BeginFigure(ToVector2(segments[0].Start), closed ? FigureBegin.Filled : FigureBegin.Hollow);
            foreach (var segment in segments)
            {
                sink.AddBezier(new BezierSegment(
                    ToVector2(segment.Control1),
                    ToVector2(segment.Control2),
                    ToVector2(segment.End)));
            }

            sink.EndFigure(closed ? FigureEnd.Closed : FigureEnd.Open);
            sink.Close();
            return geometry;
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    public ID2D1PathGeometry CreateCompositePath(
        ID2D1Factory factory,
        CadCompositePath path) => CreateCompositePath(factory, path.StartPoint, path.Segments, path.Closed);

    public ID2D1PathGeometry CreateCompositePath(
        ID2D1Factory factory, CadPointD startPoint, IReadOnlyList<CadCompositePathSegment> segments, bool closed)
    {
        var geometry = factory.CreatePathGeometry();
        try
        {
            using var sink = geometry.Open();
            var current = startPoint;
            sink.BeginFigure(ToVector2(current), closed ? FigureBegin.Filled : FigureBegin.Hollow);

            foreach (var segment in segments)
            {
                switch (segment)
                {
                    case CadCompositeLineSegment line:
                        sink.AddLine(ToVector2(line.End));
                        current = line.End;
                        break;
                    case CadCompositeArcSegment arc:
                        var radius = current.DistanceTo(arc.Center);
                        var end = CadCompositePath.GetEndPoint(current, arc);
                        if (Math.Abs(Math.Abs(arc.SweepAngleRadians) - TwoPi) <= FullCircleTolerance)
                        {
                            var halfSweep = arc.SweepAngleRadians >= 0 ? Math.PI : -Math.PI;
                            var middle = RotateAround(current, arc.Center, halfSweep);
                            sink.AddArc(CreateArcSegment(middle, radius, halfSweep));
                            sink.AddArc(CreateArcSegment(end, radius, halfSweep));
                        }
                        else
                        {
                            sink.AddArc(CreateArcSegment(end, radius, arc.SweepAngleRadians));
                        }
                        current = end;
                        break;
                    case CadCompositeSplineSegment spline:
                        var points = new CadPointD[spline.FitPoints.Count + 1];
                        points[0] = current;
                        for (var index = 0; index < spline.FitPoints.Count; index++)
                            points[index + 1] = spline.FitPoints[index];
                        foreach (var bezier in CadSpline.CreateBezierSegments(points))
                        {
                            sink.AddBezier(new BezierSegment(
                                ToVector2(bezier.Control1),
                                ToVector2(bezier.Control2),
                                ToVector2(bezier.End)));
                        }
                        current = spline.FitPoints[^1];
                        break;
                }
            }

            sink.EndFigure(closed ? FigureEnd.Closed : FigureEnd.Open);
            sink.Close();
            return geometry;
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    public ID2D1PathGeometry CreateArc(
        ID2D1Factory factory,
        CadPointD center,
        double radius,
        double startAngleRadians,
        double sweepAngleRadians)
    {
        var geometry = factory.CreatePathGeometry();
        try
        {
            using var sink = geometry.Open();
            var startPoint = GetArcPoint(center, radius, startAngleRadians);
            sink.BeginFigure(ToVector2(startPoint), FigureBegin.Hollow);
            if (IsFullCircleSweep(sweepAngleRadians))
            {
                var halfSweep = sweepAngleRadians >= 0 ? Math.PI : -Math.PI;
                sink.AddArc(CreateArcSegment(GetArcPoint(center, radius, startAngleRadians + halfSweep), radius, halfSweep));
                sink.AddArc(CreateArcSegment(startPoint, radius, halfSweep));
            }
            else
            {
                sink.AddArc(CreateArcSegment(
                    GetArcPoint(center, radius, startAngleRadians + sweepAngleRadians),
                    radius,
                    sweepAngleRadians));
            }

            sink.EndFigure(FigureEnd.Open);
            sink.Close();
            return geometry;
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    public ID2D1PathGeometry CreateEllipseArc(
        ID2D1Factory factory,
        CadPointD center,
        double radiusX,
        double radiusY,
        double startAngleRadians,
        double sweepAngleRadians)
    {
        var geometry = factory.CreatePathGeometry();
        try
        {
            using var sink = geometry.Open();
            var startPoint = GetEllipsePoint(center, radiusX, radiusY, startAngleRadians);
            sink.BeginFigure(ToVector2(startPoint), FigureBegin.Hollow);
            var count = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweepAngleRadians) / Math.PI));
            for (var index = 1; index <= count; index++)
                sink.AddArc(CreateEllipseArcSegment(
                    GetEllipsePoint(center, radiusX, radiusY, startAngleRadians + sweepAngleRadians * index / count),
                    radiusX, radiusY, sweepAngleRadians / count));
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
            return geometry;
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    private static ArcSegment CreateArcSegment(CadPointD endPoint, double radius, double sweep)
    {
        return new ArcSegment(
            ToVector2(endPoint),
            new Size((float)radius, (float)radius),
            0,
            ToSweepDirection(sweep),
            Math.Abs(sweep) > Math.PI ? ArcSize.Large : ArcSize.Small);
    }

    private static ArcSegment CreateEllipseArcSegment(
        CadPointD endPoint,
        double radiusX,
        double radiusY,
        double sweep,
        double rotation = 0)
    {
        return new ArcSegment(
            ToVector2(endPoint),
            new Size((float)radiusX, (float)radiusY),
            (float)(rotation * 180 / Math.PI),
            ToSweepDirection(sweep),
            Math.Abs(sweep) > Math.PI ? ArcSize.Large : ArcSize.Small);
    }

    private static SweepDirection ToSweepDirection(double sweep)
    {
        return sweep >= 0 ? SweepDirection.Clockwise : SweepDirection.CounterClockwise;
    }

    private static bool IsFullCircleSweep(double sweep)
    {
        return Math.Abs(Math.Abs(sweep) - TwoPi) <= FullCircleTolerance;
    }

    private static CadPointD GetArcPoint(CadPointD center, double radius, double angle)
    {
        return new CadPointD(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius);
    }

    private static CadPointD GetEllipsePoint(
        CadPointD center,
        double radiusX,
        double radiusY,
        double angle)
    {
        return new CadPointD(center.X + Math.Cos(angle) * radiusX, center.Y + Math.Sin(angle) * radiusY);
    }

    private static CadPointD RotateAround(CadPointD point, CadPointD center, double angle)
    {
        var x = point.X - center.X;
        var y = point.Y - center.Y;
        var cosine = Math.Cos(angle);
        var sine = Math.Sin(angle);
        return new CadPointD(
            center.X + x * cosine - y * sine,
            center.Y + x * sine + y * cosine);
    }

    private static Vector2 ToVector2(CadPointD point) => new((float)point.X, (float)point.Y);
}
