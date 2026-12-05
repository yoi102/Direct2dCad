using System.Numerics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Direct2D.Resources;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using DXGIFormat = Vortice.DXGI.Format;

namespace Direct2dCad.Rendering.Direct2D.Scene;

/// <summary>
/// Rasterizes the static model scene into screen-density tiles. Command lists reduce CPU
/// submission cost; these tiles additionally avoid repeating the same GPU raster work.
/// </summary>
internal sealed class Direct2DSceneTileCache : IDisposable
{
    private const int MinimumEntityCount = 1024;
    private const int TilePixelSize = 512;
    private const int TileGutterPixels = 1;
    // Tile memory is bounded globally (CacheBudgetBytes and the render budget); more profiles only let
    // more scales stand in for each other during zoom gestures.
    private const int MaximumProfiles = 8;
    private const int MaximumTilesPerProfile = 64;
    internal const long CacheBudgetBytes = 128L * 1024 * 1024;
    private const int MaximumFailedTilesPerProfile = 64;
    // A tile build fails either because its content cannot be recorded (permanent) or because the
    // command-list chunks it replays are not ready yet (transient, e.g. right after a large zoom), and
    // the failure site cannot tell them apart. Blacklisting outright turns the transient case into a
    // permanent one and leaves the view on per-entity submission. Failures therefore back off
    // exponentially (8, 16, ... 512 build steps) and only become permanent after the last retry.
    private const int FailedTileRetryGenerations = 8;
    private const int MaximumFailedTileRetries = 8;
    private const int MaximumFailedTileBackoffShift = 6;
    private const double MaximumFallbackZoomRatio = 2.0;
    private const double MinimumCoverageForPartialReplay = 0.25;
    // Query and invalidate a conservative painted fringe, including miter joins.
    // Allow ordinary CAD line weights up to half a tile; very large strokes still
    // use the immediate path to avoid excessive candidate/invalidation regions.
    private const double MaximumCachedStrokeExtentPixels = TilePixelSize / 2.0;
    private const double MaximumStrokeExtentMultiplier = 5.0;
    // Selection and move-preview highlights are a few pixels wide; allow generously for their joins.
    private const double HighlightExtentPixels = 32.0;

    private readonly Direct2DResourceCache _resourceCache;
    private readonly Direct2DRenderStatisticsCollector _statistics;
    private readonly Dictionary<TileProfileKey, TileProfile> _profiles = [];
    private readonly Dictionary<EntityId, EntitySnapshot> _entitySnapshots = [];
    private readonly List<TileCoordinate> _requiredTiles = new(16);
    private readonly List<TileCoordinate> _availableTiles = new(16);
    private readonly List<TileCoordinate> _candidateRequiredTiles = new(16);
    private readonly List<TileCoordinate> _candidateAvailableTiles = new(16);
    private readonly List<CadRectD> _missingWorldBounds = new(4);
    private readonly List<TileProfile> _candidateProfiles = new(MaximumProfiles);
    private readonly CacheEvictionQueue<(TileProfile Profile, TileCoordinate Coordinate)> _evictionCandidates = new();
    private readonly HashSet<TileCoordinate> _protectedTiles = [];
    private readonly List<CadRectD> _exclusionRegions = [];
    // What the tiles of this document were drawn with; see Direct2DContentSettings.
    private Direct2DContentSettings? _contentSettings;
    private readonly List<CadRectD> _redrawWorldBounds = [];
    private readonly List<CadRectD> _tileCuts = [];
    private readonly List<CadRectD> _tilePieces = [];
    private readonly List<CadRectD> _subtractionScratch = [];
    // Tiles the current view needs (visible plus the prefetch ring). Allowance trimming keeps them so it
    // never evicts what preparation would immediately build again.
    private readonly HashSet<TileCoordinate> _currentViewTiles = [];
    private TileProfile? _currentViewProfile;
    // The same for the current view's pixel-aligned profile (see TileProfileKey.CreateAligned).
    private readonly HashSet<TileCoordinate> _currentAlignedTiles = [];
    private TileProfile? _currentAlignedProfile;
    // The zoom step's tiles for the prepared view are all built; aligned ones may follow.
    private bool _stepProfileComplete;
    // The aligned tiles cover the prepared view; the step profile then keeps only its visible tiles (see Prepare).
    private bool _alignedProfileComplete;
    internal bool IsAlignedProfileComplete => _alignedProfileComplete;
    // Aligned profiles belong to one view each; keep the current one and the one before it.
    private const int MaximumAlignedProfiles = 2;
    private readonly HashSet<BlockId> _affectedBlocks = [];
    private readonly HashSet<BlockId> _visitedBlocks = [];
    private readonly Queue<BlockId> _pendingBlocks = [];
    private CadDocument? _document;
    private long _usageStamp;
    private long _frameStartStamp;
    private bool _disposed;

    public Direct2DSceneTileCache(
        Direct2DResourceCache resourceCache,
        Direct2DRenderStatisticsCollector statistics)
    {
        _resourceCache = resourceCache ??
                         throw new ArgumentNullException(nameof(resourceCache));
        _statistics = statistics ??
                      throw new ArgumentNullException(nameof(statistics));
    }

    public long EstimatedBytes
    {
        get
        {
            long bytes = 0;
            foreach (var profile in _profiles.Values)
                bytes += profile.EstimatedBytes;
            return bytes;
        }
    }
    internal int LastInvalidatedTileCount { get; private set; }

    public bool Prepare(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        int estimatedRenderWork,
        Func<ID2D1DeviceContext, CadDocument, CadViewport, CadRenderOptions, bool> drawScene,
        bool buildStep)
    {
        ThrowIfDisposed();
        EnsureDocument(document);
        if (!CanUse(options, estimatedRenderWork, viewport.Zoom))
        {
            // A layout tab or a tiny drawing: no tiles serve this view, so none of the last view's stay protected.
            ForgetAlignedProfile();
            return false;
        }

        var key = TileProfileKey.Create(options, viewport.Zoom);
        _stepProfileComplete = false;
        var alignedKey = TileProfileKey.CreateAligned(options, viewport, ImageSourceDirect2DResource.GetPixelScale(context));
        if (_alignedProfileComplete && !alignedKey.Equals(key) &&
            _currentAlignedProfile is { } aligned && aligned.Key.Equals(alignedKey))
        {
            // The view is drawn from its own aligned tiles. The step's stay as the stand-in for the next gesture,
            // but only its visible ones are kept: requiring the prefetch ring too had budget trimming take it,
            // the step turn pending, the aligned tiles lose their protection and both be rebuilt in turn.
            if (_profiles.TryGetValue(key, out var step))
            {
                FillVisibleTiles(viewport, options.DirtyWorldBounds, step.Zoom, step.Origin, includePrefetchRing: false, _requiredTiles);
                _currentViewProfile = step;
                _currentViewTiles.Clear();
                _currentViewTiles.UnionWith(_requiredTiles);
            }
            _stepProfileComplete = true;
            return false;
        }

        if (!buildStep && !_profiles.ContainsKey(key))
        {
            ForgetAlignedProfile();
            return true;
        }

        // The zoom step's tiles, shared by every nearby zoom so a gesture keeps reusing them. The view's own
        // pixel grid follows in PrepareAligned, once the chunks those tiles replay are recorded.
        if (PrepareProfile(context, document, viewport, options, key, includePrefetchRing: true,
                drawScene, buildStep, _currentViewTiles, ref _currentViewProfile))
        {
            // The previous view's aligned tiles are no longer what this view needs.
            ForgetAlignedProfile();
            return true;
        }

        _stepProfileComplete = true;
        return false;
    }

    /// <summary>
    /// Builds the current view's pixel-aligned tiles (see <see cref="TileProfileKey.CreateAligned"/>) once its zoom
    /// step's tiles are complete: drawn back 1:1 instead of resampled. Call it after the chunks, so these tiles
    /// replay recordings instead of drawing every entity.
    /// </summary>
    public bool PrepareAligned(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        int estimatedRenderWork,
        Func<ID2D1DeviceContext, CadDocument, CadViewport, CadRenderOptions, bool> drawScene,
        bool buildStep)
    {
        ThrowIfDisposed();
        EnsureDocument(document);
        if (!_stepProfileComplete || !CanUse(options, estimatedRenderWork, viewport.Zoom))
            return false;

        var key = TileProfileKey.Create(options, viewport.Zoom);
        var alignedKey = TileProfileKey.CreateAligned(options, viewport, ImageSourceDirect2DResource.GetPixelScale(context));
        if (alignedKey.Equals(key))
        {
            ForgetAlignedProfile();
            return false;
        }
        if (!buildStep && !_profiles.ContainsKey(alignedKey))
            return true;
        var pending = PrepareProfile(context, document, viewport, options, alignedKey, includePrefetchRing: false,
            drawScene, buildStep, _currentAlignedTiles, ref _currentAlignedProfile);
        _alignedProfileComplete = !pending;
        return pending;
    }

