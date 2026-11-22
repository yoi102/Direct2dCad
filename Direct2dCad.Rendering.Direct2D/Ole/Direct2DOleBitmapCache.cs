using Direct2dCad.Rendering.Direct2D.Scene;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Ole;

internal sealed class Direct2DOleBitmapCache : IDisposable
{
    private const double MaxDownscaleReuse = 2.0;
    internal const long CacheBudgetBytes = 128L * 1024 * 1024;
    // Up to two sizes per object: one object shown in two layout viewports at very different scales keeps a
    // bitmap for each, instead of each viewport replacing the other's every frame.
    private const int MaximumVariants = 2;
    private readonly Dictionary<CadOleRenderKey, List<Entry>> _entries = [];
    private readonly List<Entry> _retiredEntries = [];
    private readonly Direct2DRenderStatisticsCollector _statistics;
    private long _usageStamp;
    private long _frameStartStamp;
    private long _estimatedBytes;

    public Direct2DOleBitmapCache(Direct2DRenderStatisticsCollector statistics)
    {
        _statistics = statistics;
    }

    public long EstimatedBytes => Math.Max(0, _estimatedBytes);

    public IEnumerable<CadOleRenderKey> Keys => _entries.Keys;

    /// <summary>
    /// The bitmap of <paramref name="key"/> that can serve <paramref name="pixelWidth"/> x <paramref name="pixelHeight"/>,
    /// or else its most recently used one (to draw from until a fitting one is made).
    /// </summary>
    public bool TryGetValue(CadOleRenderKey key, int pixelWidth, int pixelHeight, out Entry entry)
    {
        entry = null!;
        if (!_entries.TryGetValue(key, out var variants) || variants.Count == 0)
            return false;
        Entry? best = null;
        foreach (var variant in variants)
        {
            if (variant.CanReuseFor(pixelWidth, pixelHeight))
            {
                best = variant;
                break;
            }
            if (best is null || variant.LastUsed > best.LastUsed)
                best = variant;
        }
        best!.LastUsed = ++_usageStamp;
        entry = best;
        return true;
    }

    /// <summary>
    /// Adds <paramref name="entry"/> as a bitmap of <paramref name="key"/>. It displaces the one of about the same size,
    /// or the least recently used one when the object already has <see cref="MaximumVariants"/>; the displaced
    /// entry, no longer counted, is returned for the caller to dispose or retire.
    /// </summary>
    public Entry? Set(CadOleRenderKey key, Entry entry)
    {
        entry.LastUsed = ++_usageStamp;
        if (!_entries.TryGetValue(key, out var variants))
        {
            variants = new List<Entry>(MaximumVariants);
            _entries.Add(key, variants);
        }

        Entry? displaced = null;
        var sizeClass = SizeClass(entry);
        foreach (var variant in variants)
        {
            if (SizeClass(variant) == sizeClass)
            {
                displaced = variant;
                break;
            }
        }
        if (displaced is null && variants.Count >= MaximumVariants)
            displaced = variants.MinBy(static variant => variant.LastUsed);
        if (displaced is not null)
        {
            variants.Remove(displaced);
            displaced.DetachEstimatedBytesChanged();
            _estimatedBytes -= displaced.EstimatedBytes;
        }

        entry.AttachEstimatedBytesChanged(AdjustEstimatedBytes);
        variants.Add(entry);
        _estimatedBytes += entry.EstimatedBytes;
        TrimToBudget(key);
        return displaced;
    }

    // Bitmaps whose larger side falls in the same power of two are interchangeable (CanReuseFor allows 2x).
    private static int SizeClass(Entry entry) =>
        (int)Math.Floor(Math.Log2(Math.Max(1, Math.Max(entry.PixelWidth, entry.PixelHeight))));

    /// <summary>Bitmaps used after this point count as the current frame's.</summary>
    public void MarkFrameStart() => _frameStartStamp = _usageStamp;

    /// <summary>
    /// Disposes every bitmap not used since <see cref="MarkFrameStart"/>, adding the keys left without any to
    /// <paramref name="emptiedKeys"/>. Returns how many were disposed.
    /// </summary>
    public int EvictNotUsedThisFrame(List<CadOleRenderKey> emptiedKeys)
    {
        var evicted = 0;
        foreach (var (key, variants) in _entries)
        {
            for (var index = variants.Count - 1; index >= 0; index--)
            {
                var entry = variants[index];
                if (entry.LastUsed > _frameStartStamp)
                    continue;
                variants.RemoveAt(index);
                _estimatedBytes -= entry.EstimatedBytes;
                entry.DetachEstimatedBytesChanged();
                entry.Dispose();
                evicted++;
            }
            if (variants.Count == 0)
                emptiedKeys.Add(key);
        }
        foreach (var key in emptiedKeys)
            _entries.Remove(key);
        return evicted;
    }

    public void Retire(Entry entry)
    {
        entry.AttachEstimatedBytesChanged(AdjustEstimatedBytes);
        _retiredEntries.Add(entry);
        _estimatedBytes += entry.EstimatedBytes;
    }

