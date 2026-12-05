using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

public sealed class CreateBlockCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly string _blockName;
    private readonly CadPointD _basePoint;
    private readonly BlockId _ownerBlockId;
    private readonly LayerId _referenceLayerId;
    private readonly string _referenceName;
    // Entities in their original draw order, with their index in the source owner block.
    private (EntityId Id, int OwnerIndex)[]? _originalOrder;
    // Index of each moved entity inside the block when undo took it out, so redo puts it
    // back among entities that later commands added to the block.
    private int[]? _blockIndices;
    // Undo detaches the block instead of deleting it: entities that undone later commands
    // left in it (erased, waiting for redo) must keep their ids.
    private CadDetachedBlockDefinition? _detachedBlock;
    private List<(EntityId DimensionId, CadDimensionDefinition OriginalDefinition, CadAssociationState OriginalState)>? _remappedDimensions;
    private BlockId? _createdBlockId;
    private EntityId? _createdReferenceId;

    public CreateBlockCommand(
        IEnumerable<EntityId> entityIds,
        string blockName,
        CadPointD basePoint,
        BlockId ownerBlockId,
        LayerId referenceLayerId,
        string referenceName = "")
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
        _blockName = string.IsNullOrWhiteSpace(blockName)
            ? throw new ArgumentException("Block name cannot be empty.", nameof(blockName))
            : blockName.Trim();
        _basePoint = basePoint;
        _ownerBlockId = ownerBlockId;
        _referenceLayerId = referenceLayerId;
        _referenceName = referenceName;
    }

    public string Name => "Create Block";
    public BlockId? CreatedBlockId => _createdBlockId;
    public EntityId? CreatedReferenceId => _createdReferenceId;

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        CadEntityAccessPolicy.EnsureCanAddToLayer(document, _referenceLayerId);

        foreach (var entityId in _entityIds)
        {
            if (!document.GetEntity(entityId).OwnerBlockId.Equals(_ownerBlockId))
                throw new InvalidOperationException("All entities must belong to the active drawing space.");
        }

        _originalOrder ??= CaptureOriginalOrder(document);

        BlockId blockId;
        var createdNewBlock = false;
        var restoredDetachedBlock = false;
        var restoredBareBlock = false;
        var movedEntities = false;
        var remappedDimensions = false;
        var createdNewReference = false;
        var restoredExistingReference = false;
        if (_createdBlockId is { } existingBlockId)
        {
            blockId = existingBlockId;
            if (_detachedBlock is not null)
            {
                document.RestoreBlockDefinition(_detachedBlock);
                _detachedBlock = null;
                restoredDetachedBlock = true;
            }
            else if (!document.Blocks.ContainsKey(blockId))
            {
                document.RestoreBlockDefinition(blockId, _blockName, _basePoint);
                restoredBareBlock = true;
            }
        }
        else
        {
            blockId = document.CreateBlockDefinition(_blockName, _basePoint);
            _createdBlockId = blockId;
            createdNewBlock = true;
        }

        try
        {
            // Keep the drawing's order inside the block, not the order the entities were selected in.
            document.MoveEntitiesToBlock(_originalOrder.Select(item => item.Id).ToArray(), blockId, _blockIndices);
            movedEntities = true;
            RemapDimensionsToBlock(document, blockId);
            remappedDimensions = true;

            CadBlockReference reference;
            if (_createdReferenceId is { } referenceId &&
                document.TryGetEntity(referenceId, out var existingEntity) &&
                existingEntity is CadBlockReference existingReference)
            {
                existingReference.Restore();
                restoredExistingReference = true;
                reference = existingReference;
            }
            else
            {
                reference = document.AddBlockReference(
                    blockId,
                    _basePoint,
                    _referenceLayerId,
                    name: string.IsNullOrWhiteSpace(_referenceName) ? _blockName : _referenceName,
                    ownerBlockId: _ownerBlockId);
                _createdReferenceId = reference.Id;
                createdNewReference = true;
            }

            var refreshed = document.RefreshBlockReferenceBounds();
            return CreateChangeSet(reference.Id, CadEntityChangeKind.Created | CadEntityChangeKind.Geometry, refreshed);
        }
        catch
        {
            if (createdNewReference && _createdReferenceId is { } newRefId && document.Entities.ContainsKey(newRefId))
            {
                document.RemoveEntity(newRefId);
                _createdReferenceId = null;
            }
            else if (restoredExistingReference && _createdReferenceId is { } existingRefId &&
                     document.TryGetEntity(existingRefId, out var existingRef) && existingRef is not null)
            {
                existingRef.Erase();
            }

            // Remapping can fail part way: what it had rewritten by then is put back as well.
            if (remappedDimensions || movedEntities)
                RestoreRemappedDimensions(document);
            if (movedEntities)
            {
                document.MoveEntitiesToBlock(
                    _originalOrder.Select(item => item.Id).ToArray(),
                    _ownerBlockId,
                    _originalOrder.Select(item => item.OwnerIndex).ToArray());
            }

            if (createdNewBlock)
            {
                if (document.Blocks.ContainsKey(blockId))
                    document.RemoveBlockDefinition(blockId);
                _createdBlockId = null;
            }
            else if (restoredDetachedBlock)
            {
                if (document.Blocks.ContainsKey(blockId))
                    _detachedBlock = document.DetachBlockDefinition(blockId);
            }
            else if (restoredBareBlock)
            {
                if (document.Blocks.ContainsKey(blockId))
                    document.RemoveBlockDefinition(blockId);
            }

            document.RefreshBlockReferenceBounds();
            throw;
        }
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_createdBlockId is not { } blockId || _originalOrder is null)
            return CadDocumentChangeSet.Empty;

        // Fail before changing anything if another live reference still uses the block.
        if (document.GetBlockReferenceIds(blockId).Any(id => id != _createdReferenceId))
        {
            throw new InvalidOperationException(
                $"Block definition is still referenced and cannot be removed: {_blockName}");
        }

        if (_createdReferenceId is { } referenceId &&
            document.TryGetEntity(referenceId, out var reference) &&
            reference is not null)
        {
            reference.Erase();
        }

        var blockEntityIds = document.GetBlock(blockId).EntityIds;
        var positions = new Dictionary<EntityId, int>(blockEntityIds.Count);
        for (var index = 0; index < blockEntityIds.Count; index++)
            positions.TryAdd(blockEntityIds[index], index);
        _blockIndices = _originalOrder
            .Select(item => positions.TryGetValue(item.Id, out var position) ? position : blockEntityIds.Count)
            .ToArray();
        // Ascending original indices rebuild the owner's exact draw order.
        document.MoveEntitiesToBlock(
            _originalOrder.Select(item => item.Id).ToArray(),
            _ownerBlockId,
            _originalOrder.Select(item => item.OwnerIndex).ToArray());
        RestoreRemappedDimensions(document);
        _detachedBlock = document.DetachBlockDefinition(blockId);
        var refreshed = document.RefreshBlockReferenceBounds();

        return CreateChangeSet(
            _createdReferenceId,
            CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility,
            refreshed);
    }

    private void RemapDimensionsToBlock(CadDocument document, BlockId targetBlockId)
    {
        var movedSet = _originalOrder!.Select(item => item.Id).ToHashSet();
        var capture = _remappedDimensions is null;
        if (capture)
            _remappedDimensions = [];

        foreach (var item in _originalOrder!)
        {
            if (document.GetEntity(item.Id) is not CadDimension dimension)
                continue;
            var definition = dimension.Definition;
            var changed = false;
            var anchors = definition.Anchors.ToArray();
            for (var i = 0; i < anchors.Length; i++)
            {
                if (anchors[i].Reference is { } reference &&
                    reference.OwnerBlockId == _ownerBlockId.Value &&
                    movedSet.Contains(new EntityId(reference.EntityId)))
                {
                    anchors[i] = anchors[i] with { Reference = reference with { OwnerBlockId = targetBlockId.Value } };
                    changed = true;
                }
            }

            if (!changed)
                continue;
            if (capture)
                _remappedDimensions!.Add((dimension.Id, definition.Copy(), dimension.AssociationState));
            dimension.SetDefinition(definition with { Anchors = anchors });
            dimension.RefreshAssociation(document);
        }
    }

    private void RestoreRemappedDimensions(CadDocument document)
    {
        if (_remappedDimensions is null)
            return;
        foreach (var (dimensionId, originalDefinition, originalState) in _remappedDimensions)
        {
            if (document.TryGetEntity(dimensionId, out var entity) && entity is CadDimension dimension)
            {
                dimension.SetDefinition(originalDefinition.Copy());
                dimension.RestoreAssociationState(originalState);
            }
        }
    }

    private CadDocumentChangeSet CreateChangeSet(
        EntityId? referenceId,
        CadEntityChangeKind referenceKind,
        IReadOnlyList<EntityId> refreshedReferences)
    {
        var changes = new Dictionary<EntityId, CadEntityChangeKind>(_entityIds.Length + refreshedReferences.Count + 1);
        foreach (var id in _entityIds)
        {
            changes[id] = CadEntityChangeKind.Geometry | CadEntityChangeKind.Metadata | CadEntityChangeKind.DrawOrder;
        }
        foreach (var id in refreshedReferences)
        {
            changes[id] = changes.GetValueOrDefault(id) | CadEntityChangeKind.Geometry;
        }
        if (referenceId is { } refId)
            changes[refId] = changes.GetValueOrDefault(refId) | referenceKind;
        return new CadDocumentChangeSet(changes.Select(pair => new CadEntityChange(pair.Key, pair.Value)))
        {
            AffectsDocumentStructure = true
        };
    }

    private (EntityId Id, int OwnerIndex)[] CaptureOriginalOrder(CadDocument document)
    {
        var selected = _entityIds.ToHashSet();
        var ownerEntityIds = document.GetBlock(_ownerBlockId).EntityIds;
        var order = new List<(EntityId Id, int OwnerIndex)>(_entityIds.Length);
        for (var index = 0; index < ownerEntityIds.Count; index++)
        {
            if (selected.Contains(ownerEntityIds[index]))
                order.Add((ownerEntityIds[index], index));
        }

        return order.ToArray();
    }
}

