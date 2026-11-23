using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting;

internal enum CadEdgePrimitiveKind : byte
{
    Segment,
    Conic,
    Cubic
}

/// <summary>
/// One exact piece of an entity's drawn edge in world coordinates.
/// Segment: A-B. Cubic Bezier: A, B, C, D. Conic: Center + U cos t + V sin t for t in [Start, Start + Sweep].
/// Every kind stays exact under an affine block transform, so non-uniform and mirrored scales need no approximation.
/// </summary>
internal readonly record struct CadEdgePrimitive(
    CadEdgePrimitiveKind Kind,
    CadPointD A,
    CadPointD B,
    CadPointD C,
    CadPointD D,
    CadVectorD U,
    CadVectorD V,
    double Start,
    double Sweep)
{
    public static CadEdgePrimitive Segment(CadPointD a, CadPointD b) =>
        new(CadEdgePrimitiveKind.Segment, a, b, default, default, default, default, 0, 0);

    public static CadEdgePrimitive Cubic(CadPointD a, CadPointD b, CadPointD c, CadPointD d) =>
        new(CadEdgePrimitiveKind.Cubic, a, b, c, d, default, default, 0, 0);

    public static CadEdgePrimitive Conic(CadPointD center, CadVectorD u, CadVectorD v, double start, double sweep) =>
        new(CadEdgePrimitiveKind.Conic, center, default, default, default, u, v, start, sweep);

    public static CadEdgePrimitive Ellipse(CadPointD center, double radiusX, double radiusY, double rotation, double start, double sweep)
    {
        var cos = Math.Cos(rotation);
        var sin = Math.Sin(rotation);
        return Conic(center, new CadVectorD(radiusX * cos, radiusX * sin), new CadVectorD(-radiusY * sin, radiusY * cos), start, sweep);
    }

    public bool IsFullConic => Math.Abs(Sweep) >= Math.PI * 2 - 1e-12;

    public CadPointD ConicPoint(double t) => A + U * Math.Cos(t) + V * Math.Sin(t);

    public CadPointD StartPoint => Kind == CadEdgePrimitiveKind.Conic ? ConicPoint(Start) : A;

    public CadPointD EndPoint => Kind switch
    {
        CadEdgePrimitiveKind.Segment => B,
        CadEdgePrimitiveKind.Cubic => D,
        _ => ConicPoint(Start + Sweep)
    };

    public CadEdgePrimitive Transform(CadMatrixD matrix) => Kind switch
    {
        CadEdgePrimitiveKind.Segment => Segment(matrix.TransformPoint(A), matrix.TransformPoint(B)),
        CadEdgePrimitiveKind.Cubic => Cubic(matrix.TransformPoint(A), matrix.TransformPoint(B), matrix.TransformPoint(C), matrix.TransformPoint(D)),
        _ => Conic(matrix.TransformPoint(A), matrix.TransformVector(U), matrix.TransformVector(V), Start, Sweep)
    };
}

internal static class CadEdgeGeometry
{
    private const double TwoPi = Math.PI * 2.0;
    private const int CubicNodeBudget = 4096;
    private const int CubicMaxDepth = 48;

    /// <summary>
    /// Block children use the same visibility rule as rendering: a child on layer 0 takes the containing
    /// reference's layer (already checked by the caller); any other layer must be visible and thawed.
    /// </summary>
    public static bool IsBlockChildVisible(CadDocument document, CadEntity child) =>
        !child.IsErased && child.IsVisible &&
        (child.LayerId.Equals(LayerId.Default) ||
         document.TryGetLayer(child.LayerId, out var layer) && layer is { IsVisible: true, IsFrozen: false });

