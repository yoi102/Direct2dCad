using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Cad;

/// <summary>
/// 一张图纸的内存模型。
/// Document 是 CAD DB 的聚合根，负责统一创建和维护 Layer / Block / Entity / Style / HatchPattern 的一致性。
/// </summary>
public sealed partial class CadDocument : IEquatable<CadDocument>
{
    private readonly CadIdGenerator _ids;
    private readonly Dictionary<LayerId, CadLayer> _layers = [];
    private readonly Dictionary<BlockId, CadBlockDefinition> _blocks = [];
    private readonly Dictionary<EntityId, CadEntity> _entities = [];
    private readonly Dictionary<LayerId, HashSet<EntityId>> _entityIdsByLayer = [];
    private readonly HashSet<EntityId> _blockReferenceIds = [];
    private readonly Dictionary<BlockId, HashSet<EntityId>> _blockReferenceIdsByDefinition = [];
    private readonly Dictionary<StyleId, CadStyle> _styles = [];
    private readonly Dictionary<HatchPatternId, CadHatchPatternDefinition> _hatchPatterns = [];
    private readonly Dictionary<LineTypeId, CadLineTypeDefinition> _lineTypes = [];
    private readonly Dictionary<LayoutId, CadLayout> _layouts = [];
    public CadDocumentSettings DocumentSettings { get; }
    public CadViewSettings ViewSettings { get; } = new();

    public DocumentId Id { get; private set; }
    public void AssignIndependentIdentity() => Id = _ids.NewDocumentId();
    public string Name { get; private set; }
    public string? CompatibilityNotice { get; private set; }
    public bool IsReadOnly => CompatibilityNotice is not null;
    public void SetCompatibilityReadOnly(string notice) => CompatibilityNotice = notice;

    public IReadOnlyDictionary<LayerId, CadLayer> Layers => _layers;
    public IReadOnlyDictionary<BlockId, CadBlockDefinition> Blocks => _blocks;
    public IReadOnlyDictionary<EntityId, CadEntity> Entities => _entities;
    public IReadOnlyDictionary<StyleId, CadStyle> Styles => _styles;
    public IReadOnlyDictionary<HatchPatternId, CadHatchPatternDefinition> HatchPatterns => _hatchPatterns;
    public IReadOnlyDictionary<LineTypeId, CadLineTypeDefinition> LineTypes => _lineTypes;
    public IReadOnlyDictionary<LayoutId, CadLayout> Layouts => _layouts;

    public static CadDocument Create(string name)
    {
        var ids = new CadIdGenerator();
        return new CadDocument(ids.NewDocumentId(), name, ids);
    }

    public CadDocument(DocumentId id, string name, CadIdGenerator? idGenerator = null)
    {
        Id = id;
        Name = NormalizeName(name);
        _ids = idGenerator ?? new CadIdGenerator();
        DocumentSettings = CadDocumentSettings.Default();
        InitializeDefaults();
    }

    private void InitializeDefaults()
    {
        AddLineTypeCore(new CadLineTypeDefinition(LineTypeId.Continuous, "Continuous"));
        var defaultGraphicStyle = new CadGraphicStyle(
            StyleId.DefaultGraphic,
            "Default Graphic",
            CadColor.Green,
            CadLineWeight.Default,
            LineTypeId.Continuous);

        AddStyleCore(defaultGraphicStyle);

        var defaultLayer = new CadLayer(
            LayerId.Default,
            "DefaultLayer",
            CadColor.Green,
            CadLineWeight.Default);

        AddLayerCore(defaultLayer);

        AddBlockCore(new CadBlockDefinition(
            BlockId.ModelSpace,
            "*ModelSpace",
            CadPointD.Origin,
            CadBlockKind.SystemSpace,
            isReadOnly: true));

        AddBlockCore(new CadBlockDefinition(
            BlockId.PaperSpace,
            "*PaperSpace",
            CadPointD.Origin,
            CadBlockKind.SystemSpace,
            isReadOnly: true));

        var defaultLayout = new CadLayout(
            LayoutId.Default,
            "Layout1",
            BlockId.PaperSpace,
            paperWidth: 420,
            paperHeight: 297);
        defaultLayout.AddViewport(new CadLayoutViewport(
            _ids.NewLayoutViewportId(),
            defaultLayout.PrintableBounds,
            CadPointD.Origin,
            scale: 1));
        AddLayoutCore(defaultLayout);
    }

    private static string NormalizeName(string name)
    {
        return string.IsNullOrWhiteSpace(name) ? "Untitled" : name.Trim();
    }

    public void Rename(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Name cannot be empty.", nameof(name));

        Name = NormalizeName(name);
    }

    #region Layer

    public LayerId CreateLayer(
        string name,
        CadColor color,
        CadLineWeight lineWeight,
        StyleId? defaultGraphicStyleId = null)
    {
        ValidateGraphicStyle(defaultGraphicStyleId, allowNull: true);
        ValidateUniqueLayerName(name);

        var layer = new CadLayer(
            _ids.NewLayerId(),
            name,
            color,
            lineWeight,
            defaultGraphicStyleId);

        AddLayerCore(layer);
        return layer.Id;
    }

    public void RestoreLayer(
        LayerId layerId,
        string name,
        CadColor color,
        CadLineWeight lineWeight,
        bool isVisible,
        bool isLocked,
        bool isFrozen,
        StyleId? defaultGraphicStyleId = null)
    {
        ValidateGraphicStyle(defaultGraphicStyleId, allowNull: true);
        ValidateUniqueLayerName(name, layerId);

        var layer = new CadLayer(
            layerId,
            name,
            color,
            lineWeight,
            defaultGraphicStyleId);
        layer.SetVisible(isVisible);
        layer.SetLocked(isLocked);
        layer.SetFrozen(isFrozen);

        AddLayerCore(layer);
    }

    public void RenameLayer(LayerId layerId, string name)
    {
        var layer = GetLayer(layerId);
        ValidateUniqueLayerName(name, layerId);
        layer.Rename(name);
    }

    public void SetLayerDefaultGraphicStyle(LayerId layerId, StyleId? styleId)
    {
        ValidateGraphicStyle(styleId, allowNull: true);
        GetLayer(layerId).SetDefaultGraphicStyleInternal(styleId);
    }

    public bool RemoveLayer(LayerId layerId)
    {
        if (!_layers.ContainsKey(layerId))
            return false;

        EnsureLayerCanBeRemoved(layerId);

        if (HasEntitiesOnLayer(layerId))
            throw new InvalidOperationException(
                $"Layer cannot be removed because it is used by one or more entities: {layerId}");

        _layers.Remove(layerId);
        return true;
    }

