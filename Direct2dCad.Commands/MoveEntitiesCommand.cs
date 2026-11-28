using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

public sealed class MoveEntitiesCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly CadVectorD _delta;
    // Moving back by -delta is not exact in floating point; undo restores this instead.
    private CadEntityGeometrySnapshot? _before;

    public string Name => "Move Entities";

    public MoveEntitiesCommand(IEnumerable<EntityId> entityIds, CadVectorD delta)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        _delta = delta;

        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
    }

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        CadTransformFiniteGuard.EnsureTranslation(Name, _entityIds.Select(document.GetEntity), _delta);
        // Redo runs on the exact state undo restored, so capturing again gives the same snapshot.
        var before = CadEntityGeometrySnapshot.Capture(document, _entityIds);
        try
        {
            foreach (var entityId in _entityIds)
                CadEntityTransform.Translate(document.GetEntity(entityId), _delta);
        }
        catch
        {
            before.Restore(document, _entityIds);
            throw;
        }

        _before = before.Compact(document, _entityIds, _delta);
        return ChangeSet(document);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_before is null)
            return CadDocumentChangeSet.Empty;

        _before.Restore(document, _entityIds);
        return ChangeSet(document);
    }

    private CadDocumentChangeSet ChangeSet(CadDocument document)
    {
        return CadCommandGeometryChanges.Resolve(document, _entityIds, CadEntityChangeKind.Geometry);
    }
}