    public void TrimToBudget(CadOleRenderKey protectedKey)
    {
        while (EstimatedBytes > CacheBudgetBytes)
        {
            CadOleRenderKey? oldestKey = null;
            Entry? oldest = null;
            foreach (var (key, variants) in _entries)
            {
                if (key.Equals(protectedKey))
                    continue;
                foreach (var variant in variants)
                {
                    if (oldest is null || variant.LastUsed < oldest.LastUsed)
                    {
                        oldest = variant;
                        oldestKey = key;
                    }
                }
            }
            if (oldest is null)
                return;

            var remaining = _entries[oldestKey!.Value];
            remaining.Remove(oldest);
            if (remaining.Count == 0)
                _entries.Remove(oldestKey.Value);
            _estimatedBytes -= oldest.EstimatedBytes;
            oldest.DetachEstimatedBytesChanged();
            oldest.Dispose();
            _statistics.RecordGpuCacheEviction();
        }
    }

    public bool Remove(CadOleRenderKey key)
    {
        if (!_entries.Remove(key, out var variants))
            return false;

        foreach (var entry in variants)
        {
            _estimatedBytes -= entry.EstimatedBytes;
            entry.DetachEstimatedBytesChanged();
            entry.Dispose();
        }
        return true;
    }

    public void CompleteFrame()
    {
        foreach (var entry in _retiredEntries)
        {
            _estimatedBytes -= entry.EstimatedBytes;
            entry.DetachEstimatedBytesChanged();
            entry.Dispose();
        }

        _retiredEntries.Clear();
    }

    public void Clear()
    {
        foreach (var variants in _entries.Values)
        foreach (var entry in variants)
        {
            entry.DetachEstimatedBytesChanged();
            entry.Dispose();
        }

        _entries.Clear();
        CompleteFrame();
        _estimatedBytes = 0;
    }

    public void Dispose() => Clear();

    private void AdjustEstimatedBytes(long delta)
    {
        _estimatedBytes = Math.Max(0, _estimatedBytes + delta);
    }

    internal readonly record struct TileKey(int Column, int Row);

    internal sealed class Entry(int pixelWidth, int pixelHeight) : IDisposable
    {
        private readonly List<TileKey> _staleTileKeys = [];
        private readonly Dictionary<TileKey, long> _tileBytes = [];
        private Action<long>? _estimatedBytesChanged;

        public int PixelWidth { get; } = pixelWidth;

        public int PixelHeight { get; } = pixelHeight;

        public Dictionary<TileKey, ID2D1Bitmap> Tiles { get; } = [];
        public long EstimatedBytes { get; private set; }
        public long LastUsed { get; set; }

        public void SetTile(TileKey key, ID2D1Bitmap bitmap, long estimatedBytes)
        {
            if (Tiles.Remove(key, out var previous))
            {
                previous.Dispose();
                UpdateEstimatedBytes(EstimatedBytes - _tileBytes[key]);
            }

            Tiles[key] = bitmap;
            _tileBytes[key] = Math.Max(0, estimatedBytes);
            UpdateEstimatedBytes(EstimatedBytes + Math.Max(0, estimatedBytes));
        }

        public bool CanReuseFor(int requestedPixelWidth, int requestedPixelHeight)
        {
            if (PixelWidth < requestedPixelWidth || PixelHeight < requestedPixelHeight)
                return false;

            if (PixelWidth > requestedPixelWidth * MaxDownscaleReuse ||
                PixelHeight > requestedPixelHeight * MaxDownscaleReuse)
            {
                return false;
            }

            var cachedAspect = PixelWidth / (double)PixelHeight;
            var requestedAspect = requestedPixelWidth / (double)requestedPixelHeight;
            return Math.Abs(cachedAspect - requestedAspect) <= Math.Max(cachedAspect, requestedAspect) * 1e-4;
        }

        public void RetainTiles(IReadOnlySet<TileKey> retainedTiles)
        {
            _staleTileKeys.Clear();
            foreach (var key in Tiles.Keys)
            {
                if (!retainedTiles.Contains(key))
                    _staleTileKeys.Add(key);
            }

            foreach (var key in _staleTileKeys)
            {
                Tiles[key].Dispose();
                Tiles.Remove(key);
                UpdateEstimatedBytes(EstimatedBytes - _tileBytes[key]);
                _tileBytes.Remove(key);
            }
        }

        internal void AttachEstimatedBytesChanged(Action<long> callback)
        {
            _estimatedBytesChanged = callback;
        }

        internal void DetachEstimatedBytesChanged()
        {
            _estimatedBytesChanged = null;
        }

        public void Dispose()
        {
            foreach (var bitmap in Tiles.Values)
                bitmap.Dispose();

            Tiles.Clear();
            _tileBytes.Clear();
            UpdateEstimatedBytes(0);
        }

        private void UpdateEstimatedBytes(long value)
        {
            var normalized = Math.Max(0, value);
            var delta = normalized - EstimatedBytes;
            EstimatedBytes = normalized;
            _estimatedBytesChanged?.Invoke(delta);
        }
    }
}
