using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Cad;

public sealed partial class CadDocument
{
    public BlockId CreateBlockDefinition(
        string name,
        CadPointD basePoint,
        CadBlockKind kind = CadBlockKind.User,
        bool isReadOnly = false)
    {
        ValidateUniqueBlockName(name);
        var block = new CadBlockDefinition(_ids.NewBlockId(), name, basePoint, kind, isReadOnly);
        AddBlockCore(block);
        return block.Id;
    }

    public void RestoreBlockDefinition(
        BlockId blockId,
        string name,
        CadPointD basePoint,
        CadBlockKind kind = CadBlockKind.User,
        bool isReadOnly = false)
    {
        ValidateUniqueBlockName(name, blockId);
        AddBlockCore(new CadBlockDefinition(blockId, name, basePoint, kind, isReadOnly));
    }

    public void RenameBlockDefinition(BlockId blockId, string name)
    {
        var block = GetBlock(blockId);
        EnsureBlockCanBeEdited(block);
        ValidateUniqueBlockName(name, blockId);
        block.Rename(name);
    }

    public void SetBlockDefinitionBasePoint(BlockId blockId, CadPointD basePoint) =>
        _ = SetBlockDefinitionBasePointCore(blockId, basePoint);

    internal IReadOnlyList<EntityId> SetBlockDefinitionBasePointCore(BlockId blockId, CadPointD basePoint)
    {
        var block = GetBlock(blockId);
        EnsureBlockCanBeEdited(block);
        block.SetBasePoint(basePoint);
        return RefreshBlockReferenceBounds();
    }

    public bool RemoveBlockDefinition(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            return false;

        EnsureBlockCanBeRemoved(blockId);

        if (IsBlockReferenced(blockId))
            throw new InvalidOperationException(
                $"Block definition cannot be removed because it is referenced by one or more block references: {blockId}");

        // Deleting a block definition also removes the entities it owns from Document.Entities.
        foreach (var entityId in block.EntityIds.ToArray())
        {
            RemoveEntity(entityId);
        }

        _blocks.Remove(blockId);
        return true;
    }

    internal CadDetachedBlockDefinition DetachBlockDefinition(BlockId blockId)
    {
        var block = GetBlock(blockId);
        EnsureBlockCanBeRemoved(blockId);
        if (IsBlockReferenced(blockId))
        {
            throw new InvalidOperationException(
                $"Block definition cannot be removed because it is referenced by one or more block references: {blockId}");
        }

        var entities = block.EntityIds.Select(GetEntity).ToArray();
        foreach (var entity in entities)
        {
            _entities.Remove(entity.Id);
            UnindexEntity(entity);
        }
        _blocks.Remove(blockId);
        return new CadDetachedBlockDefinition(block, entities);
    }

    /// <param name="refreshBounds">
    /// False when restoring several definitions: the caller then calls <see cref="RefreshBlockReferenceBounds"/> once,
    /// as every call walks all block references in the document.
    /// </param>
    internal void RestoreBlockDefinition(CadDetachedBlockDefinition snapshot, bool refreshBounds = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        AddBlockCore(snapshot.Definition);
        // An erased entity is an undo tombstone waiting for redo. The block it references may
        // itself be detached until a later redo restores it (a block created while editing
        // another block), so only live entities must have their references in place.
        foreach (var entity in snapshot.Entities)
            AddEntityCore(entity, validateReferences: !entity.IsErased);
        if (refreshBounds)
            RefreshBlockReferenceBounds();
    }

    public bool IsBlockReferenced(BlockId blockId) =>
        GetBlockReferenceCount(blockId) > 0;

