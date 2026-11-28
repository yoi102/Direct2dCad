using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

public sealed class RotateEntitiesCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly CadPointD _pivot;
    private readonly double _angleRadians;
    // Rotating back by -angle drifts a little on every undo/redo; undo restores this instead.
    private CadEntityGeometrySnapshot? _before;

    public RotateEntitiesCommand(IEnumerable<EntityId> entityIds, CadPointD pivot, double angleRadians)
    {
        _entityIds = RequireIds(entityIds);
        _pivot = pivot;
        _angleRadians = double.IsFinite(angleRadians)
            ? angleRadians
            : throw new ArgumentOutOfRangeException(nameof(angleRadians));
    }

    public string Name => "Rotate Entities";

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        Validate(document);
        var before = CadEntityGeometrySnapshot.Capture(document, _entityIds);
        try
        {
            foreach (var id in _entityIds)
                CadEntityTransform.Rotate(document.GetEntity(id), _pivot, _angleRadians);
        }
        catch
        {
            before.Restore(document, _entityIds);
            throw;
        }

        _before = before.Compact(document, _entityIds, default);
        return ChangeSet(document);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        if (_before is null)
            return CadDocumentChangeSet.Empty;

        _before.Restore(document, _entityIds);
        return ChangeSet(document);
    }

    private CadDocumentChangeSet ChangeSet(CadDocument document)
    {
        return CadCommandGeometryChanges.Resolve(document, _entityIds,
            CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation);
    }

    private void Validate(CadDocument document)
    {
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        foreach (var id in _entityIds)
            CadEntityTransform.ValidateRotation(document.GetEntity(id), _angleRadians);
        CadTransformFiniteGuard.EnsureRotation(Name, _entityIds.Select(document.GetEntity), _pivot, _angleRadians);
    }

    private static EntityId[] RequireIds(IEnumerable<EntityId> entityIds)
    {
        var ids = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        return ids.Length > 0 ? ids : throw new ArgumentException("At least one entity is required.", nameof(entityIds));
    }
}

public sealed class ScaleEntitiesCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private CadEntityGeometrySnapshot? _before;
    private readonly CadPointD _pivot;
    private readonly double _factor;

    public ScaleEntitiesCommand(IEnumerable<EntityId> entityIds, CadPointD pivot, double factor)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
        _pivot = pivot;
        _factor = double.IsFinite(factor) && factor > 0
            ? factor
            : throw new ArgumentOutOfRangeException(nameof(factor), "Scale factor must be greater than zero.");
    }

    public string Name => "Scale Entities";

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        Validate(document, _factor);
        // Preparation validates every target without touching the live database. The plan's two
        // detached copies per entity are only needed until it is applied; undo keeps a compact snapshot.
        var geometry = CadScaleGeometryPlan.Create(document, _entityIds, _pivot, _factor);
        var before = CadEntityGeometrySnapshot.Capture(document, _entityIds);
        geometry.Apply(document, undo: false);
        _before = before.Compact(document, _entityIds, default);
        return ChangeSet(document);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        _before?.Restore(document, _entityIds);
        return ChangeSet(document);
    }

    private void Validate(CadDocument document, double factor)
    {
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        foreach (var id in _entityIds)
            CadEntityTransform.ValidateUniformScale(document.GetEntity(id), factor);
        CadTransformFiniteGuard.EnsureScale(Name, _entityIds.Select(document.GetEntity), _pivot, factor);
    }

    private CadDocumentChangeSet ChangeSet(CadDocument document)
    {
        return CadCommandGeometryChanges.Resolve(document, _entityIds, CadEntityChangeKind.Geometry);
    }
}

public sealed class MirrorEntitiesCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly CadPointD _axisPoint;
    private readonly double _axisAngleRadians;
    // Mirroring again is not bit-exact in floating point; undo restores this instead.
    private CadEntityGeometrySnapshot? _before;

    public MirrorEntitiesCommand(IEnumerable<EntityId> entityIds, CadPointD axisPoint, double axisAngleRadians)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
        _axisPoint = axisPoint;
        _axisAngleRadians = double.IsFinite(axisAngleRadians)
            ? axisAngleRadians
            : throw new ArgumentOutOfRangeException(nameof(axisAngleRadians));
    }

    public string Name => "Mirror Entities";

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        Validate(document);
        var before = CadEntityGeometrySnapshot.Capture(document, _entityIds);
        try
        {
            Apply(document);
        }
        catch
        {
            before.Restore(document, _entityIds);
            throw;
        }

        _before = before.Compact(document, _entityIds, default);
        return ChangeSet(document);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        if (_before is null)
            return CadDocumentChangeSet.Empty;

        _before.Restore(document, _entityIds);
        return ChangeSet(document);
    }

    private void Validate(CadDocument document)
    {
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        foreach (var id in _entityIds)
            CadEntityTransform.ValidateMirror(document.GetEntity(id), _axisAngleRadians);
        CadTransformFiniteGuard.EnsureMirror(Name, _entityIds.Select(document.GetEntity), _axisPoint, _axisAngleRadians);
    }

    private void Apply(CadDocument document)
    {
        foreach (var id in _entityIds)
            CadEntityTransform.Mirror(document.GetEntity(id), _axisPoint, _axisAngleRadians);
    }

    private CadDocumentChangeSet ChangeSet(CadDocument document)
    {
        return CadCommandGeometryChanges.Resolve(document, _entityIds,
            CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation);
    }
}
