using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering.Direct2D.Resources;

namespace Direct2dCad.Rendering.Direct2D.Scene;

/// <summary>
/// Scene tiles for layout viewports, one cache per viewport. Model space inside a layout was drawn from chunk
/// recordings on every frame (a 100k-entity view took 135 ms per frame where model space took 0.3 ms). A cache
/// per viewport keeps each viewport's zoom and current view apart: one cache shared by viewports at different
/// scales would have them replace each other's tiles in turn. Only unrotated viewports use tiles, which are
/// drawn axis-aligned on the screen's pixel grid.
/// </summary>
internal sealed class Direct2DLayoutTileCaches(
    Direct2DResourceCache resourceCache,
    Direct2DRenderStatisticsCollector statistics) : IDisposable
{
    // The layout renderer prepares at most this many viewports; least recently used caches beyond it go.
    private const int MaximumCaches = 4;
    private readonly Dictionary<LayoutViewportId, CacheEntry> _caches = [];
    private readonly List<LayoutViewportId> _stale = [];
    private long _usageStamp;

    public static bool CanUse(CadLayoutViewport layoutViewport) =>
        layoutViewport.IsVisible && Math.Abs(layoutViewport.RotationRadians) <= 1e-12;

    public long EstimatedBytes
    {
        get
        {
            long bytes = 0;
            foreach (var entry in _caches.Values)
                bytes += entry.Cache.EstimatedBytes;
            return bytes;
        }
    }

    public Direct2DSceneTileCache Get(LayoutViewportId viewportId)
    {
        if (!_caches.TryGetValue(viewportId, out var entry))
        {
            if (_caches.Count >= MaximumCaches)
            {
                var oldest = _caches.MinBy(static pair => pair.Value.LastUsed);
                oldest.Value.Cache.Dispose();
                _caches.Remove(oldest.Key);
            }
            entry = new CacheEntry(new Direct2DSceneTileCache(resourceCache, statistics));
            _caches.Add(viewportId, entry);
        }
        entry.LastUsed = ++_usageStamp;
        return entry.Cache;
    }

    /// <summary>Drops the caches of viewports the layout no longer has, or that can no longer use tiles.</summary>
    public void Retain(CadLayout layout)
    {
        _stale.Clear();
        foreach (var viewportId in _caches.Keys)
        {
            var viewport = layout.Viewports.FirstOrDefault(candidate => candidate.Id == viewportId);
            if (viewport is null || !CanUse(viewport))
                _stale.Add(viewportId);
        }
        foreach (var viewportId in _stale)
        {
            _caches[viewportId].Cache.Dispose();
            _caches.Remove(viewportId);
        }
        _stale.Clear();
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        foreach (var entry in _caches.Values)
            entry.Cache.ApplyChanges(document, changes);
    }

    public void InvalidateEntity(CadDocument document, EntityId entityId)
    {
        foreach (var entry in _caches.Values)
            entry.Cache.InvalidateEntity(document, entityId);
    }

    public void InvalidateEntity(EntityId entityId)
    {
        foreach (var entry in _caches.Values)
            entry.Cache.InvalidateEntity(entityId);
    }

    public void RemoveEntity(EntityId entityId)
    {
        foreach (var entry in _caches.Values)
            entry.Cache.RemoveEntity(entityId);
    }

    public void MarkFrameStart()
    {
        foreach (var entry in _caches.Values)
            entry.Cache.MarkFrameStart();
    }

    public void TrimLeastRecentlyUsed(long bytesToFree, bool includeCurrentView)
    {
        foreach (var entry in _caches.Values.OrderBy(static entry => entry.LastUsed))
        {
            if (bytesToFree <= 0)
                return;
            var before = entry.Cache.EstimatedBytes;
            entry.Cache.TrimLeastRecentlyUsed(bytesToFree, includeCurrentView);
            bytesToFree -= before - entry.Cache.EstimatedBytes;
        }
    }

    public void Clear()
    {
        foreach (var entry in _caches.Values)
            entry.Cache.Clear();
    }

    public void Dispose()
    {
        foreach (var entry in _caches.Values)
            entry.Cache.Dispose();
        _caches.Clear();
    }

    private sealed class CacheEntry(Direct2DSceneTileCache cache)
    {
        public Direct2DSceneTileCache Cache { get; } = cache;
        public long LastUsed { get; set; }
    }
}
