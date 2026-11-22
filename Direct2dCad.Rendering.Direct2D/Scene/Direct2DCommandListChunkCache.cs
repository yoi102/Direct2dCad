using System.Diagnostics;
using System.Numerics;
using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Handles;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Scene;

/// <summary>
/// Retains ordered, static entity runs as Direct2D command lists. Dynamic runs stay in the
/// normal entity path so draw order remains identical to immediate-mode rendering.
/// </summary>
internal sealed class Direct2DCommandListChunkCache : IDisposable
{
    private const int MinimumEntityCount = 1024;
    private const int MinimumSpatialChunkEntityCount = 64;
    private const int EntitiesPerChunk = 384;
    private const int MaximumProfiles = 4;
    private const double BuildBudgetMilliseconds = 5.0;
    private const double PlanBuildBudgetMilliseconds = 2.0;
    internal const long CacheBudgetBytes = 64L * 1024 * 1024;
    /// <summary>The recording budget; tests lower it to reach evictions without recording 64 MB.</summary>
    internal long BudgetBytes { get; set; } = CacheBudgetBytes;

    private readonly Direct2DResourceCache _resourceCache;
    private readonly Direct2DEntityOrderCache _entityOrderCache;
    private readonly Direct2DRenderStatisticsCollector _statistics;
    private readonly Direct2DChunkRecordingWorker _backgroundWorker;
    private readonly Dictionary<long, RenderChunk> _backgroundChunks = [];
    private readonly Dictionary<RenderProfileKey, RenderProfile> _profiles = [];
    private readonly CacheEvictionQueue<RenderChunk> _evictionCandidates = new();
    private readonly Dictionary<BlockId, IReadOnlyList<RenderChunkPlan>> _chunkPlans = [];
    // Entities each completed plan grouped as far from the origin. An edit that moves an entity across
    // that boundary replans its owner so near and rebased content are not mixed in one recording.
    private readonly Dictionary<BlockId, IReadOnlySet<EntityId>> _plannedRebasedEntities = [];
    private readonly Dictionary<BlockId, RenderChunkPlanBuilder> _planBuilders = [];
    private readonly HashSet<BlockId> _invalidOwners = [];
    private ID2D1Factory? _backgroundFactory;
    private ID2D1Device? _backgroundDevice;
    private CadDocument? _document;
    private long _usageStamp;
    private long _frameStartStamp;
    // The view the last preparation was for; a budget eviction remembers it.
    private CadRectD _preparedView = CadRectD.Empty;
    private bool _hasBudgetEvictions;
    /// <summary>
    /// How long a chunk evicted for the budget waits before it may be recorded again, doubling with each
    /// eviction up to 32 times this. Tests set it to zero.
    /// </summary>
    internal TimeSpan BudgetEvictionRetryDelay { get; set; } = TimeSpan.FromSeconds(1);
    private long _estimatedBytes;
    private bool _disposed;

    public Direct2DCommandListChunkCache(
        Direct2DResourceCache resourceCache,
        Direct2DEntityOrderCache entityOrderCache,
        Direct2DRenderStatisticsCollector statistics)
    {
        _resourceCache = resourceCache;
        _entityOrderCache = entityOrderCache;
        _statistics = statistics;
        _backgroundWorker = new Direct2DChunkRecordingWorker(resourceCache);
    }

    public long EstimatedBytes => Math.Max(0, _estimatedBytes);
    internal int LastInvalidatedChunkCount { get; private set; }
    internal bool IsBackgroundRecordingWaiting { get; private set; }

    public void ResetBackgroundResources(ID2D1Factory? factory, ID2D1Device? device)
    {
        ThrowIfDisposed();
        CancelBackgroundRecordings();
        _backgroundWorker.Reset(factory: null, device: null);
        _backgroundFactory = factory;
        _backgroundDevice = device;
    }

