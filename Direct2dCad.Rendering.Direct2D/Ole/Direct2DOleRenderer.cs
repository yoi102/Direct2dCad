using System.Numerics;
using System.Runtime.InteropServices;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;
using Direct2dCad.Rendering.Transient;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using DXGIFormat = Vortice.DXGI.Format;

namespace Direct2dCad.Rendering.Direct2D.Ole;

internal sealed class Direct2DOleRenderer(
    Direct2DResourceCache resourceCache,
    Direct2DEntityOrderCache entityOrderCache,
    Direct2DStyleResourceCache styleResources,
    Direct2DRenderStatisticsCollector statistics) : IDisposable
{
    private const int TilePixelSide = 1024;
    private const int MaxLogicalPixelSide = 1_048_576;
    private readonly Direct2DOleBitmapCache _cache = new(statistics);
    private readonly Dictionary<EntityId, ReadOnlyMemory<byte>> _entityOleBytes = [];
    private readonly HashSet<CadOleRenderKey> _activeTransientKeys = [];
    private readonly HashSet<CadOleRenderKey> _cachedTransientKeys = [];
    private readonly List<CadOleRenderKey> _staleTransientKeys = [];
    private readonly HashSet<Direct2DOleBitmapCache.TileKey> _visibleTileKeys = [];
    // Draws that found no fitting bitmap while the frame forbade building one (an OLE object inside a block,
    // which PrepareTiles does not reach, or one drawn at another size than prepared). The frame draws a
    // placeholder or the bitmap it has; the next preparation step builds these and the refresh shows them.
    private readonly Dictionary<(CadOleRenderKey Key, int Width, int Height), DeferredTiles> _deferredTiles = [];
    private readonly List<DeferredTiles> _deferredBatch = [];
    private readonly List<CadOleRenderKey> _emptiedKeys = [];
    // The sizes each object failed to render at, so a failing OLE server is not asked again through the
    // deferred queue; one size per object let two failing sizes take turns. Cleared when it grows large.
    private const int MaximumFailedSizes = 256;
    private readonly HashSet<(CadOleRenderKey Key, int Width, int Height)> _failedSizes = [];
    private readonly List<(CadOleRenderKey Key, int Width, int Height)> _staleFailedSizes = [];
    private readonly List<Direct2DOleBitmapCache.Entry> _displacedEntries = [];
    // Preparation steps in a row that built deferred bitmaps without the view changing: a safety net
    // against frames and steps that keep undoing each other's work, which would refresh without end.
    private const int MaximumDeferredCyclesPerView = 4;
    private int _deferredCycles;
    private (double Zoom, CadPointD Offset, double Width, double Height) _deferredView;
    private CadTransientScene? _reconciledTransientScene;
    private long _reconciledTransientVersion = -1;
    private bool _suppressDrawDuringFrame;

    public long EstimatedCacheBytes => _cache.EstimatedBytes;
    public static long CacheBudgetBytes => Direct2DOleBitmapCache.CacheBudgetBytes;

    public CadOleRenderCallback? DrawCallback { get; set; }

    public CadOleReleaseCallback? ReleaseCallback { get; set; }

    /// <summary>
    /// Starts a frame: what earlier frames deferred is dropped (this frame asks again for what it still needs, at
    /// the sizes it now shows), and tiles unused for a while are released.
    /// </summary>
    public void MarkFrameStart()
    {
        _deferredTiles.Clear();
        _cache.MarkFrameStart();
    }

    /// <summary>
    /// For a view over its cache budget: releases the bitmaps the current frame did not draw, and the render
    /// sessions of previews left without any. Returns how many bitmaps were released.
    /// </summary>
    public int EvictBitmapsNotUsedThisFrame()
    {
        _emptiedKeys.Clear();
        var evicted = _cache.EvictNotUsedThisFrame(_emptiedKeys);
        foreach (var key in _emptiedKeys)
        {
            if (_cachedTransientKeys.Remove(key))
                ReleaseCallback?.Invoke(key);
        }
        _emptiedKeys.Clear();
        return evicted;
    }

    /// <summary>Whether a frame drew an OLE object without the bitmap it needs (see <see cref="PrepareDeferredTiles"/>).</summary>
    public bool HasDeferredTiles => _deferredTiles.Count > 0;

    /// <summary>
    /// Builds the bitmaps that frames had to go without, outside any frame. Returns whether there were any; the
    /// host then refreshes to draw them.
    /// </summary>
    public bool PrepareDeferredTiles()
    {
        if (_deferredTiles.Count == 0)
            return false;

        _deferredBatch.Clear();
        _deferredBatch.AddRange(_deferredTiles.Values);
        _deferredTiles.Clear();
        _deferredCycles++;
        if (resourceCache.DeviceContext is { } context && DrawCallback is not null)
        {
            foreach (var deferred in _deferredBatch)
            {
                PrepareTiles(
                    context,
                    deferred.Key,
                    deferred.Bounds,
                    deferred.Bytes,
                    deferred.Viewport,
                    deferred.Transform);
            }
        }

        _deferredBatch.Clear();
        return true;
    }

    public void PrepareTiles(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadRenderOptions options)
    {
        var context = resourceCache.DeviceContext;
        if (context is null || DrawCallback is null)
            return;

        var view = (viewport.Zoom, viewport.Offset, viewport.ViewWidth, viewport.ViewHeight);
        if (view != _deferredView)
        {
            _deferredView = view;
            _deferredCycles = 0;
        }
        var transform = CreateViewportTransform(viewport);
        var orderedOleEntities = entityOrderCache.GetOrderedOleEntities(
            document,
            options.ActiveOwnerBlockId);
        if (orderedOleEntities.Count > 0)
        {
            foreach (var visible in Direct2DEntityVisibility.Enumerate(
                         document,
                         viewport,
                         options,
                         resourceCache,
                         orderedOleEntities,
                         entityOrderCache))
            {
                if (visible.Entity is not CadOleObject ole)
                    continue;
                if (Direct2DEntityLevelOfDetail.ResolveOle(ole.Bounds, transform, options) !=
                    Direct2DEntityRenderDetail.Full)
                {
                    continue;
                }

                PrepareTiles(
                    context,
                    CadOleRenderKey.ForEntity(ole.Id),
                    ole.Bounds,
                    GetEntityBytes(ole),
                    viewport,
                    transform);
            }
        }

        if (transientScene is not null)
            PrepareTransientItems(
                context,
                document,
                viewport,
                transientScene.Items,
                transform,
                options);

        _suppressDrawDuringFrame = true;
    }

    public void DrawEntity(
        ID2D1DeviceContext context,
        CadDocument document,
        CadOleObject ole,
        CadViewport viewport,
        CadRenderOptions options,
        CadColor? proxyColorOverride = null,
        bool allowDraw = true)
    {
        var detail = Direct2DEntityLevelOfDetail.Resolve(
            ole,
            resources: null,
            context.Transform,
            options);
        if (detail == Direct2DEntityRenderDetail.Skip)
            return;
        if (detail == Direct2DEntityRenderDetail.Simplified ||
            Draw(
                context,
                CadOleRenderKey.ForEntity(ole.Id),
                ole.Bounds,
                GetEntityBytes(ole),
                ole.Opacity,
                viewport,
                allowDraw))
        {
            var color = proxyColorOverride ?? ResolveLayerColor(document, ole.LayerId);
            var brush = styleResources.GetBrush(context, color);
            Direct2DEntityRenderer.DrawRectangularProxy(
                context,
                ole.Bounds,
                brush,
                options.TransformScaleMultiplier);
        }
    }

    public void PrepareEntityTiles(
        ID2D1DeviceContext context,
        CadOleObject ole,
        CadViewport viewport,
        Matrix3x2 transform,
        CadRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(ole);
        if (Direct2DEntityLevelOfDetail.ResolveOle(ole.Bounds, transform, options) !=
            Direct2DEntityRenderDetail.Full)
        {
            return;
        }

        PrepareTiles(
            context,
            CadOleRenderKey.ForEntity(ole.Id),
            ole.Bounds,
            GetEntityBytes(ole),
            viewport,
            transform);
    }

    public void PrepareTransientTiles(
        ID2D1DeviceContext context,
        CadTransientOleObject ole,
        CadViewport viewport,
        Matrix3x2 transform,
        CadRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(ole);
        if (Direct2DEntityLevelOfDetail.ResolveOle(ole.Bounds, transform, options) !=
            Direct2DEntityRenderDetail.Full)
        {
            return;
        }

        PrepareTiles(
            context,
            ole.SourceEntityId is { } sourceId
                ? CadOleRenderKey.ForEntity(sourceId)
                : CadOleRenderKey.ForTransient(ole.RenderId),
            ole.Bounds,
            ole.OleBytes,
            viewport,
            transform);
    }

    public void PrepareTransientSceneTiles(
        ID2D1DeviceContext context,
        CadDocument document,
        CadTransientScene scene,
        CadViewport viewport,
        Matrix3x2 transform,
        CadRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(scene);
        PrepareTransientItems(context, document, viewport, scene.Items, transform, options);
    }

    public void DrawTransient(
        ID2D1DeviceContext context,
        CadTransientOleObject ole,
        CadViewport viewport,
        CadRenderOptions options)
    {
        var detail = Direct2DEntityLevelOfDetail.ResolveOle(
            ole.Bounds,
            context.Transform,
            options);
        if (detail == Direct2DEntityRenderDetail.Skip)
            return;
        if (detail == Direct2DEntityRenderDetail.Simplified ||
            Draw(
                context,
                ole.SourceEntityId is { } sourceId
                    ? CadOleRenderKey.ForEntity(sourceId)
                    : CadOleRenderKey.ForTransient(ole.RenderId),
                ole.Bounds,
                ole.OleBytes,
                ole.Opacity,
                viewport,
                true))
        {
            var brush = styleResources.GetBrush(context, ole.Style.StrokeColor);
            Direct2DEntityRenderer.DrawRectangularProxy(
                context,
                ole.Bounds,
                brush,
                options.TransformScaleMultiplier);
        }
    }

    public void ReconcileTransient(CadTransientScene scene)
    {
        if (ReferenceEquals(_reconciledTransientScene, scene) &&
            _reconciledTransientVersion == scene.Version)
        {
            return;
        }

        _reconciledTransientScene = scene;
        _reconciledTransientVersion = scene.Version;
        _activeTransientKeys.Clear();
        CollectTransientKeys(scene.Items);
        _staleTransientKeys.Clear();
        foreach (var key in _cachedTransientKeys)
        {
            if (!_activeTransientKeys.Contains(key))
                _staleTransientKeys.Add(key);
        }

        foreach (var key in _staleTransientKeys)
        {
            Forget(key);
            _cachedTransientKeys.Remove(key);
            ReleaseCallback?.Invoke(key);
        }

        _activeTransientKeys.Clear();
    }

    public void ClearTransient()
    {
        _reconciledTransientScene = null;
        _reconciledTransientVersion = -1;
        if (_cachedTransientKeys.Count == 0)
            return;

        _staleTransientKeys.Clear();
        _staleTransientKeys.AddRange(_cachedTransientKeys);

        foreach (var key in _staleTransientKeys)
        {
            Forget(key);
            ReleaseCallback?.Invoke(key);
        }
        _cachedTransientKeys.Clear();
    }

    private void PrepareTransientItems(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        IReadOnlyList<CadTransientItem> items,
        Matrix3x2 transform,
        CadRenderOptions options)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case CadTransientGroup group:
                    PrepareTransientItems(
                        context,
                        document,
                        viewport,
                        group.Items,
                        ToMatrix3x2(group.Transform) * transform,
                        options);
                    break;
                case CadTransientOleObject transient:
                    if (Direct2DEntityLevelOfDetail.ResolveOle(
                            transient.Bounds,
                            transform,
                            options) !=
                        Direct2DEntityRenderDetail.Full)
                    {
                        break;
                    }

                    PrepareTiles(
                        context,
                        transient.SourceEntityId is { } sourceId
                            ? CadOleRenderKey.ForEntity(sourceId)
                            : CadOleRenderKey.ForTransient(transient.RenderId),
                        transient.Bounds,
                        transient.OleBytes,
                        viewport,
                        transform);
                    break;
                case CadTransientEntityReference reference
                    when document.TryGetEntity(reference.EntityId, out var entity) && entity is CadOleObject ole:
                    var translatedBounds = ole.Bounds.Translate(reference.Offset);
                    if (Direct2DEntityLevelOfDetail.ResolveOle(
                            translatedBounds,
                            transform,
                            options) !=
                        Direct2DEntityRenderDetail.Full)
                    {
                        break;
                    }

                    PrepareTiles(
                        context,
                        CadOleRenderKey.ForEntity(ole.Id),
                        translatedBounds,
                        GetEntityBytes(ole),
                        viewport,
                        transform);
                    break;
            }
        }
    }

    private void CollectTransientKeys(IReadOnlyList<CadTransientItem> items)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case CadTransientOleObject { SourceEntityId: null } ole:
                    _activeTransientKeys.Add(
                        CadOleRenderKey.ForTransient(ole.RenderId));
                    break;
                case CadTransientGroup group:
                    CollectTransientKeys(group.Items);
                    break;
            }
        }
    }

    private static Matrix3x2 ToMatrix3x2(CadMatrixD transform) => new(
        (float)transform.M11,
        (float)transform.M12,
        (float)transform.M21,
        (float)transform.M22,
        (float)transform.OffsetX,
        (float)transform.OffsetY);

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        foreach (var change in changes.EntityChanges)
        {
            if ((change.Kind & CadEntityChangeKind.Deleted) != 0)
            {
                RemoveEntity(change.EntityId);
                continue;
            }

            if ((change.Kind &
                 (CadEntityChangeKind.Appearance | CadEntityChangeKind.EmbeddedData)) != 0 &&
                document.TryGetEntity(change.EntityId, out var entity) &&
                entity is CadOleObject)
            {
                RemoveEntity(change.EntityId);
            }
        }
    }

    public void RemoveEntity(EntityId entityId)
    {
        _entityOleBytes.Remove(entityId);
        Forget(CadOleRenderKey.ForEntity(entityId));
    }

    // Drops what is kept for key, including a deferred request that would otherwise rebuild it from the bytes
    // it had before an edit.
    private void Forget(CadOleRenderKey key)
    {
        _cache.Remove(key);
        _staleFailedSizes.Clear();
        foreach (var failed in _failedSizes)
        {
            if (failed.Key.Equals(key))
                _staleFailedSizes.Add(failed);
        }
        foreach (var failed in _staleFailedSizes)
            _failedSizes.Remove(failed);
        _staleFailedSizes.Clear();
        foreach (var deferred in _deferredTiles.Keys)
        {
            if (deferred.Key.Equals(key))
                _deferredTiles.Remove(deferred);
        }
    }

    public void CompleteFrame()
    {
        _cache.CompleteFrame();
        _suppressDrawDuringFrame = false;
        // A frame that had everything it needed ends any run of deferred builds.
        if (_deferredTiles.Count == 0)
            _deferredCycles = 0;
    }

    public void Clear()
    {
        // The host opened a render session for every cached transient key; dropping the keys without
        // releasing them leaked those sessions until the document closed.
        ClearTransient();
        _entityOleBytes.Clear();
        _activeTransientKeys.Clear();
        _staleTransientKeys.Clear();
        _deferredTiles.Clear();
        _failedSizes.Clear();
        _cache.Clear();
        _suppressDrawDuringFrame = false;
    }

    public void Dispose() => Clear();

    private void PrepareTiles(
        ID2D1DeviceContext context,
        CadOleRenderKey key,
        CadRectD bounds,
        ReadOnlyMemory<byte> bytes,
        CadViewport viewport,
        Matrix3x2 transform)
    {
        if (!TryResolveDestinations(bounds, viewport, transform, out var full, out var visible, out var renderWidth, out var renderHeight))
            return;

        var size = ResolveRenderSize(context, renderWidth, renderHeight);
        if (_cache.TryGetValue(key, size.Width, size.Height, out var active) &&
            active.CanReuseFor(size.Width, size.Height))
        {
            var visibleTiles = ResolveVisibleTiles(bounds, transform, full, visible, active);
            if (TryPopulateTiles(context, key, bytes, active, visibleTiles))
            {
                active.MarkTilesUsed(visibleTiles, _cache.Frame);
                _failedSizes.Remove((key, size.Width, size.Height));
            }
            else
                RecordFailure(key, size);
            return;
        }

        var replacement = new Direct2DOleBitmapCache.Entry(size.Width, size.Height);
        var replacementTiles = ResolveVisibleTiles(bounds, transform, full, visible, replacement);
        if (!TryPopulateTiles(context, key, bytes, replacement, replacementTiles))
        {
            replacement.Dispose();
            RecordFailure(key, size);
            return;
        }

        _failedSizes.Remove((key, size.Width, size.Height));
        // Preparation runs before the frame draws anything, so what the new bitmap displaces can go now.
        SetCacheEntry(key, replacement);
        foreach (var displaced in _displacedEntries)
            displaced.Dispose();
        _displacedEntries.Clear();
    }

    private void RecordFailure(CadOleRenderKey key, (int Width, int Height) size)
    {
        if (_failedSizes.Count >= MaximumFailedSizes)
            _failedSizes.Clear();
        _failedSizes.Add((key, size.Width, size.Height));
    }

    private void Defer(
        CadOleRenderKey key,
        CadRectD bounds,
        ReadOnlyMemory<byte> bytes,
        CadViewport viewport,
        Matrix3x2 transform,
        (int Width, int Height) size)
    {
        if (DrawCallback is null ||
            _failedSizes.Contains((key, size.Width, size.Height)) ||
            _deferredCycles >= MaximumDeferredCyclesPerView)
        {
            return;
        }

        _deferredTiles[(key, size.Width, size.Height)] =
            new DeferredTiles(key, bounds, bytes, viewport, transform);
    }

    /// <summary>
    /// Draws the object's bitmap, building what is missing when the frame allows it and deferring it otherwise.
    /// Returns true when there was nothing to draw yet and the caller should draw a placeholder instead.
    /// </summary>
    private bool Draw(
        ID2D1DeviceContext context,
        CadOleRenderKey key,
        CadRectD bounds,
        ReadOnlyMemory<byte> bytes,
        double opacity,
        CadViewport viewport,
        bool allowDraw)
    {
        allowDraw &= !_suppressDrawDuringFrame;
        var transform = context.Transform;
        if (!TryResolveDestinations(bounds, viewport, transform, out var full, out var visible, out var renderWidth, out var renderHeight))
            return false;

        var size = ResolveRenderSize(context, renderWidth, renderHeight);
        if (!_cache.TryGetValue(key, size.Width, size.Height, out var active))
        {
            if (!allowDraw)
            {
                Defer(key, bounds, bytes, viewport, transform, size);
                return _deferredTiles.ContainsKey((key, size.Width, size.Height));
            }
            var initial = new Direct2DOleBitmapCache.Entry(size.Width, size.Height);
            var tiles = ResolveVisibleTiles(bounds, transform, full, visible, initial);
            if (!TryPopulateTiles(context, key, bytes, initial, tiles))
            {
                initial.Dispose();
                return false;
            }

            SetCacheEntry(key, initial);
            RetireDisplaced();
            DrawTiles(context, bounds, initial, tiles, opacity);
            return false;
        }

        if (active.CanReuseFor(size.Width, size.Height))
        {
            var tiles = ResolveVisibleTiles(bounds, transform, full, visible, active);
            if (ContainsAllTiles(active, tiles))
            {
                DrawTiles(context, bounds, active, tiles, opacity);
                active.MarkTilesUsed(tiles, _cache.Frame);
                return false;
            }

            if (!allowDraw)
            {
                DrawTiles(context, bounds, active, tiles, opacity);
                Defer(key, bounds, bytes, viewport, transform, size);
                return false;
            }

            _ = TryPopulateTiles(context, key, bytes, active, tiles);
            DrawTiles(context, bounds, active, tiles, opacity);
            active.MarkTilesUsed(tiles, _cache.Frame);
            return false;
        }

        if (!allowDraw)
        {
            DrawTiles(
                context,
                bounds,
                active,
                ResolveVisibleTiles(bounds, transform, full, visible, active),
                opacity);
            Defer(key, bounds, bytes, viewport, transform, size);
            return false;
        }

        var replacement = new Direct2DOleBitmapCache.Entry(size.Width, size.Height);
        var replacementTiles = ResolveVisibleTiles(bounds, transform, full, visible, replacement);
        if (!TryPopulateTiles(context, key, bytes, replacement, replacementTiles))
        {
            replacement.Dispose();
            DrawTiles(
                context,
                bounds,
                active,
                ResolveVisibleTiles(bounds, transform, full, visible, active),
                opacity);
            return false;
        }

        // The displaced bitmap may already be drawn earlier in this frame (another layout viewport), so it
        // lives until the frame completes.
        SetCacheEntry(key, replacement);
        RetireDisplaced();
        DrawTiles(context, bounds, replacement, replacementTiles, opacity);
        return false;
    }

    private void RetireDisplaced()
    {
        foreach (var displaced in _displacedEntries)
            _cache.Retire(displaced);
        _displacedEntries.Clear();
    }

    private bool TryPopulateTiles(
        ID2D1DeviceContext context,
        CadOleRenderKey key,
        ReadOnlyMemory<byte> bytes,
        Direct2DOleBitmapCache.Entry entry,
        IReadOnlySet<Direct2DOleBitmapCache.TileKey> visibleTiles)
    {
        var complete = true;
        foreach (var tileKey in visibleTiles)
        {
            if (entry.Tiles.ContainsKey(tileKey))
                continue;
            var bitmap = CreateTileBitmap(context, key, bytes, entry, tileKey);
            if (bitmap is null)
            {
                complete = false;
                continue;
            }
            var x = tileKey.Column * TilePixelSide;
            var y = tileKey.Row * TilePixelSide;
            var width = Math.Min(TilePixelSide, entry.PixelWidth - x);
            var height = Math.Min(TilePixelSide, entry.PixelHeight - y);
            entry.SetTile(tileKey, bitmap, checked((long)width * height * 4), _cache.Frame);
            statistics.RecordOleTileBuild();
        }
        _cache.TrimToBudget(key);
        return complete;
    }

    private ID2D1Bitmap? CreateTileBitmap(
        ID2D1DeviceContext context,
        CadOleRenderKey key,
        ReadOnlyMemory<byte> bytes,
        Direct2DOleBitmapCache.Entry entry,
        Direct2DOleBitmapCache.TileKey tileKey)
    {
        var x = tileKey.Column * TilePixelSide;
        var y = tileKey.Row * TilePixelSide;
        var width = Math.Min(TilePixelSide, entry.PixelWidth - x);
        var height = Math.Min(TilePixelSide, entry.PixelHeight - y);
        CadOleRenderData? data = null;
        if (DrawCallback is not null)
        {
            try
            {
                data = DrawCallback(new CadOleRenderRequest(
                    key,
                    bytes,
                    entry.PixelWidth,
                    entry.PixelHeight,
                    x,
                    y,
                    width,
                    height));
            }
            catch
            {
                data = null;
            }
        }

        return IsValidDrawData(data) && data!.PixelWidth == width && data.PixelHeight == height
            ? CreateBitmap(context, data)
            : null;
    }

    private static bool DrawTiles(
        ID2D1DeviceContext context,
        CadRectD bounds,
        Direct2DOleBitmapCache.Entry entry,
        IReadOnlySet<Direct2DOleBitmapCache.TileKey> tiles,
        double opacity)
    {
        var drew = false;
        var resolvedOpacity = ToOpacity(opacity);
        // Draw in the OLE object's local Y-down frame under the active world/block/viewport transform
        // so rotations, mirrors and large world offsets stay exact.
        var localTransform =
            CadMatrixD.CreateScale(1.0, -1.0) *
            CadMatrixD.CreateTranslation(bounds.MinX, bounds.MaxY);
        using var scope = Direct2DCoordinateSystem.Push(context, localTransform);
        foreach (var key in tiles)
        {
            if (!entry.Tiles.TryGetValue(key, out var bitmap))
                continue;
            context.DrawBitmap(
                bitmap,
                CreateTileLocalDestination(bounds, entry, key),
                resolvedOpacity,
                InterpolationMode.Linear,
                null,
                null);
            drew = true;
        }
        return drew;
    }

    private static bool TryResolveDestinations(
        CadRectD bounds,
        CadViewport viewport,
        Matrix3x2 transform,
        out RawRectF full,
        out RawRectF visible,
        out float renderWidth,
        out float renderHeight)
    {
        full = default;
        visible = default;
        renderWidth = 0f;
        renderHeight = 0f;
        if (bounds.IsEmpty)
            return false;
        var topLeft = Vector2.Transform(new Vector2((float)bounds.MinX, (float)bounds.MaxY), transform);
        var topRight = Vector2.Transform(new Vector2((float)bounds.MaxX, (float)bounds.MaxY), transform);
        var bottomLeft = Vector2.Transform(new Vector2((float)bounds.MinX, (float)bounds.MinY), transform);
        var bottomRight = Vector2.Transform(new Vector2((float)bounds.MaxX, (float)bounds.MinY), transform);
        renderWidth = Vector2.Distance(topLeft, topRight);
        renderHeight = Vector2.Distance(topLeft, bottomLeft);
        if (!float.IsFinite(renderWidth) || !float.IsFinite(renderHeight) ||
            renderWidth <= 0f || renderHeight <= 0f)
        {
            return false;
        }

        var minX = MathF.Min(MathF.Min(topLeft.X, topRight.X), MathF.Min(bottomLeft.X, bottomRight.X));
        var minY = MathF.Min(MathF.Min(topLeft.Y, topRight.Y), MathF.Min(bottomLeft.Y, bottomRight.Y));
        var maxX = MathF.Max(MathF.Max(topLeft.X, topRight.X), MathF.Max(bottomLeft.X, bottomRight.X));
        var maxY = MathF.Max(MathF.Max(topLeft.Y, topRight.Y), MathF.Max(bottomLeft.Y, bottomRight.Y));
        full = new RawRectF(minX, minY, maxX, maxY);
        if (full.Right <= full.Left || full.Bottom <= full.Top)
            return false;
        visible = IntersectRects(full, new RawRectF(0, 0, (float)viewport.ViewWidth, (float)viewport.ViewHeight));
        return visible.Right > visible.Left && visible.Bottom > visible.Top;
    }

    private ReadOnlyMemory<byte> GetEntityBytes(CadOleObject ole)
    {
        if (_entityOleBytes.TryGetValue(ole.Id, out var bytes))
            return bytes;

        bytes = ole.OleMemory;
        _entityOleBytes.Add(ole.Id, bytes);
        return bytes;
    }

    // What the new entry displaces is left in _displacedEntries for the caller to dispose or retire.
    private void SetCacheEntry(
        CadOleRenderKey key,
        Direct2DOleBitmapCache.Entry entry)
    {
        _cache.Set(key, entry, _displacedEntries);
        if (key.IsTransient)
            _cachedTransientKeys.Add(key);
    }

    private readonly record struct DeferredTiles(
        CadOleRenderKey Key,
        CadRectD Bounds,
        ReadOnlyMemory<byte> Bytes,
        CadViewport Viewport,
        Matrix3x2 Transform);

    /// <summary>
    /// Pixels per DIP that OLE objects are rasterized at, or 0 for the target's own (its DPI). The print page
    /// (Direct2DVectorPage) sets the resolution it is printed or previewed at: it records into a command list whose
    /// DIPs are 1/96 inch on paper, so the target's own 96 DPI would print OLE content at 96 DPI whatever resolution
    /// was chosen.
    /// </summary>
    internal double RasterPixelScale { get; set; }

    private (int Width, int Height) ResolveRenderSize(ID2D1DeviceContext context, float width, float height)
    {
        // Destinations are in DIPs; ask the OLE server for the physical pixels they cover.
        var pixelScale = RasterPixelScale > 0 && double.IsFinite(RasterPixelScale)
            ? (float)RasterPixelScale
            : (float)Hosting.ImageSourceDirect2DResource.GetPixelScale(context);
        width *= pixelScale;
        height *= pixelScale;
        var pixelWidth = Math.Max(1, (int)Math.Min(Math.Ceiling(Math.Max(width, 1.0f)), int.MaxValue));
        var pixelHeight = Math.Max(1, (int)Math.Min(Math.Ceiling(Math.Max(height, 1.0f)), int.MaxValue));
        var maxSide = Math.Max(pixelWidth, pixelHeight);
        if (maxSide <= MaxLogicalPixelSide)
            return (pixelWidth, pixelHeight);
        var scale = MaxLogicalPixelSide / (double)maxSide;
        return (Math.Max(1, (int)Math.Round(pixelWidth * scale)), Math.Max(1, (int)Math.Round(pixelHeight * scale)));
    }

    private IReadOnlySet<Direct2DOleBitmapCache.TileKey> ResolveVisibleTiles(
        CadRectD bounds,
        Matrix3x2 transform,
        RawRectF full,
        RawRectF visible,
        Direct2DOleBitmapCache.Entry entry)
    {
        int minX, minY, maxX, maxY;
        var localToDevice =
            CadMatrixD.CreateScale(1.0, -1.0) *
            CadMatrixD.CreateTranslation(bounds.MinX, bounds.MaxY) *
            Direct2DCoordinateSystem.FromNative(transform);
        var determinant = localToDevice.M11 * localToDevice.M22 - localToDevice.M12 * localToDevice.M21;
        if (Math.Abs(determinant) > 1e-12 && bounds.Width > 0 && bounds.Height > 0)
        {
            var minU = double.PositiveInfinity;
            var minV = double.PositiveInfinity;
            var maxU = double.NegativeInfinity;
            var maxV = double.NegativeInfinity;
            Span<(double X, double Y)> corners =
            [
                (visible.Left, visible.Top),
                (visible.Right, visible.Top),
                (visible.Left, visible.Bottom),
                (visible.Right, visible.Bottom)
            ];
            for (var index = 0; index < corners.Length; index++)
            {
                var dx = corners[index].X - localToDevice.OffsetX;
                var dy = corners[index].Y - localToDevice.OffsetY;
                var u = (dx * localToDevice.M22 - dy * localToDevice.M21) / determinant;
                var v = (-dx * localToDevice.M12 + dy * localToDevice.M11) / determinant;
                minU = Math.Min(minU, u);
                minV = Math.Min(minV, v);
                maxU = Math.Max(maxU, u);
                maxV = Math.Max(maxV, v);
            }

            minX = Math.Clamp((int)Math.Floor(minU / bounds.Width * entry.PixelWidth), 0, entry.PixelWidth - 1);
            minY = Math.Clamp((int)Math.Floor(minV / bounds.Height * entry.PixelHeight), 0, entry.PixelHeight - 1);
            maxX = Math.Clamp((int)Math.Ceiling(maxU / bounds.Width * entry.PixelWidth), minX + 1, entry.PixelWidth);
            maxY = Math.Clamp((int)Math.Ceiling(maxV / bounds.Height * entry.PixelHeight), minY + 1, entry.PixelHeight);
        }
        else
        {
            var width = full.Right - full.Left;
            var height = full.Bottom - full.Top;
            minX = Math.Clamp((int)Math.Floor((visible.Left - full.Left) / width * entry.PixelWidth), 0, entry.PixelWidth - 1);
            minY = Math.Clamp((int)Math.Floor((visible.Top - full.Top) / height * entry.PixelHeight), 0, entry.PixelHeight - 1);
            maxX = Math.Clamp((int)Math.Ceiling((visible.Right - full.Left) / width * entry.PixelWidth), minX + 1, entry.PixelWidth);
            maxY = Math.Clamp((int)Math.Ceiling((visible.Bottom - full.Top) / height * entry.PixelHeight), minY + 1, entry.PixelHeight);
        }

        _visibleTileKeys.Clear();
        for (var row = minY / TilePixelSide; row <= (maxY - 1) / TilePixelSide; row++)
            for (var column = minX / TilePixelSide; column <= (maxX - 1) / TilePixelSide; column++)
                _visibleTileKeys.Add(new Direct2DOleBitmapCache.TileKey(column, row));
        return _visibleTileKeys;
    }

    private static bool ContainsAllTiles(
        Direct2DOleBitmapCache.Entry entry,
        IReadOnlySet<Direct2DOleBitmapCache.TileKey> tiles)
    {
        foreach (var key in tiles)
        {
            if (!entry.Tiles.ContainsKey(key))
                return false;
        }

        return true;
    }

    private static RawRectF CreateTileLocalDestination(
        CadRectD bounds,
        Direct2DOleBitmapCache.Entry entry,
        Direct2DOleBitmapCache.TileKey key)
    {
        var x = key.Column * TilePixelSide;
        var y = key.Row * TilePixelSide;
        var width = Math.Min(TilePixelSide, entry.PixelWidth - x);
        var height = Math.Min(TilePixelSide, entry.PixelHeight - y);
        return new RawRectF(
            (float)(x / (double)entry.PixelWidth * bounds.Width),
            (float)(y / (double)entry.PixelHeight * bounds.Height),
            (float)((x + width) / (double)entry.PixelWidth * bounds.Width),
            (float)((y + height) / (double)entry.PixelHeight * bounds.Height));
    }

    private static RawRectF IntersectRects(RawRectF left, RawRectF right)
    {
        return new RawRectF(
            MathF.Max(left.Left, right.Left),
            MathF.Max(left.Top, right.Top),
            MathF.Min(left.Right, right.Right),
            MathF.Min(left.Bottom, right.Bottom));
    }

    private static bool IsValidDrawData(CadOleRenderData? data)
    {
        return data is not null && data.PixelWidth > 0 && data.PixelHeight > 0 &&
               data.Stride >= data.PixelWidth * 4 && data.Pixels.Length >= data.Stride * data.PixelHeight;
    }

    private static ID2D1Bitmap CreateBitmap(ID2D1DeviceContext context, CadOleRenderData data)
    {
        var handle = GCHandle.Alloc(data.Pixels, GCHandleType.Pinned);
        try
        {
            return context.CreateBitmap(
                new SizeI(data.PixelWidth, data.PixelHeight),
                handle.AddrOfPinnedObject(),
                (uint)data.Stride,
                new BitmapProperties1
                {
                    PixelFormat = new PixelFormat(DXGIFormat.B8G8R8A8_UNorm, AlphaMode.Ignore),
                    DpiX = 96.0f,
                    DpiY = 96.0f,
                    BitmapOptions = BitmapOptions.None
                });
        }
        finally
        {
            handle.Free();
        }
    }

    private static Matrix3x2 CreateViewportTransform(CadViewport viewport)
    {
        return Matrix3x2.CreateScale((float)viewport.Zoom, (float)-viewport.Zoom) *
               Matrix3x2.CreateTranslation((float)viewport.Offset.X, (float)viewport.Offset.Y);
    }

    private static float ToOpacity(double opacity)
    {
        return double.IsFinite(opacity) ? (float)Math.Clamp(opacity, 0.0, 1.0) : 1.0f;
    }

    private static CadColor ResolveLayerColor(CadDocument document, LayerId layerId)
    {
        return document.TryGetLayer(layerId, out var layer) && layer is not null
            ? layer.Color
            : CadColor.FromRgb(128, 128, 128);
    }
}