    public static bool IsSimilarity(CadMatrixD matrix, out double scale)
    {
        var x = new CadVectorD(matrix.M11, matrix.M12);
        var y = new CadVectorD(matrix.M21, matrix.M22);
        var lx = x.Length;
        var ly = y.Length;
        scale = lx;
        var size = Math.Max(lx, ly);
        return size > 0 && Math.Abs(lx - ly) <= 1e-12 * size && Math.Abs(x.Dot(y)) <= 1e-12 * size * size;
    }

    /// <summary>World-space edge primitives of a non-block entity; text has no edge.</summary>
    public static void Collect(CadEntity entity, CadMatrixD transform, List<CadEdgePrimitive> output)
    {
        var start = output.Count;
        CollectLocal(entity, output);
        if (transform.IsIdentity)
            return;
        for (var i = start; i < output.Count; i++)
            output[i] = output[i].Transform(transform);
    }

    private static void CollectLocal(CadEntity entity, List<CadEdgePrimitive> output)
    {
        switch (entity)
        {
            case CadLine line:
                output.Add(CadEdgePrimitive.Segment(line.Start, line.End));
                break;
            case CadPolyline polyline:
                AddPolyline(polyline.Points, polyline.Closed, output);
                break;
            case CadCircle circle:
                output.Add(CadEdgePrimitive.Ellipse(circle.Center, circle.Radius, circle.Radius, 0, 0, TwoPi));
                break;
            case CadArc arc:
                output.Add(CadEdgePrimitive.Ellipse(arc.Center, arc.Radius, arc.Radius, 0, arc.StartAngleRadians,
                    arc.IsFullCircle ? TwoPi * Math.Sign(arc.SweepAngleRadians) : arc.SweepAngleRadians));
                break;
            case CadEllipse ellipse:
                output.Add(CadEdgePrimitive.Ellipse(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY, ellipse.RotationRadians, 0, TwoPi));
                break;
            case CadEllipseArc ellipseArc:
                output.Add(CadEdgePrimitive.Ellipse(ellipseArc.Center, ellipseArc.RadiusX, ellipseArc.RadiusY,
                    ellipseArc.RotationRadians, ellipseArc.StartAngleRadians, ellipseArc.SweepAngleRadians));
                break;
            case CadRectangle rectangle:
                AddRectangle(rectangle, output);
                break;
            case CadSpline spline:
                AddSpline(spline, output);
                break;
            case CadCompositePath path:
                AddCompositePath(path, output);
                break;
            case CadRegion region:
                foreach (var contour in region.Contours)
                {
                    foreach (var edge in contour.Edges)
                    {
                        output.Add(edge.IsLine
                            ? CadEdgePrimitive.Segment(edge.Start, edge.End)
                            : CadEdgePrimitive.Ellipse(edge.Center, edge.RadiusX, edge.RadiusY, edge.Rotation, edge.StartAngle, edge.Sweep));
                    }
                }
                break;
            case CadDimension dimension:
                foreach (var stroke in dimension.Strokes)
                    output.Add(CadEdgePrimitive.Segment(stroke.Start, stroke.End));
                break;
            case CadShapeText shapeText:
                foreach (var stroke in shapeText.CreateStrokeSegments())
                    output.Add(CadEdgePrimitive.Segment(stroke.Start, stroke.End));
                break;
            case CadImage image:
                AddPolyline(image.GetFrameCorners(), true, output);
                break;
            case CadOleObject oleObject when !oleObject.Bounds.IsEmpty:
                AddPolyline(Corners(oleObject.Bounds), true, output);
                break;
        }
    }

    /// <summary>The oriented box of text, images and OLE objects, which selection treats as a filled area.</summary>
    public static bool TryGetArea(CadEntity entity, CadMatrixD transform, out CadPointD[] corners)
    {
        switch (entity)
        {
            case CadText text:
                corners = Rotate(Corners(text.IsInverted ? text.InvertedBackgroundBounds : text.TextBounds), text.Position, text.RotationRadians);
                break;
            case CadShapeText shapeText:
                corners = ShapeTextBox(shapeText);
                break;
            case CadImage image:
                corners = image.GetFrameCorners().ToArray();
                break;
            case CadOleObject oleObject:
                corners = Corners(oleObject.Bounds);
                break;
            default:
                corners = [];
                return false;
        }

        if (!transform.IsIdentity)
        {
            for (var i = 0; i < corners.Length; i++)
                corners[i] = transform.TransformPoint(corners[i]);
        }
        return true;
    }