    public bool Prepare(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<CadEntity> orderedEntities,
        int estimatedRenderWork,
        Action<ID2D1DeviceContext, CadDocument, CadEntity, CadViewport, CadRenderOptions> drawEntity,
        bool buildStep)
    {
        ThrowIfDisposed();
        IsBackgroundRecordingWaiting = false;
        EnsureDocument(document);
        PublishCompletedBackgroundRecordings();
        if (!options.IsBackgroundChunkRecordingEnabled &&
            _backgroundWorker.IsReady)
        {
            CancelBackgroundRecordings();
            _backgroundWorker.Reset(factory: null, device: null);
        }
        if (_backgroundChunks.Count > 0 &&
            (!options.IsBackgroundChunkRecordingEnabled ||
             !_backgroundWorker.IsReady))
        {
            CancelBackgroundRecordings();
        }
        if (!CanUse(options, estimatedRenderWork))
            return false;

        if (!buildStep && !_profiles.ContainsKey(RenderProfileKey.Create(options, viewport.Zoom)))
            return true;

        var key = RenderProfileKey.Create(options, viewport.Zoom);
        _preparedView = viewport.VisibleWorldBounds;
        AllowDueBudgetRebuilds(_preparedView);

        if (!_profiles.TryGetValue(key, out var profile))
        {
            if (!_chunkPlans.TryGetValue(key.OwnerBlockId, out var chunkPlans))
            {
                if (!_planBuilders.TryGetValue(key.OwnerBlockId, out var planBuilder))
                {
                    planBuilder = new RenderChunkPlanBuilder(
                        this,
                        document,
                        key.OwnerBlockId,
                        orderedEntities);
                    _planBuilders.Add(key.OwnerBlockId, planBuilder);
                }

                if (!planBuilder.BuildStep(PlanBuildBudgetMilliseconds))
                    return true;

                chunkPlans = planBuilder.Plans;
                _chunkPlans.Add(key.OwnerBlockId, chunkPlans);
                _plannedRebasedEntities[key.OwnerBlockId] = planBuilder.RebasedEntityIds;
                _planBuilders.Remove(key.OwnerBlockId);
            }

            profile = BuildProfile(key, chunkPlans);
            _profiles.Add(key, profile);
            TrimProfiles(key);
        }

        profile.LastUsed = ++_usageStamp;
        if (!buildStep)
        {
            IsBackgroundRecordingWaiting = profile.HasPendingBuilds && _backgroundWorker.IsWaitingForResults &&
                !profile.Chunks.Any(chunk => chunk.IsCacheable && chunk.CommandList is null &&
                    chunk.PendingRecordingId == 0 && !chunk.BuildFailed && !chunk.WasBudgetEvicted &&
                    (!options.IsBackgroundChunkRecordingEnabled || !_backgroundWorker.IsReady || !CanRecordInBackground(document, chunk)));
            return profile.HasPendingBuilds;
        }

        var buildOptions = CreateBuildOptions(options, viewport.Zoom);
        var started = Stopwatch.GetTimestamp();
        var visibleWorldBounds = viewport.VisibleWorldBounds;
        var renderPadding = Direct2DEntityVisibility.ResolveBroadPhasePadding(
            _resourceCache,
            viewport,
            options);
        for (var pass = 0; pass < 2; pass++)
        {
            var buildVisibleChunks = pass == 0;
            foreach (var chunk in profile.Chunks)
            {
                if (!chunk.IsCacheable ||
                    chunk.CommandList is not null ||
                    chunk.PendingRecordingId != 0 ||
                    chunk.BuildFailed ||
                    chunk.WasBudgetEvicted ||
                    IntersectsRenderBounds(chunk.Bounds, visibleWorldBounds, renderPadding) !=
                    buildVisibleChunks)
                {
                    continue;
                }

                if (options.IsBackgroundChunkRecordingEnabled &&
                    EnsureBackgroundWorkerReady() &&
                    CanRecordInBackground(document, chunk))
                {
                    if (!_backgroundWorker.CanSchedule)
                    {
                        IsBackgroundRecordingWaiting = true;
                        return true;
                    }
                    var backgroundOptions = CreateBuildOptions(
                        options,
                        viewport.Zoom,
                        enableGeometryRealizations: false);
                    if (_backgroundWorker.TrySchedule(
                            document,
                            viewport,
                            backgroundOptions,
                            chunk.Entities,
                            out var requestId))
                    {
                        chunk.PendingRecordingId = requestId;
                        _backgroundChunks.Add(requestId, chunk);
                        IsBackgroundRecordingWaiting = true;
                    }

                    // One worker owns one context. Keep foreground cache preparation responsive
                    // while that context records the selected chunk.
                    return true;
                }

                chunk.CommandList = RecordChunk(
                    context,
                    document,
                    viewport,
                    buildOptions,
                    chunk,
                    drawEntity);
                if (chunk.CommandList is not null)
                {
                    chunk.EstimatedBytes = EstimateCommandListBytes(chunk);
                    chunk.UsesRealizations = buildOptions.EnableGeometryRealizations;
                    chunk.LastUsed = ++_usageStamp;
                    _statistics.RecordCommandListBuild();
                    TrimToBudget(chunk);
                }
                else
                    chunk.BuildFailed = true;

                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >=
                    BuildBudgetMilliseconds)
                {
                    return profile.HasPendingBuilds;
                }
            }
        }

