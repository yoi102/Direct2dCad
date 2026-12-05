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
    // Styles made for entities that had none, deduplicated per (color, lineWeight, lineTypeId) within this command.
    // Redo puts back the same instances, so their ids stay valid for commands recorded after this one.
    private readonly Dictionary<EntityId, CadGraphicStyle> _assignedCreatedStyles = [];
    private readonly List<CadGraphicStyle> _createdGraphicStyles = [];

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

        Dictionary<(CadColor Color, CadLineWeight LineWeight, LineTypeId LineTypeId), CadGraphicStyle>? createdBySpec = null;
        foreach (var entity in entities)
        {
            _previousStates[entity.Id] = new EntityColorLayerState(
                entity.ColorSource,
                entity.GetGraphicStyleId());

            if (_colorSource == CadColorSource.Explicit && entity.GetGraphicStyleId() is null)
            {
                if (!_assignedCreatedStyles.TryGetValue(entity.Id, out var style))
                {
                    var spec = ResolveLayerStrokeSpec(document, entity);
                    createdBySpec ??= [];
                    if (!createdBySpec.TryGetValue(spec, out style))
                    {
                        var styleId = document.CreateGraphicStyle(
                            $"Entity stroke {spec.Color.A:X2}{spec.Color.R:X2}{spec.Color.G:X2}{spec.Color.B:X2}",
                            spec.Color,
                            spec.LineWeight,
                            spec.LineTypeId);
                        style = (CadGraphicStyle)document.Styles[styleId];
                        createdBySpec[spec] = style;
                        _createdGraphicStyles.Add(style);
                    }
                    _assignedCreatedStyles[entity.Id] = style;
                }
                else if (!document.Styles.ContainsKey(style.Id))
                {
                    document.AddStyleCore(style);
                }
                entity.SetGraphicStyleId(style.Id);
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
            entity.SetGraphicStyleId(state.GraphicStyleId);
            entity.SetColorSource(state.ColorSource);
        }

        // Erased entities that still use a style only wait for a redo, which adds the style
        // back first, so only live uses keep it. Single pass over the document.
        if (_createdGraphicStyles.Count > 0)
        {
            var used = document.GetLiveStyleIdsInUse();
            for (var i = _createdGraphicStyles.Count - 1; i >= 0; i--)
            {
                var styleId = _createdGraphicStyles[i].Id;
                if (document.Styles.ContainsKey(styleId) && !used.Contains(styleId))
                    document.RemoveStyleCore(styleId);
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

    private static (CadColor Color, CadLineWeight LineWeight, LineTypeId LineTypeId) ResolveLayerStrokeSpec(
        CadDocument document,
        CadEntity entity)
    {
        var layer = document.GetLayer(entity.LayerId);
        if (layer.DefaultGraphicStyleId is { } styleId &&
            document.TryGetStyle(styleId, out var style) &&
            style is CadGraphicStyle graphic)
        {
            return (graphic.StrokeColor, graphic.LineWeight, graphic.LineTypeId);
        }

        return (layer.Color, CadLineWeight.ByLayer, LineTypeId.Continuous);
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
