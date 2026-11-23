using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tools;

/// <summary>
/// Checks, before a move, rotate, scale, mirror, duplicate or array runs, that every coordinate it would
/// produce is still a finite number. The commands change entities in place and undo by applying the
/// inverse transform, so a coordinate that overflowed to infinity could never be undone. Rejecting the
/// whole operation first leaves the drawing exactly as it was.
/// </summary>
/// <remarks>
/// The point formulas repeat the ones the commands use, so a result is refused exactly when the command
/// would overflow. The entity's bounds corners are checked as well, which keeps the transformed extent
/// (radius, text size, block contents) finite. Results beyond a quarter of the double range are refused,
/// so sums and differences of two coordinates stay finite too; no real drawing reaches that range.
/// </remarks>
internal static class CadTransformFiniteGuard
{
    /// <summary>The largest coordinate magnitude a transform may produce (about 4.5e307).</summary>
    internal const double CoordinateLimit = double.MaxValue / 4;

    internal static void EnsureTranslation(string tool, IEnumerable<CadEntity> entities, CadVectorD delta) =>
        Ensure(tool, entities, point => point + delta, sizeFactor: 1, usesFrameCenter: false);

    internal static void EnsureRotation(string tool, IEnumerable<CadEntity> entities, CadPointD pivot, double angleRadians)
    {
        var cosine = Math.Cos(angleRadians);
        var sine = Math.Sin(angleRadians);
        Ensure(tool, entities, point =>
        {
            var dx = point.X - pivot.X;
            var dy = point.Y - pivot.Y;
            return new CadPointD(pivot.X + dx * cosine - dy * sine, pivot.Y + dx * sine + dy * cosine);
        }, sizeFactor: 1, usesFrameCenter: true);
    }

    internal static void EnsureScale(string tool, IEnumerable<CadEntity> entities, CadPointD pivot, double factor) =>
        Ensure(tool, entities, point => new CadPointD(
            pivot.X + (point.X - pivot.X) * factor,
            pivot.Y + (point.Y - pivot.Y) * factor), factor, usesFrameCenter: false);

    internal static void EnsureMirror(string tool, IEnumerable<CadEntity> entities, CadPointD axisPoint, double axisAngleRadians)
    {
        var cosine = Math.Cos(axisAngleRadians);
        var sine = Math.Sin(axisAngleRadians);
        Ensure(tool, entities, point =>
        {
            var dx = point.X - axisPoint.X;
            var dy = point.Y - axisPoint.Y;
            var along = dx * cosine + dy * sine;
            var normal = -dx * sine + dy * cosine;
            return new CadPointD(axisPoint.X + along * cosine + normal * sine, axisPoint.Y + along * sine - normal * cosine);
        }, sizeFactor: 1, usesFrameCenter: true);
    }

    private static void Ensure(
        string tool,
        IEnumerable<CadEntity> entities,
        Func<CadPointD, CadPointD> transform,
        double sizeFactor,
        bool usesFrameCenter)
    {
        foreach (var entity in entities)
        {
            if (!ResultIsFinite(entity, transform, sizeFactor, usesFrameCenter))
            {
                throw new ArgumentException(
                    $"{tool} would move entity {entity.Id.Value} beyond the finite coordinate range (about ±4.5e307) or so far out that its size rounds away, " +
                    "so nothing was changed. Use a smaller offset, angle or factor, or a pivot nearer the drawing.");
            }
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
        if (!Sizes(entity).All(size => double.IsFinite(size * sizeFactor)))
            return false;

        // Rotating or mirroring a framed entity moves its frame centre and rebuilds the frame around it.
        if (usesFrameCenter && FrameBounds(entity) is { } frame)
        {
            var center = transform(frame.Center);
            var halfWidth = frame.Width * 0.5;
            var halfHeight = frame.Height * 0.5;
            if (!Finite(center) ||
                !Finite(new(center.X - halfWidth, center.Y - halfHeight)) || !Finite(new(center.X + halfWidth, center.Y + halfHeight)))
                return false;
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

    /// <summary>Lengths that a uniform scale multiplies.</summary>
    private static IEnumerable<double> Sizes(CadEntity entity) => entity switch
    {
        CadCircle circle => [circle.Radius],
        CadArc arc => [arc.Radius],
        CadEllipse ellipse => [ellipse.RadiusX, ellipse.RadiusY],
        CadEllipseArc ellipseArc => [ellipseArc.RadiusX, ellipseArc.RadiusY],
        CadRectangle rectangle => [rectangle.CornerRadiusX, rectangle.CornerRadiusY],
        CadText text => [text.Height],
        CadShapeText shapeText => [shapeText.Height],
        CadBlockReference block => [block.ScaleX, block.ScaleY],
        _ => []
    };
}
