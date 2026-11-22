using System.Numerics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Scene;
using Direct2dCad.Rendering.Transient;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace Direct2dCad.Rendering.Direct2D.Resources;

internal sealed class Direct2DResourceCache : IDisposable
{
    internal const long GeometryRealizationCacheBudgetBytes = 128L * 1024 * 1024;
    private long _unresolvedRealizationBytes = -1;

    /// <summary>
    /// True when the realization budget has nothing to do: under it, or over it only by what recordings in
    /// use hold, with nothing added since that was found.
    /// </summary>
    internal bool IsGeometryRealizationBudgetSettled(long budgetBytes = GeometryRealizationCacheBudgetBytes)
    {
        var estimatedBytes = GeometryRealizationEstimatedBytes;
        return estimatedBytes <= budgetBytes ||
               _unresolvedRealizationBytes >= 0 && estimatedBytes <= _unresolvedRealizationBytes;
    }
    private readonly Dictionary<EntityId, EntityResourceBucket> _entityResources = [];
    private readonly Direct2DStyleResourceCache _styleResources;
    private readonly Direct2DTextFormatResourceCache _textFormatResources;
    private readonly Direct2DImageBitmapResourceCache _imageBitmapResources;
    private readonly Direct2DGeometryRealizationCache _geometryRealizations = new();
    private readonly Direct2DGeometryFactory _geometryFactory = new();
    private readonly Direct2DHatchTileCache _hatchTiles;
    private Direct2DGeometryPreparationService? _backgroundGeometryPreparation;
    private readonly List<EntityId> _preparationCandidateIds = [];
    private readonly List<EntityId> _preparationQueryIds = [];
    private readonly List<PreparationLayoutViewKey> _preparationLayoutViews = [];
    private PreparationViewKey? _preparationView;
    private float _preparationStrokeWidth;
    private Direct2DLevelOfDetailPreparation? _lodPreparation;
    private float _maximumStrokeWidth;
    private bool _maximumStrokeWidthDirty;
    private bool _disposed;
    private long _imageUsageStamp;
    private long _imageFrameStartStamp;
    private int _localGeometryCount;
    private CadDocument? _precisionDocument;
    private readonly Dictionary<BlockId, bool> _definitionPrecision = [];
    private readonly Dictionary<BlockId, HashSet<BlockId>> _precisionDefinitionParents = [];
    private readonly Dictionary<EntityId, BlockId> _precisionEntityOwners = [];
    private readonly HashSet<BlockId> _precisionVisitedBlocks = [];
    private readonly HashSet<BlockId> _precisionInvalidationVisited = [];
    private readonly Queue<BlockId> _precisionInvalidationQueue = new();
    private bool _precisionChangeSetApplied;
    internal bool HasLocalGeometry => _localGeometryCount > 0;

    // Retained caches no longer switch off for far views or entities: far chunks are recorded relative to
    // their own anchor (see Direct2DCommandListChunkCache). Only content far from a block definition's own
    // origin keeps that definition out of the definition cache.
    internal bool RequiresPrecision(CadDocument document, CadEntity entity)
    {
        if (!entity.Bounds.IsEmpty && Direct2DCoordinateSystem.NeedsOrigin(entity.Bounds.Center)) return true;
        return entity is CadBlockReference reference &&
            (Direct2DCoordinateSystem.NeedsOrigin(reference.Position) || RequiresPrecision(document, reference.DefinitionBlockId));
    }

    internal bool RequiresPrecision(CadDocument document, BlockId definitionBlockId)
    {
        EnsurePrecisionDocument(document);
        if (_definitionPrecision.TryGetValue(definitionBlockId, out var precision)) return precision;
        if (!_precisionVisitedBlocks.Add(definitionBlockId)) return true;
        try
        {
            precision = false;
            foreach (var entity in document.GetEntitiesInBlock(definitionBlockId))
            {
                if (entity.IsErased || !entity.IsVisible) continue;
                _precisionEntityOwners[entity.Id] = entity.OwnerBlockId;
                if (entity is CadBlockReference reference)
                {
                    if (!_precisionDefinitionParents.TryGetValue(reference.DefinitionBlockId, out var parents))
                        _precisionDefinitionParents[reference.DefinitionBlockId] = parents = [];
                    parents.Add(definitionBlockId);
                }
                if (!RequiresPrecision(document, entity)) continue;
                precision = true;
                break;
            }
            _definitionPrecision[definitionBlockId] = precision;
            return precision;
        }
        finally { _precisionVisitedBlocks.Remove(definitionBlockId); }
    }

    private void EnsurePrecisionDocument(CadDocument document)
    {
        if (ReferenceEquals(_precisionDocument, document)) return;
        ClearPrecisionMetadata();
        _precisionDocument = document;
    }

    private void ClearPrecisionMetadata()
    {
        _precisionDocument = null;
        _precisionEntityOwners.Clear();
        ClearPrecisionRequirements();
    }

    private void ClearPrecisionRequirements()
    {
        _definitionPrecision.Clear();
        _precisionDefinitionParents.Clear();
        _precisionVisitedBlocks.Clear();
    }