    /// <summary>
    /// 强制删除图层，并删除该图层上的所有实体。
    /// 默认图层不能删除；Document 至少必须保留一个图层。
    /// </summary>
    public bool RemoveLayerAndDeleteEntities(LayerId layerId)
    {
        if (!_layers.ContainsKey(layerId))
            return false;

        EnsureLayerCanBeRemoved(layerId);

        if (_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
        {
            foreach (var entityId in entityIds)
            {
                if (_entities.TryGetValue(entityId, out var entity))
                    entity.Erase();
            }
        }

        _layers.Remove(layerId);
        return true;
    }

    /// <summary>
    /// 删除图层，并把该图层上的实体移动到目标图层。
    /// </summary>
    public bool RemoveLayerAndMoveEntities(LayerId layerId, LayerId targetLayerId)
    {
        if (!_layers.ContainsKey(layerId))
            return false;

        EnsureLayerCanBeRemoved(layerId);

        if (layerId.Equals(targetLayerId))
            throw new InvalidOperationException("Target layer cannot be the same as the layer being removed.");

        ValidateLayer(targetLayerId);

        if (_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
        {
            foreach (var entityId in entityIds.ToArray())
            {
                if (_entities.TryGetValue(entityId, out var entity))
                    ChangeEntityLayerCore(entity, targetLayerId);
            }
        }

        _layers.Remove(layerId);
        return true;
    }

    public bool HasEntitiesOnLayer(LayerId layerId)
    {
        if (!_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return false;

        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) && !entity.IsErased)
                return true;
        }

        return false;
    }

