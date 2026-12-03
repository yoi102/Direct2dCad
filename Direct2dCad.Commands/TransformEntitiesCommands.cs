using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

public sealed class RotateEntitiesCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly CadPointD _pivot;
    private readonly double _angleRadians;
    // Rotating back by -angle drifts a little on every undo/redo; undo restores this instead.
    private CadEntityGeometrySnapshot? _before;
    private CadGradientFillTransform? _fills;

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
        var fills = _fills ?? CadGradientFillTransform.Capture(document, _entityIds);
        try
        {
            foreach (var id in _entityIds)
                CadEntityTransform.Rotate(document.GetEntity(id), _pivot, _angleRadians);
            fills.Apply(document, CadMatrixD.CreateRotation(_angleRadians, _pivot));
        }
        catch
        {
            before.Restore(document, _entityIds);
            throw;
        }

        _fills = fills;
        _before = before.Compact(document, _entityIds, default);
        return ChangeSet(document);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        if (_before is null)
            return CadDocumentChangeSet.Empty;

        _before.Restore(document, _entityIds);
        _fills?.Undo(document);
        return ChangeSet(document);
    }

    private CadDocumentChangeSet ChangeSet(CadDocument document) =>
        CadGradientFillTransform.ResolveChanges(document, _entityIds,
            CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation, _fills);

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
    private CadGradientFillTransform? _fills;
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
        var fills = _fills ?? CadGradientFillTransform.Capture(document, _entityIds);
        geometry.Apply(document, undo: false);
        try
        {
            // A centre offset is a length: it grows with the shape.
            fills.Apply(document, CadMatrixD.CreateScale(_factor, _factor, _pivot));
        }
        catch
        {
            before.Restore(document, _entityIds);
            throw;
        }
        _fills = fills;
        _before = before.Compact(document, _entityIds, default);
        return ChangeSet(document);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        _before?.Restore(document, _entityIds);
        _fills?.Undo(document);
        return ChangeSet(document);
    }

    private void Validate(CadDocument document, double factor)
    {
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        foreach (var id in _entityIds)
            CadEntityTransform.ValidateUniformScale(document.GetEntity(id), factor);
        CadTransformFiniteGuard.EnsureScale(Name, _entityIds.Select(document.GetEntity), _pivot, factor);
    }

    private CadDocumentChangeSet ChangeSet(CadDocument document) =>
        CadGradientFillTransform.ResolveChanges(document, _entityIds, CadEntityChangeKind.Geometry, _fills);
}

