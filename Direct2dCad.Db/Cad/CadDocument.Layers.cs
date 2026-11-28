namespace Direct2dCad.Db.Cad;

public sealed partial class CadDocument
{
    public LayerId CreateLayer(
        string name,
        CadColor color,
        CadLineWeight lineWeight,
        StyleId? defaultGraphicStyleId = null)
    {
        ValidateGraphicStyle(defaultGraphicStyleId, allowNull: true);
        ValidateUniqueLayerName(name);

        var layer = new CadLayer(
            _ids.NewLayerId(),
            name,
            color,
            lineWeight,
            defaultGraphicStyleId);

        AddLayerCore(layer);
        return layer.Id;
    }

    public void RestoreLayer(
        LayerId layerId,
        string name,
        CadColor color,
        CadLineWeight lineWeight,
        bool isVisible,
        bool isLocked,
        bool isFrozen,
        StyleId? defaultGraphicStyleId = null)
    {
        ValidateGraphicStyle(defaultGraphicStyleId, allowNull: true);
        ValidateUniqueLayerName(name, layerId);

        var layer = new CadLayer(
            layerId,
            name,
            color,
            lineWeight,
            defaultGraphicStyleId);
        layer.SetVisible(isVisible);
        layer.SetLocked(isLocked);
        layer.SetFrozen(isFrozen);

        AddLayerCore(layer);
    }

    public void RenameLayer(LayerId layerId, string name)
    {
        var layer = GetLayer(layerId);
        ValidateUniqueLayerName(name, layerId);
        layer.Rename(name);
    }

    public void SetLayerDefaultGraphicStyle(LayerId layerId, StyleId? styleId)
    {
        ValidateGraphicStyle(styleId, allowNull: true);
        GetLayer(layerId).SetDefaultGraphicStyleInternal(styleId);
    }

    public bool RemoveLayer(LayerId layerId)
    {
        if (!_layers.ContainsKey(layerId))
            return false;

        EnsureLayerCanBeRemoved(layerId);

        if (HasEntitiesOnLayer(layerId))
            throw new InvalidOperationException(
                $"Layer cannot be removed because it is used by one or more entities: {layerId}");

        _layers.Remove(layerId);
        return true;
    }

    /// <summary>
    /// Force-deletes a layer together with all entities on it.
    /// The default layer cannot be deleted; the Document must always keep at least one layer.
    /// </summary>
    public bool RemoveLayerAndDeleteEntities(LayerId layerId)
    {
        if (!_layers.ContainsKey(layerId))
            return false;

        EnsureLayerCanBeRemoved(layerId);

        if (_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
        {
            foreach (var entityId in entityIds)
            {
                if (_entities.TryGetValue(entityId, out var entity))
                    entity.Erase();
            }
        }

        _layers.Remove(layerId);
        return true;
    }

    /// <summary>
    /// Deletes a layer and moves its entities to the target layer.
    /// </summary>
    public bool RemoveLayerAndMoveEntities(LayerId layerId, LayerId targetLayerId)
    {
        if (!_layers.ContainsKey(layerId))
            return false;

        EnsureLayerCanBeRemoved(layerId);

        if (layerId.Equals(targetLayerId))
            throw new InvalidOperationException("Target layer cannot be the same as the layer being removed.");

        ValidateLayer(targetLayerId);

        if (_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
        {
            foreach (var entityId in entityIds.ToArray())
            {
                if (_entities.TryGetValue(entityId, out var entity))
                    ChangeEntityLayerCore(entity, targetLayerId);
            }
        }

        _layers.Remove(layerId);
        return true;
    }

    public bool HasEntitiesOnLayer(LayerId layerId)
    {
        if (!_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return false;

        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) && !entity.IsErased)
                return true;
        }

        return false;
    }

    public IReadOnlyList<EntityId> GetEntityIdsOnLayer(LayerId layerId)
    {
        if (!_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return [];

        var result = new List<EntityId>(entityIds.Count);
        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) && !entity.IsErased)
                result.Add(entityId);
        }

        return result;
    }

    public int GetEntityCountOnLayer(LayerId layerId)
    {
        if (!_entityIdsByLayer.TryGetValue(layerId, out var entityIds))
            return 0;

        var count = 0;
        foreach (var entityId in entityIds)
        {
            if (_entities.TryGetValue(entityId, out var entity) && !entity.IsErased)
                count++;
        }

        return count;
    }

    private void EnsureLayerCanBeRemoved(LayerId layerId)
    {
        if (_layers.Count <= 1)
            throw new InvalidOperationException("Document must contain at least one layer.");
    }

    public bool TryGetLayer(LayerId layerId, out CadLayer? layer) => _layers.TryGetValue(layerId, out layer);

    public CadLayer GetLayer(LayerId layerId)
    {
        if (!_layers.TryGetValue(layerId, out var layer))
            throw new KeyNotFoundException($"Layer does not exist: {layerId}");

        return layer;
    }

    internal void AddLayerCore(CadLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);

        if (_layers.ContainsKey(layer.Id))
            throw new InvalidOperationException($"Layer already exists: {layer.Id}");

        ValidateUniqueLayerName(layer.Name, layer.Id);
        ValidateGraphicStyle(layer.DefaultGraphicStyleId, allowNull: true);
        _layers.Add(layer.Id, layer);
        _ids.RegisterExisting(layer.Id);
    }

    // Loading starts from a new document, which always has the default layer. A drawing may
    // have deleted it; drop it before the saved layers are added (one may reuse its name).
    internal void RemoveDefaultLayerForStorage()
    {
        if (_entityIdsByLayer.TryGetValue(LayerId.Default, out var entityIds) && entityIds.Count > 0)
            throw new InvalidOperationException("The default layer can only be dropped before entities are loaded.");
        _layers.Remove(LayerId.Default);
    }
}
