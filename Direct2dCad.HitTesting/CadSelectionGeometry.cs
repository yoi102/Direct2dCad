using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting;

/// <summary>One-off window and crossing tests; see <see cref="CadSelectionRegion"/>.</summary>
public static class CadSelectionGeometry
{
    /// <summary>True when any visible part of the entity lies inside the region or within its stroke padding of it.</summary>
    public static bool Touches(
        CadDocument document,
        CadEntity entity,
        IReadOnlyList<CadPointD> region,
        CadHitTestOptions options) =>
        new CadSelectionRegion(document, region, options).Touches(entity);

    /// <summary>True when the entity has visible geometry and all of it, including its stroke padding, lies inside the region.</summary>
    public static bool IsContained(
        CadDocument document,
        CadEntity entity,
        IReadOnlyList<CadPointD> region,
        CadHitTestOptions options) =>
        new CadSelectionRegion(document, region, options).IsContained(entity);
}

/// <summary>
/// Window and crossing tests of an entity's drawn geometry against a selection polygon (a box is its four
/// corners). Curves are tested along their edge, so a crossing area inside a closed curve does not select
/// it; text, images and OLE objects are tested as their oriented filled box. Block references are tested
/// through their visible children with the full block transform, the same way picking resolves them.
/// One instance serves a whole selection pass and remembers a summary of each block definition, so a
/// reference whose content box is clearly inside or outside is decided without visiting its children.
/// </summary>
public sealed class CadSelectionRegion
{
    private const int CubicNodeBudget = 8192;
    private const int CubicMaxDepth = 40;
    private const int MaxBlockDepth = 32;

    private enum Containment
    {
        Empty,
        Inside,
        Outside
    }

    /// <summary>Visible content of a definition in its own coordinates: bounds, widest stroke padding, whether any layer-0 stroke inherits its reference layer, and whether anything is drawn.</summary>
    private readonly record struct DefinitionSummary(CadRectD Bounds, double Padding, bool HasLayerZeroStroke, bool HasGeometry);

    private readonly CadDocument _document;
    private readonly CadPointD[] _region;
    private readonly CadRectD _regionBounds;
    private readonly bool _isAxisAlignedBox;
    private readonly CadHitTestOptions _options;
    private readonly double _flatness;
    private readonly HashSet<BlockId> _visited = [];
    private readonly List<CadEdgePrimitive> _primitives = [];
    private const int MaximumExpandedBlockInstances = 1_000_000;
    private readonly Dictionary<BlockId, DefinitionSummary> _definitions = [];
    private int _remainingBlockExpansions = MaximumExpandedBlockInstances;

    public CadSelectionRegion(CadDocument document, IReadOnlyList<CadPointD> region, CadHitTestOptions options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(options);
        if (region.Count < 3)
            throw new ArgumentException("A selection region needs at least three points.", nameof(region));

        _document = document;
        _region = region.ToArray();
        _regionBounds = _region.Aggregate(CadRectD.Empty, static (bounds, point) => bounds.ExpandToInclude(point));
        _isAxisAlignedBox = IsAxisAlignedRectangle(_region, _regionBounds);
        _options = options;
        // A tenth of a pixel: curve flattening never moves a decision by a visible amount.
        _flatness = 0.1 / Math.Max(options.ViewportZoom, double.Epsilon);
    }

    /// <summary>True when any visible part of the entity lies inside the region or within its stroke padding of it.</summary>
    public bool Touches(CadEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        _remainingBlockExpansions = MaximumExpandedBlockInstances;
        return Touches(entity, CadMatrixD.Identity, inheritedLayerId: null, 0);
    }

    /// <summary>True when the entity has visible geometry and all of it, including its stroke padding, lies inside the region.</summary>
    public bool IsContained(CadEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        _remainingBlockExpansions = MaximumExpandedBlockInstances;
        return Contained(entity, CadMatrixD.Identity, inheritedLayerId: null, 0) == Containment.Inside;
    }