    private void ForgetAlignedProfile()
    {
        _currentAlignedProfile = null;
        _currentAlignedTiles.Clear();
        _alignedProfileComplete = false;
    }

    private bool PrepareProfile(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        TileProfileKey key,
        bool includePrefetchRing,
        Func<ID2D1DeviceContext, CadDocument, CadViewport, CadRenderOptions, bool> drawScene,
        bool buildStep,
        HashSet<TileCoordinate> currentTiles,
        ref TileProfile? currentProfile)
    {
        if (!_profiles.TryGetValue(key, out var profile))
        {
            profile = new TileProfile(key);
            _profiles.Add(key, profile);
            TrimProfiles(key);
        }

        profile.LastUsed = ++_usageStamp;
        FillVisibleTiles(viewport, options.DirtyWorldBounds, profile.Zoom, profile.Origin, includePrefetchRing, _requiredTiles);
        currentProfile = profile;
        currentTiles.Clear();
        currentTiles.UnionWith(_requiredTiles);
        // Frames advance the backoff too: once only suppressed tiles remain nothing schedules build
        // steps, and the retry must still come round as the user keeps working.
        profile.BeginBuildStep();
        if (!buildStep)
            return HasPendingTiles(profile, _requiredTiles);

        foreach (var tileKey in _requiredTiles)
        {
            if (profile.Tiles.ContainsKey(tileKey) || profile.IsFailedTileSuppressed(tileKey))
                continue;

            var tile = BuildTile(
                context,
                document,
                profile,
                tileKey,
                options,
                drawScene);
            if (tile is null)
            {
                profile.RecordFailedTile(tileKey);
                profile.TrimFailedTiles(MaximumFailedTilesPerProfile);
            }
            else
            {
                tile.LastUsed = ++_usageStamp;
                profile.Tiles.Add(tileKey, tile);
                profile.TrimTiles(MaximumTilesPerProfile, _requiredTiles);
                TrimTilesGlobally(profile, _requiredTiles);
                _statistics.RecordTileBuild();
            }
            break;
        }

        return HasPendingTiles(profile, _requiredTiles);
    }

    internal bool CanDrawCompletely(CadViewport viewport, CadRenderOptions options)
    {
        ThrowIfDisposed();
        if (_document is null) return false;
        if (options.ActiveLayoutId is not null || options.HiddenEntityIds.Count > 0 ||
            !IsStrokeExtentCacheSafe(options, viewport.Zoom))
            return false;
        return TryResolveDrawableProfile(TileProfileKey.Create(options, viewport.Zoom),
            viewport, options.DirtyWorldBounds, options.AllowApproximateTileScaleFallback,
            out _, out var required, out var available) && available.Count == required.Count;
    }

    /// <summary>
    /// Draws the cached tiles covering the view and reports the regions the caller must draw itself:
    /// whole tiles that are not built (<paramref name="missingWorldBounds"/>), and small regions around
    /// <paramref name="excludedWorldBounds"/> cut out of built tiles (<paramref name="redrawWorldBounds"/>).
    /// Tiles hold the plain scene, so content drawn differently this frame (selected, hidden or moved
    /// entities) is cut out and redrawn in place with exact draw order, while everything else still comes
    /// from tiles. All returned regions are disjoint. Hidden entities are only supported when every one of
    /// them is covered by an exclusion.
    /// </summary>
    public bool TryDraw(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<CadRectD>? excludedWorldBounds,
        out IReadOnlyList<CadRectD> missingWorldBounds,
        out IReadOnlyList<CadRectD> redrawWorldBounds,
        double highlightStrokeWidth = 0)
    {
        ThrowIfDisposed();
        missingWorldBounds = [];
        redrawWorldBounds = [];
        if (_document is null) return false;
        if (options.ActiveLayoutId is not null ||
            options.HiddenEntityIds.Count > 0 && excludedWorldBounds is null ||
            !IsStrokeExtentCacheSafe(options, viewport.Zoom))
            return false;

        var key = TileProfileKey.Create(options, viewport.Zoom);
        TileProfile profile;
        IReadOnlyList<TileCoordinate> requiredTiles;
        IReadOnlyList<TileCoordinate> availableTiles;
        if (TryResolveAlignedProfile(
                key,
                options,
                viewport,
                ImageSourceDirect2DResource.GetPixelScale(context),
                options.DirtyWorldBounds,
                out var aligned))
        {
            profile = aligned;
            requiredTiles = _requiredTiles;
            availableTiles = _availableTiles;
        }
        else if (!TryResolveDrawableProfile(
                key,
                viewport,
                options.DirtyWorldBounds,
                options.AllowApproximateTileScaleFallback,
                out profile,
                out requiredTiles,
                out availableTiles))
        {
            return false;
        }

        if (!PrepareExclusionRegions(viewport, options, excludedWorldBounds, highlightStrokeWidth) ||
            ExclusionsCoverTooMuch(viewport, options.DirtyWorldBounds))
        {
            // Cutting most of the view out of its tiles and redrawing it tile by tile, entity by entity, costs
            // more than drawing it without tiles (where chunks still replay): say a selected title-block frame,
            // or hundreds of small entities scattered over the view.
            _exclusionRegions.Clear();
            return false;
        }

        _missingWorldBounds.Clear();
        _redrawWorldBounds.Clear();
        foreach (var tileKey in requiredTiles)
        {
            if (!profile.Tiles.ContainsKey(tileKey))
                _missingWorldBounds.Add(ResolveWorldBounds(tileKey, profile.Zoom, profile.Origin));
        }
        missingWorldBounds = _missingWorldBounds;
        redrawWorldBounds = _redrawWorldBounds;

        profile.LastUsed = ++_usageStamp;
        var previousTransform = context.Transform;
        context.Transform = Matrix3x2.Identity;
        var coveredTileBounds = CadRectD.Empty;
        var mergeRedrawRegions = _missingWorldBounds.Count == 0 && _exclusionRegions.Count > 0;
        try
        {
            foreach (var tileKey in availableTiles)
            {
                var tile = profile.Tiles[tileKey];
                tile.LastUsed = ++_usageStamp;
                if (mergeRedrawRegions)
                    coveredTileBounds = coveredTileBounds.IsEmpty ? tile.WorldBounds : coveredTileBounds.Union(tile.WorldBounds);

                // Cut the exclusion regions out of this tile; they are redrawn by the caller.
                _tileCuts.Clear();
                foreach (var region in _exclusionRegions)
                {
                    var cut = region.Intersection(tile.WorldBounds);
                    if (cut.Width > 0 && cut.Height > 0)
                        _tileCuts.Add(cut);
                }
                if (!mergeRedrawRegions)
                    _redrawWorldBounds.AddRange(_tileCuts);
                SubtractRectangles(tile.WorldBounds, _tileCuts, _tilePieces, _subtractionScratch);

                var topLeft = viewport.WorldToScreen(new CadPointD(tile.WorldBounds.MinX, tile.WorldBounds.MaxY));
                var size = tile.WorldBounds.Width * viewport.Zoom;
                var nominalDestination = new RawRectF(
                    (float)topLeft.X,
                    (float)topLeft.Y,
                    (float)(topLeft.X + size),
                    (float)(topLeft.Y + size));
                var gutterSize = tile.GutterDips * viewport.Zoom / profile.Zoom;
                var destination = new RawRectF(
                    (float)(topLeft.X - gutterSize),
                    (float)(topLeft.Y - gutterSize),
                    (float)(topLeft.X + size + gutterSize),
                    (float)(topLeft.Y + size + gutterSize));
                var source = new RawRectF(
                    0,
                    0,
                    (float)(TilePixelSize + tile.GutterDips * 2),
                    (float)(TilePixelSize + tile.GutterDips * 2));

                foreach (var piece in _tilePieces)
                {
                    var clip = _tileCuts.Count == 0
                        ? nominalDestination
                        : IntersectScreen(nominalDestination, ToScreenRect(viewport, piece));
                    if (clip.Right <= clip.Left || clip.Bottom <= clip.Top)
                        continue;
                    context.PushAxisAlignedClip(clip, AntialiasMode.Aliased);
                    try
                    {
                        context.DrawBitmap(
                            tile.Bitmap,
                            destination,
                            1.0f,
                            InterpolationMode.Linear,
                            source,
                            null);
                    }
                    finally
                    {
                        context.PopAxisAlignedClip();
                    }
                }
                _statistics.RecordTileReplay();
            }

            if (mergeRedrawRegions && !coveredTileBounds.IsEmpty)
            {
                foreach (var region in _exclusionRegions)
                {
                    var cut = region.Intersection(coveredTileBounds);
                    if (cut.Width > 0 && cut.Height > 0)
                        _redrawWorldBounds.Add(cut);
                }
            }
        }
        finally
        {
            context.Transform = previousTransform;
        }

        return true;
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        LastInvalidatedTileCount = 0;
        ThrowIfDisposed();
        EnsureDocument(document);
        if (_profiles.Count > 0 && !AreExistingProfileStrokeExtentsCacheSafe())
        {
            ClearProfiles();
            CaptureEntitySnapshots(document);
            return;
        }

        if (changes.AffectsDocumentStructure || changes.AffectsLayerOrder ||
            changes.AffectsViewSettings && Direct2DContentSettings.Changed(ref _contentSettings, document))
        {
            ClearProfiles();
            CaptureEntitySnapshots(document);
            return;
        }

        _affectedBlocks.Clear();
        foreach (var profile in _profiles.Values)
            profile.BeginInvalidationBatch();
        try
        {
            foreach (var change in changes.EntityChanges)
                InvalidateChangedEntity(document, change, _affectedBlocks);
            if (_affectedBlocks.Count > 0)
                InvalidateBlockInstances(document, _affectedBlocks);
        }
        finally
        {
            foreach (var profile in _profiles.Values)
                LastInvalidatedTileCount += profile.EndInvalidationBatch();
        }
    }

