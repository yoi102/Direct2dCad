using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;

namespace Direct2dCad.ViewModels.Services.Snapping;

internal sealed record CadSnapCandidate(CadPointD Point, CadObjectSnapModes Kind, int Priority);

/// <summary>Snaps a grip drag must not offer: those of the dragged entity at the grip's own (moving) position.</summary>
internal sealed record CadSnapExclusion(EntityId EntityId, CadPointD Point)
{
    public bool Excludes(EntityId owner, CadPointD point) => owner == EntityId &&
        point.DistanceTo(Point) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(Point.X), Math.Abs(Point.Y)));
}

/// <summary>Queries the active-space index and retains candidates inside a screen-space hysteresis band.</summary>
internal sealed class CadObjectSnapController
{
    /// <summary>Pair work (nearest, quadrant, intersection, perpendicular, tangent) is bounded to this many primitives near the cursor.</summary>
    internal const int MaximumPrimitives = 128;
    /// <summary>Chords produced per spline; tessellation only refines Bezier hulls that reach the aperture.</summary>
    private const int MaximumSplineChords = 64;

    public CadSnapCandidate? Current { get; private set; }
    public IReadOnlyList<CadSnapCandidate> Candidates { get; private set; } = [];
    // A cycled choice holds over priority while it stays inside the hysteresis band; it resets when it disappears.
    private CadSnapCandidate? _cycled;
    private ResolveKey? _lastKey;
    private CadPointD _lastPoint;
    public void Clear() { Current = null; Candidates = []; _cycled = null; _lastKey = null; }
    public void Cycle()
    {
        _lastKey = null;
        if (Candidates.Count > 1)
        {
            var index = Current is null ? -1 : Candidates.ToList().IndexOf(Current);
            Current = _cycled = Candidates[(index + 1) % Candidates.Count];
        }
    }

    /// <summary>
    /// <see cref="Resolve(CadDocument,BlockId,CadViewport,Func{BlockId,CadRectD,IReadOnlyList{EntityId}},CadPointD,CadPointD?,CadSnapExclusion?)"/>
    /// memoized on its inputs. A pointer move resolves the snap for the status bar and again for the overlay frame with
    /// the same point; Resolve is deterministic for unchanged inputs, so the second call reuses the result.
    /// </summary>
    /// <param name="documentVersion">Bumped by every document change, including view (snap, grid, origin) settings.</param>
    /// <param name="reused">True when the previous result was returned and candidate state is unchanged.</param>
    public CadPointD Resolve(CadDocument document, long documentVersion, BlockId blockId, CadViewport viewport,
        Func<BlockId, CadRectD, IReadOnlyList<EntityId>> query, CadPointD pointer, CadPointD? anchor, out bool reused,
        CadSnapExclusion? exclusion = null)
    {
        var key = new ResolveKey(documentVersion, blockId, viewport, viewport.Zoom, viewport.Offset,
            viewport.ViewWidth, viewport.ViewHeight, query, pointer, anchor, exclusion);
        // CadDocument equality is by Id; a reloaded document must not hit the cache, so compare the instance.
        if (_lastKey is { } last && ReferenceEquals(_lastDocument, document) && last.Equals(key)) { reused = true; return _lastPoint; }
        reused = false;
        _lastPoint = Resolve(document, blockId, viewport, query, pointer, anchor, exclusion);
        _lastKey = key;
        _lastDocument = document;
        return _lastPoint;
    }

    private CadDocument? _lastDocument;
    private readonly List<CadSnapCandidate> _resultScratch = [];
    private readonly List<SnapPrimitive> _primitivesScratch = [];
    private readonly HashSet<BlockId> _visitedScratch = [];
    private readonly List<CadPlanarPrimitive> _localScratch = [];

    private readonly record struct ResolveKey(long DocumentVersion, BlockId BlockId, CadViewport Viewport,
        double Zoom, CadPointD Offset, double ViewWidth, double ViewHeight, Func<BlockId, CadRectD, IReadOnlyList<EntityId>> Query,
        CadPointD Pointer, CadPointD? Anchor, CadSnapExclusion? Exclusion);