    private bool Touches(CadEntity entity, CadMatrixD transform, LayerId? inheritedLayerId, int depth)
    {
        if (entity.IsErased)
            return false;

        if (entity is CadBlockReference reference)
        {
            if (!TryEnterBlock(reference, transform, depth, out var childTransform, out var summary))
                return false;
            try
            {
                if (!summary.HasGeometry)
                    return false;
                var childInheritedLayerId = reference.LayerId.Equals(LayerId.Default) && inheritedLayerId is { } outer
                    ? outer
                    : reference.LayerId;
                var effectivePadding = summary.HasLayerZeroStroke
                    ? Math.Max(summary.Padding, CadHitTestStyleResolver.ResolveLayerStrokeHitPadding(_document, childInheritedLayerId, _options))
                    : summary.Padding;
                var contentBounds = summary.Bounds.Transform(childTransform);
                if (RectRegionDistance(contentBounds) > effectivePadding)
                    return false;

                foreach (var child in _document.GetEntitiesInBlock(reference.DefinitionBlockId))
                {
                    if (CadEdgeGeometry.IsBlockChildVisible(_document, child) &&
                        Touches(child, childTransform, childInheritedLayerId, depth + 1))
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                _visited.Remove(reference.DefinitionBlockId);
            }
        }

        var padding = CadHitTestStyleResolver.ResolveStrokeHitPadding(_document, entity, _options, inheritedLayerId);
        var bounds = WorldBounds(entity, transform);
        if (!bounds.IsEmpty && RectRegionDistance(bounds) > padding)
            return false;

        if (CadEdgeGeometry.TryGetArea(entity, transform, out var area))
            return AreaTouches(area, padding);

        foreach (var primitive in Collect(entity, transform))
        {
            if (PrimitiveTouches(primitive, padding))
                return true;
        }
        return false;
    }

    private Containment Contained(CadEntity entity, CadMatrixD transform, LayerId? inheritedLayerId, int depth)
    {
        if (entity.IsErased)
            return Containment.Empty;

        if (entity is CadBlockReference reference)
        {
            if (!TryEnterBlock(reference, transform, depth, out var childTransform, out var summary))
                return Containment.Empty;
            try
            {
                if (!summary.HasGeometry)
                    return Containment.Empty;
                var childInheritedLayerId = reference.LayerId.Equals(LayerId.Default) && inheritedLayerId is { } outer
                    ? outer
                    : reference.LayerId;
                var effectivePadding = summary.HasLayerZeroStroke
                    ? Math.Max(summary.Padding, CadHitTestStyleResolver.ResolveLayerStrokeHitPadding(_document, childInheritedLayerId, _options))
                    : summary.Padding;
                var contentBounds = summary.Bounds.Transform(childTransform);
                if (RectContained(contentBounds.Inflate(effectivePadding)))
                    return Containment.Inside;
                if (!contentBounds.Intersects(_regionBounds))
                    return Containment.Outside;

                var any = false;
                foreach (var child in _document.GetEntitiesInBlock(reference.DefinitionBlockId))
                {
                    if (!CadEdgeGeometry.IsBlockChildVisible(_document, child))
                        continue;
                    switch (Contained(child, childTransform, childInheritedLayerId, depth + 1))
                    {
                        case Containment.Outside:
                            return Containment.Outside;
                        case Containment.Inside:
                            any = true;
                            break;
                    }
                }
                return any ? Containment.Inside : Containment.Empty;
            }
            finally
            {
                _visited.Remove(reference.DefinitionBlockId);
            }
        }

        var padding = CadHitTestStyleResolver.ResolveStrokeHitPadding(_document, entity, _options, inheritedLayerId);
        if (CadEdgeGeometry.TryGetArea(entity, transform, out var area))
            return AreaContained(area, padding) ? Containment.Inside : Containment.Outside;

        // Bounds can outlive the drawn geometry (a region without contours, a dimension without strokes), and
        // an entity with nothing drawn is neither inside nor outside, as for crossing selection and picking.
        var bounds = WorldBounds(entity, transform);
        if (!bounds.IsEmpty)
        {
            if (RectContained(bounds.Inflate(padding)))
                return HasEdges(entity) ? Containment.Inside : Containment.Empty;
            if (!bounds.Intersects(_regionBounds))
                return HasEdges(entity) ? Containment.Outside : Containment.Empty;
        }

        var primitives = Collect(entity, transform);
        if (primitives.Count == 0)
            return Containment.Empty;

        foreach (var primitive in primitives)
        {
            if (!PrimitiveContained(primitive, padding))
                return Containment.Outside;
        }
        return Containment.Inside;
    }

    private bool TryEnterBlock(
        CadBlockReference reference,
        CadMatrixD transform,
        int depth,
        out CadMatrixD childTransform,
        out DefinitionSummary summary)
    {
        childTransform = default;
        summary = default;
        var definitionId = reference.DefinitionBlockId;
        if (_remainingBlockExpansions <= 0 ||
            depth >= MaxBlockDepth ||
            !_document.TryGetBlock(definitionId, out var definition) ||
            definition is null ||
            !_visited.Add(definitionId))
        {
            return false;
        }

        _remainingBlockExpansions--;

        childTransform = CadBlockTransform.Create(definition, reference) * transform;
        summary = Summarize(definitionId, depth, out _);
        return true;
    }

    /// <summary>
    /// Bounds, widest stroke padding and presence of the definition's visible content. Entity bounds are
    /// conservative (the spatial index relies on them) and padding is a world length, so the summary
    /// bounds a reference's drawn content whatever its transform.
    /// </summary>
    private DefinitionSummary Summarize(BlockId definitionId, int depth, out bool truncated)
    {
        if (_definitions.TryGetValue(definitionId, out var cached))
        {
            truncated = false;
            return cached;
        }

        truncated = false;
        var bounds = CadRectD.Empty;
        var padding = 0.0;
        var hasLayerZeroStroke = false;
        var hasGeometry = false;
        foreach (var child in _document.GetEntitiesInBlock(definitionId))
        {
            if (!CadEdgeGeometry.IsBlockChildVisible(_document, child))
                continue;

            if (child is CadBlockReference nested)
            {
                if (depth + 1 >= MaxBlockDepth)
                {
                    truncated = true;
                    continue;
                }
                if (!_document.TryGetBlock(nested.DefinitionBlockId, out var nestedDefinition) ||
                    nestedDefinition is null)
                {
                    continue;
                }
                if (!_visited.Add(nested.DefinitionBlockId))
                {
                    truncated = true;
                    continue;
                }

                try
                {
                    var inner = Summarize(nested.DefinitionBlockId, depth + 1, out var nestedTruncated);
                    if (nestedTruncated)
                        truncated = true;
                    if (!inner.HasGeometry)
                        continue;
                    hasGeometry = true;
                    padding = Math.Max(padding, inner.Padding);
                    if (inner.HasLayerZeroStroke)
                    {
                        if (nested.LayerId.Equals(LayerId.Default))
                            hasLayerZeroStroke = true;
                        else
                            padding = Math.Max(padding, CadHitTestStyleResolver.ResolveLayerStrokeHitPadding(_document, nested.LayerId, _options));
                    }
                    bounds = bounds.Union(inner.Bounds.Transform(CadBlockTransform.Create(nestedDefinition, nested)));
                }
                finally
                {
                    _visited.Remove(nested.DefinitionBlockId);
                }
                continue;
            }

            if (!CadEdgeGeometry.TryGetArea(child, CadMatrixD.Identity, out _) && Collect(child, CadMatrixD.Identity).Count == 0)
                continue;
            hasGeometry = true;
            if (CadHitTestStyleResolver.HasInheritedLayerStroke(child))
                hasLayerZeroStroke = true;
            padding = Math.Max(padding, CadHitTestStyleResolver.ResolveStrokeHitPadding(_document, child, _options));
            bounds = bounds.Union(child.Bounds);
        }

        var summary = new DefinitionSummary(bounds, padding, hasLayerZeroStroke, hasGeometry && !bounds.IsEmpty);
        if (!truncated)
            _definitions[definitionId] = summary;
        return summary;
    }

    private List<CadEdgePrimitive> Collect(CadEntity entity, CadMatrixD transform)
    {
        _primitives.Clear();
        CadEdgeGeometry.Collect(entity, transform, _primitives);
        return _primitives;
    }

    /// <summary>
    /// Whether <see cref="Collect"/> yields any edge, without collecting the common kinds that always have one
    /// (the bounds fast path of a window test must stay cheap for long polylines).
    /// </summary>
    private bool HasEdges(CadEntity entity) => entity switch
    {
        CadLine or CadCircle or CadArc or CadEllipse or CadEllipseArc => true,
        CadPolyline polyline => polyline.Points.Count >= 2,
        _ => Collect(entity, CadMatrixD.Identity).Count > 0
    };

    private static CadRectD WorldBounds(CadEntity entity, CadMatrixD transform) =>
        transform.IsIdentity || entity.Bounds.IsEmpty ? entity.Bounds : entity.Bounds.Transform(transform);

    #region Areas

    private bool AreaTouches(CadPointD[] area, double padding)
    {
        for (var i = 0; i < area.Length; i++)
        {
            if (SegmentTouches(area[i], area[(i + 1) % area.Length], padding))
                return true;
        }
        return area.Length > 2 && PointInPolygon(_region[0], area);
    }

    private bool AreaContained(CadPointD[] area, double padding)
    {
        for (var i = 0; i < area.Length; i++)
        {
            if (!SegmentContained(area[i], area[(i + 1) % area.Length], padding))
                return false;
        }
        return area.Length > 0;
    }

    #endregion Areas

    #region Primitives

    private bool PrimitiveTouches(CadEdgePrimitive primitive, double padding)
    {
        switch (primitive.Kind)
        {
            case CadEdgePrimitiveKind.Segment:
                return SegmentTouches(primitive.A, primitive.B, padding);
            case CadEdgePrimitiveKind.Cubic:
                var budget = CubicNodeBudget;
                return CubicTouches(primitive.A, primitive.B, primitive.C, primitive.D, padding, 0, ref budget);
            default:
                if (IsDegenerateConic(primitive))
                    return FlattenedConic(primitive).Any(segment => SegmentTouches(segment.A, segment.B, padding));
                if (PointInRegion(primitive.StartPoint))
                    return true;
                for (var i = 0; i < _region.Length; i++)
                {
                    if (ConicEdgeDistance(primitive, _region[i], _region[(i + 1) % _region.Length]) <= padding)
                        return true;
                }
                return false;
        }
    }

    private bool PrimitiveContained(CadEdgePrimitive primitive, double padding)
    {
        switch (primitive.Kind)
        {
            case CadEdgePrimitiveKind.Segment:
                return SegmentContained(primitive.A, primitive.B, padding);
            case CadEdgePrimitiveKind.Cubic:
                var budget = CubicNodeBudget;
                return CubicContained(primitive.A, primitive.B, primitive.C, primitive.D, padding, 0, ref budget);
            default:
                if (IsDegenerateConic(primitive))
                    return FlattenedConic(primitive).All(segment => SegmentContained(segment.A, segment.B, padding));
                return ConicContained(primitive, padding);
        }
    }

    private bool SegmentTouches(CadPointD a, CadPointD b, double padding)
    {
        if (PointInRegion(a))
            return true;
        for (var i = 0; i < _region.Length; i++)
        {
            if (SegmentSegmentDistance(a, b, _region[i], _region[(i + 1) % _region.Length]) <= padding)
                return true;
        }
        return false;
    }

    private bool SegmentContained(CadPointD a, CadPointD b, double padding)
    {
        if (!PointInRegion(a) || !PointInRegion(b))
            return false;

        if (padding > 0)
        {
            for (var i = 0; i < _region.Length; i++)
            {
                if (SegmentSegmentDistance(a, b, _region[i], _region[(i + 1) % _region.Length]) < padding)
                    return false;
            }
            return true;
        }

        // Split the segment where it meets the boundary; every piece between must stay inside.
        var parameters = new List<double>(4) { 0, 1 };
        var direction = b - a;
        for (var i = 0; i < _region.Length; i++)
        {
            var c = _region[i];
            var d = _region[(i + 1) % _region.Length];
            if (!SegmentsIntersect(a, b, c, d))
                continue;
            var edge = d - c;
            var denominator = direction.Cross(edge);
            if (Math.Abs(denominator) > 0)
            {
                parameters.Add(Math.Clamp((c - a).Cross(edge) / denominator, 0, 1));
            }
            else if (direction.LengthSquared > 0)
            {
                parameters.Add(Math.Clamp((c - a).Dot(direction) / direction.LengthSquared, 0, 1));
                parameters.Add(Math.Clamp((d - a).Dot(direction) / direction.LengthSquared, 0, 1));
            }
        }

        return PiecesInside(parameters, t => a + direction * t);
    }

    private bool ConicContained(CadEdgePrimitive conic, double padding)
    {
        if (!PointInRegion(conic.StartPoint))
            return false;

        if (padding > 0)
        {
            for (var i = 0; i < _region.Length; i++)
            {
                if (ConicEdgeDistance(conic, _region[i], _region[(i + 1) % _region.Length]) < padding)
                    return false;
            }
            return true;
        }

        var sweep = Math.Abs(conic.Sweep);
        var sign = conic.Sweep < 0 ? -1.0 : 1.0;
        var parameters = new List<double>(8) { 0, sweep };
        Span<double> lambdas = stackalloc double[2];
        Span<double> angles = stackalloc double[2];
        for (var i = 0; i < _region.Length; i++)
        {
            var count = IntersectConicSegment(conic, _region[i], _region[(i + 1) % _region.Length], lambdas, angles);
            for (var k = 0; k < count; k++)
            {
                var offset = NormalizePositive((angles[k] - conic.Start) * sign);
                parameters.Add(Math.Min(offset, sweep));
            }
        }

        return PiecesInside(parameters, offset => conic.ConicPoint(conic.Start + sign * offset));
    }

    private bool PiecesInside(List<double> parameters, Func<double, CadPointD> evaluate)
    {
        parameters.Sort();
        for (var i = 1; i < parameters.Count; i++)
        {
            if (parameters[i] - parameters[i - 1] <= 1e-12)
                continue;
            if (!PointInRegion(evaluate((parameters[i - 1] + parameters[i]) * 0.5)))
                return false;
        }
        return PointInRegion(evaluate(parameters[^1]));
    }

    private bool CubicTouches(CadPointD a, CadPointD b, CadPointD c, CadPointD d, double padding, int depth, ref int budget)
    {
        var box = ControlBounds(a, b, c, d);
        if (RectRegionDistance(box) > padding)
            return false;
        if (PointInRegion(a) || RectContained(box))
            return true;

        var flatness = Flatness(a, b, c, d);
        if (--budget <= 0 || depth >= CubicMaxDepth || flatness <= _flatness)
            return SegmentTouches(a, d, padding + flatness);

        CadEdgeGeometry.Split(a, b, c, d, out var l1, out var l2, out var mid, out var r1, out var r2);
        return CubicTouches(a, l1, l2, mid, padding, depth + 1, ref budget) ||
               CubicTouches(mid, r1, r2, d, padding, depth + 1, ref budget);
    }

    private bool CubicContained(CadPointD a, CadPointD b, CadPointD c, CadPointD d, double padding, int depth, ref int budget)
    {
        var box = ControlBounds(a, b, c, d);
        if (RectContained(box.Inflate(padding)))
            return true;
        if (RectRegionDistance(box) > 0)
            return false;

        var flatness = Flatness(a, b, c, d);
        if (--budget <= 0 || depth >= CubicMaxDepth || flatness <= _flatness)
            return SegmentContained(a, d, padding + flatness);

        CadEdgeGeometry.Split(a, b, c, d, out var l1, out var l2, out var mid, out var r1, out var r2);
        return CubicContained(a, l1, l2, mid, padding, depth + 1, ref budget) &&
               CubicContained(mid, r1, r2, d, padding, depth + 1, ref budget);
    }

    private static CadRectD ControlBounds(CadPointD a, CadPointD b, CadPointD c, CadPointD d) =>
        CadRectD.Empty.ExpandToInclude(a).ExpandToInclude(b).ExpandToInclude(c).ExpandToInclude(d);

    private static double Flatness(CadPointD a, CadPointD b, CadPointD c, CadPointD d) =>
        Math.Max(CadEdgeGeometry.DistanceToSegment(b, a, d), CadEdgeGeometry.DistanceToSegment(c, a, d));

    private static bool IsDegenerateConic(CadEdgePrimitive conic)
    {
        var size = Math.Max(conic.U.Length, conic.V.Length);
        return !(size > 0) || Math.Abs(conic.U.Cross(conic.V)) <= size * size * 1e-12;
    }

    private static IEnumerable<CadEdgePrimitive> FlattenedConic(CadEdgePrimitive conic)
    {
        const int count = 64;
        var previous = conic.ConicPoint(conic.Start);
        for (var i = 1; i <= count; i++)
        {
            var current = conic.ConicPoint(conic.Start + conic.Sweep * i / count);
            yield return CadEdgePrimitive.Segment(previous, current);
            previous = current;
        }
    }

    /// <summary>Exact distance between a conic arc and a segment (zero when they meet).</summary>
    private static double ConicEdgeDistance(CadEdgePrimitive conic, CadPointD c, CadPointD d)
    {
        Span<double> lambdas = stackalloc double[2];
        Span<double> angles = stackalloc double[2];
        if (IntersectConicSegment(conic, c, d, lambdas, angles) > 0)
            return 0;

        var best = Math.Min(CadEdgeGeometry.DistanceToConic(c, conic), CadEdgeGeometry.DistanceToConic(d, conic));
        if (!conic.IsFullConic)
        {
            best = Math.Min(best, CadEdgeGeometry.DistanceToSegment(conic.StartPoint, c, d));
            best = Math.Min(best, CadEdgeGeometry.DistanceToSegment(conic.EndPoint, c, d));
        }

        // Interior closest pairs: where the conic's tangent is parallel to the segment.
        var direction = d - c;
        var tangentAngle = Math.Atan2(conic.V.Cross(direction), conic.U.Cross(direction));
        foreach (var t in new[] { tangentAngle, tangentAngle + Math.PI })
        {
            if (CadEdgeGeometry.ContainsAngle(conic.Start, conic.Sweep, t))
                best = Math.Min(best, CadEdgeGeometry.DistanceToSegment(conic.ConicPoint(t), c, d));
        }
        return best;
    }

    /// <summary>
    /// Intersections of a conic arc with a segment, solved in the conic's own frame where it is the unit
    /// circle; returns the count and fills the segment and conic parameters.
    /// </summary>
    private static int IntersectConicSegment(CadEdgePrimitive conic, CadPointD c, CadPointD d, Span<double> lambdas, Span<double> angles)
    {
        var determinant = conic.U.Cross(conic.V);
        if (determinant == 0)
            return 0;

        CadVectorD ToUnit(CadPointD point)
        {
            var offset = point - conic.A;
            return new CadVectorD(offset.Cross(conic.V) / determinant, conic.U.Cross(offset) / determinant);
        }

        var s0 = ToUnit(c);
        var direction = ToUnit(d) - s0;
        var a = direction.LengthSquared;
        var b = s0.Dot(direction);
        var constant = s0.LengthSquared - 1;
        var count = 0;
        if (a <= 0)
        {
            if (Math.Abs(constant) <= 1e-12)
                TryAdd(0, ref count, lambdas, angles);
            return count;
        }

        var discriminant = b * b - a * constant;
        if (discriminant < 0)
            return 0;
        var root = Math.Sqrt(discriminant);
        TryAdd((-b - root) / a, ref count, lambdas, angles);
        if (root > 0)
            TryAdd((-b + root) / a, ref count, lambdas, angles);
        return count;

        void TryAdd(double lambda, ref int found, Span<double> lambdaOut, Span<double> angleOut)
        {
            const double epsilon = 1e-12;
            if (lambda < -epsilon || lambda > 1 + epsilon)
                return;
            lambda = Math.Clamp(lambda, 0, 1);
            var unit = s0 + direction * lambda;
            var angle = Math.Atan2(unit.Y, unit.X);
            if (!CadEdgeGeometry.ContainsAngle(conic.Start, conic.Sweep, angle))
                return;
            lambdaOut[found] = lambda;
            angleOut[found] = angle;
            found++;
        }
    }

    #endregion Primitives

    #region Region predicates

    private bool RectContained(CadRectD rect)
    {
        if (rect.IsEmpty)
            return false;
        if (!_regionBounds.Contains(rect))
            return false;
        if (_isAxisAlignedBox)
            return true;
        var corners = CadEdgeGeometry.Corners(rect);
        for (var i = 0; i < corners.Length; i++)
        {
            if (!SegmentContained(corners[i], corners[(i + 1) % corners.Length], 0))
                return false;
        }
        return true;
    }

    /// <summary>Distance between a rectangle and the region (zero when they overlap).</summary>
    private double RectRegionDistance(CadRectD rect)
    {
        if (rect.IsEmpty)
            return double.PositiveInfinity;
        if (_isAxisAlignedBox)
        {
            var dx = Math.Max(0, Math.Max(rect.MinX - _regionBounds.MaxX, _regionBounds.MinX - rect.MaxX));
            var dy = Math.Max(0, Math.Max(rect.MinY - _regionBounds.MaxY, _regionBounds.MinY - rect.MaxY));
            return Math.Sqrt(dx * dx + dy * dy);
        }

        var corners = CadEdgeGeometry.Corners(rect);
        if (rect.Contains(_region[0]) || PointInRegion(corners[0]))
            return 0;

        var best = double.PositiveInfinity;
        for (var i = 0; i < corners.Length; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Length];
            for (var j = 0; j < _region.Length; j++)
            {
                best = Math.Min(best, SegmentSegmentDistance(a, b, _region[j], _region[(j + 1) % _region.Length]));
                if (best == 0)
                    return 0;
            }
        }
        return best;
    }