    private void ApplyPrecisionChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        EnsurePrecisionDocument(document);
        if (changes.AffectsDocumentStructure || (changes.TableChanges & CadDocumentTableChangeKind.BlockMetadata) != 0)
        {
            ClearPrecisionRequirements();
            foreach (var change in changes.EntityChanges)
                if (document.TryGetEntity(change.EntityId, out var entity) && entity is not null)
                    _precisionEntityOwners[change.EntityId] = entity.OwnerBlockId;
                else _precisionEntityOwners.Remove(change.EntityId);
            return;
        }
        const CadEntityChangeKind precisionChanges = CadEntityChangeKind.Created | CadEntityChangeKind.Deleted |
            CadEntityChangeKind.Geometry | CadEntityChangeKind.Visibility | CadEntityChangeKind.Rotation |
            CadEntityChangeKind.Layer | CadEntityChangeKind.EmbeddedData;
        foreach (var change in changes.EntityChanges)
            if ((change.Kind & precisionChanges) != 0)
                ApplyEntityPrecisionChange(document, change.EntityId);
    }

    /// <summary>
    /// Forgets the precision of the definitions an entity belonged to and belongs to now, and of every
    /// definition nesting them. Costs nothing once no definition precision is cached, so deleting many
    /// entities in one change stays linear.
    /// </summary>
    private void ApplyEntityPrecisionChange(CadDocument document, EntityId entityId)
    {
        var knownOwner = _precisionEntityOwners.Remove(entityId, out var previousOwner);
        if (knownOwner)
            InvalidateDefinitionPrecision(previousOwner);
        if (document.TryGetEntity(entityId, out var entity) && entity is not null)
        {
            _precisionEntityOwners[entityId] = entity.OwnerBlockId;
            InvalidateDefinitionPrecision(entity.OwnerBlockId);
        }
        else if (!knownOwner)
        {
            // Removed before this renderer learnt its owner: any definition may have held it.
            _definitionPrecision.Clear();
        }
    }

    private void InvalidateDefinitionPrecision(BlockId definition)
    {
        // Model space and other system owners have no cached precision and no parents, so they end here.
        if (_definitionPrecision.Count == 0)
            return;
        _precisionInvalidationVisited.Clear();
        _precisionInvalidationQueue.Clear();
        _precisionInvalidationVisited.Add(definition);
        _precisionInvalidationQueue.Enqueue(definition);
        while (_precisionInvalidationQueue.TryDequeue(out var affected))
        {
            _definitionPrecision.Remove(affected);
            if (!_precisionDefinitionParents.TryGetValue(affected, out var parents))
                continue;
            foreach (var parent in parents)
                if (_precisionInvalidationVisited.Add(parent))
                    _precisionInvalidationQueue.Enqueue(parent);
        }
    }

    public Direct2DResourceCache(
        Direct2DStyleResourceCache styleResources,
        Direct2DTextFormatResourceCache textFormatResources,
        Direct2DRenderStatisticsCollector statistics,
        ID2D1Factory? d2D1Factory = null,
        IDWriteFactory? writeFactory = null,
        ID2D1DeviceContext? deviceContext = null)
    {
        _styleResources = styleResources;
        _textFormatResources = textFormatResources;
        _imageBitmapResources = new Direct2DImageBitmapResourceCache(deviceContext);
        _hatchTiles = new Direct2DHatchTileCache(statistics, deviceContext);
        _geometryRealizations.Reset(deviceContext);
        Factory = d2D1Factory;
        WriteFactory = writeFactory;
        DeviceContext = deviceContext;
    }

    public ID2D1Factory? Factory { get; private set; }
    public IDWriteFactory? WriteFactory { get; private set; }
    public ID2D1DeviceContext? DeviceContext { get; private set; }
    internal Direct2DHatchTileCache HatchTiles => _hatchTiles;
    internal Direct2DStyleResourceCache StyleResources => _styleResources;
    public long GeometryRealizationEstimatedBytes => _geometryRealizations.EstimatedBytes;
    public long HatchTileEstimatedBytes => _hatchTiles.EstimatedBytes;
    public long ImageBitmapEstimatedBytes => _imageBitmapResources.EstimatedBytes;
    public static long HatchTileCacheBudgetBytes => Direct2DHatchTileCache.CacheBudgetBytes;
    public float MaximumStrokeWidth
    {
        get
        {
            ThrowIfDisposed();
            if (_maximumStrokeWidthDirty)
                RecalculateMaximumStrokeWidth();
            return _maximumStrokeWidth;
        }
    }

    /// <param name="evictedEntityIds">Receives the entities that lost a realization. Recordings that drew
    /// those realizations still hold them, so callers release those recordings for the memory to go.</param>
    /// <param name="heldEntityIds">Entities whose current-scale realizations recordings in use still hold:
    /// evicting those frees nothing (the recording keeps them) and the next direct draw builds a second copy,
    /// so they are skipped and the estimate stays true.</param>
    public int EnforceGeometryRealizationBudget(
        long budgetBytes = GeometryRealizationCacheBudgetBytes,
        ICollection<EntityId>? evictedEntityIds = null,
        IReadOnlySet<EntityId>? heldEntityIds = null)
    {
        ThrowIfDisposed();
        var estimatedBytes = GeometryRealizationEstimatedBytes;
        if (estimatedBytes <= budgetBytes)
        {
            _unresolvedRealizationBytes = -1;
            return 0;
        }
        // A pass that could not get under the budget (recordings hold the rest) is not repeated every frame
        // while the estimate has not grown: it would only scan every entity again to the same end.
        if (heldEntityIds is not null && _unresolvedRealizationBytes >= 0 && estimatedBytes <= _unresolvedRealizationBytes)
            return 0;

        var evictionCount = 0;
        var candidates = new PriorityQueue<
            (EntityId EntityId,
             Direct2DGeometryRealizationCache.EntityCache Cache,
             Direct2DGeometryRealizationCache.Profile Profile),
            long>();
        foreach (var bucket in _entityResources.Values)
        {
            var cache = bucket.GeometryRealizations;
            if (cache is not null && cache.TryGetOldestProfile(out var profile))
                candidates.Enqueue((bucket.EntityId, cache, profile), profile.LastUsed);
        }

        while (estimatedBytes > budgetBytes &&
               candidates.TryDequeue(out var candidate, out _))
        {
            if (heldEntityIds is not null && heldEntityIds.Contains(candidate.EntityId) &&
                candidate.Cache.IsAtNewestScale(candidate.Profile))
                continue;
            if (!candidate.Cache.EvictProfile(candidate.Profile))
                continue;

            evictionCount++;
            evictedEntityIds?.Add(candidate.EntityId);
            estimatedBytes = GeometryRealizationEstimatedBytes;
            if (candidate.Cache.TryGetOldestProfile(out var nextProfile))
                candidates.Enqueue((candidate.EntityId, candidate.Cache, nextProfile), nextProfile.LastUsed);
        }

        _unresolvedRealizationBytes = heldEntityIds is not null && estimatedBytes > budgetBytes ? estimatedBytes : -1;
        return evictionCount;
    }

    public IReadOnlyDictionary<EntityId, EntityResourceBucket> EntityResources => _entityResources;
    internal bool HasVisiblePreparationPending=>_backgroundGeometryPreparation?.HasVisiblePending==true;
    internal bool IsBackgroundGeometryPreparationWaiting => _backgroundGeometryPreparation?.IsWaitingForResults == true;
    internal bool IsLevelOfDetailPreparationWaiting => _lodPreparation?.IsWaitingForResults == true;

    public void ResetDeviceResources(
        ID2D1Factory? d2D1Factory,
        IDWriteFactory? writeFactory,
        ID2D1DeviceContext? deviceContext,
        CadDocument? document = null)
    {
        ClearEntityResources();
        _backgroundGeometryPreparation?.Dispose();
        _backgroundGeometryPreparation = null;
        _imageBitmapResources.Reset(deviceContext);
        _hatchTiles.Reset(deviceContext);
        _geometryRealizations.Reset(deviceContext);
        Factory = d2D1Factory;
        WriteFactory = writeFactory;
        DeviceContext = deviceContext;

        if (document is not null)
            ScheduleBackgroundGeometryPreparation(document);
    }

    internal void ScheduleBackgroundGeometryPreparation(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ThrowIfDisposed();

        _backgroundGeometryPreparation?.Dispose();
        _backgroundGeometryPreparation = Factory is { } factory
            ? new Direct2DGeometryPreparationService(factory)
            : null;
        _backgroundGeometryPreparation?.Schedule(document);
        _preparationView = null;
        _preparationLayoutViews.Clear();
        _preparationStrokeWidth = 0;
        if (_backgroundGeometryPreparation is not null)
        {
            // Include not-yet-prepared wide strokes in the initial visibility query.
            foreach (var entity in document.Entities.Values)
            {
                if (entity.IsErased || !document.Layers.TryGetValue(entity.LayerId, out var layer))
                    continue;
                var graphic = ResolveGraphicStyle(document, entity, layer);
                _preparationStrokeWidth = Math.Max(_preparationStrokeWidth,
                    ResolveStrokeWidth(entity.LineWeight, entity.UseLayerLineWeight,
                        graphic?.LineWeight, layer.LineWeight));
            }
        }
    }

    internal void UpdateVisiblePreparationPriority(
        CadDocument document, CadViewport viewport, CadRenderOptions options)
    {
        if (_backgroundGeometryPreparation is not { } preparation)
            return;
        var key = new PreparationViewKey(viewport.VisibleWorldBounds, viewport.Zoom,
            options.ActiveOwnerBlockId, options.ActiveLayoutId, options.KeepStrokeWidthScreenConstant,
            options.MinimumScreenStrokeWidth, options.EntityLineWeightWorldScale);
        CadLayout? layout = null;
        if (options.ActiveLayoutId is { } layoutId)
            document.TryGetLayout(layoutId, out layout);
        var layoutViewsChanged = UpdateLayoutViews(layout);
        if (_preparationView == key && !layoutViewsChanged)
            return;

        _preparationCandidateIds.Clear();
        if (layout is not null)
        {
            Collect(layout.PaperSpaceBlockId, viewport.VisibleWorldBounds, viewport,
                Direct2DLayoutRenderer.CreatePaperSpaceOptions(layout, options));
            foreach (var modelView in layout.Viewports)
            {
                if (!modelView.IsVisible)
                    continue;
                var paperBounds = modelView.Bounds.Intersection(viewport.VisibleWorldBounds);
                if (paperBounds.IsEmpty)
                    continue;
                var modelViewport = Direct2DLayoutRenderer.CreateModelViewport(viewport, modelView);
                Collect(BlockId.ModelSpace, CadLayoutViewportMapper.PaperToModelBounds(modelView, paperBounds),
                    modelViewport, Direct2DLayoutRenderer.CreateModelViewportOptions(options, modelView, paperBounds));
            }
        }
        else
            Collect(options.ActiveOwnerBlockId, viewport.VisibleWorldBounds, viewport, options);

        preparation.Prioritize(_preparationCandidateIds);
        _preparationView = key;

        void Collect(BlockId owner, CadRectD bounds, CadViewport view, CadRenderOptions viewOptions)
        {
            var padding = Direct2DEntityVisibility.ResolveBroadPhasePadding(this, view, viewOptions,
                Math.Max(_preparationStrokeWidth, MaximumStrokeWidth));
            bounds = bounds.Inflate(padding + Math.Max(viewOptions.MinimumScreenStrokeWidth, 6.0) /
                Math.Max(view.Zoom, double.Epsilon));
            if (options.EntityBoundsQueryInto is { } queryInto)
            {
                _preparationQueryIds.Clear();
                queryInto(owner, bounds, _preparationQueryIds);
                _preparationCandidateIds.AddRange(_preparationQueryIds);
            }
            else if (options.EntityBoundsQuery is { } query)
                _preparationCandidateIds.AddRange(query(owner, bounds));
            else
                foreach (var entity in document.GetEntitiesInBlock(owner))
                    if (!entity.IsErased && entity.Bounds.Intersects(bounds))
                        _preparationCandidateIds.Add(entity.Id);
        }
    }

    private bool UpdateLayoutViews(CadLayout? layout)
    {
        var views = layout?.Viewports;
        var count = views?.Count ?? 0;
        var changed = _preparationLayoutViews.Count != count;
        for (var index = 0; index < count; index++)
        {
            var view = views![index];
            var key = new PreparationLayoutViewKey(view.Id, view.Bounds, view.ModelCenter,
                view.Scale, view.RotationRadians, view.IsVisible);
            if (index == _preparationLayoutViews.Count)
                _preparationLayoutViews.Add(key);
            else if (_preparationLayoutViews[index] != key)
            {
                _preparationLayoutViews[index] = key;
                changed = true;
            }
        }
        if (_preparationLayoutViews.Count > count)
            _preparationLayoutViews.RemoveRange(count, _preparationLayoutViews.Count - count);
        return changed;
    }

    internal bool ApplyBackgroundGeometryPreparation(
        CadDocument document,
        int maximumEntityCount,
        CadViewport? viewport = null,
        CadRenderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ThrowIfDisposed();
        if (_backgroundGeometryPreparation is not { } preparation)
            return false;

        if (viewport is not null && options is not null)
            UpdateVisiblePreparationPriority(document, viewport, options);
        preparation.CaptureStep(new ResourcePreparationBudget(Math.Max(2, maximumEntityCount * 2), TimeSpan.FromMilliseconds(2)));

        var budget = new ResourcePreparationBudget(Math.Max(1, maximumEntityCount), TimeSpan.FromMilliseconds(2));
        while (preparation.TryTakeNext(out var prepared, budget) &&
               prepared is not null)
        {
            try
            {
                RebuildEntityResources(document, prepared.EntityId, prepared);
                preparation.MarkApplied(prepared.EntityId);
            }
            finally
            {
                prepared.Dispose();
            }

        }

        if (preparation.IsPending)
            return true;

        preparation.Dispose();
        _backgroundGeometryPreparation = null;
        _preparationCandidateIds.Clear();
        _preparationQueryIds.Clear();
        _preparationLayoutViews.Clear();
        return false;
    }

    private readonly record struct PreparationViewKey(
        CadRectD Bounds, double Zoom, BlockId Owner, LayoutId? Layout,
        bool KeepStrokeWidthScreenConstant, double MinimumScreenStrokeWidth, double LineWeightWorldScale);

    private readonly record struct PreparationLayoutViewKey(
        LayoutViewportId Id, CadRectD Bounds, CadPointD ModelCenter,
        double Scale, double Rotation, bool Visible);

    public bool TryGetEntityResources(EntityId entityId, out EntityResourceBucket? bucket)
    {
        ThrowIfDisposed();
        if (!_entityResources.TryGetValue(entityId, out bucket)) return false;
        if (bucket.ImageSource is { } image)
        {
            bucket.ImageLastUsed = ++_imageUsageStamp;
            if (bucket.BitmapLease is null)
            {
                bucket.BitmapLease = _imageBitmapResources.Acquire(image);
                if (bucket.Bitmap is not null)
                    bucket.BitmapBrush = CreateImageBitmapBrush(image, bucket);
            }
        }
        return true;
    }

    public void BeginFrame(bool allowRealizations = true)
    {
        ThrowIfDisposed();
        _geometryRealizations.BeginFrame(allowRealizations);
    }

    public void BeginGeometryRealizationBuildBatch()
    {
        ThrowIfDisposed();
        _geometryRealizations.BeginBuildBatch();
    }

    public Direct2DGeometryRealizationStatistics CaptureGeometryRealizationStatistics()
    {
        ThrowIfDisposed();
        return _geometryRealizations.CaptureStatistics();
    }

    public IDisposable PushGeometryRealizationScale(double scaleMultiplier)
    {
        ThrowIfDisposed();
        return _geometryRealizations.PushScaleMultiplier(scaleMultiplier);
    }

    public bool TryDrawFilledGeometry(
        ID2D1DeviceContext context,
        CadEntity entity,
        EntityResourceBucket resources,
        ID2D1Geometry geometry,
        ID2D1Brush brush)
    {
        if (resources.LocalEntity is not null) return false;
        return _geometryRealizations.TryDrawFill(
            context,
            entity,
            resources,
            geometry,
            brush);
    }

    public bool TryDrawStrokedGeometry(
        ID2D1DeviceContext context,
        CadEntity entity,
        EntityResourceBucket resources,
        ID2D1Geometry geometry,
        ID2D1Brush brush,
        float strokeWidth,
        ID2D1StrokeStyle? strokeStyle,
        Direct2DStrokeRealizationStyleKey strokeStyleKey,
        bool strokeWidthChangesWithScale)
    {
        if (resources.LocalEntity is not null) return false;
        return _geometryRealizations.TryDrawStroke(
            context,
            entity,
            resources,
            geometry,
            brush,
            strokeWidth,
            strokeStyle,
            strokeStyleKey,
            strokeWidthChangesWithScale);
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(changes);
        ThrowIfDisposed();
        if (changes.DocumentChanged) ApplyPrecisionChanges(document, changes);
        // That settled precision for the whole change set. The per-entity rebuilds below would otherwise redo it
        // for every entity, and a deleted entity whose owner was just forgotten would look unknown and clear the
        // precision of every definition.
        _precisionChangeSetApplied = changes.DocumentChanged;
        try
        {
            ApplyResourceChanges(document, changes);
        }
        finally
        {
            _precisionChangeSetApplied = false;
        }
    }

    private void ApplyResourceChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        _backgroundGeometryPreparation?.Invalidate(changes.EntityChanges
            .Where(change => (change.Kind & (CadEntityChangeKind.Created | CadEntityChangeKind.Deleted |
                CadEntityChangeKind.Geometry | CadEntityChangeKind.Visibility | CadEntityChangeKind.Fill |
                CadEntityChangeKind.EmbeddedData | CadEntityChangeKind.Layer)) != 0)
            .Select(change => change.EntityId));

        foreach (var change in changes.EntityChanges)
        {
            const CadEntityChangeKind resourceIndependentChanges =
                CadEntityChangeKind.DrawOrder |
                CadEntityChangeKind.Metadata |
                CadEntityChangeKind.Opacity |
                CadEntityChangeKind.Rotation;
            var resourceChanges = change.Kind & ~resourceIndependentChanges;
            // A rebased bucket owns a snapshot, so visual state changes must also
            // refresh that snapshot. Normal world-coordinate buckets stay cheap.
            if (_entityResources.TryGetValue(change.EntityId, out var localBucket) && localBucket.LocalEntity is not null &&
                (change.Kind & ~CadEntityChangeKind.DrawOrder) != 0)
                resourceChanges |= CadEntityChangeKind.Geometry;
            if (resourceChanges == CadEntityChangeKind.None)
            {
                continue;
            }

            const CadEntityChangeKind fullRebuildChanges =
                CadEntityChangeKind.Created |
                CadEntityChangeKind.Deleted |
                CadEntityChangeKind.Visibility |
                CadEntityChangeKind.EmbeddedData;
            if ((resourceChanges & fullRebuildChanges) != 0 ||
                !document.TryGetEntity(change.EntityId, out var entity) ||
                entity is null ||
                !_entityResources.TryGetValue(change.EntityId, out var bucket))
            {
                RebuildEntityResources(document, change.EntityId);
                continue;
            }

            if ((resourceChanges & CadEntityChangeKind.Layer) != 0)
            {
                var reusableDefinition = document.TryGetBlock(entity.OwnerBlockId, out var owner) &&
                    owner is { IsSystem: false };
                if (entity.IsErased || !entity.IsVisible ||
                    !document.TryGetLayer(entity.LayerId, out var layer) || layer is null ||
                    (!reusableDefinition && (!layer.IsVisible || layer.IsFrozen)))
                {
                    RemoveEntity(entity.Id);
                    continue;
                }
                resourceChanges |= CadEntityChangeKind.Appearance;
            }

            if ((resourceChanges & CadEntityChangeKind.Fill) != 0 &&
                entity is CadCircle or CadEllipse or CadRectangle)
            {
                // Primitive fill geometry exists only for hatch clipping. These
                // entities are never geometry-realization candidates, so rebuilding
                // them remains cheap and keeps their resource state atomic.
                RebuildEntityResources(document, change.EntityId);
                continue;
            }

            if ((resourceChanges & CadEntityChangeKind.Geometry) != 0)
                UpdateGeometryResources(document, entity, bucket);

            if ((resourceChanges & CadEntityChangeKind.Fill) != 0)
            {
                UpdateFillResources(document, entity, bucket);
                if (entity is CadSpline)
                {
                    bucket.GeometryRealizations?.Clear();
                    bucket.MediumDetailGeometry?.Dispose();
                    bucket.LowDetailGeometry?.Dispose();
                    bucket.MediumDetailGeometry = bucket.LowDetailGeometry = null;
                    bucket.AreLevelOfDetailGeometriesInitialized = false;
                    bucket.LodRevision++;
                    QueueLevelOfDetail(entity);
                }
            }

            if ((resourceChanges & CadEntityChangeKind.Appearance) != 0)
                UpdateAppearanceResources(document, entity, bucket);
        }
    }

    public void RebuildAll(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ThrowIfDisposed();

        _backgroundGeometryPreparation?.Dispose();
        _backgroundGeometryPreparation = null;
        ClearEntityResources();
        EnsurePrecisionDocument(document);

        foreach (var entity in document.Entities.Values)
            RebuildEntityResources(document, entity.Id);
    }

    public void RebuildEntityResources(
        CadDocument document,
        EntityId entityId,
        Direct2DPreparedGeometry? preparedGeometry = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ThrowIfDisposed();

        EnsurePrecisionDocument(document);
        if (preparedGeometry is null && !_precisionChangeSetApplied)
            ApplyEntityPrecisionChange(document, entityId);
        if (preparedGeometry is null)
            _backgroundGeometryPreparation?.Invalidate(entityId);

        if (!CanCreateDeviceResources())
        {
            RemoveEntity(entityId);
            return;
        }

        if (!document.TryGetEntity(entityId, out var entity) || entity is null)
        {
            RemoveEntity(entityId);
            return;
        }
        _precisionEntityOwners[entity.Id] = entity.OwnerBlockId;

        if (entity.IsErased || !entity.IsVisible)
        {
            RemoveEntity(entityId);
            return;
        }

        if (!document.TryGetLayer(entity.LayerId, out var layer) || layer is null)
        {
            RemoveEntity(entityId);
            return;
        }

        var belongsToReusableBlockDefinition =
            document.TryGetBlock(entity.OwnerBlockId, out var ownerBlock) &&
            ownerBlock is { IsSystem: false };
        if (!belongsToReusableBlockDefinition && (!layer.IsVisible || layer.IsFrozen))
        {
            RemoveEntity(entityId);
            return;
        }

        var newBucket = CreateEntityResources(document, entity, layer, preparedGeometry);
        if (newBucket.IsEmpty)
        {
            newBucket.Dispose();
            RemoveEntity(entityId);
            return;
        }

        _entityResources.Remove(entityId, out var oldBucket);
        if (oldBucket is not null)
        {
            RemoveStrokeWidthContribution(oldBucket);
            if (oldBucket.LocalEntity is not null) _localGeometryCount--;
        }
        _entityResources[entityId] = newBucket;
        if (newBucket.LocalEntity is not null) _localGeometryCount++;
        AddStrokeWidthContribution(newBucket);
        oldBucket?.Dispose();
        QueueLevelOfDetail(entity);
    }

    public void RemoveEntity(EntityId entityId)
    {
        if (_precisionDocument is { } document && !_precisionChangeSetApplied)
            ApplyEntityPrecisionChange(document, entityId);
        _backgroundGeometryPreparation?.Invalidate(entityId);
        if (_entityResources.Remove(entityId, out var bucket))
        {
            if (bucket.LocalEntity is not null) _localGeometryCount--;
            RemoveStrokeWidthContribution(bucket);
            bucket.Dispose();
        }
    }

    /// <summary>Images used after this point count as the current frame's (see <see cref="EvictImageResources"/>).</summary>
    internal void MarkImageFrameStart() => _imageFrameStartStamp = _imageUsageStamp;

    // Called after all retained command lists have been released, so no hidden COM
    // references keep an evicted bitmap alive. Image leases reload on next use, so the images the current
    // frame drew are kept: evicting them only uploaded them again on every frame while the view was over budget.
    internal int EvictImageResources(long targetBytes)
    {
        var removed = 0;
        foreach (var pair in _entityResources.Where(pair => pair.Value.BitmapLease is not null &&
                                                            pair.Value.ImageLastUsed <= _imageFrameStartStamp)
                     .OrderBy(pair => pair.Value.ImageLastUsed).ToArray())
        {
            if (ImageBitmapEstimatedBytes <= targetBytes) break;
            if (pair.Value.BitmapLease is null) continue;
            pair.Value.BitmapBrush?.Dispose();
            pair.Value.BitmapBrush = null;
            pair.Value.BitmapLease.Dispose();
            pair.Value.BitmapLease = null;
            removed++;
        }
        return removed;
    }

    public void ClearCache()
    {
        ClearEntityResources();
        _imageBitmapResources.Clear();
    }

    private EntityResourceBucket CreateEntityResources(
        CadDocument document,
        CadEntity entity,
        CadLayer layer,
        Direct2DPreparedGeometry? preparedGeometry = null)
    {
        var bucket = new EntityResourceBucket(entity.Id);
        var geometryEntity = Direct2DLocalGeometry.Resolve(entity, out var origin);
        bucket.GeometryOrigin = origin;
        bucket.LocalEntity = ReferenceEquals(entity, geometryEntity) ? null : geometryEntity;
        try
        {
            var graphic = ResolveGraphicStyle(document, entity, layer);
            bucket.StrokeWidth = ResolveStrokeWidth(
                entity.LineWeight,
                entity.UseLayerLineWeight,
                graphic?.LineWeight,
                layer.LineWeight);
            bucket.StrokeStyleDefinition = entity.StrokeStyle;
            bucket.GraphicLineTypeId = graphic?.LineTypeId ?? LineTypeId.Continuous;
            if (UsesStrokeBrush(entity))
            {
                var strokeColor = ResolveStrokeColor(document, entity, layer, graphic);
                if (!strokeColor.IsTransparent)
                {
                    bucket.StrokeColor = strokeColor;
                    bucket.StrokeBrushLease = _styleResources.AcquireBrush(strokeColor);
                }
            }
            if (UsesStrokeStyle(entity))
            {
                bucket.StrokeStyleLease = _styleResources.AcquireStrokeStyle(entity.StrokeStyle);
                if (bucket.StrokeStyleLease is null &&
                    graphic is not null &&
                    graphic.LineTypeId != LineTypeId.Continuous &&
                    document.LineTypes.TryGetValue(graphic.LineTypeId, out var lineType))
                {
                    bucket.GraphicLineTypeLease = _styleResources.AcquireLineTypeStrokeStyle(lineType);
                    bucket.GraphicLineType = lineType;
                }
            }

            var hasFillStyle = TryResolveFillStyle(document, entity, out var fillStyle);
            if (preparedGeometry is not null)
            {
                bucket.Geometry = preparedGeometry.TakeGeometry();
                bucket.GeometryComplexity = preparedGeometry.Complexity;
            }
            else
            {
                (bucket.Geometry, bucket.GeometryComplexity) = CreateGeometry(
                    geometryEntity,
                    fillStyle is CadHatchFillStyle);
            }

            if (hasFillStyle)
            {
                switch (fillStyle)
                {
                    case CadGradientFillStyle { IsSolid: true } gradient:
                        var fillColor = gradient.Stops[0].Color;
                        if (!fillColor.IsTransparent)
                            bucket.FillBrushLease = _styleResources.AcquireBrush(fillColor);
                        break;

                    case CadHatchFillStyle hatch when document.TryGetHatchPattern(hatch.PatternId, out var pattern) &&
                                                      pattern is not null:
                        bucket.HatchFillStyle = hatch;
                        bucket.HatchPattern = pattern;
                        bucket.HatchRenderData = new CadTransientHatchFill(
                            hatch.ForegroundColor,
                            hatch.HatchScale,
                            hatch.HatchAngle,
                            hatch.HatchOrigin,
                            pattern.Lines);
                        if (!hatch.ForegroundColor.IsTransparent)
                            bucket.HatchBrushLease = _styleResources.AcquireBrush(hatch.ForegroundColor);
                        break;
                }
            }

            if (entity is CadText text)
            {
                bucket.TextFormatLease = _textFormatResources.Acquire(document, text);
                if (WriteFactory is not null && bucket.TextFormat is not null)
                {
                    bucket.TextLayout = Direct2DTextServices.CreateTextLayout(
                        WriteFactory,
                        text.Text,
                        bucket.TextFormat);
                }
            }

            if (entity is CadImage image)
            {
                bucket.ImageSource = image;
                bucket.ImageLastUsed = ++_imageUsageStamp;
                bucket.BitmapLease = _imageBitmapResources.Acquire(image);
                if (bucket.Bitmap is not null)
                    bucket.BitmapBrush = CreateImageBitmapBrush(image, bucket);
            }

            return bucket;
        }
        catch
        {
            bucket.Dispose();
            throw;
        }
    }

    private void UpdateAppearanceResources(
        CadDocument document,
        CadEntity entity,
        EntityResourceBucket bucket)
    {
        if (!document.TryGetLayer(entity.LayerId, out var layer) || layer is null)
        {
            RebuildEntityResources(document, entity.Id);
            return;
        }

        var graphic = ResolveGraphicStyle(document, entity, layer);
        KeyedResourceLease<ID2D1SolidColorBrush, CadColor>? strokeBrushLease = null;
        KeyedResourceLease<ID2D1StrokeStyle, Direct2DStyleResourceCache.StrokeStyleKey>? strokeStyleLease = null;
        KeyedResourceLease<ID2D1StrokeStyle, Direct2DStyleResourceCache.StrokeStyleKey>? graphicLineTypeLease = null;
        CadLineTypeDefinition? graphicLineType = null;
        CadColor? strokeColor = null;
        try
        {
            if (UsesStrokeBrush(entity))
            {
                var resolvedStrokeColor = ResolveStrokeColor(document, entity, layer, graphic);
                if (!resolvedStrokeColor.IsTransparent)
                {
                    strokeColor = resolvedStrokeColor;
                    strokeBrushLease = _styleResources.AcquireBrush(resolvedStrokeColor);
                }
            }
            if (UsesStrokeStyle(entity))
            {
                strokeStyleLease = _styleResources.AcquireStrokeStyle(entity.StrokeStyle);
                if (strokeStyleLease is null &&
                    graphic is not null &&
                    graphic.LineTypeId != LineTypeId.Continuous &&
                    document.LineTypes.TryGetValue(graphic.LineTypeId, out var lineType))
                {
                    graphicLineTypeLease = _styleResources.AcquireLineTypeStrokeStyle(lineType);
                    graphicLineType = lineType;
                }
            }
        }
        catch
        {
            strokeBrushLease?.Dispose();
            strokeStyleLease?.Dispose();
            graphicLineTypeLease?.Dispose();
            throw;
        }

        var strokeWidth = ResolveStrokeWidth(
            entity.LineWeight,
            entity.UseLayerLineWeight,
            graphic?.LineWeight,
            layer.LineWeight);
        var strokeRealizationChanged =
            Math.Abs(bucket.StrokeWidth - strokeWidth) >
            Math.Max(1e-6f, Math.Abs(strokeWidth) * 1e-5f) ||
            bucket.StrokeStyleDefinition != entity.StrokeStyle ||
            bucket.GraphicLineTypeId != (graphic?.LineTypeId ?? LineTypeId.Continuous);

        RemoveStrokeWidthContribution(bucket);
        if (strokeRealizationChanged)
            bucket.GeometryRealizations?.ClearStroke();
        bucket.StrokeBrushLease?.Dispose();
        bucket.StrokeStyleLease?.Dispose();
        bucket.GraphicLineTypeLease?.Dispose();
        bucket.StrokeColor = strokeColor;
        bucket.StrokeBrushLease = strokeBrushLease;
        bucket.StrokeStyleLease = strokeStyleLease;
        bucket.GraphicLineTypeLease = graphicLineTypeLease;
        bucket.GraphicLineType = graphicLineTypeLease is null ? null : graphicLineType;
        bucket.GraphicLineTypeId = graphic?.LineTypeId ?? LineTypeId.Continuous;
        bucket.StrokeWidth = strokeWidth;
        bucket.StrokeStyleDefinition = entity.StrokeStyle;
        AddStrokeWidthContribution(bucket);
    }

    private void UpdateFillResources(
        CadDocument document,
        CadEntity entity,
        EntityResourceBucket bucket)
    {
        KeyedResourceLease<ID2D1SolidColorBrush, CadColor>? fillBrushLease = null;
        KeyedResourceLease<ID2D1SolidColorBrush, CadColor>? hatchBrushLease = null;
        CadHatchFillStyle? hatchFillStyle = null;
        CadHatchPatternDefinition? hatchPattern = null;
        CadTransientHatchFill? hatchRenderData = null;
        try
        {
            if (TryResolveFillStyle(document, entity, out var fillStyle))
            {
                switch (fillStyle)
                {
                    case CadGradientFillStyle { IsSolid: true } gradient:
                        var fillColor = gradient.Stops[0].Color;
                        if (!fillColor.IsTransparent)
                            fillBrushLease = _styleResources.AcquireBrush(fillColor);
                        break;

                    case CadHatchFillStyle hatch
                        when document.TryGetHatchPattern(hatch.PatternId, out var pattern) &&
                             pattern is not null:
                        hatchFillStyle = hatch;
                        hatchPattern = pattern;
                        hatchRenderData = new CadTransientHatchFill(
                            hatch.ForegroundColor,
                            hatch.HatchScale,
                            hatch.HatchAngle,
                            hatch.HatchOrigin,
                            pattern.Lines);
                        if (!hatch.ForegroundColor.IsTransparent)
                            hatchBrushLease = _styleResources.AcquireBrush(hatch.ForegroundColor);
                        break;
                }
            }
        }
        catch
        {
            fillBrushLease?.Dispose();
            hatchBrushLease?.Dispose();
            throw;
        }

        bucket.FillBrushLease?.Dispose();
        bucket.HatchBrushLease?.Dispose();
        bucket.FillBrushLease = fillBrushLease;
        bucket.HatchBrushLease = hatchBrushLease;
        bucket.HatchFillStyle = hatchFillStyle;
        bucket.HatchPattern = hatchPattern;
        bucket.HatchRenderData = hatchRenderData;
    }

    private void UpdateGeometryResources(
        CadDocument document,
        CadEntity entity,
        EntityResourceBucket bucket)
    {
        var geometryEntity = Direct2DLocalGeometry.Resolve(entity, out var origin);
        if (bucket.LocalEntity is not null) _localGeometryCount--;
        bucket.GeometryOrigin = origin;
        bucket.LocalEntity = ReferenceEquals(entity, geometryEntity) ? null : geometryEntity;
        if (bucket.LocalEntity is not null) _localGeometryCount++;
        if (entity is CadText text)
        {
            if (text.RequiresBoundsMeasurement)
                UpdateTextResources(document, text, bucket);
            return;
        }

        if (entity is CadImage image)
        {
            var bitmapBrush = CreateImageBitmapBrush(image, bucket);
            bucket.BitmapBrush?.Dispose();
            bucket.BitmapBrush = bitmapBrush;
            return;
        }

        ID2D1Geometry? geometry = null;
        var geometryComplexity = 0;
        try
        {
            (geometry, geometryComplexity) = CreateGeometry(
                geometryEntity,
                bucket.HatchFillStyle is CadHatchFillStyle);
        }
        catch
        {
            geometry?.Dispose();
            throw;
        }

        bucket.GeometryRealizations?.Clear();
        bucket.Geometry?.Dispose();
        bucket.MediumDetailGeometry?.Dispose();
        bucket.LowDetailGeometry?.Dispose();
        bucket.Geometry = geometry;
        bucket.GeometryComplexity = geometryComplexity;
        bucket.MediumDetailGeometry = null;
        bucket.LowDetailGeometry = null;
        bucket.AreLevelOfDetailGeometriesInitialized = false;
        bucket.LodRevision++;
        QueueLevelOfDetail(entity);
    }

    internal bool PrepareLevelOfDetailGeometries(CadDocument document, bool enabled, bool buildStep, out bool changed,
        ICollection<EntityId>? changedIds = null)
    {
        ThrowIfDisposed();
        changed = false;
        if (!enabled || Factory is null)
        {
            _lodPreparation?.Dispose();
            _lodPreparation = null;
            return false;
        }
        if (_lodPreparation is null)
        {
            _lodPreparation = new();
            foreach (var id in _entityResources.Keys)
                if (document.TryGetEntity(id, out var entity) && entity is not null)
                    QueueLevelOfDetail(entity);
        }
        return _lodPreparation.Prepare(document, Factory, _entityResources,
            new ResourcePreparationBudget(buildStep ? 64 : 4, TimeSpan.FromMilliseconds(2)), out changed, changedIds);
    }

    private void QueueLevelOfDetail(CadEntity entity)
    {
        if (entity is CadPolyline or CadSpline)
            _lodPreparation?.Request(entity.Id);
    }

    private void UpdateTextResources(
        CadDocument document,
        CadText text,
        EntityResourceBucket bucket)
    {
        KeyedResourceLease<IDWriteTextFormat, Direct2DTextFormatKey>? textFormatLease = null;
        IDWriteTextLayout? textLayout = null;
        try
        {
            textFormatLease = _textFormatResources.Acquire(document, text);
            if (WriteFactory is not null && textFormatLease?.Resource is { } textFormat)
            {
                textLayout = Direct2DTextServices.CreateTextLayout(
                    WriteFactory,
                    text.Text,
                    textFormat);
            }
        }
        catch
        {
            textLayout?.Dispose();
            textFormatLease?.Dispose();
            throw;
        }

        bucket.TextLayout?.Dispose();
        bucket.TextFormatLease?.Dispose();
        bucket.TextFormatLease = textFormatLease;
        bucket.TextLayout = textLayout;
    }

    private (ID2D1Geometry? Geometry, int Complexity) CreateGeometry(
        CadEntity entity,
        bool includePrimitiveFillGeometry)
    {
        return entity switch
        {
            CadCircle circle when includePrimitiveFillGeometry => (
                Factory!.CreateEllipseGeometry(
                    new Ellipse(ToVector2(circle.Center), (float)circle.Radius, (float)circle.Radius)),
                0),
            CadEllipse ellipse when includePrimitiveFillGeometry => (
                Factory!.CreateEllipseGeometry(
                    new Ellipse(ToVector2(ellipse.Center), (float)ellipse.RadiusX, (float)ellipse.RadiusY)),
                0),
            CadEllipseArc ellipseArc => (CreateEllipseArcPathGeometry(ellipseArc), 0),
            CadRectangle rectangle when includePrimitiveFillGeometry => (CreateRectangleGeometry(rectangle), 0),
            CadArc arc when !arc.IsFullCircle => (CreateArcPathGeometry(arc), 0),
            CadPolyline polyline => (
                CreatePolylineGeometry(polyline.Points, polyline.Closed),
                polyline.Points.Count),
            CadSpline spline => CreateSplineGeometry(spline.GetBezierSegments(), spline.Closed),
            CadRegion region => (_geometryFactory.CreateRegion(Factory!, region.Contours), region.Contours.Sum(c => c.Edges.Count)),
            CadCompositePath path => (
                _geometryFactory.CreateCompositePath(Factory!, path),
                path.Segments.Count),
            CadDimension dimension => CreateShapeTextGeometry(dimension.Strokes),
            CadShapeText shapeText => CreateShapeTextGeometry(shapeText.CreateStrokeSegments()),
            _ => (null, 0)
        };
    }

    private ID2D1BitmapBrush? CreateImageBitmapBrush(CadImage image, EntityResourceBucket bucket) =>
        bucket.Bitmap is { } bitmap
            ? CreateBitmapBrush((bucket.LocalEntity as CadImage ?? image).FrameBounds,
                // The bitmap's own size: images over the device's maximum bitmap size are uploaded reduced.
                (int)bitmap.PixelSize.Width, (int)bitmap.PixelSize.Height, bitmap)
            : null;

    private ID2D1BitmapBrush? CreateBitmapBrush(CadRectD bounds, int pixelWidth, int pixelHeight, ID2D1Bitmap bitmap)
    {
        if (DeviceContext is null || bounds.IsEmpty)
            return null;

        var transform =
            Matrix3x2.CreateScale(
                (float)(bounds.Width / pixelWidth),
                (float)(bounds.Height / pixelHeight)) *
            Matrix3x2.CreateTranslation(
                (float)bounds.MinX,
                (float)bounds.MinY);

        return DeviceContext.CreateBitmapBrush(
            bitmap,
            new BitmapBrushProperties1(
                ExtendMode.Clamp,
                ExtendMode.Clamp,
                InterpolationMode.Linear),
            new BrushProperties(1.0f, transform));
    }

    private ID2D1PathGeometry CreatePolylineGeometry(IReadOnlyList<CadPointD> points, bool closed)
    {
        var geometry = Factory!.CreatePathGeometry();
        using var sink = geometry.Open();
        sink.BeginFigure(ToVector2(points[0]), closed ? FigureBegin.Filled : FigureBegin.Hollow);

        for (var i = 1; i < points.Count; i++)
            sink.AddLine(ToVector2(points[i]));

        sink.EndFigure(closed ? FigureEnd.Closed : FigureEnd.Open);
        sink.Close();
        return geometry;
    }

    private (ID2D1Geometry Geometry, int Complexity) CreateSplineGeometry(
        IReadOnlyList<CadBezierSegmentD> segments,
        bool closed)
    {
        var geometry = Factory!.CreatePathGeometry();
        if (segments.Count == 0)
            return (geometry, 0);

        using var sink = geometry.Open();
        sink.BeginFigure(ToVector2(segments[0].Start), closed ? FigureBegin.Filled : FigureBegin.Hollow);

        foreach (var segment in segments)
        {
            sink.AddBezier(new BezierSegment(
                ToVector2(segment.Control1),
                ToVector2(segment.Control2),
                ToVector2(segment.End)));
        }

        sink.EndFigure(closed ? FigureEnd.Closed : FigureEnd.Open);
        sink.Close();
        return (geometry, segments.Count);
    }

    private (ID2D1Geometry Geometry, int Complexity) CreateShapeTextGeometry(
        IReadOnlyList<CadStrokeTextSegment> segments) =>
        (_geometryFactory.CreateStrokeText(Factory!, segments), segments.Count);

    private ID2D1PathGeometry CreateArcPathGeometry(CadArc arc)
    {
        var geometry = Factory!.CreatePathGeometry();
        using var sink = geometry.Open();
        sink.BeginFigure(ToVector2(arc.StartPoint), FigureBegin.Hollow);
        sink.AddArc(CreateArcSegment(arc.EndPoint, arc.Radius, arc.SweepAngleRadians));
        sink.EndFigure(FigureEnd.Open);
        sink.Close();
        return geometry;
    }

    private ID2D1PathGeometry CreateEllipseArcPathGeometry(CadEllipseArc ellipseArc)
    {
        // Match background preparation: the draw path applies entity rotation,
        // so the cached path must use the arc's unrotated local coordinates.
        return _geometryFactory.CreateEllipseArc(
            Factory!,
            ellipseArc.Center,
            ellipseArc.RadiusX,
            ellipseArc.RadiusY,
            ellipseArc.StartAngleRadians,
            ellipseArc.SweepAngleRadians);
    }

    private static ArcSegment CreateArcSegment(
        CadPointD endPoint,
        double radius,
        double sweepAngleRadians)
    {
        return new ArcSegment(
            ToVector2(endPoint),
            new Size((float)radius, (float)radius),
            rotationAngle: 0,
            ToD2DSweepDirection(sweepAngleRadians),
            Math.Abs(sweepAngleRadians) > Math.PI ? ArcSize.Large : ArcSize.Small);
    }

    private static SweepDirection ToD2DSweepDirection(double sweepAngleRadians)
    {
        // The current viewport keeps Y increasing downward, so this maps to the
        // same visual direction as CadArc.GetPointAtAngle's Y + sin(angle).
        return sweepAngleRadians >= 0
            ? SweepDirection.Clockwise
            : SweepDirection.CounterClockwise;
    }

    private ID2D1Geometry CreateRectangleGeometry(CadRectangle rectangle)
    {
        var bounds = rectangle.FrameBounds;
        var radiusX = ClampCornerRadius(rectangle.CornerRadiusX, bounds.Width);
        var radiusY = ClampCornerRadius(rectangle.CornerRadiusY, bounds.Height);
        if (radiusX > 0 && radiusY > 0)
        {
            return Factory!.CreateRoundedRectangleGeometry(new RoundedRectangle(
                new RawRectF(
                    (float)bounds.MinX,
                    (float)bounds.MinY,
                    (float)bounds.MaxX,
                    (float)bounds.MaxY),
                (float)radiusX,
                (float)radiusY));
        }

        return Factory!.CreateRectangleGeometry(new RawRectF(
            (float)bounds.MinX,
            (float)bounds.MinY,
            (float)bounds.MaxX,
            (float)bounds.MaxY));
    }

    private static double ClampCornerRadius(double radius, double size)
    {
        if (!double.IsFinite(radius) || !double.IsFinite(size) || radius <= 0 || size <= 0)
            return 0;
        return Math.Min(radius, size * 0.5);
    }

    private CadGraphicStyle? ResolveGraphicStyle(
        CadDocument document,
        CadEntity entity,
        CadLayer layer)
    {
        var styleId = GetGraphicStyleId(entity) ?? layer.DefaultGraphicStyleId;
        if (styleId is null)
            return null;

        return document.TryGetStyle(styleId.Value, out var style) && style is CadGraphicStyle graphic
            ? graphic
            : null;
    }

    private static StyleId? GetGraphicStyleId(CadEntity entity)
    {
        return entity switch
        {
            CadLine line => line.GraphicStyleId,
            CadCircle circle => circle.GraphicStyleId,
            CadEllipse ellipse => ellipse.GraphicStyleId,
            CadEllipseArc ellipseArc => ellipseArc.GraphicStyleId,
            CadRectangle rectangle => rectangle.GraphicStyleId,
            CadArc arc => arc.GraphicStyleId,
            CadPolyline polyline => polyline.GraphicStyleId,
            CadSpline spline => spline.GraphicStyleId,
            CadCompositePath path => path.GraphicStyleId,
            CadRegion path => path.GraphicStyleId,
            CadText text => text.GraphicStyleId,
            CadShapeText shapeText => shapeText.GraphicStyleId,
            CadBlockReference blockReference => blockReference.GraphicStyleId,
            _ => null
        };
    }

    private static bool UsesStrokeBrush(CadEntity entity)
    {
        return entity is CadLine or
            CadCircle or
            CadEllipse or
            CadEllipseArc or
            CadRectangle or
            CadArc or
            CadPolyline or
            CadSpline or
            CadCompositePath or CadRegion or
            CadText or
            CadDimension or
            CadShapeText;
    }

    private static bool UsesStrokeStyle(CadEntity entity)
    {
        return entity is CadLine or
            CadCircle or
            CadEllipse or
            CadEllipseArc or
            CadRectangle or
            CadArc or
            CadPolyline or
            CadSpline or
            CadCompositePath or CadRegion or
            CadShapeText;
    }

    private static float ResolveStrokeWidth(
        CadLineWeight? entityWeight,
        bool useLayerLineWeight,
        CadLineWeight? styleWeight,
        CadLineWeight layerWeight)
    {
        var weight = useLayerLineWeight
            ? layerWeight
            : entityWeight switch
            {
                { IsByLayer: false } explicitWeight => explicitWeight,
                { IsByLayer: true } => layerWeight,
                _ => styleWeight is { IsByLayer: false }
                    ? styleWeight.Value
                    : layerWeight
            };

        if (weight.IsByLayer || weight.Value <= 0)
            weight = CadLineWeight.Default;

        return (float)Math.Max(weight.Value, 0.01);
    }

    private static CadColor ResolveStrokeColor(
        CadDocument document,
        CadEntity entity,
        CadLayer layer,
        CadGraphicStyle? graphic)
    {
        return entity.ColorSource == CadColorSource.Explicit
            ? graphic?.StrokeColor ?? ResolveLayerStrokeColor(document, layer)
            : ResolveLayerStrokeColor(document, layer);
    }

    private static CadColor ResolveLayerStrokeColor(CadDocument document, CadLayer layer)
    {
        if (layer.DefaultGraphicStyleId is { } styleId &&
            document.TryGetStyle(styleId, out var style) &&
            style is CadGraphicStyle graphic)
        {
            return graphic.StrokeColor;
        }

        return layer.Color;
    }

    private static bool TryResolveFillStyle(CadDocument document, CadEntity entity, out CadFillStyle fillStyle)
    {
        var fillStyleId = entity switch
        {
            CadCircle circle => circle.FillStyleId,
            CadEllipse ellipse => ellipse.FillStyleId,
            CadRectangle rectangle => rectangle.FillStyleId,
            CadPolyline { Closed: true } polyline => polyline.FillStyleId,
            CadSpline { Closed: true } spline => spline.FillStyleId,
            CadCompositePath { Closed: true } path => path.FillStyleId,
            CadRegion path => path.FillStyleId,
            _ => null
        };

        if (fillStyleId is null ||
            !document.TryGetStyle(fillStyleId.Value, out var style) ||
            style is not CadFillStyle resolvedFillStyle)
        {
            fillStyle = default!;
            return false;
        }

        fillStyle = resolvedFillStyle;
        return true;
    }

    private bool CanCreateDeviceResources()
    {
        return Factory is not null && DeviceContext is not null;
    }

    private void ClearEntityResources()
    {
        ClearPrecisionMetadata();
        _lodPreparation?.Dispose();
        _lodPreparation = null;
        foreach (var bucket in _entityResources.Values)
            bucket.Dispose();

        _entityResources.Clear();
        _localGeometryCount = 0;
        _maximumStrokeWidth = 0;
        _maximumStrokeWidthDirty = false;
    }

    private void AddStrokeWidthContribution(EntityResourceBucket bucket)
    {
        var strokeWidth = ResolvePaintedStrokeWidth(bucket);
        if (strokeWidth > _maximumStrokeWidth)
            _maximumStrokeWidth = strokeWidth;
    }

    private void RemoveStrokeWidthContribution(EntityResourceBucket bucket)
    {
        var strokeWidth = ResolvePaintedStrokeWidth(bucket);
        if (strokeWidth > 0 &&
            strokeWidth >= _maximumStrokeWidth - 1e-6f)
        {
            _maximumStrokeWidthDirty = true;
        }
    }

    private void RecalculateMaximumStrokeWidth()
    {
        var maximum = 0.0f;
        foreach (var bucket in _entityResources.Values)
            maximum = Math.Max(maximum, ResolvePaintedStrokeWidth(bucket));

        _maximumStrokeWidth = maximum;
        _maximumStrokeWidthDirty = false;
    }

    private static float ResolvePaintedStrokeWidth(EntityResourceBucket bucket)
    {
        return bucket.StrokeBrush is null
            ? 0
            : Math.Max(0, bucket.StrokeWidth);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _backgroundGeometryPreparation?.Dispose();
        _backgroundGeometryPreparation = null;
        ClearCache();
        _imageBitmapResources.Dispose();
        _hatchTiles.Dispose();
        _geometryRealizations.Dispose();
        _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DResourceCache));
    }

    private static Vector2 ToVector2(CadPointD point)
    {
        return new Vector2((float)point.X, (float)point.Y);
    }

    internal sealed class EntityResourceBucket : IDisposable
    {
        public CadPointD GeometryOrigin { get; set; }
        public CadEntity? LocalEntity { get; set; }
        public EntityId EntityId { get; }
        internal CadImage? ImageSource { get; set; }
        internal long ImageLastUsed { get; set; }
        public ID2D1Geometry? Geometry { get; set; }
        public ID2D1Geometry? MediumDetailGeometry { get; set; }
        public ID2D1Geometry? LowDetailGeometry { get; set; }
        public bool AreLevelOfDetailGeometriesInitialized { get; set; }
        public int LodRevision { get; set; }
        public int GeometryComplexity { get; set; }
        public Direct2DGeometryRealizationCache.EntityCache? GeometryRealizations { get; set; }
        internal KeyedResourceLease<ID2D1SolidColorBrush, CadColor>? StrokeBrushLease { get; set; }
        internal KeyedResourceLease<ID2D1StrokeStyle, Direct2DStyleResourceCache.StrokeStyleKey>? StrokeStyleLease { get; set; }
        internal KeyedResourceLease<ID2D1StrokeStyle, Direct2DStyleResourceCache.StrokeStyleKey>? GraphicLineTypeLease { get; set; }
        internal KeyedResourceLease<ID2D1SolidColorBrush, CadColor>? FillBrushLease { get; set; }
        internal KeyedResourceLease<ID2D1SolidColorBrush, CadColor>? HatchBrushLease { get; set; }
        public ID2D1Brush? StrokeBrush => StrokeBrushLease?.Resource;
        public CadColor? StrokeColor { get; set; }
        public ID2D1StrokeStyle? StrokeStyle => StrokeStyleLease?.Resource;
        public ID2D1StrokeStyle? GraphicLineTypeStrokeStyle => GraphicLineTypeLease?.Resource;
        // Its stroke style depends on the drawn width; see Direct2DStyleResourceCache.GetLineTypeStrokeStyle.
        public CadLineTypeDefinition? GraphicLineType { get; set; }
        public ID2D1Brush? FillBrush => FillBrushLease?.Resource;
        public ID2D1Brush? HatchBrush => HatchBrushLease?.Resource;
        public CadHatchFillStyle? HatchFillStyle { get; set; }
        public CadHatchPatternDefinition? HatchPattern { get; set; }
        public CadTransientHatchFill? HatchRenderData { get; set; }
        internal KeyedResourceLease<IDWriteTextFormat, Direct2DTextFormatKey>? TextFormatLease { get; set; }
        public IDWriteTextFormat? TextFormat => TextFormatLease?.Resource;
        public IDWriteTextLayout? TextLayout { get; set; }
        internal KeyedResourceLease<ID2D1Bitmap, Direct2DImageBitmapResourceCache.ImageBitmapKey>? BitmapLease { get; set; }
        public ID2D1Bitmap? Bitmap => BitmapLease?.Resource;
        public ID2D1BitmapBrush? BitmapBrush { get; set; }
        public float StrokeWidth { get; set; }
        public CadStrokeStyle StrokeStyleDefinition { get; set; } = CadStrokeStyle.Default;
        public LineTypeId GraphicLineTypeId { get; set; } = LineTypeId.Continuous;

        public bool IsEmpty =>
            Geometry is null &&
            MediumDetailGeometry is null &&
            LowDetailGeometry is null &&
            StrokeBrush is null &&
            StrokeStyle is null &&
            GraphicLineTypeStrokeStyle is null &&
            FillBrush is null &&
            HatchBrush is null &&
            TextFormat is null &&
            TextLayout is null &&
            Bitmap is null &&
            BitmapBrush is null;

        public EntityResourceBucket(EntityId entityId)
        {
            EntityId = entityId;
        }

        public void Dispose()
        {
            GeometryRealizations?.Dispose();
            Geometry?.Dispose();
            MediumDetailGeometry?.Dispose();
            LowDetailGeometry?.Dispose();
            StrokeBrushLease?.Dispose();
            StrokeStyleLease?.Dispose();
            GraphicLineTypeLease?.Dispose();
            FillBrushLease?.Dispose();
            HatchBrushLease?.Dispose();
            TextLayout?.Dispose();
            TextFormatLease?.Dispose();
            BitmapBrush?.Dispose();
            BitmapLease?.Dispose();
            Geometry = null;
            MediumDetailGeometry = null;
            LowDetailGeometry = null;
            AreLevelOfDetailGeometriesInitialized = false;
            GeometryComplexity = 0;
            GeometryRealizations = null;
            StrokeColor = null;
            StrokeStyleDefinition = CadStrokeStyle.Default;
            StrokeBrushLease = null;
            StrokeStyleLease = null;
            GraphicLineTypeLease = null;
            GraphicLineType = null;
            FillBrushLease = null;
            HatchBrushLease = null;
            HatchFillStyle = null;
            HatchPattern = null;
            HatchRenderData = null;
            TextLayout = null;
            TextFormatLease = null;
            BitmapBrush = null;
            BitmapLease = null;
            ImageSource = null;
        }
    }
}
