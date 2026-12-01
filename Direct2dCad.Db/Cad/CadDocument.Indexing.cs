using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Db.Cad;

public sealed partial class CadDocument
{
    internal void EnsureCapacityForImport(
        int layerCount,
        int blockCount,
        int entityCount,
        int styleCount,
        int hatchPatternCount,
        int layoutCount,
        int blockReferenceCount)
    {
        _layers.EnsureCapacity(Math.Max(_layers.Count, layerCount));
        _blocks.EnsureCapacity(Math.Max(_blocks.Count, blockCount));
        _entities.EnsureCapacity(Math.Max(_entities.Count, entityCount));
        _entityIdsByLayer.EnsureCapacity(Math.Max(_entityIdsByLayer.Count, layerCount));
        _liveEntityCountByLayer.EnsureCapacity(Math.Max(_liveEntityCountByLayer.Count, layerCount));
        _blockReferenceIds.EnsureCapacity(Math.Max(_blockReferenceIds.Count, blockReferenceCount));
        _blockReferenceIdsByDefinition.EnsureCapacity(
            Math.Max(_blockReferenceIdsByDefinition.Count, blockCount));
        _liveBlockReferenceCountByDefinition.EnsureCapacity(
            Math.Max(_liveBlockReferenceCountByDefinition.Count, blockCount));
        _styles.EnsureCapacity(Math.Max(_styles.Count, styleCount));
        _hatchPatterns.EnsureCapacity(Math.Max(_hatchPatterns.Count, hatchPatternCount));
        _layouts.EnsureCapacity(Math.Max(_layouts.Count, layoutCount));
    }

    private void IndexEntity(CadEntity entity)
    {
        entity.AttachDocument(this);
        GetOrCreateLayerEntityIndex(entity.LayerId).Add(entity.Id);
        if (!entity.IsErased)
            AdjustLiveLayerCount(entity.LayerId, +1);

        if (entity is not CadBlockReference reference)
            return;

        _blockReferenceIds.Add(reference.Id);
        GetOrCreateBlockReferenceDefinitionIndex(reference.DefinitionBlockId).Add(reference.Id);
        if (!reference.IsErased)
            AdjustLiveBlockReferenceCount(reference.DefinitionBlockId, +1);
    }

    private void UnindexEntity(CadEntity entity)
    {
        entity.AttachDocument(null);
        RemoveLayerEntityIndex(entity.Id, entity.LayerId);
        if (!entity.IsErased)
            AdjustLiveLayerCount(entity.LayerId, -1);

        if (entity is not CadBlockReference reference)
            return;

        _blockReferenceIds.Remove(reference.Id);
        RemoveBlockReferenceDefinitionIndex(reference.Id, reference.DefinitionBlockId);
        if (!reference.IsErased)
            AdjustLiveBlockReferenceCount(reference.DefinitionBlockId, -1);
    }

    internal void OnEntityErasedChanged(CadEntity entity, bool isErased)
    {
        var delta = isErased ? -1 : +1;
        AdjustLiveLayerCount(entity.LayerId, delta);
        if (entity is CadBlockReference reference)
            AdjustLiveBlockReferenceCount(reference.DefinitionBlockId, delta);
    }

    private void ChangeEntityLayerCore(CadEntity entity, LayerId layerId)
    {
        if (entity.LayerId.Equals(layerId))
            return;

        var previousLayerId = entity.LayerId;
        RemoveLayerEntityIndex(entity.Id, previousLayerId);
        entity.ChangeLayerInternal(layerId);
        GetOrCreateLayerEntityIndex(layerId).Add(entity.Id);
        if (!entity.IsErased)
        {
            AdjustLiveLayerCount(previousLayerId, -1);
            AdjustLiveLayerCount(layerId, +1);
        }
    }

    private void AdjustLiveLayerCount(LayerId layerId, int delta)
    {
        var next = _liveEntityCountByLayer.GetValueOrDefault(layerId) + delta;
        if (next <= 0)
            _liveEntityCountByLayer.Remove(layerId);
        else
            _liveEntityCountByLayer[layerId] = next;
    }

    private void AdjustLiveBlockReferenceCount(BlockId definitionBlockId, int delta)
    {
        var next = _liveBlockReferenceCountByDefinition.GetValueOrDefault(definitionBlockId) + delta;
        if (next <= 0)
            _liveBlockReferenceCountByDefinition.Remove(definitionBlockId);
        else
            _liveBlockReferenceCountByDefinition[definitionBlockId] = next;
    }

    private HashSet<EntityId> GetOrCreateLayerEntityIndex(LayerId layerId)
    {
        if (_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return entityIds;

        entityIds = [];
        _entityIdsByLayer.Add(layerId, entityIds);
        return entityIds;
    }

    private void RemoveLayerEntityIndex(EntityId entityId, LayerId layerId)
    {
        if (!_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return;

        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
            _entityIdsByLayer.Remove(layerId);
    }

    private HashSet<EntityId> GetOrCreateBlockReferenceDefinitionIndex(BlockId definitionBlockId)
    {
        if (_blockReferenceIdsByDefinition.TryGetValue(definitionBlockId, out var entityIds))
            return entityIds;

        entityIds = [];
        _blockReferenceIdsByDefinition.Add(definitionBlockId, entityIds);
        return entityIds;
    }

    private void RemoveBlockReferenceDefinitionIndex(EntityId entityId, BlockId definitionBlockId)
    {
        if (!_blockReferenceIdsByDefinition.TryGetValue(definitionBlockId, out var entityIds))
            return;

        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
            _blockReferenceIdsByDefinition.Remove(definitionBlockId);
    }
}
