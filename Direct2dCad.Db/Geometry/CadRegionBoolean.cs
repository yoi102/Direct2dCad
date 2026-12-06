using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Db.Geometry;

public enum CadBooleanOperation { Union, Intersection, Difference }

/// <summary>Analytic boundary arrangement. No tessellation is used to decide topology or store results.</summary>
public static class CadRegionBoolean
{
    public const int MaximumInputEdges = 2048;
    public static bool Supports(CadEntity entity) => entity switch
    {
        CadRegion => true,
        CadCircle => true,
        CadEllipse => true,
        CadArc a => a.IsFullCircle,
        CadEllipseArc a => Math.Abs(Math.Abs(a.SweepAngleRadians) - 2 * Math.PI) <= 1e-12,
        CadRectangle r => !r.HasRoundedCorners,
        CadPolyline p => p.Closed && p.Points.Count >= 3,
        CadCompositePath p => p.Closed && p.Segments.All(s => s is CadCompositeLineSegment or CadCompositeArcSegment),
        _ => false
    };

    public static IReadOnlyList<CadRegionContour> GetContours(CadEntity entity)
    {
        if (!Supports(entity))
            throw new NotSupportedException("Boolean operations require closed line, circular or elliptical boundaries, or regions.");
        return entity is CadRegion region
            ? region.Contours
            : [new CadRegionContour(CadPlanarCurves.Get(entity).Where(p => !p.IsLine || !CadGeometryTolerance.Coincident(p.Start, p.End)))];
    }

    public static IReadOnlyList<CadRegionContour> Compute(IReadOnlyList<CadEntity> operands, CadBooleanOperation operation, int subject = 0) =>
        Compute(operands.Select(GetContours).ToArray(), operation, subject);

