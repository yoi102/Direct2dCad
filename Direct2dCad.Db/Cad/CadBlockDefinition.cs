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

    internal bool RemoveEntity(EntityId entityId)
    {
        if (!_entityIdSet.Remove(entityId))
            return false;
        return _entityIds.Remove(entityId);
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