    /// <summary>A primitive near the cursor; <c>Chord</c> numbers the spline a tessellated chord belongs to (0 for exact geometry).</summary>
    private readonly record struct SnapPrimitive(CadPlanarPrimitive Primitive, CadRectD Bounds, EntityId Owner, int Chord);

    public CadPointD Resolve(CadDocument document, BlockId blockId, CadViewport viewport,
        Func<BlockId, CadRectD, IReadOnlyList<EntityId>> query, CadPointD pointer, CadPointD? anchor, CadSnapExclusion? exclusion = null)
    {
        var settings = document.ViewSettings.Snap;
        var tolerance = settings.ScreenTolerance / Math.Max(viewport.Zoom, 1e-9);
        var result = _resultScratch;
        var primitives = _primitivesScratch;
        var visited = _visitedScratch;
        var local = _localScratch;
        result.Clear();
        primitives.Clear();
        visited.Clear();
        local.Clear();
        if (settings.ObjectsEnabled)
        {
            var bounds = CadRectD.FromLTRB(pointer.X - tolerance * 1.5, pointer.Y - tolerance * 1.5, pointer.X + tolerance * 1.5, pointer.Y + tolerance * 1.5);
            var budget = 4096; var splines = 0;
            var owner = default(EntityId);
            void Add(CadPointD p, CadObjectSnapModes kind, int priority, EntityId? other = null)
            {
                if ((settings.Modes & kind) == 0 || p.DistanceTo(pointer) > tolerance * 1.5 ||
                    exclusion?.Excludes(owner, p) == true || (other is { } second && exclusion?.Excludes(second, p) == true))
                    return;
                for (var i = 0; i < result.Count; i++)
                {
                    var existing = result[i];
                    if (existing.Kind == kind && CadGeometryTolerance.Coincident(existing.Point, p))
                        return;
                }
                result.Add(new(p, kind, priority));
            }
            void AddPrimitive(CadPlanarPrimitive primitive, EntityId primitiveOwner, int chord) =>
                primitives.Add(new(primitive, primitive.Bounds, primitiveOwner, chord));
            void AddSplineChords(CadSpline spline, CadMatrixD transform)
            {
                IReadOnlyList<CadBezierSegmentD> segments;
                try { segments = spline.GetBezierSegments(); } catch (InvalidOperationException) { return; }
                var flatness = tolerance * 1e-3; var chords = MaximumSplineChords; splines++;
                foreach (var b in segments)
                    Chord(transform.TransformPoint(b.Start), transform.TransformPoint(b.Control1),
                        transform.TransformPoint(b.Control2), transform.TransformPoint(b.End), 0);
                // Affine maps keep Bezier control hulls, so a hull outside the aperture holds no snap.
                void Chord(CadPointD a, CadPointD c1, CadPointD c2, CadPointD d, int depth)
                {
                    if (chords <= 0
                        || Math.Max(Math.Max(a.X, c1.X), Math.Max(c2.X, d.X)) < bounds.MinX
                        || Math.Min(Math.Min(a.X, c1.X), Math.Min(c2.X, d.X)) > bounds.MaxX
                        ||
                        Math.Max(Math.Max(a.Y, c1.Y), Math.Max(c2.Y, d.Y)) < bounds.MinY || Math.Min(Math.Min(a.Y, c1.Y), Math.Min(c2.Y, d.Y)) > bounds.MaxY)
                        return;
                    var line = CadPlanarPrimitive.Line(a, d);
                    if (depth >= 20 || Math.Max(c1.DistanceTo(line.NearestPoint(c1)), c2.DistanceTo(line.NearestPoint(c2))) <= flatness)
                    {
                        chords--;
                        AddPrimitive(line, owner, splines);
                        return;
                    }
                    static CadPointD Mid(CadPointD p, CadPointD q) => new((p.X + q.X) / 2, (p.Y + q.Y) / 2);
                    var ab = Mid(a, c1); var bc = Mid(c1, c2); var cd = Mid(c2, d); var abc = Mid(ab, bc); var bcd = Mid(bc, cd); var m = Mid(abc, bcd);
                    Chord(a, ab, abc, m, depth + 1); Chord(m, bcd, cd, d, depth + 1);
                }
            }
            void Visit(CadEntity entity, CadMatrixD transform, CadMatrixD inverse, int depth)
            {
                var visible = depth == 0
                    ? CadEntityAccessPolicy.IsSelectable(document, entity)
                    : !entity.IsErased && entity.IsVisible &&
                      (entity.LayerId.Equals(LayerId.Default) ||
                       document.TryGetLayer(entity.LayerId, out var layer) && layer is { IsVisible: true, IsFrozen: false });
                if (--budget < 0
                    || depth > 32
                    || !visible
                    || !entity.Bounds.Transform(transform).Intersects(bounds)) return;
                if (depth == 0) owner = entity.Id;
                if (entity is CadBlockReference reference)
                {
                    if (!document.TryGetBlock(reference.DefinitionBlockId, out var definition) || definition is null || !visited.Add(definition.Id)) return;
                    var nested = CadBlockTransform.Create(definition, reference) * transform;
                    if (!nested.TryInvert(out var nestedInverse)) { visited.Remove(definition.Id); return; }
                    foreach (var id in query(definition.Id, bounds.Transform(nestedInverse)))
                        if (document.TryGetEntity(id, out var child) && child is not null) Visit(child, nested, nestedInverse, depth + 1);
                    visited.Remove(definition.Id); return;
                }
                if (entity is CadEllipse ellipse) Add(transform.TransformPoint(ellipse.Center), CadObjectSnapModes.Center, 3);
                if (entity is CadEllipseArc ea)
                {
                    Add(transform.TransformPoint(ea.Center), CadObjectSnapModes.Center, 3);
                    Add(transform.TransformPoint(ea.StartPoint), CadObjectSnapModes.Endpoint, 0);
                    Add(transform.TransformPoint(ea.EndPoint), CadObjectSnapModes.Endpoint, 0);
                }
                if (entity is CadSpline spline)
                {
                    Add(transform.TransformPoint(spline.Nurbs.Evaluate(spline.Nurbs.ParameterStart)), CadObjectSnapModes.Endpoint, 0);
                    Add(transform.TransformPoint(spline.Nurbs.Evaluate(spline.Nurbs.ParameterEnd)), CadObjectSnapModes.Endpoint, 0);
                    if ((settings.Modes & (CadObjectSnapModes.Nearest | CadObjectSnapModes.Intersection)) != 0) AddSplineChords(spline, transform);
                    return;
                }
                // Only segments near the cursor: a long polyline neither allocates every segment nor fills the pair cap.
                local.Clear();
                if (!CadPlanarCurves.TryGetNear(entity, bounds.Transform(inverse), local)) return;
                var x = transform.TransformVector(CadVectorD.UnitX); var y = transform.TransformVector(CadVectorD.UnitY);
                foreach (var p in local)
                {
                    // A full circle or ellipse has no end or middle; its quadrant snaps cover the seam and 180 degrees.
                    if (p.IsLine || Math.Abs(p.Sweep) < Math.PI * 2 - 1e-10)
                    {
                        Add(transform.TransformPoint(p.Start), CadObjectSnapModes.Endpoint, 0);
                        Add(transform.TransformPoint(p.End), CadObjectSnapModes.Endpoint, 0);
                        Add(transform.TransformPoint(p.At(.5)), CadObjectSnapModes.Midpoint, 2);
                    }
                    if (!p.IsLine) Add(transform.TransformPoint(p.Center), CadObjectSnapModes.Center, 3);
                    if (p.IsLine) AddPrimitive(CadPlanarPrimitive.Line(transform.TransformPoint(p.Start), transform.TransformPoint(p.End)), owner, 0);
                    else if (Math.Abs(x.Length - y.Length) <= 1e-9 * Math.Max(x.Length, y.Length) && Math.Abs(x.Dot(y)) <= 1e-9 * x.Length * y.Length)
                    {
                        var c = transform.TransformPoint(p.Center); var start = transform.TransformPoint(p.Start);
                        if (p.IsEllipse)
                        {
                            var axis = transform.TransformVector(new(Math.Cos(p.Rotation), Math.Sin(p.Rotation)));
                            var sign = Math.Sign(x.Cross(y));
                            AddPrimitive(CadPlanarPrimitive.EllipseArc(c, p.RadiusX * x.Length, p.RadiusY * x.Length,
                                Math.Atan2(axis.Y, axis.X), p.StartAngle * sign, p.Sweep * sign), owner, 0);
                        }
                        else AddPrimitive(
                            CadPlanarPrimitive.Arc(c, p.Radius * x.Length, Math.Atan2(start.Y - c.Y, start.X - c.X), p.Sweep * Math.Sign(x.Cross(y))),
                            owner,
                            0);
                    }
                }
            }
            foreach (var id in query(blockId, bounds)) if (document.TryGetEntity(id, out var entity) && entity is not null)
                Visit(entity, CadMatrixD.Identity, CadMatrixD.Identity, 0);
            // Bound pair work in dense drawings; basic candidates remain available. Only primitives near the cursor
            // were collected, so the cap now trims crowding rather than whatever entity came first.
            var count = Math.Min(primitives.Count, MaximumPrimitives);
            Span<double> extremaBuffer = stackalloc double[4];
            Span<CadPointD> intersectionBuffer = stackalloc CadPointD[4];
            for (var i = 0; i < count; i++)
            {
                var (p, pBounds, primitiveOwner, chord) = primitives[i]; owner = primitiveOwner;
                if ((settings.Modes & CadObjectSnapModes.Nearest) != 0)
                    Add(p.NearestPoint(pointer), CadObjectSnapModes.Nearest, 5);
                if (!p.IsLine && (settings.Modes & CadObjectSnapModes.Quadrant) != 0)
                {
                    var extremaCount = p.GetExtremaParameters(extremaBuffer);
                    for (var k = 0; k < extremaCount; k++)
                        Add(p.At(extremaBuffer[k]), CadObjectSnapModes.Quadrant, 3);
                    // A full ellipse may have an extremum at its parameter seam.
                    var tangent0 = p.TangentAt(0d);
                    if (Math.Min(Math.Abs(tangent0.X), Math.Abs(tangent0.Y)) <= 1e-10 * tangent0.Length)
                        Add(p.At(0d), CadObjectSnapModes.Quadrant, 3);
                    var tangent1 = p.TangentAt(1d);
                    if (Math.Min(Math.Abs(tangent1.X), Math.Abs(tangent1.Y)) <= 1e-10 * tangent1.Length)
                        Add(p.At(1d), CadObjectSnapModes.Quadrant, 3);
                }
                if ((settings.Modes & CadObjectSnapModes.Intersection) != 0)
                {
                    var pad = CadGeometryTolerance.For(Math.Max(
                        Math.Max(Math.Abs(pBounds.MinX), Math.Abs(pBounds.MaxX)),
                        Math.Max(Math.Abs(pBounds.MinY), Math.Abs(pBounds.MaxY)))) * 16.0;
                    var paddedP = pBounds.Inflate(pad);
                    for (var j = i + 1; j < count; j++)
                    {
                        var (q, qBounds, otherOwner, otherChord) = primitives[j];
                        // Adjacent chords of one spline meet at their shared ends, which are not intersections.
                        if (chord != 0 && otherChord == chord) continue;
                        if (!paddedP.Intersects(qBounds)) continue;
                        var overlapMinX = Math.Max(paddedP.MinX, qBounds.MinX);
                        var overlapMaxX = Math.Min(paddedP.MaxX, qBounds.MaxX);
                        var overlapMinY = Math.Max(paddedP.MinY, qBounds.MinY);
                        var overlapMaxY = Math.Min(paddedP.MaxY, qBounds.MaxY);
                        if (overlapMaxX < bounds.MinX || overlapMinX > bounds.MaxX ||
                            overlapMaxY < bounds.MinY || overlapMinY > bounds.MaxY)
                            continue;
                        try
                        {
                            var found = CadPlanarGeometry.TryIntersections(p, q, intersectionBuffer);
                            for (var k = 0; k < found; k++)
                                Add(intersectionBuffer[k], CadObjectSnapModes.Intersection, 1, otherOwner);
                        }
                        catch (InvalidOperationException)
                        {
                            // Ambiguous conic roots offer no intersection snap; other
                            // exact candidates and free pointer movement remain available.
                        }
                    }
                }
                if (anchor is { } a && chord == 0)
                {
                    if (p.IsLine)
                    {
                        var point = p.At(p.Parameter(a));
                        if (p.Contains(point)) Add(point, CadObjectSnapModes.Perpendicular, 4);
                    }
                    else if (!p.IsEllipse)
                    {
                        var distance = a.DistanceTo(p.Center);
                        if (distance > p.Radius + CadGeometryTolerance.Absolute)
                        {
                            var angle = Math.Atan2(a.Y - p.Center.Y, a.X - p.Center.X); var offset = Math.Acos(p.Radius / distance);
                            var p1 = CadPlanarPrimitive.Point(p.Center, p.Radius, angle - offset);
                            if (p.Contains(p1)) Add(p1, CadObjectSnapModes.Tangent, 4);
                            var p2 = CadPlanarPrimitive.Point(p.Center, p.Radius, angle + offset);
                            if (p.Contains(p2)) Add(p2, CadObjectSnapModes.Tangent, 4);
                        }
                    }
                    // Elliptical perpendicular/tangent snap is intentionally unavailable:
                    // a circular-radius construction is not a valid ellipse solution.
                }
            }
        }
        var sorted = result.Where(c => c.Point.DistanceTo(pointer) <= tolerance)
            .OrderBy(c => c.Priority)
            .ThenBy(c => c.Point.DistanceTo(pointer))
            .ThenBy(c => c.Point.X)
            .ThenBy(c => c.Point.Y)
            .ToList();
        _cycled = Find(result, _cycled, tolerance);
        var retained = _cycled
            ?? (Current is { } old && Find(result, old, 0) is { } kept && (sorted.Count == 0 || kept.Priority <= sorted[0].Priority) ? kept : null);
        if (retained is not null) { sorted.RemoveAll(c => c == retained); sorted.Insert(0, retained); }
        Candidates = sorted; Current = sorted.Count == 0 ? null : sorted[0];
        if (Current is { } snap) return snap.Point;
        var constrained = new CadSnapInteractionService(document, viewport).SnapWorld(pointer);
        if (anchor is not { } origin) return constrained;
        var delta = constrained - origin;
        if (settings.OrthoEnabled) return Math.Abs(delta.X) >= Math.Abs(delta.Y) ? new(constrained.X, origin.Y) : new(origin.X, constrained.Y);
        if (settings.PolarEnabled && delta.Length > 0)
        {
            var step = settings.PolarIncrementDegrees * Math.PI / 180;
            var angle = Math.Round(Math.Atan2(delta.Y, delta.X) / step) * step;
            var direction = new CadVectorD(Math.Cos(angle), Math.Sin(angle));
            var point = origin + direction * delta.Dot(direction);
            if (point.DistanceTo(pointer) <= tolerance) return point;
        }
        return constrained;
    }

    /// <summary>
    /// The candidate in the hysteresis band that continues <paramref name="previous"/>: the same kind at the same point,
    /// or, for a nearest snap that slides with the pointer, the closest nearest candidate within <paramref name="slide"/>.
    /// </summary>
    private static CadSnapCandidate? Find(List<CadSnapCandidate> result, CadSnapCandidate? previous, double slide)
    {
        if (previous is null) return null;
        var exact = result.FirstOrDefault(c => c.Kind == previous.Kind && CadGeometryTolerance.Coincident(c.Point, previous.Point));
        if (exact is not null || previous.Kind != CadObjectSnapModes.Nearest || slide <= 0) return exact;
        return result.Where(c => c.Kind == previous.Kind && c.Point.DistanceTo(previous.Point) <= slide)
            .MinBy(c => c.Point.DistanceTo(previous.Point));
    }
}
