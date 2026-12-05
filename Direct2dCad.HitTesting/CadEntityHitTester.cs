using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting;

/// <summary>
/// Hit testing for CAD geometry.
/// It is not on CadEntity because not every entity has an edge or a fill,
/// and hit testing a CadBlockReference needs the CadDocument.
/// </summary>
public static class CadEntityHitTester
{
    private const double Epsilon = 1e-12;
    private const int MaximumExpandedBlockInstances = 1_000_000;

    /// <summary>
    /// Hits the edge.
    /// tolerance is in world units.
    /// </summary>
    public static bool HitTestEdge(
        CadDocument document,
        CadEntity entity,
        CadPointD point,
        double tolerance,
        out CadHitTestResult result)
    {
        return HitTestEdge(
            document,
            entity,
            point,
            tolerance,
            CadHitTestOptions.Default,
            out result);
    }

    public static bool HitTestEdge(
        CadDocument document,
        CadEntity entity,
        CadPointD point,
        double tolerance,
        CadHitTestOptions options,
        out CadHitTestResult result)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(options);
        GuardTolerance(tolerance);

        var remainingBlockExpansions = MaximumExpandedBlockInstances;
        return HitTestEdgeCore(
            document,
            entity,
            point,
            tolerance,
            options,
            CadMatrixD.Identity,
            inheritedLayerId: null,
            null,
            null,
            ref remainingBlockExpansions,
            out result);
    }

    /// <summary>
    /// Hits the filled area.
    /// Only closed entities with a FillStyleId can hit their fill.
    /// </summary>
    public static bool HitTestFill(
        CadDocument document,
        CadEntity entity,
        CadPointD point,
        out CadHitTestResult result)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(entity);

        var remainingBlockExpansions = MaximumExpandedBlockInstances;
        return HitTestFillCore(
            document,
            entity,
            point,
            null,
            ref remainingBlockExpansions,
            out result);
    }

    private static bool HitTestEdgeCore(
        CadDocument document,
        CadEntity entity,
        CadPointD point,
        double tolerance,
        CadHitTestOptions options,
        CadMatrixD transform,
        LayerId? inheritedLayerId,
        HashSet<BlockId>? visitedBlocks,
        List<CadEdgePrimitive>? primitives,
        ref int remainingBlockExpansions,
        out CadHitTestResult result)
    {
        result = default;

        if (entity.IsErased)
            return false;

        if (entity is CadBlockReference blockReference)
        {
            return HitBlockReferenceEdge(
                document,
                blockReference,
                point,
                tolerance,
                options,
                transform,
                inheritedLayerId,
                visitedBlocks ?? [],
                primitives ?? [],
                ref remainingBlockExpansions,
                out result);
        }

        // The pick tolerance and the stroke padding are both world lengths (the padding is a screen-sized
        // stroke), so the edge is measured in world space: a block child is transformed out, never the
        // tolerance in, which keeps the pick distance on screen the same at any insertion scale.
        var edgeTolerance = tolerance + CadHitTestStyleResolver.ResolveStrokeHitPadding(
            document,
            entity,
            options,
            inheritedLayerId);
        var bounds = entity.Bounds;
        if (!bounds.IsEmpty &&
            CadEdgeGeometry.DistanceToRect(point, transform.IsIdentity ? bounds : bounds.Transform(transform)) > edgeTolerance)
        {
            return false;
        }

        primitives ??= [];
        primitives.Clear();
        CadEdgeGeometry.Collect(entity, transform, primitives);
        if (primitives.Count == 0)
            return false;

        var distance = CadEdgeGeometry.Distance(primitives, point, edgeTolerance);
        if (distance > edgeTolerance)
            return false;

        result = new CadHitTestResult(
            CadHitTestKind.Edge,
            [entity.Id],
            point,
            distance);
        return true;
    }

    private static bool HitTestFillCore(
        CadDocument document,
        CadEntity entity,
        CadPointD point,
        HashSet<BlockId>? visitedBlocks,
        ref int remainingBlockExpansions,
        out CadHitTestResult result)
    {
        result = default;

        if (entity.IsErased)
            return false;

        switch (entity)
        {
            case CadCircle circle:
                return HitCircleFill(circle, point, out result);

            case CadEllipse ellipse:
                return HitEllipseFill(ellipse, point, out result);

            case CadRectangle rectangle:
                return HitRectangleFill(rectangle, point, out result);

            case CadPolyline polyline:
                return HitPolylineFill(polyline, point, out result);

            case CadSpline spline:
                return HitSplineFill(spline, point, out result);

            case CadRegion region:
                if (region.FillStyleId is null || !region.Contains(point)) return false;
                result = new CadHitTestResult(CadHitTestKind.Fill, [region.Id], point, 0);
                return true;
            case CadCompositePath path:
                return HitCompositePathFill(path, point, out result);

            case CadText text:
                return HitTextFill(text, point, out result);

            case CadShapeText shapeText:
                return HitShapeTextFill(shapeText, point, out result);

            case CadImage image:
                return HitImageFill(image, point, out result);

            case CadOleObject oleObject:
                return HitOleObjectFill(oleObject, point, out result);

            case CadBlockReference blockReference:
                return HitBlockReferenceFill(
                    document,
                    blockReference,
                    point,
                    visitedBlocks ?? [],
                    ref remainingBlockExpansions,
                    out result);

            default:
                return false;
        }
    }

    private static bool HitCircleFill(
        CadCircle circle,
        CadPointD point,
        out CadHitTestResult result)
    {
        if (circle.FillStyleId is null)
        {
            result = default;
            return false;
        }

        var distanceSquared = circle.Center.DistanceSquaredTo(point);
        if (distanceSquared > circle.Radius * circle.Radius)
        {
            result = default;
            return false;
        }

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [circle.Id],
            point);

        return true;
    }

    private static bool HitEllipseFill(
        CadEllipse ellipse,
        CadPointD point,
        out CadHitTestResult result)
    {
        if (ellipse.FillStyleId is null)
        {
            result = default;
            return false;
        }

        if (!IsPointInsideEllipse(ellipse.ToLocal(point), ellipse.Center, ellipse.RadiusX, ellipse.RadiusY))
        {
            result = default;
            return false;
        }

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [ellipse.Id],
            point);

        return true;
    }

    private static bool HitRectangleFill(
        CadRectangle rectangle,
        CadPointD point,
        out CadHitTestResult result)
    {
        if (rectangle.FillStyleId is null || !IsPointInsideRectangle(rectangle, point))
        {
            result = default;
            return false;
        }

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [rectangle.Id],
            point);

        return true;
    }

    private static bool HitTextFill(
        CadText text,
        CadPointD point,
        out CadHitTestResult result)
    {
        if (!text.TextBounds.Contains(text.WorldToTextSpace(point)))
        {
            result = default;
            return false;
        }

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [text.Id],
            point);

        return true;
    }

    private static bool HitShapeTextFill(
        CadShapeText shapeText,
        CadPointD point,
        out CadHitTestResult result)
    {
        if (!shapeText.IsInverted || !shapeText.InvertedBackgroundBounds.Contains(point))
        {
            result = default;
            return false;
        }

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [shapeText.Id],
            point);

        return true;
    }

    private static bool HitImageFill(
        CadImage image,
        CadPointD point,
        out CadHitTestResult result)
    {
        if (!image.FrameBounds.Contains(image.WorldToFrame(point)))
        {
            result = default;
            return false;
        }

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [image.Id],
            point);

        return true;
    }

    private static bool HitOleObjectFill(
        CadOleObject oleObject,
        CadPointD point,
        out CadHitTestResult result)
    {
        if (!oleObject.Bounds.Contains(point))
        {
            result = default;
            return false;
        }

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [oleObject.Id],
            point);

        return true;
    }

    private static bool HitPolylineFill(
        CadPolyline polyline,
        CadPointD point,
        out CadHitTestResult result)
    {
        result = default;

        if (!polyline.IsClosed || polyline.FillStyleId is null)
            return false;

        if (!PointInPolygon(point, polyline.Points))
            return false;

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [polyline.Id],
            point);

        return true;
    }

    private static bool HitSplineFill(
        CadSpline spline,
        CadPointD point,
        out CadHitTestResult result)
    {
        result = default;

        if (!spline.IsClosed || spline.FillStyleId is null)
            return false;

        var flattened = spline.Nurbs.Tessellate().Points;
        if (!PointInPolygon(point, flattened))
            return false;

        result = new CadHitTestResult(
            CadHitTestKind.Fill,
            [spline.Id],
            point);

        return true;
    }

    private static bool HitCompositePathFill(
        CadCompositePath path,
        CadPointD point,
        out CadHitTestResult result)
    {
        result = default;
        if (!path.Closed || path.FillStyleId is null ||
            !PointInPolygon(point, path.EnumerateFlattenedPoints(96, 24)))
        {
            return false;
        }

        result = new CadHitTestResult(CadHitTestKind.Fill, [path.Id], point);
        return true;
    }

    private static bool HitBlockReferenceEdge(
        CadDocument document,
        CadBlockReference blockReference,
        CadPointD worldPoint,
        double worldTolerance,
        CadHitTestOptions options,
        CadMatrixD transform,
        LayerId? inheritedLayerId,
        HashSet<BlockId> visitedBlocks,
        List<CadEdgePrimitive> primitives,
        ref int remainingBlockExpansions,
        out CadHitTestResult result)
    {
        result = default;

        if (remainingBlockExpansions <= 0 ||
            !document.TryGetBlock(blockReference.DefinitionBlockId, out var definition) ||
            definition is null ||
            !visitedBlocks.Add(blockReference.DefinitionBlockId))
        {
            return false;
        }

        remainingBlockExpansions--;
        try
        {
            var childTransform = CadBlockTransform.Create(definition, blockReference) * transform;
            var childInheritedLayerId = blockReference.LayerId.Equals(LayerId.Default) && inheritedLayerId is { } outer
                ? outer
                : blockReference.LayerId;
            foreach (var child in document.GetEntitiesInBlockDrawOrderReverse(blockReference.DefinitionBlockId))
            {
                if (!CadEdgeGeometry.IsBlockChildVisible(document, child))
                    continue;

                if (HitTestEdgeCore(
                        document,
                        child,
                        worldPoint,
                        worldTolerance,
                        options,
                        childTransform,
                        childInheritedLayerId,
                        visitedBlocks,
                        primitives,
                        ref remainingBlockExpansions,
                        out var childResult))
                {
                    result = childResult.Prepend(blockReference.Id);
                    return true;
                }
            }

            return false;
        }
        finally
        {
            visitedBlocks.Remove(blockReference.DefinitionBlockId);
        }
    }

    private static bool HitBlockReferenceFill(
        CadDocument document,
        CadBlockReference blockReference,
        CadPointD worldPoint,
        HashSet<BlockId> visitedBlocks,
        ref int remainingBlockExpansions,
        out CadHitTestResult result)
    {
        result = default;

        if (remainingBlockExpansions <= 0 ||
            !visitedBlocks.Add(blockReference.DefinitionBlockId))
            return false;

        remainingBlockExpansions--;
        try
        {
            var localPoint = TransformWorldToBlockLocal(
                document,
                blockReference,
                worldPoint);

            foreach (var child in document.GetEntitiesInBlockDrawOrderReverse(blockReference.DefinitionBlockId))
            {
                if (!CadEdgeGeometry.IsBlockChildVisible(document, child))
                    continue;

                if (HitTestFillCore(
                        document,
                        child,
                        localPoint,
                        visitedBlocks,
                        ref remainingBlockExpansions,
                        out var childResult))
                {
                    result = new CadHitTestResult(
                        childResult.Kind,
                        childResult.Prepend(blockReference.Id).EntityPath,
                        worldPoint,
                        childResult.Distance);
                    return true;
                }
            }

            return false;
        }
        finally
        {
            visitedBlocks.Remove(blockReference.DefinitionBlockId);
        }
    }

    private static CadPointD TransformWorldToBlockLocal(
        CadDocument document,
        CadBlockReference blockReference,
        CadPointD worldPoint)
    {
        var definition = document.GetBlock(blockReference.DefinitionBlockId);

        var dx = worldPoint.X - blockReference.Position.X;
        var dy = worldPoint.Y - blockReference.Position.Y;

        var cos = Math.Cos(-blockReference.RotationRadians);
        var sin = Math.Sin(-blockReference.RotationRadians);

        var rotatedX = dx * cos - dy * sin;
        var rotatedY = dx * sin + dy * cos;

        return new CadPointD(
            rotatedX / blockReference.ScaleX + definition.BasePoint.X,
            rotatedY / blockReference.ScaleY + definition.BasePoint.Y);
    }

    private static bool IsPointInsideEllipse(CadPointD point, CadPointD center, double radiusX, double radiusY)
    {
        var normalizedX = (point.X - center.X) / radiusX;
        var normalizedY = (point.Y - center.Y) / radiusY;
        return normalizedX * normalizedX + normalizedY * normalizedY <= 1.0 + Epsilon;
    }

    private static bool IsPointInsideRectangle(CadRectangle rectangle, CadPointD point)
    {
        point = rectangle.ToLocal(point);
        var bounds = rectangle.FrameBounds;
        if (!bounds.Contains(point))
            return false;

        if (!rectangle.HasRoundedCorners)
            return true;

        var radiusX = ClampCornerRadius(rectangle.CornerRadiusX, bounds.Width);
        var radiusY = ClampCornerRadius(rectangle.CornerRadiusY, bounds.Height);
        if (radiusX <= Epsilon || radiusY <= Epsilon)
            return true;

        if (point.X >= bounds.MinX + radiusX && point.X <= bounds.MaxX - radiusX)
            return true;

        if (point.Y >= bounds.MinY + radiusY && point.Y <= bounds.MaxY - radiusY)
            return true;

        var centerX = point.X < bounds.MinX + radiusX
            ? bounds.MinX + radiusX
            : bounds.MaxX - radiusX;
        var centerY = point.Y < bounds.MinY + radiusY
            ? bounds.MinY + radiusY
            : bounds.MaxY - radiusY;

        return IsPointInsideEllipse(point, new CadPointD(centerX, centerY), radiusX, radiusY);
    }

    private static double ClampCornerRadius(double radius, double size)
    {
        return radius <= 0 || double.IsNaN(radius) || double.IsInfinity(radius)
            ? 0
            : Math.Min(radius, size * 0.5);
    }

    private static bool PointInPolygon(CadPointD point, IReadOnlyList<CadPointD> polygon)
    {
        var inside = false;

        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var pi = polygon[i];
            var pj = polygon[j];

            var intersects =
                ((pi.Y > point.Y) != (pj.Y > point.Y)) &&
                (point.X < (pj.X - pi.X) * (point.Y - pi.Y) / (pj.Y - pi.Y) + pi.X);

            if (intersects)
                inside = !inside;
        }

        return inside;
    }

    private static bool PointInPolygon(CadPointD point, IEnumerable<CadPointD> polygon)
    {
        using var points = polygon.GetEnumerator();
        if (!points.MoveNext())
            return false;

        var first = points.Current;
        var previous = first;
        var pointCount = 1;
        var inside = false;

        while (points.MoveNext())
        {
            var current = points.Current;
            if (RayIntersectsSegment(point, current, previous))
                inside = !inside;
            previous = current;
            pointCount++;
        }

        if (pointCount < 3)
            return false;

        if (RayIntersectsSegment(point, first, previous))
            inside = !inside;
        return inside;
    }

    private static bool RayIntersectsSegment(CadPointD point, CadPointD first, CadPointD second)
    {
        return ((first.Y > point.Y) != (second.Y > point.Y)) &&
               point.X < (second.X - first.X) * (point.Y - first.Y) /
               (second.Y - first.Y) + first.X;
    }

    private static void GuardTolerance(double tolerance)
    {
        if (tolerance < 0 || double.IsNaN(tolerance) || double.IsInfinity(tolerance))
            throw new ArgumentOutOfRangeException(nameof(tolerance));
    }
}
