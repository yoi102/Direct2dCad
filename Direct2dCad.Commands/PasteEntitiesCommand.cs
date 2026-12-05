using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

public sealed class PasteEntitiesCommand : ICadCommand
{
    private const CadEntityChangeKind CreatedEntityChangeKinds =
        CadEntityChangeKind.Created |
        CadEntityChangeKind.Geometry |
        CadEntityChangeKind.Appearance |
        CadEntityChangeKind.Visibility |
        CadEntityChangeKind.Fill |
        CadEntityChangeKind.Layer |
        CadEntityChangeKind.DrawOrder |
        CadEntityChangeKind.EmbeddedData |
        CadEntityChangeKind.Opacity |
        CadEntityChangeKind.Rotation;

    private readonly CadClipboardSnapshot _snapshot;
    private readonly CadVectorD _delta;
    private readonly LayerId? _targetLayerId;
    private readonly BlockId _ownerBlockId;
    private readonly bool _validateResolvedLayers;
    private readonly List<EntityId> _createdEntityIds = [];
    private readonly List<BlockId> _createdBlockIds = [];
    private readonly Dictionary<BlockId, CadDetachedBlockDefinition> _detachedBlockDefinitions = [];
    // Table entries the paste added. Undo removes them and redo adds the same instances
    // back, so their ids stay valid for the pasted entities and later commands.
    private readonly List<CadLayer> _createdLayers = [];
    private readonly List<CadStyle> _createdStyles = [];
    private readonly List<CadHatchPatternDefinition> _createdHatchPatterns = [];
    private readonly List<CadLineTypeDefinition> _createdLineTypes = [];
    private bool _executed;

    public string Name => "Paste Entities";
    public IReadOnlyList<EntityId> CreatedEntityIds => _createdEntityIds;

    public PasteEntitiesCommand(
        CadClipboardSnapshot snapshot,
        CadVectorD delta,
        LayerId? targetLayerId = null,
        BlockId? ownerBlockId = null)
        : this(snapshot, delta, targetLayerId, ownerBlockId, validateResolvedLayers: true)
    {
    }

    internal PasteEntitiesCommand(
        CadClipboardSnapshot snapshot,
        CadVectorD delta,
        LayerId? targetLayerId,
        BlockId? ownerBlockId,
        bool validateResolvedLayers)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _delta = delta;
        _targetLayerId = targetLayerId;
        _ownerBlockId = ownerBlockId ?? BlockId.ModelSpace;
        _validateResolvedLayers = validateResolvedLayers;

