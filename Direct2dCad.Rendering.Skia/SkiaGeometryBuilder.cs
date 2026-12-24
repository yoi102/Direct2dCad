using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using SkiaSharp;

namespace Direct2dCad.Rendering.Skia;

internal static class SkiaGeometryBuilder
{
    private const double TwoPi = Math.PI * 2.0;
    private const double FullCircleTolerance = 1e-9;
    private const double RadiansToDegrees = 180.0 / Math.PI;

    public static SKPath CreatePolyline(IReadOnlyList<CadPointD> points, bool closed, CadPointD origin = default)
    {
        var path = new SKPath();
        if (points.Count == 0)
            return path;

        var ox = origin.X;
        var oy = origin.Y;
        path.MoveTo((float)(points[0].X - ox), (float)(points[0].Y - oy));
        for (var i = 1; i < points.Count; i++)
            path.LineTo((float)(points[i].X - ox), (float)(points[i].Y - oy));
        if (closed)
            path.Close();
        return path;
    }

    public static SKPath CreateCircle(CadPointD center, double radius, CadPointD origin = default)
    {
        var path = new SKPath();
        if (radius > 0 && double.IsFinite(radius))
            path.AddCircle((float)(center.X - origin.X), (float)(center.Y - origin.Y), (float)radius);
        return path;
    }

    public static SKPath CreateEllipse(CadPointD center, double radiusX, double radiusY, CadPointD origin = default)
    {
        var path = new SKPath();
        if (radiusX > 0 && radiusY > 0 && double.IsFinite(radiusX) && double.IsFinite(radiusY))
        {
            var cx = (float)(center.X - origin.X);
            var cy = (float)(center.Y - origin.Y);
            path.AddOval(new SKRect(cx - (float)radiusX, cy - (float)radiusY, cx + (float)radiusX, cy + (float)radiusY));
        }
        return path;
    }

    public static SKPath CreateRectangle(CadRectD bounds, double cornerRadiusX, double cornerRadiusY, CadPointD origin = default)
    {
        var path = new SKPath();
        if (bounds.IsEmpty)
            return path;

        var rect = new SKRect(
            (float)(bounds.MinX - origin.X),
            (float)(bounds.MinY - origin.Y),
            (float)(bounds.MaxX - origin.X),
            (float)(bounds.MaxY - origin.Y));
        var rx = ClampCornerRadius(cornerRadiusX, bounds.Width);
        var ry = ClampCornerRadius(cornerRadiusY, bounds.Height);
        if (rx > 0 && ry > 0)
            path.AddRoundRect(rect, (float)rx, (float)ry);
        else
            path.AddRect(rect);
        return path;
    }

    public static double ClampCornerRadius(double radius, double size) =>
        radius <= 0 || !double.IsFinite(radius) ? 0.0 : Math.Min(radius, size * 0.5);

    public static SKPath CreateArc(
        CadPointD center,
        double radius,
        double startAngleRadians,
        double sweepAngleRadians,
        CadPointD origin = default)
    {
        var path = new SKPath();
        if (!(radius > 0) || !double.IsFinite(radius) || Math.Abs(sweepAngleRadians) <= double.Epsilon)
            return path;

        var cx = (float)(center.X - origin.X);
        var cy = (float)(center.Y - origin.Y);
        var r = (float)radius;
        var rect = new SKRect(cx - r, cy - r, cx + r, cy + r);
        if (IsFullCircleSweep(sweepAngleRadians))
        {
            path.AddOval(rect);
            return path;
        }

        path.AddArc(rect, (float)(startAngleRadians * RadiansToDegrees), (float)(sweepAngleRadians * RadiansToDegrees));
        return path;
    }