public sealed class InsertBlockReferenceCommand : ICadCommand
{
    private readonly BlockId _definitionBlockId;
    private readonly BlockId _ownerBlockId;
    private readonly CadPointD _position;
    private readonly LayerId _layerId;
    private readonly double _rotationRadians;
    private readonly double _scaleX;
    private readonly double _scaleY;
    private readonly string _name;
    private EntityId? _createdEntityId;

    public InsertBlockReferenceCommand(
        BlockId definitionBlockId,
        BlockId ownerBlockId,
        CadPointD position,
        LayerId layerId,
        double rotationRadians = 0,
        double scaleX = 1,
        double scaleY = 1,
        string name = "")
    {
        _definitionBlockId = definitionBlockId;
        _ownerBlockId = ownerBlockId;
        _position = position;
        _layerId = layerId;
        _rotationRadians = rotationRadians;
        _scaleX = scaleX;
        _scaleY = scaleY;
        _name = name;
    }

    public string Name => "Insert Block";
    public EntityId? CreatedEntityId => _createdEntityId;

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        CadEntityAccessPolicy.EnsureCanAddToLayer(document, _layerId);
        CadBlockReference reference;
        if (_createdEntityId is { } entityId &&
            document.TryGetEntity(entityId, out var existing) &&
            existing is CadBlockReference existingReference)
        {
            existingReference.Restore();
            reference = existingReference;
        }
        else
        {
            reference = document.AddBlockReference(
                _definitionBlockId,
                _position,
                _layerId,
                rotationRadians: _rotationRadians,
                scaleX: _scaleX,
                scaleY: _scaleY,
                name: _name,
                ownerBlockId: _ownerBlockId);
            _createdEntityId = reference.Id;
        }