    private static CadPointD[] ShapeTextBox(CadShapeText text)
    {
        var toText = CadMatrixD.CreateRotation(-text.RotationRadians, text.Position);
        var bounds = CadRectD.Empty;
        foreach (var segment in text.CreateStrokeSegments())
            bounds = bounds.ExpandToInclude(toText.TransformPoint(segment.Start)).ExpandToInclude(toText.TransformPoint(segment.End));
        if (bounds.IsEmpty)
            bounds = CadRectD.FromCenter(text.Position, text.Height, text.Height);
        if (text.IsInverted)
            bounds = bounds.Inflate(text.GetInvertedMargin());
        return Rotate(Corners(bounds), text.Position, text.RotationRadians);
    }

    private static CadPointD[] Rotate(CadPointD[] points, CadPointD center, double radians)
    {
        if (radians == 0)
            return points;
        var rotation = CadMatrixD.CreateRotation(radians, center);
        for (var i = 0; i < points.Length; i++)
            points[i] = rotation.TransformPoint(points[i]);
        return points;
    }

    public static CadPointD[] Corners(CadRectD bounds) =>
    [
        new(bounds.MinX, bounds.MinY),
        new(bounds.MaxX, bounds.MinY),
        new(bounds.MaxX, bounds.MaxY),
        new(bounds.MinX, bounds.MaxY)
    ];

    private static void AddPolyline(IReadOnlyList<CadPointD> points, bool closed, List<CadEdgePrimitive> output)
    {
        if (points.Count < 2)
            return;
        for (var i = 1; i < points.Count; i++)
            output.Add(CadEdgePrimitive.Segment(points[i - 1], points[i]));
        if (closed)
            output.Add(CadEdgePrimitive.Segment(points[^1], points[0]));
    }

    private static void AddRectangle(CadRectangle rectangle, List<CadEdgePrimitive> output)
    {
        var b = rectangle.FrameBounds;
        if (b.IsEmpty)
            return;
        var start = output.Count;
        var rx = ClampCornerRadius(rectangle.CornerRadiusX, b.Width);
        var ry = ClampCornerRadius(rectangle.CornerRadiusY, b.Height);
        if (!rectangle.HasRoundedCorners || rx <= 1e-12 || ry <= 1e-12)
        {
            AddPolyline(Corners(b), true, output);
        }
        else
        {
            output.Add(CadEdgePrimitive.Segment(new(b.MinX + rx, b.MinY), new(b.MaxX - rx, b.MinY)));
            output.Add(CadEdgePrimitive.Segment(new(b.MaxX, b.MinY + ry), new(b.MaxX, b.MaxY - ry)));
            output.Add(CadEdgePrimitive.Segment(new(b.MaxX - rx, b.MaxY), new(b.MinX + rx, b.MaxY)));
            output.Add(CadEdgePrimitive.Segment(new(b.MinX, b.MaxY - ry), new(b.MinX, b.MinY + ry)));
            output.Add(CadEdgePrimitive.Ellipse(new(b.MinX + rx, b.MinY + ry), rx, ry, 0, Math.PI, Math.PI / 2));
            output.Add(CadEdgePrimitive.Ellipse(new(b.MaxX - rx, b.MinY + ry), rx, ry, 0, Math.PI * 1.5, Math.PI / 2));
            output.Add(CadEdgePrimitive.Ellipse(new(b.MaxX - rx, b.MaxY - ry), rx, ry, 0, 0, Math.PI / 2));
            output.Add(CadEdgePrimitive.Ellipse(new(b.MinX + rx, b.MaxY - ry), rx, ry, 0, Math.PI / 2, Math.PI / 2));
        }

        if (rectangle.RotationRadians == 0)
            return;
        var rotation = rectangle.GeometryTransform;
        for (var i = start; i < output.Count; i++)
            output[i] = output[i].Transform(rotation);
    }

