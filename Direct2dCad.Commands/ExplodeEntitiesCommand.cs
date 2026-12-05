using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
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
    // Styles, hatch patterns and line types made so exploded children keep their look. Undo removes them and redo adds
    // the same instances back, so their ids stay valid for the children and for later commands.
    private readonly List<CadStyle> _createdStyles = [];
    private readonly List<CadHatchPatternDefinition> _createdHatchPatterns = [];
    private readonly List<CadLineTypeDefinition> _createdLineTypes = [];
    // The pieces of each exploded entity, in the order they were created at the end of their owner's draw order.
    private readonly List<Placement> _placements = [];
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

    public static bool CanExplode(CadEntity entity) => entity switch
    {
        CadBlockReference or CadPolyline or CadRectangle or CadRegion => true,
        CadCompositePath path => !path.Segments.OfType<CadCompositeSplineSegment>().Any(),
        _ => false
    };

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
        var appearance = new ExplodeBlockAppearance(document, _createdStyles, _createdHatchPatterns, _createdLineTypes);
        try
        {
            foreach (var entity in targets)
            {
                var firstCreated = allCreated.Count;
                if (entity is CadBlockReference reference)
                {
                    var pasteChange = ExplodeBlockReference(document, reference, allCreated, appearance);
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

                if (allCreated.Count > firstCreated)
                {
                    _placements.Add(new Placement(
                        entity.OwnerBlockId,
                        entity.Id,
                        allCreated.GetRange(firstCreated, allCreated.Count - firstCreated)));
                }
            }

            PlacePieces(document);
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
            // Only the removed copies used these, and only the removed styles the line types.
            for (var i = _createdStyles.Count - 1; i >= 0; i--)
                document.RemoveStyleCore(_createdStyles[i].Id);
            for (var i = _createdHatchPatterns.Count - 1; i >= 0; i--)
                document.RemoveHatchPatternCore(_createdHatchPatterns[i].Id);
            for (var i = _createdLineTypes.Count - 1; i >= 0; i--)
                document.RemoveLineTypeCore(_createdLineTypes[i].Id);
            _explodedIds.Clear();
            _createdDirectIds.Clear();
            _blockPastes.Clear();
            _placements.Clear();
            _createdStyles.Clear();
            _createdHatchPatterns.Clear();
            _createdLineTypes.Clear();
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

        // The erased pieces go back to the end of the draw order, where they were created: earlier commands recorded
        // draw-order positions (Create Block puts entities back at theirs) that pieces left in the middle would shift.
        foreach (var group in _placements.GroupBy(placement => placement.OwnerBlockId))
            document.MoveEntitiesToEnd(group.Key, group.SelectMany(placement => placement.Pieces).ToArray());

        // Erased children that still use them wait for a redo, which adds them back first. What is still used is
        // found in one pass per table: asking per style scans every entity, and per line type every style (5,000
        // references at distinct scales made 20,000 styles and 15,000 line types, and undo took 12 s).
        if (_createdStyles.Count > 0)
        {
            var stylesInUse = document.GetLiveStyleIdsInUse();
            for (var i = _createdStyles.Count - 1; i >= 0; i--)
            {
                var styleId = _createdStyles[i].Id;
                if (document.Styles.ContainsKey(styleId) && !stylesInUse.Contains(styleId))
                    document.RemoveStyleCore(styleId);
            }
        }
        if (_createdHatchPatterns.Count > 0)
        {
            var patternsInUse = document.GetHatchPatternIdsInUse();
            for (var i = _createdHatchPatterns.Count - 1; i >= 0; i--)
            {
                var patternId = _createdHatchPatterns[i].Id;
                if (document.HatchPatterns.ContainsKey(patternId) && !patternsInUse.Contains(patternId))
                    document.RemoveHatchPatternCore(patternId);
            }
        }
        // Only styles use line types; one a kept style still uses stays with it.
        if (_createdLineTypes.Count > 0)
        {
            var lineTypesInUse = document.GetLineTypeIdsInUse();
            for (var i = _createdLineTypes.Count - 1; i >= 0; i--)
            {
                var lineTypeId = _createdLineTypes[i].Id;
                if (document.LineTypes.ContainsKey(lineTypeId) && !lineTypesInUse.Contains(lineTypeId))
                    document.RemoveLineTypeCore(lineTypeId);
            }
        }

        return CadDocumentChangeSet.Combine([.. changes, BuildChangeSet(document, undo: true)]);
    }

    private CadDocumentChangeSet Redo(CadDocument document)
    {
        // Their names are checked once for all of them, not each against every line type.
        document.AddLineTypesCore(_createdLineTypes.Where(lineType => !document.LineTypes.ContainsKey(lineType.Id)).ToArray());
        foreach (var pattern in _createdHatchPatterns)
        {
            if (!document.HatchPatterns.ContainsKey(pattern.Id))
                document.AddHatchPatternCore(pattern);
        }
        foreach (var style in _createdStyles)
        {
            if (!document.Styles.ContainsKey(style.Id))
                document.AddStyleCore(style);
        }

        var changes = new List<CadDocumentChangeSet>(_blockPastes.Count + 1);
        foreach (var paste in _blockPastes)
            changes.Add(paste.Execute(document));
        foreach (var id in _createdDirectIds)
            document.GetEntity(id).Restore();
        foreach (var id in _explodedIds)
            document.GetEntity(id).Erase();
        PlacePieces(document);

        return CadDocumentChangeSet.Combine([.. changes, BuildChangeSet(document, undo: false)]);
    }

    // The pieces are created on top of everything; they belong where the exploded entity was drawn. One pass per block.
    private void PlacePieces(CadDocument document)
    {
        foreach (var group in _placements.GroupBy(placement => placement.OwnerBlockId))
        {
            document.PlaceEntitiesAfter(
                group.Key,
                group.ToDictionary(placement => placement.AnchorId, placement => placement.Pieces));
        }
    }

    private CadDocumentChangeSet? ExplodeBlockReference(
        CadDocument document,
        CadBlockReference reference,
        List<EntityId> allCreated,
        ExplodeBlockAppearance appearance)
    {
        var definition = document.GetBlock(reference.DefinitionBlockId);
        // In the order the block draws them (layer priority, z-index, then position), so that order survives when
        // they all take the reference's place.
        var priorities = document.DocumentSettings.LayerDrawingPriority;
        var children = definition.EntityIds
            .Select(id => document.TryGetEntity(id, out var child) ? child : null)
            .Where(child => child is { IsErased: false })
            .Select(child => child!)
            .OrderBy(child => priorities.GetPriority(child.LayerId))
            .ThenBy(child => child.ZIndex)
            .ToArray();
        if (children.Length == 0)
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
        // Dimensions are let through: their text is laid out readable whatever the transform, as after MIRROR or after
        // exploding a turned block, and their measured geometry mirrors exactly.
        if ((scaleX < 0) != (scaleY < 0) && children.FirstOrDefault(IsUnmirrorable) is { } unmirrorable)
        {
            throw new NotSupportedException(
                $"Cannot explode mirrored block '{definition.Name}': it contains {DescribeUnmirrorable(unmirrorable)}, which cannot be mirrored.");
        }
        // Mirroring on both axes is a 180-degree rotation, which OLE objects cannot represent.
        if (scaleX < 0 && scaleY < 0 && children.Any(static child => child is CadOleObject))
        {
            throw new NotSupportedException(
                $"Cannot explode rotated block '{definition.Name}': it contains an OLE object, which cannot be rotated.");
        }

        var canInheritReferenceLayer = !reference.LayerId.Equals(LayerId.Default) &&
                                       CadEntityAccessPolicy.CanAddToLayer(document, reference.LayerId);
        foreach (var child in children)
        {
            var resolvedLayerId = canInheritReferenceLayer && child.LayerId.Equals(LayerId.Default)
                ? reference.LayerId
                : child.LayerId;
            CadEntityAccessPolicy.EnsureCanAddToLayer(document, resolvedLayerId);
        }

        var snapshot = CadClipboardSnapshotFactory.Create(document, children.Select(child => child.Id));
        if (snapshot is null)
            return null;

        var paste = new PasteEntitiesCommand(
            snapshot,
            CadVectorD.Zero,
            targetLayerId: null,
            ownerBlockId: reference.OwnerBlockId,
            validateResolvedLayers: false);
        var pasteChanges = paste.Execute(document);
        _blockPastes.Add(paste);

        var placement = CadBlockPlacement.Of(definition, reference);
        var baseOffset = new CadVectorD(-definition.BasePoint.X, -definition.BasePoint.Y);
        var posOffset = new CadVectorD(reference.Position.X, reference.Position.Y);
        var hasLinearTransform = Math.Abs(absX - 1.0) > 1e-9 ||
                                 scaleX < 0 ||
                                 scaleY < 0 ||
                                 Math.Abs(reference.RotationRadians) > 1e-12;
        var (referenceStyle, ownerStyle) = appearance.ResolveStyles(reference);

        if (hasLinearTransform)
        {
            foreach (var createdId in paste.CreatedEntityIds)
            {
                if (document.GetEntity(createdId) is CadDimension dimension)
                    dimension.RefreshAssociation(document);
            }
        }

        foreach (var createdId in paste.CreatedEntityIds)
        {
            var child = document.GetEntity(createdId);
            var fill = appearance.CaptureFill(child);
            var drawn = appearance.CaptureColor(child, referenceStyle);

            if (child is CadDimension dimension && hasLinearTransform)
            {
                if (!baseOffset.NearEquals(CadVectorD.Zero))
                {
                    var d = dimension.Definition;
                    dimension.SetDefinition(d with
                    {
                        Placement = d.Placement + baseOffset,
                        Anchors = d.Anchors.Select(a => a with { Point = a.Point + baseOffset }).ToArray()
                    });
                }
            }
            else if (!baseOffset.NearEquals(CadVectorD.Zero))
            {
                CadEntityTransform.Translate(child, baseOffset);
            }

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

            if (fill is { } fillFrame)
                appearance.TransformFill(child, fillFrame, placement);

            // The block drew all of them in the reference's slot; its z-index keeps them there.
            child.SetZIndex(reference.ZIndex);

            if (canInheritReferenceLayer && child.LayerId.Equals(LayerId.Default))
                document.ChangeEntityLayer(child.Id, reference.LayerId);

            appearance.ResolveStroke(child, drawn, ownerStyle, placement.UniformScale);

            allCreated.Add(createdId);
        }

        if (!hasLinearTransform)
        {
            foreach (var createdId in paste.CreatedEntityIds)
            {
                if (document.GetEntity(createdId) is CadDimension dimension)
                    dimension.RefreshAssociation(document);
            }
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

        var createdBefore = _createdDirectIds.Count;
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

        // Per entity: an earlier target's pieces must not let a degenerate curve vanish with nothing in its place.
        if (_createdDirectIds.Count == createdBefore)
            throw new InvalidOperationException($"Entity contains no explodable geometry: {source.Id}");
    }

    private CadDocumentChangeSet BuildChangeSet(CadDocument document, bool undo)
    {
        var changes = new List<CadEntityChange>(_explodedIds.Count + _createdDirectIds.Count);
        var sourceKind = undo ? CadEntityChangeKind.Created | CadEntityChangeKind.Visibility : CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility;
        var createdKind = undo
            ? CadEntityChangeKind.Deleted | CadEntityChangeKind.Visibility
            : CadEntityChangeKind.Created | CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance | CadEntityChangeKind.DrawOrder;
        foreach (var id in _explodedIds)
            changes.Add(new CadEntityChange(id, sourceKind));
        foreach (var id in _createdDirectIds)
            changes.Add(new CadEntityChange(id, createdKind));
        var result = CadCommandGeometryChanges.Resolve(document, changes);
        return _createdStyles.Count > 0 || _createdHatchPatterns.Count > 0 || _createdLineTypes.Count > 0
            ? result.WithTableChanges(CadDocumentTableChangeKind.Styles)
            : result;
    }

    private sealed record Placement(BlockId OwnerBlockId, EntityId AnchorId, IReadOnlyList<EntityId> Pieces);
}
