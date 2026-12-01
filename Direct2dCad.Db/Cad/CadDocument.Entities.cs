using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Cad;

public sealed partial class CadDocument
{
    // For now, entities are only added to BlockId.ModelSpace by default.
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
        BlockId? ownerBlockId = null,
        bool refreshBounds = true)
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
        if (refreshBounds)
            RefreshSingleBlockReferenceBounds(entity);
        return entity;
    }

    internal bool RemoveEntity(EntityId entityId)
    {
        if (!_entities.TryGetValue(entityId, out var entity))
            return false;

        _entities.Remove(entityId);
        UnindexEntity(entity);

        if (_blocks.TryGetValue(entity.OwnerBlockId, out var ownerBlock))
            ownerBlock.RemoveEntity(entityId);

        return true;
    }

    /// <summary>
    /// Removes an entity only when it is already erased (an undone creation). The command history uses
    /// it to drop the tombstones of a rolled-back batch; a live entity is left alone and false is returned.
    /// </summary>
    public bool PurgeErasedEntity(EntityId entityId) =>
        _entities.TryGetValue(entityId, out var entity) && entity.IsErased && RemoveEntity(entityId);

    internal void ChangeEntityLayer(EntityId entityId, LayerId layerId)
    {
        ValidateLayer(layerId);
        ChangeEntityLayerCore(GetEntity(entityId), layerId);
    }

    internal void SetTextEntityStyle(EntityId entityId, StyleId? textStyleId)
    {
        ValidateTextStyle(textStyleId, allowNull: true);

        if (GetEntity(entityId) is not CadText text)
            throw new InvalidOperationException($"Entity is not text: {entityId}");

        text.SetTextStyleInternal(textStyleId);
    }

    internal void ChangeBlockReferenceDefinition(EntityId entityId, BlockId definitionBlockId)
    {
        ValidateBlock(definitionBlockId);

        if (GetEntity(entityId) is not CadBlockReference reference)
            throw new InvalidOperationException($"Entity is not block reference: {entityId}");

        EnsureDefinitionCanBeReferenced(definitionBlockId);
        EnsureBlockReferenceDoesNotCreateCycle(reference.OwnerBlockId, definitionBlockId);

        if (reference.DefinitionBlockId.Equals(definitionBlockId))
            return;

        var previousDefinitionBlockId = reference.DefinitionBlockId;
        RemoveBlockReferenceDefinitionIndex(reference.Id, previousDefinitionBlockId);
        reference.SetDefinitionBlockInternal(definitionBlockId);
        GetOrCreateBlockReferenceDefinitionIndex(definitionBlockId).Add(reference.Id);
        if (!reference.IsErased)
        {
            AdjustLiveBlockReferenceCount(previousDefinitionBlockId, -1);
            AdjustLiveBlockReferenceCount(definitionBlockId, +1);
        }
        RefreshSingleBlockReferenceBounds(reference);
    }

    public bool TryGetEntity(EntityId entityId, out CadEntity? entity) => _entities.TryGetValue(entityId, out entity);

    public CadEntity GetEntity(EntityId entityId)
    {
        if (!_entities.TryGetValue(entityId, out var entity))
            throw new KeyNotFoundException($"Entity does not exist: {entityId}");

        return entity;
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
}