    public IReadOnlyList<EntityId> GetBlockReferenceIds(BlockId definitionBlockId)
    {
        if (!_blockReferenceIdsByDefinition.TryGetValue(definitionBlockId, out var entityIds))
            return [];

        var result = new List<EntityId>(entityIds.Count);
        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) &&
                entity is CadBlockReference { IsErased: false })
            {
                result.Add(entityId);
            }
        }

        return result;
    }

    public int GetBlockReferenceCount(BlockId definitionBlockId) =>
        _liveBlockReferenceCountByDefinition.GetValueOrDefault(definitionBlockId);

    private void EnsureBlockCanBeRemoved(BlockId blockId)
    {
        var block = GetBlock(blockId);
        if (block.IsSystem || _layouts.Values.Any(layout => layout.PaperSpaceBlockId.Equals(blockId)))
            throw new InvalidOperationException("System space blocks cannot be removed.");
        if (block.IsReadOnly)
            throw new InvalidOperationException($"Read-only block cannot be removed: {block.Name}");
    }

    internal void MoveEntityToBlock(EntityId entityId, BlockId targetBlockId) =>
        MoveEntityToBlock(entityId, targetBlockId, insertIndex: null);

    /// <summary>
    /// Moves an entity into another block at a given position in its draw order.
    /// Undo uses this to put entities back where they were instead of on top.
    /// </summary>
    internal void MoveEntityToBlock(EntityId entityId, BlockId targetBlockId, int? insertIndex)
    {
        ValidateBlock(targetBlockId);

        var entity = GetEntity(entityId);

        if (entity.OwnerBlockId.Equals(targetBlockId))
            return;

        if (!_blocks.TryGetValue(entity.OwnerBlockId, out var oldBlock))
            throw new InvalidOperationException($"Owner block does not exist: {entity.OwnerBlockId}");

        if (!_blocks.TryGetValue(targetBlockId, out var newBlock))
            throw new InvalidOperationException($"Target block does not exist: {targetBlockId}");

        // Prevent a BlockReference from referencing its own owner block.
        if (entity is CadBlockReference blockReference)
            EnsureBlockReferenceDoesNotCreateCycle(targetBlockId, blockReference.DefinitionBlockId);

        oldBlock.RemoveEntity(entityId);
        if (insertIndex is { } index)
            newBlock.InsertEntity(index, entityId);
        else
            newBlock.AddEntity(entityId);
        entity.ChangeOwnerInternal(targetBlockId);
    }

    /// <summary>
    /// Same result as calling <see cref="MoveEntityToBlock(EntityId, BlockId, int?)"/> for each entity in turn, in
    /// time linear in the size of the blocks involved, and all-or-nothing: every entity is checked before any moves.
    /// </summary>
    internal void MoveEntitiesToBlock(IReadOnlyList<EntityId> entityIds, BlockId targetBlockId, IReadOnlyList<int>? insertIndices = null)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        if (insertIndices is not null && insertIndices.Count != entityIds.Count)
            throw new ArgumentException("There must be one insert index per entity.", nameof(insertIndices));
        ValidateBlock(targetBlockId);
        if (!_blocks.TryGetValue(targetBlockId, out var newBlock))
            throw new InvalidOperationException($"Target block does not exist: {targetBlockId}");

        var moving = new List<int>(entityIds.Count);
        var seen = new HashSet<EntityId>();
        var sources = new Dictionary<BlockId, HashSet<EntityId>>();
        for (var index = 0; index < entityIds.Count; index++)
        {
            var entity = GetEntity(entityIds[index]);
            // A repeated id is already in the target the second time, so moving it again does nothing.
            if (entity.OwnerBlockId.Equals(targetBlockId) || !seen.Add(entity.Id))
                continue;
            if (!_blocks.ContainsKey(entity.OwnerBlockId))
                throw new InvalidOperationException($"Owner block does not exist: {entity.OwnerBlockId}");
            if (entity is CadBlockReference blockReference)
                EnsureBlockReferenceDoesNotCreateCycle(targetBlockId, blockReference.DefinitionBlockId);
            if (!sources.TryGetValue(entity.OwnerBlockId, out var fromOwner))
                sources.Add(entity.OwnerBlockId, fromOwner = []);
            fromOwner.Add(entity.Id);
            moving.Add(index);
        }

        foreach (var (ownerBlockId, ids) in sources)
            _blocks[ownerBlockId].RemoveEntities(ids);
        newBlock.InsertEntities(
            moving.Select(index => entityIds[index]).ToArray(),
            insertIndices is null ? null : moving.Select(index => insertIndices[index]).ToArray());
        foreach (var index in moving)
            GetEntity(entityIds[index]).ChangeOwnerInternal(targetBlockId);
    }

    /// <summary>
    /// Moves entities of a block to directly after an anchor entity of the same block, in the order given, so explode
    /// can put the pieces of an entity in its place in the draw order instead of on top. All or nothing.
    /// </summary>
    internal void PlaceEntitiesAfter(BlockId blockId, IReadOnlyDictionary<EntityId, IReadOnlyList<EntityId>> entitiesByAnchor)
    {
        ArgumentNullException.ThrowIfNull(entitiesByAnchor);
        GetBlock(blockId).PlaceEntitiesAfter(entitiesByAnchor);
    }

    /// <summary>
    /// Moves entities of a block to the end of its draw order, in the order given, where entities are created. Undoing
    /// <see cref="PlaceEntitiesAfter"/> this way keeps the draw-order positions earlier commands recorded valid.
    /// </summary>
    internal void MoveEntitiesToEnd(BlockId blockId, IReadOnlyList<EntityId> entityIds)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        GetBlock(blockId).MoveEntitiesToEnd(entityIds);
    }

    public bool TryGetBlock(BlockId blockId, out CadBlockDefinition? block) => _blocks.TryGetValue(blockId, out block);

    public CadBlockDefinition GetBlock(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            throw new KeyNotFoundException($"Block does not exist: {blockId}");

        return block;
    }

    public IEnumerable<CadEntity> GetEntitiesInBlock(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            yield break;

        foreach (var entityId in block.EntityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity))
                yield return entity;
        }
    }

    public IEnumerable<CadEntity> GetEntitiesInBlockReverse(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            yield break;

        for (var index = block.EntityIds.Count - 1; index >= 0; index--)
        {
            if (_entities.TryGetValue(block.EntityIds[index], out var entity))
                yield return entity;
        }
    }

    /// <summary>
    /// Enumerates entities from visually topmost to bottommost within a block.
    /// This is the reverse of the renderer's Layer priority, ZIndex, and insertion
    /// order and is used by nested-block hit testing.
    /// </summary>
    public IEnumerable<CadEntity> GetEntitiesInBlockDrawOrderReverse(BlockId blockId)
    {
        if (!_blocks.TryGetValue(blockId, out var block))
            return [];

        var entities = new List<(CadEntity Entity, int InsertionIndex)>(block.EntityIds.Count);
        for (var insertionIndex = 0; insertionIndex < block.EntityIds.Count; insertionIndex++)
        {
            var entityId = block.EntityIds[insertionIndex];
            if (_entities.TryGetValue(entityId, out var entity))
                entities.Add((entity, insertionIndex));
        }

        return entities
            .OrderByDescending(item => DocumentSettings.LayerDrawingPriority.GetPriority(item.Entity.LayerId))
            .ThenByDescending(item => item.Entity.ZIndex)
            .ThenByDescending(item => item.InsertionIndex)
            .ThenByDescending(item => item.Entity.Id.Value)
            .Select(static item => item.Entity)
            .ToArray();
    }

    /// <summary>
    /// Returns the stable insertion position of an entity within its owning block.
    /// This is the final draw-order tie breaker when Layer priority and ZIndex match.
    /// </summary>
    public int GetEntityInsertionIndex(EntityId entityId)
    {
        var entity = GetEntity(entityId);
        return _blocks.TryGetValue(entity.OwnerBlockId, out var block)
            ? block.GetEntityIndex(entityId)
            : int.MaxValue;
    }

    public CadRectD GetBlockBounds(BlockId blockId)
    {
        ValidateBlock(blockId);
        return ResolveBlockBounds(blockId, [], []);
    }

    public IReadOnlyList<EntityId> RefreshBlockReferenceBounds(CancellationToken cancellationToken = default)
    {
        if (_blockReferenceIds.Count == 0)
            return [];

        var changed = new List<EntityId>();
        var blockBounds = new Dictionary<BlockId, CadRectD>();
        foreach (var entityId in _blockReferenceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_entities.TryGetValue(entityId, out var entity) ||
                entity is not CadBlockReference reference)
            {
                continue;
            }

            if (reference.IsErased)
                continue;

            var bounds = ResolveBlockReferenceBounds(reference, [], blockBounds, cancellationToken);
            if (reference.SetResolvedBounds(bounds))
                changed.Add(reference.Id);
        }

        return changed;
    }

    public IReadOnlyList<EntityId> RefreshAffectedBlockReferenceBounds(
        IEnumerable<EntityId> changedEntityIds)
    {
        ArgumentNullException.ThrowIfNull(changedEntityIds);
        if (_blockReferenceIds.Count == 0)
            return [];

        var affectedReferenceIds = new List<EntityId>();
        var affectedReferenceSet = new HashSet<EntityId>();
        var pendingBlockIds = new Queue<BlockId>();
        var queuedBlockIds = new HashSet<BlockId>();
        var blockBounds = new Dictionary<BlockId, CadRectD>();

        void EnqueueBlock(BlockId blockId)
        {
            if (queuedBlockIds.Add(blockId))
                pendingBlockIds.Enqueue(blockId);
        }

        foreach (var entityId in changedEntityIds)
        {
            if (!_entities.TryGetValue(entityId, out var entity))
                return RefreshBlockReferenceBounds();

            if (entity is CadBlockReference reference && !reference.IsErased)
            {
                var bounds = ResolveBlockReferenceBounds(reference, [], blockBounds);
                if (reference.SetResolvedBounds(bounds) && affectedReferenceSet.Add(reference.Id))
                    affectedReferenceIds.Add(reference.Id);
            }

            EnqueueBlock(entity.OwnerBlockId);
        }

        while (pendingBlockIds.TryDequeue(out var changedBlockId))
        {
            if (!_blockReferenceIdsByDefinition.TryGetValue(
                    changedBlockId,
                    out var referenceIds))
            {
                continue;
            }

            foreach (var referenceId in referenceIds)
            {
                if (!_entities.TryGetValue(referenceId, out var entity) ||
                    entity is not CadBlockReference { IsErased: false } reference)
                {
                    continue;
                }

                var bounds = ResolveBlockReferenceBounds(reference, [], blockBounds);
                reference.SetResolvedBounds(bounds);
                if (affectedReferenceSet.Add(reference.Id))
                    affectedReferenceIds.Add(reference.Id);

                EnqueueBlock(reference.OwnerBlockId);
            }
        }

        return affectedReferenceIds;
    }

    private void RefreshSingleBlockReferenceBounds(CadBlockReference reference)
    {
        if (!reference.IsErased)
        {
            var bounds = ResolveBlockReferenceBounds(reference, [], []);
            reference.SetResolvedBounds(bounds);
        }

        if (_blockReferenceIdsByDefinition.ContainsKey(reference.OwnerBlockId))
            RefreshAffectedBlockReferenceBounds([reference.Id]);
    }

    internal void AddBlockCore(CadBlockDefinition block)
    {
        ArgumentNullException.ThrowIfNull(block);

        if (_blocks.ContainsKey(block.Id))
            throw new InvalidOperationException($"Block already exists: {block.Id}");

        ValidateUniqueBlockName(block.Name, block.Id);
        _blocks.Add(block.Id, block);
        _ids.RegisterExisting(block.Id);
    }

    private CadRectD ResolveBlockBounds(
        BlockId blockId,
        HashSet<BlockId> visited,
        Dictionary<BlockId, CadRectD> blockBounds, CancellationToken cancellationToken = default)
    {
        if (blockBounds.TryGetValue(blockId, out var cachedBounds))
            return cachedBounds;

        if (!visited.Add(blockId))
            return CadRectD.Empty;

        var bounds = CadRectD.Empty;
        foreach (var entity in GetEntitiesInBlock(blockId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entity.IsErased)
                continue;

            bounds = bounds.Union(entity is CadBlockReference reference
                ? ResolveBlockReferenceBounds(reference, visited, blockBounds, cancellationToken)
                : entity.Bounds);
        }

        visited.Remove(blockId);
        blockBounds[blockId] = bounds;
        return bounds;
    }

    private CadRectD ResolveBlockReferenceBounds(
        CadBlockReference reference,
        HashSet<BlockId> visited,
        Dictionary<BlockId, CadRectD> blockBounds, CancellationToken cancellationToken = default)
    {
        var definition = GetBlock(reference.DefinitionBlockId);
        var localBounds = ResolveBlockBounds(reference.DefinitionBlockId, visited, blockBounds, cancellationToken);
        return localBounds.IsEmpty
            ? CadRectD.FromLTRB(reference.Position.X, reference.Position.Y, reference.Position.X, reference.Position.Y)
            : CadBlockTransform.TransformBounds(definition, reference, localBounds);
    }
}
