using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Ole;
using Direct2dCad.Rendering.Direct2D.Overlays;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Transient;
using Direct2dCad.Rendering.Transient;
using Vortice.Direct2D1;
using Vortice.DirectWrite;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender : CadRender, ICadGeometryResourceManager, IDisposable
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
    internal bool IsAlignedTileProfileComplete => _tileCache.IsAlignedProfileComplete; // Diagnostics for tests.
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

    /// <summary>See <see cref="Direct2DStyleResourceCache.IsVectorOutput"/>.</summary>
    internal bool IsVectorOutput
    {
        get => _styleResources.IsVectorOutput;
        set => _styleResources.IsVectorOutput = value;
    }

    /// <summary>See <see cref="Direct2DStyleResourceCache.VectorHatchBudget"/>.</summary>
    internal Direct2DVectorHatchBudget? VectorHatchBudget
    {
        get => _styleResources.VectorHatchBudget;
        set => _styleResources.VectorHatchBudget = value;
    }

    /// <summary>See <see cref="Direct2DOleRenderer.RasterPixelScale"/>.</summary>
    internal double OleRasterPixelScale
    {
        get => _oleRenderer.RasterPixelScale;
        set => _oleRenderer.RasterPixelScale = value;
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
}

[Flags]
internal enum Direct2DScenePasses
{
    Base = 1,
    Overlays = 2,
    All = Base | Overlays
}
