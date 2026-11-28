using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;

namespace Direct2dCad.Commands;

public sealed class SetEntityColorCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly CadColor _color;
    private readonly Dictionary<EntityId, PreviousColorState> _previousStates = [];
    // One style per line type and weight found in the selection, so recolouring keeps
    // each entity's dashes and width. Redo reuses the same style instances and ids.
    private readonly List<CadGraphicStyle> _createdGraphicStyles = [];
    private readonly Dictionary<EntityId, CadGraphicStyle> _assignedStyles = [];

    public string Name => "Set Entity Color";

    public SetEntityColorCommand(IEnumerable<EntityId> entityIds, CadColor color)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        _color = color;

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

        EnsureGraphicStyles(document, entities);

        foreach (var entity in entities)
        {
            _previousStates[entity.Id] = new PreviousColorState(entity.GetGraphicStyleId(), entity.ColorSource);
            entity.SetGraphicStyleId(_assignedStyles[entity.Id].Id);
            // A ByLayer or ByBlock entity ignores its own style colour, so the new colour
            // would not show; picking a colour makes the entity's colour explicit.
            entity.SetColorSource(CadColorSource.Explicit);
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

        foreach (var style in _createdGraphicStyles)
        {
            if (document.Styles.ContainsKey(style.Id) &&
                document.GetLiveStyleReferenceCount(style.Id) == 0)
            {
                document.RemoveStyleCore(style.Id);
            }
        }

        return CreateChangeSet(_previousStates.Keys);
    }

    private void EnsureGraphicStyles(CadDocument document, IReadOnlyList<CadEntity> entities)
    {
        if (_assignedStyles.Count > 0)
        {
            foreach (var style in _createdGraphicStyles)
            {
                if (!document.TryGetStyle(style.Id, out _))
                    document.AddStyleCore(style);
            }
            return;
        }

        // Plan every style before creating any, so a failure leaves the document unchanged.
        var plan = entities.ToDictionary(
            entity => entity.Id,
            entity => ResolveLineTypeAndWeight(document, entity));
        var stylesByKey = new Dictionary<(LineTypeId LineTypeId, CadLineWeight LineWeight), CadGraphicStyle>();
        foreach (var key in plan.Values.Distinct())
        {
            var styleId = document.CreateGraphicStyle(
                CreateStyleName(document, key.LineTypeId, key.LineWeight),
                _color,
                key.LineWeight,
                key.LineTypeId);
            var style = (CadGraphicStyle)document.Styles[styleId];
            stylesByKey[key] = style;
            _createdGraphicStyles.Add(style);
        }

        foreach (var (entityId, key) in plan)
            _assignedStyles[entityId] = stylesByKey[key];
    }

    // The renderer takes line type and style weight from the entity's own style, or from
    // the layer's default style when the entity has none. Keep whichever is in effect.
    private static (LineTypeId LineTypeId, CadLineWeight LineWeight) ResolveLineTypeAndWeight(
        CadDocument document,
        CadEntity entity)
    {
        var styleId = entity.GetGraphicStyleId() ??
                      (document.TryGetLayer(entity.LayerId, out var layer) ? layer?.DefaultGraphicStyleId : null);
        return styleId is { } id &&
               document.TryGetStyle(id, out var style) &&
               style is CadGraphicStyle graphic &&
               document.LineTypes.ContainsKey(graphic.LineTypeId)
            ? (graphic.LineTypeId, graphic.LineWeight)
            : (LineTypeId.Continuous, CadLineWeight.ByLayer);
    }

    private string CreateStyleName(CadDocument document, LineTypeId lineTypeId, CadLineWeight lineWeight)
    {
        var name = $"Color {_color.R},{_color.G},{_color.B},{_color.A}";
        if (lineTypeId == LineTypeId.Continuous && lineWeight.IsByLayer)
            return name;
        var weight = lineWeight.IsByLayer
            ? "ByLayer"
            : lineWeight.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        return $"{name} {document.GetLineType(lineTypeId).Name} {weight}";
    }

    private CadDocumentChangeSet CreateChangeSet(IEnumerable<EntityId> entityIds) =>
        CadDocumentChangeSet.ForEntities(entityIds, CadEntityChangeKind.Appearance)
            .WithTableChanges(CadDocumentTableChangeKind.Styles);

    private static void EnsureSupportsGraphicStyle(CadEntity entity)
    {
        if (CadEntityCapabilities.SupportsGraphicStyle(entity))
            return;

        throw new NotSupportedException($"Entity type has no graphic style: {entity.GetType().Name}");
    }

    private readonly record struct PreviousColorState(StyleId? GraphicStyleId, CadColorSource ColorSource);
}
