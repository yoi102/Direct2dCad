using Direct2dCad.Commands;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor.Commands;
using Direct2dCad.Editor.History;
using Direct2dCad.Indexing;
using Direct2dCad.Rendering;

namespace Direct2dCad.Editor;

public sealed class CadEditor
{
    private readonly CadDocumentChangeDispatcher _documentChanges;

    public CadDocument Document { get; }
    public CadViewport Viewport { get; }
    public CadSelectionSet Selection { get; }
    public ICadSpatialIndex SpatialIndex { get; }
    public DirtySet DirtySet { get; }
    public CadDocumentCommandManager DocumentCommands { get; }
    public CadEditorCommandManager EditorCommands { get; }
    public CommandHistorySettings DocumentHistorySettings => DocumentCommands.Settings;
    public CommandHistorySettings EditorHistorySettings => EditorCommands.Settings;
    public BlockId ActiveOwnerBlockId { get; set; } = BlockId.ModelSpace;

    // Runtime invalidation token, not a saved revision or an undo-history position.
    public long DocumentChangeVersion { get; private set; }
    public CadDocumentChangeSet LastDocumentChanges { get; private set; } = CadDocumentChangeSet.Empty;
    public long LayerChangeVersion { get; private set; }
    public long EntityAccessVersion { get; private set; }
    public long BlockCatalogVersion { get; private set; }

    public event EventHandler<CadDocumentChangeSet>? DocumentChanged;
    public event EventHandler<CadEditorCommandResult>? EditorStateChanged;
    public event EventHandler<CadCommandActivity>? CommandActivity;

    public CadEditor(CadDocument document)
        : this(document, new CadViewport(), new CadSelectionSet(), new CadSpatialIndex())
    {
    }

    public CadEditor(
        CadDocument document,
        CadViewport viewport,
        CadSelectionSet selection,
        ICadSpatialIndex spatialIndex)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        Viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        Selection = selection ?? throw new ArgumentNullException(nameof(selection));
        SpatialIndex = spatialIndex ?? throw new ArgumentNullException(nameof(spatialIndex));
        DirtySet = new DirtySet();

        _documentChanges = new CadDocumentChangeDispatcher(Document, DirtySet, SpatialIndex);
        DocumentCommands = new CadDocumentCommandManager(
            Document,
            _documentChanges,
            new CommandHistory<ICadCommand>());
        EditorCommands = new CadEditorCommandManager(
            Document,
            Viewport,
            Selection,
            SpatialIndex,
            _documentChanges,
            new CommandHistory<ICadEditorCommand>());