public sealed class MirrorEntitiesCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly CadPointD _axisPoint;
    private readonly double _axisAngleRadians;
    private readonly bool _keepSource;
    private readonly BlockId _ownerBlockId;
    // Mirroring again is not bit-exact in floating point; undo restores this instead.
    private CadEntityGeometrySnapshot? _before;
    private PasteEntitiesCommand? _pasteCommand;
    private CadGradientFillTransform? _fills;

    public MirrorEntitiesCommand(
        IEnumerable<EntityId> entityIds,
        CadPointD axisPoint,
        double axisAngleRadians,
        bool keepSource = false,
        BlockId? ownerBlockId = null)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
        _axisPoint = axisPoint;
        _axisAngleRadians = double.IsFinite(axisAngleRadians)
            ? axisAngleRadians
            : throw new ArgumentOutOfRangeException(nameof(axisAngleRadians));
        _keepSource = keepSource;
        _ownerBlockId = ownerBlockId ?? BlockId.ModelSpace;
    }

    public string Name => "Mirror Entities";

    public IReadOnlyList<EntityId> CreatedEntityIds => _pasteCommand?.CreatedEntityIds ?? [];

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_keepSource)
            return ExecuteKeepSource(document);

        Validate(document);
        var before = CadEntityGeometrySnapshot.Capture(document, _entityIds);
        var fills = _fills ?? CadGradientFillTransform.Capture(document, _entityIds);
        try
        {
            Apply(document, _entityIds);
            fills.Apply(document, MirrorTransform());
        }
        catch
        {
            before.Restore(document, _entityIds);
            throw;
        }

        _fills = fills;
        _before = before.Compact(document, _entityIds, default);
        return ChangeSet(document, _entityIds);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_keepSource)
        {
            if (_pasteCommand is null)
                return CadDocumentChangeSet.Empty;
            // The copies go back to the source's fill before the paste erases them, which leaves the styles made for
            // them unused.
            _fills?.Undo(document);
            var pasteChanges = _pasteCommand.Undo(document);
            return _fills is { CreatedStyles: true } ? pasteChanges.WithTableChanges(CadDocumentTableChangeKind.Styles) : pasteChanges;
        }

        if (_before is null)
            return CadDocumentChangeSet.Empty;

        _before.Restore(document, _entityIds);
        _fills?.Undo(document);
        return ChangeSet(document, _entityIds);
    }

    private CadDocumentChangeSet ExecuteKeepSource(CadDocument document)
    {
        if (_pasteCommand is not null)
        {
            var redone = _pasteCommand.Execute(document);
            if (_fills is null)
                return redone;
            _fills.Apply(document, MirrorTransform());
            return CadDocumentChangeSet.Combine([redone, ChangeSet(document, _pasteCommand.CreatedEntityIds)]);
        }

        var liveSources = new List<CadEntity>(_entityIds.Length);
        foreach (var id in _entityIds)
        {
            var entity = document.GetEntity(id);
            if (entity.IsErased)
                throw new InvalidOperationException($"Entity is erased: {id}");
            CadEntityAccessPolicy.EnsureCanAddToLayer(document, entity.LayerId);
            CadEntityTransform.ValidateMirror(entity, _axisAngleRadians);
            liveSources.Add(entity);
        }
        CadTransformFiniteGuard.EnsureMirror(Name, liveSources, _axisPoint, _axisAngleRadians);

        var snapshot = CadClipboardSnapshotFactory.Create(document, _entityIds);
        if (snapshot is null)
            return CadDocumentChangeSet.Empty;

        var paste = new PasteEntitiesCommand(snapshot, CadVectorD.Zero, targetLayerId: null, ownerBlockId: _ownerBlockId);
        var pastedChanges = paste.Execute(document);
        try
        {
            var fills = CadGradientFillTransform.Capture(document, paste.CreatedEntityIds);
            Apply(document, paste.CreatedEntityIds);
            fills.Apply(document, MirrorTransform());
            _fills = fills;
        }
        catch
        {
            // Undo only erases the copies, and erased entities are still saved: a failed mirror records no history,
            // so nothing may stay behind (as in Explode).
            paste.Undo(document);
            foreach (var id in paste.CreatedEntityIds)
                document.PurgeErasedEntity(id);
            // Copies of block references refreshed the bounds of whatever references the block they went into.
            document.RefreshBlockReferenceBounds();
            throw;
        }

        _pasteCommand = paste;
        return CadDocumentChangeSet.Combine([pastedChanges, ChangeSet(document, paste.CreatedEntityIds)]);
    }

    private void Validate(CadDocument document)
    {
        CadCommandEntityAccess.EnsureEditable(document, _entityIds);
        foreach (var id in _entityIds)
            CadEntityTransform.ValidateMirror(document.GetEntity(id), _axisAngleRadians);
        CadTransformFiniteGuard.EnsureMirror(Name, _entityIds.Select(document.GetEntity), _axisPoint, _axisAngleRadians);
    }

    private void Apply(CadDocument document, IEnumerable<EntityId> ids)
    {
        foreach (var id in ids)
            CadEntityTransform.Mirror(document.GetEntity(id), _axisPoint, _axisAngleRadians);
    }

    // The reflection about the axis that CadEntityTransform.Mirror applies to points.
    private CadMatrixD MirrorTransform() =>
        CadMatrixD.CreateTranslation(-_axisPoint.X, -_axisPoint.Y) *
        CadMatrixD.CreateRotation(-_axisAngleRadians) *
        CadMatrixD.CreateScale(1, -1) *
        CadMatrixD.CreateRotation(_axisAngleRadians) *
        CadMatrixD.CreateTranslation(_axisPoint.X, _axisPoint.Y);

    private CadDocumentChangeSet ChangeSet(CadDocument document, IReadOnlyList<EntityId> ids) =>
        CadGradientFillTransform.ResolveChanges(document, ids, CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation, _fills);
}
