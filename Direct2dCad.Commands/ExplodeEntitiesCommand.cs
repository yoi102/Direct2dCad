using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

/// <summary>
/// Explodes block references, polylines, rectangles, composite paths, and regions into their
/// constituent entities in a single undoable operation.
/// </summary>
public sealed class ExplodeEntitiesCommand : ICadCommand
{
    private readonly EntityId[] _entityIds;
    private readonly List<EntityId> _explodedIds = [];
    private readonly List<EntityId> _createdDirectIds = [];
    private readonly List<PasteEntitiesCommand> _blockPastes = [];
    private bool _executed;

    public ExplodeEntitiesCommand(IEnumerable<EntityId> entityIds)
    {
        _entityIds = entityIds?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(entityIds));
        if (_entityIds.Length == 0)
            throw new ArgumentException("At least one entity is required.", nameof(entityIds));
    }

    public string Name => "Explode Entities";

    public IReadOnlyList<EntityId> ExplodedEntityIds => _explodedIds;

    public IReadOnlyList<EntityId> CreatedEntityIds { get; private set; } = [];

    public static bool CanExplode(CadEntity entity) =>
        entity is CadBlockReference or CadPolyline or CadRectangle or CadCompositePath or CadRegion;

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_executed)
            return Redo(document);

        var targets = new List<CadEntity>(_entityIds.Length);
        foreach (var id in _entityIds)
        {
            var entity = document.GetEntity(id);
            if (entity.IsErased || !CanExplode(entity))
                continue;
            CadEntityAccessPolicy.EnsureEditable(document, entity);
            CadEntityAccessPolicy.EnsureCanAddToLayer(document, entity.LayerId);
            targets.Add(entity);
        }

        if (targets.Count == 0)
            throw new InvalidOperationException("No explodable entities were selected.");

        var allCreated = new List<EntityId>();
        // Combined once at the end: combining per reference copied every earlier change each time, which grew with the
        // square of the reference count (8,000 references took 16 s and allocated 36 GB).
        var changes = new List<CadDocumentChangeSet>();
        try
        {
            foreach (var entity in targets)
            {
                if (entity is CadBlockReference reference)
                {
                    var pasteChange = ExplodeBlockReference(document, reference, allCreated);
                    if (pasteChange is not null)
                        changes.Add(pasteChange);
                    reference.Erase();
                    _explodedIds.Add(reference.Id);
                }
                else
                {
                    ExplodeCurveEntity(document, entity, allCreated);
                    entity.Erase();
                    _explodedIds.Add(entity.Id);
                }
            }

            CreatedEntityIds = allCreated.ToArray();
            _executed = true;
            return CadDocumentChangeSet.Combine([.. changes, BuildChangeSet(document, undo: false)]);
        }
        catch
        {
            foreach (var id in _explodedIds)
                document.GetEntity(id).Restore();
            for (var i = _blockPastes.Count - 1; i >= 0; i--)
            {
                // Undo only erases the copies, and erased entities are still saved: a failed explode records no
                // history, so nothing may stay behind (an OLE copy would keep its whole payload in the file).
                _blockPastes[i].Undo(document);
                foreach (var id in _blockPastes[i].CreatedEntityIds)
                    document.PurgeErasedEntity(id);
            }
            for (var i = _createdDirectIds.Count - 1; i >= 0; i--)
                document.RemoveEntity(_createdDirectIds[i]);
            _explodedIds.Clear();
            _createdDirectIds.Clear();
            _blockPastes.Clear();
            CreatedEntityIds = [];
            document.RefreshBlockReferenceBounds();
            throw;
        }
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!_executed)
            return CadDocumentChangeSet.Empty;

        var changes = new List<CadDocumentChangeSet>(_blockPastes.Count + 1);
        for (var i = _blockPastes.Count - 1; i >= 0; i--)
            changes.Add(_blockPastes[i].Undo(document));
        foreach (var id in _createdDirectIds)
            document.GetEntity(id).Erase();
        foreach (var id in _explodedIds)
            document.GetEntity(id).Restore();

        return CadDocumentChangeSet.Combine([.. changes, BuildChangeSet(document, undo: true)]);
    }

    private CadDocumentChangeSet Redo(CadDocument document)
    {
        var changes = new List<CadDocumentChangeSet>(_blockPastes.Count + 1);
        foreach (var paste in _blockPastes)
            changes.Add(paste.Execute(document));
        foreach (var id in _createdDirectIds)
            document.GetEntity(id).Restore();
        foreach (var id in _explodedIds)
            document.GetEntity(id).Erase();

        return CadDocumentChangeSet.Combine([.. changes, BuildChangeSet(document, undo: false)]);
    }

    private CadDocumentChangeSet? ExplodeBlockReference(
        CadDocument document,
        CadBlockReference reference,
        List<EntityId> allCreated)
    {
        var definition = document.GetBlock(reference.DefinitionBlockId);
        var childIds = definition.EntityIds
            .Where(id => document.TryGetEntity(id, out var child) && child is { IsErased: false })
            .ToArray();
        if (childIds.Length == 0)
            return null;

        var scaleX = reference.ScaleX;
        var scaleY = reference.ScaleY;
        var absX = Math.Abs(scaleX);
        var absY = Math.Abs(scaleY);
        var isUniform = Math.Abs(absX - absY) <= 1e-6 * Math.Max(1.0, Math.Max(absX, absY));
        if (!isUniform)
            throw new NotSupportedException($"Cannot explode non-uniformly scaled block '{definition.Name}'.");
        // Mirrored on one axis, the block draws text, images and OLE objects reversed. Those entities have no mirrored
        // form: mirroring one turns it half a turn instead, upside down, so exploding would change the drawing.
        if ((scaleX < 0) != (scaleY < 0) &&
            childIds.Select(document.GetEntity).FirstOrDefault(IsUnmirrorable) is { } unmirrorable)
        {
            throw new NotSupportedException(
                $"Cannot explode mirrored block '{definition.Name}': it contains {DescribeUnmirrorable(unmirrorable)}, which cannot be mirrored.");
        }

        var snapshot = CadClipboardSnapshotFactory.Create(document, childIds);
        if (snapshot is null)
            return null;

        var paste = new PasteEntitiesCommand(
            snapshot,
            CadVectorD.Zero,
            targetLayerId: null,
            ownerBlockId: reference.OwnerBlockId);
        var pasteChanges = paste.Execute(document);
        _blockPastes.Add(paste);

        var baseOffset = new CadVectorD(-definition.BasePoint.X, -definition.BasePoint.Y);
        var posOffset = new CadVectorD(reference.Position.X, reference.Position.Y);
        var canInheritReferenceLayer = !reference.LayerId.Equals(LayerId.Default) &&
                                       CadEntityAccessPolicy.CanAddToLayer(document, reference.LayerId);

        foreach (var createdId in paste.CreatedEntityIds)
        {
            var child = document.GetEntity(createdId);
            if (!baseOffset.NearEquals(CadVectorD.Zero))
                CadEntityTransform.Translate(child, baseOffset);
            if (Math.Abs(absX - 1.0) > 1e-9)
                CadEntityTransform.UniformScale(child, CadPointD.Origin, absX);
            if (scaleX < 0)
                CadEntityTransform.Mirror(child, CadPointD.Origin, Math.PI * 0.5);
            if (scaleY < 0)
                CadEntityTransform.Mirror(child, CadPointD.Origin, 0);
            if (Math.Abs(reference.RotationRadians) > 1e-12)
                CadEntityTransform.Rotate(child, CadPointD.Origin, reference.RotationRadians);
            if (!posOffset.NearEquals(CadVectorD.Zero))
                CadEntityTransform.Translate(child, posOffset);

            if (canInheritReferenceLayer && child.LayerId.Equals(LayerId.Default))
                document.ChangeEntityLayer(child.Id, reference.LayerId);

            if (child.ColorSource == CadColorSource.ByBlock)
            {
                child.SetColorSource(reference.ColorSource);
                if (reference.ColorSource == CadColorSource.Explicit && reference.GraphicStyleId is { } refStyleId)
                    child.SetGraphicStyleId(refStyleId);
            }

            allCreated.Add(createdId);
        }

        return pasteChanges;
    }

    private static bool IsUnmirrorable(CadEntity entity) =>
        entity is CadText or CadShapeText or CadImage or CadOleObject;

    private static string DescribeUnmirrorable(CadEntity entity) => entity switch
    {
        CadImage => "an image",
        CadOleObject => "an OLE object",
        _ => "text"
    };

    private void ExplodeCurveEntity(CadDocument document, CadEntity source, List<EntityId> allCreated)
    {
        var primitives = CadPlanarCurves.GetExplodablePrimitives(source);
        if (primitives.Count == 0)
            throw new InvalidOperationException($"Entity contains no segments to explode: {source.Id}");

        var styleId = source.GetGraphicStyleId();
        foreach (var primitive in primitives)
        {
            CadEntity created;
            if (primitive.IsLine)
            {
                if (primitive.Start.DistanceTo(primitive.End) <= CadGeometryTolerance.Absolute)
                    continue;
                created = document.AddLine(primitive.Start, primitive.End, source.LayerId, styleId, source.Name);
            }
            else if (primitive.IsEllipse)
            {
                if (Math.Abs(primitive.Sweep) >= Math.PI * 2 - 1e-9)
                {
                    var ellipse = document.AddEllipse(primitive.Center, primitive.RadiusX, primitive.RadiusY, source.LayerId, styleId, null, source.Name);
                    if (Math.Abs(primitive.Rotation) > 1e-12)
                        ellipse.SetRotation(primitive.Rotation);
                    created = ellipse;
                }
                else
                {
                    var ellipseArc = document.AddEllipseArc(primitive.Center, primitive.RadiusX, primitive.RadiusY, primitive.StartAngle, primitive.Sweep, source.LayerId, styleId, source.Name);
                    if (Math.Abs(primitive.Rotation) > 1e-12)
                        ellipseArc.SetRotation(primitive.Rotation);
                    created = ellipseArc;
                }
            }
            else if (Math.Abs(primitive.Sweep) >= Math.PI * 2 - 1e-9)
            {
                created = document.AddCircle(primitive.Center, primitive.Radius, source.LayerId, styleId, null, source.Name);
            }
            else
            {
                created = document.AddArc(primitive.Center, primitive.Radius, primitive.StartAngle, primitive.Sweep, source.LayerId, styleId, source.Name);
            }

            if (!source.OwnerBlockId.Equals(BlockId.ModelSpace))
                document.MoveEntityToBlock(created.Id, source.OwnerBlockId);

            created.SetLineWeightState(source.LineWeight, source.UseLayerLineWeight);
            created.SetColorSource(source.ColorSource);
            created.SetStrokeStyle(source.StrokeStyle);
            created.SetZIndex(source.ZIndex);
            created.SetVisible(source.IsVisible);
            _createdDirectIds.Add(created.Id);
            allCreated.Add(created.Id);
        }

        if (_createdDirectIds.Count == 0 && _blockPastes.Count == 0)
            throw new InvalidOperationException($"Entity contains no explodable geometry: {source.Id}");
    }

    private CadDocumentChangeSet BuildChangeSet(CadDocument document, bool undo)
    {
        var changes = new List<CadEntityChange>(_explodedIds.Count + _createdDirectIds.Count);
        var sourceKind = undo ? CadEntityChangeKind.Created | CadEntityChangeKind.Visibility : CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility;
        var createdKind = undo ? CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility : CadEntityChangeKind.Created | CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance;
        foreach (var id in _explodedIds)
            changes.Add(new CadEntityChange(id, sourceKind));
        foreach (var id in _createdDirectIds)
            changes.Add(new CadEntityChange(id, createdKind));
        return CadCommandGeometryChanges.Resolve(document, changes);
    }
}