    private bool PointInRegion(CadPointD point) =>
        _isAxisAlignedBox ? _regionBounds.Contains(point) : _regionBounds.Contains(point) && PointInPolygon(point, _region);

    private static bool IsAxisAlignedRectangle(CadPointD[] region, CadRectD bounds)
    {
        if (region.Length != 4 || bounds.IsEmpty)
            return false;
        var cornerMask = 0;
        for (var i = 0; i < 4; i++)
        {
            var p = region[i];
            var next = region[(i + 1) & 3];
            var onLeft = p.X == bounds.MinX;
            var onRight = p.X == bounds.MaxX;
            var onBottom = p.Y == bounds.MinY;
            var onTop = p.Y == bounds.MaxY;
            if ((!onLeft && !onRight) || (!onBottom && !onTop))
                return false;
            if (p.X != next.X && p.Y != next.Y)
                return false;
            cornerMask |= 1 << ((onRight ? 1 : 0) | (onTop ? 2 : 0));
        }
        return cornerMask == 0b1111;
    }

    #endregion Region predicates

    private static double SegmentSegmentDistance(CadPointD a, CadPointD b, CadPointD c, CadPointD d)
    {
        if (SegmentsIntersect(a, b, c, d))
            return 0;
        return Math.Min(
            Math.Min(CadEdgeGeometry.DistanceToSegment(a, c, d), CadEdgeGeometry.DistanceToSegment(b, c, d)),
            Math.Min(CadEdgeGeometry.DistanceToSegment(c, a, b), CadEdgeGeometry.DistanceToSegment(d, a, b)));
    }

