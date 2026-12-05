using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

public sealed class ArrayEntitiesCommand : ICadCommand
{
    private readonly EntityId[] _ids;
    private readonly List<(CadVectorD Delta, double Angle)> _placements = [];
    private readonly List<ICadCommand> _executed = [];
    private readonly CadPointD _center;
    public string Name { get; }
    public IReadOnlyList<EntityId> CreatedEntityIds { get; private set; } = [];
    public ArrayEntitiesCommand(IEnumerable<EntityId> ids, int rows, int columns, double spacingX, double spacingY)
    {
        _ids = ids.Distinct().ToArray();
        Name = "Rectangular Array";
        ValidateCount(rows, columns, _ids.Length);
        if (!double.IsFinite(spacingX)
            || !double.IsFinite(spacingY)
            || columns > 1 && Math.Abs(spacingX) <= CadGeometryTolerance.Absolute
            || rows > 1 && Math.Abs(spacingY) <= CadGeometryTolerance.Absolute)
            throw new ArgumentOutOfRangeException(nameof(spacingX));
        for (var row = 0; row < rows; row++)
        {
            for (var col = 0; col < columns; col++)
            {
                if (row != 0 || col != 0)
                {
                    var delta = new CadVectorD(col * spacingX, row * spacingY);
                    if (!double.IsFinite(delta.X) || !double.IsFinite(delta.Y))
                        throw new ArgumentOutOfRangeException(nameof(spacingX));
                    _placements.Add((delta, 0));
                }
            }
        }
    }
    public ArrayEntitiesCommand(IEnumerable<EntityId> ids, CadPointD center, int count, double sweepRadians, bool rotateCopies = true)
    {
        _ids = ids.Distinct().ToArray();
        _center = center;
        Name = "Polar Array";
        ValidateCount(1, count, _ids.Length);
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y))
            throw new ArgumentOutOfRangeException(nameof(center));
        if (!double.IsFinite(sweepRadians) || Math.Abs(sweepRadians) <= 1e-10 || Math.Abs(sweepRadians) > Math.PI * 2 + 1e-10)
            throw new ArgumentOutOfRangeException(nameof(sweepRadians));
        var full = Math.Abs(Math.Abs(sweepRadians) - Math.PI * 2) < 1e-10;
        for (var i = 1; i < count; i++)
            _placements.Add((default, sweepRadians * i / (full ? count : count - 1)));
        RotateCopies = rotateCopies;
    }
    private bool RotateCopies { get; } = true;
    private static void ValidateCount(int rows, int cols, int entities)
    {
        if (rows < 1 || cols < 1 || rows > 1000 || cols > 1000 || entities == 0 || (long)rows * cols * entities > 10000 || rows * cols < 2)
            throw new ArgumentOutOfRangeException(nameof(rows), "Array requires 2 or more placements and at most 10000 total entities.");
    }
    public CadDocumentChangeSet Execute(CadDocument document)
    {
        var owner = document.GetEntity(_ids[0]).OwnerBlockId;
        foreach (var id in _ids)
        {
            var e = document.GetEntity(id);
            CadEntityAccessPolicy.EnsureEditable(document, e);
            if (e.OwnerBlockId != owner)
                throw new InvalidOperationException("Array entities must share an owner space.");
            if (Name == "Polar Array" && RotateCopies)
            {
                foreach (var placement in _placements)
                    CadEntityTransform.ValidateRotation(e, placement.Angle);
            }
        }
        if (_executed.Count > 0)
        {
            var completed = new List<ICadCommand>();
            var changeSets = new List<CadDocumentChangeSet>(_executed.Count);
            try
            {
                foreach (var command in _executed)
                {
                    changeSets.Add(command.Execute(document));
                    completed.Add(command);
                }
                return CadDocumentChangeSet.Combine(changeSets);
            }
            catch
            {
                foreach (var command in completed.AsEnumerable().Reverse())
                    command.Undo(document);
                throw;
            }
        }
        EnsurePlacementsFinite(document);
        var ids = new List<EntityId>();
        var changeSetsNew = new List<CadDocumentChangeSet>(_placements.Count * 2);
        var existingBlocks = document.Blocks.Keys.ToHashSet();
        try
        {
            foreach (var placement in _placements)
            {
                var duplicate = new DuplicateEntitiesCommand(_ids, placement.Delta, owner);
                changeSetsNew.Add(duplicate.Execute(document));
                _executed.Add(duplicate);
                ids.AddRange(duplicate.CreatedEntityIds);
                if (duplicate.CreatedEntityIds.Count != _ids.Length)
                    throw new NotSupportedException("Every selected entity must support copying for an array.");
                if (Name == "Polar Array")
                {
                    ICadCommand transform;
                    if (RotateCopies)
                        transform = new RotateEntitiesCommand(duplicate.CreatedEntityIds, _center, placement.Angle);
                    else
                    {
                        var bounds = _ids.Aggregate(CadRectD.Empty, (b, id) => b.Union(document.GetEntity(id).Bounds));
                        var moved = CadMatrixD.CreateRotation(placement.Angle, _center).TransformPoint(bounds.Center);
                        transform = new MoveEntitiesCommand(duplicate.CreatedEntityIds, moved - bounds.Center);
                    }
                    changeSetsNew.Add(transform.Execute(document));
                    _executed.Add(transform);
                }
            }
            CreatedEntityIds = ids;
            return CadDocumentChangeSet.Combine(changeSetsNew);
        }
        catch
        {
            foreach (var command in _executed.AsEnumerable().Reverse())
                command.Undo(document);
            foreach (var id in ids)
            {
                if (document.Entities.ContainsKey(id))
                    document.RemoveEntity(id);
            }
            foreach (var id in document.Blocks.Keys.Where(id => !existingBlocks.Contains(id)).ToArray())
                document.RemoveBlockDefinition(id);
            _executed.Clear();
            CreatedEntityIds = [];
            throw;
        }
    }
    /// <summary>Refuses the whole array before any copy is made when a placement would leave the finite range.</summary>
    private void EnsurePlacementsFinite(CadDocument document)
    {
        var entities = _ids.Select(document.GetEntity).ToArray();
        // Rectangular copies move along a grid; checking the 4 extreme corners covers every placement even if an entity starts past CoordinateLimit.
        if (Name != "Polar Array")
        {
            var minX = _placements.Min(placement => placement.Delta.X);
            var maxX = _placements.Max(placement => placement.Delta.X);
            var minY = _placements.Min(placement => placement.Delta.Y);
            var maxY = _placements.Max(placement => placement.Delta.Y);
            var corners = new HashSet<CadVectorD>
            {
                new(minX, minY), new(minX, maxY), new(maxX, minY), new(maxX, maxY)
            };
            foreach (var delta in corners)
                CadTransformFiniteGuard.EnsureTranslation(Name, entities, delta);
            return;
        }
        var bounds = entities.Aggregate(CadRectD.Empty, (b, e) => b.Union(e.Bounds));
        foreach (var placement in _placements)
        {
            if (RotateCopies)
                CadTransformFiniteGuard.EnsureRotation(Name, entities, _center, placement.Angle);
            else
                CadTransformFiniteGuard.EnsureTranslation(
                    Name, entities, CadMatrixD.CreateRotation(placement.Angle, _center).TransformPoint(bounds.Center) - bounds.Center);
        }
    }
    public CadDocumentChangeSet Undo(CadDocument document)
    {
        var changeSets = new List<CadDocumentChangeSet>(_executed.Count);
        // Each turned copy of a hatched or gradient-filled entity has a fill style of its own. The styles nothing
        // uses any more are found once for all copies, not once per copy.
        using (CadGradientFillTransform.DeferCleanup(document))
        {
            for (var i = _executed.Count - 1; i >= 0; i--)
                changeSets.Add(_executed[i].Undo(document));
        }
        return CadDocumentChangeSet.Combine(changeSets);
    }
}
