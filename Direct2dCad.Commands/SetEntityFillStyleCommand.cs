using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;

namespace Direct2dCad.Commands;

public sealed class SetEntityFillStyleCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly StyleId? _fillStyleId;
    private readonly Dictionary<EntityId, StyleId?> _previousFillStyles = [];

    public string Name => "Set Entity Fill Style";

    public SetEntityFillStyleCommand(IEnumerable<EntityId> entityIds, StyleId? fillStyleId)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        _fillStyleId = fillStyleId;

        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
    }

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        _previousFillStyles.Clear();
        ValidateFillStyle(document);

        var entities = _entityIds
            .Select(document.GetEntity)
            .ToArray();
        foreach (var entity in entities)
            EnsureSupportsFill(entity);

        foreach (var entity in entities)
        {
            _previousFillStyles[entity.Id] = entity.GetFillStyleId();
            entity.SetFillStyleId(_fillStyleId);
        }

        return CadDocumentChangeSet.ForEntities(_entityIds, CadEntityChangeKind.Appearance | CadEntityChangeKind.Fill);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        foreach (var (entityId, styleId) in _previousFillStyles)
            document.GetEntity(entityId).SetFillStyleId(styleId);

        return CadDocumentChangeSet.ForEntities(_previousFillStyles.Keys, CadEntityChangeKind.Appearance | CadEntityChangeKind.Fill);
    }

    private void ValidateFillStyle(CadDocument document)
    {
        if (_fillStyleId is null)
            return;

        if (!document.TryGetStyle(_fillStyleId.Value, out var style))
            throw new InvalidOperationException($"Style does not exist: {_fillStyleId}");

        if (style is not CadFillStyle)
            throw new InvalidOperationException($"Style is not fill style: {_fillStyleId}");
    }

    private static void EnsureSupportsFill(CadEntity entity)
    {
        if (CadEntityCapabilities.SupportsFill(entity))
            return;

        throw new NotSupportedException($"Entity type has no fill style: {entity.GetType().Name}");
    }
}
