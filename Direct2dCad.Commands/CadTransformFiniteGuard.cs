using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

/// <summary>
/// Thrown when a move, rotate, scale, mirror, duplicate or array would put an entity outside the finite
/// coordinate range or so far out that its size rounds away. Nothing has been changed when it is thrown.
/// </summary>
public sealed class CadTransformRangeException(string operation, EntityId entityId) : ArgumentException(
    $"{operation} would move entity {entityId.Value} beyond the finite coordinate range (about ±4.5e307) or so far out that its size rounds away, " +
    "so nothing was changed. Use a smaller offset, angle or factor, or a pivot nearer the drawing.")
{
    /// <summary>The name of the command or tool that was refused.</summary>
    public string Operation { get; } = operation;

    /// <summary>The first entity whose result is out of range.</summary>
    public EntityId EntityId { get; } = entityId;
}

/// <summary>
/// Checks, before a move, rotate, scale, mirror, duplicate or array runs, that every coordinate it would
/// produce is still a finite number. The commands change entities in place, so a coordinate that
/// overflowed to infinity, or an entity whose size rounded away, could not be drawn, saved or undone
/// faithfully. Rejecting the whole operation first leaves the drawing exactly as it was.
/// </summary>
/// <remarks>
/// The transform commands call this before they change anything, and the Agent tools call it first with
/// their own name so the error names the tool. The point formulas match <see cref="CadEntityTransform"/>,
/// so a result is refused exactly when the command would overflow. The entity's bounds corners are checked
/// as well, which keeps the transformed extent (radius, text size, block contents) finite. Results beyond
/// a quarter of the double range are refused, so sums and differences of two coordinates stay finite too;
/// no real drawing reaches that range.
/// </remarks>
public static class CadTransformFiniteGuard
{
    /// <summary>The largest coordinate magnitude a transform may produce (about 4.5e307).</summary>
    public const double CoordinateLimit = double.MaxValue / 4;

    /// <exception cref="CadTransformRangeException">An entity would leave the finite coordinate range.</exception>
    public static void EnsureTranslation(string operation, IEnumerable<CadEntity> entities, CadVectorD delta) =>
        Ensure(operation, entities, point => point + delta, sizeFactor: 1, usesFrameCenter: false);

    /// <exception cref="CadTransformRangeException">An entity would leave the finite coordinate range.</exception>
    public static void EnsureRotation(string operation, IEnumerable<CadEntity> entities, CadPointD pivot, double angleRadians)
    {
        var cosine = Math.Cos(angleRadians);
        var sine = Math.Sin(angleRadians);
        Ensure(operation, entities, point =>
        {
            var dx = point.X - pivot.X;
            var dy = point.Y - pivot.Y;
            return new CadPointD(pivot.X + dx * cosine - dy * sine, pivot.Y + dx * sine + dy * cosine);
        }, sizeFactor: 1, usesFrameCenter: true);
    }

    /// <exception cref="CadTransformRangeException">An entity would leave the finite coordinate range.</exception>
    public static void EnsureScale(string operation, IEnumerable<CadEntity> entities, CadPointD pivot, double factor) =>
        Ensure(operation, entities, point => new CadPointD(
            pivot.X + (point.X - pivot.X) * factor,
            pivot.Y + (point.Y - pivot.Y) * factor), factor, usesFrameCenter: false);

    /// <exception cref="CadTransformRangeException">An entity would leave the finite coordinate range.</exception>
    public static void EnsureMirror(string operation, IEnumerable<CadEntity> entities, CadPointD axisPoint, double axisAngleRadians)
    {
        var cosine = Math.Cos(axisAngleRadians);
        var sine = Math.Sin(axisAngleRadians);
        Ensure(operation, entities, point =>
        {
            var dx = point.X - axisPoint.X;
            var dy = point.Y - axisPoint.Y;
            var along = dx * cosine + dy * sine;
            var normal = -dx * sine + dy * cosine;
            return new CadPointD(axisPoint.X + along * cosine + normal * sine, axisPoint.Y + along * sine - normal * cosine);
        }, sizeFactor: 1, usesFrameCenter: true);
    }

    private static void Ensure(
        string operation,
        IEnumerable<CadEntity> entities,
        Func<CadPointD, CadPointD> transform,
        double sizeFactor,
        bool usesFrameCenter)
    {
        ArgumentNullException.ThrowIfNull(entities);
        foreach (var entity in entities)
        {
            if (!ResultIsFinite(entity, transform, sizeFactor, usesFrameCenter))
                throw new CadTransformRangeException(operation, entity.Id);
        }
    }