    public static SKPath CreateEllipseArc(
        CadPointD center,
        double radiusX,
        double radiusY,
        double startAngleRadians,
        double sweepAngleRadians,
        CadPointD origin = default)
    {
        var path = new SKPath();
        if (!(radiusX > 0) || !(radiusY > 0) || Math.Abs(sweepAngleRadians) <= double.Epsilon)
            return path;

        var cx = (float)(center.X - origin.X);
        var cy = (float)(center.Y - origin.Y);
        var rx = (float)radiusX;
        var ry = (float)radiusY;
        var rect = new SKRect(cx - rx, cy - ry, cx + rx, cy + ry);
        if (IsFullCircleSweep(sweepAngleRadians))
        {
            path.AddOval(rect);
            return path;
        }

        // Parametric angles map via atan2(sin, cos) identically to AddArc on an oval in Skia's canvas space.
        // For non-circular ellipses, SVG-style elliptical arc segments preserve exact parametric angle mapping.
        var startPoint = GetEllipsePoint(center, radiusX, radiusY, startAngleRadians, origin);
        path.MoveTo(startPoint);
        var segments = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweepAngleRadians) / (Math.PI * 0.5)));
        for (var i = 1; i <= segments; i++)
        {
            var angle = startAngleRadians + sweepAngleRadians * i / segments;
            var endPoint = GetEllipsePoint(center, radiusX, radiusY, angle, origin);
            var stepSweep = sweepAngleRadians / segments;
            path.ArcTo(
                rx,
                ry,
                0f,
                Math.Abs(stepSweep) > Math.PI ? SKPathArcSize.Large : SKPathArcSize.Small,
                stepSweep >= 0 ? SKPathDirection.Clockwise : SKPathDirection.CounterClockwise,
                endPoint.X,
                endPoint.Y);
        }

        return path;
    }

    public static SKPath CreateSpline(CadNurbsCurve curve, bool closed, CadPointD origin = default)
    {
        try
        {
            var segments = curve.CreateDisplayBeziers();
            return CreateBeziers(segments, closed, origin);
        }
        catch (InvalidOperationException)
        {
            var points = curve.Tessellate().Points;
            return CreatePolyline(points, closed, origin);
        }
    }

    public static SKPath CreateBeziers(IReadOnlyList<CadBezierSegmentD> segments, bool closed, CadPointD origin = default)
    {
        var path = new SKPath();
        if (segments.Count == 0)
            return path;

        var ox = origin.X;
        var oy = origin.Y;
        path.MoveTo((float)(segments[0].Start.X - ox), (float)(segments[0].Start.Y - oy));
        foreach (var seg in segments)
        {
            path.CubicTo(
                (float)(seg.Control1.X - ox), (float)(seg.Control1.Y - oy),
                (float)(seg.Control2.X - ox), (float)(seg.Control2.Y - oy),
                (float)(seg.End.X - ox), (float)(seg.End.Y - oy));
        }

        if (closed)
            path.Close();
        return path;
    }

    public static SKPath CreateCompositePath(
        CadPointD startPoint,
        IReadOnlyList<CadCompositePathSegment> segments,
        bool closed,
        CadPointD origin = default)
    {
        var path = new SKPath();
        var ox = origin.X;
        var oy = origin.Y;
        var current = startPoint;
        path.MoveTo((float)(current.X - ox), (float)(current.Y - oy));

        foreach (var segment in segments)
        {
            switch (segment)
            {
                case CadCompositeLineSegment line:
                    path.LineTo((float)(line.End.X - ox), (float)(line.End.Y - oy));
                    current = line.End;
                    break;
                case CadCompositeArcSegment arc:
                    var radius = (float)current.DistanceTo(arc.Center);
                    var end = CadCompositePath.GetEndPoint(current, arc);
                    if (IsFullCircleSweep(arc.SweepAngleRadians))
                    {
                        var halfSweep = arc.SweepAngleRadians >= 0 ? Math.PI : -Math.PI;
                        var middle = RotateAround(current, arc.Center, halfSweep);
                        var dir = halfSweep >= 0 ? SKPathDirection.Clockwise : SKPathDirection.CounterClockwise;
                        path.ArcTo(radius, radius, 0f, SKPathArcSize.Small, dir, (float)(middle.X - ox), (float)(middle.Y - oy));
                        path.ArcTo(radius, radius, 0f, SKPathArcSize.Small, dir, (float)(end.X - ox), (float)(end.Y - oy));
                    }
                    else
                    {
                        path.ArcTo(
                            radius,
                            radius,
                            0f,
                            Math.Abs(arc.SweepAngleRadians) > Math.PI ? SKPathArcSize.Large : SKPathArcSize.Small,
                            arc.SweepAngleRadians >= 0 ? SKPathDirection.Clockwise : SKPathDirection.CounterClockwise,
                            (float)(end.X - ox),
                            (float)(end.Y - oy));
                    }
                    current = end;
                    break;
                case CadCompositeSplineSegment spline:
                    var points = new CadPointD[spline.FitPoints.Count + 1];
                    points[0] = current;
                    for (var i = 0; i < spline.FitPoints.Count; i++)
                        points[i + 1] = spline.FitPoints[i];
                    foreach (var bezier in CadSpline.CreateBezierSegments(points))
                    {
                        path.CubicTo(
                            (float)(bezier.Control1.X - ox), (float)(bezier.Control1.Y - oy),
                            (float)(bezier.Control2.X - ox), (float)(bezier.Control2.Y - oy),
                            (float)(bezier.End.X - ox), (float)(bezier.End.Y - oy));
                    }
                    current = spline.FitPoints[^1];
                    break;
            }
        }

        if (closed)
            path.Close();
        return path;
    }

    public static SKPath CreateRegion(IReadOnlyList<CadRegionContour> contours, CadPointD origin = default)
    {
        var path = new SKPath { FillType = SKPathFillType.EvenOdd };
        var ox = origin.X;
        var oy = origin.Y;
        foreach (var contour in contours)
        {
            if (contour.Edges.Count == 0)
                continue;

            var start = contour.Edges[0].Start;
            path.MoveTo((float)(start.X - ox), (float)(start.Y - oy));
            foreach (var edge in contour.Edges)
            {
                if (edge.IsLine)
                {
                    path.LineTo((float)(edge.End.X - ox), (float)(edge.End.Y - oy));
                }
                else
                {
                    var count = Math.Max(1, (int)Math.Ceiling(Math.Abs(edge.Sweep) / Math.PI));
                    var stepSweep = edge.Sweep / count;
                    var dir = stepSweep >= 0 ? SKPathDirection.Clockwise : SKPathDirection.CounterClockwise;
                    var size = Math.Abs(stepSweep) > Math.PI ? SKPathArcSize.Large : SKPathArcSize.Small;
                    var rotDeg = (float)(edge.Rotation * RadiansToDegrees);
                    for (var i = 1; i <= count; i++)
                    {
                        var pt = edge.At((double)i / count);
                        path.ArcTo((float)edge.RadiusX, (float)edge.RadiusY, rotDeg, size, dir, (float)(pt.X - ox), (float)(pt.Y - oy));
                    }
                }
            }
            path.Close();
        }
        return path;
    }

    public static SKPath CreateStrokeSegments(IReadOnlyList<CadStrokeTextSegment> segments, CadPointD origin = default)
    {
        var path = new SKPath();
        var ox = origin.X;
        var oy = origin.Y;
        foreach (var seg in segments)
        {
            path.MoveTo((float)(seg.Start.X - ox), (float)(seg.Start.Y - oy));
            path.LineTo((float)(seg.End.X - ox), (float)(seg.End.Y - oy));
        }
        return path;
    }

    private static bool IsFullCircleSweep(double sweep) =>
        Math.Abs(Math.Abs(sweep) - TwoPi) <= FullCircleTolerance;

    private static SKPoint GetEllipsePoint(CadPointD center, double rx, double ry, double angle, CadPointD origin) =>
        new((float)(center.X - origin.X + Math.Cos(angle) * rx), (float)(center.Y - origin.Y + Math.Sin(angle) * ry));

    private static CadPointD RotateAround(CadPointD point, CadPointD center, double angle)
    {
        var x = point.X - center.X;
        var y = point.Y - center.Y;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        return new CadPointD(center.X + x * cos - y * sin, center.Y + x * sin + y * cos);
    }
}
