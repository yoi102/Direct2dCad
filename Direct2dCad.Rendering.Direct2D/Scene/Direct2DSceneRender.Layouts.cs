using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
    private bool PrepareLayoutViewportCaches(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport paperViewport,
        CadLayout layout,
        CadHandleScene? handleScene,
        CadTransientScene? transientScene,
        CadRenderOptions options,
        bool buildStep)
    {
        var preparedViewportCount = 0;
        if (options.ActiveLayoutViewportId is { } activeViewportId)
        {
            foreach (var layoutViewport in layout.Viewports)
            {
                if (!layoutViewport.IsVisible || layoutViewport.Id != activeViewportId)
                    continue;

                if (PrepareLayoutViewportCache(
                        context,
                        document,
                        paperViewport,
                        layout,
                        layoutViewport,
                        handleScene,
                        transientScene,
                        options,
                        isActiveViewport: true,
                        buildStep: buildStep))
                {
                    return true;
                }

                preparedViewportCount++;
                break;
            }
        }

        foreach (var layoutViewport in layout.Viewports)
        {
            if (preparedViewportCount >= MaximumPreparedLayoutViewports)
                break;
            if (!layoutViewport.IsVisible ||
                options.ActiveLayoutViewportId == layoutViewport.Id)
            {
                continue;
            }

            if (PrepareLayoutViewportCache(
                    context,
                    document,
                    paperViewport,
                    layout,
                    layoutViewport,
                    handleScene: null,
                    transientScene: null,
                    options: options,
                    isActiveViewport: false,
                    buildStep: buildStep))
            {
                return true;
            }

            preparedViewportCount++;
        }

        return false;
    }

    private bool PrepareLayoutViewportCache(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport paperViewport,
        CadLayout layout,
        CadLayoutViewport layoutViewport,
        CadHandleScene? handleScene,
        CadTransientScene? transientScene,
        CadRenderOptions options,
        bool isActiveViewport,
        bool buildStep)
    {
        var paperRegion = Direct2DLayoutRenderer.ResolvePaperRegion(paperViewport, layoutViewport, options);
        if (paperRegion.IsEmpty)
            return false;
        var modelViewport = Direct2DLayoutRenderer.CreateModelViewport(paperViewport, layoutViewport);
        var modelOptions = Direct2DLayoutRenderer.CreateModelViewportOptions(
            options,
            layout,
            layoutViewport,
            paperRegion,
            drawGripHandles: isActiveViewport && options.DrawGripHandles,
            includeHiddenEntities: isActiveViewport);
        var tiles = Direct2DLayoutTileCaches.CanUse(layoutViewport) ? _layoutTileCaches.Get(layoutViewport.Id) : null;
        var orderedEntities = _entityOrderCache.GetOrderedEntities(
            document,
            modelOptions.ActiveOwnerBlockId);
        var estimatedRenderWork = _entityOrderCache.GetEstimatedRenderWork(
            document,
            modelOptions.ActiveOwnerBlockId);

        if (!buildStep)
        {
            var transientBuildPending = isActiveViewport &&
                                        PrepareTransientCache(
                                            context,
                                            document,
                                            modelViewport,
                                            transientScene,
                                            modelOptions,
                                            buildStep: false);
            var blockDefinitionBuildPending = _blockReferenceRenderer.PrepareCache(
                context,
                document,
                modelViewport,
                modelOptions,
                orderedEntities,
                buildStep: false);
            var commandListBuildPending = _commandListCache.Prepare(
                context,
                document,
                modelViewport,
                modelOptions,
                orderedEntities,
                estimatedRenderWork,
                DrawEntityCore,
                buildStep: false);
            var tileBuildPending = tiles?.Prepare(context, document, modelViewport, modelOptions,
                estimatedRenderWork, DrawRetainedScene, buildStep: false) == true;
            var alignedBuildPending = !tileBuildPending && tiles is not null &&
                _commandListCache.AreVisibleChunksSettled(modelViewport, modelOptions, estimatedRenderWork) &&
                tiles.PrepareAligned(context, document, modelViewport, modelOptions, estimatedRenderWork,
                    DrawRetainedScene, buildStep: false);
            return transientBuildPending ||
                   blockDefinitionBuildPending ||
                   commandListBuildPending ||
                   tileBuildPending ||
                   alignedBuildPending;
        }

        if (isActiveViewport &&
            PrepareTransientCache(
                context,
                document,
                modelViewport,
                transientScene,
                modelOptions,
                buildStep: false))
        {
            PrepareTransientCache(
                context,
                document,
                modelViewport,
                transientScene,
                modelOptions,
                buildStep: true);
            return true;
        }

        if (_blockReferenceRenderer.PrepareCache(
                context,
                document,
                modelViewport,
                modelOptions,
                orderedEntities,
                buildStep: false))
        {
            _blockReferenceRenderer.PrepareCache(
                context,
                document,
                modelViewport,
                modelOptions,
                orderedEntities,
                buildStep: true);
            return true;
        }

        // As in model space: the zoom step's tiles first, then tiles on the view's own pixel grid once the
        // chunks the viewport shows are recorded, then the remaining chunks and the aligned tiles left.
        if (tiles is not null &&
            tiles.Prepare(context, document, modelViewport, modelOptions, estimatedRenderWork, DrawRetainedScene,
                buildStep: false))
        {
            tiles.Prepare(context, document, modelViewport, modelOptions, estimatedRenderWork, DrawRetainedScene,
                buildStep: true);
            return true;
        }

        if (tiles is not null &&
            _commandListCache.AreVisibleChunksSettled(modelViewport, modelOptions, estimatedRenderWork) &&
            tiles.PrepareAligned(context, document, modelViewport, modelOptions, estimatedRenderWork,
                DrawRetainedScene, buildStep: false))
        {
            tiles.PrepareAligned(context, document, modelViewport, modelOptions, estimatedRenderWork,
                DrawRetainedScene, buildStep: true);
            return true;
        }

        if (_commandListCache.Prepare(
                context,
                document,
                modelViewport,
                modelOptions,
                orderedEntities,
                estimatedRenderWork,
                DrawEntityCore,
                buildStep: false))
        {
            _commandListCache.Prepare(
                context,
                document,
                modelViewport,
                modelOptions,
                orderedEntities,
                estimatedRenderWork,
                DrawEntityCore,
                buildStep: true);
            return true;
        }

        if (tiles is not null &&
            tiles.PrepareAligned(context, document, modelViewport, modelOptions, estimatedRenderWork,
                DrawRetainedScene, buildStep: false))
        {
            tiles.PrepareAligned(context, document, modelViewport, modelOptions, estimatedRenderWork,
                DrawRetainedScene, buildStep: true);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Model space inside a layout viewport: from the viewport's own scene tiles when it can use them, as model
    /// space is, and otherwise from chunks, or entity by entity when <paramref name="allowRetained"/> is off.
    /// </summary>
    private void DrawLayoutViewportEntities(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadLayoutViewport layoutViewport,
        bool allowRetained)
    {
        if (Direct2DLayoutTileCaches.CanUse(layoutViewport) &&
            TryCollectTileExclusions(document, options, transientScene, handleScene, out var exclusions) &&
            _layoutTileCaches.Get(layoutViewport.Id).TryDraw(
                context,
                viewport,
                options,
                exclusions,
                out var missingTileBounds,
                out var redrawBounds,
                _tileExclusionStrokeWidth))
        {
            _statistics.RecordRenderCacheHit();
            var replayMissingTiles = allowRetained && missingTileBounds.Count <= 1;
            foreach (var missingBounds in missingTileBounds)
                DrawMissingTile(context, document, viewport, options, missingBounds, transientScene, handleScene,
                    allowRetained: replayMissingTiles);
            foreach (var region in redrawBounds)
                DrawMissingTile(context, document, viewport, options, region, transientScene, handleScene,
                    allowRetained: false);
            return;
        }

        DrawRetainedOrImmediate(context, document, viewport, options, transientScene, handleScene, allowRetained);
    }
}
