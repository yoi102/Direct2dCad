using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Rendering.Direct2D.Scene;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Entities;

internal delegate ID2D1CommandList? Direct2DBlockDefinitionRecordCallback(
    Direct2DBlockDefinitionCacheRequest request,
    out int recordedEntityCount);

internal sealed class Direct2DBlockDefinitionCommandListCache(
    Direct2DRenderStatisticsCollector statistics) : IDisposable
{
    private const double BuildBudgetMilliseconds = 4.0;
    internal const long CacheBudgetBytes = 32L * 1024 * 1024;

    private readonly Dictionary<Direct2DBlockDefinitionCacheKey, Entry> _entries = [];
    private readonly HashSet<Direct2DBlockDefinitionCacheKey> _failedKeys = [];
    // Recordings evicted for the budget: the zoom they were evicted at, when they may be recorded again
    // (the backoff doubles with each eviction) and whether that wait still applies.
    private readonly Dictionary<Direct2DBlockDefinitionCacheKey, BudgetEviction> _budgetEvictions = [];
    private readonly List<Direct2DBlockDefinitionCacheKey> _budgetEvictionScratch = [];
    /// <summary>The first wait before a definition evicted for the budget may be recorded again; tests set it to zero.</summary>
    internal TimeSpan BudgetEvictionRetryDelay { get; set; } = TimeSpan.FromSeconds(1);
    private readonly List<Direct2DBlockDefinitionCacheKey> _staleKeys = [];
    private long _usageStamp;
    private long _frameStartStamp;
    private long? _currentViewZoomBits;
    private readonly List<long> _recentViewZoomBits = new(RecentViewZoomCount);
    private const int RecentViewZoomCount = 4;
    private long _estimatedBytes;
    private bool _disposed;

    public long EstimatedBytes => Math.Max(0, _estimatedBytes);

    public bool Prepare(
        IReadOnlyList<Direct2DBlockDefinitionCacheRequest> requests,
        bool buildStep,
        Direct2DBlockDefinitionRecordCallback record)
    {
        ThrowIfDisposed();
        if (requests.Count == 0)
            return false;

        var viewZoomBits = requests[0].Key.ViewZoomBits;
        _currentViewZoomBits = viewZoomBits;
        var recentIndex = _recentViewZoomBits.IndexOf(viewZoomBits);
        if (recentIndex >= 0)
        {
            _recentViewZoomBits.RemoveAt(recentIndex);
            _recentViewZoomBits.Add(viewZoomBits);
        }
        else
        {
            // Failures, and evictions, of a zoom no longer in use are dropped (layout viewports take turns,
            // each at its own zoom, so the last few count as in use).
            if (_recentViewZoomBits.Count == RecentViewZoomCount)
                _recentViewZoomBits.RemoveAt(0);
            _recentViewZoomBits.Add(viewZoomBits);
            RemoveBudgetEvictions(key => !_recentViewZoomBits.Contains(key.ViewZoomBits));
            _failedKeys.RemoveWhere(key => !_recentViewZoomBits.Contains(key.ViewZoomBits));
        }

        if (!buildStep)
            return HasPendingBuild(requests);

        var started = Stopwatch.GetTimestamp();
        foreach (var request in requests)
        {
            if (_entries.ContainsKey(request.Key) ||
                _failedKeys.Contains(request.Key) ||
                IsBudgetBlocked(request.Key))
                continue;

            var commandList = record(request, out var recordedEntityCount);
            if (commandList is null)
            {
                _failedKeys.Add(request.Key);
            }
            else
            {
                var entry = new Entry(
                    commandList,
                    request.DependencyEntityIds,
                    recordedEntityCount,
                    EstimateCommandListBytes(recordedEntityCount, request.DependencyEntityIds.Count))
                {
                    LastUsed = ++_usageStamp
                };
                _entries.Add(request.Key, entry);
                _estimatedBytes += entry.EstimatedBytes;
                statistics.RecordBlockDefinitionCommandListBuild();
                TrimEntries(request.Key);
            }

            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= BuildBudgetMilliseconds)
                break;
        }

        return HasPendingBuild(requests);
    }

    public bool TryDraw(
        ID2D1DeviceContext context,
        Direct2DBlockDefinitionCacheKey key)
    {
        ThrowIfDisposed();
        if (!_entries.TryGetValue(key, out var entry))
            return false;

        context.DrawImage(
            entry.CommandList,
            null,
            null,
            InterpolationMode.Linear,
            CompositeMode.SourceOver);
        entry.LastUsed = ++_usageStamp;
        statistics.RecordBlockDefinitionCommandListReplay();
        statistics.RecordExpandedBlockEntities(entry.RecordedEntityCount);
        return true;
    }

    /// <param name="contentSettingsChanged">
    /// Whether a view settings change touched what recordings depend on (see Direct2DContentSettings). Snap, grid and
    /// origin settings raise the same change and leave every recording valid.
    /// </param>
    public void ApplyChanges(CadDocumentChangeSet changes, bool contentSettingsChanged)
    {
        ThrowIfDisposed();
        if (!changes.DocumentChanged)
            return;
        if (changes.AffectsDocumentStructure || changes.AffectsLayerOrder || contentSettingsChanged)
        {
            Clear();
            return;
        }

        _staleKeys.Clear();
        foreach (var pair in _entries)
        {
            if (DependsOnAny(pair.Value, changes.EntityChanges))
                _staleKeys.Add(pair.Key);
        }

        foreach (var key in _staleKeys)
            RemoveEntry(key);
        if (_staleKeys.Count > 0)
        {
            _failedKeys.Clear();
            _budgetEvictions.Clear();
        }
    }

    /// <summary>Adds the entities whose realizations the current zoom's recordings hold.</summary>
    internal void CollectRealizationHolders(HashSet<EntityId> entityIds)
    {
        foreach (var pair in _entries)
            if (pair.Key.EnableGeometryRealizations && pair.Key.ViewZoomBits == _currentViewZoomBits)
                entityIds.UnionWith(pair.Value.DependencyEntityIds);
    }

    /// <summary>
    /// Releases recordings that keep realizations of <paramref name="entityIds"/> alive after the realization
    /// budget evicted them, so that memory is actually freed. Recordings drawn this frame are kept: recording
    /// them again would only evict again. The failure and budget guards are left as they are.
    /// </summary>
    public void ReleaseRealizationUsers(IReadOnlyCollection<EntityId> entityIds)
    {
        ThrowIfDisposed();
        if (entityIds.Count == 0)
            return;
        _staleKeys.Clear();
        foreach (var pair in _entries)
        {
            // The current zoom's definitions are kept whole, like the chunk cache's current profile: releasing
            // what the view still uses only has it recorded and evicted again.
            if (!pair.Key.EnableGeometryRealizations || pair.Value.LastUsed > _frameStartStamp ||
                pair.Key.ViewZoomBits == _currentViewZoomBits)
                continue;
            foreach (var entityId in entityIds)
            {
                if (pair.Value.DependencyEntityIds.Contains(entityId))
                {
                    _staleKeys.Add(pair.Key);
                    break;
                }
            }
        }

        foreach (var key in _staleKeys)
            RemoveEntry(key);
        _staleKeys.Clear();
    }

    public void InvalidateFailures(IReadOnlySet<BlockId> definitionBlockIds)
    {
        ThrowIfDisposed();
        if (definitionBlockIds.Count == 0)
            return;

        _failedKeys.RemoveWhere(key => definitionBlockIds.Contains(key.DefinitionBlockId));
        RemoveBudgetEvictions(key => definitionBlockIds.Contains(key.DefinitionBlockId));
    }

    public void Clear()
    {
        ThrowIfDisposed();
        foreach (var entry in _entries.Values)
            entry.Dispose();
        _entries.Clear();
        _failedKeys.Clear();
        _budgetEvictions.Clear();
        _staleKeys.Clear();
        _estimatedBytes = 0;
        _currentViewZoomBits = null;
    }

    internal void MarkFrameStart() => _frameStartStamp = _usageStamp;

    /// <summary>
    /// Removes least recently used definitions until <paramref name="bytesToFree"/> bytes are freed. Unless
    /// <paramref name="includeCurrentView"/> is set, definitions for the current zoom and those used since the
    /// frame began are kept. Removed definitions may be recorded again. Returns the bytes freed.
    /// </summary>
    internal long TrimLeastRecentlyUsed(long bytesToFree, bool includeCurrentView)
    {
        var freed = 0L;
        while (freed < bytesToFree)
        {
            var hasCandidate = false;
            var oldestKey = default(Direct2DBlockDefinitionCacheKey);
            var oldestUsage = long.MaxValue;
            foreach (var pair in _entries)
            {
                if (pair.Value.LastUsed >= oldestUsage ||
                    !includeCurrentView &&
                    (pair.Value.LastUsed > _frameStartStamp || pair.Key.ViewZoomBits == _currentViewZoomBits))
                    continue;
                hasCandidate = true;
                oldestKey = pair.Key;
                oldestUsage = pair.Value.LastUsed;
            }

            if (!hasCandidate)
                break;
            freed += _entries[oldestKey].EstimatedBytes;
            RemoveEntry(oldestKey);
            statistics.RecordGpuCacheEviction();
        }

        return freed;
    }

    private bool HasPendingBuild(IReadOnlyList<Direct2DBlockDefinitionCacheRequest> requests)
    {
        foreach (var request in requests)
        {
            if (!_entries.ContainsKey(request.Key) &&
                !_failedKeys.Contains(request.Key) &&
                !IsBudgetBlocked(request.Key))
                return true;
        }

        return false;
    }

    private static bool DependsOnAny(
        Entry entry,
        IReadOnlyList<CadEntityChange> changes)
    {
        foreach (var change in changes)
        {
            if (entry.DependencyEntityIds.Contains(change.EntityId))
                return true;
        }

        return false;
    }

    private void TrimEntries(Direct2DBlockDefinitionCacheKey protectedKey)
    {
        while (EstimatedBytes > CacheBudgetBytes)
        {
            var hasCandidate = false;
            var oldestKey = default(Direct2DBlockDefinitionCacheKey);
            var oldestUsage = long.MaxValue;
            foreach (var pair in _entries)
            {
                if (pair.Key.Equals(protectedKey) || pair.Value.LastUsed >= oldestUsage)
                    continue;
                hasCandidate = true;
                oldestKey = pair.Key;
                oldestUsage = pair.Value.LastUsed;
            }

            if (!hasCandidate)
                return;
            RemoveEntry(oldestKey, budgetEviction: true);
            statistics.RecordGpuCacheEviction();
        }
    }

    private void RemoveEntry(
        Direct2DBlockDefinitionCacheKey key,
        bool budgetEviction = false)
    {
        if (_entries.Remove(key, out var entry))
        {
            _estimatedBytes -= entry.EstimatedBytes;
            entry.Dispose();
            if (budgetEviction)
            {
                var count = _budgetEvictions.TryGetValue(key, out var previous) ? previous.Count : 0;
                var backoff = BudgetEvictionRetryDelay.Ticks * (1L << Math.Min(count, 5));
                _budgetEvictions[key] = new BudgetEviction(
                    _currentViewZoomBits ?? key.ViewZoomBits,
                    Stopwatch.GetTimestamp() + (long)(backoff * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond),
                    count + 1,
                    Blocking: true);
            }
        }
    }

    /// <summary>
    /// A definition evicted for the budget stays unrecorded while the zoom it was evicted at is prepared, or
    /// recording it would only evict another. Once another zoom is prepared and the backoff has passed it may
    /// be recorded again: returning to a zoom rebuilds, while layout viewports taking turns, each evicting
    /// the other's, settle as the backoff grows.
    /// </summary>
    private bool IsBudgetBlocked(Direct2DBlockDefinitionCacheKey key)
    {
        if (!_budgetEvictions.TryGetValue(key, out var eviction) || !eviction.Blocking)
            return false;
        if (Stopwatch.GetTimestamp() < eviction.RebuildAllowedAt || _currentViewZoomBits == eviction.ViewZoomBits)
            return true;
        _budgetEvictions[key] = eviction with { Blocking = false };
        return false;
    }

    private void RemoveBudgetEvictions(Func<Direct2DBlockDefinitionCacheKey, bool> predicate)
    {
        _budgetEvictionScratch.Clear();
        foreach (var key in _budgetEvictions.Keys)
            if (predicate(key))
                _budgetEvictionScratch.Add(key);
        foreach (var key in _budgetEvictionScratch)
            _budgetEvictions.Remove(key);
        _budgetEvictionScratch.Clear();
    }

    private readonly record struct BudgetEviction(long ViewZoomBits, long RebuildAllowedAt, int Count, bool Blocking);

    private static long EstimateCommandListBytes(int entityCount, int dependencyCount) =>
        4L * 1024 + entityCount * 256L + dependencyCount * 32L;

    public void Dispose()
    {
        if (_disposed)
            return;
        Clear();
        _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DBlockDefinitionCommandListCache));
    }

    private sealed class Entry(
        ID2D1CommandList commandList,
        IReadOnlySet<EntityId> dependencyEntityIds,
        int recordedEntityCount,
        long estimatedBytes) : IDisposable
    {
        public ID2D1CommandList CommandList { get; } = commandList;
        public IReadOnlySet<EntityId> DependencyEntityIds { get; } = dependencyEntityIds;
        public int RecordedEntityCount { get; } = recordedEntityCount;
        public long EstimatedBytes { get; } = estimatedBytes;
        public long LastUsed { get; set; }

        public void Dispose() => CommandList.Dispose();
    }
}

