using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;

namespace Direct2dCad.Commands;

public sealed class SetEntityColorSourceCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly CadColorSource _colorSource;
    private readonly Dictionary<EntityId, EntityColorLayerState> _previousStates = [];
    // Styles made for entities that had none, by entity. Redo puts back the same
    // instances, so their ids stay valid for commands recorded after this one.
    private readonly Dictionary<EntityId, CadGraphicStyle> _createdGraphicStyles = [];

    public string Name => "Set Entity Color Source";

    public SetEntityColorSourceCommand(IEnumerable<EntityId> entityIds, CadColorSource colorSource)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        if (!Enum.IsDefined(colorSource))
            throw new ArgumentOutOfRangeException(nameof(colorSource));
        _colorSource = colorSource;

        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
    }

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        _previousStates.Clear();

        var entities = _entityIds
            .Select(document.GetEntity)
            .ToArray();
        foreach (var entity in entities)
            EnsureSupportsGraphicStyle(entity);

        foreach (var entity in entities)
        {
            _previousStates[entity.Id] = new EntityColorLayerState(
                entity.ColorSource,
                GetGraphicStyleId(entity));

            if (_colorSource == CadColorSource.Explicit && GetGraphicStyleId(entity) is null)
            {
                if (!_createdGraphicStyles.TryGetValue(entity.Id, out var style))
                {
                    style = (CadGraphicStyle)document.Styles[CreateEntityGraphicStyleFromLayer(document, entity)];
                    _createdGraphicStyles[entity.Id] = style;
                }
                else if (!document.Styles.ContainsKey(style.Id))
                {
                    document.AddStyleCore(style);
                }
                SetGraphicStyleId(entity, style.Id);
            }

            entity.SetColorSource(_colorSource);
        }

        return CreateChangeSet(_entityIds);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        foreach (var (entityId, state) in _previousStates)
        {
            var entity = document.GetEntity(entityId);
            SetGraphicStyleId(entity, state.GraphicStyleId);
            entity.SetColorSource(state.ColorSource);
        }

        // Erased entities that still use a style only wait for a redo, which adds the style
        // back first, so only live uses keep it.
        foreach (var style in _createdGraphicStyles.Values)
        {
            if (document.Styles.ContainsKey(style.Id) &&
                document.GetLiveStyleReferenceCount(style.Id) == 0)
            {
                document.RemoveStyleCore(style.Id);
            }
        }

        return CreateChangeSet(_previousStates.Keys);
    }

    private CadDocumentChangeSet CreateChangeSet(IEnumerable<EntityId> entityIds)
    {
        var result = CadDocumentChangeSet.ForEntities(entityIds, CadEntityChangeKind.Appearance);
        return _createdGraphicStyles.Count == 0
            ? result
            : result.WithTableChanges(CadDocumentTableChangeKind.Styles);
    }

    private static StyleId CreateEntityGraphicStyleFromLayer(CadDocument document, CadEntity entity)
    {
        var layer = document.GetLayer(entity.LayerId);
        var color = ResolveLayerStrokeColor(document, layer);

        return document.CreateGraphicStyle(
            $"Entity stroke {color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}",
            color,
            CadLineWeight.ByLayer,
            LineTypeId.Continuous);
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

    private static void SetGraphicStyleId(CadEntity entity, StyleId? styleId)
    {
        switch (entity)
        {
            case CadLine line:
                line.SetGraphicStyleInternal(styleId);
                break;
            case CadCircle circle:
                circle.SetGraphicStyleInternal(styleId);
                break;
            case CadEllipse ellipse:
                ellipse.SetGraphicStyleInternal(styleId);
                break;
            case CadEllipseArc ellipseArc:
                ellipseArc.SetGraphicStyleInternal(styleId);
                break;
            case CadRectangle rectangle:
                rectangle.SetGraphicStyleInternal(styleId);
                break;
            case CadArc arc:
                arc.SetGraphicStyleInternal(styleId);
                break;
            case CadPolyline polyline:
                polyline.SetGraphicStyleInternal(styleId);
                break;
            case CadSpline spline:
                spline.SetGraphicStyleInternal(styleId);
                break;
            case CadRegion path:
                path.SetGraphicStyleInternal(styleId);
                break;
            case CadCompositePath path:
                path.SetGraphicStyleInternal(styleId);
                break;
            case CadText text:
                text.SetGraphicStyleInternal(styleId);
                break;
            case CadShapeText shapeText:
                shapeText.SetGraphicStyleInternal(styleId);
                break;
            case CadBlockReference blockReference:
                blockReference.SetGraphicStyleInternal(styleId);
                break;
            default:
                throw new NotSupportedException($"Entity type has no graphic style: {entity.GetType().Name}");
        }
    }

    private static void EnsureSupportsGraphicStyle(CadEntity entity)
    {
        if (CadEntityCapabilities.SupportsGraphicStyle(entity))
            return;

        throw new NotSupportedException($"Entity type has no graphic style: {entity.GetType().Name}");
    }

    private readonly record struct EntityColorLayerState(CadColorSource ColorSource, StyleId? GraphicStyleId);
}

public sealed class SetEntityUseLayerColorCommand : ICadCommand
{
    private readonly SetEntityColorSourceCommand _inner;

    public SetEntityUseLayerColorCommand(IEnumerable<EntityId> entityIds, bool useLayerColor)
    {
        _inner = new SetEntityColorSourceCommand(
            entityIds,
            useLayerColor ? CadColorSource.ByLayer : CadColorSource.Explicit);
    }

    public string Name => _inner.Name;
    public CadDocumentChangeSet Execute(CadDocument document) => _inner.Execute(document);
    public CadDocumentChangeSet Undo(CadDocument document) => _inner.Undo(document);
}
