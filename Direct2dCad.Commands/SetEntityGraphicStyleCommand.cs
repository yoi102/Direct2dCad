using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;

namespace Direct2dCad.Commands;

public sealed class SetEntityGraphicStyleCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly StyleId? _graphicStyleId;
    private readonly Dictionary<EntityId, StyleId?> _previousGraphicStyles = [];

    public string Name => "Set Entity Graphic Style";

    public SetEntityGraphicStyleCommand(IEnumerable<EntityId> entityIds, StyleId? graphicStyleId)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        _graphicStyleId = graphicStyleId;

        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
    }

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        _previousGraphicStyles.Clear();
        ValidateGraphicStyle(document);

        // Check every entity before changing any: an image or dimension in the selection
        // must not leave the entities before it restyled with no history entry.
        var entities = _entityIds
            .Select(document.GetEntity)
            .ToArray();
        foreach (var entity in entities)
        {
            if (!CadEntityCapabilities.SupportsGraphicStyle(entity))
                throw new NotSupportedException($"Entity type has no graphic style: {entity.GetType().Name}");
        }

        foreach (var entity in entities)
        {
            _previousGraphicStyles[entity.Id] = entity.GetGraphicStyleId();
            entity.SetGraphicStyleId(_graphicStyleId);
        }

        return CadDocumentChangeSet.ForEntities(_entityIds, CadEntityChangeKind.Appearance);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        foreach (var (entityId, styleId) in _previousGraphicStyles)
            document.GetEntity(entityId).SetGraphicStyleId(styleId);

        return CadDocumentChangeSet.ForEntities(_previousGraphicStyles.Keys, CadEntityChangeKind.Appearance);
    }

    private void ValidateGraphicStyle(CadDocument document)
    {
        if (_graphicStyleId is null)
            return;

        if (!document.TryGetStyle(_graphicStyleId.Value, out var style))
            throw new InvalidOperationException($"Style does not exist: {_graphicStyleId}");

        if (style is not CadGraphicStyle)
            throw new InvalidOperationException($"Style is not graphic style: {_graphicStyleId}");
    }
}