        IsBackgroundRecordingWaiting = profile.HasPendingBuilds && _backgroundWorker.IsWaitingForResults;
        return profile.HasPendingBuilds;
    }

    internal bool CanReplayCompletely(CadDocument document, CadViewport viewport, CadRenderOptions options)
    {
        ThrowIfDisposed();
        EnsureDocument(document);
        if (options.ActiveLayoutId is not null || options.HiddenEntityIds.Count > 0 ||
            !_profiles.TryGetValue(RenderProfileKey.Create(options, viewport.Zoom), out var profile) ||
            options.IsLevelOfDetailEnabled && profile.EntityCount >= 1024 && profile.HasPendingBuilds)
            return false;
        var bounds = Direct2DEntityVisibility.ResolveRenderWorldBounds(viewport, options);
        var padding = Direct2DEntityVisibility.ResolveBroadPhasePadding(_resourceCache, viewport, options);
        foreach (var chunk in profile.Chunks)
            if (IntersectsRenderBounds(chunk.Bounds, bounds, padding) && chunk.CommandList is null)
                return false;
        return true;
    }

    public bool TryDraw(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        CadHandleScene? handleScene,
        Action<ID2D1DeviceContext, CadDocument, CadEntity, CadViewport, CadRenderOptions> drawEntity,
        Action<ID2D1DeviceContext, CadDocument, CadViewport, CadSelectionEntityReference, CadRenderOptions> drawSelectionEntity)
    {
        ThrowIfDisposed();
        EnsureDocument(document);
        var key = RenderProfileKey.Create(options, viewport.Zoom);
        if (options.ActiveLayoutId is not null ||
            !_profiles.TryGetValue(key, out var profile))
        {
            return false;
        }

        profile.LastUsed = ++_usageStamp;
        var renderBounds = Direct2DEntityVisibility.ResolveRenderWorldBounds(viewport, options);
        var renderPadding = Direct2DEntityVisibility.ResolveBroadPhasePadding(
            _resourceCache,
            viewport,
            options);
        if (options.IsLevelOfDetailEnabled &&
            profile.EntityCount >= 1024 &&
            profile.HasPendingBuilds)
        {
            return false;
        }

        foreach (var chunk in profile.Chunks)
        {
            if (!IntersectsRenderBounds(chunk.Bounds, renderBounds, renderPadding))
                continue;
            if (AreAllTopLevelEntitiesHidden(chunk, options.HiddenEntityIds) &&
                !ContainsInlineSelectionDependency(chunk, handleScene))
                continue;

            if (chunk.CommandList is not null &&
                !ContainsHiddenDependency(chunk, options.HiddenEntityIds) &&
                !ContainsInlineSelectionDependency(chunk, handleScene))
            {
                // Rebased chunks restore their anchor in double precision before the float replay.
                using (Direct2DCoordinateSystem.PushOrigin(context, chunk.RecordingAnchor))
                {
                    context.DrawImage(
                        chunk.CommandList,
                        null,
                        null,
                        InterpolationMode.Linear,
                        CompositeMode.SourceOver);
                }
                _statistics.RecordCommandListReplay();
                _statistics.RecordVisibleEntities(chunk.RecordedEntityCount);
                chunk.LastUsed = ++_usageStamp;
                continue;
            }

            var fallbackStarted = Stopwatch.GetTimestamp();
            try
            {
                foreach (var entity in chunk.Entities)
                {
                    if (handleScene?.TryGetSelectionReference(entity.Id, out var reference) == true &&
                        reference is not null)
                    {
                        drawSelectionEntity(context, document, viewport, reference, options);
                        continue;
                    }

                    if (!Direct2DEntityVisibility.TryResolveVisibleEntity(
                            document,
                            viewport,
                            options,
                            _resourceCache,
                            entity,
                            renderBounds,
                            out var visible))
                    {
                        continue;
                    }

                    _statistics.RecordVisibleEntity();
                    _statistics.RecordEntitySubmission();
                    _statistics.RecordFallbackEntity();
                    drawEntity(context, document, visible.Entity, viewport, options);
                }
            }
            finally
            {
                _statistics.RecordCpuEntitySubmission(
                    Stopwatch.GetElapsedTime(fallbackStarted).TotalMilliseconds);
            }
        }

        return true;
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        LastInvalidatedChunkCount = 0;
        ThrowIfDisposed();
        EnsureDocument(document);
        if (changes.AffectsDocumentStructure || changes.AffectsLayerOrder || changes.AffectsViewSettings)
        {
            ClearChunkCaches();
            return;
        }

        const CadEntityChangeKind visualChanges =
            CadEntityChangeKind.Geometry |
            CadEntityChangeKind.Appearance |
            CadEntityChangeKind.Visibility |
            CadEntityChangeKind.EmbeddedData |
            CadEntityChangeKind.Opacity |
            CadEntityChangeKind.Rotation;
        const CadEntityChangeKind planChanges = CadEntityChangeKind.Created | CadEntityChangeKind.Deleted |
            CadEntityChangeKind.DrawOrder | CadEntityChangeKind.Layer | CadEntityChangeKind.Fill;
        if (!changes.EntityChanges.Any(change => (change.Kind & (visualChanges | planChanges)) != 0))
            return;
        // Resource updates follow this call and must not race the recorder.
        CancelBackgroundRecordings();
        _invalidOwners.Clear();
        foreach (var change in changes.EntityChanges)
        {
            var crossedPrecisionBoundary = (change.Kind & CadEntityChangeKind.Geometry) != 0 &&
                                           HasCrossedPrecisionBoundary(document, change.EntityId);
            if (!crossedPrecisionBoundary &&
                (change.Kind & planChanges) == 0 &&
                (change.Kind & (CadEntityChangeKind.Geometry | CadEntityChangeKind.Metadata)) !=
                (CadEntityChangeKind.Geometry | CadEntityChangeKind.Metadata))
                continue;
            if (!document.TryGetEntity(change.EntityId, out var entity) || entity is null)
            {
                ClearChunkCaches();
                return;
            }
            if (crossedPrecisionBoundary || (change.Kind & planChanges) != 0 || entity is CadBlockReference)
                CollectDependentOwners(document, entity.OwnerBlockId);
        }
        foreach (var owner in _invalidOwners)
        {
            _chunkPlans.Remove(owner);
            _plannedRebasedEntities.Remove(owner);
            _planBuilders.Remove(owner);
        }
        foreach (var key in _profiles.Keys.Where(key => _invalidOwners.Contains(key.OwnerBlockId)).ToArray())
        {
            _profiles[key].Dispose();
            _profiles.Remove(key);
        }
        _invalidOwners.Clear();
        foreach (var profile in _profiles.Values)
            LastInvalidatedChunkCount += profile.Invalidate(changes.EntityChanges, visualChanges);
    }

    /// <summary>
    /// True when <paramref name="view"/> mostly overlaps a view seen recently (which then becomes the most
    /// recent); otherwise remembers it, dropping the oldest, and returns false.
    /// </summary>
    /// <summary>
    /// A chunk evicted for the budget stays on the immediate path while the view it was evicted in is still
    /// shown, or recording it would only evict another (the view needs more than the budget). Once the view
    /// has moved on, and its backoff has passed, it may be recorded again: coming back to a view rebuilds it,
    /// while layout viewports taking turns, each evicting the other's, settle as the backoff grows.
    /// </summary>
    private void AllowDueBudgetRebuilds(CadRectD view)
    {
        if (!_hasBudgetEvictions)
            return;
        var now = Stopwatch.GetTimestamp();
        var remaining = false;
        foreach (var cachedProfile in _profiles.Values)
        foreach (var chunk in cachedProfile.Chunks)
        {
            if (!chunk.WasBudgetEvicted)
                continue;
            if (now >= chunk.RebuildAllowedAt && !IsSameView(view, chunk.BudgetEvictionView))
                chunk.AllowRebuildAfterBudgetEviction();
            else
                remaining = true;
        }
        _hasBudgetEvictions = remaining;
    }

    // Views overlapping by at least half the larger one count as the same view: a pan of a few pixels.
    private static bool IsSameView(CadRectD first, CadRectD second)
    {
        var overlap = first.Intersection(second);
        var larger = Math.Max(first.Width * first.Height, second.Width * second.Height);
        return !overlap.IsEmpty && larger > 0 && overlap.Width * overlap.Height >= larger / 2;
    }

    public void InvalidateEntity(EntityId entityId)
    {
        ThrowIfDisposed();
        CancelBackgroundRecordings();
        foreach (var profile in _profiles.Values)
            profile.Invalidate(entityId);
    }

    /// <summary>
    /// Releases recordings that keep realizations of <paramref name="entityIds"/> alive after the realization
    /// budget evicted them, so that memory is actually freed. Only foreground recordings made with
    /// realizations hold any (background recordings never use them, and are left running). Recordings drawn
    /// this frame are kept: recording them again would only evict again. Nothing changed in the drawing, so
    /// the failure and budget guards stay as they are.
    /// </summary>
    public void ReleaseRealizationUsers(IReadOnlyCollection<EntityId> entityIds)
    {
        ThrowIfDisposed();
        if (entityIds.Count == 0)
            return;
        // The current view's profile is kept whole: when tiles serve the frame its chunks are not replayed,
        // yet releasing them makes preparation record them again (with their realizations), which the
        // budget evicts again. Eviction takes the oldest scales first, so other profiles are what it freed.
        RenderProfile? currentProfile = null;
        foreach (var profile in _profiles.Values)
            if (currentProfile is null || profile.LastUsed > currentProfile.LastUsed)
                currentProfile = profile;
        foreach (var profile in _profiles.Values)
        {
            if (!ReferenceEquals(profile, currentProfile))
                profile.ReleaseRealizationUsers(entityIds, _frameStartStamp);
        }
    }

    public void Clear()
    {
        ThrowIfDisposed();
        CancelBackgroundRecordings();
        ClearChunkCaches();
        _document = null;
    }

    private bool HasCrossedPrecisionBoundary(CadDocument document, EntityId entityId) =>
        document.TryGetEntity(entityId, out var entity) &&
        entity is not null &&
        _plannedRebasedEntities.TryGetValue(entity.OwnerBlockId, out var rebased) &&
        rebased.Contains(entityId) != _resourceCache.RequiresPrecision(document, entity);

    /// <summary>
    /// Content near the origin is recorded in world coordinates, exactly as before rebasing existed.
    /// A chunk with content far from the origin is recorded relative to its own centre; every far
    /// primitive already draws from local geometry through a double-precision origin, and block
    /// references compose their transforms in double precision, so only small offsets reach the float
    /// recording. Content that cannot be expressed that way leaves the chunk on the immediate path.
    /// </summary>
    private bool TryResolveRecordingAnchor(CadDocument document, RenderChunk chunk, out CadPointD anchor)
    {
        anchor = default;
        var rebased = false;
        foreach (var entity in chunk.Entities)
        {
            if (IsVisibleForRecording(document, entity) &&
                _resourceCache.RequiresPrecision(document, entity))
            {
                rebased = true;
                break;
            }
        }

        if (!rebased)
            return true;
        if (chunk.Bounds.IsEmpty)
            return false;

        anchor = chunk.Bounds.Center;
        foreach (var entity in chunk.Entities)
        {
            if (!IsVisibleForRecording(document, entity))
                continue;
            if (entity is CadBlockReference)
            {
                if (!entity.Bounds.IsEmpty &&
                    !Direct2DCoordinateSystem.IsWithinAnchorReach(entity.Bounds, anchor))
                    return false;
                continue;
            }

            // Absolute coordinates would be shifted by the anchor in float, losing the precision rebasing is for.
            if (!_resourceCache.TryGetEntityResources(entity.Id, out var resources) ||
                resources?.LocalEntity is null ||
                !Direct2DCoordinateSystem.IsWithinAnchorReach(resources.GeometryOrigin, anchor))
                return false;
        }

        return true;
    }

    private RenderProfile BuildProfile(
        RenderProfileKey key,
        IReadOnlyList<RenderChunkPlan> plans)
    {
        var chunks = new RenderChunk[plans.Count];
        for (var index = 0; index < plans.Count; index++)
        {
            var plan = plans[index];
            var bounds = CadRectD.Empty;
            foreach (var entity in plan.Entities)
                bounds = bounds.Union(entity.Bounds);
            chunks[index] = new RenderChunk(
                plan.Entities,
                plan.DependencyEntityIds,
                bounds,
                plan.IsCacheable,
                AdjustEstimatedBytes);
        }

        return new RenderProfile(key, chunks);
    }

    private RenderChunkPlan CreateChunkPlan(
        CadDocument document,
        IReadOnlyList<CadEntity> entities,
        bool isCacheable,
        Dictionary<BlockId, IReadOnlyList<EntityId>> blockDependencies)
    {
        var dependencies = new HashSet<EntityId>();
        foreach (var entity in entities)
        {
            dependencies.Add(entity.Id);
            if (entity is not CadBlockReference reference)
                continue;

            foreach (var dependency in ResolveBlockDependencies(
                         document,
                         reference.DefinitionBlockId,
                         blockDependencies,
                         []))
            {
                dependencies.Add(dependency);
            }
        }

        return new RenderChunkPlan(
            entities,
            dependencies.ToArray(),
            isCacheable);
    }

    private bool IsCacheable(
        CadDocument document,
        CadEntity entity,
        Dictionary<BlockId, bool> blockCacheability,
        HashSet<BlockId> visitingBlocks)
    {
        if (entity is CadOleObject)
            return false;
        if (entity is not CadBlockReference reference)
        {
            return _resourceCache.TryGetEntityResources(entity.Id, out var resources) &&
                   resources is not null &&
                   resources.HatchBrush is null &&
                   // Long solid outlines need viewport-local edge culling. Dashed
                   // paths keep their reusable recording and complete dash phase.
                   !(entity is CadPolyline { Points.Count: >= Direct2DVisiblePolylineStroke.MinimumPointCount,
                       StrokeStyle.DashStyle: CadStrokeDashStyle.Solid } && resources.GraphicLineTypeStrokeStyle is null);
        }
        if (blockCacheability.TryGetValue(reference.DefinitionBlockId, out var cached))
            return cached;
        if (!visitingBlocks.Add(reference.DefinitionBlockId))
            return false;

        try
        {
            if (!document.TryGetBlock(reference.DefinitionBlockId, out var definition) ||
                definition is null)
            {
                return false;
            }

            var cacheable = true;
            foreach (var child in _entityOrderCache.GetOrderedEntities(document, definition.Id))
            {
                if (!IsCacheable(document, child, blockCacheability, visitingBlocks))
                {
                    cacheable = false;
                    break;
                }
            }

            blockCacheability[reference.DefinitionBlockId] = cacheable;
            return cacheable;
        }
        finally
        {
            visitingBlocks.Remove(reference.DefinitionBlockId);
        }
    }

    private IReadOnlyList<EntityId> ResolveBlockDependencies(
        CadDocument document,
        BlockId blockId,
        Dictionary<BlockId, IReadOnlyList<EntityId>> cache,
        HashSet<BlockId> visitingBlocks)
    {
        if (cache.TryGetValue(blockId, out var cached))
            return cached;
        if (!visitingBlocks.Add(blockId))
            return [];

        var dependencies = new HashSet<EntityId>();
        foreach (var child in _entityOrderCache.GetOrderedEntities(document, blockId))
        {
            dependencies.Add(child.Id);
            if (child is not CadBlockReference nested)
                continue;
            foreach (var dependency in ResolveBlockDependencies(
                         document,
                         nested.DefinitionBlockId,
                         cache,
                         visitingBlocks))
            {
                dependencies.Add(dependency);
            }
        }

        visitingBlocks.Remove(blockId);
        cached = dependencies.ToArray();
        cache[blockId] = cached;
        return cached;
    }

    private ID2D1CommandList? RecordChunk(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        RenderChunk chunk,
        Action<ID2D1DeviceContext, CadDocument, CadEntity, CadViewport, CadRenderOptions> drawEntity)
    {
        if (!TryResolveRecordingAnchor(document, chunk, out var anchor))
            return null;

        // GetTarget adds a reference; an undisposed wrapper keeps the target and its device alive forever.
        using var previousTarget = context.Target;
        var previousTransform = context.Transform;
        var previousAntialiasMode = context.AntialiasMode;
        var previousTextAntialiasMode = context.TextAntialiasMode;
        var previousPrimitiveBlend = context.PrimitiveBlend;
        var commandList = context.CreateCommandList();
        using var realizationScaleScope =
            _resourceCache.PushGeometryRealizationScale(viewport.Zoom);
        using var recordingScope = _resourceCache.StyleResources.BeginCommandListRecording();
        var anchorFrame = default(Direct2DCoordinateSystem.Scope);
        var isDrawing = false;
        var completed = false;
        try
        {
            context.Target = commandList;
            // The identity frame for content near the origin; the chunk's own anchor otherwise.
            anchorFrame = Direct2DCoordinateSystem.PushAbsolute(
                context,
                CadMatrixD.CreateTranslation(-anchor.X, -anchor.Y));
            context.AntialiasMode = options.IsAntialiasingEnabled
                ? AntialiasMode.PerPrimitive
                : AntialiasMode.Aliased;
            context.TextAntialiasMode = options.IsTextAntialiasingEnabled
                ? TextAntialiasMode.Default
                : TextAntialiasMode.Aliased;
            context.PrimitiveBlend = PrimitiveBlend.SourceOver;
            context.BeginDraw();
            isDrawing = true;

            var recordedCount = 0;
            foreach (var entity in chunk.Entities)
            {
                if (!IsVisibleForRecording(document, entity))
                    continue;
                drawEntity(context, document, entity, viewport, options);
                recordedCount++;
            }

            var result = context.EndDraw();
            isDrawing = false;
            if (result.Failure)
                return null;

            context.Target = previousTarget;
            commandList.Close();
            chunk.RecordedEntityCount = recordedCount;
            chunk.RecordingAnchor = anchor;
            completed = true;
            return commandList;
        }
        finally
        {
            if (isDrawing)
                context.EndDraw();
            anchorFrame.Dispose();
            context.Target = previousTarget;
            context.PrimitiveBlend = previousPrimitiveBlend;
            context.TextAntialiasMode = previousTextAntialiasMode;
            context.AntialiasMode = previousAntialiasMode;
            context.Transform = previousTransform;
            if (!completed)
                commandList.Dispose();
        }
    }

    private static bool IsVisibleForRecording(CadDocument document, CadEntity entity)
    {
        return !entity.IsErased &&
               entity.IsVisible &&
               document.TryGetLayer(entity.LayerId, out var layer) &&
               layer is { IsVisible: true, IsFrozen: false };
    }

    private bool CanRecordInBackground(CadDocument document, RenderChunk chunk)
    {
        // The worker records in the identity frame only.
        if (!TryResolveRecordingAnchor(document, chunk, out var anchor) || anchor != default)
            return false;

        foreach (var entity in chunk.Entities)
        {
            // Block-reference recording owns additional mutable caches. Keep those chunks on
            // the foreground path until block caches have their own worker-local recorder.
            // Images draw through a shared bitmap brush whose opacity the worker would set and whose
            // bitmap the foreground can evict under budget mid-recording, so they stay foreground too.
            if (entity is CadBlockReference or CadImage ||
                !_resourceCache.TryGetEntityResources(entity.Id, out var resources) ||
                resources is null ||
                resources.HatchBrush is not null ||
                resources.BitmapBrush is not null)
            {
                return false;
            }
        }

        return true;
    }

    private bool EnsureBackgroundWorkerReady()
    {
        if (_backgroundWorker.IsReady)
            return true;
        if (_backgroundFactory is null || _backgroundDevice is null)
            return false;

        try
        {
            _backgroundWorker.Reset(_backgroundFactory, _backgroundDevice);
            return _backgroundWorker.IsReady;
        }
        catch
        {
            // Multiple-context recording is an optimization. The foreground recorder remains
            // the correctness path when a driver rejects the additional device context.
            return false;
        }
    }

    private void PublishCompletedBackgroundRecordings()
    {
        while (_backgroundWorker.TryTakeCompleted(out var result))
        {
            using (result)
            {
                if (!_backgroundChunks.Remove(result.RequestId, out var chunk) ||
                    chunk.PendingRecordingId != result.RequestId)
                {
                    continue;
                }

                chunk.PendingRecordingId = 0;
                if (result.IsCancelled)
                    continue;
                if (result.IsFailed)
                {
                    chunk.BuildFailed = true;
                    continue;
                }

                chunk.RecordingAnchor = default;
                chunk.CommandList = result.TakeCommandList();
                if (chunk.CommandList is null)
                {
                    chunk.BuildFailed = true;
                    continue;
                }

                chunk.RecordedEntityCount = result.RecordedEntityCount;
                chunk.EstimatedBytes = EstimateCommandListBytes(chunk);
                chunk.LastUsed = ++_usageStamp;
                _statistics.RecordBackgroundCommandListBuild(
                    result.ElapsedMilliseconds);
                TrimToBudget(chunk);
            }
        }
    }

    private void CancelBackgroundRecordings(bool waitForResources = true)
    {
        if (waitForResources)
            _backgroundWorker.CancelAndWait();
        else
            _backgroundWorker.CancelPending();
        foreach (var (requestId, chunk) in _backgroundChunks)
        {
            if (chunk.PendingRecordingId == requestId)
                chunk.PendingRecordingId = 0;
        }
        _backgroundChunks.Clear();
    }

    private static CadRenderOptions CreateBuildOptions(
        CadRenderOptions options,
        double viewportZoom,
        bool? enableGeometryRealizations = null) => new()
        {
            ActiveOwnerBlockId = options.ActiveOwnerBlockId,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsAntialiasingEnabled = options.IsAntialiasingEnabled,
            IsTextAntialiasingEnabled = options.IsTextAntialiasingEnabled,
            IsLevelOfDetailEnabled = options.IsLevelOfDetailEnabled,
            AllowApproximateTileScaleFallback = options.AllowApproximateTileScaleFallback,
            IsBackgroundChunkRecordingEnabled = options.IsBackgroundChunkRecordingEnabled,
            EnableGeometryRealizations =
                enableGeometryRealizations ?? options.EnableGeometryRealizations,
            TransformScaleMultiplier = viewportZoom,
            KeepStrokeWidthScreenConstant = options.KeepStrokeWidthScreenConstant,
            MinimumScreenStrokeWidth = options.MinimumScreenStrokeWidth,
            EntityLineWeightWorldScale = options.EntityLineWeightWorldScale,
            HiddenEntityIds = CadRenderOptions.NoHiddenEntities
        };

    private static bool CanUse(CadRenderOptions options, int entityCount)
    {
        return options.ActiveLayoutId is null &&
               entityCount >= MinimumEntityCount;
    }

    private static bool IntersectsRenderBounds(
        CadRectD chunkBounds,
        CadRectD? renderBounds,
        double padding)
    {
        if (renderBounds is null || chunkBounds.IsEmpty)
            return true;

        var paintBounds = chunkBounds.Inflate(padding);
        return paintBounds.Intersects(renderBounds.Value) ||
               paintBounds.Contains(renderBounds.Value.Center) ||
               renderBounds.Value.Contains(paintBounds);
    }

    private static bool ContainsHiddenDependency(
        RenderChunk chunk,
        IReadOnlySet<EntityId> hiddenEntityIds)
    {
        if (hiddenEntityIds.Count == 0)
            return false;
        foreach (var entityId in chunk.DependencyEntityIds)
        {
            if (hiddenEntityIds.Contains(entityId))
                return true;
        }

        return false;
    }

    private static bool ContainsInlineSelectionDependency(
        RenderChunk chunk,
        CadHandleScene? handleScene)
    {
        if (handleScene is null || handleScene.SelectionReferenceCount == 0)
            return false;

        foreach (var entityId in chunk.DependencyEntityIds)
        {
            if (handleScene.TryGetSelectionReference(entityId, out _))
                return true;
        }

        return false;
    }

    private static bool AreAllTopLevelEntitiesHidden(
        RenderChunk chunk,
        IReadOnlySet<EntityId> hiddenEntityIds)
    {
        if (hiddenEntityIds.Count == 0 || chunk.Entities.Count == 0)
            return false;

        foreach (var entity in chunk.Entities)
        {
            if (!hiddenEntityIds.Contains(entity.Id))
                return false;
        }

        return true;
    }

    private static long EstimateCommandListBytes(RenderChunk chunk) =>
        4L * 1024 +
        chunk.RecordedEntityCount * 256L +
        chunk.DependencyEntityIds.Count * 32L;

    private void TrimToBudget(RenderChunk protectedChunk)
    {
        var overflow = EstimatedBytes - BudgetBytes;
        if (overflow <= 0)
            return;

        try
        {
            foreach (var profile in _profiles.Values)
            foreach (var chunk in profile.Chunks)
            {
                if (!ReferenceEquals(chunk, protectedChunk) && chunk.CommandList is not null)
                    _evictionCandidates.Add(chunk, chunk.LastUsed);
            }

            while (overflow > 0 && _evictionCandidates.TryTake(out var chunk))
            {
                overflow -= chunk.EstimatedBytes;
                chunk.EvictForBudget(_preparedView, BudgetEvictionRetryDelay);
                _hasBudgetEvictions = true;
                _statistics.RecordGpuCacheEviction();
            }
        }
        finally
        {
            _evictionCandidates.Clear();
        }
    }

    internal void MarkFrameStart() => _frameStartStamp = _usageStamp;

    /// <summary>
    /// Releases least recently used command lists until <paramref name="bytesToFree"/> bytes are freed.
    /// Unless <paramref name="includeCurrentView"/> is set, the most recently used profile is kept whole:
    /// it covers the whole owner at the current zoom, and any chunk missing from it disables replay of
    /// the profile until rebuilt. Released chunks stay eligible for rebuilding. Returns the bytes freed.
    /// </summary>
    internal long TrimLeastRecentlyUsed(long bytesToFree, bool includeCurrentView)
    {
        if (bytesToFree <= 0)
            return 0;

        RenderProfile? currentProfile = null;
        foreach (var profile in _profiles.Values)
            if (currentProfile is null || profile.LastUsed > currentProfile.LastUsed)
                currentProfile = profile;

        var freed = 0L;
        try
        {
            foreach (var profile in _profiles.Values)
            {
                if (!includeCurrentView && ReferenceEquals(profile, currentProfile))
                    continue;
                foreach (var chunk in profile.Chunks)
                {
                    if (chunk.CommandList is not null &&
                        (includeCurrentView || chunk.LastUsed <= _frameStartStamp))
                        _evictionCandidates.Add(chunk, chunk.LastUsed);
                }
            }

            while (freed < bytesToFree && _evictionCandidates.TryTake(out var chunk))
            {
                freed += chunk.EstimatedBytes;
                chunk.Release();
                _statistics.RecordGpuCacheEviction();
            }
        }
        finally
        {
            _evictionCandidates.Clear();
        }

        return freed;
    }

    private void CollectDependentOwners(CadDocument document, BlockId ownerId)
    {
        var pending = new Stack<BlockId>();
        if (_invalidOwners.Add(ownerId))
            pending.Push(ownerId);
        while (pending.TryPop(out var owner))
        {
            foreach (var id in document.GetBlockReferenceIds(owner))
            {
                if (document.TryGetEntity(id, out var entity) && entity is { IsErased: false } &&
                    _invalidOwners.Add(entity.OwnerBlockId))
                    pending.Push(entity.OwnerBlockId);
            }
        }
    }

    private void EnsureDocument(CadDocument document)
    {
        if (ReferenceEquals(_document, document))
            return;
        ClearChunkCaches();
        _document = document;
    }

    private void TrimProfiles(RenderProfileKey currentKey)
    {
        if (_profiles.Count > MaximumProfiles)
            CancelBackgroundRecordings(waitForResources: false);
        while (_profiles.Count > MaximumProfiles)
        {
            RenderProfile? oldest = null;
            foreach (var pair in _profiles)
            {
                if (!pair.Key.Equals(currentKey) &&
                    (oldest is null || pair.Value.LastUsed < oldest.LastUsed))
                    oldest = pair.Value;
            }
            if (oldest is null)
                break;
            oldest.Dispose();
            _profiles.Remove(oldest.Key);
        }
    }

    private void ClearProfiles()
    {
        foreach (var profile in _profiles.Values)
            profile.Dispose();
        _profiles.Clear();
        _estimatedBytes = 0;
    }

    private void ClearChunkCaches()
    {
        CancelBackgroundRecordings();
        ClearProfiles();
        _chunkPlans.Clear();
        _plannedRebasedEntities.Clear();
        _planBuilders.Clear();
    }

    private void AdjustEstimatedBytes(long delta)
    {
        _estimatedBytes = Math.Max(0, _estimatedBytes + delta);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        ClearChunkCaches();
        _backgroundWorker.Dispose();
        _backgroundFactory = null;
        _backgroundDevice = null;
        _document = null;
        _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DCommandListChunkCache));
    }

    private readonly record struct RenderProfileKey(
        BlockId OwnerBlockId,
        long ZoomBits,
        bool IsAntialiasingEnabled,
        bool IsTextAntialiasingEnabled,
        bool EnableGeometryRealizations,
        bool IsLevelOfDetailEnabled,
        bool KeepStrokeWidthScreenConstant,
        long MinimumScreenStrokeWidthBits,
        long EntityLineWeightWorldScaleBits)
    {
        public static RenderProfileKey Create(CadRenderOptions options, double zoom)
        {
            var quantizedZoom = Direct2DRenderScaleBucket.Quantize(zoom);
            return new RenderProfileKey(
                options.ActiveOwnerBlockId,
                BitConverter.DoubleToInt64Bits(quantizedZoom),
                options.IsAntialiasingEnabled,
                options.IsTextAntialiasingEnabled,
                options.EnableGeometryRealizations,
                options.IsLevelOfDetailEnabled,
                options.KeepStrokeWidthScreenConstant,
                BitConverter.DoubleToInt64Bits(options.MinimumScreenStrokeWidth),
                BitConverter.DoubleToInt64Bits(options.EntityLineWeightWorldScale));
        }

    }

    private sealed record RenderChunkPlan(
        IReadOnlyList<CadEntity> Entities,
        IReadOnlyList<EntityId> DependencyEntityIds,
        bool IsCacheable);

    private sealed class RenderChunkPlanBuilder
    {
        private readonly Direct2DCommandListChunkCache _owner;
        private readonly CadDocument _document;
        private readonly IReadOnlyList<CadEntity> _orderedEntities;
        private readonly IReadOnlySet<EntityId>? _preparedChunkBreaks;
        private readonly List<RenderChunkPlan> _plans = [];
        private readonly List<CadEntity> _pending = new(EntitiesPerChunk);
        private readonly Dictionary<BlockId, bool> _blockCacheability = [];
        private readonly Dictionary<BlockId, IReadOnlyList<EntityId>> _blockDependencies = [];
        private readonly HashSet<BlockId> _visitingBlocks = [];
        private readonly HashSet<EntityId> _rebasedEntityIds = [];
        private CadRectD _pendingBounds = CadRectD.Empty;
        private double _pendingFootprint;
        private bool _pendingRebased;
        private int _nextEntityIndex;

        public IReadOnlyList<RenderChunkPlan> Plans => _plans;
        public IReadOnlySet<EntityId> RebasedEntityIds => _rebasedEntityIds;
        public bool IsComplete { get; private set; }

        public RenderChunkPlanBuilder(
            Direct2DCommandListChunkCache owner,
            CadDocument document,
            BlockId ownerBlockId,
            IReadOnlyList<CadEntity> orderedEntities)
        {
            _owner = owner;
            _document = document;
            _orderedEntities = orderedEntities;
            _preparedChunkBreaks = owner._entityOrderCache.GetAdaptiveChunkBreakEntityIds(
                document,
                ownerBlockId);
        }

        public bool BuildStep(double budgetMilliseconds)
        {
            if (IsComplete)
                return true;

            var started = Stopwatch.GetTimestamp();
            var processed = 0;
            while (_nextEntityIndex < _orderedEntities.Count)
            {
                Process(_orderedEntities[_nextEntityIndex++]);
                processed++;
                if (processed > 0 &&
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds >= budgetMilliseconds)
                {
                    return false;
                }
            }

            FlushCacheable();
            IsComplete = true;
            return true;
        }

        private void Process(CadEntity entity)
        {
            _visitingBlocks.Clear();
            var rebased = _owner._resourceCache.RequiresPrecision(_document, entity);
            if (rebased)
                _rebasedEntityIds.Add(entity.Id);
            if (_owner.IsCacheable(
                    _document,
                    entity,
                    _blockCacheability,
                    _visitingBlocks) &&
                (!rebased || CanRebase(entity)))
            {
                // Keep near and far content apart, and far chunks compact around their anchor.
                if (_pending.Count > 0 &&
                    (rebased != _pendingRebased ||
                     rebased && !FitsRebasedChunk(_pendingBounds.Union(entity.Bounds))))
                    FlushCacheable();
                if (_pending.Count > 0 && _preparedChunkBreaks?.Contains(entity.Id) == true)
                    FlushCacheable();
                if (Direct2DAdaptiveChunkPlanner.ShouldFlushBefore(
                        _pending.Count,
                        MinimumSpatialChunkEntityCount,
                        EntitiesPerChunk,
                        _pendingBounds,
                        _pendingFootprint,
                        entity.Bounds))
                {
                    FlushCacheable();
                }

                if (_pending.Count == 0)
                    _pendingRebased = rebased;
                _pending.Add(entity);
                _pendingBounds = _pendingBounds.Union(entity.Bounds);
                _pendingFootprint += Direct2DAdaptiveChunkPlanner.EstimateFootprint(entity.Bounds);
                return;
            }

            FlushCacheable();
            _plans.Add(_owner.CreateChunkPlan(
                _document,
                [entity],
                isCacheable: false,
                _blockDependencies));
        }

        // A block reference composes each child relative to the chunk anchor, so all of it must be in reach
        // of its own centre. Far primitives draw from local geometry and fit any chunk of their own.
        private static bool CanRebase(CadEntity entity) =>
            entity is not CadBlockReference ||
            entity.Bounds.IsEmpty ||
            Direct2DCoordinateSystem.IsWithinAnchorReach(entity.Bounds, entity.Bounds.Center);

        private static bool FitsRebasedChunk(CadRectD bounds) =>
            bounds.IsEmpty ||
            bounds.Width <= Direct2DCoordinateSystem.AnchorReach &&
            bounds.Height <= Direct2DCoordinateSystem.AnchorReach;

        private void FlushCacheable()
        {
            if (_pending.Count == 0)
                return;

            _plans.Add(_owner.CreateChunkPlan(
                _document,
                _pending.ToArray(),
                isCacheable: true,
                _blockDependencies));
            _pending.Clear();
            _pendingBounds = CadRectD.Empty;
            _pendingFootprint = 0;
        }
    }

    private sealed class RenderProfile : IDisposable
    {
        private readonly Dictionary<EntityId, List<RenderChunk>> _chunksByDependency = [];

        public RenderProfileKey Key { get; }
        public IReadOnlyList<RenderChunk> Chunks { get; }
        public int EntityCount { get; }
        public bool HasPendingBuilds
        {
            get
            {
                foreach (var chunk in Chunks)
                {
                    if (chunk.IsCacheable &&
                        chunk.CommandList is null &&
                        !chunk.BuildFailed &&
                        !chunk.WasBudgetEvicted)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
        public long LastUsed { get; set; }
        public RenderProfile(RenderProfileKey key, IReadOnlyList<RenderChunk> chunks)
        {
            Key = key;
            Chunks = chunks;
            foreach (var chunk in chunks)
            {
                EntityCount += chunk.Entities.Count;
                foreach (var entityId in chunk.DependencyEntityIds)
                {
                    if (!_chunksByDependency.TryGetValue(entityId, out var dependentChunks))
                    {
                        dependentChunks = [];
                        _chunksByDependency.Add(entityId, dependentChunks);
                    }

                    dependentChunks.Add(chunk);
                }
            }
        }

        private readonly HashSet<RenderChunk> _invalidatedChunks = [];

        public int Invalidate(IReadOnlyList<CadEntityChange> changes, CadEntityChangeKind kinds)
        {
            try
            {
                foreach (var change in changes)
                {
                    if ((change.Kind & kinds) == 0 ||
                        !_chunksByDependency.TryGetValue(change.EntityId, out var chunks))
                        continue;
                    foreach (var chunk in chunks)
                    {
                        if (_invalidatedChunks.Add(chunk))
                            chunk.Invalidate();
                    }
                }
                return _invalidatedChunks.Count;
            }
            finally { _invalidatedChunks.Clear(); }
        }

        public void Invalidate(EntityId entityId)
        {
            if (!_chunksByDependency.TryGetValue(entityId, out var chunks))
                return;
            foreach (var chunk in chunks)
                chunk.Invalidate();
        }

        public void ReleaseRealizationUsers(IReadOnlyCollection<EntityId> entityIds, long frameStartStamp)
        {
            foreach (var entityId in entityIds)
            {
                if (!_chunksByDependency.TryGetValue(entityId, out var chunks))
                    continue;
                foreach (var chunk in chunks)
                {
                    if (chunk.UsesRealizations && chunk.CommandList is not null && chunk.LastUsed <= frameStartStamp)
                        chunk.Release();
                }
            }
        }

        public void Dispose()
        {
            foreach (var chunk in Chunks)
                chunk.Dispose();
            _chunksByDependency.Clear();
        }
    }

    private sealed class RenderChunk : IDisposable
    {
        private readonly Action<long> _estimatedBytesChanged;
        private long _estimatedBytes;

        public IReadOnlyList<CadEntity> Entities { get; }
        public IReadOnlyList<EntityId> DependencyEntityIds { get; }
        public CadRectD Bounds { get; private set; }
        public bool IsCacheable { get; }
        public ID2D1CommandList? CommandList { get; set; }
        /// <summary>World point the command list was recorded relative to; zero for content near the origin.</summary>
        public CadPointD RecordingAnchor { get; set; }
        public long PendingRecordingId { get; set; }
        public int RecordedEntityCount { get; set; }
        public bool BuildFailed { get; set; }
        public bool WasBudgetEvicted { get; private set; }
        /// <summary>Recorded in the foreground with geometry realizations, which the command list keeps alive.</summary>
        public bool UsesRealizations { get; set; }
        public long EstimatedBytes
        {
            get => _estimatedBytes;
            set
            {
                var normalized = Math.Max(0, value);
                var delta = normalized - _estimatedBytes;
                _estimatedBytes = normalized;
                _estimatedBytesChanged(delta);
            }
        }
        public long LastUsed { get; set; }

        public RenderChunk(
            IReadOnlyList<CadEntity> entities,
            IReadOnlyList<EntityId> dependencyEntityIds,
            CadRectD bounds,
            bool isCacheable,
            Action<long> estimatedBytesChanged)
        {
            Entities = entities;
            DependencyEntityIds = dependencyEntityIds;
            Bounds = bounds;
            IsCacheable = isCacheable;
            _estimatedBytesChanged = estimatedBytesChanged;
        }

        public void Invalidate()
        {
            CommandList?.Dispose();
            CommandList = null;
            UsesRealizations = false;
            PendingRecordingId = 0;
            RecordedEntityCount = 0;
            BuildFailed = false;
            WasBudgetEvicted = false;
            BudgetEvictionCount = 0;
            EstimatedBytes = 0;
            Bounds = CadRectD.Empty;
            foreach (var entity in Entities)
                Bounds = Bounds.Union(entity.Bounds);
        }

        /// <summary>Frees the recording; unlike <see cref="EvictForBudget"/> the chunk may be recorded again.</summary>
        public void Release()
        {
            CommandList?.Dispose();
            CommandList = null;
            UsesRealizations = false;
            PendingRecordingId = 0;
            RecordedEntityCount = 0;
            EstimatedBytes = 0;
        }

        public void AllowRebuildAfterBudgetEviction() => WasBudgetEvicted = false;

        public void EvictForBudget(CadRectD view, TimeSpan retryDelay)
        {
            CommandList?.Dispose();
            CommandList = null;
            UsesRealizations = false;
            PendingRecordingId = 0;
            RecordedEntityCount = 0;
            EstimatedBytes = 0;
            WasBudgetEvicted = true;
            BudgetEvictionView = view;
            var backoff = retryDelay.Ticks * (1L << Math.Min(BudgetEvictionCount, 5));
            RebuildAllowedAt = Stopwatch.GetTimestamp() + (long)(backoff * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond);
            BudgetEvictionCount++;
        }

        public CadRectD BudgetEvictionView { get; private set; } = CadRectD.Empty;
        public long RebuildAllowedAt { get; private set; }
        public int BudgetEvictionCount { get; private set; }

        public void Dispose()
        {
            CommandList?.Dispose();
            CommandList = null;
            PendingRecordingId = 0;
            RecordedEntityCount = 0;
            EstimatedBytes = 0;
        }
    }
}
