using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Db.Geometry;

public static class CadPlanarCurves
{
    private const string UnsupportedEntityMessage = "This operation supports lines, circular and elliptical arcs, and line/arc paths.";
    private const string UnsupportedSegmentMessage = "This operation requires line or circular arc segments.";

    /// <summary>Exact line, circular and elliptical primitives. Unsupported curves fail explicitly.</summary>
    public static IReadOnlyList<CadPlanarPrimitive> Get(CadEntity entity)
    {
        var primitives = Create(entity, out var error);
        return error is null ? primitives : throw new NotSupportedException(error);
    }

    /// <summary>Exact primitives for EXPLODE, including rounded rectangle sides and corner arcs.</summary>
    public static IReadOnlyList<CadPlanarPrimitive> GetExplodablePrimitives(CadEntity entity)
    {
        if (entity is CadRectangle { HasRoundedCorners: true } rounded)
            return RoundedRectangle(rounded).ToArray();
        return Get(entity);
    }

    /// <summary>Non-throwing <see cref="Get"/> for per-frame callers (object snap, measurement) that skip unsupported entities.</summary>
    public static bool TryGet(CadEntity entity, out IReadOnlyList<CadPlanarPrimitive> primitives)
    {
        primitives = Create(entity, out var error);
        return error is null;
    }

    /// <summary>
    /// Object-snap extraction: appends only the primitives whose bounds meet <paramref name="window"/> (entity-local
    /// coordinates), or whose arc centre lies in it, so a long polyline costs a bounds scan instead of one primitive
    /// per segment. Unlike <see cref="Get"/> it also covers rounded rectangles, as sides and corner arcs.
    /// </summary>
    public static bool TryGetNear(CadEntity entity, CadRectD window, List<CadPlanarPrimitive> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        void Add(CadPlanarPrimitive p)
        {
            if (p.Bounds.Intersects(window) || !p.IsLine && window.Contains(p.Center))
                destination.Add(p);
        }
        switch (entity)
        {
            case CadPolyline polyline:
                var points = polyline.Points;
                for (var i = 1; i < points.Count; i++)
                    AddSegment(points[i - 1], points[i]);
                if (polyline.Closed && points.Count > 1)
                    AddSegment(points[^1], points[0]);
                return true;
            case CadRectangle { HasRoundedCorners: true } rounded:
                foreach (var p in RoundedRectangle(rounded))
                    Add(p);
                return true;
        }
        var primitives = Create(entity, out var error);
        foreach (var p in primitives)
            Add(p);
        return error is null;

        void AddSegment(CadPointD a, CadPointD b)
        {
            if (Math.Min(a.X, b.X) <= window.MaxX && Math.Max(a.X, b.X) >= window.MinX &&
                Math.Min(a.Y, b.Y) <= window.MaxY && Math.Max(a.Y, b.Y) >= window.MinY)
                destination.Add(CadPlanarPrimitive.Line(a, b));
        }
    }

    /// <summary>Counter-clockwise sides and corner arcs; elliptical corners when the two radii differ.</summary>
    private static IEnumerable<CadPlanarPrimitive> RoundedRectangle(CadRectangle rectangle)
    {
        var b = rectangle.FrameBounds;
        var rx = rectangle.CornerRadiusX;
        var ry = rectangle.CornerRadiusY;
        var transform = rectangle.GeometryTransform;
        var rotation = rectangle.RotationRadians;
        CadPointD P(double x, double y) => transform.TransformPoint(new(x, y));
        (CadPointD From, CadPointD To, CadPointD Corner, double Start)[] sides =
        [
            (new(b.MinX + rx, b.MinY), new(b.MaxX - rx, b.MinY), new(b.MaxX - rx, b.MinY + ry), -Math.PI / 2),
            (new(b.MaxX, b.MinY + ry), new(b.MaxX, b.MaxY - ry), new(b.MaxX - rx, b.MaxY - ry), 0),
            (new(b.MaxX - rx, b.MaxY), new(b.MinX + rx, b.MaxY), new(b.MinX + rx, b.MaxY - ry), Math.PI / 2),
            (new(b.MinX, b.MaxY - ry), new(b.MinX, b.MinY + ry), new(b.MinX + rx, b.MinY + ry), Math.PI)
        ];
        foreach (var (from, to, corner, start) in sides)
        {
            if (from.DistanceTo(to) > CadGeometryTolerance.Absolute)
                yield return CadPlanarPrimitive.Line(P(from.X, from.Y), P(to.X, to.Y));
            var center = P(corner.X, corner.Y);
            yield return Math.Abs(rx - ry) <= CadGeometryTolerance.For(Math.Max(rx, ry))
                ? CadPlanarPrimitive.Arc(center, rx, start + rotation, Math.PI / 2)
                : CadPlanarPrimitive.EllipseArc(center, rx, ry, rotation, start, Math.PI / 2);
        }
    }