        _documentChanges.DocumentChanged += (_, result) =>
        {
            DocumentChangeVersion = unchecked(DocumentChangeVersion + 1);
            LastDocumentChanges = result;
            if (result.AffectsDocumentStructure ||
                (result.TableChanges & CadDocumentTableChangeKind.BlockMetadata) != 0 ||
                result.EntityChanges.Any(change =>
                    (change.Kind & (CadEntityChangeKind.Created | CadEntityChangeKind.Deleted)) != 0 &&
                    (!Document.TryGetEntity(change.EntityId, out var entity) || entity is null ||
                     entity is CadBlockReference ||
                     Document.TryGetBlock(entity.OwnerBlockId, out var block) && block is { IsSystem: false })))
                BlockCatalogVersion = unchecked(BlockCatalogVersion + 1);
            const CadEntityChangeKind layerMembershipChanges =
                CadEntityChangeKind.Created | CadEntityChangeKind.Deleted |
                CadEntityChangeKind.Layer | CadEntityChangeKind.Visibility;
            if (result.AffectsDocumentStructure || result.AffectsLayerProperties ||
                result.EntityChanges.Any(change => (change.Kind & layerMembershipChanges) != 0))
                LayerChangeVersion = unchecked(LayerChangeVersion + 1);
            if (result.AffectsDocumentStructure || result.AffectsLayoutStructure || result.AffectsLayerAccess ||
                result.EntityChanges.Any(change => (change.Kind &
                    (layerMembershipChanges | CadEntityChangeKind.Metadata)) != 0))
                EntityAccessVersion = unchecked(EntityAccessVersion + 1);
            DocumentChanged?.Invoke(this, result);
        };
        EditorCommands.Changed += (_, result) => EditorStateChanged?.Invoke(this, result);
        DocumentCommands.Activity += (_, activity) => CommandActivity?.Invoke(this, activity);
        EditorCommands.Activity += (_, activity) => CommandActivity?.Invoke(this, activity);
        RebuildSpatialIndex();
    }

    public CadDocumentChangeSet Execute(ICadCommand command) => DocumentCommands.Execute(command);

    public CadDocumentChangeSet ExecuteInBatch(ICadCommand command, Guid batchId) =>
        DocumentCommands.ExecuteInBatch(command, batchId);

    /// <summary>Pins created entities to the current editing owner before publishing changes, including redo.</summary>
    public CadDocumentChangeSet ExecuteCreationInBatch(ICadCommand command, Guid batchId) =>
        DocumentCommands.ExecuteInBatch(new CreateEntitiesInOwnerCommand(command, ActiveOwnerBlockId), batchId);

    public CadEditorCommandResult Execute(ICadEditorCommand command) => EditorCommands.Execute(command);

    public CadEditorCommandResult ExecuteRange(
        IEnumerable<ICadEditorCommand> commands,
        string name = "Command Batch")
    {
        return EditorCommands.ExecuteRange(commands, name);
    }

    public CadDocumentChangeSet ExecuteRange(
        IEnumerable<ICadCommand> commands,
        string name = "Command Batch")
    {
        return DocumentCommands.ExecuteRange(commands, name);
    }

    public CadDocumentChangeSet Undo() => DocumentCommands.Undo();

    public CadDocumentChangeSet UndoBatch(Guid batchId) => DocumentCommands.UndoBatch(batchId);

    public CadDocumentChangeSet RollbackDocumentBatch(Guid batchId, int commandCount) =>
        DocumentCommands.RollbackBatch(batchId, commandCount);

    public CadDocumentChangeSet Redo() => DocumentCommands.Redo();

    public CadDocumentChangeSet UndoDocument() => DocumentCommands.Undo();

    public CadDocumentChangeSet RedoDocument() => DocumentCommands.Redo();

    public CadEditorCommandResult UndoEditor() => EditorCommands.Undo();

    public CadEditorCommandResult RedoEditor() => EditorCommands.Redo();

    public object CreateDocumentHistorySnapshot() => DocumentCommands.CreateUndoHistorySnapshot();

    public bool DocumentHistoryEquals(object? snapshot) => DocumentCommands.UndoHistoryEquals(snapshot);

    public CadDocumentChangeSet DrainDirtyChanges() => DirtySet.Drain();

    public LayoutId CreateLayout(string name, double paperWidth = 420, double paperHeight = 297)
    {
        var command = new CreateLayoutCommand(name, paperWidth, paperHeight);
        DocumentCommands.Execute(command);
        return command.CreatedLayoutId ??
               throw new InvalidOperationException("Create Layout did not create a layout.");
    }

    public CadDocumentChangeSet DeleteLayout(LayoutId layoutId) =>
        DocumentCommands.Execute(new DeleteLayoutCommand(layoutId));

    public CadDocumentChangeSet RenameLayout(LayoutId layoutId, string name) =>
        DocumentCommands.Execute(new RenameLayoutCommand(layoutId, name));

    public CadDocumentChangeSet SetLayoutPaper(
        LayoutId layoutId,
        CadLayoutPaperSnapshot settings) =>
        DocumentCommands.Execute(new SetLayoutPaperCommand(layoutId, settings));

    public LayoutViewportId AddLayoutViewport(
        LayoutId layoutId,
        CadRectD bounds,
        CadPointD modelCenter,
        double scale,
        double rotationRadians = 0)
    {
        var command = new AddLayoutViewportCommand(
            layoutId,
            bounds,
            modelCenter,
            scale,
            rotationRadians);
        DocumentCommands.Execute(command);
        return command.CreatedViewportId ??
               throw new InvalidOperationException("Add Layout Viewport did not create a viewport.");
    }

    public LayoutViewportId AddLayoutViewport(
        LayoutId layoutId,
        CadRectD bounds,
        CadPointD modelCenter,
        double scale,
        double rotationRadians,
        Guid batchId)
    {
        var command = new AddLayoutViewportCommand(
            layoutId,
            bounds,
            modelCenter,
            scale,
            rotationRadians);
        DocumentCommands.ExecuteInBatch(command, batchId);
        return command.CreatedViewportId ??
               throw new InvalidOperationException("Add Layout Viewport did not create a viewport.");
    }

    public CadDocumentChangeSet RemoveLayoutViewport(
        LayoutId layoutId,
        LayoutViewportId viewportId) =>
        DocumentCommands.Execute(new RemoveLayoutViewportCommand(layoutId, viewportId));

    public CadDocumentChangeSet SetLayoutViewport(
        LayoutId layoutId,
        LayoutViewportId viewportId,
        CadLayoutViewportSnapshot settings) =>
        DocumentCommands.Execute(new SetLayoutViewportCommand(layoutId, viewportId, settings));

    public CadDocumentChangeSet SetLayoutViewport(
        LayoutId layoutId,
        LayoutViewportId viewportId,
        CadLayoutViewportSnapshot settings,
        Guid batchId) =>
        DocumentCommands.ExecuteInBatch(
            new SetLayoutViewportCommand(layoutId, viewportId, settings),
            batchId);

    public CadDocumentChangeSet SetLayoutPaperColor(LayoutId layoutId, CadColor color) =>
        DocumentCommands.Execute(new SetLayoutPaperColorCommand(layoutId, color));

    /// <summary>Applies derived text metrics without creating an edit/history entry.</summary>
    public CadDocumentChangeSet ApplyDerivedTextBounds(IReadOnlyList<CadTextBoundsMeasurement> measurements)
    {
        ArgumentNullException.ThrowIfNull(measurements);
        var changes = new List<CadEntityChange>();
        foreach (var measurement in measurements)
        {
            if (Document.TryGetEntity(measurement.EntityId, out var entity) &&
                entity is CadText { IsErased: false } text && measurement.Matches(text) &&
                text.SetLocalBounds(measurement.LocalBounds))
                changes.Add(new(text.Id, CadEntityChangeKind.Geometry));
        }
        if (changes.Count == 0) return CadDocumentChangeSet.Empty;
        return PublishDocumentChanges(new CadDocumentChangeSet(changes) { IsDerivedGeometry = true });
    }

    public CadDocumentChangeSet PublishDocumentChanges(CadDocumentChangeSet changes)
    {
        _documentChanges.Publish(changes);
        return changes;
    }

    public bool TryGetEntity(EntityId entityId, out CadEntity? entity)
    {
        return Document.TryGetEntity(entityId, out entity);
    }

    public CadEntity GetEntity(EntityId entityId)
    {
        return Document.GetEntity(entityId);
    }

    public TEntity GetEntity<TEntity>(EntityId entityId)
        where TEntity : CadEntity
    {
        return Document.GetEntity(entityId) is TEntity entity
            ? entity
            : throw new InvalidOperationException($"Entity {entityId} is not {typeof(TEntity).Name}.");
    }

    public LayerId CreateLayer(
        string name,
        CadColor color,
        CadLineWeight lineWeight,
        StyleId? defaultGraphicStyleId = null,
        int? drawingPriority = null)
    {
        var command = new CreateLayerCommand(
            name,
            color,
            lineWeight,
            defaultGraphicStyleId,
            drawingPriority);
        DocumentCommands.Execute(command);
        return command.LayerId
               ?? throw new InvalidOperationException("Create Layer did not return a layer id.");
    }

    public CadDocumentChangeSet DeleteLayer(LayerId layerId)
    {
        return DocumentCommands.Execute(new DeleteLayerCommand(layerId));
    }

    public CadDocumentChangeSet RenameLayer(LayerId layerId, string name)
    {
        return DocumentCommands.Execute(new RenameLayerCommand(layerId, name));
    }

    public CadDocumentChangeSet RenameEntity(EntityId entityId, string name)
    {
        return DocumentCommands.Execute(new RenameEntityCommand(entityId, name));
    }

    public CadDocumentChangeSet SetLayerState(
        LayerId layerId,
        bool isVisible,
        bool isLocked,
        bool isFrozen)
    {
        return DocumentCommands.Execute(new SetLayerStateCommand(layerId, isVisible, isLocked, isFrozen));
    }

    public CadDocumentChangeSet SetLayerAppearance(
        LayerId layerId,
        CadColor color,
        CadLineWeight lineWeight)
    {
        return DocumentCommands.Execute(new SetLayerAppearanceCommand(layerId, color, lineWeight));
    }

    public CadDocumentChangeSet SetLayerDrawingPriorities(IReadOnlyDictionary<LayerId, int> priorities)
    {
        return DocumentCommands.Execute(new SetLayerDrawingPrioritiesCommand(priorities));
    }

    public EntityId AddLine(
        CadPointD start,
        CadPointD end,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null)
    {
        var command = new AddLineCommand(
            start,
            end,
            layerId,
            graphicStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddCircle(
        CadPointD center,
        double radius,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null)
    {
        var command = new AddCircleCommand(
            center,
            radius,
            layerId,
            graphicStyleId,
            fillStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddEllipse(
        CadPointD center,
        double radiusX,
        double radiusY,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null,
        double rotationRadians = 0)
    {
        var command = new AddEllipseCommand(
            center,
            radiusX,
            radiusY,
            layerId,
            graphicStyleId,
            fillStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle,
            rotationRadians);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddEllipseArc(
        CadPointD center,
        double radiusX,
        double radiusY,
        double startAngleRadians,
        double sweepAngleRadians,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null,
        double rotationRadians = 0)
    {
        var command = new AddEllipseArcCommand(
            center,
            radiusX,
            radiusY,
            startAngleRadians,
            sweepAngleRadians,
            layerId,
            graphicStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle,
            rotationRadians);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddArc(
        CadPointD center,
        double radius,
        double startAngleRadians,
        double sweepAngleRadians,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null)
    {
        var command = new AddArcCommand(
            center,
            radius,
            startAngleRadians,
            sweepAngleRadians,
            layerId,
            graphicStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddRectangle(
        CadRectD bounds,
        double cornerRadiusX = 0,
        double cornerRadiusY = 0,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null)
    {
        var command = new AddRectangleCommand(
            bounds,
            cornerRadiusX,
            cornerRadiusY,
            layerId,
            graphicStyleId,
            fillStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddImage(
        CadRectD bounds,
        int pixelWidth,
        int pixelHeight,
        int stride,
        byte[] pixels,
        LayerId? layerId = null,
        string contentType = "image/bgra32",
        string sourceName = "",
        string name = "",
        int zIndex = 0,
        bool isVisible = true,
        double opacity = 1.0,
        double rotationRadians = 0.0)
    {
        var command = new AddImageCommand(
            bounds,
            pixelWidth,
            pixelHeight,
            stride,
            pixels,
            layerId,
            contentType,
            sourceName,
            name,
            zIndex,
            isVisible,
            opacity,
            rotationRadians);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddOleObject(
        CadRectD bounds,
        byte[] oleBytes,
        LayerId? layerId = null,
        string contentType = "application/x-ole-storage",
        string sourceName = "",
        string name = "",
        int zIndex = 0,
        bool isVisible = true,
        double opacity = 1.0)
    {
        var command = new AddOleObjectCommand(
            bounds,
            oleBytes,
            layerId,
            contentType,
            sourceName,
            name,
            zIndex,
            isVisible,
            opacity);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddPolygon(
        IEnumerable<CadPointD> points,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null)
    {
        var command = new AddPolygonCommand(
            points,
            layerId,
            graphicStyleId,
            fillStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddPolyline(
        IEnumerable<CadPointD> points,
        bool closed = false,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null)
    {
        var command = new AddPolylineCommand(
            points,
            closed,
            layerId,
            graphicStyleId,
            fillStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddSpline(
        IEnumerable<CadPointD> fitPoints,
        bool closed = false,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "",
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true,
        CadStrokeStyle? strokeStyle = null)
    {
        var command = new AddSplineCommand(
            fitPoints,
            closed,
            layerId,
            graphicStyleId,
            fillStyleId,
            name,
            lineWeight,
            zIndex,
            isVisible,
            strokeStyle);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddSpline(CadSplineGeometry geometry, LayerId? layerId = null, StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null, string name = "", CadLineWeight? lineWeight = null, int zIndex = 0,
        bool isVisible = true, CadStrokeStyle? strokeStyle = null)
    {
        var command = new AddSplineCommand(geometry, layerId, graphicStyleId, fillStyleId, name, lineWeight, zIndex, isVisible, strokeStyle);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddText(
        string text,
        CadPointD position,
        double height,
        double rotationRadians = 0,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? textStyleId = null,
        string name = "",
        bool isInverted = false,
        double invertedMarginFactor = CadText.DefaultInvertedMarginFactor,
        CadLineWeight? lineWeight = null,
        int zIndex = 0,
        bool isVisible = true)
    {
        var command = new AddTextCommand(
            text,
            position,
            height,
            rotationRadians,
            layerId,
            graphicStyleId,
            textStyleId,
            name,
            isInverted,
            invertedMarginFactor,
            lineWeight,
            zIndex,
            isVisible);

        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public EntityId AddShapeText(
        string text,
        CadPointD position,
        double height,
        double rotationRadians = 0,
        double widthFactor = CadStrokeFont.DefaultWidthFactor,
        double characterSpacingFactor = CadStrokeFont.DefaultCharacterSpacingFactor,
        double obliqueAngleRadians = CadStrokeFont.DefaultObliqueAngleRadians,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        string name = "",
        bool isInverted = false,
        double invertedMarginFactor = CadShapeText.DefaultInvertedMarginFactor,
        CadShapeFontId shapeFontId = default)
    {
        var command = new AddShapeTextCommand(
            text,
            position,
            height,
            rotationRadians,
            widthFactor,
            characterSpacingFactor,
            obliqueAngleRadians,
            layerId,
            graphicStyleId,
            name,
            isInverted,
            invertedMarginFactor,
            shapeFontId);

        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public CadDocumentChangeSet DeleteEntity(EntityId entityId)
    {
        return DeleteEntities([entityId]);
    }

    public CadDocumentChangeSet DeleteEntities(IEnumerable<EntityId> entityIds)
    {
        return DocumentCommands.Execute(new DeleteEntitiesCommand(entityIds));
    }

    public CadDocumentChangeSet MoveEntities(IEnumerable<EntityId> entityIds, CadVectorD delta)
    {
        return DocumentCommands.Execute(new MoveEntitiesCommand(entityIds, delta));
    }

    public CreateBlockCommand CreateBlock(
        IEnumerable<EntityId> entityIds,
        string name,
        CadPointD basePoint,
        LayerId referenceLayerId,
        string referenceName = "")
    {
        var command = new CreateBlockCommand(
            entityIds,
            name,
            basePoint,
            ActiveOwnerBlockId,
            referenceLayerId,
            referenceName);
        DocumentCommands.Execute(command);
        return command;
    }

    public EntityId InsertBlockReference(
        BlockId definitionBlockId,
        CadPointD position,
        LayerId layerId,
        double rotationRadians = 0,
        double scaleX = 1,
        double scaleY = 1,
        string name = "")
    {
        var command = new InsertBlockReferenceCommand(
            definitionBlockId,
            ActiveOwnerBlockId,
            position,
            layerId,
            rotationRadians,
            scaleX,
            scaleY,
            name);
        ExecuteCreation(command);
        return GetCreatedEntityId(command.CreatedEntityId, command.Name);
    }

    public CadDocumentChangeSet RenameBlock(BlockId blockId, string name) =>
        DocumentCommands.Execute(new RenameBlockCommand(blockId, name));

    public CadDocumentChangeSet DeleteBlock(BlockId blockId) =>
        DocumentCommands.Execute(new DeleteBlockDefinitionCommand(blockId));

    public CadDocumentChangeSet SetBlockReferenceTransform(
        EntityId entityId,
        CadPointD position,
        double rotationRadians,
        double scaleX,
        double scaleY) =>
        DocumentCommands.Execute(new SetBlockReferenceTransformCommand(
            entityId,
            position,
            rotationRadians,
            scaleX,
            scaleY));

    public CadDocumentChangeSet SetBlockReferenceDefinition(EntityId entityId, BlockId definitionBlockId) =>
        DocumentCommands.Execute(new SetBlockReferenceDefinitionCommand(entityId, definitionBlockId));

    public CadDocumentChangeSet SetBlockDefinitionBasePoint(BlockId blockId, CadPointD basePoint) =>
        DocumentCommands.Execute(new SetBlockDefinitionBasePointCommand(blockId, basePoint));

    public IReadOnlyList<EntityId> DuplicateEntities(IEnumerable<EntityId> entityIds, CadVectorD delta)
    {
        var command = new DuplicateEntitiesCommand(entityIds, delta, ActiveOwnerBlockId);
        DocumentCommands.Execute(command);
        return command.CreatedEntityIds.ToArray();
    }

    public ExplodeEntitiesCommand ExplodeEntities(IEnumerable<EntityId> entityIds)
    {
        var command = new ExplodeEntitiesCommand(entityIds);
        DocumentCommands.Execute(command);
        return command;
    }

    public PurgeDocumentCommand PurgeUnused(
        BlockId? protectedBlockId = null,
        LayerId? protectedLayerId = null,
        IEnumerable<StyleId>? protectedStyleIds = null) =>
        PurgeUnused(new PurgeDocumentCommand(protectedBlockId, protectedLayerId, protectedStyleIds));

    /// <param name="protection">
    /// What must stay although nothing uses it yet, asked again on every redo: it can change after an undo (the
    /// drawing defaults, the current layer, the block being edited).
    /// </param>
    public PurgeDocumentCommand PurgeUnused(Func<PurgeProtection> protection) =>
        PurgeUnused(new PurgeDocumentCommand(protection));

    private PurgeDocumentCommand PurgeUnused(PurgeDocumentCommand command)
    {
        // A purge that finds nothing is not run: it would still be an undo step, mark a saved drawing modified and drop
        // the redo history. The returned command then reports zero purged items.
        if (!command.FindsNothingToPurge(Document))
            DocumentCommands.Execute(command);
        return command;
    }

    public CadDocumentChangeSet MatchProperties(EntityId sourceEntityId, IEnumerable<EntityId> targetEntityIds) =>
        DocumentCommands.Execute(new MatchPropertiesCommand(sourceEntityId, targetEntityIds));

    public CadDocumentChangeSet SetEntityLocked(EntityId entityId, bool isLocked) =>
        SetEntityLocked([entityId], isLocked);

    public CadDocumentChangeSet SetEntityLocked(IEnumerable<EntityId> entityIds, bool isLocked) =>
        DocumentCommands.Execute(new SetEntityLockedCommand(entityIds, isLocked));

    public IReadOnlyList<EntityId> PasteEntities(CadClipboardSnapshot snapshot, CadVectorD delta, LayerId? targetLayerId = null)
    {
        var command = new PasteEntitiesCommand(snapshot, delta, targetLayerId, ActiveOwnerBlockId);
        DocumentCommands.Execute(command);
        return command.CreatedEntityIds.ToArray();
    }

    public CadDocumentChangeSet SetLineGeometry(EntityId entityId, CadPointD start, CadPointD end)
    {
        return DocumentCommands.Execute(new SetLineGeometryCommand(entityId, start, end));
    }

    public CadDocumentChangeSet SetCircleGeometry(EntityId entityId, CadPointD center, double radius)
    {
        return DocumentCommands.Execute(new SetCircleGeometryCommand(entityId, center, radius));
    }

    public CadDocumentChangeSet SetEllipseGeometry(EntityId entityId, CadPointD center, double radiusX, double radiusY)
    {
        return DocumentCommands.Execute(new SetEllipseGeometryCommand(entityId, center, radiusX, radiusY));
    }

    public CadDocumentChangeSet SetArcGeometry(
        EntityId entityId,
        CadPointD center,
        double radius,
        double startAngleRadians,
        double sweepAngleRadians)
    {
        return DocumentCommands.Execute(new SetArcGeometryCommand(
            entityId,
            center,
            radius,
            startAngleRadians,
            sweepAngleRadians));
    }

    public CadDocumentChangeSet SetRectangleGeometry(EntityId entityId, CadRectD bounds)
    {
        return DocumentCommands.Execute(new SetRectangleGeometryCommand(entityId, bounds));
    }

    public CadDocumentChangeSet SetImageBounds(EntityId entityId, CadRectD bounds)
    {
        return DocumentCommands.Execute(new SetImageBoundsCommand(entityId, bounds));
    }

    public CadDocumentChangeSet SetImageRotation(EntityId entityId, double rotationRadians)
    {
        return DocumentCommands.Execute(new SetImageRotationCommand(entityId, rotationRadians));
    }

    public CadDocumentChangeSet SetOleObjectBounds(EntityId entityId, CadRectD bounds)
    {
        return DocumentCommands.Execute(new SetOleObjectBoundsCommand(entityId, bounds));
    }

    public CadDocumentChangeSet SetOleObjectData(
        EntityId entityId,
        byte[] oleBytes,
        string contentType,
        string sourceName)
    {
        return DocumentCommands.Execute(new SetOleObjectDataCommand(
            entityId,
            oleBytes,
            contentType,
            sourceName));
    }

    public CadDocumentChangeSet SetRectangleCornerRadius(EntityId entityId, double radiusX, double radiusY)
    {
        return DocumentCommands.Execute(new SetRectangleCornerRadiusCommand(entityId, radiusX, radiusY));
    }

    public CadDocumentChangeSet SetPolylineGeometry(EntityId entityId, IEnumerable<CadPointD> points, bool closed)
    {
        return DocumentCommands.Execute(new SetPolylineGeometryCommand(entityId, points, closed));
    }

    public CadDocumentChangeSet SetSplineGeometry(EntityId entityId, IEnumerable<CadPointD> fitPoints, bool closed)
    {
        return DocumentCommands.Execute(new SetSplineGeometryCommand(entityId, fitPoints, closed));
    }

    public CadDocumentChangeSet SetSplineGeometry(EntityId entityId, CadSplineGeometry geometry) =>
        DocumentCommands.Execute(new SetSplineGeometryCommand(entityId, geometry));

    public CadDocumentChangeSet SetTextContent(EntityId entityId, string text)
    {
        return DocumentCommands.Execute(new SetTextContentCommand(entityId, text));
    }

    public CadDocumentChangeSet SetShapeTextContent(EntityId entityId, string text)
    {
        return DocumentCommands.Execute(new SetShapeTextContentCommand(entityId, text));
    }

    public CadDocumentChangeSet SetTextGeometry(
        EntityId entityId,
        CadPointD position,
        double height,
        double rotationRadians = 0)
    {
        return DocumentCommands.Execute(new SetTextGeometryCommand(entityId, position, height, rotationRadians));
    }

    public CadDocumentChangeSet SetShapeTextGeometry(
        EntityId entityId,
        CadPointD position,
        double height,
        double rotationRadians,
        double widthFactor,
        double characterSpacingFactor,
        double obliqueAngleRadians)
    {
        return DocumentCommands.Execute(new SetShapeTextGeometryCommand(
            entityId,
            position,
            height,
            rotationRadians,
            widthFactor,
            characterSpacingFactor,
            obliqueAngleRadians));
    }

    public CadDocumentChangeSet SetShapeTextFont(EntityId entityId, CadShapeFontId shapeFontId)
    {
        return SetShapeTextFont([entityId], shapeFontId);
    }

    public CadDocumentChangeSet SetShapeTextFont(IEnumerable<EntityId> entityIds, CadShapeFontId shapeFontId)
    {
        return DocumentCommands.Execute(new SetShapeTextFontCommand(entityIds, shapeFontId));
    }

    public CadDocumentChangeSet SetTextStyle(EntityId entityId, StyleId? textStyleId)
    {
        return DocumentCommands.Execute(new SetTextStyleCommand(entityId, textStyleId));
    }

    public CadDocumentChangeSet SetTextInverted(EntityId entityId, bool isInverted)
    {
        return SetTextInverted([entityId], isInverted);
    }

    public CadDocumentChangeSet SetTextInverted(IEnumerable<EntityId> entityIds, bool isInverted)
    {
        return DocumentCommands.Execute(new SetTextInvertedCommand(entityIds, isInverted));
    }

    public CadDocumentChangeSet SetTextInvertedMarginFactor(EntityId entityId, double marginFactor)
    {
        return SetTextInvertedMarginFactor([entityId], marginFactor);
    }

    public CadDocumentChangeSet SetTextInvertedMarginFactor(IEnumerable<EntityId> entityIds, double marginFactor)
    {
        return DocumentCommands.Execute(new SetTextInvertedMarginFactorCommand(entityIds, marginFactor));
    }

    public CadDocumentChangeSet SetEntityColor(EntityId entityId, CadColor color)
    {
        return SetEntityColor([entityId], color);
    }

    public CadDocumentChangeSet SetEntityColor(IEnumerable<EntityId> entityIds, CadColor color)
    {
        return DocumentCommands.Execute(new SetEntityColorCommand(entityIds, color));
    }

    public CadDocumentChangeSet SetEntityUseLayerColor(EntityId entityId, bool useLayerColor)
    {
        return SetEntityUseLayerColor([entityId], useLayerColor);
    }

    public CadDocumentChangeSet SetEntityUseLayerColor(IEnumerable<EntityId> entityIds, bool useLayerColor)
    {
        return DocumentCommands.Execute(new SetEntityUseLayerColorCommand(entityIds, useLayerColor));
    }

    public CadDocumentChangeSet SetEntityColorSource(EntityId entityId, CadColorSource colorSource)
    {
        return SetEntityColorSource([entityId], colorSource);
    }

    public CadDocumentChangeSet SetEntityColorSource(
        IEnumerable<EntityId> entityIds,
        CadColorSource colorSource)
    {
        return DocumentCommands.Execute(new SetEntityColorSourceCommand(entityIds, colorSource));
    }

    public CadDocumentChangeSet SetEntityGraphicStyle(EntityId entityId, StyleId? graphicStyleId)
    {
        return SetEntityGraphicStyle([entityId], graphicStyleId);
    }

    public CadDocumentChangeSet SetEntityGraphicStyle(IEnumerable<EntityId> entityIds, StyleId? graphicStyleId)
    {
        return DocumentCommands.Execute(new SetEntityGraphicStyleCommand(entityIds, graphicStyleId));
    }

    public CadDocumentChangeSet SetEntityFillStyle(EntityId entityId, StyleId? fillStyleId)
    {
        return SetEntityFillStyle([entityId], fillStyleId);
    }

    public CadDocumentChangeSet SetEntityFillStyle(IEnumerable<EntityId> entityIds, StyleId? fillStyleId)
    {
        return DocumentCommands.Execute(new SetEntityFillStyleCommand(entityIds, fillStyleId));
    }

    public CadDocumentChangeSet SetEntityLineWeight(EntityId entityId, CadLineWeight? lineWeight)
    {
        return SetEntityLineWeight([entityId], lineWeight);
    }

    public CadDocumentChangeSet SetEntityLineWeight(IEnumerable<EntityId> entityIds, CadLineWeight? lineWeight)
    {
        return DocumentCommands.Execute(new SetEntityLineWeightCommand(entityIds, lineWeight));
    }

    public CadDocumentChangeSet SetEntityStrokeStyle(EntityId entityId, CadStrokeStyle strokeStyle)
    {
        return SetEntityStrokeStyle([entityId], strokeStyle);
    }

    public CadDocumentChangeSet SetEntityStrokeStyle(IEnumerable<EntityId> entityIds, CadStrokeStyle strokeStyle)
    {
        return DocumentCommands.Execute(new SetEntityStrokeStyleCommand(entityIds, strokeStyle));
    }

    public CadDocumentChangeSet UpdateEntityStrokeStyles(
        IEnumerable<EntityId> entityIds,
        CadStrokeCap? startCap = null,
        CadStrokeCap? endCap = null,
        CadStrokeCap? dashCap = null,
        CadStrokeDashStyle? dashStyle = null,
        CadStrokeLineJoin? lineJoin = null)
    {
        ArgumentNullException.ThrowIfNull(entityIds);

        var commands = entityIds
            .Distinct()
            .Select(entityId =>
            {
                var current = Document.GetEntity(entityId).StrokeStyle;
                var updated = new CadStrokeStyle(
                    startCap ?? current.StartCap,
                    endCap ?? current.EndCap,
                    dashCap ?? current.DashCap,
                    dashStyle ?? current.DashStyle,
                    lineJoin ?? current.LineJoin);

                return current == updated
                    ? null
                    : new SetEntityStrokeStyleCommand([entityId], updated);
            })
            .Where(command => command is not null)
            .Cast<ICadCommand>()
            .ToArray();

        return DocumentCommands.ExecuteRange(commands, "Set Entity Stroke Style");
    }

    public CadDocumentChangeSet SetEntityZIndex(EntityId entityId, int zIndex)
    {
        return SetEntityZIndex([entityId], zIndex);
    }

    public CadDocumentChangeSet SetEntityZIndex(IEnumerable<EntityId> entityIds, int zIndex)
    {
        return DocumentCommands.Execute(new SetEntityZIndexCommand(entityIds, zIndex));
    }

    public CadDocumentChangeSet SetEntityVisibility(EntityId entityId, bool isVisible)
    {
        return SetEntityVisibility([entityId], isVisible);
    }

    public CadDocumentChangeSet SetEntityVisibility(IEnumerable<EntityId> entityIds, bool isVisible)
    {
        return DocumentCommands.Execute(new SetEntityVisibilityCommand(entityIds, isVisible));
    }

    public CadDocumentChangeSet SetEntityOpacity(EntityId entityId, double opacity)
    {
        return SetEntityOpacity([entityId], opacity);
    }

    public CadDocumentChangeSet SetEntityOpacity(IEnumerable<EntityId> entityIds, double opacity)
    {
        return DocumentCommands.Execute(new SetEntityOpacityCommand(entityIds, opacity));
    }

    public CadDocumentChangeSet ChangeEntityLayer(EntityId entityId, LayerId layerId)
    {
        return ChangeEntitiesLayer([entityId], layerId);
    }

    public CadDocumentChangeSet ChangeEntitiesLayer(IEnumerable<EntityId> entityIds, LayerId layerId)
    {
        return DocumentCommands.Execute(new ChangeLayerCommand(entityIds, layerId));
    }

    public CadDocumentChangeSet SetOriginSettings(
        CadOriginDisplayType displayType,
        CadOriginMarkerType markerType,
        CadOriginLinePattern linePattern,
        CadColor color,
        double size,
        double strokeWidth)
    {
        return DocumentCommands.Execute(new SetOriginSettingsCommand(
            new CadOriginSettingsSnapshot(
                Document.ViewSettings.Origin.Position,
                displayType,
                markerType,
                linePattern,
                color,
                size,
                strokeWidth)));
    }

    public CadDocumentChangeSet SetOriginPosition(CadPointD position)
    {
        return DocumentCommands.Execute(new SetOriginPositionCommand(position));
    }

    public CadDocumentChangeSet SetGridType(CadGridType gridType)
    {
        if (Document.ViewSettings.Grid.Type == gridType)
            return CadDocumentChangeSet.Empty;

        return DocumentCommands.Execute(new SetGridTypeCommand(gridType));
    }

    public CadDocumentChangeSet SetSnapMarkerType(CadSnapMarkerType markerType)
    {
        if (Document.ViewSettings.Grid.SnapMarkerType == markerType)
            return CadDocumentChangeSet.Empty;

        return DocumentCommands.Execute(new SetSnapMarkerTypeCommand(markerType));
    }

    public bool TrySetGridSpacingPresets(Guid majorPresetId, Guid minorPresetId)
    {
        var grid = Document.ViewSettings.Grid;
        var major = grid.SpacingPresets.FirstOrDefault(item => item.Id == majorPresetId);
        var minor = grid.SpacingPresets.FirstOrDefault(item => item.Id == minorPresetId);
        if (major is null || minor is null ||
            !TryResolveGridSubdivision(major.SpacingX, minor.SpacingX, out var subdivisionX) ||
            !TryResolveGridSubdivision(major.SpacingY, minor.SpacingY, out var subdivisionY))
        {
            return false;
        }

        if (grid.MajorSpacingPresetId == majorPresetId &&
            grid.MinorSpacingPresetId == minorPresetId)
        {
            return true;
        }

        var target = CadViewSettingsSnapshot.From(Document.ViewSettings) with
        {
            GridSpacingX = major.SpacingX,
            GridSpacingY = major.SpacingY,
            GridMinorSpacingX = minor.SpacingX,
            GridMinorSpacingY = minor.SpacingY,
            GridMajorSpacingPresetId = majorPresetId,
            GridMinorSpacingPresetId = minorPresetId,
            GridSubdivision = Math.Max(subdivisionX, subdivisionY),
            GridSnapSpacingX = 0,
            GridSnapSpacingY = 0,
            GridMinimumWorldSpacing = Math.Min(minor.SpacingX, minor.SpacingY)
        };
        DocumentCommands.Execute(new SetViewSettingsCommand(target));
        return true;
    }

    public CadDocumentChangeSet SetBackgroundColor(CadColor color)
    {
        if (Document.ViewSettings.BackgroundColor == color)
            return CadDocumentChangeSet.Empty;

        return DocumentCommands.Execute(new SetBackgroundColorCommand(color));
    }

    public CadDocumentChangeSet SetViewSettings(CadViewSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return DocumentCommands.Execute(new SetViewSettingsCommand(settings));
    }

    public CadDocumentChangeSet SetDocumentSettings(
        CadUnit unit,
        int lengthPrecision,
        int anglePrecision)
    {
        return DocumentCommands.Execute(new SetDocumentSettingsCommand(
            unit,
            lengthPrecision,
            anglePrecision));
    }

    private static bool TryResolveGridSubdivision(double major, double minor, out int subdivision)
    {
        subdivision = 0;
        if (!double.IsFinite(major) || !double.IsFinite(minor) || minor <= 0)
            return false;

        var ratio = major / minor;
        var rounded = Math.Round(ratio);
        if (ratio < CadGridSettings.MinimumSubdivision ||
            ratio > CadGridSettings.MaximumSubdivision ||
            Math.Abs(ratio - rounded) > 1e-9)
        {
            return false;
        }

        subdivision = (int)rounded;
        return true;
    }

    public void RegisterRenderer(ICadRenderer renderer, bool rebuildExistingResources = true)
    {
        _documentChanges.RegisterRenderer(renderer, rebuildExistingResources);
    }

    public bool UnregisterRenderer(ICadRenderer renderer)
    {
        return _documentChanges.UnregisterRenderer(renderer);
    }

    public void RegisterGeometryResourceManager(
        ICadGeometryResourceManager resourceManager,
        bool rebuildExistingResources = true)
    {
        _documentChanges.RegisterGeometryResourceManager(resourceManager, rebuildExistingResources);
    }

    public bool UnregisterGeometryResourceManager(ICadGeometryResourceManager resourceManager)
    {
        return _documentChanges.UnregisterGeometryResourceManager(resourceManager);
    }

    public void RebuildSpatialIndex()
    {
        SpatialIndex.Rebuild(Document);
    }

    private void ExecuteCreation(ICadCommand command) => DocumentCommands.Execute(
        new CreateEntitiesInOwnerCommand(command, ActiveOwnerBlockId));

    private static EntityId GetCreatedEntityId(EntityId? entityId, string commandName)
    {
        var createdEntityId = entityId ??
                              throw new InvalidOperationException($"{commandName} did not create an entity.");
        return createdEntityId;
    }
}
