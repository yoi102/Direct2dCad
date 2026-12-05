using System.Numerics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Ole;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Entities;

internal sealed class Direct2DBlockReferenceRenderer(
    Direct2DResourceCache resourceCache,
    Direct2DEntityRenderer entityRenderer,
    Direct2DOleRenderer oleRenderer,
    Direct2DStyleResourceCache styleResources,
    Direct2DEntityOrderCache entityOrderCache,
    Direct2DRenderStatisticsCollector statistics) : IDisposable
{
    private readonly HashSet<BlockId> _visitedBlocks = [];
    private readonly HashSet<BlockId> _cacheabilityVisitedBlocks = [];
    private readonly HashSet<BlockId> _dependencyVisitedBlocks = [];
    private readonly HashSet<BlockId> _recordVisitedBlocks = [];
    private readonly List<BlockVisibilityBuffers> _visibilityBuffers = [];
    private readonly Direct2DBlockDefinitionCommandListCache _definitionCache = new(statistics);
    // What the recordings were made with; see Direct2DContentSettings.
    private Scene.Direct2DContentSettings? _contentSettings;
    // Request plans for the last few view profiles. A layout prepares each of its model viewports in turn, at
    // their own scales; with a single plan every viewport's preparation replaced the previous one's, so
    // preparation never finished and the host kept preparing and refreshing for as long as the layout showed.
    private const int MaximumPreparedPlans = 4;
    private const int MaximumExpandedBlockInstances = 1_000_000;
    private readonly Dictionary<Direct2DBlockCacheRequestProfileKey, PreparedPlan> _preparedPlans = [];
    private List<Direct2DBlockDefinitionCacheRequest> _currentRequests = [];
    private long _planUseStamp;
    private readonly Dictionary<BlockId, bool> _definitionCacheability = [];
    private readonly Dictionary<BlockId, IReadOnlySet<EntityId>> _definitionDependencies = [];
    private readonly Dictionary<EntityId, HashSet<BlockId>> _dependentBlocksByEntity = [];
    private readonly HashSet<BlockId> _staleDefinitionIds = [];
    private Direct2DBlockCacheRequestPlanner? _requestPlanBuilder;
    private CadDocument? _preparedDocument;
    private bool _requestsDirty = true;

    public long EstimatedCacheBytes => _definitionCache.EstimatedBytes;
    internal void MarkFrameStart()
    {
        _definitionCache.MarkFrameStart();
        _hiddenCheckedSet = null;
    }

    // HidesDefinitionContent is asked once per drawn reference; its answer is kept for the frame.
    private IReadOnlySet<EntityId>? _hiddenCheckedSet;
    private int _hiddenCheckedCount;
    private CadDocument? _hiddenCheckedDocument;
    private BlockId _hiddenCheckedOwner;
    private bool _hiddenInsideDefinitions;

    /// <summary>
    /// True when an entity hidden this frame belongs to a block definition (content edited in place), so a
    /// recording of that definition would show it. Hiding entities of the drawing itself, as dragging them
    /// does, leaves every definition recording valid: a dragged block reference is simply not drawn.
    /// </summary>
    private bool HidesDefinitionContent(CadDocument document, CadRenderOptions options, bool reuseAnswer)
    {
        var hidden = options.HiddenEntityIds;
        if (hidden.Count == 0)
            return false;
        if (reuseAnswer && ReferenceEquals(hidden, _hiddenCheckedSet) && hidden.Count == _hiddenCheckedCount &&
            ReferenceEquals(document, _hiddenCheckedDocument) && options.ActiveOwnerBlockId.Equals(_hiddenCheckedOwner))
            return _hiddenInsideDefinitions;

        var inside = false;
        foreach (var entityId in hidden)
        {
            if (document.TryGetEntity(entityId, out var entity) && entity is not null &&
                !entity.OwnerBlockId.Equals(options.ActiveOwnerBlockId))
            {
                inside = true;
                break;
            }
        }
        _hiddenCheckedSet = hidden;
        _hiddenCheckedCount = hidden.Count;
        _hiddenCheckedDocument = document;
        _hiddenCheckedOwner = options.ActiveOwnerBlockId;
        _hiddenInsideDefinitions = inside;
        return inside;
    }

    /// <summary>Releases recorded definitions that drew any of <paramref name="entityIds"/>.</summary>
    internal void ReleaseRealizationUsers(IReadOnlyCollection<EntityId> entityIds) =>
        _definitionCache.ReleaseRealizationUsers(entityIds);
    internal void CollectRealizationHolders(HashSet<EntityId> entityIds) =>
        _definitionCache.CollectRealizationHolders(entityIds);
    internal long TrimLeastRecentlyUsed(long bytesToFree, bool includeCurrentView) =>
        _definitionCache.TrimLeastRecentlyUsed(bytesToFree, includeCurrentView);
    public static long CacheBudgetBytes => Direct2DBlockDefinitionCommandListCache.CacheBudgetBytes;

    public bool PrepareCache(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<CadEntity> orderedEntities,
        bool buildStep)
    {
        // Recordings made from here on are made with these settings.
        _contentSettings ??= Scene.Direct2DContentSettings.From(document);
        // Definitions are recorded in their own coordinates and placed by a double-precision reference
        // transform, so a far view needs no gate; far content inside a definition is excluded per definition.
        if (HidesDefinitionContent(document, options, reuseAnswer: false))
            return false;

        var profileKey = Direct2DBlockCacheRequestProfileKey.Create(
            document,
            options,
            viewport.Zoom);
        if (PrepareRequestPlan(
                document,
                viewport,
                options,
                orderedEntities,
                profileKey,
                buildStep))
        {
            return true;
        }

        ID2D1CommandList? Record(
            Direct2DBlockDefinitionCacheRequest request,
            out int recordedEntityCount) =>
            RecordDefinition(
                context,
                document,
                viewport,
                options,
                request,
                out recordedEntityCount);

        return _definitionCache.Prepare(_currentRequests, buildStep, Record);
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        ArgumentNullException.ThrowIfNull(document);
        // Settings only change through a view settings change, so any earlier change is a chance to note them.
        if (!changes.AffectsViewSettings)
            _contentSettings ??= Scene.Direct2DContentSettings.From(document);
        var contentSettingsChanged = changes.AffectsViewSettings &&
            Scene.Direct2DContentSettings.Changed(ref _contentSettings, document);
        _definitionCache.ApplyChanges(changes, contentSettingsChanged);
        if (!changes.DocumentChanged)
            return;

        if (changes.AffectsDocumentStructure || changes.AffectsLayerOrder || contentSettingsChanged)
        {
            InvalidateAllRequestMetadata();
            return;
        }

        foreach (var change in changes.EntityChanges)
        {
            if ((change.Kind & (CadEntityChangeKind.Created |
                                CadEntityChangeKind.Deleted)) != 0)
            {
                InvalidateAllRequestMetadata();
                return;
            }
        }

        var hasFillChange = changes.EntityChanges.Any(
            static change => (change.Kind & CadEntityChangeKind.Fill) != 0);
        var hasGeometryChange = changes.EntityChanges.Any(
            static change => (change.Kind & CadEntityChangeKind.Geometry) != 0);
        var hasVisibilityChange = changes.EntityChanges.Any(
            static change => (change.Kind & CadEntityChangeKind.Visibility) != 0);
        var affectedDefinitionMetadata = InvalidateAffectedDefinitionMetadata(
            changes.EntityChanges,
            removeMetadata: hasFillChange || hasGeometryChange || hasVisibilityChange);
        var invalidatedNegativeCacheability = false;
        if (hasFillChange || hasVisibilityChange)
        {
            var changedNonSystemDefinitionEntity = changes.EntityChanges.Any(change =>
                (change.Kind & (CadEntityChangeKind.Fill | CadEntityChangeKind.Visibility)) != 0 &&
                document.TryGetEntity(change.EntityId, out var entity) && entity is not null &&
                document.TryGetBlock(entity.OwnerBlockId, out var owner) && owner is { IsSystem: false });
            if (changedNonSystemDefinitionEntity)
                invalidatedNegativeCacheability = ClearNegativeDefinitionCacheability();
        }

        var changedBlockReference = changes.EntityChanges.Any(change =>
            document.TryGetEntity(change.EntityId, out var entity) &&
            entity is CadBlockReference);
        var changedDefinitionGeometry = hasGeometryChange && changes.EntityChanges.Any(change =>
            (change.Kind & CadEntityChangeKind.Geometry) != 0 &&
            document.TryGetEntity(change.EntityId, out var entity) && entity is not null &&
            document.TryGetBlock(entity.OwnerBlockId, out var owner) && owner is { IsSystem: false });
        if (changedBlockReference || changedDefinitionGeometry || invalidatedNegativeCacheability ||
            (hasFillChange || hasGeometryChange || hasVisibilityChange) && affectedDefinitionMetadata)
            MarkRequestPlanDirty();
    }

    public void ClearCache()
    {
        _definitionCache.Clear();
        _preparedPlans.Clear();
        _currentRequests = [];
        _definitionCacheability.Clear();
        _definitionDependencies.Clear();
        _dependentBlocksByEntity.Clear();
        _staleDefinitionIds.Clear();
        _requestPlanBuilder = null;
        _preparedDocument = null;
        _requestsDirty = true;
    }

    public void Draw(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadBlockReference reference,
        CadRenderOptions options)
    {
        _visitedBlocks.Clear();
        var detail = Direct2DEntityLevelOfDetail.Resolve(
            reference,
            resources: null,
            context.Transform,
            options);
        if (detail == Direct2DEntityRenderDetail.Skip)
            return;
        if (TryDrawProxy(
                context,
                document,
                reference,
                options,
                parentStyle: null,
                detail))
        {
            return;
        }

        var remainingExpansions = MaximumExpandedBlockInstances;
        Draw(
            context,
            document,
            viewport,
            Direct2DBlockReferenceRenderState.From(reference),
            options,
            parentStyle: null,
            _visitedBlocks,
            depth: 0,
            ref remainingExpansions);
    }

    public void Draw(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        BlockId definitionBlockId,
        CadPointD position,
        double rotationRadians,
        double scaleX,
        double scaleY,
        LayerId layerId,
        CadColorSource colorSource,
        StyleId? graphicStyleId,
        CadRenderOptions options)
    {
        _visitedBlocks.Clear();
        var remainingExpansions = MaximumExpandedBlockInstances;
        Draw(
            context,
            document,
            viewport,
            new Direct2DBlockReferenceRenderState(
                definitionBlockId,
                position,
                rotationRadians,
                scaleX,
                scaleY,
                layerId,
                colorSource,
                graphicStyleId),
            options,
            parentStyle: null,
            _visitedBlocks,
            depth: 0,
            ref remainingExpansions);
    }

    private void Draw(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        Direct2DBlockReferenceRenderState reference,
        CadRenderOptions options,
        Direct2DBlockRenderStyle? parentStyle,
        HashSet<BlockId> visited,
        int depth,
        ref int remainingExpansions)
    {
        if (remainingExpansions <= 0 ||
            !document.TryGetBlock(reference.DefinitionBlockId, out var definition) ||
            definition is null ||
            !Direct2DBlockReferenceStyleResolver.TryResolve(
                document,
                reference,
                parentStyle,
                out var referenceStyle) ||
            !visited.Add(reference.DefinitionBlockId))
        {
            return;
        }

        remainingExpansions--;

        using var coordinates = Direct2DCoordinateSystem.Push(context, CreateWorldTransform(
            definition.BasePoint,
            reference.Position,
            reference.RotationRadians,
            reference.ScaleX,
            reference.ScaleY));
        // The children's pens undo the reference's scale, which the transform above applies to them too.
        using var strokeScale = entityRenderer.PushBlockStrokeTransform(entityRenderer.BlockStrokeTransform.Append(
            reference.ScaleX, reference.ScaleY, reference.RotationRadians));
        try
        {
            if (!HidesDefinitionContent(document, options, reuseAnswer: true) &&
                !HasShear(context.Transform) &&
                !resourceCache.RequiresPrecision(document, reference.DefinitionBlockId) &&
                _definitionCache.TryDraw(
                    context,
                    Direct2DBlockCacheKeyFactory.Create(
                        reference.DefinitionBlockId,
                        referenceStyle,
                        document,
                        viewport,
                        options,
                        context.Transform)))
            {
                return;
            }

            var visibilityBuffers = GetVisibilityBuffers(depth);
            foreach (var child in Direct2DBlockEntityVisibility.Resolve(
                         document,
                         reference.DefinitionBlockId,
                         context.Transform,
                         viewport,
                         options,
                         entityOrderCache,
                         visibilityBuffers.CandidateIds,
                         visibilityBuffers.Candidates,
                         visibilityBuffers.OrderedCandidates,
                         visibilityBuffers.CandidateSet,
                         visibilityBuffers.RankedEntities,
                         Direct2DCoordinateSystem.Current(context)))
            {
                if (!Direct2DBlockReferenceStyleResolver.IsVisible(
                        document,
                        child,
                        referenceStyle,
                        options))
                    continue;

                if (child is CadBlockReference nested)
                {
                    var detail = Direct2DEntityLevelOfDetail.Resolve(
                        nested,
                        resources: null,
                        context.Transform,
                        options);
                    if (detail == Direct2DEntityRenderDetail.Skip)
                        continue;

                    statistics.RecordExpandedBlockEntity();
                    statistics.RecordEntitySubmission();
                    statistics.RecordBlockReference();
                    if (TryDrawProxy(
                            context,
                            document,
                            nested,
                            options,
                            referenceStyle,
                            detail))
                    {
                        continue;
                    }

                    Draw(
                        context,
                        document,
                        viewport,
                        Direct2DBlockReferenceRenderState.From(nested),
                        options,
                        referenceStyle,
                        visited,
                        depth + 1,
                        ref remainingExpansions);
                    continue;
                }

                if (child is CadOleObject oleObject)
                {
                    if (Direct2DEntityLevelOfDetail.ResolveOle(
                            oleObject.Bounds,
                            context.Transform,
                            options) == Direct2DEntityRenderDetail.Skip)
                    {
                        continue;
                    }

                    statistics.RecordExpandedBlockEntity();
                    statistics.RecordEntitySubmission();
                    CadColor? proxyColor = child.LayerId.Equals(LayerId.Default)
                        ? referenceStyle.ReferenceColor
                        : null;
                    oleRenderer.DrawEntity(
                        context,
                        document,
                        oleObject,
                        viewport,
                        options,
                        proxyColor);
                    continue;
                }

                if (!resourceCache.TryGetEntityResources(child.Id, out var resources) || resources is null)
                    continue;
                var childStroke = Direct2DBlockReferenceStyleResolver.ResolveChildStroke(
                    document,
                    child,
                    referenceStyle);
                if (Direct2DEntityLevelOfDetail.Resolve(
                        child,
                        resources,
                        context.Transform,
                        options,
                        childStroke.StrokeWidth,
                        entityRenderer.BlockStrokeScale) == Direct2DEntityRenderDetail.Skip)
                {
                    continue;
                }

                statistics.RecordExpandedBlockEntity();
                statistics.RecordEntitySubmission();

                var colorOverride =
                    Direct2DBlockReferenceStyleResolver.ResolveChildStrokeColor(
                        document,
                        child,
                        referenceStyle);
                var brushOverride = colorOverride is { } color
                    ? styleResources.GetBrush(context, color)
                    : null;

                entityRenderer.Draw(
                    context,
                    document,
                    child,
                    resources,
                    viewport,
                    options,
                    brushOverride,
                    childStroke.StrokeWidth,
                    colorOverride,
                    childStroke.LineType);
            }
        }
        finally
        {
            visited.Remove(reference.DefinitionBlockId);
        }
    }

    private bool TryDrawProxy(
        ID2D1DeviceContext context,
        CadDocument document,
        CadBlockReference reference,
        CadRenderOptions options,
        Direct2DBlockRenderStyle? parentStyle,
        Direct2DEntityRenderDetail? resolvedDetail = null)
    {
        var detail = resolvedDetail ?? Direct2DEntityLevelOfDetail.Resolve(
            reference,
            resources: null,
            context.Transform,
            options);
        if (detail != Direct2DEntityRenderDetail.Simplified ||
            !Direct2DBlockReferenceStyleResolver.TryResolve(
                document,
                Direct2DBlockReferenceRenderState.From(reference),
                parentStyle,
                out var referenceStyle))
        {
            return false;
        }

        var brush = styleResources.GetBrush(context, referenceStyle.ReferenceColor);
        Direct2DEntityRenderer.DrawRectangularProxy(
            context,
            reference.Bounds,
            brush,
            options.TransformScaleMultiplier);
        return true;
    }

    private static Matrix3x2 CreateTransform(
        CadPointD basePoint,
        CadPointD position,
        double rotationRadians,
        double scaleX,
        double scaleY)
    {
        return Matrix3x2.CreateTranslation((float)-basePoint.X, (float)-basePoint.Y) *
               Matrix3x2.CreateScale((float)scaleX, (float)scaleY) *
               Matrix3x2.CreateRotation((float)rotationRadians) *
               Matrix3x2.CreateTranslation((float)position.X, (float)position.Y);
    }

    internal static CadMatrixD CreateWorldTransform(CadPointD basePoint, CadPointD position, double rotation, double scaleX, double scaleY) =>
        CadMatrixD.CreateTranslation(-basePoint.X, -basePoint.Y) * CadMatrixD.CreateScale(scaleX, scaleY) *
        CadMatrixD.CreateRotation(rotation) * CadMatrixD.CreateTranslation(position.X, position.Y);

    private bool PrepareRequestPlan(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<CadEntity> orderedEntities,
        Direct2DBlockCacheRequestProfileKey profileKey,
        bool buildStep)
    {
        if (_requestsDirty || !ReferenceEquals(_preparedDocument, document))
        {
            _preparedPlans.Clear();
            _currentRequests = [];
            _preparedDocument = document;
            _requestsDirty = false;
        }

        if (_preparedPlans.TryGetValue(profileKey, out var prepared))
        {
            prepared.LastUsed = ++_planUseStamp;
            _currentRequests = prepared.Requests;
            return false;
        }

        if (_requestPlanBuilder is null ||
            !_requestPlanBuilder.Matches(document, profileKey, orderedEntities))
        {
            _requestPlanBuilder = new Direct2DBlockCacheRequestPlanner(
                document,
                viewport,
                options,
                orderedEntities,
                profileKey,
                blockId =>
                {
                    _cacheabilityVisitedBlocks.Clear();
                    return IsDefinitionCacheable(document, blockId);
                },
                blockId =>
                {
                    _dependencyVisitedBlocks.Clear();
                    return ResolveDefinitionDependencies(document, blockId);
                });
        }

        if (!buildStep)
            return true;
        if (!_requestPlanBuilder.BuildStep())
            return true;

        if (_preparedPlans.Count >= MaximumPreparedPlans)
            _preparedPlans.Remove(_preparedPlans.MinBy(static pair => pair.Value.LastUsed).Key);
        prepared = new PreparedPlan([.. _requestPlanBuilder.Requests]) { LastUsed = ++_planUseStamp };
        _preparedPlans.Add(profileKey, prepared);
        _currentRequests = prepared.Requests;
        _requestPlanBuilder = null;
        return false;
    }

    private sealed class PreparedPlan(List<Direct2DBlockDefinitionCacheRequest> requests)
    {
        public List<Direct2DBlockDefinitionCacheRequest> Requests { get; } = requests;
        public long LastUsed { get; set; }
    }

    private void MarkRequestPlanDirty()
    {
        _requestsDirty = true;
        _requestPlanBuilder = null;
    }

    private void InvalidateAllRequestMetadata()
    {
        MarkRequestPlanDirty();
        _definitionCacheability.Clear();
        _definitionDependencies.Clear();
        _dependentBlocksByEntity.Clear();
        _staleDefinitionIds.Clear();
    }

    private bool ClearNegativeDefinitionCacheability()
    {
        _staleDefinitionIds.Clear();
        foreach (var pair in _definitionCacheability)
        {
            if (!pair.Value)
                _staleDefinitionIds.Add(pair.Key);
        }

        if (_staleDefinitionIds.Count == 0)
            return false;

        foreach (var blockId in _staleDefinitionIds)
            _definitionCacheability.Remove(blockId);
        _definitionCache.InvalidateFailures(_staleDefinitionIds);
        return true;
    }

    private static bool HasShear(Matrix3x2 transform)
    {
        var scaleXSquared = transform.M11 * transform.M11 + transform.M12 * transform.M12;
        var scaleYSquared = transform.M21 * transform.M21 + transform.M22 * transform.M22;
        if (scaleXSquared <= 1e-12f || scaleYSquared <= 1e-12f)
            return false;
        var dot = transform.M11 * transform.M21 + transform.M12 * transform.M22;
        return dot * dot > 1e-8f * scaleXSquared * scaleYSquared;
    }

    private bool InvalidateAffectedDefinitionMetadata(
        IReadOnlyList<CadEntityChange> changes,
        bool removeMetadata)
    {
        _staleDefinitionIds.Clear();
        foreach (var change in changes)
        {
            if (!_dependentBlocksByEntity.TryGetValue(change.EntityId, out var blocks))
                continue;
            foreach (var blockId in blocks)
                _staleDefinitionIds.Add(blockId);
        }

        _definitionCache.InvalidateFailures(_staleDefinitionIds);
        if (!removeMetadata)
            return _staleDefinitionIds.Count > 0;

        foreach (var blockId in _staleDefinitionIds)
        {
            _definitionCacheability.Remove(blockId);
            if (_definitionDependencies.Remove(blockId, out var dependencies))
            {
                foreach (var entityId in dependencies)
                {
                    if (_dependentBlocksByEntity.TryGetValue(entityId, out var blocks))
                    {
                        blocks.Remove(blockId);
                        if (blocks.Count == 0)
                            _dependentBlocksByEntity.Remove(entityId);
                    }
                }
            }
        }

        return _staleDefinitionIds.Count > 0;
    }

    private void IndexDefinitionDependencies(BlockId blockId, IReadOnlySet<EntityId> dependencies)
    {
        _definitionDependencies[blockId] = dependencies;
        foreach (var entityId in dependencies)
        {
            if (!_dependentBlocksByEntity.TryGetValue(entityId, out var blocks))
            {
                blocks = [];
                _dependentBlocksByEntity[entityId] = blocks;
            }
            blocks.Add(blockId);
        }
    }

    private bool IsDefinitionCacheable(CadDocument document, BlockId blockId)
    {
        if (resourceCache.RequiresPrecision(document, blockId)) return false;
        if (_definitionCacheability.TryGetValue(blockId, out var cached))
            return cached;
        if (!document.TryGetBlock(blockId, out var definition) ||
            definition is null ||
            !_cacheabilityVisitedBlocks.Add(blockId))
        {
            return false;
        }

        var cacheable = true;
        try
        {
            foreach (var child in entityOrderCache.GetOrderedEntities(document, definition.Id))
            {
                if (child is CadOleObject)
                {
                    cacheable = false;
                    break;
                }

                if (child is CadBlockReference nested)
                {
                    if (!IsDefinitionCacheable(document, nested.DefinitionBlockId))
                    {
                        cacheable = false;
                        break;
                    }

                    continue;
                }

                if (!resourceCache.TryGetEntityResources(child.Id, out var resources) ||
                    resources is null ||
                    resources.HatchBrush is not null)
                {
                    cacheable = false;
                    break;
                }
            }
        }
        finally
        {
            _cacheabilityVisitedBlocks.Remove(blockId);
        }

        _definitionCacheability[blockId] = cacheable;
        return cacheable;
    }

    private IReadOnlySet<EntityId> ResolveDefinitionDependencies(
        CadDocument document,
        BlockId blockId)
    {
        if (_definitionDependencies.TryGetValue(blockId, out var cached))
            return cached;
        if (entityOrderCache.GetPreparedDependencyEntityIds(document, blockId) is { } prepared)
        {
            IndexDefinitionDependencies(blockId, prepared);
            return prepared;
        }
        if (!_dependencyVisitedBlocks.Add(blockId))
            return new HashSet<EntityId>();

        var dependencies = new HashSet<EntityId>();
        try
        {
            foreach (var child in entityOrderCache.GetOrderedEntities(document, blockId))
            {
                dependencies.Add(child.Id);
                if (child is not CadBlockReference nested)
                    continue;
                foreach (var dependency in ResolveDefinitionDependencies(
                             document,
                             nested.DefinitionBlockId))
                {
                    dependencies.Add(dependency);
                }
            }
        }
        finally
        {
            _dependencyVisitedBlocks.Remove(blockId);
        }

        IndexDefinitionDependencies(blockId, dependencies);
        return dependencies;
    }

    private ID2D1CommandList? RecordDefinition(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DBlockDefinitionCacheRequest request,
        out int recordedEntityCount)
    {
        recordedEntityCount = 0;
        if (resourceCache.RequiresPrecision(document, request.Key.DefinitionBlockId)) return null;
        using var recordingScope = resourceCache.StyleResources.BeginCommandListRecording();
        // GetTarget adds a reference; an undisposed wrapper keeps the target and its device alive forever.
        using var previousTarget = context.Target;
        var previousTransform = context.Transform;
        var previousAntialiasMode = context.AntialiasMode;
        var previousTextAntialiasMode = context.TextAntialiasMode;
        var previousPrimitiveBlend = context.PrimitiveBlend;
        var commandList = context.CreateCommandList();
        using var realizationScaleScope =
            resourceCache.PushGeometryRealizationScale(request.BuildScreenScale);
        var buildViewport = CreateBuildViewport(viewport, request.BuildViewZoom);
        var buildOptions = CreateBuildOptions(options, request.BuildScreenScale);
        // Recorded at the view zoom and replayed under the reference transform: the pens undo the reference's
        // scale, which the key holds (its screen scale over the view zoom), so every reference sharing the
        // recording gets the pen of its own scale to within the key's quantization.
        using var strokeScale = entityRenderer.PushBlockStrokeTransform(ResolveRecordedStrokeTransform(request, options));
        var isDrawing = false;
        var completed = false;
        try
        {
            context.Target = commandList;
            context.Transform = Matrix3x2.Identity;
            context.AntialiasMode = request.Key.IsAntialiasingEnabled
                ? AntialiasMode.PerPrimitive
                : AntialiasMode.Aliased;
            context.TextAntialiasMode = request.Key.IsTextAntialiasingEnabled
                ? TextAntialiasMode.Default
                : TextAntialiasMode.Aliased;
            context.PrimitiveBlend = PrimitiveBlend.SourceOver;
            context.BeginDraw();
            isDrawing = true;

            _recordVisitedBlocks.Clear();
            var remainingRecordExpansions = MaximumExpandedBlockInstances;
            RecordDefinitionContent(
                context,
                document,
                buildViewport,
                buildOptions,
                request.Key.DefinitionBlockId,
                request.Style,
                _recordVisitedBlocks,
                ref recordedEntityCount,
                ref remainingRecordExpansions);

            var result = context.EndDraw();
            isDrawing = false;
            if (result.Failure)
                return null;

            context.Target = previousTarget;
            commandList.Close();
            completed = true;
            return commandList;
        }
        finally
        {
            if (isDrawing)
                context.EndDraw();
            context.Target = previousTarget;
            context.PrimitiveBlend = previousPrimitiveBlend;
            context.TextAntialiasMode = previousTextAntialiasMode;
            context.AntialiasMode = previousAntialiasMode;
            context.Transform = previousTransform;
            if (!completed)
                commandList.Dispose();
        }
    }

    private void RecordDefinitionContent(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        BlockId blockId,
        Direct2DBlockRenderStyle referenceStyle,
        HashSet<BlockId> visited,
        ref int recordedEntityCount,
        ref int remainingExpansions)
    {
        if (remainingExpansions <= 0 ||
            !document.TryGetBlock(blockId, out var definition) ||
            definition is null ||
            !visited.Add(blockId))
        {
            return;
        }

        remainingExpansions--;

        try
        {
            foreach (var child in entityOrderCache.GetOrderedEntities(document, definition.Id))
            {
                if (!Direct2DBlockReferenceStyleResolver.IsVisible(
                        document,
                        child,
                        referenceStyle,
                        options))
                    continue;

                if (child is CadBlockReference nested)
                {
                    var detail = Direct2DEntityLevelOfDetail.Resolve(
                        nested,
                        resources: null,
                        context.Transform,
                        options);
                    if (detail == Direct2DEntityRenderDetail.Skip)
                    {
                        continue;
                    }

                    recordedEntityCount++;
                    if (TryDrawProxy(
                            context,
                            document,
                            nested,
                            options,
                            referenceStyle,
                            detail) ||
                        !Direct2DBlockReferenceStyleResolver.TryResolve(
                            document,
                            Direct2DBlockReferenceRenderState.From(nested),
                            referenceStyle,
                            out var nestedStyle) ||
                        !document.TryGetBlock(nested.DefinitionBlockId, out var nestedDefinition) ||
                        nestedDefinition is null)
                    {
                        continue;
                    }

                    var previousTransform = context.Transform;
                    context.Transform = CreateTransform(
                        nestedDefinition.BasePoint,
                        nested.Position,
                        nested.RotationRadians,
                        nested.ScaleX,
                        nested.ScaleY) * previousTransform;
                    using var strokeScale = entityRenderer.PushBlockStrokeTransform(
                        entityRenderer.BlockStrokeTransform.Append(nested.ScaleX, nested.ScaleY, nested.RotationRadians));
                    try
                    {
                        RecordDefinitionContent(
                            context,
                            document,
                            viewport,
                            options,
                            nested.DefinitionBlockId,
                            nestedStyle,
                            visited,
                            ref recordedEntityCount,
                            ref remainingExpansions);
                    }
                    finally
                    {
                        context.Transform = previousTransform;
                    }

                    continue;
                }

                if (child is CadOleObject ||
                    !resourceCache.TryGetEntityResources(child.Id, out var resources) ||
                    resources is null)
                {
                    continue;
                }

                var childStroke = Direct2DBlockReferenceStyleResolver.ResolveChildStroke(
                    document,
                    child,
                    referenceStyle);
                if (Direct2DEntityLevelOfDetail.Resolve(
                        child,
                        resources,
                        context.Transform,
                        options,
                        childStroke.StrokeWidth,
                        entityRenderer.BlockStrokeScale) == Direct2DEntityRenderDetail.Skip)
                {
                    continue;
                }

                recordedEntityCount++;
                var colorOverride =
                    Direct2DBlockReferenceStyleResolver.ResolveChildStrokeColor(
                        document,
                        child,
                        referenceStyle);
                var brushOverride = colorOverride is { } color
                    ? styleResources.GetBrush(context, color)
                    : null;
                entityRenderer.Draw(
                    context,
                    document,
                    child,
                    resources,
                    viewport,
                    options,
                    brushOverride,
                    childStroke.StrokeWidth,
                    colorOverride,
                    childStroke.LineType);
            }
        }
        finally
        {
            visited.Remove(blockId);
        }
    }

    internal static Direct2DBlockStrokeTransform ResolveRecordedStrokeTransform(
        Direct2DBlockDefinitionCacheRequest request,
        CadRenderOptions options)
    {
        var viewScale = Math.Max(request.BuildViewZoom, double.Epsilon) *
                        Direct2DBlockCacheKeyFactory.ResolveScaleMultiplier(options);
        return Direct2DBlockStrokeTransform.FromScale(
            BitConverter.Int64BitsToDouble(request.Key.ScreenScaleXBits) / viewScale,
            BitConverter.Int64BitsToDouble(request.Key.ScreenScaleYBits) / viewScale);
    }

    private static CadViewport CreateBuildViewport(CadViewport source, double zoom)
    {
        var viewport = new CadViewport();
        viewport.SetSize(source.ViewWidth, source.ViewHeight);
        viewport.SetView(zoom, source.Offset);
        return viewport;
    }

    private static CadRenderOptions CreateBuildOptions(
        CadRenderOptions source,
        double buildScreenScale) => new()
        {
            ActiveOwnerBlockId = source.ActiveOwnerBlockId,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsAntialiasingEnabled = source.IsAntialiasingEnabled,
            IsTextAntialiasingEnabled = source.IsTextAntialiasingEnabled,
            IsLevelOfDetailEnabled = source.IsLevelOfDetailEnabled,
            AllowApproximateTileScaleFallback = source.AllowApproximateTileScaleFallback,
            EnableGeometryRealizations = source.EnableGeometryRealizations,
            TransformScaleMultiplier = buildScreenScale,
            KeepStrokeWidthScreenConstant = source.KeepStrokeWidthScreenConstant,
            MinimumScreenStrokeWidth = source.MinimumScreenStrokeWidth,
            EntityLineWeightWorldScale = source.EntityLineWeightWorldScale,
            // Inverted text knocks out in it (a layout's paper colour); recorded without it, it took the model's.
            BackgroundColorOverride = source.BackgroundColorOverride,
            HiddenEntityIds = CadRenderOptions.NoHiddenEntities
        };

    private BlockVisibilityBuffers GetVisibilityBuffers(int depth)
    {
        while (_visibilityBuffers.Count <= depth)
            _visibilityBuffers.Add(new BlockVisibilityBuffers());
        return _visibilityBuffers[depth];
    }

    private sealed class BlockVisibilityBuffers
    {
        public List<EntityId> CandidateIds { get; } = new(256);
        public List<CadEntity> Candidates { get; } = new(256);
        public List<CadEntity> OrderedCandidates { get; } = new(256);
        public HashSet<EntityId> CandidateSet { get; } = [];
        public List<Direct2DEntityOrderCache.RankedEntity> RankedEntities { get; } = new(256);
    }

    public void Dispose() => _definitionCache.Dispose();
}
