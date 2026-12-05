using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
    private void DrawRetainedOrImmediate(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        CadTransientScene? transientScene = null,
        CadHandleScene? handleScene = null,
        bool allowRetained = true)
    {
        var submissionStarted = Stopwatch.GetTimestamp();
        BuildInlineMovePreviews(transientScene, options.HiddenEntityIds);
        if (_inlineMovePreviews.Count > 0)
        {
            _statistics.RecordRenderCacheMiss();
            try
            {
                var movePacket = _entityOrderCache.GetRenderPacket(
                    document,
                    options.ActiveOwnerBlockId);
                DrawImmediateWithInlineMovePreviews(
                    context,
                    document,
                    viewport,
                    options,
                    movePacket,
                    handleScene);
            }
            finally
            {
                _statistics.RecordCpuEntitySubmission(
                    ElapsedMilliseconds(submissionStarted));
            }
            return;
        }

        // A replayed chunk rasterizes all of its content, so small regions are cheaper drawn directly.
        if (allowRetained &&
            _commandListCache.TryDraw(
                context,
                document,
                viewport,
                options,
                handleScene,
                DrawEntityCore,
                DrawInlineSelectionEntity))
        {
            _statistics.RecordRenderCacheHit();
            return;
        }

        _statistics.RecordRenderCacheMiss();
        submissionStarted = Stopwatch.GetTimestamp();
        try
        {
            var renderPacket = _entityOrderCache.GetRenderPacket(
                document,
                options.ActiveOwnerBlockId);
            if (handleScene is { SelectionReferenceCount: > 0 })
            {
                DrawImmediateWithInlineSelection(
                    context,
                    document,
                    viewport,
                    options,
                    renderPacket,
                    handleScene);
                return;
            }
            var visibleEntities = Direct2DEntityVisibility.Enumerate(
                document,
                viewport,
                options,
                _resourceCache,
                renderPacket,
                _visibleEntityIds,
                _visibleEntityIdSet,
                _visiblePacketIndices,
                _statistics);
            var entitiesToDraw = visibleEntities;
            if (_microAggregationAllowed &&
                Direct2DMicroEntityAggregator.ShouldAggregate(
                    renderPacket,
                    options))
            {
                _lastDrawAggregated = true;
                entitiesToDraw = _microEntityAggregator.Aggregate(
                    visibleEntities,
                    renderPacket,
                    viewport,
                    options,
                    out var microCandidateCount,
                    out var microRepresentativeCount);
                _statistics.RecordMicroEntityAggregation(
                    microCandidateCount,
                    microRepresentativeCount);
            }
            foreach (var visible in entitiesToDraw)
            {
                _statistics.RecordVisibleEntity();
                _statistics.RecordEntitySubmission();
                DrawEntityCore(
                    context,
                    document,
                    visible.Entity,
                    viewport,
                    options,
                    visible.Resources);
            }
        }
        finally
        {
            _statistics.RecordCpuEntitySubmission(
                ElapsedMilliseconds(submissionStarted));
        }
    }

    /// <summary>
    /// Collects the regions tiles cannot serve this frame: selected entities (drawn highlighted in place),
    /// hidden sources of inline move previews and the previews' destinations. Returns false when that set
    /// cannot be expressed as a few regions; the whole view then takes the retained or immediate path.
    /// </summary>
    private bool TryCollectTileExclusions(
        CadDocument document,
        CadRenderOptions options,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        out IReadOnlyList<CadRectD>? exclusions)
    {
        _tileExclusions.Clear();
        _tileExclusionStrokeWidth = 0;
        exclusions = null;
        var selectionCount = handleScene?.SelectionReferenceCount ?? 0;
        if (selectionCount + options.HiddenEntityIds.Count == 0)
            return true;
        if (selectionCount + options.HiddenEntityIds.Count > MaximumTileExclusions)
            return false;

        if (handleScene is not null)
        {
            var allowEdgeDecomposition = selectionCount <= 4;
            foreach (var reference in handleScene.SelectionReferences)
            {
                _tileExclusionStrokeWidth = Math.Max(_tileExclusionStrokeWidth, reference.Style.StrokeWidth);
                AddSelectionTileExclusions(document, reference, allowEdgeDecomposition);
            }
        }

        if (options.HiddenEntityIds.Count > 0)
        {
            foreach (var entityId in options.HiddenEntityIds)
            {
                if (!document.TryGetEntity(entityId, out var entity) || entity is null)
                    continue;
                // Hidden content inside a definition repeats at every reference; leave that to the full path.
                if (!entity.OwnerBlockId.Equals(options.ActiveOwnerBlockId))
                    return false;
                _tileExclusions.Add(entity.Bounds);
            }

            BuildInlineMovePreviews(transientScene, options.HiddenEntityIds);
            foreach (var preview in _inlineMovePreviews.Values)
            {
                if (preview.Item is not CadTransientEntityReference reference ||
                    !document.TryGetEntity(reference.EntityId, out var source) ||
                    source is null)
                    return false;
                _tileExclusionStrokeWidth = Math.Max(_tileExclusionStrokeWidth, reference.Style.StrokeWidth);
                _tileExclusions.Add(TransformBounds(source.Bounds.Translate(reference.Offset), preview.Transform));
            }
        }

        exclusions = _tileExclusions;
        return true;
    }

    // Hollow frames (unfilled rectangles / short border polylines) can span the whole view with an
    // empty interior; excluding only their perimeter strips keeps the screen tiles inside intact.
    private void AddSelectionTileExclusions(
        CadDocument document,
        CadSelectionEntityReference reference,
        bool allowEdgeDecomposition)
    {
        if (allowEdgeDecomposition &&
            document.TryGetEntity(reference.EntityId, out var entity) &&
            entity is not null &&
            TryAddHollowPerimeterExclusions(entity, reference.Offset))
        {
            return;
        }

        _tileExclusions.Add(reference.EntityBounds);
        if (reference.Offset != CadVectorD.Zero)
            _tileExclusions.Add(reference.EntityBounds.Translate(reference.Offset));
    }

    private bool TryAddHollowPerimeterExclusions(CadEntity entity, CadVectorD offset)
    {
        if (entity is CadRectangle { FillStyleId: null } rect &&
            Math.Abs(rect.RotationRadians) <= 1e-12)
        {
            var b = rect.FrameBounds;
            if (b.IsEmpty || !(b.Width > 0) || !(b.Height > 0))
                return false;

            var rx = Math.Max(0, Math.Min(rect.CornerRadiusX, b.Width * 0.5));
            var ry = Math.Max(0, Math.Min(rect.CornerRadiusY, b.Height * 0.5));
            AddEdgeExclusion(new CadRectD(b.MinX, b.MinY, b.MaxX, b.MinY + ry), offset);
            AddEdgeExclusion(new CadRectD(b.MinX, b.MaxY - ry, b.MaxX, b.MaxY), offset);
            AddEdgeExclusion(new CadRectD(b.MinX, b.MinY, b.MinX + rx, b.MaxY), offset);
            AddEdgeExclusion(new CadRectD(b.MaxX - rx, b.MinY, b.MaxX, b.MaxY), offset);
            return true;
        }

        if (entity is CadPolyline { FillStyleId: null } polyline &&
            polyline.Points.Count is >= 2 and <= 8)
        {
            var pts = polyline.Points;
            var segmentCount = polyline.Closed ? pts.Count : pts.Count - 1;
            for (var i = 0; i < segmentCount; i++)
            {
                var p0 = pts[i];
                var p1 = pts[(i + 1) % pts.Count];
                var seg = new CadRectD(
                    Math.Min(p0.X, p1.X),
                    Math.Min(p0.Y, p1.Y),
                    Math.Max(p0.X, p1.X),
                    Math.Max(p0.Y, p1.Y));
                AddEdgeExclusion(seg, offset);
            }
            return true;
        }

        return false;
    }

    private void AddEdgeExclusion(CadRectD edge, CadVectorD offset)
    {
        _tileExclusions.Add(edge);
        if (offset != CadVectorD.Zero)
            _tileExclusions.Add(edge.Translate(offset));
    }

    private static CadRectD TransformBounds(CadRectD bounds, CadMatrixD transform)
    {
        if (bounds.IsEmpty)
            return bounds;
        var result = CadRectD.Empty;
        result = result.ExpandToInclude(transform.TransformPoint(new CadPointD(bounds.MinX, bounds.MinY)));
        result = result.ExpandToInclude(transform.TransformPoint(new CadPointD(bounds.MaxX, bounds.MinY)));
        result = result.ExpandToInclude(transform.TransformPoint(new CadPointD(bounds.MaxX, bounds.MaxY)));
        return result.ExpandToInclude(transform.TransformPoint(new CadPointD(bounds.MinX, bounds.MaxY)));
    }

    private void DrawMissingTile(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        CadRectD tileBounds,
        CadTransientScene? transientScene = null,
        CadHandleScene? handleScene = null,
        bool allowRetained = true)
    {
        var renderBounds = options.DirtyWorldBounds is { } dirtyBounds
            ? dirtyBounds.Intersection(tileBounds)
            : tileBounds;
        if (renderBounds.IsEmpty)
            return;

        // Clip in screen space, computed in doubles like the tile pieces around this region. A world rectangle
        // pushed under the float view transform lands pixels away from them far from the origin, leaving a
        // background seam on one side and a strip drawn twice on the other.
        var first = viewport.WorldToScreen(new CadPointD(renderBounds.MinX, renderBounds.MaxY));
        var second = viewport.WorldToScreen(new CadPointD(renderBounds.MaxX, renderBounds.MinY));
        var previousTransform = context.Transform;
        context.Transform = System.Numerics.Matrix3x2.Identity;
        context.PushAxisAlignedClip(
            new RawRectF(
                (float)Math.Min(first.X, second.X),
                (float)Math.Min(first.Y, second.Y),
                (float)Math.Max(first.X, second.X),
                (float)Math.Max(first.Y, second.Y)),
            AntialiasMode.Aliased);
        context.Transform = previousTransform;
        try
        {
            DrawRetainedOrImmediate(
                context,
                document,
                viewport,
                CreateRegionOptions(options, renderBounds),
                transientScene,
                handleScene,
                allowRetained);
        }
        finally
        {
            context.PopAxisAlignedClip();
        }
    }

    private static CadRenderOptions CreateRegionOptions(
        CadRenderOptions source,
        CadRectD dirtyWorldBounds) => new()
        {
            ActiveOwnerBlockId = source.ActiveOwnerBlockId,
            ActiveLayoutId = source.ActiveLayoutId,
            ActiveLayoutViewportId = source.ActiveLayoutViewportId,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsAntialiasingEnabled = source.IsAntialiasingEnabled,
            IsTextAntialiasingEnabled = source.IsTextAntialiasingEnabled,
            EnableGeometryRealizations = source.EnableGeometryRealizations,
            IsLevelOfDetailEnabled = source.IsLevelOfDetailEnabled,
            AllowApproximateTileScaleFallback = source.AllowApproximateTileScaleFallback,
            TransformScaleMultiplier = source.TransformScaleMultiplier,
            KeepStrokeWidthScreenConstant = source.KeepStrokeWidthScreenConstant,
            MinimumScreenStrokeWidth = source.MinimumScreenStrokeWidth,
            EntityLineWeightWorldScale = source.EntityLineWeightWorldScale,
            BackgroundColorOverride = source.BackgroundColorOverride,
            HiddenEntityIds = source.HiddenEntityIds,
            DirtyWorldBounds = dirtyWorldBounds,
            EntityBoundsQuery = source.EntityBoundsQuery,
            EntityBoundsQueryInto = source.EntityBoundsQueryInto,
            EntityBoundsCount = source.EntityBoundsCount
        };

    /// <summary>
    /// Draws a tile's content: from the chunk command lists when they are recorded for this zoom, and
    /// directly otherwise, so a new zoom step can be tiled before the whole owner has been re-recorded.
    /// </summary>
    private bool DrawRetainedScene(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options)
    {
        DrawRetainedOrImmediate(context, document, viewport, options);
        return true;
    }
}
