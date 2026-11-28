using Direct2dCad.Db;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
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
    internal bool TrimRetainedCaches(long budget, bool includeCurrentView)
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
}