    private static IReadOnlyList<CadPlanarPrimitive> Create(CadEntity entity, out string? error)
    {
        error = null;
        switch (entity)
        {
            case CadRegion region:
                return region.Contours.SelectMany(c => c.Edges).ToArray();
            case CadLine line:
                return [CadPlanarPrimitive.Line(line.Start, line.End)];
            case CadCircle circle:
                return [CadPlanarPrimitive.Arc(circle.Center, circle.Radius, 0, 2 * Math.PI)];
            case CadArc arc:
                return [CadPlanarPrimitive.Arc(arc.Center, arc.Radius, arc.StartAngleRadians, arc.SweepAngleRadians)];
            case CadEllipse ellipse:
                return [CadPlanarPrimitive.EllipseArc(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY, ellipse.RotationRadians, 0, Math.PI * 2)];
            case CadEllipseArc arc:
                return [CadPlanarPrimitive.EllipseArc(arc.Center, arc.RadiusX, arc.RadiusY, arc.RotationRadians, arc.StartAngleRadians, arc.SweepAngleRadians)];
            case CadPolyline polyline:
                return Lines(polyline.Points, polyline.Closed);
            case CadRectangle rectangle when !rectangle.HasRoundedCorners:
                var b = rectangle.FrameBounds;
                return Lines(
                    new CadPointD[] { new(b.MinX, b.MinY), new(b.MaxX, b.MinY), new(b.MaxX, b.MaxY), new(b.MinX, b.MaxY) }.Select(
                        rectangle.GeometryTransform.TransformPoint).ToArray(),
                    true);
            case CadCompositePath path:
                var primitives = new List<CadPlanarPrimitive>();
                var start = path.StartPoint;
                foreach (var segment in path.Segments)
                {
                    var end = CadCompositePath.GetEndPoint(start, segment);
                    switch (segment)
                    {
                        case CadCompositeLineSegment:
                            primitives.Add(CadPlanarPrimitive.Line(start, end));
                            break;
                        case CadCompositeArcSegment a:
                            primitives.Add(
                                CadPlanarPrimitive.Arc(
                                    a.Center, start.DistanceTo(a.Center), Math.Atan2(start.Y - a.Center.Y, start.X - a.Center.X), a.SweepAngleRadians));
                            break;
                        default:
                            error = UnsupportedSegmentMessage;
                            return [];
                    }
                    start = end;
                }
                if (path.Closed && !CadGeometryTolerance.Coincident(start, path.StartPoint))
                    primitives.Add(CadPlanarPrimitive.Line(start, path.StartPoint));
                return primitives;
            default:
                error = UnsupportedEntityMessage;
                return [];
        }
    }
    private static IReadOnlyList<CadPlanarPrimitive> Lines(IReadOnlyList<CadPointD> points, bool closed)
    {
        var result = new List<CadPlanarPrimitive>();
        for (var i = 1; i < points.Count; i++)
            result.Add(CadPlanarPrimitive.Line(points[i - 1], points[i]));
        if (closed)
            result.Add(CadPlanarPrimitive.Line(points[^1], points[0]));
        return result;
    }
}
