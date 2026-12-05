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
    // Styles an earlier recolour created ("Color r,g,b,a ...") that nothing uses once this one replaces them.
    private readonly List<CadGraphicStyle> _removedGraphicStyles = [];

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

        RemoveReplacedColorStyles(document);
        return CreateChangeSet(_entityIds);
    }

    /// <summary>
    /// Removes the auto-named colour styles this recolour replaced when nothing references them any more, so picking
    /// colours one after another leaves one style instead of one per pick. Erased entities count as references: undoing
    /// their erase must find their style. Undo adds the removed styles back.
    /// </summary>
    private void RemoveReplacedColorStyles(CadDocument document)
    {
        _removedGraphicStyles.Clear();
        var assigned = _assignedStyles.Values.Select(style => style.Id).ToHashSet();
        var candidates = _previousStates.Values
            .Select(state => state.GraphicStyleId)
            .OfType<StyleId>()
            .Distinct()
            .Where(id => !assigned.Contains(id) &&
                         document.TryGetStyle(id, out var style) &&
                         style is CadGraphicStyle graphic &&
                         IsRecolourStyleName(graphic.Name))
            .ToArray();
        if (candidates.Length == 0)
            return;

        // One pass over layers and entities, however many styles were replaced.
        var referenced = new HashSet<StyleId>();
        foreach (var layer in document.Layers.Values)
        {
            if (layer.DefaultGraphicStyleId is { } layerStyleId)
                referenced.Add(layerStyleId);
        }
        foreach (var entity in document.Entities.Values)
        {
            if (entity.GetGraphicStyleId() is { } graphicStyleId)
                referenced.Add(graphicStyleId);
        }

        foreach (var styleId in candidates)
        {
            if (referenced.Contains(styleId))
                continue;
            var style = (CadGraphicStyle)document.Styles[styleId];
            if (document.RemoveStyleCore(styleId))
                _removedGraphicStyles.Add(style);
        }
    }

    private static bool IsRecolourStyleName(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            name,
            @"^Color \d{1,3},\d{1,3},\d{1,3},\d{1,3}( |$)",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        // The replaced styles first: the entities below point at them again.
        foreach (var style in _removedGraphicStyles)
        {
            if (!document.Styles.ContainsKey(style.Id))
                document.AddStyleCore(style);
        }

        foreach (var (entityId, state) in _previousStates)
        {
            var entity = document.GetEntity(entityId);
            entity.SetGraphicStyleId(state.GraphicStyleId);
            entity.SetColorSource(state.ColorSource);
        }

        if (_createdGraphicStyles.Count > 0)
        {
            var usedStyles = document.GetLiveStyleIdsInUse();
            foreach (var style in _createdGraphicStyles)
            {
                if (document.Styles.ContainsKey(style.Id) && !usedStyles.Contains(style.Id))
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
            var name = CreateStyleName(document, key.LineTypeId, key.LineWeight);
            // Picking a colour an earlier recolour already made reuses its style instead of adding a duplicate.
            if (document.Styles.Values.OfType<CadGraphicStyle>().FirstOrDefault(style =>
                    style.Name == name &&
                    style.StrokeColor.Equals(_color) &&
                    style.LineWeight.Equals(key.LineWeight) &&
                    style.LineTypeId.Equals(key.LineTypeId)) is { } existing)
            {
                stylesByKey[key] = existing;
                continue;
            }

            var styleId = document.CreateGraphicStyle(name, _color, key.LineWeight, key.LineTypeId);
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
