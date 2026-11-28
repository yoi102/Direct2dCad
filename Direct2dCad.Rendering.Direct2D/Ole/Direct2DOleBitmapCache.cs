using Direct2dCad.Rendering.Direct2D.Scene;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Ole;

internal sealed class Direct2DOleBitmapCache : IDisposable
{
    private const double MaxDownscaleReuse = 2.0;
    internal const long CacheBudgetBytes = 128L * 1024 * 1024;
    // Several sizes per object: one object shown in layout viewports or block inserts at different scales
    // keeps a bitmap for each, instead of each replacing another's every frame.
    private const int MaximumVariants = 4;
    // Tiles are kept while used within this many frames: views showing different parts of one object, and
    // partial redraws that skip it, keep its tiles instead of dropping each other's on every frame.
    private const int TileRetentionFrames = 16;
    private readonly Dictionary<CadOleRenderKey, List<Entry>> _entries = [];
    private readonly List<Entry> _retiredEntries = [];
    private readonly Direct2DRenderStatisticsCollector _statistics;
    private long _usageStamp;
    private long _frameStartStamp;
    private long _frame;
    private long _estimatedBytes;

    public Direct2DOleBitmapCache(Direct2DRenderStatisticsCollector statistics)
    {
        _statistics = statistics;
    }

    public long EstimatedBytes => Math.Max(0, _estimatedBytes);

    public IEnumerable<CadOleRenderKey> Keys => _entries.Keys;

    /// <summary>The current frame, which tiles are stamped with when built or drawn.</summary>
    public long Frame => _frame;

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
    /// Adds <paramref name="entry"/> as a bitmap of <paramref name="key"/>. It displaces only the bitmaps it can serve
    /// itself, so the sizes another view or insert needs stay; at <see cref="MaximumVariants"/> it also displaces the
    /// least recently used one, preferably one this frame has not drawn. Displaced entries, no longer counted,
    /// are added to <paramref name="displaced"/> for the caller to dispose or retire.
    /// </summary>
    public void Set(CadOleRenderKey key, Entry entry, List<Entry> displaced)
    {
        entry.LastUsed = ++_usageStamp;
        if (!_entries.TryGetValue(key, out var variants))
        {
            variants = new List<Entry>(MaximumVariants);
            _entries.Add(key, variants);
        }

        for (var index = variants.Count - 1; index >= 0; index--)
        {
            if (entry.CanReuseFor(variants[index].PixelWidth, variants[index].PixelHeight))
                Displace(variants, index, displaced);
        }
        if (variants.Count >= MaximumVariants)
        {
            var oldest = 0;
            for (var index = 1; index < variants.Count; index++)
            {
                var candidate = variants[index];
                var current = variants[oldest];
                var candidateUnused = candidate.LastUsed <= _frameStartStamp;
                var currentUnused = current.LastUsed <= _frameStartStamp;
                if (candidateUnused != currentUnused ? candidateUnused : candidate.LastUsed < current.LastUsed)
                    oldest = index;
            }
            Displace(variants, oldest, displaced);
        }

        entry.AttachEstimatedBytesChanged(AdjustEstimatedBytes);
        variants.Add(entry);
        _estimatedBytes += entry.EstimatedBytes;
        TrimToBudget(key);
    }

    private void Displace(List<Entry> variants, int index, List<Entry> displaced)
    {
        var entry = variants[index];
        variants.RemoveAt(index);
        entry.DetachEstimatedBytesChanged();
        _estimatedBytes -= entry.EstimatedBytes;
        displaced.Add(entry);
    }

    /// <summary>
    /// Bitmaps used after this point count as the current frame's. Tiles not used within the last
    /// <see cref="TileRetentionFrames"/> frames are released; the previous frame has completed, so none is in use.
    /// </summary>
    public void MarkFrameStart()
    {
        _frameStartStamp = _usageStamp;
        _frame++;
        foreach (var variants in _entries.Values)
            foreach (var entry in variants)
                entry.TrimTilesUsedBefore(_frame - TileRetentionFrames);
    }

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

        private readonly Dictionary<TileKey, long> _tileUsedFrames = [];

        public void SetTile(TileKey key, ID2D1Bitmap bitmap, long estimatedBytes, long frame)
        {
            _tileUsedFrames[key] = frame;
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

            // The same aspect, allowing for each side having been rounded up to a whole pixel: two scales of one
            // object differ by up to a pixel a side, which a ratio test with a tight tolerance rejected.
            var crossDifference = Math.Abs((long)PixelWidth * requestedPixelHeight - (long)PixelHeight * requestedPixelWidth);
            return crossDifference <= (long)PixelHeight + requestedPixelHeight + PixelWidth + requestedPixelWidth;
        }

        public void MarkTilesUsed(IReadOnlySet<TileKey> tiles, long frame)
        {
            foreach (var key in tiles)
            {
                if (Tiles.ContainsKey(key))
                    _tileUsedFrames[key] = frame;
            }
        }

        public void TrimTilesUsedBefore(long frame)
        {
            _staleTileKeys.Clear();
            foreach (var (key, used) in _tileUsedFrames)
            {
                if (used < frame)
                    _staleTileKeys.Add(key);
            }

            foreach (var key in _staleTileKeys)
            {
                Tiles[key].Dispose();
                Tiles.Remove(key);
                UpdateEstimatedBytes(EstimatedBytes - _tileBytes[key]);
                _tileBytes.Remove(key);
                _tileUsedFrames.Remove(key);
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
            _tileUsedFrames.Clear();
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