        if (_snapshot.IsEmpty)
            throw new ArgumentException("Clipboard snapshot must contain at least one entity.", nameof(snapshot));
    }

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_targetLayerId is { } targetLayerId)
            CadEntityAccessPolicy.EnsureCanAddToLayer(document, targetLayerId);
        _ = document.GetBlock(_ownerBlockId);

        if (_executed)
            return Redo(document);

        var context = new PasteEntityContext(
            document,
            _snapshot.BlockDefinitions,
            _snapshot.SourceDocumentToken);
        IReadOnlyList<EntityId> refreshedReferences = [];
        try
        {
            foreach (var item in _snapshot.Items)
            {
                if (TryCreateEntity(
                        context,
                        item,
                        _delta,
                        _ownerBlockId,
                        _targetLayerId,
                        enforceExistingLayerAccess: _validateResolvedLayers,
                        out var created) &&
                    created is not null)
                {
                    _createdEntityIds.Add(created.Id);
                }
            }
            if (context.HasDeferredBlockReferences)
                refreshedReferences = document.RefreshAffectedBlockReferenceBounds(context.DeferredBlockReferenceIds);
            context.RebindDimensions();
        }
        catch
        {
            // All or nothing: a failed paste records no history, so it must not leave
            // half of its layers, styles, blocks or entities behind.
            context.Rollback();
            _createdEntityIds.Clear();
            throw;
        }

        _createdBlockIds.AddRange(context.CreatedBlockIds);
        _createdLayers.AddRange(context.CreatedLayers);
        _createdStyles.AddRange(context.CreatedStyles);
        _createdHatchPatterns.AddRange(context.CreatedHatchPatterns);
        _createdLineTypes.AddRange(context.CreatedLineTypes);
        _executed = true;

        return CreateChangeSet(
            _createdEntityIds.Concat(GetCreatedBlockEntityIds(document)),
            CreatedEntityChangeKinds,
            refreshedReferences);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var erasedIds = new List<EntityId>();
        foreach (var entityId in _createdEntityIds)
        {
            if (!document.TryGetEntity(entityId, out var entity) || entity is null)
                continue;

            entity.Erase();
            erasedIds.Add(entity.Id);
        }

        var detachedEntityIds = new List<EntityId>();
        for (var index = _createdBlockIds.Count - 1; index >= 0; index--)
        {
            var blockId = _createdBlockIds[index];
            var detached = document.DetachBlockDefinition(blockId);
            _detachedBlockDefinitions[blockId] = detached;
            detachedEntityIds.AddRange(detached.Entities.Select(entity => entity.Id));
        }

        // Layers go first because a layer's default style counts as a use of that style,
        // styles before the hatch patterns and line types they use. Anything still used by
        // live content stays; redo only adds back what is missing.
        for (var index = _createdLayers.Count - 1; index >= 0; index--)
        {
            var layerId = _createdLayers[index].Id;
            if (document.Layers.ContainsKey(layerId) && !document.HasEntitiesOnLayer(layerId))
                document.RemoveLayer(layerId);
        }
        if (_createdStyles.Count > 0)
        {
            var usedStyles = document.GetLiveStyleIdsInUse();
            for (var index = _createdStyles.Count - 1; index >= 0; index--)
            {
                var styleId = _createdStyles[index].Id;
                if (document.Styles.ContainsKey(styleId) && !usedStyles.Contains(styleId))
                    document.RemoveStyleCore(styleId);
            }
        }
        if (_createdHatchPatterns.Count > 0)
        {
            var usedPatterns = document.GetHatchPatternIdsInUse();
            for (var index = _createdHatchPatterns.Count - 1; index >= 0; index--)
            {
                var patternId = _createdHatchPatterns[index].Id;
                if (document.HatchPatterns.ContainsKey(patternId) && !usedPatterns.Contains(patternId))
                    document.RemoveHatchPatternCore(patternId);
            }
        }
        if (_createdLineTypes.Count > 0)
        {
            var usedLineTypes = document.GetLineTypeIdsInUse();
            for (var index = _createdLineTypes.Count - 1; index >= 0; index--)
            {
                var lineTypeId = _createdLineTypes[index].Id;
                if (document.LineTypes.ContainsKey(lineTypeId) && !usedLineTypes.Contains(lineTypeId))
                    document.RemoveLineTypeCore(lineTypeId);
            }
        }

        return CreateChangeSet(
            erasedIds.Concat(detachedEntityIds),
            CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility);
    }

    private CadDocumentChangeSet Redo(CadDocument document)
    {
        // Check before changing anything. Entities pasted into a block used to vanish when an
        // undo deleted that block; failing loudly beats silently dropping part of the paste.
        foreach (var entityId in _createdEntityIds)
        {
            if (!document.TryGetEntity(entityId, out var entity) || entity is null)
                throw new InvalidOperationException($"A pasted entity no longer exists, so the paste cannot be redone: {entityId}");
        }

        foreach (var lineType in _createdLineTypes)
        {
            if (!document.LineTypes.ContainsKey(lineType.Id))
                document.AddLineTypeCore(lineType);
        }
        foreach (var pattern in _createdHatchPatterns)
        {
            if (!document.HatchPatterns.ContainsKey(pattern.Id))
                document.AddHatchPatternCore(pattern);
        }
        foreach (var style in _createdStyles)
        {
            if (!document.Styles.ContainsKey(style.Id))
                document.AddStyleCore(style);
        }
        foreach (var layer in _createdLayers)
        {
            if (!document.Layers.ContainsKey(layer.Id))
                document.AddLayerCore(layer);
        }

        foreach (var blockId in _createdBlockIds)
        {
            if (_detachedBlockDefinitions.TryGetValue(blockId, out var definition))
                document.RestoreBlockDefinition(definition, refreshBounds: false);
        }
        _detachedBlockDefinitions.Clear();

        foreach (var entityId in _createdEntityIds)
            document.GetEntity(entityId).Restore();

        var refreshedReferences = _createdBlockIds.Count > 0
            ? document.RefreshBlockReferenceBounds()
            : document.RefreshAffectedBlockReferenceBounds(_createdEntityIds);

        return CreateChangeSet(
            _createdEntityIds.Concat(GetCreatedBlockEntityIds(document)),
            CreatedEntityChangeKinds,
            refreshedReferences);
    }

    private static bool TryCreateEntity(
        PasteEntityContext context,
        CadClipboardEntityItem item,
        CadVectorD delta,
        BlockId ownerBlockId,
        LayerId? targetLayerId,
        bool enforceExistingLayerAccess,
        out CadEntity? created)
    {
        var document = context.Document;
        var layerId = context.ResolveLayer(item.Layer, targetLayerId, enforceExistingLayerAccess);
        var graphicStyleId = context.ResolveStyle(item.GraphicStyle);
        var fillStyleId = context.ResolveStyle(item.FillStyle);
        var textStyleId = context.ResolveStyle(item.TextStyle);

        created = item.Entity switch
        {
            CadDimensionClipboardSnapshot dimension => document.AddDimension(dimension.Definition with
            {
                Anchors = dimension.Definition.Anchors.Select(a => a with { Point = a.Point + delta, Reference = null }).ToArray(),
                Placement = dimension.Definition.Placement + delta
            }, layerId, ownerBlockId),
            CadBlockReferenceClipboardSnapshot blockReference => context.AddDeferredBlockReference(
                context.ResolveBlockDefinition(blockReference.SourceDefinitionBlockId),
                blockReference.Position + delta,
                layerId,
                graphicStyleId,
                blockReference.RotationRadians,
                blockReference.ScaleX,
                blockReference.ScaleY,
                blockReference.State.Name,
                ownerBlockId),
            CadLineClipboardSnapshot line => document.AddLine(
                line.Start + delta,
                line.End + delta,
                layerId,
                graphicStyleId,
                line.State.Name),
            CadCircleClipboardSnapshot circle => document.AddCircle(
                circle.Center + delta,
                circle.Radius,
                layerId,
                graphicStyleId,
                fillStyleId,
                circle.State.Name),
            CadEllipseClipboardSnapshot ellipse => document.AddEllipse(
                ellipse.Center + delta,
                ellipse.RadiusX,
                ellipse.RadiusY,
                layerId,
                graphicStyleId,
                fillStyleId,
                ellipse.State.Name),
            CadEllipseArcClipboardSnapshot ellipseArc => document.AddEllipseArc(
                ellipseArc.Center + delta,
                ellipseArc.RadiusX,
                ellipseArc.RadiusY,
                ellipseArc.StartAngleRadians,
                ellipseArc.SweepAngleRadians,
                layerId,
                graphicStyleId,
                ellipseArc.State.Name),
            CadArcClipboardSnapshot arc => document.AddArc(
                arc.Center + delta,
                arc.Radius,
                arc.StartAngleRadians,
                arc.SweepAngleRadians,
                layerId,
                graphicStyleId,
                arc.State.Name),
            CadRectangleClipboardSnapshot rectangle => document.AddRectangle(
                rectangle.Bounds.Translate(delta),
                rectangle.CornerRadiusX,
                rectangle.CornerRadiusY,
                layerId,
                graphicStyleId,
                fillStyleId,
                rectangle.State.Name),
            CadPolylineClipboardSnapshot polyline => document.AddPolyline(
                polyline.Points.Select(x => x + delta),
                polyline.Closed,
                layerId,
                graphicStyleId,
                fillStyleId,
                polyline.State.Name),
            CadSplineClipboardSnapshot spline => document.AddSpline(
                spline.Geometry.Transform(x => x + delta),
                layerId,
                graphicStyleId,
                fillStyleId,
                spline.State.Name),
            CadRegionClipboardSnapshot region => document.AddRegion(
                region.Contours.Select(c => c.Transform(p => p + delta)), layerId, graphicStyleId, fillStyleId, region.State.Name),
            CadCompositePathClipboardSnapshot path => document.AddCompositePath(
                path.StartPoint + delta,
                TranslateCompositePathSegments(path.Segments, delta),
                path.Closed,
                layerId,
                graphicStyleId,
                fillStyleId,
                path.State.Name),
            CadTextClipboardSnapshot text => CreateText(document, text, delta, layerId, graphicStyleId, textStyleId),
            CadShapeTextClipboardSnapshot shapeText => document.AddShapeText(
                shapeText.Text,
                shapeText.Position + delta,
                shapeText.Height,
                shapeText.RotationRadians,
                shapeText.WidthFactor,
                shapeText.CharacterSpacingFactor,
                shapeText.ObliqueAngleRadians,
                layerId,
                graphicStyleId,
                shapeText.State.Name,
                shapeText.IsInverted,
                shapeText.InvertedMarginFactor,
                shapeText.ShapeFontId),
            CadImageClipboardSnapshot image => document.AddImage(
                image.Bounds.Translate(delta),
                image.PixelWidth,
                image.PixelHeight,
                image.Stride,
                image.Pixels,
                layerId,
                image.ContentType,
                image.SourceName,
                image.State.Name,
                image.Opacity,
                image.RotationRadians),
            CadOleObjectClipboardSnapshot oleObject => document.AddOleObject(
                oleObject.Bounds.Translate(delta),
                oleObject.OleBytes,
                layerId,
                oleObject.ContentType,
                oleObject.SourceName,
                oleObject.State.Name,
                oleObject.Opacity),
            _ => null
        };

        if (created is null)
            return false;

        // Track it before anything below can throw, so a rollback also removes it.
        context.TrackCreatedEntity(created);
        ApplyState(created, item.Entity.State);
        if (created is CadEllipse ellipseEntity && item.Entity is CadEllipseClipboardSnapshot ellipseSnapshot)
            ellipseEntity.SetRotation(ellipseSnapshot.RotationRadians);
        if (created is CadEllipseArc ellipseArcEntity && item.Entity is CadEllipseArcClipboardSnapshot ellipseArcSnapshot)
            ellipseArcEntity.SetRotation(ellipseArcSnapshot.RotationRadians);
        if (created is CadRectangle rectangleEntity && item.Entity is CadRectangleClipboardSnapshot rectangleSnapshot)
            rectangleEntity.SetRotation(rectangleSnapshot.RotationRadians);
        if (created is not CadBlockReference && !ownerBlockId.Equals(BlockId.ModelSpace))
            document.MoveEntityToBlock(created.Id, ownerBlockId);
        context.Record(item, created);
        return true;
    }

    private IReadOnlyList<EntityId> GetCreatedBlockEntityIds(CadDocument document)
    {
        return _createdBlockIds
            .Where(blockId => document.TryGetBlock(blockId, out _))
            .SelectMany(document.GetEntitiesInBlock)
            .Select(entity => entity.Id)
            .ToArray();
    }

    private CadDocumentChangeSet CreateChangeSet(
        IEnumerable<EntityId> entityIds,
        CadEntityChangeKind kind,
        IReadOnlyList<EntityId>? refreshedReferences = null)
    {
        var map = new Dictionary<EntityId, CadEntityChangeKind>();
        foreach (var id in entityIds)
            map[id] = map.GetValueOrDefault(id) | kind;
        if (refreshedReferences is not null)
        {
            foreach (var id in refreshedReferences)
                map[id] = map.GetValueOrDefault(id) | CadEntityChangeKind.Geometry;
        }
        var changes = map.Count == 0
            ? CadDocumentChangeSet.Empty
            : new CadDocumentChangeSet(map.Select(pair => new CadEntityChange(pair.Key, pair.Value)));
        if (_createdBlockIds.Count > 0)
            changes = changes.WithDocumentStructureChanged();
        if (_createdLayers.Count > 0)
            changes = changes.WithTableChanges(CadDocumentTableChangeKind.LayerMetadata);
        if (_createdStyles.Count > 0 || _createdHatchPatterns.Count > 0 || _createdLineTypes.Count > 0)
            changes = changes.WithTableChanges(CadDocumentTableChangeKind.Styles);
        return changes;
    }

    private static CadText CreateText(
        CadDocument document,
        CadTextClipboardSnapshot snapshot,
        CadVectorD delta,
        LayerId layerId,
        StyleId? graphicStyleId,
        StyleId? textStyleId)
    {
        var text = document.AddText(
            snapshot.Text,
            snapshot.Position + delta,
            snapshot.Height,
            snapshot.RotationRadians,
            layerId,
            graphicStyleId,
            textStyleId,
            snapshot.State.Name,
            snapshot.IsInverted,
            snapshot.InvertedMarginFactor);

        if (!snapshot.RequiresBoundsMeasurement)
            text.SetLocalBounds(snapshot.LocalBounds);

        return text;
    }

    private static void ApplyState(CadEntity entity, CadEntityStateClipboardSnapshot state)
    {
        entity.SetLineWeightState(state.LineWeight, state.UseLayerLineWeight);
        entity.SetColorSource(state.ColorSource);
        entity.SetVisible(state.IsVisible);
        entity.SetLocked(state.IsLocked);
        entity.SetStrokeStyle(state.StrokeStyle);
        entity.SetZIndex(state.ZIndex);
    }

    private sealed class PasteEntityContext(
        CadDocument document,
        IReadOnlyList<CadBlockDefinitionClipboardSnapshot> blockDefinitions,
        Guid sourceDocumentToken)
    {
        private readonly Dictionary<CadLayerClipboardSnapshot, LayerId> _layers = [];
        private readonly Dictionary<CadStyleClipboardSnapshot, StyleId?> _styles = [];
        private readonly Dictionary<CadHatchPatternClipboardSnapshot, HatchPatternId> _hatchPatterns = [];
        private readonly IReadOnlyDictionary<BlockId, CadBlockDefinitionClipboardSnapshot> _blockDefinitionSnapshots =
            blockDefinitions.ToDictionary(snapshot => snapshot.SourceBlockId);
        private readonly Dictionary<BlockId, BlockId> _blockDefinitions = [];
        private readonly HashSet<BlockId> _resolvingBlockDefinitions = [];
        // Every entity created so far, including those inside new block definitions.
        private readonly List<EntityId> _createdEntityIds = [];

        public CadDocument Document { get; } = document;

        private bool IsSameDocument =>
            sourceDocumentToken != Guid.Empty &&
            sourceDocumentToken == CadClipboardSnapshotFactory.GetDocumentToken(Document);
        public List<BlockId> CreatedBlockIds { get; } = [];
        public List<CadLayer> CreatedLayers { get; } = [];
        // Asked once per pasted entity; the list above keeps the order the layers are removed in on failure.
        private readonly HashSet<LayerId> _createdLayerIds = [];
        public List<CadStyle> CreatedStyles { get; } = [];
        public List<CadHatchPatternDefinition> CreatedHatchPatterns { get; } = [];
        public List<CadLineTypeDefinition> CreatedLineTypes { get; } = [];
        private readonly List<EntityId> _deferredBlockReferenceIds = [];
        private readonly Dictionary<EntityId, CadEntity> _copies = [];
        private readonly List<(CadDimension Dimension, CadDimensionDefinition Source)> _dimensions = [];

        public bool HasDeferredBlockReferences => _deferredBlockReferenceIds.Count > 0;
        public IReadOnlyList<EntityId> DeferredBlockReferenceIds => _deferredBlockReferenceIds;

        public CadBlockReference AddDeferredBlockReference(
            BlockId definitionBlockId,
            CadPointD position,
            LayerId layerId,
            StyleId? graphicStyleId,
            double rotationRadians,
            double scaleX,
            double scaleY,
            string name,
            BlockId ownerBlockId)
        {
            var reference = Document.AddBlockReference(
                definitionBlockId,
                position,
                layerId,
                graphicStyleId,
                rotationRadians,
                scaleX,
                scaleY,
                name,
                ownerBlockId,
                refreshBounds: false);
            _deferredBlockReferenceIds.Add(reference.Id);
            return reference;
        }

        public void TrackCreatedEntity(CadEntity created) => _createdEntityIds.Add(created.Id);

        /// <summary>Removes everything this paste created, newest first.</summary>
        public void Rollback()
        {
            for (var index = _createdEntityIds.Count - 1; index >= 0; index--)
                Document.RemoveEntity(_createdEntityIds[index]);
            for (var index = CreatedBlockIds.Count - 1; index >= 0; index--)
            {
                if (Document.Blocks.ContainsKey(CreatedBlockIds[index]))
                    Document.RemoveBlockDefinition(CreatedBlockIds[index]);
            }
            for (var index = CreatedLayers.Count - 1; index >= 0; index--)
                Document.RemoveLayer(CreatedLayers[index].Id);
            for (var index = CreatedStyles.Count - 1; index >= 0; index--)
                Document.RemoveStyleCore(CreatedStyles[index].Id);
            for (var index = CreatedHatchPatterns.Count - 1; index >= 0; index--)
                Document.RemoveHatchPatternCore(CreatedHatchPatterns[index].Id);
            for (var index = CreatedLineTypes.Count - 1; index >= 0; index--)
                Document.RemoveLineType(CreatedLineTypes[index].Id);
            Document.RefreshBlockReferenceBounds();
        }

        public void Record(CadClipboardEntityItem item, CadEntity created)
        {
            _copies[item.SourceEntityId] = created;
            if (created is CadDimension dimension && item.Entity is CadDimensionClipboardSnapshot snapshot)
                _dimensions.Add((dimension, snapshot.Definition));
        }

        public void RebindDimensions()
        {
            foreach (var (dimension, source) in _dimensions)
            {
                var rebound = false;
                var anchors = dimension.Definition.Anchors.Select((anchor, index) =>
                {
                    if (source.Anchors[index].Reference is { } reference &&
                        _copies.TryGetValue(new EntityId(reference.EntityId), out var copy) &&
                        copy.OwnerBlockId == dimension.OwnerBlockId)
                    {
                        var updated = anchor with { Reference = reference with { EntityId = copy.Id.Value, OwnerBlockId = copy.OwnerBlockId.Value } };
                        if (!Equals(updated, anchor))
                            rebound = true;
                        return updated;
                    }
                    return anchor;
                }).ToArray();
                if (rebound)
                    dimension.SetDefinition(dimension.Definition with { Anchors = anchors });
                dimension.RefreshAssociation(Document);
            }
        }

        public BlockId ResolveBlockDefinition(BlockId sourceBlockId)
        {
            if (_blockDefinitions.TryGetValue(sourceBlockId, out var cached))
                return cached;
            if (!_blockDefinitionSnapshots.TryGetValue(sourceBlockId, out var snapshot))
                throw new InvalidOperationException($"Clipboard block definition is missing: {sourceBlockId}");

            if (IsSameDocument &&
                Document.TryGetBlock(sourceBlockId, out var sourceDefinition) &&
                sourceDefinition is not null)
            {
                _blockDefinitions[sourceBlockId] = sourceDefinition.Id;
                return sourceDefinition.Id;
            }

            if (CadClipboardBlockImportRegistry.TryResolve(
                    Document,
                    sourceDocumentToken,
                    sourceBlockId,
                    out var importedBlockId))
            {
                _blockDefinitions[sourceBlockId] = importedBlockId;
                return importedBlockId;
            }

            if (!_resolvingBlockDefinitions.Add(sourceBlockId))
                throw new InvalidOperationException($"Clipboard block definition cycle detected: {snapshot.Name}");

            try
            {
                foreach (var nestedReference in snapshot.Entities
                             .Select(item => item.Entity)
                             .OfType<CadBlockReferenceClipboardSnapshot>())
                {
                    ResolveBlockDefinition(nestedReference.SourceDefinitionBlockId);
                }

                var blockId = Document.CreateBlockDefinition(
                    CreateUniqueBlockName(Document, snapshot.Name),
                    snapshot.BasePoint);
                _blockDefinitions[sourceBlockId] = blockId;
                CreatedBlockIds.Add(blockId);

                foreach (var item in snapshot.Entities)
                {
                    if (!TryCreateEntity(
                            this,
                            item,
                            CadVectorD.Zero,
                            blockId,
                            targetLayerId: null,
                            enforceExistingLayerAccess: false,
                            out _))
                    {
                        throw new InvalidOperationException(
                            $"Clipboard block contains an unsupported entity: {snapshot.Name}");
                    }
                }

                CadClipboardBlockImportRegistry.Register(
                    Document,
                    sourceDocumentToken,
                    sourceBlockId,
                    blockId);

                return blockId;
            }
            finally
            {
                _resolvingBlockDefinitions.Remove(sourceBlockId);
            }
        }

        public LayerId ResolveLayer(
            CadLayerClipboardSnapshot snapshot,
            LayerId? targetLayerId,
            bool enforceExistingLayerAccess = false)
        {
            if (targetLayerId is { } overrideLayerId &&
                Document.TryGetLayer(overrideLayerId, out var overrideLayer) &&
                overrideLayer is not null)
            {
                return overrideLayerId;
            }

            if (snapshot.IsDefault &&
                Document.TryGetLayer(LayerId.Default, out var defaultLayer) &&
                defaultLayer is not null)
            {
                if (enforceExistingLayerAccess)
                    CadEntityAccessPolicy.EnsureCanAddToLayer(Document, LayerId.Default);
                _layers[snapshot] = LayerId.Default;
                return LayerId.Default;
            }

            if (_layers.TryGetValue(snapshot, out var cached))
            {
                if (enforceExistingLayerAccess && !_createdLayerIds.Contains(cached))
                    CadEntityAccessPolicy.EnsureCanAddToLayer(Document, cached);
                return cached;
            }

            var existing = Document.Layers.Values.FirstOrDefault(x =>
                string.Equals(x.Name, snapshot.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (enforceExistingLayerAccess)
                    CadEntityAccessPolicy.EnsureCanAddToLayer(Document, existing.Id);
                _layers[snapshot] = existing.Id;
                return existing.Id;
            }

            var layerId = Document.CreateLayer(
                CreateUniqueLayerName(Document, snapshot.Name),
                snapshot.Color,
                snapshot.LineWeight);
            var layer = Document.GetLayer(layerId);
            CreatedLayers.Add(layer);
            _createdLayerIds.Add(layer.Id);
            if (ResolveStyle(snapshot.DefaultGraphicStyle) is { } defaultGraphicStyleId)
                Document.SetLayerDefaultGraphicStyle(layerId, defaultGraphicStyleId);
            layer.SetVisible(snapshot.IsVisible);
            layer.SetLocked(snapshot.IsLocked);
            layer.SetFrozen(snapshot.IsFrozen);
            _layers[snapshot] = layerId;
            return layerId;
        }

        public StyleId? ResolveStyle(CadStyleClipboardSnapshot? snapshot)
        {
            if (snapshot is null)
                return null;

            if (_styles.TryGetValue(snapshot, out var cached))
                return cached;

            var styleId = snapshot switch
            {
                CadGraphicStyleClipboardSnapshot graphic => ResolveGraphicStyle(graphic),
                CadTextStyleClipboardSnapshot text => ResolveTextStyle(text),
                CadGradientFillStyleClipboardSnapshot gradient => ResolveGradientFillStyle(gradient),
                CadHatchFillStyleClipboardSnapshot hatch => ResolveHatchFillStyle(hatch),
                _ => null
            };

            _styles[snapshot] = styleId;
            return styleId;
        }

        private StyleId? ResolveGraphicStyle(CadGraphicStyleClipboardSnapshot snapshot)
        {
            if (TryGetSourceStyle<CadGraphicStyle>(snapshot, out var source))
                return source;

            var lineTypeId = ResolveLineType(snapshot);
            var existing = FindStyle<CadGraphicStyle>(snapshot.Name, x =>
                x.StrokeColor == snapshot.StrokeColor &&
                x.LineWeight == snapshot.LineWeight &&
                x.LineTypeId == lineTypeId);

            return existing?.Id ??
                   TrackStyle(Document.CreateGraphicStyle(
                       CreateUniqueStyleName(Document, snapshot.Name),
                       snapshot.StrokeColor,
                       snapshot.LineWeight,
                       lineTypeId));
        }

        private StyleId? ResolveTextStyle(CadTextStyleClipboardSnapshot snapshot)
        {
            if (TryGetSourceStyle<CadTextStyle>(snapshot, out var source))
                return source;

            var existing = FindStyle<CadTextStyle>(snapshot.Name, x =>
                string.Equals(x.FontFamily, snapshot.FontFamily, StringComparison.OrdinalIgnoreCase) &&
                x.TextHeight.Equals(snapshot.TextHeight) &&
                x.WidthFactor.Equals(snapshot.WidthFactor) &&
                x.ObliqueAngle.Equals(snapshot.ObliqueAngle) &&
                x.IsBold == snapshot.IsBold &&
                x.IsItalic == snapshot.IsItalic);

            return existing?.Id ??
                   TrackStyle(Document.CreateTextStyle(
                       CreateUniqueStyleName(Document, snapshot.Name),
                       snapshot.FontFamily,
                       snapshot.TextHeight,
                       snapshot.WidthFactor,
                       snapshot.ObliqueAngle,
                       snapshot.IsBold,
                       snapshot.IsItalic));
        }

        private StyleId? ResolveGradientFillStyle(CadGradientFillStyleClipboardSnapshot snapshot)
        {
            if (TryGetSourceStyle<CadGradientFillStyle>(snapshot, out var source))
                return source;

            var existing = FindStyle<CadGradientFillStyle>(snapshot.Name, x =>
                x.GradientKind == snapshot.GradientKind &&
                x.Stops.SequenceEqual(snapshot.Stops) &&
                x.GradientAngle.Equals(snapshot.GradientAngle) &&
                x.GradientScale.Equals(snapshot.GradientScale) &&
                x.GradientOrigin == snapshot.GradientOrigin &&
                x.IsCentered == snapshot.IsCentered);

            return existing?.Id ??
                   TrackStyle(Document.CreateGradientFillStyle(
                       CreateUniqueStyleName(Document, snapshot.Name),
                       snapshot.GradientKind,
                       snapshot.Stops,
                       snapshot.GradientAngle,
                       snapshot.GradientScale,
                       snapshot.GradientOrigin,
                       snapshot.IsCentered));
        }

        private StyleId? ResolveHatchFillStyle(CadHatchFillStyleClipboardSnapshot snapshot)
        {
            if (TryGetSourceStyle<CadHatchFillStyle>(snapshot, out var source))
                return source;

            var patternId = ResolveHatchPattern(snapshot.Pattern);
            var existing = FindStyle<CadHatchFillStyle>(snapshot.Name, x =>
                x.PatternId == patternId &&
                x.ForegroundColor == snapshot.ForegroundColor &&
                x.HatchScale.Equals(snapshot.HatchScale) &&
                x.HatchAngle.Equals(snapshot.HatchAngle) &&
                x.HatchOrigin == snapshot.HatchOrigin &&
                x.IsAnnotative == snapshot.IsAnnotative);

            return existing?.Id ??
                   TrackStyle(Document.CreateHatchFillStyle(
                       CreateUniqueStyleName(Document, snapshot.Name),
                       patternId,
                       snapshot.ForegroundColor,
                       snapshot.HatchScale,
                       snapshot.HatchAngle,
                       snapshot.HatchOrigin,
                       snapshot.IsAnnotative));
        }

        // Within the copied document the style is still the right one, even if another
        // style happens to look the same; matching by looks could switch the entity's style.
        private bool TryGetSourceStyle<TStyle>(CadStyleClipboardSnapshot snapshot, out StyleId styleId)
            where TStyle : CadStyle
        {
            if (IsSameDocument &&
                snapshot.SourceStyleId is { } sourceId &&
                Document.TryGetStyle(sourceId, out var style) &&
                style is TStyle)
            {
                styleId = sourceId;
                return true;
            }

            styleId = default;
            return false;
        }

        // A style with the same name and looks wins over a look-alike with another name.
        private TStyle? FindStyle<TStyle>(string name, Func<TStyle, bool> matches)
            where TStyle : CadStyle
        {
            var candidates = Document.Styles.Values.OfType<TStyle>().Where(matches).ToArray();
            return candidates.FirstOrDefault(x => string.Equals(x.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase)) ??
                   candidates.FirstOrDefault();
        }

        private StyleId TrackStyle(StyleId styleId)
        {
            CreatedStyles.Add(Document.Styles[styleId]);
            return styleId;
        }

        // Line type ids are per document. Map the copied definition by name, creating it when
        // the target has none; within the same document the original id is kept.
        private LineTypeId ResolveLineType(CadGraphicStyleClipboardSnapshot snapshot)
        {
            if (snapshot.LineTypeId == LineTypeId.Continuous)
                return LineTypeId.Continuous;
            if (IsSameDocument && Document.LineTypes.ContainsKey(snapshot.LineTypeId))
                return snapshot.LineTypeId;
            if (snapshot.LineType is not { } definition)
                return LineTypeId.Continuous;

            var existing = Document.LineTypes.Values.FirstOrDefault(x =>
                string.Equals(x.Name, definition.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
                return existing.Id;

            var lineTypeId = Document.CreateLineType(definition.Name, definition.DashPattern, definition.Description);
            CreatedLineTypes.Add(Document.GetLineType(lineTypeId));
            return lineTypeId;
        }

        private HatchPatternId ResolveHatchPattern(CadHatchPatternClipboardSnapshot snapshot)
        {
            if (_hatchPatterns.TryGetValue(snapshot, out var cached))
                return cached;

            var existing = Document.HatchPatterns.Values.FirstOrDefault(x =>
                string.Equals(x.Name, snapshot.Name, StringComparison.OrdinalIgnoreCase) &&
                x.Lines.SequenceEqual(snapshot.Lines));
            if (existing is not null)
            {
                _hatchPatterns[snapshot] = existing.Id;
                return existing.Id;
            }

            var patternId = Document.CreateHatchPattern(
                CreateUniqueHatchPatternName(Document, snapshot.Name),
                snapshot.Lines,
                snapshot.Description);
            CreatedHatchPatterns.Add(Document.GetHatchPattern(patternId));
            _hatchPatterns[snapshot] = patternId;
            return patternId;
        }
    }

    private static IEnumerable<CadCompositePathSegment> TranslateCompositePathSegments(
        IEnumerable<CadCompositePathSegment> segments,
        CadVectorD delta)
    {
        return segments.Select<CadCompositePathSegment, CadCompositePathSegment>(segment => segment switch
        {
            CadCompositeLineSegment line => new CadCompositeLineSegment(line.End + delta),
            CadCompositeArcSegment arc => new CadCompositeArcSegment(arc.Center + delta, arc.SweepAngleRadians),
            CadCompositeSplineSegment spline => new CadCompositeSplineSegment(spline.FitPoints.Select(point => point + delta)),
            _ => throw new NotSupportedException($"Unsupported composite path segment: {segment.GetType().Name}")
        });
    }

    private static string CreateUniqueLayerName(CadDocument document, string baseName)
    {
        baseName = string.IsNullOrWhiteSpace(baseName) ? "Layer" : baseName.Trim();
        return CreateUniqueName(baseName, name => document.Layers.Values.Any(x =>
            string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)));
    }

    private static string CreateUniqueStyleName(CadDocument document, string baseName)
    {
        baseName = string.IsNullOrWhiteSpace(baseName) ? "Pasted Style" : baseName.Trim();
        return CreateUniqueName(baseName, name => document.Styles.Values.Any(x =>
            string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)));
    }

    private static string CreateUniqueBlockName(CadDocument document, string baseName)
    {
        baseName = string.IsNullOrWhiteSpace(baseName) ? "Pasted Block" : baseName.Trim();
        return CreateUniqueName(baseName, name => document.Blocks.Values.Any(x =>
            string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)));
    }

    private static string CreateUniqueHatchPatternName(CadDocument document, string baseName)
    {
        baseName = string.IsNullOrWhiteSpace(baseName) ? "Pasted Hatch" : baseName.Trim();
        return CreateUniqueName(baseName, name => document.HatchPatterns.Values.Any(x =>
            string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)));
    }

    private static string CreateUniqueName(string baseName, Func<string, bool> exists)
    {
        if (!exists(baseName))
            return baseName;

        for (var index = 2; ; index++)
        {
            var name = $"{baseName} {index}";
            if (!exists(name))
                return name;
        }
    }

}