    public static IReadOnlyList<CadRegionContour> Compute(
        IReadOnlyList<IReadOnlyList<CadRegionContour>> operands, CadBooleanOperation operation, int subject = 0, CancellationToken token = default)
    {
        if (!Enum.IsDefined(operation) || operands.Count < 2 || subject < 0 || subject >= operands.Count)
            throw new ArgumentException("At least two operands and a valid operation/subject are required.");
        token.ThrowIfCancellationRequested();
        var shapes = operands.ToArray();
        var shapeBounds = shapes.Select(s => s.Aggregate(CadRectD.Empty, (b, c) => b.Union(c.Bounds))).ToArray();
        if (shapes.Sum(s => s.Sum(c => (long)c.Edges.Count)) > MaximumInputEdges)
            throw new NotSupportedException("Boolean input exceeds the 2048-edge operation budget.");
        foreach (var shape in shapes)
            ValidateSimple(shape, token);
        var edges = shapes.SelectMany(s => s).SelectMany(c => c.Edges).ToArray();
        foreach (var edge in edges)
        {
            if (edge.IsEllipse)
                CadConicIntersections.ValidateCondition(edge);
        }
        var bounds = edges.Select(BoundaryBounds).ToArray();
        var cuts = edges.Select(p => new List<double> { 0, 1 }).ToArray();
        var cutCount = edges.Length * 2;
        for (var i = 0; i < edges.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!edges[i].IsLine)
            {
                foreach (var t in edges[i].ExtremaParameters())
                    AddCut(i, edges[i].At(t));
            }
            for (var j = i + 1; j < edges.Length; j++)
            {
                if ((j & 127) == 0)
                    token.ThrowIfCancellationRequested();
                if (!bounds[i].Intersects(bounds[j]))
                    continue;
                foreach (var q in Nodes(edges[i], edges[j]))
                {
                    AddCut(i, q);
                    AddCut(j, q);
                }
            }
        }
        void AddCut(int i, CadPointD point)
        {
            var p = edges[i];
            var t = p.Parameter(point);
            if (t > 1e-11
                && t < 1 - 1e-11
                && CadRegionGeometry.Distance(p, point) <= CadGeometryTolerance.For(Math.Max(Math.Abs(point.X), Math.Abs(point.Y))) * 4
                && !cuts[i].Any(v => Math.Abs(v - t) <= 1e-11))
            {
                cuts[i].Add(t);
                if (++cutCount > 32768)
                    throw new NotSupportedException("Boolean arrangement exceeds its edge budget.");
            }
        }
        bool Material(CadPointD q)
        {
            bool Inside(int index) => shapeBounds[index].Contains(q) && CadRegionGeometry.Contains(shapes[index], q);
            if (operation == CadBooleanOperation.Difference)
            {
                if (!Inside(subject))
                    return false;
                for (var index = 0; index < shapes.Length; index++)
                {
                    if ((index & 127) == 0)
                        token.ThrowIfCancellationRequested();
                    if (index != subject && Inside(index))
                        return false;
                }
                return true;
            }
            for (var index = 0; index < shapes.Length; index++)
            {
                if ((index & 127) == 0)
                    token.ThrowIfCancellationRequested();
                var inside = Inside(index);
                if (operation == CadBooleanOperation.Union && inside)
                    return true;
                if (operation == CadBooleanOperation.Intersection && !inside)
                    return false;
            }
            return operation == CadBooleanOperation.Intersection;
        }
        var boundary = new List<CadPlanarPrimitive>();
        for (var i = 0; i < edges.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var ts = cuts[i].Order().Aggregate(new List<double>(), (list, t) =>
            {
                if (list.Count == 0 || t - list[^1] > 1e-11)
                    list.Add(t);
                return list;
            });
            for (var j = 1; j < ts.Count; j++)
            {
                token.ThrowIfCancellationRequested();
                var p = Slice(edges[i], ts[j - 1], ts[j]);
                var mid = p.At(.5);
                var tolerance = CadGeometryTolerance.For(Math.Max(Math.Abs(mid.X), Math.Abs(mid.Y)));
                var length = p.Length;
                if (length <= tolerance * 2)
                    continue;
                var tangent = Tangent(p, .5);
                var normal = new CadVectorD(-tangent.Y, tangent.X);
                var clearance = length;
                for (var k = 0; k < edges.Length; k++)
                {
                    if ((k & 127) == 0)
                        token.ThrowIfCancellationRequested();
                    var dx = Math.Max(bounds[k].MinX - mid.X, Math.Max(0, mid.X - bounds[k].MaxX));
                    var dy = Math.Max(bounds[k].MinY - mid.Y, Math.Max(0, mid.Y - bounds[k].MaxY));
                    if (dx * dx + dy * dy > clearance * clearance)
                        continue;
                    var distance = CadRegionGeometry.Distance(edges[k], mid);
                    if (k != i && distance <= tolerance * 4 && !CadConicIntersections.SameSupport(edges[i], edges[k]))
                        throw new InvalidOperationException("Distinct boundaries cannot be separated within geometry tolerance.");
                    if (distance > tolerance * 4 && distance < clearance)
                        clearance = distance;
                }
                var epsilon = Math.Min(Math.Max(length * 1e-4, tolerance * 8), Math.Min(length * .1, clearance * .2));
                if (epsilon <= tolerance * 4)
                    throw new InvalidOperationException("Boundary separation is below the geometry tolerance.");
                var left = Material(mid + normal * epsilon);
                var right = Material(mid - normal * epsilon);
                if (left == right)
                    continue;
                if (!left)
                    p = Reverse(p);
                if (!boundary.Any(e => Same(e, p, tolerance * 4)))
                    boundary.Add(p);
                if (boundary.Count > 32768)
                    throw new NotSupportedException("Boolean result exceeds the edge budget.");
            }
        }
        // Tracing joins edges with the same 4x tolerance the cuts were accepted with: a vertex within 4x of another
        // edge cuts that edge at its projection, so the two ends of such a junction can be up to 4x apart, and so can
        // the ends around a dropped sub-tolerance piece. Welded afterwards so contours stay continuous at 1x.
        var contours = new List<CadRegionContour>();
        while (boundary.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var loop = new List<CadPlanarPrimitive> { boundary[0] };
            boundary.RemoveAt(0);
            while (loop.Count > 0 && !Joined(loop[^1].End, loop[0].Start))
            {
                token.ThrowIfCancellationRequested();
                var last = loop[^1];
                var back = Tangent(last, 1) * -1;
                var bestIndex = -1;
                var bestAngle = double.NegativeInfinity;
                var bestLookaheadAngle = double.NegativeInfinity;
                for (var i = 0; i < boundary.Count; i++)
                {
                    var candidate = boundary[i];
                    if (!Joined(candidate.Start, last.End))
                        continue;
                    var outTangent = Tangent(candidate, 0);
                    var angle = LeftTurnAngleFromBack(back, outTangent);
                    var lookahead = (candidate.At(0.05) - candidate.Start).Normalize();
                    var lookaheadAngle = lookahead.Length > 0 ? LeftTurnAngleFromBack(back, lookahead) : angle;
                    if (bestIndex < 0 ||
                        angle > bestAngle + 1e-9 ||
                        (Math.Abs(angle - bestAngle) <= 1e-9 && lookaheadAngle > bestLookaheadAngle))
                    {
                        bestIndex = i;
                        bestAngle = angle;
                        bestLookaheadAngle = lookaheadAngle;
                    }
                }
                if (bestIndex < 0)
                    throw new InvalidOperationException("Could not close the result boundary within geometry tolerance.");
                var chosen = boundary[bestIndex];
                boundary.RemoveAt(bestIndex);
                loop.Add(chosen);

                // If the path revisits an intermediate vertex (e.g., vertex-touching lobes or a hole touching an
                // outer boundary), peel off the inner simple cycle immediately instead of merging into a figure-8.
                for (var k = 1; k < loop.Count; k++)
                {
                    if (Joined(chosen.End, loop[k].Start))
                    {
                        var cycle = loop.GetRange(k, loop.Count - k);
                        loop.RemoveRange(k, loop.Count - k);
                        contours.Add(new CadRegionContour(Weld(cycle)));
                        break;
                    }
                }
            }
            if (loop.Count > 0)
                contours.Add(new CadRegionContour(Weld(loop)));
        }
        return contours.AsReadOnly();
    }

    private static bool Joined(CadPointD a, CadPointD b) =>
        a.DistanceTo(b) <= CadGeometryTolerance.For(Math.Max(Math.Max(Math.Abs(a.X), Math.Abs(a.Y)), Math.Max(Math.Abs(b.X), Math.Abs(b.Y)))) * 4;

    /// <summary>Closes junctions that tracing joined beyond 1x; junctions already within 1x are left untouched.</summary>
    private static List<CadPlanarPrimitive> Weld(List<CadPlanarPrimitive> loop)
    {
        var welded = new List<CadPlanarPrimitive>(loop);
        for (var i = 0; i < welded.Count; i++)
        {
            var next = (i + 1) % welded.Count;
            var end = welded[i].End;
            var start = welded[next].Start;
            if (CadGeometryTolerance.Coincident(end, start))
                continue;
            // A line can absorb the gap. A curve's ends must stay on the curve, so two curves are trimmed or extended
            // to where their supports meet. A bridging line (1x-4x long) is no answer: its far end would lie within the
            // next Boolean's 4x vertex test of the other curve, so the result could not be used as an operand again.
            if (welded[next].IsLine)
                welded[next] = welded[next] with { Start = end };
            else if (welded[i].IsLine)
                welded[i] = welded[i] with { End = start };
            else if (next != i && Meet(welded[i], welded[next]) is var (a, b))
                (welded[i], welded[next]) = (a, b);
            else
                throw new InvalidOperationException("Could not close the result boundary within geometry tolerance.");
        }
        return welded;
    }

    /// <summary>
    /// Re-ends <paramref name="a"/> and re-starts <paramref name="b"/> where their supports meet within the tracing
    /// tolerance of both ends; null when they do not, or when the moved ends would not survive the next Boolean.
    /// </summary>
    private static (CadPlanarPrimitive, CadPlanarPrimitive)? Meet(CadPlanarPrimitive a, CadPlanarPrimitive b)
    {
        CadPointD? meeting = null;
        if (CadConicIntersections.SameSupport(a, b))
            meeting = a.End;
        else
        {
            double Gap(CadPointD q) => Math.Max(q.DistanceTo(a.End), q.DistanceTo(b.Start));
            foreach (var q in CadPlanarGeometry.Intersections(a, b, extendA: true, extendB: true))
            {
                if (Joined(q, a.End) && Joined(q, b.Start) && (meeting is not { } m || Gap(q) < Gap(m)))
                    meeting = q;
            }
        }
        if (meeting is not { } x)
            return null;
        var ta = a.Parameter(x);
        var tb = b.Parameter(x);
        // Only move the junction along each curve; never flip or swallow a piece.
        if (!(ta > 0 && tb < 1))
            return null;
        var endA = a.Slice(0, ta) with { Start = a.Start, End = x };
        var startB = b.Slice(tb, 1) with { Start = x, End = b.End };
        // Pieces end at extrema because every Boolean cuts there. Extended past one by over 2x, a curve would be cut
        // there again, leaving a piece at x too long to drop and too close to the other curve to separate.
        return ExtremumBeyond(endA, 1 / ta, 1, x) || ExtremumBeyond(startB, 0, -tb / (1 - tb), x) ? null : (endA, startB);
    }

    private static bool ExtremumBeyond(CadPlanarPrimitive p, double from, double to, CadPointD x) =>
        p.ExtremaParameters().Any(t => t >= from - 1e-11 && t <= to + 1e-11 && p.At(t).DistanceTo(x) > PointTolerance(x) / 2);

    private static double LeftTurnAngleFromBack(CadVectorD back, CadVectorD outgoing)
    {
        var cross = CadPlanarGeometry.Cross(back, outgoing);
        var dot = back.Dot(outgoing);
        // Exact reversal stays at 0 (lowest priority) instead of wrapping negative-zero noise to 2*pi.
        if (Math.Abs(cross) <= 1e-12 && dot > 0)
            return 0.0;
        return CadPlanarPrimitive.PositiveAngle(Math.Atan2(cross, dot));
    }

    private static double PointTolerance(CadPointD point) =>
        CadGeometryTolerance.For(Math.Max(Math.Abs(point.X), Math.Abs(point.Y))) * 4;

    private static void ValidateSimple(IReadOnlyList<CadRegionContour> contours, CancellationToken token)
    {
        var all = contours.SelectMany((c, ci) => c.Edges.Select((p, pi) => (p, ci, pi, count: c.Edges.Count))).ToArray();
        var bounds = all.Select(x => BoundaryBounds(x.p)).ToArray();
        for (var i = 0; i < all.Length; i++)
        {
            for (var j = i + 1; j < all.Length; j++)
            {
                if ((j & 127) == 0)
                    token.ThrowIfCancellationRequested();
                if (!bounds[i].Intersects(bounds[j]))
                    continue;
                var a = all[i];
                var b = all[j];
                var adjacent = a.ci == b.ci && (b.pi == a.pi + 1 || a.pi == 0 && b.pi == a.count - 1);
                foreach (var q in Nodes(a.p, b.p))
                {
                    var atAEnd = CadGeometryTolerance.Coincident(q, a.p.Start) || CadGeometryTolerance.Coincident(q, a.p.End);
                    var atBEnd = CadGeometryTolerance.Coincident(q, b.p.Start) || CadGeometryTolerance.Coincident(q, b.p.End);
                    if (!atAEnd || !atBEnd || (!adjacent && a.ci == b.ci))
                        throw new InvalidOperationException("Self-intersecting or overlapping contours cannot be used in a Boolean operation.");
                }
                var aMid = a.p.At(.5);
                var bMid = b.p.At(.5);
                if (CadRegionGeometry.Distance(a.p, bMid) <= PointTolerance(bMid) &&
                    CadRegionGeometry.Distance(b.p, aMid) <= PointTolerance(aMid))
                    throw new InvalidOperationException("Overlapping boundaries within an operand are not supported.");
            }
        }
    }
    private static IEnumerable<CadPointD> Nodes(CadPlanarPrimitive a, CadPlanarPrimitive b)
    {
        foreach (var q in CadPlanarGeometry.Intersections(a, b))
            yield return q;
        // Node collinear and coincident circular/elliptical overlaps at both operands' endpoints.
        foreach (var q in new[] { a.Start, a.End, b.Start, b.End })
        {
            var tolerance = PointTolerance(q);
            if (CadRegionGeometry.Distance(a, q) <= tolerance && CadRegionGeometry.Distance(b, q) <= tolerance)
                yield return q;
        }
    }
    private static CadPlanarPrimitive Slice(CadPlanarPrimitive p, double a, double b) => p.Slice(a, b);
    private static CadPlanarPrimitive Reverse(CadPlanarPrimitive p) => p.Reversed();
    private static bool Same(CadPlanarPrimitive a, CadPlanarPrimitive b, double tolerance) =>
        a.IsLine == b.IsLine && a.Start.DistanceTo(b.Start) <= tolerance && a.End.DistanceTo(b.End) <= tolerance && a.At(.5).DistanceTo(b.At(.5)) <= tolerance;
    private static CadVectorD Tangent(CadPlanarPrimitive p, double t) => p.TangentAt(t).Normalize();
    private static CadRectD BoundaryBounds(CadPlanarPrimitive p)
    {
        var bounds = CadRectD.Empty.ExpandToInclude(p.Start).ExpandToInclude(p.End);
        foreach (var t in p.ExtremaParameters())
            bounds = bounds.ExpandToInclude(p.At(t));
        return bounds.Inflate(CadGeometryTolerance.For(Math.Max(Math.Max(Math.Abs(bounds.MinX), Math.Abs(bounds.MaxX)),
            Math.Max(Math.Abs(bounds.MinY), Math.Abs(bounds.MaxY)))) * 4);
    }
}
