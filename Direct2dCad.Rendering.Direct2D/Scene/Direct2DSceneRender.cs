using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Ole;
using Direct2dCad.Rendering.Direct2D.Overlays;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Transient;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed class Direct2DSceneRender : CadRender, ICadGeometryResourceManager, IDisposable
{
    private const int MaximumPreparedLayoutViewports = 4;
    private readonly CadRenderResourceBudget.DocumentLease _resourceDocument;
    private readonly CadRenderResourceBudget.DocumentLease.RendererLease _resourceAllowance;
    private readonly bool _ownsResourceDocument;
    private readonly Direct2DStyleResourceCache _styleResources = new();
    private readonly Direct2DTextFormatResourceCache _textFormatResources = new();
    private readonly Direct2DResourceCache _resourceCache;
    private readonly Direct2DBackgroundRenderer _backgroundRenderer;
    private readonly Direct2DTransientSceneRenderer _transientSceneRenderer;
    private readonly Direct2DSelectionRenderer _selectionRenderer;
    private readonly Direct2DLayoutRenderer _layoutRenderer;
    private readonly Direct2DEntityRenderer _entityRenderer;
    private readonly Direct2DOleRenderer _oleRenderer;
    private readonly Direct2DEntityReferenceRenderer _entityReferenceRenderer;
    private readonly Direct2DBlockReferenceRenderer _blockReferenceRenderer;
    private readonly Direct2DEntityOrderCache _entityOrderCache = new();
    private readonly Direct2DRenderStatisticsCollector _statistics = new();
    private readonly Direct2DLayoutTileCaches _layoutTileCaches;
    private readonly Direct2DMicroEntityAggregator _microEntityAggregator = new();
    private readonly HashSet<EntityId> _suppressedMicroEntities = [];
    private readonly List<Direct2DVisibleEntity> _inlineVisibleEntities = [];
    // Whether the last full frame drew its entities directly with sub-pixel aggregation, which regions redrawn on
    // their own then follow; set only while DrawEntities draws, so tiles, chunks and layouts never aggregate.
    private bool _fullFrameAggregated;
    private bool _microAggregationAllowed;
    private bool _lastDrawAggregated;
    private readonly Direct2DCommandListChunkCache _commandListCache;
    private readonly Direct2DSceneTileCache _tileCache;
    private readonly List<EntityId> _visibleEntityIds = new(256);
    private readonly HashSet<EntityId> _visibleEntityIdSet = [];
    private readonly List<int> _visiblePacketIndices = new(256);
    private readonly List<CadEntity> _parallelVisibleEntities = new(256);
    private readonly Dictionary<EntityId, InlineMovePreview> _inlineMovePreviews = [];
    private readonly List<EntityId> _realizationEvictedEntityIds = [];
    private const int ParallelEntityIdleFrames = 60;
    private const int ParallelEntityTrimInterval = 16;
    private readonly Dictionary<EntityId, long> _parallelEntityLastUse = [];
    private readonly List<EntityId> _parallelIdleEntities = [];
    private long _parallelFrame;
    private const int MaximumTargetedLevelOfDetailInvalidations = 256;
    private readonly List<EntityId> _lodChangedEntityIds = [];
    // Above this many selected or hidden entities the excluded regions cover most tiles anyway.
    private const int MaximumTileExclusions = 2048;
    private readonly List<CadRectD> _tileExclusions = [];
    // BuildInlineMovePreviews is asked once per redraw region; it rebuilds only for a new frame or scene.
    private CadTransientScene? _inlineMovePreviewScene;
    private long _inlineMovePreviewSceneVersion = -1;
    private IReadOnlySet<EntityId>? _inlineMovePreviewHidden;
    private int _inlineMovePreviewHiddenCount;
    private long _inlineMovePreviewFrame = -1;
    private long _frameSerial;
    private readonly Dictionary<EntityId, CadRectD?> _inlineMovePreviewDestinations = [];
    // The widest highlight or preview stroke among the exclusions, in pixels.
    private double _tileExclusionStrokeWidth;
    private bool _disposed;
    private long _cachePressureBudget;
    private (CadDocument Document, CadRectD Bounds, double Zoom, BlockId Owner, LayoutId? Layout)? _cachePressureView;
    private double? _lastFrameZoom;

    public CadRenderStatistics RenderStatistics { get; private set; } = CadRenderStatistics.Empty;

    public Direct2DSceneRender() : this(null) { }

    /// <summary>See <see cref="Direct2DHatchTileCache.IsEnabled"/>.</summary>
    internal bool HatchPatternTilesEnabled
    {
        get => _resourceCache.HatchTiles.IsEnabled;
        set => _resourceCache.HatchTiles.IsEnabled = value;
    }

    /// <summary>See <see cref="Direct2DStyleResourceCache.DeviceSpaceLineStrokesEnabled"/>.</summary>
    internal bool DeviceSpaceLineStrokesEnabled
    {
        get => _styleResources.DeviceSpaceLineStrokesEnabled;
        set => _styleResources.DeviceSpaceLineStrokesEnabled = value;
    }

    internal Direct2DSceneRender(CadRenderResourceBudget.DocumentLease? resourceDocument)
    {
        _ownsResourceDocument = resourceDocument is null;
        _resourceDocument = resourceDocument ?? CadRenderResourceBudget.Shared.RegisterDocument();
        _resourceAllowance = _resourceDocument.RegisterRenderer();
        _resourceCache = new Direct2DResourceCache(
            _styleResources,
            _textFormatResources,
            _statistics);
        var geometryFactory = new Direct2DGeometryFactory();
        var transientRenderer = new Direct2DTransientRenderer(
            _resourceCache,
            geometryFactory,
            _styleResources,
            _textFormatResources,
            _statistics);
        var handleRenderer = new Direct2DHandleRenderer(_styleResources);

        _backgroundRenderer = new Direct2DBackgroundRenderer(_styleResources);
        _transientSceneRenderer = new Direct2DTransientSceneRenderer(
            transientRenderer,
            new Direct2DTransientImageCache(),
            new Direct2DTransientPathCache(_resourceCache, geometryFactory),
            new Direct2DTransientGroupCommandListCache(_resourceCache));
        _entityRenderer = new Direct2DEntityRenderer(
            _resourceCache,
            geometryFactory,
            _styleResources,
            _statistics);
        _oleRenderer = new Direct2DOleRenderer(
            _resourceCache,
            _entityOrderCache,
            _styleResources,
            _statistics);
        _selectionRenderer = new Direct2DSelectionRenderer(
            _resourceCache,
            _entityRenderer,
            _oleRenderer,
            transientRenderer,
            _styleResources,
            handleRenderer,
            _entityOrderCache,
            _statistics);
        _layoutRenderer = new Direct2DLayoutRenderer(
            _styleResources, _statistics, _selectionRenderer,
            (context, document, viewport, options, transientScene, handleScene, layoutViewport, allowRetained) =>
                DrawLayoutViewportEntities(context, document, viewport, options, transientScene, handleScene,
                    layoutViewport, allowRetained),
            DrawTransients);
        _entityReferenceRenderer = new Direct2DEntityReferenceRenderer(
            _resourceCache,
            _entityRenderer,
            transientRenderer,
            _oleRenderer,
            _selectionRenderer);
        _blockReferenceRenderer = new Direct2DBlockReferenceRenderer(
            _resourceCache,
            _entityRenderer,
            _oleRenderer,
            _styleResources,
            _entityOrderCache,
            _statistics);
        _commandListCache = new Direct2DCommandListChunkCache(
            _resourceCache,
            _entityOrderCache,
            _statistics);
        _tileCache = new Direct2DSceneTileCache(
            _resourceCache,
            _statistics);
        _layoutTileCaches = new Direct2DLayoutTileCaches(
            _resourceCache,
            _statistics);
    }

    public CadOleRenderCallback? OleDrawCallback
    {
        get => _oleRenderer.DrawCallback;
        set => _oleRenderer.DrawCallback = value;
    }

    public CadOleReleaseCallback? OleReleaseCallback
    {
        get => _oleRenderer.ReleaseCallback;
        set => _oleRenderer.ReleaseCallback = value;
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(changes);
        ThrowIfDisposed();
        if (changes.DocumentChanged) _cachePressureBudget = 0;
        _tileCache.ApplyChanges(document, changes);
        _layoutTileCaches.ApplyChanges(document, changes);
        _commandListCache.ApplyChanges(document, changes);
        _blockReferenceRenderer.ApplyChanges(document, changes);
        _transientSceneRenderer.ApplyChanges(changes);
        _entityOrderCache.ApplyChanges(document, changes);
        _resourceCache.ApplyChanges(document, changes);
        _oleRenderer.ApplyChanges(document, changes);
    }

    public void ResetDeviceResources(
        ID2D1Factory? factory,
        IDWriteFactory? writeFactory,
        ID2D1Device? device,
        ID2D1DeviceContext? deviceContext,
        CadDocument? document = null,
        bool prepareBackgroundResources = true)
    {
        ThrowIfDisposed();
        _parallelEntityLastUse.Clear();
        _tileCache.Clear();
        _layoutTileCaches.Clear();
        _commandListCache.Clear();
        _backgroundRenderer.Clear();
        _blockReferenceRenderer.ClearCache();
        _entityOrderCache.Invalidate();
        _transientSceneRenderer.Clear();
        _oleRenderer.Clear();
        // Release entity leases before the device-bound shared caches are reset.
        _resourceCache.ClearCache();
        _styleResources.Reset(factory, deviceContext);
        _textFormatResources.Reset(writeFactory);
        _resourceCache.ResetDeviceResources(
            factory,
            writeFactory,
            deviceContext,
            prepareBackgroundResources ? document : null);
        _lastFrameZoom = null;
        _cachePressureBudget = 0;
        _cachePressureView = null;
        _resourceAllowance.Report(0);

        if (!prepareBackgroundResources && document is not null)
            _resourceCache.RebuildAll(document);
        _cachePressureBudget = 0;
        _cachePressureView = null;
    }

    /// <summary>
    /// Drops the bitmaps rasterized for the previous pixel density: scene and grid tiles, hatch tiles and OLE
    /// tiles. Vector caches (command lists, geometry) do not depend on it and stay.
    /// </summary>
    internal void ClearPixelDensityCaches()
    {
        ThrowIfDisposed();
        _tileCache.Clear();
        _layoutTileCaches.Clear();
        _backgroundRenderer.Clear();
        _resourceCache.HatchTiles.Clear();
        _oleRenderer.Clear();
        _transientSceneRenderer.Clear();
    }

    public void RebuildAll(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ThrowIfDisposed();
        _tileCache.Clear();
        _layoutTileCaches.Clear();
        _commandListCache.Clear();
        _blockReferenceRenderer.ClearCache();
        _transientSceneRenderer.Clear();
        _entityOrderCache.Invalidate();
        _resourceCache.RebuildAll(document);
        _cachePressureBudget = 0;
        _cachePressureView = null;
    }

    public void RebuildEntity(CadDocument document, EntityId entityId)
    {
        ArgumentNullException.ThrowIfNull(document);
        ThrowIfDisposed();
        _tileCache.InvalidateEntity(document, entityId);
        _layoutTileCaches.InvalidateEntity(document, entityId);
        _commandListCache.InvalidateEntity(entityId);
        _blockReferenceRenderer.ClearCache();
        _transientSceneRenderer.Clear();
        _entityOrderCache.Invalidate();
        _resourceCache.RebuildEntityResources(document, entityId);
    }

    public void RemoveEntity(EntityId entityId)
    {
        ThrowIfDisposed();
        _tileCache.RemoveEntity(entityId);
        _layoutTileCaches.RemoveEntity(entityId);
        _commandListCache.Clear();
        _blockReferenceRenderer.ClearCache();
        _transientSceneRenderer.Clear();
        _entityOrderCache.Invalidate();
        _resourceCache.RemoveEntity(entityId);
        _oleRenderer.RemoveEntity(entityId);
    }

    public void InvalidateOleBitmap(EntityId entityId)
    {
        ThrowIfDisposed();
        _tileCache.InvalidateEntity(entityId);
        _layoutTileCaches.InvalidateEntity(entityId);
        _oleRenderer.RemoveEntity(entityId);
    }

    public void BeginFrame(
        bool isFullFrame = true,
        int dirtyRegionCount = 1,
        double dirtyPlanningMilliseconds = 0,
        double? viewportZoom = null)
    {
        ThrowIfDisposed();
        _frameSerial++;
        _statistics.BeginFrame(
            isFullFrame,
            dirtyRegionCount,
            dirtyPlanningMilliseconds);
        // During zoom, use the direct geometry path. Stable frames and idle cache building can
        // amortize tessellation instead of doing it at every zoom step.
        var allowRealizations = viewportZoom is null || _lastFrameZoom is null ||
                                     viewportZoom.Value == _lastFrameZoom.Value;
        if (viewportZoom is not null)
            _lastFrameZoom = viewportZoom;
        _resourceCache.BeginFrame(allowRealizations && _cachePressureBudget == 0);
        _styleResources.BeginFrame();
        _textFormatResources.BeginFrame();
        // Budget trimming keeps whatever this frame draws or preparation builds after this point.
        _tileCache.MarkFrameStart();
        _layoutTileCaches.MarkFrameStart();
        _commandListCache.MarkFrameStart();
        _blockReferenceRenderer.MarkFrameStart();
        _resourceCache.HatchTiles.MarkFrameStart();
        _resourceCache.MarkImageFrameStart();
        _oleRenderer.MarkFrameStart();
    }

    internal void RecordCachePreparation(double milliseconds) =>
        _statistics.RecordCachePreparation(milliseconds);

    internal void RecordOlePreparation(double milliseconds) =>
        _statistics.RecordOlePreparation(milliseconds);

    internal void RecordSurfaceDraw(double milliseconds) =>
        _statistics.RecordSurfaceDraw(milliseconds);

    internal void RecordParallelFrame(
        int workerCount,
        int entityCount,
        double milliseconds,
        IReadOnlyList<CadRenderStatistics> workerStatistics) =>
        _statistics.RecordParallelFrame(
            workerCount,
            entityCount,
            milliseconds,
            workerStatistics);

    public void CompleteFrame()
    {
        ThrowIfDisposed();
        try
        {
            try
            {
                _oleRenderer.CompleteFrame();
            }
            finally
            {
                try
                {
                    _styleResources.CompleteFrame();
                }
                finally
                {
                    _textFormatResources.CompleteFrame();
                }
            }
        }
        finally
        {
            EnforceResourceBudget();
            _realizationEvictedEntityIds.Clear();
            if (!_resourceCache.IsGeometryRealizationBudgetSettled())
            {
                _statistics.RecordGpuCacheEviction(
                    _resourceCache.EnforceGeometryRealizationBudget(
                        evictedEntityIds: _realizationEvictedEntityIds,
                        heldEntityIds: CollectRealizationHolders()));
            }
            ReleaseRecordingsOfEvictedRealizations();
            _statistics.RecordGeometryRealizations(
                _resourceCache.CaptureGeometryRealizationStatistics());
            _statistics.SetGpuCacheMemory(
                _tileCache.EstimatedBytes + _layoutTileCaches.EstimatedBytes,
                _commandListCache.EstimatedBytes,
                selectionCommandListBytes: 0,
                _blockReferenceRenderer.EstimatedCacheBytes,
                _resourceCache.GeometryRealizationEstimatedBytes,
                _resourceCache.HatchTileEstimatedBytes,
                _resourceCache.ImageBitmapEstimatedBytes + _transientSceneRenderer.EstimatedImageBytes,
                _oleRenderer.EstimatedCacheBytes,
                _resourceAllowance.LimitBytes,
                _backgroundRenderer.EstimatedCacheBytes,
                _transientSceneRenderer.EstimatedCommandListBytes);
            RenderStatistics = _statistics.Snapshot();
            _statistics.EndFrame();
        }
    }

    /// <summary>
    /// Entities whose realizations the current recordings hold, when the realization budget is exceeded: the
    /// budget skips those rather than evict what it cannot free.
    /// </summary>
    private IReadOnlySet<EntityId> CollectRealizationHolders()
    {
        _realizationHolders.Clear();
        _commandListCache.CollectRealizationHolders(_realizationHolders);
        _blockReferenceRenderer.CollectRealizationHolders(_realizationHolders);
        return _realizationHolders;
    }

    private readonly HashSet<EntityId> _realizationHolders = [];

    /// <summary>
    /// Chunk and block-definition recordings keep the realizations they drew alive. After the realization
    /// budget evicts some, the recordings that used them are released too, so the memory is actually freed;
    /// they are recorded again when next needed. The current profile's and zoom's recordings are kept (the
    /// budget does not evict what they hold), or a view needing more than the budget would record and evict
    /// in turn without end.
    /// </summary>
    private void ReleaseRecordingsOfEvictedRealizations()
    {
        if (_realizationEvictedEntityIds.Count == 0)
            return;
        _commandListCache.ReleaseRealizationUsers(_realizationEvictedEntityIds);
        _blockReferenceRenderer.ReleaseRealizationUsers(_realizationEvictedEntityIds);
    }

    internal long EstimatedRetainedCacheBytes => _tileCache.EstimatedBytes + _layoutTileCaches.EstimatedBytes +
        _commandListCache.EstimatedBytes + _blockReferenceRenderer.EstimatedCacheBytes +
        _resourceCache.GeometryRealizationEstimatedBytes + _resourceCache.HatchTileEstimatedBytes +
        _resourceCache.ImageBitmapEstimatedBytes + _oleRenderer.EstimatedCacheBytes +
        _transientSceneRenderer.EstimatedImageBytes + _transientSceneRenderer.EstimatedCommandListBytes +
        _backgroundRenderer.EstimatedCacheBytes;

    internal void EnforceResourceBudget()
    {
        var budget = _resourceAllowance.LimitBytes;
        if (budget > _cachePressureBudget) _cachePressureBudget = 0;
        if (EstimatedRetainedCacheBytes > budget &&
            !TrimRetainedCaches(budget, includeCurrentView: false))
        {
            // What the current view itself needs does not fit. Release that too and stop rebuilding it
            // for this view; drawing stays correct because every cache has an immediate fallback.
            _cachePressureBudget = Math.Max(1, budget);
            TrimRetainedCaches(budget, includeCurrentView: true);
        }
        _resourceAllowance.Report(EstimatedRetainedCacheBytes);
    }

    /// <summary>
    /// Evicts least recently used retained content until the estimate fits <paramref name="budget"/>.
    /// Without <paramref name="includeCurrentView"/> only content the current view does not use is
    /// released, so moving around a drawing replaces old tiles instead of wiping every cache. Recordings
    /// go first because they keep realizations, pattern tiles and bitmaps alive; those, together with
    /// images, OLE tiles, grid and transient caches, are only released once the recordings are gone.
    /// </summary>
    private bool TrimRetainedCaches(long budget, bool includeCurrentView)
    {
        long Overflow() => EstimatedRetainedCacheBytes - budget;

        _tileCache.TrimLeastRecentlyUsed(Overflow(), includeCurrentView);

        _layoutTileCaches.TrimLeastRecentlyUsed(Overflow(), includeCurrentView);
        _commandListCache.TrimLeastRecentlyUsed(Overflow(), includeCurrentView);
        _blockReferenceRenderer.TrimLeastRecentlyUsed(Overflow(), includeCurrentView);
        _resourceCache.HatchTiles.TrimLeastRecentlyUsed(Overflow(), includeCurrentView);
        if (!includeCurrentView || Overflow() <= 0)
            return Overflow() <= 0;

        // The budget bounds what is kept for reuse, not what the frame must have to be drawn at all: the images,
        // OLE bitmaps and preview images and paths the frame drew are kept, as they would be made again on the
        // very next frame. Releasing them uploaded every image and asked every OLE server to draw again on each
        // frame while the view was over budget. The preview's recordings and the grid's pattern tiles go.
        _transientSceneRenderer.ReleaseRecordings();
        _backgroundRenderer.Clear();
        _statistics.RecordGpuCacheEviction();
        if (Overflow() > 0)
            _statistics.RecordGpuCacheEviction(_resourceCache.EnforceGeometryRealizationBudget(
                Math.Max(0, _resourceCache.GeometryRealizationEstimatedBytes - Overflow())));
        if (Overflow() > 0)
            _statistics.RecordGpuCacheEviction(_oleRenderer.EvictBitmapsNotUsedThisFrame());
        if (Overflow() > 0)
            _statistics.RecordGpuCacheEviction(_resourceCache.EvictImageResources(
                Math.Max(0, budget - (EstimatedRetainedCacheBytes - _resourceCache.ImageBitmapEstimatedBytes))));
        return Overflow() <= 0;
    }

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
            var modelOptions = Direct2DLayoutRenderer.CreateModelViewportOptions(options, layoutViewport, paperRegion);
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

    internal bool HasVisiblePreparationPending=>_resourceCache.HasVisiblePreparationPending;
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

    public override void Render(CadDocument document, CadViewport viewport, CadRenderOptions? options = null)
    {
        Render(document, viewport, null, null, options, Direct2DScenePasses.All);
    }

    public void Render(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene = null,
        CadRenderOptions? options = null)
    {
        Render(
            document,
            viewport,
            transientScene,
            handleScene,
            options,
            Direct2DScenePasses.All);
    }

    internal void RenderBase(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options)
    {
        Render(
            document,
            viewport,
            transientScene,
            handleScene,
            options,
            Direct2DScenePasses.Base);
    }

    internal bool HasCompleteBaseCache(CadDocument document, CadViewport viewport, CadRenderOptions options) =>
        _tileCache.CanDrawCompletely(viewport, options) ||
        _commandListCache.CanReplayCompletely(document, viewport, options);

    internal IReadOnlyList<CadEntity> GetVisibleEntitiesForParallelRendering(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ThrowIfDisposed();

        var packet = _entityOrderCache.GetRenderPacket(
            document,
            options.ActiveOwnerBlockId);
        _parallelVisibleEntities.Clear();
        foreach (var visible in Direct2DEntityVisibility.Enumerate(
                     document,
                     viewport,
                     options,
                     _resourceCache,
                     packet,
                     _visibleEntityIds,
                     _visibleEntityIdSet,
                     _visiblePacketIndices,
                     _statistics))
        {
            _parallelVisibleEntities.Add(visible.Entity);
        }
        return _parallelVisibleEntities;
    }

    internal void RenderBackground(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ThrowIfDisposed();
        if (_resourceCache.DeviceContext is not { } context)
            return;

        var previousTransform = context.Transform;
        var previousAntialiasMode = context.AntialiasMode;
        using var coordinateFrame = Direct2DCoordinateSystem.PushAbsolute(context, Direct2DCoordinateSystem.ViewportTransform(viewport));
        context.AntialiasMode = options.IsAntialiasingEnabled
            ? AntialiasMode.PerPrimitive
            : AntialiasMode.Aliased;
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (options.DrawGrid)
            {
                _backgroundRenderer.DrawGrid(
                    context,
                    document,
                    viewport,
                    dirtyWorldBounds: null);
            }

            if (options.DrawOrigin)
            {
                _backgroundRenderer.DrawOrigin(
                    context,
                    _resourceCache.Factory,
                    document,
                    viewport,
                    dirtyWorldBounds: null);
            }
        }
        finally
        {
            _statistics.RecordBackgroundRender(ElapsedMilliseconds(started));
            context.AntialiasMode = previousAntialiasMode;
            context.Transform = previousTransform;
        }
    }

    /// <summary>
    /// Prepares the resources a parallel worker needs for its batch. Workers used to keep every entity
    /// they ever drew, growing towards a full copy of the document's geometry per worker; entities a
    /// worker has not drawn for <see cref="ParallelEntityIdleFrames"/> of its frames are released.
    /// </summary>
    internal void PrepareParallelEntityResources(CadDocument document, IReadOnlyList<CadEntity> entities)
    {
        ThrowIfDisposed();
        _parallelFrame++;
        foreach (var entity in entities)
        {
            _parallelEntityLastUse[entity.Id] = _parallelFrame;
            if (!_resourceCache.TryGetEntityResources(entity.Id, out _))
                _resourceCache.RebuildEntityResources(document, entity.Id);
        }

        if (_parallelFrame % ParallelEntityTrimInterval != 0)
            return;
        _parallelIdleEntities.Clear();
        foreach (var (entityId, lastUse) in _parallelEntityLastUse)
            if (_parallelFrame - lastUse >= ParallelEntityIdleFrames)
                _parallelIdleEntities.Add(entityId);
        foreach (var entityId in _parallelIdleEntities)
        {
            _parallelEntityLastUse.Remove(entityId);
            _resourceCache.RemoveEntity(entityId);
        }
    }

    internal void ApplyParallelChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        ThrowIfDisposed();
        // Unassigned entities are prepared when first assigned, not copied into every worker.
        _resourceCache.ApplyChanges(document, new CadDocumentChangeSet(changes.EntityChanges
            .Where(change => _resourceCache.EntityResources.ContainsKey(change.EntityId))));
    }

    internal int PreparedEntityResourceCount => _resourceCache.EntityResources.Count;

    internal void RenderEntityBatch(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<CadEntity> entities)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(entities);
        ThrowIfDisposed();
        if (_resourceCache.DeviceContext is not { } context)
            return;

        var previousTransform = context.Transform;
        var previousAntialiasMode = context.AntialiasMode;
        var previousTextAntialiasMode = context.TextAntialiasMode;
        var previousPrimitiveBlend = context.PrimitiveBlend;
        using var coordinateFrame = Direct2DCoordinateSystem.PushAbsolute(context, Direct2DCoordinateSystem.ViewportTransform(viewport));
        context.AntialiasMode = options.IsAntialiasingEnabled
            ? AntialiasMode.PerPrimitive
            : AntialiasMode.Aliased;
        context.TextAntialiasMode = options.IsTextAntialiasingEnabled
            ? Vortice.Direct2D1.TextAntialiasMode.Default
            : Vortice.Direct2D1.TextAntialiasMode.Aliased;
        context.PrimitiveBlend = PrimitiveBlend.SourceOver;
        using var realizationScaleScope =
            _resourceCache.PushGeometryRealizationScale(viewport.Zoom);
        var started = Stopwatch.GetTimestamp();
        _statistics.RecordScenePass();
        try
        {
            foreach (var entity in entities)
            {
                if (_resourceCache.TryGetEntityResources(entity.Id, out var resources) &&
                    resources is not null)
                {
                    _statistics.RecordVisibleEntity();
                    _statistics.RecordEntitySubmission();
                    DrawEntityCore(
                        context,
                        document,
                        entity,
                        viewport,
                        options,
                        resources);
                }
            }
        }
        finally
        {
            _statistics.RecordEntityRender(ElapsedMilliseconds(started));
            context.PrimitiveBlend = previousPrimitiveBlend;
            context.TextAntialiasMode = previousTextAntialiasMode;
            context.AntialiasMode = previousAntialiasMode;
            context.Transform = previousTransform;
        }
    }

    internal void RenderOverlays(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options)
    {
        Render(
            document,
            viewport,
            transientScene,
            handleScene,
            options,
            Direct2DScenePasses.Overlays);
    }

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
                var transientStarted = Stopwatch.GetTimestamp();
                try
                {
                    DrawTransients(deviceContext, document, viewport, transientScene, options);
                }
                finally
                {
                    _statistics.RecordTransientRender(ElapsedMilliseconds(transientStarted));
                }

                var selectionStarted = Stopwatch.GetTimestamp();
                try
                {
                    _selectionRenderer.Draw(deviceContext, document, viewport, handleScene, options);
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
            // Small regions around selected or moved entities: only what lies inside them is drawn.
            foreach (var region in redrawBounds)
                DrawMissingTile(context, document, viewport, options, region, transientScene, handleScene,
                    allowRetained: false);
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
            layoutViewport,
            paperRegion,
            drawGripHandles: isActiveViewport,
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

    private void DrawImmediateWithInlineSelection(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DOwnerRenderPacket renderPacket,
        CadHandleScene handleScene)
    {
        var renderBounds = Direct2DEntityVisibility.ResolveRenderWorldBounds(viewport, options);
        var candidates = CollectInlineCandidateIndices(viewport, options, renderPacket, handleScene);
        // The unselected sub-pixel entities aggregate as the frame does without a selection, or selecting one
        // entity redrew its surroundings at a different density.
        _suppressedMicroEntities.Clear();
        if (_microAggregationAllowed && Direct2DMicroEntityAggregator.ShouldAggregate(renderPacket, options))
        {
            _lastDrawAggregated = true;
            _inlineVisibleEntities.Clear();
            foreach (var index in candidates)
            {
                var entry = renderPacket.Entries[index];
                if (entry.IsRenderable &&
                    !handleScene.TryGetSelectionReference(entry.Entity.Id, out _) &&
                    Direct2DEntityVisibility.TryResolveVisibleEntity(
                        document,
                        viewport,
                        options,
                        _resourceCache,
                        entry.Entity,
                        renderBounds,
                        out var candidate))
                {
                    _inlineVisibleEntities.Add(candidate);
                }
            }
            _microEntityAggregator.CollectSuppressed(
                _inlineVisibleEntities,
                renderPacket,
                viewport,
                options,
                _suppressedMicroEntities,
                out var microCandidateCount,
                out var microRepresentativeCount);
            _inlineVisibleEntities.Clear();
            _statistics.RecordMicroEntityAggregation(microCandidateCount, microRepresentativeCount);
        }

        foreach (var index in candidates)
        {
            var entry = renderPacket.Entries[index];
            if (!entry.IsRenderable)
                continue;

            if (handleScene.TryGetSelectionReference(entry.Entity.Id, out var reference) &&
                reference is not null)
            {
                DrawInlineSelectionEntity(context, document, viewport, reference, options);
                continue;
            }

            if (_suppressedMicroEntities.Contains(entry.Entity.Id) ||
                !Direct2DEntityVisibility.TryResolveVisibleEntity(
                    document,
                    viewport,
                    options,
                    _resourceCache,
                    entry.Entity,
                    renderBounds,
                    out var visible))
            {
                continue;
            }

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

    private void DrawImmediateWithInlineMovePreviews(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DOwnerRenderPacket renderPacket,
        CadHandleScene? handleScene)
    {
        var renderBounds = Direct2DEntityVisibility.ResolveRenderWorldBounds(viewport, options);
        foreach (var index in CollectInlineCandidateIndices(viewport, options, renderPacket, handleScene))
        {
            var entry = renderPacket.Entries[index];
            if (!entry.IsRenderable)
                continue;

            if (_inlineMovePreviews.TryGetValue(entry.Entity.Id, out var preview))
            {
                DrawInlineMovePreview(
                    context,
                    document,
                    viewport,
                    preview,
                    options);
                continue;
            }

            if (handleScene?.TryGetSelectionReference(entry.Entity.Id, out var selection) == true &&
                selection is not null)
            {
                DrawInlineSelectionEntity(context, document, viewport, selection, options);
                continue;
            }

            if (!Direct2DEntityVisibility.TryResolveVisibleEntity(
                    document,
                    viewport,
                    options,
                    _resourceCache,
                    entry.Entity,
                    renderBounds,
                    out var visible))
            {
                continue;
            }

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

    private IEnumerable<int> CollectInlineCandidateIndices(
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DOwnerRenderPacket renderPacket,
        CadHandleScene? handleScene)
    {
        _visiblePacketIndices.Clear();
        var renderBounds = Direct2DEntityVisibility.ResolveRenderWorldBounds(viewport, options);
        if (renderBounds is not { } bounds ||
            options.EntityBoundsQueryInto is null && options.EntityBoundsQuery is null)
        {
            return Enumerable.Range(0, renderPacket.Entries.Count);
        }

        var queryBounds = bounds.Inflate(
            Direct2DEntityVisibility.ResolveBroadPhasePadding(_resourceCache, viewport, options));
        IReadOnlyList<EntityId> candidateIds;
        var queryStarted = Stopwatch.GetTimestamp();
        try
        {
            if (options.EntityBoundsQueryInto is { } bufferedQuery)
            {
                _visibleEntityIds.Clear();
                bufferedQuery(options.ActiveOwnerBlockId, queryBounds, _visibleEntityIds);
                candidateIds = _visibleEntityIds;
            }
            else
            {
                candidateIds = options.EntityBoundsQuery!(options.ActiveOwnerBlockId, queryBounds);
            }
        }
        finally
        {
            _statistics.RecordVisibilityQuery(ElapsedMilliseconds(queryStarted));
        }

        _visibleEntityIdSet.Clear();
        foreach (var entityId in candidateIds)
            AddCandidate(entityId);
        // A preview or translated selection can enter the view while its source is
        // outside the spatial query. Merge these replacements by the source rank, but only those
        // that can reach this region: small tile redraw regions would otherwise each visit every one.
        var reach = queryBounds.Inflate(64.0 / Math.Max(viewport.Zoom, double.Epsilon));
        foreach (var (entityId, preview) in _inlineMovePreviews)
        {
            // Destinations are worked out once per frame; each region then only tests a rectangle.
            if (!_inlineMovePreviewDestinations.TryGetValue(entityId, out var destination))
            {
                destination = preview.Item is CadTransientEntityReference reference &&
                              renderPacket.TryGetIndex(entityId, out var sourceIndex)
                    ? TransformBounds(renderPacket.Entries[sourceIndex].Entity.Bounds.Translate(reference.Offset),
                        preview.Transform)
                    : null;
                _inlineMovePreviewDestinations[entityId] = destination;
            }
            if (destination is not { } destinationBounds || destinationBounds.Intersects(reach))
                AddCandidate(entityId);
        }
        if (handleScene is not null)
        {
            foreach (var reference in handleScene.SelectionReferences)
            {
                if (reference.EntityBounds.IsEmpty ||
                    reference.EntityBounds.Intersects(reach) ||
                    reference.EntityBounds.Translate(reference.Offset).Intersects(reach))
                    AddCandidate(reference.EntityId);
            }
        }

        var sortingStarted = Stopwatch.GetTimestamp();
        try
        {
            _visiblePacketIndices.Sort();
        }
        finally
        {
            _statistics.RecordCandidateSorting(ElapsedMilliseconds(sortingStarted));
        }
        return _visiblePacketIndices;

        void AddCandidate(EntityId entityId)
        {
            if (_visibleEntityIdSet.Add(entityId) && renderPacket.TryGetIndex(entityId, out var index))
                _visiblePacketIndices.Add(index);
        }
    }

    private void DrawInlineMovePreview(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        InlineMovePreview preview,
        CadRenderOptions options)
    {
        using var coordinates = Direct2DCoordinateSystem.Push(context, preview.Transform);
        switch (preview.Item)
        {
            case CadTransientEntityReference reference:
                _entityReferenceRenderer.Draw(
                    context,
                    document,
                    viewport,
                    reference,
                    options);
                break;
            case CadTransientBlockReference reference:
                _blockReferenceRenderer.Draw(
                    context,
                    document,
                    viewport,
                    reference.DefinitionBlockId,
                    reference.Position,
                    reference.RotationRadians,
                    reference.ScaleX,
                    reference.ScaleY,
                    reference.LayerId,
                    reference.ColorSource,
                    reference.GraphicStyleId,
                    options);
                break;
        }
        _statistics.RecordVisibleEntity();
        _statistics.RecordEntitySubmission();
    }

    private void BuildInlineMovePreviews(
        CadTransientScene? transientScene,
        IReadOnlySet<EntityId> hiddenEntityIds)
    {
        // Every redraw region of a frame asks again; the answer only changes with the scene or hidden set.
        var sceneVersion = transientScene?.Version ?? -1;
        if (ReferenceEquals(transientScene, _inlineMovePreviewScene) &&
            sceneVersion == _inlineMovePreviewSceneVersion &&
            ReferenceEquals(hiddenEntityIds, _inlineMovePreviewHidden) &&
            hiddenEntityIds.Count == _inlineMovePreviewHiddenCount &&
            _inlineMovePreviewFrame == _frameSerial)
            return;
        _inlineMovePreviewScene = transientScene;
        _inlineMovePreviewSceneVersion = sceneVersion;
        _inlineMovePreviewHidden = hiddenEntityIds;
        _inlineMovePreviewHiddenCount = hiddenEntityIds.Count;
        _inlineMovePreviewFrame = _frameSerial;
        _inlineMovePreviewDestinations.Clear();

        _inlineMovePreviews.Clear();
        if (transientScene is null ||
            transientScene.IsEmpty ||
            hiddenEntityIds.Count == 0)
        {
            return;
        }

        foreach (var item in transientScene.Items)
        {
            if (item is not CadTransientGroup group)
                continue;

            foreach (var child in group.Items)
            {
                var sourceEntityId = child switch
                {
                    CadTransientEntityReference reference => reference.EntityId,
                    CadTransientBlockReference reference => reference.SourceEntityId,
                    _ => null
                };
                if (sourceEntityId is not { } entityId ||
                    !hiddenEntityIds.Contains(entityId))
                {
                    continue;
                }

                _inlineMovePreviews[entityId] = new(child, group.Transform);
            }
        }
    }

    private void DrawInlineSelectionEntity(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadSelectionEntityReference reference,
        CadRenderOptions options)
    {
        _statistics.RecordVisibleEntity();
        _statistics.RecordEntitySubmission();
        _selectionRenderer.DrawInlineSelectionReference(
            context,
            document,
            viewport,
            reference,
            options);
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
            foreach (var reference in handleScene.SelectionReferences)
            {
                _tileExclusionStrokeWidth = Math.Max(_tileExclusionStrokeWidth, reference.Style.StrokeWidth);
                _tileExclusions.Add(reference.EntityBounds);
                if (reference.Offset != CadVectorD.Zero)
                    _tileExclusions.Add(reference.EntityBounds.Translate(reference.Offset));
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

    private void DrawEntityCore(
        ID2D1DeviceContext context,
        CadDocument document,
        CadEntity entity,
        CadViewport viewport,
        CadRenderOptions options)
    {
        _resourceCache.TryGetEntityResources(entity.Id, out var resources);
        DrawEntityCore(context, document, entity, viewport, options, resources);
    }

    private void DrawEntityCore(
        ID2D1DeviceContext context,
        CadDocument document,
        CadEntity entity,
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DResourceCache.EntityResourceBucket? resources)
    {
        if (entity is CadBlockReference blockReference)
        {
            _statistics.RecordBlockReference();
            _blockReferenceRenderer.Draw(context, document, viewport, blockReference, options);
            return;
        }
        if (entity is CadOleObject oleObject)
        {
            _oleRenderer.DrawEntity(context, document, oleObject, viewport, options);
            return;
        }

        if (resources is not null)
            _entityRenderer.Draw(context, document, entity, resources, viewport, options);
    }

    private static System.Numerics.Matrix3x2 ToMatrix3x2(CadMatrixD matrix) => new(
        (float)matrix.M11,
        (float)matrix.M12,
        (float)matrix.M21,
        (float)matrix.M22,
        (float)matrix.OffsetX,
        (float)matrix.OffsetY);


    private static double ElapsedMilliseconds(long started) =>
        Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private void DrawTransients(
        ID2D1DeviceContext deviceContext,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? scene,
        CadRenderOptions options)
    {
        if (scene is null || scene.IsEmpty)
            _oleRenderer.ClearTransient();
        else
            _oleRenderer.ReconcileTransient(scene);

        _transientSceneRenderer.Draw(
            deviceContext,
            document,
            viewport,
            scene,
            options,
            ole => _oleRenderer.DrawTransient(deviceContext, ole, viewport, options),
            reference => _entityReferenceRenderer.Draw(
                deviceContext,
                document,
                viewport,
                reference,
                options),
            reference => _blockReferenceRenderer.Draw(
                deviceContext,
                document,
                viewport,
                reference.DefinitionBlockId,
                reference.Position,
                 reference.RotationRadians,
                 reference.ScaleX,
                 reference.ScaleY,
                 reference.LayerId,
                 reference.ColorSource,
                reference.GraphicStyleId,
                options),
            group => IsInlineMoveGroup(group, options.HiddenEntityIds));
    }

    private static bool IsInlineMoveGroup(
        CadTransientGroup group,
        IReadOnlySet<EntityId> hiddenEntityIds)
    {
        if (hiddenEntityIds.Count == 0 || group.Items.Count == 0)
            return false;

        var hasReference = false;
        foreach (var child in group.Items)
        {
            var sourceEntityId = child switch
            {
                CadTransientEntityReference reference => reference.EntityId,
                CadTransientBlockReference reference => reference.SourceEntityId,
                _ => null
            };
            if (sourceEntityId is not { } entityId)
                return false;

            hasReference = true;
            if (!hiddenEntityIds.Contains(entityId))
                return false;
        }

        return hasReference;
    }

    private bool PrepareTransientCache(
        ID2D1DeviceContext deviceContext,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? scene,
        CadRenderOptions options,
        bool buildStep)
    {
        if (options.HiddenEntityIds.Count > 0)
            return false;

        return _transientSceneRenderer.PrepareCache(
            deviceContext,
            document,
            viewport,
            scene,
            options,
            (reference, buildOptions) => _entityReferenceRenderer.Draw(
                deviceContext,
                document,
                viewport,
                reference,
                buildOptions),
            (reference, buildOptions) => _blockReferenceRenderer.Draw(
                deviceContext,
                document,
                viewport,
                reference.DefinitionBlockId,
                reference.Position,
                reference.RotationRadians,
                reference.ScaleX,
                reference.ScaleY,
                reference.LayerId,
                reference.ColorSource,
                reference.GraphicStyleId,
                buildOptions),
            buildStep);
    }

    private static System.Numerics.Matrix3x2 CreateViewportTransform(CadViewport viewport)
    {
        return System.Numerics.Matrix3x2.CreateScale((float)viewport.Zoom, (float)-viewport.Zoom) *
               System.Numerics.Matrix3x2.CreateTranslation(
                   (float)viewport.Offset.X,
                   (float)viewport.Offset.Y);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Direct2DResourceCleanup.Run(
            _tileCache.Dispose, _layoutTileCaches.Dispose, _commandListCache.Dispose, _backgroundRenderer.Dispose,
            _blockReferenceRenderer.Dispose, _entityOrderCache.Dispose, _resourceCache.Dispose,
            _transientSceneRenderer.Dispose, _oleRenderer.Dispose,
            _textFormatResources.Dispose, _styleResources.Dispose,
            _resourceAllowance.Dispose,
            () => { if (_ownsResourceDocument) _resourceDocument.Dispose(); });
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DSceneRender));
    }

    private readonly record struct InlineMovePreview(
        CadTransientItem Item,
        CadMatrixD Transform);
}

[Flags]
internal enum Direct2DScenePasses
{
    Base = 1,
    Overlays = 2,
    All = Base | Overlays
}
