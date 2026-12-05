using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
    private void Render(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions? options,
        Direct2DScenePasses passes)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ThrowIfDisposed();

        var deviceContext = _resourceCache.DeviceContext;
        if (deviceContext is null)
            return;

        options ??= new CadRenderOptions();
        _statistics.RecordScenePass();

        var previousTransform = deviceContext.Transform;
        var previousAntialiasMode = deviceContext.AntialiasMode;
        var previousTextAntialiasMode = deviceContext.TextAntialiasMode;
        var previousPrimitiveBlend = deviceContext.PrimitiveBlend;
        using var coordinateFrame = Direct2DCoordinateSystem.PushAbsolute(deviceContext, Direct2DCoordinateSystem.ViewportTransform(viewport));
        deviceContext.AntialiasMode = options.IsAntialiasingEnabled
            ? AntialiasMode.PerPrimitive
            : AntialiasMode.Aliased;
        deviceContext.TextAntialiasMode = options.IsTextAntialiasingEnabled
            ? Vortice.Direct2D1.TextAntialiasMode.Default
            : Vortice.Direct2D1.TextAntialiasMode.Aliased;
        deviceContext.PrimitiveBlend = PrimitiveBlend.SourceOver;

        try
        {
            var activeLayout = options.ActiveLayoutId is { } layoutId &&
                               document.TryGetLayout(layoutId, out var resolvedLayout)
                ? resolvedLayout
                : null;

            if (activeLayout is not null)
            {
                if ((passes & Direct2DScenePasses.Base) != 0)
                {
                    var backgroundStarted = Stopwatch.GetTimestamp();
                    _layoutRenderer.DrawPaper(deviceContext, activeLayout, options.DrawLayoutGuides);
                    _statistics.RecordBackgroundRender(ElapsedMilliseconds(backgroundStarted));
                    _layoutRenderer.DrawLayoutViewportsBase(
                        deviceContext,
                        document,
                        viewport,
                        activeLayout,
                        transientScene,
                        handleScene,
                        options);
                    var entityStarted = Stopwatch.GetTimestamp();
                    try
                    {
                        DrawEntities(
                            deviceContext,
                            document,
                            viewport,
                            Direct2DLayoutRenderer.CreatePaperSpaceOptions(activeLayout, options),
                            options.ActiveLayoutViewportId is null ? transientScene : null,
                            options.ActiveLayoutViewportId is null ? handleScene : null);
                    }
                    finally
                    {
                        _statistics.RecordEntityRender(ElapsedMilliseconds(entityStarted));
                    }
                }

                if ((passes & Direct2DScenePasses.Overlays) != 0 &&
                    options.ActiveLayoutViewportId is not null)
                {
                    _layoutRenderer.DrawLayoutViewportOverlays(
                        deviceContext,
                        document,
                        viewport,
                        activeLayout,
                        transientScene,
                        handleScene,
                        options);
                }
            }
            else if ((passes & Direct2DScenePasses.Base) != 0)
            {
                var backgroundStarted = Stopwatch.GetTimestamp();
                try
                {
                    if (options.DrawGrid)
                    {
                        _backgroundRenderer.DrawGrid(
                            deviceContext,
                            document,
                            viewport,
                            options.DirtyWorldBounds);
                    }

                    if (options.DrawOrigin)
                    {
                        _backgroundRenderer.DrawOrigin(
                            deviceContext,
                            _resourceCache.Factory,
                            document,
                            viewport,
                            options.DirtyWorldBounds);
                    }
                }
                finally
                {
                    _statistics.RecordBackgroundRender(ElapsedMilliseconds(backgroundStarted));
                }

                var entityStarted = Stopwatch.GetTimestamp();
                try
                {
                    DrawEntities(
                        deviceContext,
                        document,
                        viewport,
                        options,
                        transientScene,
                        handleScene);
                }
                finally
                {
                    _statistics.RecordEntityRender(ElapsedMilliseconds(entityStarted));
                }
            }

            if ((passes & Direct2DScenePasses.Overlays) != 0 &&
                (activeLayout is null || options.ActiveLayoutViewportId is null))
            {
                var overlayOptions = activeLayout is not null
                    ? Direct2DLayoutRenderer.CreatePaperSpaceOptions(activeLayout, options)
                    : options;
                var transientStarted = Stopwatch.GetTimestamp();
                try
                {
                    DrawTransients(deviceContext, document, viewport, transientScene, overlayOptions);
                }
                finally
                {
                    _statistics.RecordTransientRender(ElapsedMilliseconds(transientStarted));
                }

                var selectionStarted = Stopwatch.GetTimestamp();
                try
                {
                    _selectionRenderer.Draw(deviceContext, document, viewport, handleScene, overlayOptions);
                }
                finally
                {
                    _statistics.RecordSelectionRender(ElapsedMilliseconds(selectionStarted));
                }
            }
        }
        finally
        {
            deviceContext.PrimitiveBlend = previousPrimitiveBlend;
            deviceContext.TextAntialiasMode = previousTextAntialiasMode;
            deviceContext.AntialiasMode = previousAntialiasMode;
            deviceContext.Transform = previousTransform;
        }
    }

    private void DrawEntities(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene)
    {
        var isFullFrame = options.DirtyWorldBounds is null or { IsEmpty: true };
        if (TryCollectTileExclusions(document, options, transientScene, handleScene, out var exclusions) &&
            _tileCache.TryDraw(
                context,
                viewport,
                options,
                exclusions,
                out var missingTileBounds,
                out var redrawBounds,
                _tileExclusionStrokeWidth))
        {
            // Tiles hold every entity, and so do the regions drawn around them.
            if (isFullFrame)
                _fullFrameAggregated = false;
            _statistics.RecordRenderCacheHit();
            // A replayed chunk rasterizes all of its content once per region it touches, so several
            // missing tiles are drawn directly, each with only the entities inside it.
            var replayMissingTiles = missingTileBounds.Count <= 1;
            foreach (var missingBounds in missingTileBounds)
                DrawMissingTile(context, document, viewport, options, missingBounds, transientScene, handleScene,
                    allowRetained: replayMissingTiles);
            // Small regions around selected or moved entities: draw directly when sparse, or replay
            // intersecting command-list chunks when a strip spans many entities (e.g. a border frame).
            foreach (var region in redrawBounds)
                DrawMissingTile(context, document, viewport, options, region, transientScene, handleScene,
                    allowRetained: ShouldUseRetainedForRedrawRegion(options, handleScene, region));
            return;
        }

        _statistics.RecordRenderCacheMiss();
        // Sub-pixel entities are aggregated in frames drawn directly, and in regions redrawn on their own while
        // the frame around them was: tiles and chunks hold every entity, and a redrawn region must keep the
        // density of its surroundings (it drew every entity, a darker patch until the next full frame).
        _microAggregationAllowed = isFullFrame || _fullFrameAggregated;
        _lastDrawAggregated = false;
        try
        {
            DrawRetainedOrImmediate(
                context,
                document,
                viewport,
                options,
                transientScene,
                handleScene);
        }
        finally
        {
            _microAggregationAllowed = false;
        }
        if (isFullFrame)
            _fullFrameAggregated = _lastDrawAggregated;
    }

    // Chunks are replayed by their own bounds: a selection drawn away from its entity (a translated
    // reference) can land in a region none of its chunk touches, so those regions are drawn directly,
    // where the translated references are merged in by hand.
    private static bool ShouldUseRetainedForRedrawRegion(
        CadRenderOptions options,
        CadHandleScene? handleScene,
        CadRectD region) =>
        handleScene is not { HasTranslatedSelectionReferences: true } &&
        options.EntityBoundsCount is { } countEntities &&
        countEntities(options.ActiveOwnerBlockId, region) > Direct2DCommandListChunkCache.EntitiesPerChunk;
}