    private static double ClampCornerRadius(double radius, double size) =>
        radius <= 0 || !double.IsFinite(radius) ? 0 : Math.Min(radius, size * 0.5);

    private static void AddSpline(CadSpline spline, List<CadEdgePrimitive> output)
    {
        IReadOnlyList<CadBezierSegmentD> beziers;
        try
        {
            beziers = spline.GetBezierSegments();
        }
        catch (InvalidOperationException)
        {
            // A rational curve whose cubic display approximation exceeds its budget: use the sampled curve.
            AddPolyline(spline.EnumerateFlattenedPoints(24).ToArray(), false, output);
            return;
        }

        foreach (var bezier in beziers)
            output.Add(CadEdgePrimitive.Cubic(bezier.Start, bezier.Control1, bezier.Control2, bezier.End));
    }

    private static void AddCompositePath(CadCompositePath path, List<CadEdgePrimitive> output)
    {
        var current = path.StartPoint;
        foreach (var segment in path.Segments)
        {
            var end = CadCompositePath.GetEndPoint(current, segment);
            switch (segment)
            {
                case CadCompositeLineSegment:
                    output.Add(CadEdgePrimitive.Segment(current, end));
                    break;
                case CadCompositeArcSegment arc:
                    var radius = current.DistanceTo(arc.Center);
                    output.Add(CadEdgePrimitive.Ellipse(arc.Center, radius, radius, 0,
                        Math.Atan2(current.Y - arc.Center.Y, current.X - arc.Center.X), arc.SweepAngleRadians));
                    break;
                case CadCompositeSplineSegment spline:
                    var points = new CadPointD[spline.FitPoints.Count + 1];
                    points[0] = current;
                    for (var i = 0; i < spline.FitPoints.Count; i++)
                        points[i + 1] = spline.FitPoints[i];
                    foreach (var bezier in CadSpline.CreateBezierSegments(points))
                        output.Add(CadEdgePrimitive.Cubic(bezier.Start, bezier.Control1, bezier.Control2, bezier.End));
                    break;
            }
            current = end;
        }

        if (path.Closed && !current.Equals(path.StartPoint))
            output.Add(CadEdgePrimitive.Segment(current, path.StartPoint));
    }

    #region Point distance

    /// <summary>
    /// Smallest distance from the point to the primitives. Results above <paramref name="limit"/> are only
    /// guaranteed to be above it; work on far pieces of curves is skipped.
    /// </summary>
    public static double Distance(List<CadEdgePrimitive> primitives, CadPointD point, double limit)
    {
        var best = double.PositiveInfinity;
        foreach (var primitive in primitives)
        {
            best = Math.Min(best, Distance(primitive, point, Math.Min(best, limit)));
            if (best == 0)
                break;
        }
        return best;
    }

    public static double Distance(CadEdgePrimitive primitive, CadPointD point, double limit) => primitive.Kind switch
    {
        CadEdgePrimitiveKind.Segment => DistanceToSegment(point, primitive.A, primitive.B),
        CadEdgePrimitiveKind.Conic => DistanceToConic(point, primitive),
        _ => DistanceToCubic(point, primitive.A, primitive.B, primitive.C, primitive.D, limit)
    };

    public static double DistanceToSegment(CadPointD point, CadPointD start, CadPointD end)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var lengthSquared = dx * dx + dy * dy;
        var px = point.X - start.X;
        var py = point.Y - start.Y;
        if (lengthSquared <= 0)
            return Math.Sqrt(px * px + py * py);