        document.RefreshBlockReferenceBounds();
        return CadDocumentChangeSet.ForEntity(
            reference.Id,
            CadEntityChangeKind.Created | CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        if (_createdEntityId is not { } entityId ||
            !document.TryGetEntity(entityId, out var entity) ||
            entity is null)
        {
            return CadDocumentChangeSet.Empty;
        }

        entity.Erase();
        document.RefreshBlockReferenceBounds();
        return CadDocumentChangeSet.ForEntity(entityId, CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility);
    }
}

public sealed class RenameBlockCommand(BlockId blockId, string name) : ICadCommand
{
    private string? _oldName;
    public string Name => "Rename Block";

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        _oldName ??= document.GetBlock(blockId).Name;
        document.RenameBlockDefinition(blockId, name);
        return CadDocumentChangeSet.Empty.WithTableChanges(CadDocumentTableChangeKind.BlockMetadata);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        if (_oldName is null)
            return CadDocumentChangeSet.Empty;
        document.RenameBlockDefinition(blockId, _oldName);
        return CadDocumentChangeSet.Empty.WithTableChanges(CadDocumentTableChangeKind.BlockMetadata);
    }
}

public sealed class DeleteBlockDefinitionCommand(BlockId blockId) : ICadCommand
{
    private CadDetachedBlockDefinition? _snapshot;
    public string Name => "Delete Block";

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        _snapshot = document.DetachBlockDefinition(blockId);
        return CadDocumentChangeSet
            .ForEntities(_snapshot.Entities.Select(entity => entity.Id), CadEntityChangeKind.Deleted)
            .WithDocumentStructureChanged();
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        if (_snapshot is null)
            return CadDocumentChangeSet.Empty;
        document.RestoreBlockDefinition(_snapshot);
        return CadDocumentChangeSet
            .ForEntities(_snapshot.Entities.Select(entity => entity.Id), CadEntityChangeKind.Created)
            .WithDocumentStructureChanged();
    }
}