internal readonly record struct Direct2DBlockDefinitionCacheKey(
    BlockId DefinitionBlockId,
    LayerId EffectiveLayerId,
    CadColor ReferenceColor,
    long EffectiveLayerStrokeWidthBits,
    long ViewZoomBits,
    long ScreenScaleXBits,
    long ScreenScaleYBits,
    bool IsAntialiasingEnabled,
    bool IsTextAntialiasingEnabled,
    bool EnableGeometryRealizations,
    bool IsLevelOfDetailEnabled,
    bool KeepStrokeWidthScreenConstant,
    long MinimumScreenStrokeWidthBits,
    long EntityLineWeightWorldScaleBits,
    // Inverted text inside the block knocks out in it: model space and a layout's paper differ.
    CadColor? BackgroundColorOverride = null,
    // The rest of what the effective layer hands layer-0 children (Direct2DBlockReferenceStyleResolver
    // .ResolveChildStroke). A layer or style edit marks the references changed, not the recorded children, so a
    // recording is told apart by these rather than invalidated.
    CadColor EffectiveLayerColor = default,
    LineTypeId EffectiveLayerLineTypeId = default,
    CadLineWeight? EffectiveLayerStyleWeight = null);

internal readonly record struct Direct2DBlockDefinitionCacheRequest(
    Direct2DBlockDefinitionCacheKey Key,
    Direct2DBlockRenderStyle Style,
    double BuildViewZoom,
    double BuildScreenScale,
    IReadOnlySet<EntityId> DependencyEntityIds);

/// <summary>
/// What a block reference hands its children: its effective layer (its own, or for a layer-0 reference inside a
/// block that block's), the colour of its ByBlock children, and the effective layer's stroke colour, default
/// graphic style and that style's line type (null when continuous), which its layer-0 children take.
/// </summary>
internal readonly record struct Direct2DBlockRenderStyle(
    CadLayer EffectiveLayer,
    CadColor ReferenceColor,
    CadColor EffectiveLayerColor,
    CadGraphicStyle? EffectiveLayerStyle,
    CadLineTypeDefinition? EffectiveLayerLineType);