    public IReadOnlyList<EntityId> GetEntityIdsOnLayer(LayerId layerId)
    {
        if (!_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return [];

        var result = new List<EntityId>(entityIds.Count);
        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) && !entity.IsErased)
                result.Add(entityId);
        }

        return result;
    }

    public int GetEntityCountOnLayer(LayerId layerId)
    {
        if (!_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return 0;

        var count = 0;
        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) && !entity.IsErased)
                count++;
        }

        return count;
    }

    private void EnsureLayerCanBeRemoved(LayerId layerId)
    {
        if (_layers.Count <= 1)
            throw new InvalidOperationException("Document must contain at least one layer.");
    }

    #endregion Layer

    #region Block

    public BlockId CreateBlockDefinition(
        string name,
        CadPointD basePoint,
        CadBlockKind kind = CadBlockKind.User,
        bool isReadOnly = false)
    {
        ValidateUniqueBlockName(name);
        var block = new CadBlockDefinition(_ids.NewBlockId(), name, basePoint, kind, isReadOnly);
        AddBlockCore(block);
        return block.Id;
    }

    public void RestoreBlockDefinition(
        BlockId blockId,
        string name,
        CadPointD basePoint,
        CadBlockKind kind = CadBlockKind.User,
        bool isReadOnly = false)
    {
        ValidateUniqueBlockName(name, blockId);
        AddBlockCore(new CadBlockDefinition(blockId, name, basePoint, kind, isReadOnly));
    }

    public void RenameBlockDefinition(BlockId blockId, string name)
    {
        var block = GetBlock(blockId);
        EnsureBlockCanBeEdited(block);
        ValidateUniqueBlockName(name, blockId);
        block.Rename(name);
    }

    public void SetBlockDefinitionBasePoint(BlockId blockId, CadPointD basePoint)
    {
        var block = GetBlock(blockId);
        EnsureBlockCanBeEdited(block);
        block.SetBasePoint(basePoint);
        RefreshBlockReferenceBounds();
    }

    public bool RemoveBlockDefinition(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            return false;

        EnsureBlockCanBeRemoved(blockId);

        if (IsBlockReferenced(blockId))
            throw new InvalidOperationException(
                $"Block definition cannot be removed because it is referenced by one or more block references: {blockId}");

        // 删除块定义时，块内部拥有的实体也一起从 Document.Entities 删除。
        foreach (var entityId in block.EntityIds.ToArray())
        {
            RemoveEntity(entityId);
        }

        _blocks.Remove(blockId);
        return true;
    }

    public CadDetachedBlockDefinition DetachBlockDefinition(BlockId blockId)
    {
        var block = GetBlock(blockId);
        EnsureBlockCanBeRemoved(blockId);
        if (IsBlockReferenced(blockId))
        {
            throw new InvalidOperationException(
                $"Block definition cannot be removed because it is referenced by one or more block references: {blockId}");
        }

        var entities = block.EntityIds.Select(GetEntity).ToArray();
        foreach (var entity in entities)
        {
            _entities.Remove(entity.Id);
            UnindexEntity(entity);
        }
        _blocks.Remove(blockId);
        return new CadDetachedBlockDefinition(block, entities);
    }

    public void RestoreBlockDefinition(CadDetachedBlockDefinition snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        AddBlockCore(snapshot.Definition);
        // An erased entity is an undo tombstone waiting for redo. The block it references may
        // itself be detached until a later redo restores it (a block created while editing
        // another block), so only live entities must have their references in place.
        foreach (var entity in snapshot.Entities)
            AddEntityCore(entity, validateReferences: !entity.IsErased);
        RefreshBlockReferenceBounds();
    }

    public bool IsBlockReferenced(BlockId blockId)
    {
        if (!_blockReferenceIdsByDefinition.TryGetValue(blockId, out var entityIds))
            return false;

        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) &&
                entity is CadBlockReference { IsErased: false })
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<EntityId> GetBlockReferenceIds(BlockId definitionBlockId)
    {
        if (!_blockReferenceIdsByDefinition.TryGetValue(definitionBlockId, out var entityIds))
            return [];

        var result = new List<EntityId>(entityIds.Count);
        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) &&
                entity is CadBlockReference { IsErased: false })
            {
                result.Add(entityId);
            }
        }

        return result;
    }

    public int GetBlockReferenceCount(BlockId definitionBlockId)
    {
        if (!_blockReferenceIdsByDefinition.TryGetValue(definitionBlockId, out var entityIds))
            return 0;

        var count = 0;
        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) &&
                entity is CadBlockReference { IsErased: false })
            {
                count++;
            }
        }

        return count;
    }

    private void EnsureBlockCanBeRemoved(BlockId blockId)
    {
        var block = GetBlock(blockId);
        if (block.IsSystem || _layouts.Values.Any(layout => layout.PaperSpaceBlockId.Equals(blockId)))
            throw new InvalidOperationException("System space blocks cannot be removed.");
        if (block.IsReadOnly)
            throw new InvalidOperationException($"Read-only block cannot be removed: {block.Name}");
    }

    public void MoveEntityToBlock(EntityId entityId, BlockId targetBlockId) =>
        MoveEntityToBlock(entityId, targetBlockId, insertIndex: null);

    /// <summary>
    /// Moves an entity into another block at a given position in its draw order.
    /// Undo uses this to put entities back where they were instead of on top.
    /// </summary>
    public void MoveEntityToBlock(EntityId entityId, BlockId targetBlockId, int? insertIndex)
    {
        ValidateBlock(targetBlockId);

        var entity = GetEntity(entityId);

        if (entity.OwnerBlockId.Equals(targetBlockId))
            return;

        if (!_blocks.TryGetValue(entity.OwnerBlockId, out var oldBlock))
            throw new InvalidOperationException($"Owner block does not exist: {entity.OwnerBlockId}");

        if (!_blocks.TryGetValue(targetBlockId, out var newBlock))
            throw new InvalidOperationException($"Target block does not exist: {targetBlockId}");

        // 防止 BlockReference 引用自己的 owner block。
        if (entity is CadBlockReference blockReference)
            EnsureBlockReferenceDoesNotCreateCycle(targetBlockId, blockReference.DefinitionBlockId);

        oldBlock.RemoveEntity(entityId);
        if (insertIndex is { } index)
            newBlock.InsertEntity(index, entityId);
        else
            newBlock.AddEntity(entityId);
        entity.ChangeOwnerInternal(targetBlockId);
    }

    #endregion Block

    #region Layout

    public LayoutId CreateLayout(
        string name,
        double paperWidth = 420,
        double paperHeight = 297,
        bool createDefaultViewport = true)
    {
        ValidateUniqueLayoutName(name);
        CadLayout.ValidatePaper(paperWidth, paperHeight, 10, 10, 10, 10);
        var layoutId = _ids.NewLayoutId();
        var paperSpaceBlockId = CreateBlockDefinition(
            $"*PaperSpace_{layoutId.Value}",
            CadPointD.Origin,
            CadBlockKind.SystemSpace,
            isReadOnly: true);
        var layout = new CadLayout(layoutId, name, paperSpaceBlockId, paperWidth, paperHeight);
        if (createDefaultViewport)
        {
            layout.AddViewport(new CadLayoutViewport(
                _ids.NewLayoutViewportId(),
                layout.PrintableBounds,
                CadPointD.Origin,
                scale: 1));
        }

        AddLayoutCore(layout);
        return layout.Id;
    }

    public void RenameLayout(LayoutId layoutId, string name)
    {
        ValidateUniqueLayoutName(name, layoutId);
        GetLayout(layoutId).Rename(name);
    }

    public CadLayout DetachLayout(LayoutId layoutId)
    {
        if (_layouts.Count <= 1)
            throw new InvalidOperationException("Document must contain at least one paper layout.");
        if (!_layouts.Remove(layoutId, out var layout))
            throw new KeyNotFoundException($"Layout not found: {layoutId}");
        return layout;
    }

    public void RestoreLayout(CadLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ValidateUniqueLayoutName(layout.Name);
        if (!_blocks.ContainsKey(layout.PaperSpaceBlockId))
            AddBlockCore(new CadBlockDefinition(
                layout.PaperSpaceBlockId,
                $"*PaperSpace_{layout.Id.Value}",
                CadPointD.Origin,
                CadBlockKind.SystemSpace,
                isReadOnly: true));
        AddLayoutCore(layout);
    }

    public void SetLayoutPaper(
        LayoutId layoutId,
        double width,
        double height,
        double marginLeft,
        double marginTop,
        double marginRight,
        double marginBottom)
    {
        GetLayout(layoutId).SetPaper(
            width,
            height,
            marginLeft,
            marginTop,
            marginRight,
            marginBottom);
    }

    public LayoutViewportId AddLayoutViewport(
        LayoutId layoutId,
        CadRectD bounds,
        CadPointD modelCenter,
        double scale,
        double rotationRadians = 0)
    {
        var viewport = new CadLayoutViewport(
            _ids.NewLayoutViewportId(),
            bounds,
            modelCenter,
            scale,
            rotationRadians);
        GetLayout(layoutId).AddViewport(viewport);
        return viewport.Id;
    }

    public void RemoveLayoutViewport(LayoutId layoutId, LayoutViewportId viewportId)
    {
        if (!GetLayout(layoutId).RemoveViewport(viewportId))
            throw new KeyNotFoundException($"Layout viewport not found: {viewportId}");
    }

    public void RestoreLayoutViewport(LayoutId layoutId, CadLayoutViewport viewport) =>
        RestoreLayoutViewport(layoutId, viewport, index: null);

    /// <summary>
    /// Puts a removed viewport back. With an index it returns to its old place in the
    /// viewport list, which is also its draw order on the sheet.
    /// </summary>
    public void RestoreLayoutViewport(LayoutId layoutId, CadLayoutViewport viewport, int? index)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        GetLayout(layoutId).AddViewport(viewport, index);
        _ids.RegisterExisting(viewport.Id);
    }

    /// <summary>
    /// Removes the paper-space block of a layout that has already been detached, keeping
    /// the block's entities with the returned snapshot. Undo of Create Layout uses it so the
    /// block does not stay behind, and redo brings back the same block and entity ids.
    /// </summary>
    public CadDetachedBlockDefinition DetachUnusedPaperSpaceBlock(BlockId blockId)
    {
        var block = GetBlock(blockId);
        if (blockId.Equals(BlockId.ModelSpace) || blockId.Equals(BlockId.PaperSpace) || !block.IsSystem)
            throw new InvalidOperationException($"Block is not a layout paper-space block: {block.Name}");
        if (_layouts.Values.Any(layout => layout.PaperSpaceBlockId.Equals(blockId)))
            throw new InvalidOperationException($"Paper-space block is still used by a layout: {block.Name}");

        var entities = block.EntityIds.Select(GetEntity).ToArray();
        foreach (var entity in entities)
        {
            _entities.Remove(entity.Id);
            UnindexEntity(entity);
        }
        _blocks.Remove(blockId);
        return new CadDetachedBlockDefinition(block, entities);
    }

    public CadLayout GetLayout(LayoutId layoutId) =>
        _layouts.TryGetValue(layoutId, out var layout)
            ? layout
            : throw new KeyNotFoundException($"Layout not found: {layoutId}");

    public bool TryGetLayout(LayoutId layoutId, out CadLayout? layout) =>
        _layouts.TryGetValue(layoutId, out layout);

    internal void AddLayoutCore(CadLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (_layouts.ContainsKey(layout.Id))
            throw new InvalidOperationException($"Layout already exists: {layout.Id}");
        if (!_blocks.ContainsKey(layout.PaperSpaceBlockId))
            throw new InvalidOperationException($"Layout paper-space block does not exist: {layout.PaperSpaceBlockId}");
        ValidateUniqueLayoutName(layout.Name);
        _layouts.Add(layout.Id, layout);
        _ids.RegisterExisting(layout.Id);
        foreach (var viewport in layout.Viewports)
            _ids.RegisterExisting(viewport.Id);
    }

    internal void ResetLayoutsForStorage()
    {
        _layouts.Clear();
    }

    internal void RestoreBlockEntityOrderForStorage(BlockId blockId, IEnumerable<EntityId> savedOrder)
    {
        if (_blocks.TryGetValue(blockId, out var block))
            block.RestoreEntityOrder(savedOrder);
    }

    internal void EnsurePaperSpaceBlockForStorage(BlockId blockId, string name)
    {
        if (!_blocks.ContainsKey(blockId))
            AddBlockCore(new CadBlockDefinition(
                blockId,
                name,
                CadPointD.Origin,
                CadBlockKind.SystemSpace,
                isReadOnly: true));
    }

    private void ValidateUniqueLayoutName(string name, LayoutId? excludedLayoutId = null)
    {
        var normalized = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Layout name cannot be empty.", nameof(name))
            : name.Trim();
        if (_layouts.Values.Any(layout =>
                (excludedLayoutId is null || !layout.Id.Equals(excludedLayoutId.Value)) &&
                string.Equals(layout.Name, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Layout name already exists: {normalized}");
        }
    }

    #endregion Layout

    #region Styles

    public StyleId CreateGraphicStyle(
        string name,
        CadColor strokeColor,
        CadLineWeight lineWeight,
        LineTypeId lineTypeId)
    {
        ValidateLineType(lineTypeId);
        var style = new CadGraphicStyle(
            _ids.NewStyleId(),
            name,
            strokeColor,
            lineWeight,
            lineTypeId);

        AddStyleCore(style);
        return style.Id;
    }

    public StyleId CreateTextStyle(
        string name,
        string fontFamily,
        double textHeight,
        double widthFactor = 1.0,
        double obliqueAngle = 0.0,
        bool isBold = false,
        bool isItalic = false)
    {
        var style = new CadTextStyle(
            _ids.NewStyleId(),
            name,
            fontFamily,
            textHeight,
            widthFactor,
            obliqueAngle,
            isBold,
            isItalic);

        AddStyleCore(style);
        return style.Id;
    }

    public HatchPatternId CreateHatchPattern(
        string name,
        IEnumerable<CadHatchLineDefinition> lines,
        string description = "")
    {
        var pattern = new CadHatchPatternDefinition(
            _ids.NewHatchPatternId(),
            name,
            lines,
            description);

        AddHatchPatternCore(pattern);
        return pattern.Id;
    }

    public LineTypeId CreateLineType(
        string name,
        IEnumerable<double>? dashPattern = null,
        string description = "")
    {
        ValidateUniqueLineTypeName(name);
        var lineType = new CadLineTypeDefinition(
            _ids.NewLineTypeId(), name, dashPattern, description);
        AddLineTypeCore(lineType);
        return lineType.Id;
    }

    public void RenameLineType(LineTypeId lineTypeId, string name)
    {
        var lineType = GetLineType(lineTypeId);
        ValidateUniqueLineTypeName(name, lineTypeId);
        lineType.Rename(name);
    }

    public int GetLineTypeReferenceCount(LineTypeId lineTypeId) =>
        _styles.Values.OfType<CadGraphicStyle>().Count(style => style.LineTypeId == lineTypeId);

    public bool RemoveLineType(LineTypeId lineTypeId)
    {
        if (lineTypeId == LineTypeId.Continuous)
            throw new InvalidOperationException("The Continuous line type cannot be deleted.");
        if (GetLineTypeReferenceCount(lineTypeId) > 0)
            throw new InvalidOperationException($"Line type is still referenced: {lineTypeId}");
        return _lineTypes.Remove(lineTypeId);
    }

    public StyleId CreateHatchFillStyle(
        string name,
        HatchPatternId patternId,
        CadColor foregroundColor,
        double hatchScale = 1.0,
        double hatchAngle = 0.0,
        CadPointD? hatchOrigin = null,
        bool isAnnotative = false)
    {
        ValidateHatchPattern(patternId);

        var style = new CadHatchFillStyle(
            _ids.NewStyleId(),
            name,
            patternId,
            foregroundColor,
            hatchScale,
            hatchAngle,
            hatchOrigin,
            isAnnotative);

        AddStyleCore(style);
        return style.Id;
    }

    public StyleId CreateGradientFillStyle(
        string name,
        CadGradientKind gradientKind,
        IEnumerable<CadGradientStop> stops,
        double gradientAngle = 0.0,
        double gradientScale = 1.0,
        CadPointD? gradientOrigin = null,
        bool isCentered = true)
    {
        var style = new CadGradientFillStyle(
            _ids.NewStyleId(),
            name,
            gradientKind,
            stops,
            gradientAngle,
            gradientScale,
            gradientOrigin,
            isCentered);

        AddStyleCore(style);
        return style.Id;
    }

    public StyleId CreateSolidFillStyle(string name, CadColor color)
    {
        var style = CadGradientFillStyle.CreateSolid(_ids.NewStyleId(), name, color);
        AddStyleCore(style);
        return style.Id;
    }

    public void SetHatchStylePattern(StyleId styleId, HatchPatternId patternId)
    {
        ValidateHatchPattern(patternId);
        GetStyle<CadHatchFillStyle>(styleId).SetPatternInternal(patternId);
    }

    public void RenameStyle(StyleId styleId, string name)
    {
        var style = GetStyle<CadStyle>(styleId);
        ValidateUniqueStyleName(name, styleId);
        style.Rename(name);
    }

    public int GetStyleReferenceCount(StyleId styleId)
    {
        var count = _layers.Values.Count(layer => layer.DefaultGraphicStyleId == styleId);
        count += _entities.Values.Count(entity => ReferencesStyle(entity, styleId));
        return count;
    }

    /// <summary>
    /// Counts layers and entities that are not erased and use the style. Erased entities only
    /// wait for a redo, which brings the style back first, so undo may remove a style they use.
    /// </summary>
    public int GetLiveStyleReferenceCount(StyleId styleId)
    {
        var count = _layers.Values.Count(layer => layer.DefaultGraphicStyleId == styleId);
        count += _entities.Values.Count(entity => !entity.IsErased && ReferencesStyle(entity, styleId));
        return count;
    }

    public int GetHatchPatternReferenceCount(HatchPatternId patternId) =>
        _styles.Values.OfType<CadHatchFillStyle>().Count(style => style.PatternId == patternId);

    #endregion Styles

    #region Entities

    //暂时默认只允许放在BlockId.ModelSpace内
    public CadLine AddLine(
        CadPointD start,
        CadPointD end,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        string name = "")
    {
        var entity = new CadLine(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            start,
            end,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        AddEntityCore(entity);
        return entity;
    }

    public CadCircle AddCircle(
        CadPointD center,
        double radius,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "")
    {
        var entity = new CadCircle(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
             BlockId.ModelSpace,
            center,
            radius,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        entity.SetFillStyleInternal(fillStyleId);
        AddEntityCore(entity);
        return entity;
    }

    public CadEllipse AddEllipse(
        CadPointD center,
        double radiusX,
        double radiusY,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "")
    {
        var entity = new CadEllipse(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            center,
            radiusX,
            radiusY,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        entity.SetFillStyleInternal(fillStyleId);
        AddEntityCore(entity);
        return entity;
    }

    public CadEllipseArc AddEllipseArc(
        CadPointD center,
        double radiusX,
        double radiusY,
        double startAngleRadians,
        double sweepAngleRadians,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        string name = "")
    {
        var entity = new CadEllipseArc(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            center,
            radiusX,
            radiusY,
            startAngleRadians,
            sweepAngleRadians,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        AddEntityCore(entity);
        return entity;
    }

    public CadArc AddArc(
        CadPointD center,
        double radius,
        double startAngleRadians,
        double sweepAngleRadians,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        string name = "")
    {
        var entity = new CadArc(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
             BlockId.ModelSpace,
            center,
            radius,
            startAngleRadians,
            sweepAngleRadians,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        AddEntityCore(entity);
        return entity;
    }

    public CadArc AddArcDegrees(
        CadPointD center,
        double radius,
        double startAngleDegrees,
        double sweepAngleDegrees,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        string name = "")
    {
        return AddArc(
            center,
            radius,
            CadArc.DegreesToRadians(startAngleDegrees),
            CadArc.DegreesToRadians(sweepAngleDegrees),
            layerId,
            graphicStyleId,
            name);
    }

    public CadPolyline AddPolyline(
        IEnumerable<CadPointD> points,
        bool isClosed = false,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "")
    {
        var entity = new CadPolyline(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
             BlockId.ModelSpace,
            points,
            isClosed,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        entity.SetFillStyleInternal(fillStyleId);
        AddEntityCore(entity);
        return entity;
    }

    public CadSpline AddSpline(
        IEnumerable<CadPointD> fitPoints,
        bool closed = false,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "")
    {
        var entity = new CadSpline(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
             BlockId.ModelSpace,
            fitPoints,
            closed,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        entity.SetFillStyleInternal(fillStyleId);
        AddEntityCore(entity);
        return entity;
    }

    public CadSpline AddSpline(CadSplineGeometry geometry, LayerId? layerId = null,
        StyleId? graphicStyleId = null, StyleId? fillStyleId = null, string name = "")
    {
        var entity = new CadSpline(_ids.NewEntityId(), layerId ?? LayerId.Default, BlockId.ModelSpace, geometry, name);
        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        entity.SetFillStyleInternal(fillStyleId);
        AddEntityCore(entity);
        return entity;
    }

    public CadCompositePath AddCompositePath(
        CadPointD startPoint,
        IEnumerable<CadCompositePathSegment> segments,
        bool closed = false,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "")
    {
        var entity = new CadCompositePath(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            startPoint,
            segments,
            closed,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        entity.SetFillStyleInternal(fillStyleId);
        AddEntityCore(entity);
        return entity;
    }

    public CadText AddText(
        string text,
        CadPointD position,
        double height,
        double rotationRadians = 0,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? textStyleId = null,
        string name = "",
        bool isInverted = false,
        double invertedMarginFactor = CadText.DefaultInvertedMarginFactor)
    {
        ValidateGraphicStyle(graphicStyleId, allowNull: true);
        ValidateTextStyle(textStyleId, allowNull: true);

        var entity = new CadText(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            text,
            position,
            height,
            rotationRadians,
            textStyleId,
            name,
            isInverted,
            invertedMarginFactor);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        AddEntityCore(entity);
        return entity;
    }

    public CadShapeText AddShapeText(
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
        ValidateGraphicStyle(graphicStyleId, allowNull: true);

        var entity = new CadShapeText(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            text,
            position,
            height,
            rotationRadians,
            widthFactor,
            characterSpacingFactor,
            obliqueAngleRadians,
            name,
            isInverted,
            invertedMarginFactor,
            shapeFontId);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        AddEntityCore(entity);
        return entity;
    }

    public CadRectangle AddRectangle(
        CadRectD bounds,
        double cornerRadiusX = 0,
        double cornerRadiusY = 0,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        StyleId? fillStyleId = null,
        string name = "")
    {
        var entity = new CadRectangle(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            bounds,
            cornerRadiusX,
            cornerRadiusY,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        entity.SetFillStyleInternal(fillStyleId);
        AddEntityCore(entity);
        return entity;
    }

    public CadImage AddImage(
        CadRectD bounds,
        int pixelWidth,
        int pixelHeight,
        int stride,
        byte[] pixels,
        LayerId? layerId = null,
        string contentType = "image/bgra32",
        string sourceName = "",
        string name = "",
        double opacity = 1.0,
        double rotationRadians = 0.0)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        var entity = new CadImage(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            bounds,
            pixelWidth,
            pixelHeight,
            stride,
            pixels,
            contentType,
            sourceName,
            name,
            opacity,
            rotationRadians);

        AddEntityCore(entity);
        return entity;
    }

    public CadOleObject AddOleObject(
        CadRectD bounds,
        byte[] oleBytes,
        LayerId? layerId = null,
        string contentType = "application/x-ole-storage",
        string sourceName = "",
        string name = "",
        double opacity = 1.0)
    {
        ArgumentNullException.ThrowIfNull(oleBytes);
        var entity = new CadOleObject(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            BlockId.ModelSpace,
            bounds,
            oleBytes,
            contentType,
            sourceName,
            name,
            opacity);

        AddEntityCore(entity);
        return entity;
    }

    public CadBlockReference AddBlockReference(
        BlockId definitionBlockId,
        CadPointD position,
        LayerId? layerId = null,
        StyleId? graphicStyleId = null,
        double rotationRadians = 0,
        double scaleX = 1.0,
        double scaleY = 1.0,
        string name = "",
        BlockId? ownerBlockId = null)
    {
        ValidateBlock(definitionBlockId);

        var owner = ownerBlockId ?? BlockId.ModelSpace;
        ValidateBlock(owner);
        EnsureDefinitionCanBeReferenced(definitionBlockId);
        EnsureBlockReferenceDoesNotCreateCycle(owner, definitionBlockId);

        var entity = new CadBlockReference(
            _ids.NewEntityId(),
            layerId ?? LayerId.Default,
            owner,
            definitionBlockId,
            position,
            rotationRadians,
            scaleX,
            scaleY,
            name);

        entity.SetGraphicStyleInternal(graphicStyleId);
        entity.SetUseLayerColor(graphicStyleId is null);
        entity.SetUseLayerLineWeight(graphicStyleId is null);
        AddEntityCore(entity);
        RefreshBlockReferenceBounds();
        return entity;
    }

    
    public bool RemoveEntity(EntityId entityId)
    {
        if (!_entities.TryGetValue(entityId, out var entity))
            return false;

        _entities.Remove(entityId);
        UnindexEntity(entity);

        if (_blocks.TryGetValue(entity.OwnerBlockId, out var ownerBlock))
            ownerBlock.RemoveEntity(entityId);

        return true;
    }

    public void ChangeEntityLayer(EntityId entityId, LayerId layerId)
    {
        ValidateLayer(layerId);
        ChangeEntityLayerCore(GetEntity(entityId), layerId);
    }

    public void SetTextEntityStyle(EntityId entityId, StyleId? textStyleId)
    {
        ValidateTextStyle(textStyleId, allowNull: true);

        if (GetEntity(entityId) is not CadText text)
            throw new InvalidOperationException($"Entity is not text: {entityId}");

        text.SetTextStyleInternal(textStyleId);
    }

    public void ChangeBlockReferenceDefinition(EntityId entityId, BlockId definitionBlockId)
    {
        ValidateBlock(definitionBlockId);

        if (GetEntity(entityId) is not CadBlockReference reference)
            throw new InvalidOperationException($"Entity is not block reference: {entityId}");

        EnsureDefinitionCanBeReferenced(definitionBlockId);
        EnsureBlockReferenceDoesNotCreateCycle(reference.OwnerBlockId, definitionBlockId);

        if (reference.DefinitionBlockId.Equals(definitionBlockId))
            return;

        RemoveBlockReferenceDefinitionIndex(reference.Id, reference.DefinitionBlockId);
        reference.SetDefinitionBlockInternal(definitionBlockId);
        GetOrCreateBlockReferenceDefinitionIndex(definitionBlockId).Add(reference.Id);
        RefreshBlockReferenceBounds();
    }

    #endregion Entities

    #region Query

    public bool TryGetEntity(EntityId entityId, out CadEntity? entity) => _entities.TryGetValue(entityId, out entity);

    public bool TryGetLayer(LayerId layerId, out CadLayer? layer) => _layers.TryGetValue(layerId, out layer);

    public bool TryGetBlock(BlockId blockId, out CadBlockDefinition? block) => _blocks.TryGetValue(blockId, out block);

    public bool TryGetStyle(StyleId styleId, out CadStyle? style) => _styles.TryGetValue(styleId, out style);

    public bool TryGetHatchPattern(HatchPatternId patternId, out CadHatchPatternDefinition? pattern) => _hatchPatterns.TryGetValue(patternId, out pattern);

    public CadEntity GetEntity(EntityId entityId)
    {
        if (!_entities.TryGetValue(entityId, out var entity))
            throw new KeyNotFoundException($"Entity does not exist: {entityId}");

        return entity;
    }

    public CadLayer GetLayer(LayerId layerId)
    {
        if (!_layers.TryGetValue(layerId, out var layer))
            throw new KeyNotFoundException($"Layer does not exist: {layerId}");

        return layer;
    }

    public CadBlockDefinition GetBlock(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            throw new KeyNotFoundException($"Block does not exist: {blockId}");

        return block;
    }

    public TStyle GetStyle<TStyle>(StyleId styleId) where TStyle : CadStyle
    {
        if (!_styles.TryGetValue(styleId, out var style))
            throw new KeyNotFoundException($"Style does not exist: {styleId}");

        if (style is not TStyle typedStyle)
            throw new InvalidOperationException($"Style {styleId} is {style.GetType().Name}, but requested {typeof(TStyle).Name}.");

        return typedStyle;
    }

    public CadHatchPatternDefinition GetHatchPattern(HatchPatternId patternId)
    {
        if (!_hatchPatterns.TryGetValue(patternId, out var pattern))
            throw new KeyNotFoundException($"Hatch pattern does not exist: {patternId}");

        return pattern;
    }

    public IEnumerable<CadEntity> GetEntitiesInBlock(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            yield break;

        foreach (var entityId in block.EntityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity))
                yield return entity;
        }
    }

    public IEnumerable<CadEntity> GetEntitiesInBlockReverse(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            yield break;

        for (var index = block.EntityIds.Count - 1; index >= 0; index--)
        {
            if (_entities.TryGetValue(block.EntityIds[index], out var entity))
                yield return entity;
        }
    }

    /// <summary>
    /// Enumerates entities from visually topmost to bottommost within a block.
    /// This is the reverse of the renderer's Layer priority, ZIndex, and insertion
    /// order and is used by nested-block hit testing.
    /// </summary>
    public IEnumerable<CadEntity> GetEntitiesInBlockDrawOrderReverse(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            return [];

        var entities = new List<(CadEntity Entity, int InsertionIndex)>(block.EntityIds.Count);
        for (var insertionIndex = 0; insertionIndex < block.EntityIds.Count; insertionIndex++)
        {
            var entityId = block.EntityIds[insertionIndex];
            if (_entities.TryGetValue(entityId, out var entity))
                entities.Add((entity, insertionIndex));
        }

        return entities
            .OrderByDescending(item => DocumentSettings.LayerDrawingPriority.GetPriority(item.Entity.LayerId))
            .ThenByDescending(item => item.Entity.ZIndex)
            .ThenByDescending(item => item.InsertionIndex)
            .ThenByDescending(item => item.Entity.Id.Value)
            .Select(static item => item.Entity)
            .ToArray();
    }

    /// <summary>
    /// Returns the stable insertion position of an entity within its owning block.
    /// This is the final draw-order tie breaker when Layer priority and ZIndex match.
    /// </summary>
    public int GetEntityInsertionIndex(EntityId entityId)
    {
        var entity = GetEntity(entityId);
        if (!_blocks.TryGetValue(entity.OwnerBlockId, out var block))
            return int.MaxValue;

        for (var index = 0; index < block.EntityIds.Count; index++)
        {
            if (block.EntityIds[index].Equals(entityId))
                return index;
        }

        return int.MaxValue;
    }

    public CadRectD GetBlockBounds(BlockId blockId)
    {
        ValidateBlock(blockId);
        return ResolveBlockBounds(blockId, [], []);
    }

    public IReadOnlyList<EntityId> RefreshBlockReferenceBounds(CancellationToken cancellationToken=default)
    {
        if (_blockReferenceIds.Count == 0)
            return [];

        var changed = new List<EntityId>();
        var blockBounds = new Dictionary<BlockId, CadRectD>();
        foreach (var entityId in _blockReferenceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_entities.TryGetValue(entityId, out var entity) ||
                entity is not CadBlockReference reference)
            {
                continue;
            }

            if (reference.IsErased)
                continue;

            var bounds = ResolveBlockReferenceBounds(reference, [], blockBounds,cancellationToken);
            if (reference.SetResolvedBounds(bounds))
                changed.Add(reference.Id);
        }

        return changed;
    }

    public IReadOnlyList<EntityId> RefreshAffectedBlockReferenceBounds(
        IEnumerable<EntityId> changedEntityIds)
    {
        ArgumentNullException.ThrowIfNull(changedEntityIds);
        if (_blockReferenceIds.Count == 0)
            return [];

        var affectedReferenceIds = new List<EntityId>();
        var affectedReferenceSet = new HashSet<EntityId>();
        var pendingBlockIds = new Queue<BlockId>();
        var queuedBlockIds = new HashSet<BlockId>();
        var blockBounds = new Dictionary<BlockId, CadRectD>();

        void EnqueueBlock(BlockId blockId)
        {
            if (queuedBlockIds.Add(blockId))
                pendingBlockIds.Enqueue(blockId);
        }

        foreach (var entityId in changedEntityIds)
        {
            if (!_entities.TryGetValue(entityId, out var entity))
                return RefreshBlockReferenceBounds();

            if (entity is CadBlockReference reference && !reference.IsErased)
            {
                var bounds = ResolveBlockReferenceBounds(reference, [], blockBounds);
                if (reference.SetResolvedBounds(bounds) && affectedReferenceSet.Add(reference.Id))
                    affectedReferenceIds.Add(reference.Id);
            }

            EnqueueBlock(entity.OwnerBlockId);
        }

        while (pendingBlockIds.TryDequeue(out var changedBlockId))
        {
            if (!_blockReferenceIdsByDefinition.TryGetValue(
                    changedBlockId,
                    out var referenceIds))
            {
                continue;
            }

            foreach (var referenceId in referenceIds)
            {
                if (!_entities.TryGetValue(referenceId, out var entity) ||
                    entity is not CadBlockReference { IsErased: false } reference)
                {
                    continue;
                }

                var bounds = ResolveBlockReferenceBounds(reference, [], blockBounds);
                reference.SetResolvedBounds(bounds);
                if (affectedReferenceSet.Add(reference.Id))
                    affectedReferenceIds.Add(reference.Id);

                EnqueueBlock(reference.OwnerBlockId);
            }
        }

        return affectedReferenceIds;
    }

    #endregion Query

    #region Internal Add For Storage

    internal void AddLayerCore(CadLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);

        if (_layers.ContainsKey(layer.Id))
            throw new InvalidOperationException($"Layer already exists: {layer.Id}");

        ValidateUniqueLayerName(layer.Name, layer.Id);
        ValidateGraphicStyle(layer.DefaultGraphicStyleId, allowNull: true);
        _layers.Add(layer.Id, layer);
        _ids.RegisterExisting(layer.Id);
    }

    // Loading starts from a new document, which always has the default layer. A drawing may
    // have deleted it; drop it before the saved layers are added (one may reuse its name).
    internal void RemoveDefaultLayerForStorage()
    {
        if (_entityIdsByLayer.TryGetValue(LayerId.Default, out var entityIds) && entityIds.Count > 0)
            throw new InvalidOperationException("The default layer can only be dropped before entities are loaded.");
        _layers.Remove(LayerId.Default);
    }

    internal void EnsureCapacityForImport(
        int layerCount,
        int blockCount,
        int entityCount,
        int styleCount,
        int hatchPatternCount,
        int layoutCount,
        int blockReferenceCount)
    {
        _layers.EnsureCapacity(Math.Max(_layers.Count, layerCount));
        _blocks.EnsureCapacity(Math.Max(_blocks.Count, blockCount));
        _entities.EnsureCapacity(Math.Max(_entities.Count, entityCount));
        _entityIdsByLayer.EnsureCapacity(Math.Max(_entityIdsByLayer.Count, layerCount));
        _blockReferenceIds.EnsureCapacity(Math.Max(_blockReferenceIds.Count, blockReferenceCount));
        _blockReferenceIdsByDefinition.EnsureCapacity(
            Math.Max(_blockReferenceIdsByDefinition.Count, blockCount));
        _styles.EnsureCapacity(Math.Max(_styles.Count, styleCount));
        _hatchPatterns.EnsureCapacity(Math.Max(_hatchPatterns.Count, hatchPatternCount));
        _layouts.EnsureCapacity(Math.Max(_layouts.Count, layoutCount));
    }

    internal void AddBlockCore(CadBlockDefinition block)
    {
        ArgumentNullException.ThrowIfNull(block);

        if (_blocks.ContainsKey(block.Id))
            throw new InvalidOperationException($"Block already exists: {block.Id}");

        ValidateUniqueBlockName(block.Name, block.Id);
        _blocks.Add(block.Id, block);
        _ids.RegisterExisting(block.Id);
    }

    internal void AddStyleCore(CadStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);

        if (_styles.ContainsKey(style.Id))
            throw new InvalidOperationException($"Style already exists: {style.Id}");

        ValidateStyleReferences(style);
        _styles.Add(style.Id, style);
        _ids.RegisterExisting(style.Id);
    }

    internal bool RemoveStyleCore(StyleId styleId) => _styles.Remove(styleId);

    internal void AddHatchPatternCore(CadHatchPatternDefinition pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (_hatchPatterns.ContainsKey(pattern.Id))
            throw new InvalidOperationException($"Hatch pattern already exists: {pattern.Id}");

        _hatchPatterns.Add(pattern.Id, pattern);
        _ids.RegisterExisting(pattern.Id);
    }

    internal bool RemoveHatchPatternCore(HatchPatternId patternId) => _hatchPatterns.Remove(patternId);

    internal void AddLineTypeCore(CadLineTypeDefinition lineType)
    {
        ArgumentNullException.ThrowIfNull(lineType);
        if (_lineTypes.ContainsKey(lineType.Id))
            throw new InvalidOperationException($"Line type already exists: {lineType.Id}");
        ValidateUniqueLineTypeName(lineType.Name, lineType.Id);
        _lineTypes.Add(lineType.Id, lineType);
        _ids.RegisterExisting(lineType.Id);
    }

    internal void AddEntityCore(CadEntity entity) => AddEntityCore(entity, validateReferences: true);

    private void AddEntityCore(CadEntity entity, bool validateReferences)
    {
        ArgumentNullException.ThrowIfNull(entity);

        if (_entities.ContainsKey(entity.Id))
            throw new InvalidOperationException($"Entity already exists: {entity.Id}");

        if (validateReferences)
            ValidateEntityReferences(entity);

        if (!_blocks.TryGetValue(entity.OwnerBlockId, out var ownerBlock))
            throw new InvalidOperationException($"Owner block does not exist: {entity.OwnerBlockId}");

        _entities.Add(entity.Id, entity);
        IndexEntity(entity);
        ownerBlock.AddEntity(entity.Id);
        _ids.RegisterExisting(entity.Id);
    }

    private void IndexEntity(CadEntity entity)
    {
        GetOrCreateLayerEntityIndex(entity.LayerId).Add(entity.Id);
        if (entity is not CadBlockReference reference)
            return;

        _blockReferenceIds.Add(reference.Id);
        GetOrCreateBlockReferenceDefinitionIndex(reference.DefinitionBlockId).Add(reference.Id);
    }

    private void UnindexEntity(CadEntity entity)
    {
        RemoveLayerEntityIndex(entity.Id, entity.LayerId);
        if (entity is not CadBlockReference reference)
            return;

        _blockReferenceIds.Remove(reference.Id);
        RemoveBlockReferenceDefinitionIndex(reference.Id, reference.DefinitionBlockId);
    }

    private void ChangeEntityLayerCore(CadEntity entity, LayerId layerId)
    {
        if (entity.LayerId.Equals(layerId))
            return;

        RemoveLayerEntityIndex(entity.Id, entity.LayerId);
        entity.ChangeLayerInternal(layerId);
        GetOrCreateLayerEntityIndex(layerId).Add(entity.Id);
    }

    private HashSet<EntityId> GetOrCreateLayerEntityIndex(LayerId layerId)
    {
        if (_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return entityIds;

        entityIds = [];
        _entityIdsByLayer.Add(layerId, entityIds);
        return entityIds;
    }

    private void RemoveLayerEntityIndex(EntityId entityId, LayerId layerId)
    {
        if (!_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return;

        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
            _entityIdsByLayer.Remove(layerId);
    }

    private HashSet<EntityId> GetOrCreateBlockReferenceDefinitionIndex(BlockId definitionBlockId)
    {
        if (_blockReferenceIdsByDefinition.TryGetValue(definitionBlockId, out var entityIds))
            return entityIds;

        entityIds = [];
        _blockReferenceIdsByDefinition.Add(definitionBlockId, entityIds);
        return entityIds;
    }

    private void RemoveBlockReferenceDefinitionIndex(EntityId entityId, BlockId definitionBlockId)
    {
        if (!_blockReferenceIdsByDefinition.TryGetValue(definitionBlockId, out var entityIds))
            return;

        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
            _blockReferenceIdsByDefinition.Remove(definitionBlockId);
    }

    #endregion Internal Add For Storage

    #region Validation

    private void ValidateEntityReferences(CadEntity entity)
    {
        ValidateLayer(entity.LayerId);
        ValidateBlock(entity.OwnerBlockId);

        if (entity is CadText text)
            ValidateTextStyle(text.TextStyleId, allowNull: true);

        if (entity is CadBlockReference blockReference)
        {
            ValidateBlock(blockReference.DefinitionBlockId);
            EnsureDefinitionCanBeReferenced(blockReference.DefinitionBlockId);
            EnsureBlockReferenceDoesNotCreateCycle(
                blockReference.OwnerBlockId,
                blockReference.DefinitionBlockId);
        }
    }

    private void ValidateStyleReferences(CadStyle style)
    {
        if (style is CadGraphicStyle graphic)
            ValidateLineType(graphic.LineTypeId);
        if (style is CadHatchFillStyle hatchStyle)
            ValidateHatchPattern(hatchStyle.PatternId);
    }

    private void ValidateLayer(LayerId layerId)
    {
        if (!_layers.ContainsKey(layerId))
            throw new InvalidOperationException($"Layer does not exist: {layerId}");
    }

    private void ValidateUniqueLayerName(string name, LayerId? layerId = null)
    {
        var normalizedName = NormalizeLayerName(name);
        var duplicate = _layers.Values.FirstOrDefault(layer =>
            (layerId is null || !layer.Id.Equals(layerId.Value)) &&
            string.Equals(layer.Name, normalizedName, StringComparison.OrdinalIgnoreCase));

        if (duplicate is not null)
            throw new InvalidOperationException($"Layer name already exists: {normalizedName}");
    }

    private static string NormalizeLayerName(string name)
    {
        return string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Layer name cannot be empty.", nameof(name))
            : name.Trim();
    }

    private void ValidateUniqueBlockName(string name, BlockId? blockId = null)
    {
        var normalizedName = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Block name cannot be empty.", nameof(name))
            : name.Trim();
        var duplicate = _blocks.Values.FirstOrDefault(block =>
            (blockId is null || !block.Id.Equals(blockId.Value)) &&
            string.Equals(block.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
            throw new InvalidOperationException($"Block name already exists: {normalizedName}");
    }

    private void ValidateUniqueStyleName(string name, StyleId? styleId = null)
    {
        var normalizedName = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Style name cannot be empty.", nameof(name))
            : name.Trim();
        if (_styles.Values.Any(style =>
                (styleId is null || !style.Id.Equals(styleId.Value)) &&
                string.Equals(style.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Style name already exists: {normalizedName}");
        }
    }

    private static bool ReferencesStyle(CadEntity entity, StyleId styleId) => entity switch
    {
        CadLine line => line.GraphicStyleId == styleId,
        CadCircle circle => circle.GraphicStyleId == styleId || circle.FillStyleId == styleId,
        CadArc arc => arc.GraphicStyleId == styleId,
        CadEllipse ellipse => ellipse.GraphicStyleId == styleId || ellipse.FillStyleId == styleId,
        CadEllipseArc ellipseArc => ellipseArc.GraphicStyleId == styleId,
        CadRectangle rectangle => rectangle.GraphicStyleId == styleId || rectangle.FillStyleId == styleId,
        CadPolyline polyline => polyline.GraphicStyleId == styleId || polyline.FillStyleId == styleId,
        CadSpline spline => spline.GraphicStyleId == styleId || spline.FillStyleId == styleId,
        CadCompositePath path => path.GraphicStyleId == styleId || path.FillStyleId == styleId,
        CadRegion path => path.GraphicStyleId == styleId || path.FillStyleId == styleId,
        CadText text => text.GraphicStyleId == styleId || text.TextStyleId == styleId,
        CadShapeText shapeText => shapeText.GraphicStyleId == styleId,
        CadBlockReference blockReference => blockReference.GraphicStyleId == styleId,
        _ => false
    };

    private static void EnsureBlockCanBeEdited(CadBlockDefinition block)
    {
        if (block.IsSystem || block.IsReadOnly)
            throw new InvalidOperationException($"Block is read-only: {block.Name}");
    }

    private void EnsureDefinitionCanBeReferenced(BlockId definitionBlockId)
    {
        var definition = GetBlock(definitionBlockId);
        if (definition.IsSystem)
            throw new InvalidOperationException("Model and paper space blocks cannot be inserted as block references.");
    }

    private void EnsureBlockReferenceDoesNotCreateCycle(BlockId ownerBlockId, BlockId definitionBlockId)
    {
        if (ownerBlockId.Equals(definitionBlockId) || BlockDependsOn(definitionBlockId, ownerBlockId, []))
            throw new InvalidOperationException("Block reference would create a circular block dependency.");
    }

    private bool BlockDependsOn(BlockId blockId, BlockId targetBlockId, HashSet<BlockId> visited)
    {
        if (blockId.Equals(targetBlockId))
            return true;
        if (!visited.Add(blockId))
            return false;

        foreach (var reference in GetEntitiesInBlock(blockId).OfType<CadBlockReference>())
        {
            if (!reference.IsErased && BlockDependsOn(reference.DefinitionBlockId, targetBlockId, visited))
                return true;
        }

        return false;
    }

    private CadRectD ResolveBlockBounds(
        BlockId blockId,
        HashSet<BlockId> visited,
        Dictionary<BlockId, CadRectD> blockBounds,CancellationToken cancellationToken=default)
    {
        if (blockBounds.TryGetValue(blockId, out var cachedBounds))
            return cachedBounds;

        if (!visited.Add(blockId))
            return CadRectD.Empty;

        var bounds = CadRectD.Empty;
        foreach (var entity in GetEntitiesInBlock(blockId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entity.IsErased)
                continue;

            bounds = bounds.Union(entity is CadBlockReference reference
                ? ResolveBlockReferenceBounds(reference, visited, blockBounds,cancellationToken)
                : entity.Bounds);
        }

        visited.Remove(blockId);
        blockBounds[blockId] = bounds;
        return bounds;
    }

    private CadRectD ResolveBlockReferenceBounds(
        CadBlockReference reference,
        HashSet<BlockId> visited,
        Dictionary<BlockId, CadRectD> blockBounds,CancellationToken cancellationToken=default)
    {
        var definition = GetBlock(reference.DefinitionBlockId);
        var localBounds = ResolveBlockBounds(reference.DefinitionBlockId, visited, blockBounds,cancellationToken);
        return localBounds.IsEmpty
            ? CadRectD.FromLTRB(reference.Position.X, reference.Position.Y, reference.Position.X, reference.Position.Y)
            : CadBlockTransform.TransformBounds(definition, reference, localBounds);
    }

    private void ValidateBlock(BlockId blockId)
    {
        if (!_blocks.ContainsKey(blockId))
            throw new InvalidOperationException($"Block does not exist: {blockId}");
    }

    private void ValidateHatchPattern(HatchPatternId patternId)
    {
        if (!_hatchPatterns.ContainsKey(patternId))
            throw new InvalidOperationException($"Hatch pattern does not exist: {patternId}");
    }

    private void ValidateLineType(LineTypeId lineTypeId)
    {
        if (!_lineTypes.ContainsKey(lineTypeId))
            throw new InvalidOperationException($"Line type does not exist: {lineTypeId}");
    }

    private void ValidateUniqueLineTypeName(string name, LineTypeId? lineTypeId = null)
    {
        var normalizedName = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Line type name cannot be empty.", nameof(name))
            : name.Trim();
        if (_lineTypes.Values.Any(candidate =>
                (lineTypeId is null || !candidate.Id.Equals(lineTypeId.Value)) &&
                candidate.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Line type name already exists: {normalizedName}");
    }

    public CadLineTypeDefinition GetLineType(LineTypeId lineTypeId) =>
        _lineTypes.TryGetValue(lineTypeId, out var lineType)
            ? lineType
            : throw new KeyNotFoundException($"Line type does not exist: {lineTypeId}");

    private void ValidateGraphicStyle(StyleId? styleId, bool allowNull)
    {
        if (styleId is null)
        {
            if (!allowNull)
                throw new ArgumentNullException(nameof(styleId));
            return;
        }

        if (!_styles.TryGetValue(styleId.Value, out var style))
            throw new InvalidOperationException($"Style does not exist: {styleId}");

        if (style is not CadGraphicStyle)
            throw new InvalidOperationException($"Style is not graphic style: {styleId}");
    }

    private void ValidateTextStyle(StyleId? styleId, bool allowNull)
    {
        if (styleId is null)
        {
            if (!allowNull)
                throw new ArgumentNullException(nameof(styleId));
            return;
        }

        if (!_styles.TryGetValue(styleId.Value, out var style))
            throw new InvalidOperationException($"Style does not exist: {styleId}");

        if (style is not CadTextStyle)
            throw new InvalidOperationException($"Style is not text style: {styleId}");
    }

    #endregion Validation

    public bool Equals(CadDocument? other) => other is not null && Id.Equals(other.Id);

    public override bool Equals(object? obj) => obj is CadDocument other && Equals(other);

    public override int GetHashCode() => Id.GetHashCode();
}