public sealed class SetBlockReferenceTransformCommand : ICadCommand
{
    private readonly EntityId _entityId;
    private readonly CadPointD _position;
    private readonly double _rotationRadians;
    private readonly double _scaleX;
    private readonly double _scaleY;
    private CadPointD _oldPosition;
    private double _oldRotationRadians;
    private double _oldScaleX;
    private double _oldScaleY;
    private bool _captured;

    public SetBlockReferenceTransformCommand(
        EntityId entityId,
        CadPointD position,
        double rotationRadians,
        double scaleX,
        double scaleY)
    {
        _entityId = entityId;
        _position = position;
        _rotationRadians = rotationRadians;
        _scaleX = scaleX;
        _scaleY = scaleY;
    }

    public string Name => "Set Block Transform";

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        CadCommandEntityAccess.EnsureEditable(document, _entityId);
        var reference = GetReference(document);
        if (!_captured)
        {
            _oldPosition = reference.Position;
            _oldRotationRadians = reference.RotationRadians;
            _oldScaleX = reference.ScaleX;
            _oldScaleY = reference.ScaleY;
            _captured = true;
        }

        Apply(document, reference, _position, _rotationRadians, _scaleX, _scaleY);
        return ChangeSet();
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        Apply(document, GetReference(document), _oldPosition, _oldRotationRadians, _oldScaleX, _oldScaleY);
        return ChangeSet();
    }

    private void Apply(
        CadDocument document,
        CadBlockReference reference,
        CadPointD position,
        double rotationRadians,
        double scaleX,
        double scaleY)
    {
        // SetScale validates each axis separately, so all values must be checked
        // before changing the position, rotation, or either scale component.
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y))
            throw new ArgumentOutOfRangeException(nameof(position));
        if (!double.IsFinite(rotationRadians))
            throw new ArgumentOutOfRangeException(nameof(rotationRadians));
        if (!double.IsFinite(scaleX) || Math.Abs(scaleX) <= 1e-9)
            throw new ArgumentOutOfRangeException(nameof(scaleX));
        if (!double.IsFinite(scaleY) || Math.Abs(scaleY) <= 1e-9)
            throw new ArgumentOutOfRangeException(nameof(scaleY));
        reference.SetPosition(position);
        reference.SetRotation(rotationRadians);
        reference.SetScale(scaleX, scaleY);
        document.RefreshBlockReferenceBounds();
    }

    private CadBlockReference GetReference(CadDocument document) =>
        document.GetEntity(_entityId) as CadBlockReference ??
        throw new InvalidOperationException($"Entity is not a block reference: {_entityId}");

    private CadDocumentChangeSet ChangeSet() => CadDocumentChangeSet.ForEntity(
        _entityId,
        CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation);
}

public sealed class SetBlockReferenceDefinitionCommand(EntityId entityId, BlockId definitionBlockId) : ICadCommand
{
    private BlockId? _oldDefinitionBlockId;
    public string Name => "Set Block Definition";

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        CadCommandEntityAccess.EnsureEditable(document, entityId);
        var reference = document.GetEntity(entityId) as CadBlockReference ??
                        throw new InvalidOperationException($"Entity is not a block reference: {entityId}");
        _oldDefinitionBlockId ??= reference.DefinitionBlockId;
        document.ChangeBlockReferenceDefinition(entityId, definitionBlockId);
        return ChangeSet();
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        if (_oldDefinitionBlockId is not { } oldDefinitionBlockId)
            return CadDocumentChangeSet.Empty;
        document.ChangeBlockReferenceDefinition(entityId, oldDefinitionBlockId);
        return ChangeSet();
    }

    private CadDocumentChangeSet ChangeSet() => new([
        new CadEntityChange(entityId, CadEntityChangeKind.Geometry | CadEntityChangeKind.Metadata)
    ])
    {
        TableChanges = CadDocumentTableChangeKind.BlockMetadata
    };
}

public sealed class SetBlockDefinitionBasePointCommand(BlockId blockId, CadPointD basePoint) : ICadCommand
{
    private CadPointD _oldBasePoint;
    private bool _captured;
    public string Name => "Set Block Base Point";

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        if (!_captured)
        {
            _oldBasePoint = document.GetBlock(blockId).BasePoint;
            _captured = true;
        }
        var changedReferences = document.SetBlockDefinitionBasePointCore(blockId, basePoint);
        return CreateChangeSet(changedReferences);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        var changedReferences = document.SetBlockDefinitionBasePointCore(blockId, _oldBasePoint);
        return CreateChangeSet(changedReferences);
    }

    private static CadDocumentChangeSet CreateChangeSet(IReadOnlyList<EntityId> changedReferences)
    {
        var changes = changedReferences.Count == 0
            ? CadDocumentChangeSet.Empty
            : CadDocumentChangeSet.ForEntities(changedReferences, CadEntityChangeKind.Geometry);
        return changes.WithDocumentStructureChanged();
    }
}
