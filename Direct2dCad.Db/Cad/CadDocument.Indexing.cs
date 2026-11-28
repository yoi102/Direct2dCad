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
        _blockReferenceIds.EnsureCapacity(Math.Max(_blockReferenceIds.Count, blockReferenceCount));
        _blockReferenceIdsByDefinition.EnsureCapacity(
            Math.Max(_blockReferenceIdsByDefinition.Count, blockCount));
        _styles.EnsureCapacity(Math.Max(_styles.Count, styleCount));
        _hatchPatterns.EnsureCapacity(Math.Max(_hatchPatterns.Count, hatchPatternCount));
        _layouts.EnsureCapacity(Math.Max(_layouts.Count, layoutCount));
    }

    private void IndexEntity(CadEntity entity)
    {
        GetOrCreateLayerEntityIndex(entity.LayerId).Add(entity.Id);
        if (entity is not CadBlockReference reference)
            return;

        _blockReferenceIds.Add(reference.Id);
        GetOrCreateBlockReferenceDefinitionIndex(reference.DefinitionBlockId).Add(reference.Id);
    }

    private void UnindexEntity(CadEntity entity)
    {
        RemoveLayerEntityIndex(entity.Id, entity.LayerId);
        if (entity is not CadBlockReference reference)
            return;

        _blockReferenceIds.Remove(reference.Id);
        RemoveBlockReferenceDefinitionIndex(reference.Id, reference.DefinitionBlockId);
    }

    private void ChangeEntityLayerCore(CadEntity entity, LayerId layerId)
    {
        if (entity.LayerId.Equals(layerId))
            return;

        RemoveLayerEntityIndex(entity.Id, entity.LayerId);
        entity.ChangeLayerInternal(layerId);
        GetOrCreateLayerEntityIndex(layerId).Add(entity.Id);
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
