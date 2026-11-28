using Direct2dCad.Db;
using Direct2dCad.Db.Cad;

namespace Direct2dCad.Commands;

// Pins the destination for both initial execution and redo, before change publication.
public sealed class CreateEntitiesInOwnerCommand : ICadCommand
{
    private readonly ICadCommand _inner;
    private readonly BlockId _ownerId;
    private bool _hasExecuted;

    public CreateEntitiesInOwnerCommand(ICadCommand inner, BlockId ownerId)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _ownerId = ownerId;
    }

    public string Name => _inner.Name;

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.TryGetBlock(_ownerId, out var owner) || owner is null)
            throw new InvalidOperationException($"Destination block does not exist: {_ownerId}");
        var isInitialExecution = !_hasExecuted;
        var result = _inner.Execute(document);
        try
        {
            var createdInModelSpace = new List<EntityId>();
            foreach (var change in result.EntityChanges)
            {
                if ((change.Kind & CadEntityChangeKind.Created) != 0 &&
                    document.TryGetEntity(change.EntityId, out var entity) &&
                    entity is not null &&
                    entity.OwnerBlockId.Equals(BlockId.ModelSpace))
                {
                    createdInModelSpace.Add(change.EntityId);
                }
            }
            if (createdInModelSpace.Count > 0)
            {
                document.MoveEntitiesToBlock(createdInModelSpace, _ownerId);
                if (!_ownerId.Equals(BlockId.ModelSpace) && result.HasResolvedBlockReferenceChanges)
                {
                    result = new CadDocumentChangeSet(result.EntityChanges)
                    {
                        HasResolvedBlockReferenceChanges = false,
                        IsDerivedGeometry = result.IsDerivedGeometry,
                        AffectsDocumentStructure = result.AffectsDocumentStructure,
                        AffectsLayouts = result.AffectsLayouts,
                        AffectsLayoutStructure = result.AffectsLayoutStructure,
                        AffectsViewSettings = result.AffectsViewSettings,
                        TableChanges = result.TableChanges
                    };
                }
            }
            _hasExecuted = true;
            return result;
        }
        catch
        {
            _inner.Undo(document);
            if (isInitialExecution)
            {
                foreach (var change in result.EntityChanges)
                {
                    if ((change.Kind & CadEntityChangeKind.Created) != 0)
                        document.PurgeErasedEntity(change.EntityId);
                }
            }
            throw;
        }
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return _inner.Undo(document);
    }
}
