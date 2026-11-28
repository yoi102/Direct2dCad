using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Cad;

public enum CadBlockKind
{
    SystemSpace,
    User,
    Library
}

public sealed class CadBlockDefinition : IEquatable<CadBlockDefinition>
{
    private readonly List<EntityId> _entityIds = new();
    private readonly HashSet<EntityId> _entityIdSet = [];

    public BlockId Id { get; }
    public string Name { get; private set; }
    public CadPointD BasePoint { get; private set; }
    public CadBlockKind Kind { get; }
    public bool IsReadOnly { get; private set; }
    public bool IsSystem => Kind == CadBlockKind.SystemSpace;
    public IReadOnlyList<EntityId> EntityIds => _entityIds;

    internal CadBlockDefinition(
        BlockId id,
        string name,
        CadPointD basePoint,
        CadBlockKind kind = CadBlockKind.User,
        bool isReadOnly = false)
    {
        Id = id;
        Name = GuardName(name);
        BasePoint = basePoint;
        Kind = kind;
        IsReadOnly = isReadOnly || kind == CadBlockKind.SystemSpace;
    }

    public void Rename(string name) => Name = GuardName(name);
    public void SetBasePoint(CadPointD basePoint) => BasePoint = basePoint;
    public void SetReadOnly(bool isReadOnly) => IsReadOnly = IsSystem || isReadOnly;

    internal void AddEntity(EntityId entityId)
    {
        if (_entityIdSet.Add(entityId))
            _entityIds.Add(entityId);
    }

    // Undo puts entities back at their old position so draw order is restored exactly.
    internal void InsertEntity(int index, EntityId entityId)
    {
        if (_entityIdSet.Add(entityId))
            _entityIds.Insert(Math.Clamp(index, 0, _entityIds.Count), entityId);
    }

    // Loading adds entities one entity type at a time; this puts them back in the saved
    // draw order. Ids the saved order does not mention keep their relative order at the end.
    internal void RestoreEntityOrder(IEnumerable<EntityId> savedOrder)
    {
        var ordered = new List<EntityId>(_entityIds.Count);
        var placed = new HashSet<EntityId>();
        foreach (var entityId in savedOrder)
        {
            if (_entityIdSet.Contains(entityId) && placed.Add(entityId))
                ordered.Add(entityId);
        }
        foreach (var entityId in _entityIds)
        {
            if (placed.Add(entityId))
                ordered.Add(entityId);
        }
        _entityIds.Clear();
        _entityIds.AddRange(ordered);
    }

    // Single removals are mostly of recent entities (paste into a block, drawing inside a block, rollback, DXF
    // import), which sit at the end of the draw order: search from there instead of shifting the whole list.
    internal bool RemoveEntity(EntityId entityId)
    {
        if (!_entityIdSet.Remove(entityId))
            return false;
        _entityIds.RemoveAt(_entityIds.LastIndexOf(entityId));
        return true;
    }

    /// <summary>Removes many entities in one pass over the draw order.</summary>
    internal void RemoveEntities(IReadOnlySet<EntityId> entityIds)
    {
        var removed = false;
        foreach (var entityId in entityIds)
            removed |= _entityIdSet.Remove(entityId);
        if (removed)
            _entityIds.RemoveAll(entityIds.Contains);
    }

    /// <summary>
    /// Same result as <see cref="AddEntity"/> (no indices) or <see cref="InsertEntity"/> called for each entity in
    /// turn. Strictly ascending indices are merged in one pass; anything else falls back to inserting one by one.
    /// </summary>
    internal void InsertEntities(IReadOnlyList<EntityId> entityIds, IReadOnlyList<int>? indices)
    {
        if (indices is null)
        {
            foreach (var entityId in entityIds)
                AddEntity(entityId);
            return;
        }

        for (var index = 0; index < indices.Count; index++)
        {
            if (indices[index] < 0 || (index > 0 && indices[index] <= indices[index - 1]))
            {
                for (var item = 0; item < entityIds.Count; item++)
                    InsertEntity(indices[item], entityIds[item]);
                return;
            }
        }

        // Each insert lands at its index because every earlier one went to a smaller index.
        var merged = new List<EntityId>(_entityIds.Count + entityIds.Count);
        var next = 0;
        for (var item = 0; item < entityIds.Count; item++)
        {
            if (!_entityIdSet.Add(entityIds[item]))
                continue;
            while (merged.Count < indices[item] && next < _entityIds.Count)
                merged.Add(_entityIds[next++]);
            merged.Add(entityIds[item]);
        }
        while (next < _entityIds.Count)
            merged.Add(_entityIds[next++]);
        _entityIds.Clear();
        _entityIds.AddRange(merged);
    }

    public bool Equals(CadBlockDefinition? other) => other is not null && Id.Equals(other.Id);
    public override bool Equals(object? obj) => obj is CadBlockDefinition other && Equals(other);
    public override int GetHashCode() => Id.GetHashCode();

    private static string GuardName(string name)
    {
        return string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Name cannot be empty.", nameof(name))
            : name.Trim();
    }
}