    private static bool ResultIsFinite(
        CadEntity entity,
        Func<CadPointD, CadPointD> transform,
        double sizeFactor,
        bool usesFrameCenter)
    {
        // A coordinate just below double.MaxValue is finite, but the bounds, centres and extents built from
        // two of them (min + max, max - min) overflow, which failed deep in the document with an internal
        // error. Results are kept within a quarter of the range, where such sums stay finite.
        static bool Finite(CadPointD point) => Math.Abs(point.X) <= CoordinateLimit && Math.Abs(point.Y) <= CoordinateLimit;

        var bounds = entity.Bounds;
        if (!bounds.IsEmpty)
        {
            CadPointD[] corners =
            [
                new(bounds.MinX, bounds.MinY), new(bounds.MaxX, bounds.MinY),
                new(bounds.MaxX, bounds.MaxY), new(bounds.MinX, bounds.MaxY)
            ];
            var moved = corners.Select(transform).ToArray();
            if (!moved.All(Finite))
                return false;
            // Far from the origin an entity's size rounds away (a 20 mm rectangle at y = 1e300 has zero
            // height), and the entity then rejects its own geometry with an internal error.
            var width = moved.Max(point => point.X) - moved.Min(point => point.X);
            var height = moved.Max(point => point.Y) - moved.Min(point => point.Y);
            if (bounds.Width > 0 && bounds.Height > 0 ? width <= 0 || height <= 0 : (bounds.Width > 0 || bounds.Height > 0) && width <= 0 && height <= 0)
                return false;
        }
        if (!DefiningPoints(entity).All(point => Finite(transform(point))))
            return false;
        if (!PositiveSizes(entity).All(size =>
            {
                var scaled = Math.Abs(size * sizeFactor);
                return scaled > 0 && scaled <= CoordinateLimit;
            }))
        {
            return false;
        }
        if (entity is CadBlockReference block &&
            (Math.Abs(block.ScaleX * sizeFactor) <= 1e-9 || Math.Abs(block.ScaleY * sizeFactor) <= 1e-9))
        {
            return false;
        }
        if (entity is CadDimension dimension && sizeFactor != 1)
        {
            var scaledAnnotation = dimension.Definition.AnnotationScale * sizeFactor;
            if (!double.IsFinite(scaledAnnotation) || scaledAnnotation <= 0 || scaledAnnotation > 1e6)
                return false;
        }
        if (!NonNegativeSizes(entity).All(size =>
            {
                var scaled = size * sizeFactor;
                return double.IsFinite(scaled) && Math.Abs(scaled) <= CoordinateLimit;
            }))
        {
            return false;
        }

        if (FrameBounds(entity) is { } frame)
        {
            if (usesFrameCenter)
            {
                // Rotating or mirroring a framed entity moves its frame centre and rebuilds the frame around it.
                var center = transform(frame.Center);
                var halfWidth = frame.Width * 0.5;
                var halfHeight = frame.Height * 0.5;
                var min = new CadPointD(center.X - halfWidth, center.Y - halfHeight);
                var max = new CadPointD(center.X + halfWidth, center.Y + halfHeight);
                if (!Finite(center) || !Finite(min) || !Finite(max) || max.X - min.X <= 0 || max.Y - min.Y <= 0)
                    return false;
            }
            else
            {
                // Translating or scaling transforms the unrotated frame directly; rotated frames can extend outside entity.Bounds.
                CadPointD[] frameCorners =
                [
                    new(frame.MinX, frame.MinY), new(frame.MaxX, frame.MinY),
                    new(frame.MaxX, frame.MaxY), new(frame.MinX, frame.MaxY)
                ];
                var movedFrame = frameCorners.Select(transform).ToArray();
                if (!movedFrame.All(Finite))
                    return false;
                var frameWidth = movedFrame.Max(point => point.X) - movedFrame.Min(point => point.X);
                var frameHeight = movedFrame.Max(point => point.Y) - movedFrame.Min(point => point.Y);
                if (frameWidth <= 0 || frameHeight <= 0)
                    return false;
            }
        }
        return true;
    }

    private static CadRectD? FrameBounds(CadEntity entity) => entity switch
    {
        CadRectangle rectangle => rectangle.FrameBounds,
        CadImage image => image.FrameBounds,
        _ => null
    };

    /// <summary>Points the commands transform that can lie outside the entity's bounds.</summary>
    private static IEnumerable<CadPointD> DefiningPoints(CadEntity entity) => entity switch
    {
        CadDimension dimension => dimension.Definition.Anchors.Select(anchor => anchor.Point)
            .Append(dimension.Definition.Placement),
        CadLine line => [line.Start, line.End],
        CadCircle circle => [circle.Center],
        CadArc arc => [arc.Center],
        CadEllipse ellipse => [ellipse.Center],
        CadEllipseArc ellipseArc => [ellipseArc.Center],
        CadPolyline polyline => polyline.Points,
        CadSpline spline => spline.ControlPoints.Concat(spline.FitPoints),
        CadRegion region => region.Contours.SelectMany(contour => contour.Edges)
            .SelectMany(edge => edge.IsLine ? new[] { edge.Start, edge.End } : [edge.Start, edge.End, edge.Center]),
        CadCompositePath path => path.Segments.SelectMany<CadCompositePathSegment, CadPointD>(segment => segment switch
        {
            CadCompositeLineSegment lineSegment => [lineSegment.End],
            CadCompositeArcSegment arcSegment => [arcSegment.Center],
            CadCompositeSplineSegment splineSegment => splineSegment.FitPoints,
            _ => []
        }).Prepend(path.StartPoint),
        CadText text => [text.Position],
        CadShapeText shapeText => [shapeText.Position],
        CadBlockReference block => [block.Position],
        _ => []
    };

    /// <summary>Strictly-positive magnitudes that a uniform scale multiplies (must stay non-zero and in range).</summary>
    private static IEnumerable<double> PositiveSizes(CadEntity entity) => entity switch
    {
        CadCircle circle => [circle.Radius],
        CadArc arc => [arc.Radius],
        CadEllipse ellipse => [ellipse.RadiusX, ellipse.RadiusY],
        CadEllipseArc ellipseArc => [ellipseArc.RadiusX, ellipseArc.RadiusY],
        CadText text => [text.Height],
        CadShapeText shapeText => [shapeText.Height],
        CadBlockReference block => [block.ScaleX, block.ScaleY],
        _ => []
    };

    /// <summary>Non-negative lengths that a uniform scale multiplies (zero is allowed).</summary>
    private static IEnumerable<double> NonNegativeSizes(CadEntity entity) => entity switch
    {
        CadRectangle rectangle => [rectangle.CornerRadiusX, rectangle.CornerRadiusY],
        _ => []
    };
}