        var t = Math.Clamp((px * dx + py * dy) / lengthSquared, 0, 1);
        var ex = px - t * dx;
        var ey = py - t * dy;
        return Math.Sqrt(ex * ex + ey * ey);
    }

    /// <summary>
    /// Bezier distance by subdivision that only refines pieces whose control box is near the point, so
    /// the work grows with the logarithm of the zoom instead of the curve length over the tolerance.
    /// </summary>
    private static double DistanceToCubic(CadPointD point, CadPointD p0, CadPointD p1, CadPointD p2, CadPointD p3, double limit)
    {
        var best = Math.Min(point.DistanceTo(p0), point.DistanceTo(p3));
        var magnitude = Math.Max(Math.Max(Math.Abs(point.X), Math.Abs(point.Y)), MaxAbs(p0, p1, p2, p3));
        var precision = Math.Max(double.IsFinite(limit) ? limit * 0.01 : 0, magnitude * 1e-15 + 1e-300);
        var budget = CubicNodeBudget;
        Visit(p0, p1, p2, p3, 0);
        return best;

        void Visit(CadPointD a, CadPointD b, CadPointD c, CadPointD d, int depth)
        {
            var box = CadRectD.Empty.ExpandToInclude(a).ExpandToInclude(b).ExpandToInclude(c).ExpandToInclude(d);
            var boxDistance = DistanceToRect(point, box);
            if (boxDistance >= best || boxDistance > limit + precision)
                return;

            if (--budget <= 0 || depth >= CubicMaxDepth ||
                Math.Max(DistanceToSegment(b, a, d), DistanceToSegment(c, a, d)) <= precision)
            {
                best = Math.Min(best, DistanceToSegment(point, a, d));
                return;
            }

            Split(a, b, c, d, out var l1, out var l2, out var mid, out var r1, out var r2);
            Visit(a, l1, l2, mid, depth + 1);
            Visit(mid, r1, r2, d, depth + 1);
        }
    }

    public static void Split(CadPointD a, CadPointD b, CadPointD c, CadPointD d,
        out CadPointD l1, out CadPointD l2, out CadPointD mid, out CadPointD r1, out CadPointD r2)
    {
        var ab = Mid(a, b);
        var bc = Mid(b, c);
        var cd = Mid(c, d);
        l1 = ab;
        l2 = Mid(ab, bc);
        r2 = cd;
        r1 = Mid(bc, cd);
        mid = Mid(l2, r1);
    }

    private static CadPointD Mid(CadPointD a, CadPointD b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    private static double MaxAbs(CadPointD a, CadPointD b, CadPointD c, CadPointD d) =>
        Math.Max(Math.Max(Math.Max(Math.Abs(a.X), Math.Abs(a.Y)), Math.Max(Math.Abs(b.X), Math.Abs(b.Y))),
            Math.Max(Math.Max(Math.Abs(c.X), Math.Abs(c.Y)), Math.Max(Math.Abs(d.X), Math.Abs(d.Y))));

    public static double DistanceToRect(CadPointD point, CadRectD rect)
    {
        var dx = Math.Max(Math.Max(rect.MinX - point.X, 0), point.X - rect.MaxX);
        var dy = Math.Max(Math.Max(rect.MinY - point.Y, 0), point.Y - rect.MaxY);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>True distance from a point to an elliptical arc in conjugate-diameter form.</summary>
    public static double DistanceToConic(CadPointD point, CadEdgePrimitive conic) =>
        DistanceToConic(point, conic, out _);

    public static double DistanceToConic(CadPointD point, CadEdgePrimitive conic, out double parameter)
    {
        var u = conic.U;
        var v = conic.V;
        var t0 = 0.5 * Math.Atan2(2 * u.Dot(v), u.LengthSquared - v.LengthSquared);
        var cos0 = Math.Cos(t0);
        var sin0 = Math.Sin(t0);
        var e1 = u * cos0 + v * sin0;
        var e2 = u * -sin0 + v * cos0;
        var a = e1.Length;
        var b = e2.Length;
        var full = conic.IsFullConic;
        var size = Math.Max(a, b);
        if (!(size > 0) || Math.Min(a, b) <= size * 1e-10)
            return DistanceToFlattenedConic(point, conic, out parameter);

        var offset = point - conic.A;
        var x = offset.Dot(e1) / a;
        var y = offset.Dot(e2) / b;
        var (nearX, nearY) = ClosestPointOnEllipse(a, b, x, y);
        var nearest = Math.Atan2(nearY / b, nearX / a) + t0;
        if (full || ContainsAngle(conic.Start, conic.Sweep, nearest))
        {
            parameter = nearest;
            return Hypot(nearX - x, nearY - y);
        }

        // The full ellipse's nearest point lies outside the arc: the arc's nearest point is an endpoint or
        // the ellipse's other local minimum. Scanning in the parametric angle resolves the flat sides and
        // scanning in the normal-direction angle resolves the tips of eccentric ellipses; each sampled
        // minimum is then refined.
        var s0 = conic.Start - t0;
        var sweep = conic.Sweep;
        double F(double s)
        {
            var dx = a * Math.Cos(s) - x;
            var dy = b * Math.Sin(s) - y;
            return dx * dx + dy * dy;
        }
        double NormalAngle(double s) => Math.Atan2(a * Math.Sin(s), b * Math.Cos(s));
        double FromNormal(double phi) => Math.Atan2(b * Math.Sin(phi), a * Math.Cos(phi));

        var bestS = s0;
        var bestF = F(s0);
        var endF = F(s0 + sweep);
        if (endF < bestF)
        {
            bestF = endF;
            bestS = s0 + sweep;
        }

        var phi0 = NormalAngle(s0);
        var delta = NormalAngle(s0 + sweep) - phi0;
        delta += TwoPi * Math.Round((sweep - delta) / TwoPi);
        Scan(FromNormal, phi0, delta);
        Scan(static s => s, s0, sweep);

        parameter = bestS + t0;
        return Math.Sqrt(bestF);

        void Scan(Func<double, double> toParameter, double from, double span)
        {
            var count = Math.Max(16, (int)Math.Ceiling(Math.Abs(span) / TwoPi * 128));
            var previous = F(toParameter(from));
            var current = F(toParameter(from + span / count));
            // A minimum just inside an end is bracketed by the end sample itself.
            if (previous <= current)
                Refine(0, 1);
            for (var i = 1; i < count; i++)
            {
                var next = F(toParameter(from + span * (i + 1) / count));
                if (current <= previous && current <= next)
                    Refine(i - 1, i + 1);
                else if (i == count - 1 && next <= current)
                    Refine(count - 1, count);
                previous = current;
                current = next;
            }

            void Refine(int first, int last)
            {
                var low = from + span * first / count;
                var high = from + span * last / count;
                var refined = toParameter(GoldenMinimum(value => F(toParameter(value)), Math.Min(low, high), Math.Max(low, high)));
                var value = F(refined);
                if (value < bestF)
                {
                    bestF = value;
                    bestS = refined;
                }
            }
        }
    }

    private static double DistanceToFlattenedConic(CadPointD point, CadEdgePrimitive conic, out double parameter)
    {
        const int count = 256;
        parameter = conic.Start;
        var best = double.PositiveInfinity;
        var previous = conic.ConicPoint(conic.Start);
        for (var i = 1; i <= count; i++)
        {
            var t = conic.Start + conic.Sweep * i / count;
            var current = conic.ConicPoint(t);
            var distance = DistanceToSegment(point, previous, current);
            if (distance < best)
            {
                best = distance;
                parameter = t;
            }
            previous = current;
        }
        return best;
    }

    private static double GoldenMinimum(Func<double, double> f, double low, double high)
    {
        const double ratio = 0.6180339887498949;
        var c = high - ratio * (high - low);
        var d = low + ratio * (high - low);
        var fc = f(c);
        var fd = f(d);
        for (var i = 0; i < 80 && high - low > 1e-15 * Math.Max(1, Math.Abs(low)); i++)
        {
            if (fc < fd)
            {
                high = d;
                d = c;
                fd = fc;
                c = high - ratio * (high - low);
                fc = f(c);
            }
            else
            {
                low = c;
                c = d;
                fc = fd;
                d = low + ratio * (high - low);
                fd = f(d);
            }
        }
        return (low + high) * 0.5;
    }

    /// <summary>
    /// Nearest point on the axis-aligned ellipse x²/a² + y²/b² = 1 by Eberly's robust bisection, which
    /// stays exact for any eccentricity and for points on either axis.
    /// </summary>
    internal static (double X, double Y) ClosestPointOnEllipse(double a, double b, double x, double y)
    {
        if (a < b)
        {
            var (swappedY, swappedX) = ClosestPointOnEllipse(b, a, y, x);
            return (swappedX, swappedY);
        }

        var signX = x < 0 ? -1.0 : 1.0;
        var signY = y < 0 ? -1.0 : 1.0;
        x = Math.Abs(x);
        y = Math.Abs(y);
        double nearX;
        double nearY;
        if (y > 0)
        {
            if (x > 0)
            {
                var z0 = x / a;
                var z1 = y / b;
                var g = z0 * z0 + z1 * z1 - 1;
                if (g != 0)
                {
                    var r0 = (a / b) * (a / b);
                    var root = EllipseRoot(r0, z0, z1, g);
                    nearX = r0 * x / (root + r0);
                    nearY = y / (root + 1);
                }
                else
                {
                    nearX = x;
                    nearY = y;
                }
            }
            else
            {
                nearX = 0;
                nearY = b;
            }
        }
        else
        {
            var numerator = a * x;
            var denominator = a * a - b * b;
            if (numerator < denominator)
            {
                var ratio = numerator / denominator;
                nearX = a * ratio;
                nearY = b * Math.Sqrt(Math.Max(0, 1 - ratio * ratio));
            }
            else
            {
                nearX = a;
                nearY = 0;
            }
        }

        return (signX * nearX, signY * nearY);
    }

    private static double EllipseRoot(double r0, double z0, double z1, double g)
    {
        var n0 = r0 * z0;
        var s0 = z1 - 1;
        var s1 = g < 0 ? 0 : Hypot(n0, z1) - 1;
        var s = 0.0;
        for (var i = 0; i < 1100; i++)
        {
            s = (s0 + s1) * 0.5;
            if (s == s0 || s == s1)
                break;
            var ratio0 = n0 / (s + r0);
            var ratio1 = z1 / (s + 1);
            g = ratio0 * ratio0 + ratio1 * ratio1 - 1;
            if (g > 0)
                s0 = s;
            else if (g < 0)
                s1 = s;
            else
                break;
        }
        return s;
    }

    private static double Hypot(double x, double y)
    {
        x = Math.Abs(x);
        y = Math.Abs(y);
        var max = Math.Max(x, y);
        if (max == 0)
            return 0;
        var min = Math.Min(x, y) / max;
        return max * Math.Sqrt(1 + min * min);
    }

    public static bool ContainsAngle(double start, double sweep, double angle)
    {
        if (Math.Abs(sweep) >= TwoPi - 1e-12)
            return true;
        var delta = sweep > 0 ? NormalizePositive(angle - start) : NormalizePositive(start - angle);
        return delta <= Math.Abs(sweep) + 1e-12 || delta >= TwoPi - 1e-12;
    }

    private static double NormalizePositive(double radians)
    {
        var result = radians % TwoPi;
        return result < 0 ? result + TwoPi : result;
    }

    #endregion Point distance
}