    private static bool PointInPolygon(CadPointD point, IReadOnlyList<CadPointD> polygon)
    {
        var inside = false;
        for (int current = 0, previous = polygon.Count - 1; current < polygon.Count; previous = current++)
        {
            var a = polygon[current];
            var b = polygon[previous];
            if (PointOnSegment(a, point, b))
                return true;
            if ((a.Y > point.Y) != (b.Y > point.Y) &&
                point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X)
            {
                inside = !inside;
            }
        }
        return inside;
    }

    private static bool SegmentsIntersect(CadPointD a, CadPointD b, CadPointD c, CadPointD d)
    {
        var o1 = Orientation(a, b, c);
        var o2 = Orientation(a, b, d);
        var o3 = Orientation(c, d, a);
        var o4 = Orientation(c, d, b);
        if (o1 == 0 && PointOnSegment(a, c, b)) return true;
        if (o2 == 0 && PointOnSegment(a, d, b)) return true;
        if (o3 == 0 && PointOnSegment(c, a, d)) return true;
        if (o4 == 0 && PointOnSegment(c, b, d)) return true;
        return o1 != o2 && o3 != o4;
    }

    private static int Orientation(CadPointD a, CadPointD b, CadPointD c)
    {
        var value = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        var scale = Math.Max(Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y), Math.Abs(c.X - a.X) + Math.Abs(c.Y - a.Y));
        return Math.Abs(value) <= 1e-12 * scale * scale ? 0 : value > 0 ? 1 : -1;
    }

    private static bool PointOnSegment(CadPointD a, CadPointD point, CadPointD b)
    {
        var epsilon = 1e-12 * Math.Max(1, Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)));
        return Orientation(a, b, point) == 0 &&
               point.X >= Math.Min(a.X, b.X) - epsilon &&
               point.X <= Math.Max(a.X, b.X) + epsilon &&
               point.Y >= Math.Min(a.Y, b.Y) - epsilon &&
               point.Y <= Math.Max(a.Y, b.Y) + epsilon;
    }

    private static double NormalizePositive(double radians)
    {
        var result = radians % (Math.PI * 2);
        return result < 0 ? result + Math.PI * 2 : result;
    }
}