    public void InvalidateEntity(CadDocument document, EntityId entityId)
    {
        ThrowIfDisposed();
        EnsureDocument(document);
        _affectedBlocks.Clear();
        InvalidateChangedEntity(
            document,
            new CadEntityChange(entityId, CadEntityChangeKind.Geometry),
            _affectedBlocks);
        if (_affectedBlocks.Count > 0)
            InvalidateBlockInstances(document, _affectedBlocks);
    }

    public void RemoveEntity(EntityId entityId)
    {
        ThrowIfDisposed();
        if (!_entitySnapshots.Remove(entityId, out var previous))
            return;

        InvalidateSnapshot(previous);
    }

    public void InvalidateEntity(EntityId entityId)
    {
        ThrowIfDisposed();
        if (_entitySnapshots.TryGetValue(entityId, out var snapshot))
            InvalidateSnapshot(snapshot);
    }

    public void Clear()
    {
        ThrowIfDisposed();
        ClearProfiles();
        _document = null;
        _entitySnapshots.Clear();
    }

    private SceneTile? BuildTile(
        ID2D1DeviceContext context,
        CadDocument document,
        TileProfile profile,
        TileCoordinate tileKey,
        CadRenderOptions sourceOptions,
        Func<ID2D1DeviceContext, CadDocument, CadViewport, CadRenderOptions, bool> drawScene)
    {
        var zoom = profile.Zoom;
        var worldBounds = ResolveWorldBounds(tileKey, zoom, profile.Origin);
        var tileViewport = CreateTileViewport(worldBounds, zoom);
        var options = CreateTileOptions(sourceOptions, worldBounds, zoom);
        // Tiles are laid out in DIPs; the bitmap holds the target's physical pixels for those DIPs and carries
        // its DPI, so drawing it back maps one to one and the DIP source rectangles stay valid.
        var pixelScale = ImageSourceDirect2DResource.GetPixelScale(context);
        var tileDpi = (float)(96.0 * pixelScale);
        // The gutter is one physical pixel, so at 125% or 150% the content still starts on the pixel grid.
        var gutterDips = TileGutterPixels / pixelScale;
        var tilePixels = ImageSourceDirect2DResource.ToPixels(TilePixelSize, pixelScale) + TileGutterPixels * 2;
        var bitmap = context.CreateBitmap(
            new SizeI(tilePixels, tilePixels),
            IntPtr.Zero,
            0,
            new BitmapProperties1
            {
                PixelFormat = new PixelFormat(
                    DXGIFormat.B8G8R8A8_UNorm,
                    Vortice.DCommon.AlphaMode.Premultiplied),
                DpiX = tileDpi,
                DpiY = tileDpi,
                BitmapOptions = BitmapOptions.Target
            });

        // GetTarget adds a reference; an undisposed wrapper keeps the target and its device alive forever.
        using var previousTarget = context.Target;
        var previousTransform = context.Transform;
        var previousAntialiasMode = context.AntialiasMode;
        var previousTextAntialiasMode = context.TextAntialiasMode;
        var previousPrimitiveBlend = context.PrimitiveBlend;
        var tileFrame = default(Direct2DCoordinateSystem.Scope);
        var isDrawing = false;
        var completed = false;
        try
        {
            context.Target = bitmap;
            // Far tiles have large translations. Keep the frame in double precision so local origins and
            // rebased chunks compose with it exactly; the native transform is the same as before.
            tileFrame = Direct2DCoordinateSystem.PushAbsolute(
                context,
                CadMatrixD.CreateScale(zoom, -zoom) *
                CadMatrixD.CreateTranslation(
                    -worldBounds.MinX * zoom + gutterDips,
                    worldBounds.MaxY * zoom + gutterDips));
            context.AntialiasMode = options.IsAntialiasingEnabled
                ? AntialiasMode.PerPrimitive
                : AntialiasMode.Aliased;
            context.TextAntialiasMode = options.IsTextAntialiasingEnabled
                ? TextAntialiasMode.Default
                : TextAntialiasMode.Aliased;
            context.PrimitiveBlend = PrimitiveBlend.SourceOver;
            context.BeginDraw();
            isDrawing = true;
            context.Clear(new Color4(0, 0, 0, 0));
            if (!drawScene(context, document, tileViewport, options))
                return null;

            var result = context.EndDraw();
            isDrawing = false;
            if (result.Failure)
                return null;

            completed = true;
            return new SceneTile(bitmap, worldBounds, gutterDips);
        }
        finally
        {
            if (isDrawing)
                context.EndDraw();
            tileFrame.Dispose();
            context.Target = previousTarget;
            context.PrimitiveBlend = previousPrimitiveBlend;
            context.TextAntialiasMode = previousTextAntialiasMode;
            context.AntialiasMode = previousAntialiasMode;
            context.Transform = previousTransform;
            if (!completed)
                bitmap.Dispose();
        }
    }

    // Tile (x, y) of a profile whose grid starts at origin covers [origin + (x, y) * size, origin + (x + 1, y + 1) * size].
    // The helpers below work in grid space, the world shifted by -origin.
    // A layout viewport shows only part of the screen: its options bound the region (null in model space).
    private static void FillVisibleTiles(
        CadViewport viewport,
        CadRectD? visibleRegion,
        double profileZoom,
        CadVectorD origin,
        bool includePrefetchRing,
        List<TileCoordinate> result)
    {
        var visible = viewport.VisibleWorldBounds;
        if (visibleRegion is { IsEmpty: false } region)
            visible = visible.Intersection(region);
        if (!visible.IsEmpty)
            visible = visible.Translate(-origin);
        FillTiles(visible, profileZoom, result);
        if (!visible.IsEmpty && profileZoom > double.Epsilon)
        {
            var worldSize = TilePixelSize / profileZoom;
            PrioritizeCenterTiles(
                result,
                visible.Center.X / worldSize,
                visible.Center.Y / worldSize);

            // Build the visible tiles first, then one bounded ring during idle
            // preparation. Small pans can reuse it without an expensive cache miss.
            var minX = FloorToInt(visible.MinX / worldSize);
            var maxX = FloorToInt(Math.BitDecrement(visible.MaxX / worldSize));
            var minY = FloorToInt(visible.MinY / worldSize);
            var maxY = FloorToInt(Math.BitDecrement(visible.MaxY / worldSize));
            var prefetchedCount = ((double)maxX - minX + 3) * ((double)maxY - minY + 3);
            if (includePrefetchRing && prefetchedCount <= MaximumTilesPerProfile &&
                minX > int.MinValue && maxX < int.MaxValue &&
                minY > int.MinValue && maxY < int.MaxValue)
            {
                for (long y = minY - 1; y <= (long)maxY + 1; y++)
                    for (long x = minX - 1; x <= (long)maxX + 1; x++)
                        if (x < minX || x > maxX || y < minY || y > maxY)
                            result.Add(new TileCoordinate((int)x, (int)y));
            }
        }
    }

