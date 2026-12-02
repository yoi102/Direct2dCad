using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
    public void PrepareOleTiles(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadRenderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ThrowIfDisposed();
        options ??= new CadRenderOptions();
        if (options.ActiveLayoutId is not { } layoutId ||
            !document.TryGetLayout(layoutId, out var layout) ||
            layout is null)
        {
            _oleRenderer.PrepareTiles(document, viewport, transientScene, options);
            return;
        }

        _oleRenderer.PrepareTiles(
            document,
            viewport,
            options.ActiveLayoutViewportId is null ? transientScene : null,
            Direct2DLayoutRenderer.CreatePaperSpaceOptions(layout, options));
        if (_resourceCache.DeviceContext is not { } context)
            return;

        var paperTransform = CreateViewportTransform(viewport);
        foreach (var layoutViewport in layout.Viewports)
        {
            if (!layoutViewport.IsVisible)
                continue;

            var paperRegion = Direct2DLayoutRenderer.ResolvePaperRegion(viewport, layoutViewport, options);
            if (paperRegion.IsEmpty)
                continue;
            var modelViewport = Direct2DLayoutRenderer.CreateModelViewport(viewport, layoutViewport);
            var modelOptions = Direct2DLayoutRenderer.CreateModelViewportOptions(options, layout, layoutViewport, paperRegion);
            var modelToScreen = Direct2DLayoutRenderer.CreateModelToPaperTransform(layoutViewport) * paperTransform;
            var orderedOleEntities = _entityOrderCache.GetOrderedOleEntities(
                document,
                modelOptions.ActiveOwnerBlockId);
            if (orderedOleEntities.Count > 0)
            {
                foreach (var visible in Direct2DEntityVisibility.Enumerate(
                             document,
                             modelViewport,
                             modelOptions,
                             _resourceCache,
                             orderedOleEntities,
                             _entityOrderCache))
                {
                    if (visible.Entity is not CadOleObject ole)
                        continue;
                    _oleRenderer.PrepareEntityTiles(
                        context,
                        ole,
                        viewport,
                        modelToScreen,
                        modelOptions);
                }
            }

            if (options.ActiveLayoutViewportId == layoutViewport.Id && transientScene is not null)
                _oleRenderer.PrepareTransientSceneTiles(
                    context,
                    document,
                    transientScene,
                    viewport,
                    modelToScreen,
                    modelOptions);
        }
    }

    internal bool HasVisiblePreparationPending => _resourceCache.HasVisiblePreparationPending;
    /// <summary>Whether the last frame drew OLE objects without their bitmaps; a preparation step builds them.</summary>
    /// <summary>
    /// The parallel workers drew the frame's base, without sub-pixel aggregation, so regions redrawn on their own
    /// afterwards must not aggregate either.
    /// </summary>
    internal void MarkBaseDrawnInParallel() => _fullFrameAggregated = false;
    internal bool HasDeferredOleTiles => _oleRenderer.HasDeferredTiles;
    internal bool PrepareDeferredOleTiles() => _oleRenderer.PrepareDeferredTiles();
    internal bool IsRenderCachePreparationWaiting { get; private set; }
    internal void UpdateVisiblePreparationPriority(CadDocument document, CadViewport viewport, CadRenderOptions options) =>
        _resourceCache.UpdateVisiblePreparationPriority(document, viewport, options);
    public bool PrepareRenderCaches(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions? options = null,
        bool buildStep = true,
        CadHandleScene? handleScene = null,
        CadTransientScene? transientScene = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ThrowIfDisposed();
        IsRenderCachePreparationWaiting = false;
        if (_resourceCache.DeviceContext is not { } context)
            return false;

        // OLE objects the last frame drew without their bitmaps (inside blocks, which frame preparation does
        // not reach, or at a size it did not prepare) come first, as one step of their own; the refresh after
        // preparation then shows them.
        if (buildStep && _oleRenderer.PrepareDeferredTiles())
            return true;

        options ??= new CadRenderOptions();
        var budgetView = (document, viewport.VisibleWorldBounds, viewport.Zoom,
            options.ActiveOwnerBlockId, options.ActiveLayoutId);
        if (_cachePressureView != budgetView)
        {
            _cachePressureBudget = 0;
            _cachePressureView = budgetView;
        }
        var backgroundGeometryBuildPending =
            _resourceCache.ApplyBackgroundGeometryPreparation(
                document,
                buildStep ? 64 : 4,
                viewport,
                options);
        if (backgroundGeometryBuildPending)
        {
            IsRenderCachePreparationWaiting = _resourceCache.IsBackgroundGeometryPreparationWaiting;
            return true;
        }
        // Do not repeatedly rebuild and evict the same retained caches while the
        // document share is exhausted. Retry after edits or an increased quota.
        if (_cachePressureBudget > 0 && _resourceAllowance.LimitBytes <= _cachePressureBudget)
            return false;

        _lodChangedEntityIds.Clear();
        var lodPending = _resourceCache.PrepareLevelOfDetailGeometries(
            document, options.IsLevelOfDetailEnabled, buildStep, out var lodChanged, _lodChangedEntityIds);
        if (lodChanged)
            InvalidateLevelOfDetailRecordings(document);
        if (lodPending)
        {
            IsRenderCachePreparationWaiting = _resourceCache.IsLevelOfDetailPreparationWaiting;
            return true;
        }

        if (buildStep)
            _resourceCache.BeginGeometryRealizationBuildBatch();
        if (options.ActiveLayoutId is { } layoutId &&
            document.TryGetLayout(layoutId, out var activeLayout) &&
            activeLayout is not null)
        {
            _layoutTileCaches.Retain(activeLayout);
            var layoutBuildPending = PrepareLayoutViewportCaches(
                context,
                document,
                viewport,
                activeLayout,
                handleScene,
                transientScene,
                options,
                buildStep);
            ScheduleBackgroundPreparationAfterCacheBuild(
                document,
                buildStep,
                layoutBuildPending);
            return layoutBuildPending;
        }

        var orderedEntities = _entityOrderCache.GetOrderedEntities(
            document,
            options.ActiveOwnerBlockId);
        var estimatedRenderWork = _entityOrderCache.GetEstimatedRenderWork(
            document,
            options.ActiveOwnerBlockId);
        // Tiles are built while entities are selected: they hold the plain scene, and the regions of
        // selected entities are redrawn per frame (see TryCollectTileExclusions).

        if (!buildStep)
        {
            var transientBuildPending = PrepareTransientCache(
                context,
                document,
                viewport,
                transientScene,
                options,
                buildStep: false);
            var blockDefinitionBuildPending = _blockReferenceRenderer.PrepareCache(
                context,
                document,
                viewport,
                options,
                orderedEntities,
                buildStep: false);
            var commandListBuildPending = _commandListCache.Prepare(
                context,
                document,
                viewport,
                options,
                orderedEntities,
                estimatedRenderWork,
                DrawEntityCore,
                buildStep: false);
            var tileBuildPending = _tileCache.Prepare(
                context,
                document,
                viewport,
                options,
                estimatedRenderWork,
                DrawRetainedScene,
                buildStep: false);
            // The view's pixel-aligned tiles count too, or the host would stop preparing before they are built.
            var alignedBuildPending = !tileBuildPending &&
                _commandListCache.AreVisibleChunksSettled(viewport, options, estimatedRenderWork) &&
                _tileCache.PrepareAligned(context, document, viewport, options, estimatedRenderWork,
                    DrawRetainedScene, buildStep: false);
            return transientBuildPending ||
                   blockDefinitionBuildPending ||
                   commandListBuildPending ||
                   tileBuildPending ||
                   alignedBuildPending;
        }

        if (PrepareTransientCache(
                context,
                document,
                viewport,
                transientScene,
                options,
                buildStep: false))
        {
            PrepareTransientCache(
                context,
                document,
                viewport,
                transientScene,
                options,
                buildStep: true);
            return true;
        }

        if (_blockReferenceRenderer.PrepareCache(
                context,
                document,
                viewport,
                options,
                orderedEntities,
                buildStep: false))
        {
            _blockReferenceRenderer.PrepareCache(
                context,
                document,
                viewport,
                options,
                orderedEntities,
                buildStep: true);
            return true;
        }

        // Tiles come before chunks: a tile whose chunks are not recorded yet is drawn directly, so after
        // a zoom step the view becomes cheap to redraw at once instead of after the whole owner has been
        // re-recorded. The chunks then follow and speed up later tiles and partial redraws.
        if (_tileCache.Prepare(
                context,
                document,
                viewport,
                options,
                estimatedRenderWork,
                DrawRetainedScene,
                buildStep: false))
        {
            _tileCache.Prepare(
                context,
                document,
                viewport,
                options,
                estimatedRenderWork,
                DrawRetainedScene,
                buildStep: true);
            return true;
        }

        // Next, tiles on the view's own pixel grid, as soon as the chunks the view shows are recorded: they replay
        // those, and the rest of the drawing records afterwards instead of keeping the view resampled meanwhile.
        if (_commandListCache.AreVisibleChunksSettled(viewport, options, estimatedRenderWork) &&
            _tileCache.PrepareAligned(context, document, viewport, options, estimatedRenderWork,
                DrawRetainedScene, buildStep: false))
        {
            _tileCache.PrepareAligned(context, document, viewport, options, estimatedRenderWork,
                DrawRetainedScene, buildStep: true);
            return true;
        }

        if (!_commandListCache.Prepare(
                context,
                document,
                viewport,
                options,
                orderedEntities,
                estimatedRenderWork,
                DrawEntityCore,
                buildStep: false))
        {
            // Last, tiles on the view's own pixel grid: they replay the chunks just recorded, and the view is
            // already cheap to redraw from the zoom step's tiles while they are built.
            if (_tileCache.PrepareAligned(context, document, viewport, options, estimatedRenderWork,
                    DrawRetainedScene, buildStep: false))
            {
                _tileCache.PrepareAligned(context, document, viewport, options, estimatedRenderWork,
                    DrawRetainedScene, buildStep: true);
                return true;
            }

            ScheduleBackgroundPreparationAfterCacheBuild(
                document,
                buildStep,
                cacheBuildPending: false);
            return false;
        }

        _commandListCache.Prepare(
            context,
            document,
            viewport,
            options,
            orderedEntities,
            estimatedRenderWork,
            DrawEntityCore,
            buildStep: true);
        return true;
    }

    /// <summary>
    /// Refreshes recordings of entities whose simplified geometry just arrived: their chunks, the tiles
    /// they touch and the block definitions containing them. Editing one long polyline used to clear every
    /// retained cache. Clearing is still cheaper when many arrive at once, as after loading a drawing.
    /// </summary>
    private void InvalidateLevelOfDetailRecordings(CadDocument document)
    {
        if (_lodChangedEntityIds.Count == 0 || _lodChangedEntityIds.Count > MaximumTargetedLevelOfDetailInvalidations)
        {
            _commandListCache.Clear();
            _tileCache.Clear();
            _layoutTileCaches.Clear();
            _blockReferenceRenderer.ClearCache();
            return;
        }

        foreach (var entityId in _lodChangedEntityIds)
        {
            _commandListCache.InvalidateEntity(entityId);
            _tileCache.InvalidateEntity(document, entityId);
            _layoutTileCaches.InvalidateEntity(document, entityId);
        }
        _blockReferenceRenderer.ApplyChanges(
            document,
            CadDocumentChangeSet.ForEntities(_lodChangedEntityIds, CadEntityChangeKind.Appearance));
    }

    private void ScheduleBackgroundPreparationAfterCacheBuild(
        CadDocument document,
        bool buildStep,
        bool cacheBuildPending)
    {
        if (buildStep && !cacheBuildPending)
            _entityOrderCache.ScheduleBackgroundPreparation(document);
    }
}