    private static void FillRenderTiles(
        CadViewport viewport,
        CadRectD? renderWorldBounds,
        double profileZoom,
        CadVectorD origin,
        List<TileCoordinate> result)
    {
        var visible = viewport.VisibleWorldBounds;
        if (renderWorldBounds is { IsEmpty: false } dirty && !visible.IsEmpty)
            visible = visible.Intersection(dirty);
        if (!visible.IsEmpty)
            visible = visible.Translate(-origin);
        FillTiles(visible, profileZoom, result);
    }

    private static void FillTiles(
        CadRectD visible,
        double profileZoom,
        List<TileCoordinate> result)
    {
        result.Clear();
        if (visible.IsEmpty || profileZoom <= double.Epsilon)
            return;

        var worldSize = TilePixelSize / profileZoom;
        var minX = FloorToInt(visible.MinX / worldSize);
        var maxX = FloorToInt(Math.BitDecrement(visible.MaxX) / worldSize);
        var minY = FloorToInt(visible.MinY / worldSize);
        var maxY = FloorToInt(Math.BitDecrement(visible.MaxY) / worldSize);
        var requiredCapacity = Math.Max(1, (maxX - minX + 1) * (maxY - minY + 1));
        if (result.Capacity < requiredCapacity)
            result.Capacity = requiredCapacity;
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
                result.Add(new TileCoordinate(x, y));
        }
    }

    private static void PrioritizeCenterTiles(
        List<TileCoordinate> tiles,
        double centerX,
        double centerY)
    {
        for (var destination = 0; destination < tiles.Count - 1; destination++)
        {
            var nearest = destination;
            var nearestDistance = DistanceSquared(tiles[destination], centerX, centerY);
            for (var candidate = destination + 1; candidate < tiles.Count; candidate++)
            {
                var distance = DistanceSquared(tiles[candidate], centerX, centerY);
                if (distance >= nearestDistance)
                    continue;

                nearest = candidate;
                nearestDistance = distance;
            }

            if (nearest != destination)
                (tiles[destination], tiles[nearest]) = (tiles[nearest], tiles[destination]);
        }
    }

    private static double DistanceSquared(
        TileCoordinate tile,
        double centerX,
        double centerY)
    {
        var deltaX = tile.X + 0.5 - centerX;
        var deltaY = tile.Y + 0.5 - centerY;
        return deltaX * deltaX + deltaY * deltaY;
    }

    private static CadRectD ResolveWorldBounds(TileCoordinate coordinate, double zoom, CadVectorD origin)
    {
        var worldSize = TilePixelSize / zoom;
        var minX = origin.X + coordinate.X * worldSize;
        var minY = origin.Y + coordinate.Y * worldSize;
        return CadRectD.FromXYWH(minX, minY, worldSize, worldSize);
    }

    private static CadViewport CreateTileViewport(CadRectD worldBounds, double zoom)
    {
        var viewport = new CadViewport();
        viewport.SetSize(TilePixelSize, TilePixelSize);
        viewport.SetView(zoom, new CadPointD(
            -worldBounds.MinX * zoom,
            worldBounds.MaxY * zoom));
        return viewport;
    }

    private static CadRenderOptions CreateTileOptions(
        CadRenderOptions source,
        CadRectD worldBounds,
        double zoom) => new()
        {
            ActiveOwnerBlockId = source.ActiveOwnerBlockId,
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
            HiddenEntityIds = CadRenderOptions.NoHiddenEntities,
            DirtyWorldBounds = worldBounds.Inflate(TileGutterPixels / zoom),
            EntityBoundsQuery = source.EntityBoundsQuery,
            EntityBoundsQueryInto = source.EntityBoundsQueryInto,
            EntityBoundsCount = source.EntityBoundsCount
        };

    private bool CanUse(
        CadRenderOptions options,
        int entityCount,
        double zoom)
    {
        return options.ActiveLayoutId is null &&
               entityCount >= MinimumEntityCount &&
               IsStrokeExtentCacheSafe(options, zoom);
    }

    private bool AreExistingProfileStrokeExtentsCacheSafe()
    {
        foreach (var profile in _profiles.Values)
        {
            var key = profile.Key;
            if (!IsStrokeExtentCacheSafe(
                    key.KeepStrokeWidthScreenConstant,
                    key.Zoom,
                    BitConverter.Int64BitsToDouble(
                        key.MinimumScreenStrokeWidthBits),
                    BitConverter.Int64BitsToDouble(
                        key.EntityLineWeightWorldScaleBits)))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsStrokeExtentCacheSafe(
        CadRenderOptions options,
        double zoom)
    {
        return IsStrokeExtentCacheSafe(
            options.KeepStrokeWidthScreenConstant,
            zoom,
            options.MinimumScreenStrokeWidth,
            options.EntityLineWeightWorldScale);
    }

    private bool IsStrokeExtentCacheSafe(
        bool keepStrokeWidthScreenConstant,
        double zoom,
        double minimumScreenStrokeWidth,
        double entityLineWeightWorldScale) =>
        ResolveMaximumPaintExtentPixels(
            keepStrokeWidthScreenConstant,
            zoom,
            minimumScreenStrokeWidth,
            entityLineWeightWorldScale) <= MaximumCachedStrokeExtentPixels;

    /// <summary>How far, in pixels, any stroke in the document can paint outside its entity bounds.</summary>
    private double ResolveMaximumPaintExtentPixels(
        bool keepStrokeWidthScreenConstant,
        double zoom,
        double minimumScreenStrokeWidth,
        double entityLineWeightWorldScale)
    {
        var worldScale = double.IsFinite(entityLineWeightWorldScale) &&
                         entityLineWeightWorldScale > double.Epsilon
            ? entityLineWeightWorldScale
            : 1.0;
        var maximumStrokeWidth = Math.Max(_resourceCache.MaximumStrokeWidth, 0.0f);
        var screenStrokeWidth = keepStrokeWidthScreenConstant
            ? CadLineWeightDisplay.ToDipsSingle(maximumStrokeWidth)
            : maximumStrokeWidth * worldScale * Math.Max(zoom, double.Epsilon);
        screenStrokeWidth = Math.Max(
            screenStrokeWidth,
            Math.Max(0.0, minimumScreenStrokeWidth));
        return screenStrokeWidth * MaximumStrokeExtentMultiplier + 2.0;
    }

    private void EnsureDocument(CadDocument document)
    {
        if (ReferenceEquals(_document, document))
            return;
        ClearProfiles();
        _document = document;
        _contentSettings = Direct2DContentSettings.From(document);
        CaptureEntitySnapshots(document);
    }

    private void InvalidateChangedEntity(
        CadDocument document,
        CadEntityChange change,
        ISet<BlockId> affectedBlocks)
    {
        const CadEntityChangeKind visualChanges =
            CadEntityChangeKind.Geometry |
            CadEntityChangeKind.Appearance |
            CadEntityChangeKind.Visibility |
            CadEntityChangeKind.Layer |
            CadEntityChangeKind.Created |
            CadEntityChangeKind.Deleted |
            CadEntityChangeKind.DrawOrder |
            CadEntityChangeKind.Fill |
            CadEntityChangeKind.EmbeddedData |
            CadEntityChangeKind.Opacity |
            CadEntityChangeKind.Rotation;
        if ((change.Kind & visualChanges) == 0)
            return;

        _entitySnapshots.TryGetValue(change.EntityId, out var previous);
        var hasCurrent = document.TryGetEntity(change.EntityId, out var entity) && entity is not null;
        var current = hasCurrent
            ? CreateSnapshot(entity!)
            : default;

        if (previous.IsValid)
            InvalidateSnapshot(previous);
        if (current.IsValid)
            InvalidateSnapshot(current);

        if (previous.IsValid && !previous.OwnerBlockId.Equals(BlockId.ModelSpace))
            affectedBlocks.Add(previous.OwnerBlockId);
        if (current.IsValid && !current.OwnerBlockId.Equals(BlockId.ModelSpace))
            affectedBlocks.Add(current.OwnerBlockId);

        if (hasCurrent)
            _entitySnapshots[change.EntityId] = current;
        else
            _entitySnapshots.Remove(change.EntityId);

    }

    private void InvalidateSnapshot(EntitySnapshot snapshot)
    {
        if (!snapshot.IsValid)
            return;

        foreach (var profile in _profiles.Values)
        {
            if (!profile.Key.OwnerBlockId.Equals(snapshot.OwnerBlockId))
                continue;
            profile.Invalidate(snapshot.Bounds);
        }
    }

    private void CaptureEntitySnapshots(CadDocument document)
    {
        _entitySnapshots.Clear();
        foreach (var entity in document.Entities.Values)
        {
            _entitySnapshots[entity.Id] = new EntitySnapshot(
                entity.OwnerBlockId,
                entity.Bounds,
                Exists: true);
        }
    }

    private void InvalidateBlockInstances(
        CadDocument document,
        IReadOnlyCollection<BlockId> changedBlockIds)
    {
        _pendingBlocks.Clear();
        _visitedBlocks.Clear();
        foreach (var changedBlockId in changedBlockIds)
            _pendingBlocks.Enqueue(changedBlockId);

        while (_pendingBlocks.TryDequeue(out var changedBlockId))
        {
            if (!_visitedBlocks.Add(changedBlockId))
                continue;

            foreach (var referenceId in document.GetBlockReferenceIds(changedBlockId))
            {
                if (!document.TryGetEntity(referenceId, out var entity) ||
                    entity is not CadBlockReference reference)
                {
                    continue;
                }

                _entitySnapshots.TryGetValue(reference.Id, out var previous);
                var current = CreateSnapshot(reference);
                if (previous.IsValid)
                    InvalidateSnapshot(previous);
                InvalidateSnapshot(current);
                _entitySnapshots[reference.Id] = current;

                if (!reference.OwnerBlockId.Equals(BlockId.ModelSpace))
                    _pendingBlocks.Enqueue(reference.OwnerBlockId);
            }
        }
    }

    /// <summary>
    /// The current view's pixel-aligned profile, when it lacks at most one of the tiles this frame needs: its
    /// tiles draw back 1:1, and the one it lacks (a pan just exposed it) is drawn directly, sharp too. Fills
    /// <see cref="_requiredTiles"/> and <see cref="_availableTiles"/>. Otherwise the zoom step's tiles stand in,
    /// resampled.
    /// </summary>
    private bool TryResolveAlignedProfile(
        TileProfileKey stepKey,
        CadRenderOptions options,
        CadViewport viewport,
        double pixelScale,
        CadRectD? renderWorldBounds,
        out TileProfile profile)
    {
        profile = null!;
        var alignedKey = TileProfileKey.CreateAligned(options, viewport, pixelScale);
        if (alignedKey.Equals(stepKey) ||
            !_profiles.TryGetValue(alignedKey, out var aligned) ||
            aligned.Tiles.Count == 0)
            return false;

        FillRenderTiles(viewport, renderWorldBounds, aligned.Zoom, aligned.Origin, _requiredTiles);
        if (_requiredTiles.Count == 0)
            return false;
        _availableTiles.Clear();
        foreach (var tileKey in _requiredTiles)
        {
            if (aligned.Tiles.ContainsKey(tileKey))
                _availableTiles.Add(tileKey);
        }
        // At most one tile missing (a strip a pan just exposed): it is drawn directly from its chunks. With
        // more, drawing them entity by entity costs more than the step's resampled tiles until they are built.
        if (_requiredTiles.Count - _availableTiles.Count > MaximumMissingAlignedTiles)
            return false;

        profile = aligned;
        return true;
    }

    private const int MaximumMissingAlignedTiles = 1;

    private bool TryResolveDrawableProfile(
        TileProfileKey requestedKey,
        CadViewport viewport,
        CadRectD? renderWorldBounds,
        bool allowApproximateTileScaleFallback,
        out TileProfile profile,
        out IReadOnlyList<TileCoordinate> requiredTiles,
        out IReadOnlyList<TileCoordinate> availableTiles)
    {
        // A complete exact profile wins outright. Otherwise use whichever profile covers most of the view
        // (exact first, then the nearest scales); the caller draws the uncovered tiles directly, which never
        // costs more than drawing the whole view directly. During a zoom gesture this keeps resampled tiles
        // on screen while the new scale's tiles are still being built.
        FillCandidateProfiles(requestedKey, viewport.Zoom, allowApproximateTileScaleFallback);
        TileProfile? best = null;
        var bestCoverage = 0.0;
        foreach (var candidate in _candidateProfiles)
        {
            FillRenderTiles(viewport, renderWorldBounds, candidate.Zoom, candidate.Origin, _candidateRequiredTiles);
            _candidateAvailableTiles.Clear();
            foreach (var tileKey in _candidateRequiredTiles)
            {
                if (candidate.Tiles.ContainsKey(tileKey))
                    _candidateAvailableTiles.Add(tileKey);
            }

            if (_candidateAvailableTiles.Count == 0)
                continue;

            var coverage = (double)_candidateAvailableTiles.Count / _candidateRequiredTiles.Count;
            if (coverage <= bestCoverage)
                continue;
            best = candidate;
            bestCoverage = coverage;
            _requiredTiles.Clear();
            _requiredTiles.AddRange(_candidateRequiredTiles);
            _availableTiles.Clear();
            _availableTiles.AddRange(_candidateAvailableTiles);
            if (coverage >= 1.0 && candidate.Key.Equals(requestedKey))
                break;
        }

        if (best is null || bestCoverage < MinimumCoverageForPartialReplay)
        {
            profile = null!;
            requiredTiles = [];
            availableTiles = [];
            return false;
        }

        profile = best;
        requiredTiles = _requiredTiles;
        availableTiles = _availableTiles;
        return true;
    }

    private void FillCandidateProfiles(
        TileProfileKey requestedKey,
        double zoom,
        bool allowApproximateTileScaleFallback)
    {
        _candidateProfiles.Clear();
        _profiles.TryGetValue(requestedKey, out var exact);
        if (exact is { Tiles.Count: > 0 })
            _candidateProfiles.Add(exact);

        if (!allowApproximateTileScaleFallback)
            return;

        var fallbackStart = _candidateProfiles.Count;
        foreach (var candidate in _profiles.Values)
        {
            if (ReferenceEquals(candidate, exact) ||
                candidate.Tiles.Count == 0 ||
                !candidate.Key.IsCompatibleWith(requestedKey) ||
                ResolveZoomRatio(candidate.Zoom, zoom) > MaximumFallbackZoomRatio)
            {
                continue;
            }

            var candidateDistance = ResolveProfileDistance(candidate.Zoom, zoom);
            var insertIndex = _candidateProfiles.Count;
            while (insertIndex > fallbackStart &&
                   ResolveProfileDistance(_candidateProfiles[insertIndex - 1].Zoom, zoom) > candidateDistance)
            {
                insertIndex--;
            }
            _candidateProfiles.Insert(insertIndex, candidate);
        }
    }

    private static bool HasPendingTiles(
        TileProfile profile,
        IReadOnlyList<TileCoordinate> requiredTiles)
    {
        foreach (var tileKey in requiredTiles)
        {
            if (!profile.Tiles.ContainsKey(tileKey) && !profile.IsFailedTileSuppressed(tileKey))
                return true;
        }

        return false;
    }

    private static double ResolveProfileDistance(double profileZoom, double requestedZoom) =>
        Math.Abs(Math.Log2(profileZoom / Math.Max(requestedZoom, 1e-9)));

    private static double ResolveZoomRatio(double left, double right) =>
        Math.Max(left, right) / Math.Max(Math.Min(left, right), 1e-9);

    private static EntitySnapshot CreateSnapshot(CadEntity entity) => new(
        entity.OwnerBlockId,
        entity.Bounds,
        Exists: true);

    private void TrimTilesGlobally(
        TileProfile protectedProfile,
        IReadOnlyCollection<TileCoordinate> protectedTiles)
    {
        var overflowBytes = EstimatedBytes - CacheBudgetBytes;
        if (overflowBytes <= 0)
            return;

        try
        {
            _protectedTiles.UnionWith(protectedTiles);
            foreach (var profile in _profiles.Values)
                foreach (var pair in profile.Tiles)
                {
                    // The current view's tiles in both its profiles stay: the zoom step's stand in until the
                    // aligned ones are complete.
                    if ((!ReferenceEquals(profile, protectedProfile) || !_protectedTiles.Contains(pair.Key)) &&
                        !IsCurrentViewTile(profile, pair.Key))
                        _evictionCandidates.Add((profile, pair.Key), pair.Value.LastUsed);
                }

            while (overflowBytes > 0 && _evictionCandidates.TryTake(out var candidate))
            {
                overflowBytes -= candidate.Profile.Tiles[candidate.Coordinate].EstimatedBytes;
                candidate.Profile.RemoveTile(candidate.Coordinate);
                _statistics.RecordGpuCacheEviction();
            }
        }
        finally
        {
            _evictionCandidates.Clear();
            _protectedTiles.Clear();
        }
    }

    /// <summary>
    /// Turns excluded entity bounds into disjoint, pixel-aligned redraw regions: each is padded by the
    /// furthest a stroke or highlight can paint, snapped outwards to whole pixels so tile pieces and
    /// redrawn regions meet exactly, and merged with overlapping regions so nothing is drawn twice.
    /// </summary>
    /// <returns>False when there are more than <see cref="MaximumExclusionRegions"/> separate regions.</returns>
    private bool PrepareExclusionRegions(
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<CadRectD>? excludedWorldBounds,
        double highlightStrokeWidth)
    {
        _exclusionRegions.Clear();
        if (excludedWorldBounds is not { Count: > 0 })
            return true;

        var paddingPixels = ResolveMaximumPaintExtentPixels(
            options.KeepStrokeWidthScreenConstant,
            viewport.Zoom,
            options.MinimumScreenStrokeWidth,
            options.EntityLineWeightWorldScale) +
            Math.Max(HighlightExtentPixels, ResolveHighlightExtentPixels(highlightStrokeWidth));
        var padding = paddingPixels / Math.Max(viewport.Zoom, double.Epsilon);
        // Thin regions that cross (the strips of a frame, a horizontal and a vertical line) are kept apart
        // first, so the empty area between them stays on tiles. Crossing regions cut each other into pieces,
        // though: a selected grid of lines makes hundreds. Merging every overlap into its bounding box then
        // still gives a few regions where keeping them apart gave too many.
        return TryCollectExclusionRegions(viewport, excludedWorldBounds, padding, mergeEveryOverlap: false) ||
               TryCollectExclusionRegions(viewport, excludedWorldBounds, padding, mergeEveryOverlap: true);
    }

    private bool TryCollectExclusionRegions(
        CadViewport viewport,
        IReadOnlyList<CadRectD> excludedWorldBounds,
        double padding,
        bool mergeEveryOverlap)
    {
        _exclusionRegions.Clear();
        var visible = viewport.VisibleWorldBounds;
        foreach (var bounds in excludedWorldBounds)
        {
            if (bounds.IsEmpty)
                continue;
            var region = SnapOutwardToPixels(viewport, bounds.Inflate(padding));
            if (region.IsEmpty || !region.Intersects(visible))
                continue;

            bool merged;
            do
            {
                merged = false;
                for (var index = _exclusionRegions.Count - 1; index >= 0; index--)
                {
                    var existing = _exclusionRegions[index];
                    if (mergeEveryOverlap)
                    {
                        if (!existing.Intersects(region))
                            continue;
                    }
                    else
                    {
                        var overlap = existing.Intersection(region);
                        if (!(overlap.Width > 0) || !(overlap.Height > 0))
                            continue;
                        // Two regions whose bounding box is mostly neither of them stay apart.
                        var union = region.Union(existing);
                        var combinedArea = region.Width * region.Height + existing.Width * existing.Height;
                        if (union.Width * union.Height > combinedArea * MaximumMergedRegionGrowth)
                            continue;
                    }

                    region = region.Union(existing);
                    _exclusionRegions.RemoveAt(index);
                    merged = true;
                }
            }
            while (merged);

            if (mergeEveryOverlap)
            {
                _exclusionRegions.Add(region);
                // Each region is cut from every tile it touches and redrawn with a query of its own:
                // many scattered selections cost more than drawing the view without tiles.
                if (_exclusionRegions.Count > MaximumExclusionRegions)
                    return false;
                continue;
            }

            // What still overlaps (perpendicular frame strips meeting at a corner) is cut out of the new
            // region, so every pixel is redrawn once and the regions stay disjoint.
            SubtractRectangles(region, _exclusionRegions, _tilePieces, _subtractionScratch);
            foreach (var piece in _tilePieces)
            {
                _exclusionRegions.Add(piece);
                if (_exclusionRegions.Count > MaximumExclusionRegions)
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// How much larger than the two regions together their bounding box may be for them to merge into it.
    /// </summary>
    private const double MaximumMergedRegionGrowth = 1.5;

    private const int MaximumExclusionRegions = 32;

    /// <summary>
    /// How far a highlight or preview stroke of <paramref name="strokeWidth"/> pixels can paint past the
    /// entity's bounds, joins included. The user can set a wide selection stroke.
    /// </summary>
    private static double ResolveHighlightExtentPixels(double strokeWidth) =>
        double.IsFinite(strokeWidth) && strokeWidth > 0 ? strokeWidth * MaximumStrokeExtentMultiplier + 2 : 0;

    /// <summary>
    /// Beyond this share of the view, the cut-out regions are better drawn without tiles: each region is
    /// redrawn per tile, entity by entity, while the uncached path can still replay chunks.
    /// </summary>
    private const double MaximumExclusionCoverage = 0.5;

    private bool ExclusionsCoverTooMuch(CadViewport viewport, CadRectD? dirtyWorldBounds)
    {
        if (_exclusionRegions.Count == 0)
            return false;
        var visible = viewport.VisibleWorldBounds;
        var viewArea = visible.Width * visible.Height;
        if (!(viewArea > 0))
            return false;
        var drawn = dirtyWorldBounds is { IsEmpty: false } dirty ? visible.Intersection(dirty) : visible;
        if (drawn.IsEmpty)
            return false;
        double covered = 0;
        foreach (var region in _exclusionRegions)
        {
            var part = region.Intersection(drawn);
            if (!part.IsEmpty)
                covered += part.Width * part.Height;
        }
        // Measured against the whole view: a small dirty rectangle around a selection stays on the tile
        // path, where only the few entities inside it are drawn.
        return covered > viewArea * MaximumExclusionCoverage;
    }

    private static CadRectD SnapOutwardToPixels(CadViewport viewport, CadRectD bounds)
    {
        var first = viewport.WorldToScreen(new CadPointD(bounds.MinX, bounds.MaxY));
        var second = viewport.WorldToScreen(new CadPointD(bounds.MaxX, bounds.MinY));
        if (!double.IsFinite(first.X) || !double.IsFinite(first.Y) ||
            !double.IsFinite(second.X) || !double.IsFinite(second.Y))
            return CadRectD.Empty;
        var topLeft = viewport.ScreenToWorld(new CadPointD(
            Math.Floor(Math.Min(first.X, second.X)), Math.Floor(Math.Min(first.Y, second.Y))));
        var bottomRight = viewport.ScreenToWorld(new CadPointD(
            Math.Ceiling(Math.Max(first.X, second.X)), Math.Ceiling(Math.Max(first.Y, second.Y))));
        return new CadRectD(
            Math.Min(topLeft.X, bottomRight.X),
            Math.Min(topLeft.Y, bottomRight.Y),
            Math.Max(topLeft.X, bottomRight.X),
            Math.Max(topLeft.Y, bottomRight.Y));
    }

    /// <summary>Splits <paramref name="source"/> minus every cut into disjoint rectangles.</summary>
    private static void SubtractRectangles(
        CadRectD source,
        List<CadRectD> cuts,
        List<CadRectD> result,
        List<CadRectD> scratch)
    {
        result.Clear();
        result.Add(source);
        foreach (var cut in cuts)
        {
            scratch.Clear();
            foreach (var piece in result)
            {
                var overlap = piece.Intersection(cut);
                if (overlap.Width <= 0 || overlap.Height <= 0)
                {
                    scratch.Add(piece);
                    continue;
                }

                AddIfNotEmpty(scratch, new CadRectD(piece.MinX, piece.MinY, piece.MaxX, overlap.MinY));
                AddIfNotEmpty(scratch, new CadRectD(piece.MinX, overlap.MaxY, piece.MaxX, piece.MaxY));
                AddIfNotEmpty(scratch, new CadRectD(piece.MinX, overlap.MinY, overlap.MinX, overlap.MaxY));
                AddIfNotEmpty(scratch, new CadRectD(overlap.MaxX, overlap.MinY, piece.MaxX, overlap.MaxY));
            }

            result.Clear();
            result.AddRange(scratch);
        }

        static void AddIfNotEmpty(List<CadRectD> target, CadRectD rectangle)
        {
            if (rectangle.Width > 0 && rectangle.Height > 0)
                target.Add(rectangle);
        }
    }

    private static RawRectF ToScreenRect(CadViewport viewport, CadRectD bounds)
    {
        var topLeft = viewport.WorldToScreen(new CadPointD(bounds.MinX, bounds.MaxY));
        var bottomRight = viewport.WorldToScreen(new CadPointD(bounds.MaxX, bounds.MinY));
        return new RawRectF((float)topLeft.X, (float)topLeft.Y, (float)bottomRight.X, (float)bottomRight.Y);
    }

    private static RawRectF IntersectScreen(RawRectF first, RawRectF second) => new(
        Math.Max(first.Left, second.Left),
        Math.Max(first.Top, second.Top),
        Math.Min(first.Right, second.Right),
        Math.Min(first.Bottom, second.Bottom));

    internal void MarkFrameStart() => _frameStartStamp = _usageStamp;

    private bool IsCurrentViewTile(TileProfile profile, TileCoordinate coordinate) =>
        ReferenceEquals(profile, _currentViewProfile) && _currentViewTiles.Contains(coordinate) ||
        ReferenceEquals(profile, _currentAlignedProfile) && _currentAlignedTiles.Contains(coordinate);

    /// <summary>
    /// Evicts least recently used tiles until <paramref name="bytesToFree"/> bytes are released. Unless
    /// <paramref name="includeCurrentView"/> is set, tiles drawn or built since the frame began and tiles
    /// the current view needs are kept. Returns the bytes released.
    /// </summary>
    internal long TrimLeastRecentlyUsed(long bytesToFree, bool includeCurrentView)
    {
        if (bytesToFree <= 0)
            return 0;

        var freed = 0L;
        try
        {
            foreach (var profile in _profiles.Values)
                foreach (var pair in profile.Tiles)
                {
                    if (includeCurrentView ||
                        pair.Value.LastUsed <= _frameStartStamp &&
                        !IsCurrentViewTile(profile, pair.Key))
                        _evictionCandidates.Add((profile, pair.Key), pair.Value.LastUsed);
                }

            while (freed < bytesToFree && _evictionCandidates.TryTake(out var candidate))
            {
                freed += candidate.Profile.Tiles[candidate.Coordinate].EstimatedBytes;
                candidate.Profile.RemoveTile(candidate.Coordinate);
                _statistics.RecordGpuCacheEviction();
            }
        }
        finally
        {
            _evictionCandidates.Clear();
        }

        return freed;
    }

    /// <summary>
    /// Drops the profile with the fewest tiles (the least recently used among equals). A zoom gesture
    /// creates a sparse profile per step; keeping the well-built ones lets them stand in at nearby scales.
    /// </summary>
    private void TrimProfiles(TileProfileKey currentKey)
    {
        // An aligned profile serves one view; drop the oldest beyond the last few.
        while (CountAlignedProfiles() > MaximumAlignedProfiles)
        {
            TileProfile? oldest = null;
            foreach (var pair in _profiles)
            {
                if (pair.Key.IsAligned && !IsProtectedProfile(pair.Key, pair.Value, currentKey) &&
                    (oldest is null || pair.Value.LastUsed < oldest.LastUsed))
                    oldest = pair.Value;
            }
            if (oldest is null)
                break;
            RemoveProfile(oldest);
        }

        while (_profiles.Count > MaximumProfiles)
        {
            TileProfile? victim = null;
            foreach (var pair in _profiles)
            {
                if (IsProtectedProfile(pair.Key, pair.Value, currentKey))
                    continue;
                if (victim is null ||
                    pair.Value.Tiles.Count < victim.Tiles.Count ||
                    pair.Value.Tiles.Count == victim.Tiles.Count && pair.Value.LastUsed < victim.LastUsed)
                    victim = pair.Value;
            }
            if (victim is null)
                break;
            RemoveProfile(victim);
        }
    }

    private bool IsProtectedProfile(TileProfileKey key, TileProfile profile, TileProfileKey currentKey) =>
        key.Equals(currentKey) ||
        ReferenceEquals(profile, _currentViewProfile) ||
        ReferenceEquals(profile, _currentAlignedProfile);

    private int CountAlignedProfiles()
    {
        var count = 0;
        foreach (var key in _profiles.Keys)
            if (key.IsAligned)
                count++;
        return count;
    }

    private void RemoveProfile(TileProfile profile)
    {
        profile.Dispose();
        _profiles.Remove(profile.Key);
    }

    private void ClearProfiles()
    {
        foreach (var profile in _profiles.Values)
            profile.Dispose();
        _profiles.Clear();
        _currentViewProfile = null;
        _currentViewTiles.Clear();
        _currentAlignedProfile = null;
        _currentAlignedTiles.Clear();
        _stepProfileComplete = false;
        _alignedProfileComplete = false;
    }

    private static int FloorToInt(double value)
    {
        if (!double.IsFinite(value))
            return 0;
        return (int)Math.Clamp(Math.Floor(value), int.MinValue, int.MaxValue);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        ClearProfiles();
        _document = null;
        _entitySnapshots.Clear();
        _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DSceneTileCache));
    }

    private readonly record struct TileCoordinate(int X, int Y);

    private readonly record struct EntitySnapshot(
        BlockId OwnerBlockId,
        CadRectD Bounds,
        bool Exists)
    {
        public bool IsValid => Exists && !Bounds.IsEmpty;
    }

    private readonly record struct FailedTile(long Generation, int Retries);

    private readonly record struct TileProfileKey(
        BlockId OwnerBlockId,
        long ZoomBits,
        long GridOriginXBits,
        long GridOriginYBits,
        bool IsAligned,
        bool IsAntialiasingEnabled,
        bool IsTextAntialiasingEnabled,
        bool EnableGeometryRealizations,
        long TransformScaleMultiplierBits,
        bool IsLevelOfDetailEnabled,
        bool KeepStrokeWidthScreenConstant,
        long MinimumScreenStrokeWidthBits,
        long EntityLineWeightWorldScaleBits,
        // What inverted text knocks out in: a layout's paper colour, which can change while its tiles are kept.
        CadColor? BackgroundColorOverride)
    {
        public double Zoom => BitConverter.Int64BitsToDouble(ZoomBits);
        public CadVectorD Origin => new(
            BitConverter.Int64BitsToDouble(GridOriginXBits),
            BitConverter.Int64BitsToDouble(GridOriginYBits));

        public static TileProfileKey Create(CadRenderOptions options, double zoom)
        {
            var quantizedZoom = Direct2DRenderScaleBucket.Quantize(zoom);
            return new TileProfileKey(
                options.ActiveOwnerBlockId,
                BitConverter.DoubleToInt64Bits(quantizedZoom),
                0,
                0,
                false,
                options.IsAntialiasingEnabled,
                options.IsTextAntialiasingEnabled,
                options.EnableGeometryRealizations,
                BitConverter.DoubleToInt64Bits(
                    Direct2DRenderScaleBucket.Quantize(
                        ResolveTransformScaleMultiplier(options.TransformScaleMultiplier))),
                options.IsLevelOfDetailEnabled,
                options.KeepStrokeWidthScreenConstant,
                BitConverter.DoubleToInt64Bits(options.MinimumScreenStrokeWidth),
                BitConverter.DoubleToInt64Bits(options.EntityLineWeightWorldScale),
                options.BackgroundColorOverride);
        }

        /// <summary>
        /// The profile whose tiles land on whole physical pixels in <paramref name="viewport"/>: its exact zoom, and a
        /// grid shifted by the view's sub-pixel offset. A zoom step's tiles are resampled into most views (a wheel
        /// notch is 1.1x, never a step, and anchoring at the cursor leaves a fractional offset), which smears
        /// one-pixel lines over two dimmer ones. Equal to <see cref="Create"/> when that profile already aligns.
        /// </summary>
        public static TileProfileKey CreateAligned(CadRenderOptions options, CadViewport viewport, double pixelScale)
        {
            var stepKey = Create(options, viewport.Zoom);
            var zoom = viewport.Zoom;
            var pixelsPerUnit = zoom * pixelScale;
            if (!(pixelsPerUnit > 0) || !double.IsFinite(pixelsPerUnit))
                return stepKey;
            // Tile corners sit at origin + k * size; on screen at (k * 512 + origin.X * zoom + offset.X) DIPs
            // across and (offset.Y - (k + 1) * 512 - origin.Y * zoom) down (world Y points up).
            var originX = -PixelPhase(viewport.Offset.X * pixelScale) / pixelsPerUnit;
            var originY = PixelPhase(viewport.Offset.Y * pixelScale) / pixelsPerUnit;
            if (zoom == stepKey.Zoom && originX == 0 && originY == 0)
                return stepKey;
            return stepKey with
            {
                ZoomBits = BitConverter.DoubleToInt64Bits(zoom),
                GridOriginXBits = BitConverter.DoubleToInt64Bits(originX),
                GridOriginYBits = BitConverter.DoubleToInt64Bits(originY),
                IsAligned = true
            };
        }

        // The fractional part of a pixel position, rounded to 1/256 pixel so a pan by whole pixels keeps the key.
        private static double PixelPhase(double pixels)
        {
            if (!double.IsFinite(pixels))
                return 0;
            var phase = Math.Round((pixels - Math.Floor(pixels)) * 256.0) / 256.0;
            return phase >= 1.0 ? 0 : phase;
        }

        public bool IsCompatibleWith(TileProfileKey other) =>
            OwnerBlockId.Equals(other.OwnerBlockId) &&
            IsAntialiasingEnabled == other.IsAntialiasingEnabled &&
            IsTextAntialiasingEnabled == other.IsTextAntialiasingEnabled &&
            EnableGeometryRealizations == other.EnableGeometryRealizations &&
            TransformScaleMultiplierBits == other.TransformScaleMultiplierBits &&
            IsLevelOfDetailEnabled == other.IsLevelOfDetailEnabled &&
            KeepStrokeWidthScreenConstant == other.KeepStrokeWidthScreenConstant &&
            MinimumScreenStrokeWidthBits == other.MinimumScreenStrokeWidthBits &&
            EntityLineWeightWorldScaleBits == other.EntityLineWeightWorldScaleBits &&
            BackgroundColorOverride == other.BackgroundColorOverride;

        private static double ResolveTransformScaleMultiplier(double value) =>
            double.IsFinite(value) && value > double.Epsilon ? value : 1.0;
    }

    private sealed class TileProfile(TileProfileKey key) : IDisposable
    {
        private readonly HashSet<TileCoordinate> _invalidTiles = [];
        private readonly HashSet<CadRectD> _invalidBounds = [];
        private bool _invalidationBatch;
        private readonly CacheEvictionQueue<TileCoordinate> _evictionCandidates = new();
        private readonly HashSet<TileCoordinate> _protectedTiles = [];
        public TileProfileKey Key { get; } = key;
        public double Zoom { get; } = key.Zoom;
        public CadVectorD Origin { get; } = key.Origin;
        public Dictionary<TileCoordinate, SceneTile> Tiles { get; } = [];
        public Dictionary<TileCoordinate, FailedTile> FailedTiles { get; } = [];
        public long LastUsed { get; set; }
        public long BuildGeneration { get; private set; }

        public void BeginBuildStep() => BuildGeneration++;

        /// <summary>
        /// True while a failed tile must not be retried: its backoff has not elapsed, or it exhausted its
        /// retries and is treated as permanently unrecordable.
        /// </summary>
        public bool IsFailedTileSuppressed(TileCoordinate coordinate)
        {
            if (!FailedTiles.TryGetValue(coordinate, out var failure))
                return false;
            if (failure.Retries >= MaximumFailedTileRetries)
                return true;
            var backoff = (long)FailedTileRetryGenerations <<
                          Math.Min(failure.Retries, MaximumFailedTileBackoffShift);
            return BuildGeneration - failure.Generation < backoff;
        }

        public void RecordFailedTile(TileCoordinate coordinate)
        {
            var retries = FailedTiles.TryGetValue(coordinate, out var previous) ? previous.Retries + 1 : 1;
            FailedTiles[coordinate] = new FailedTile(BuildGeneration, retries);
        }
        public long EstimatedBytes
        {
            get
            {
                // Called several times per frame by budget trimming: a plain loop does not allocate.
                long bytes = 0;
                foreach (var tile in Tiles.Values)
                    bytes += tile.EstimatedBytes;
                return bytes;
            }
        }

        public void Dispose()
        {
            foreach (var tile in Tiles.Values)
                tile.Dispose();
            Tiles.Clear();
            FailedTiles.Clear();
        }

        public void TrimTiles(int maximumCount, IReadOnlyCollection<TileCoordinate> protectedTiles)
        {
            if (Tiles.Count <= maximumCount)
                return;

            try
            {
                _protectedTiles.UnionWith(protectedTiles);
                foreach (var pair in Tiles)
                {
                    if (!_protectedTiles.Contains(pair.Key))
                        _evictionCandidates.Add(pair.Key, pair.Value.LastUsed);
                }

                while (Tiles.Count > maximumCount && _evictionCandidates.TryTake(out var coordinate))
                    RemoveTile(coordinate);
            }
            finally
            {
                _evictionCandidates.Clear();
                _protectedTiles.Clear();
            }
        }

        public void RemoveTile(TileCoordinate coordinate)
        {
            if (!Tiles.Remove(coordinate, out var tile))
                return;
            tile.Dispose();
        }

        public void TrimFailedTiles(int maximumCount)
        {
            // Forget the oldest failures first; their backoff is closest to elapsing anyway.
            while (FailedTiles.Count > maximumCount)
            {
                var oldest = default(TileCoordinate);
                var oldestGeneration = long.MaxValue;
                foreach (var pair in FailedTiles)
                {
                    if (pair.Value.Generation >= oldestGeneration)
                        continue;
                    oldest = pair.Key;
                    oldestGeneration = pair.Value.Generation;
                }

                FailedTiles.Remove(oldest);
            }
        }

        public void Invalidate(CadRectD entityBounds)
        {
            if (entityBounds.IsEmpty || Tiles.Count + FailedTiles.Count == 0 ||
                !_invalidBounds.Add(entityBounds))
                return;

            var paintBounds = entityBounds.Inflate(
                MaximumCachedStrokeExtentPixels /
                Math.Max(Zoom, double.Epsilon));
            // In grid space (see FillVisibleTiles); tile bounds stay in world space.
            var gridBounds = paintBounds.Translate(-Origin);
            var worldSize = TilePixelSize / Zoom;
            var minX = FloorToInt(Math.BitDecrement(gridBounds.MinX / worldSize));
            var maxX = FloorToInt(gridBounds.MaxX / worldSize);
            var minY = FloorToInt(Math.BitDecrement(gridBounds.MinY / worldSize));
            var maxY = FloorToInt(gridBounds.MaxY / worldSize);
            var keyCount = ((double)maxX - minX + 1) * ((double)maxY - minY + 1);
            if (keyCount <= Tiles.Count + FailedTiles.Count)
            {
                for (long y = minY; y <= maxY; y++)
                    for (long x = minX; x <= maxX; x++)
                    {
                        var key = new TileCoordinate((int)x, (int)y);
                        if (Tiles.ContainsKey(key) || FailedTiles.ContainsKey(key))
                            _invalidTiles.Add(key);
                    }
            }
            else
            {
                foreach (var pair in Tiles)
                    if (!_invalidTiles.Contains(pair.Key) && Intersects(pair.Value.WorldBounds, paintBounds))
                        _invalidTiles.Add(pair.Key);
                foreach (var key in FailedTiles.Keys)
                    if (!_invalidTiles.Contains(key) && Intersects(ResolveWorldBounds(key, Zoom, Origin), paintBounds))
                        _invalidTiles.Add(key);
            }
            if (!_invalidationBatch)
                EndInvalidationBatch();
        }

        public void BeginInvalidationBatch() => _invalidationBatch = true;

        public int EndInvalidationBatch()
        {
            try
            {
                foreach (var key in _invalidTiles)
                {
                    RemoveTile(key);
                    FailedTiles.Remove(key);
                }
                return _invalidTiles.Count;
            }
            finally
            {
                _invalidTiles.Clear();
                _invalidBounds.Clear();
                _invalidationBatch = false;
            }
        }

        private static bool Intersects(CadRectD left, CadRectD right) =>
            left.Intersects(right) ||
            left.Contains(right.Center) ||
            right.Contains(left.Center);
    }

    private sealed class SceneTile(ID2D1Bitmap1 bitmap, CadRectD worldBounds, double gutterDips) : IDisposable
    {
        public ID2D1Bitmap1 Bitmap { get; } = bitmap;
        public CadRectD WorldBounds { get; } = worldBounds;
        /// <summary>The gutter around the tile content, in DIPs: one physical pixel at the DPI it was built.</summary>
        public double GutterDips { get; } = gutterDips;
        public long LastUsed { get; set; }
        // At high DPI a tile holds more pixels than its 514 DIPs.
        public long EstimatedBytes { get; } = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
        public void Dispose() => Bitmap.Dispose();
    }
}
