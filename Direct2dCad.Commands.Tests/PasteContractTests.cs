using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class PasteContractTests
{
    private static readonly CadVectorD Delta = new(12.5, -7.25);

    public static TheoryData<string> Kinds => new()
    {
        "Line", "Circle", "Ellipse", "EllipseArc", "Arc", "Rectangle", "Polyline", "Spline", "CompositePath", "Region",
        "Text", "ShapeText", "Image", "Ole", "BlockReference"
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void CrossDocumentPasteTranslatesEveryEntityTypeByTheDelta(string kind)
    {
        var source = CadDocument.Create("Source");
        var entity = Create(source, kind);
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, [entity.Id]));
        var target = CadDocument.Create("Target");
        var command = new PasteEntitiesCommand(snapshot, Delta);

        command.Execute(target);

        var pasted = target.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(entity.GetType(), pasted.GetType());
        var expected = entity.Bounds.Translate(Delta);
        Assert.True(expected.NearEquals(pasted.Bounds, 1e-9), $"{kind}: expected {expected.MinX},{expected.MinY}..{expected.MaxX},{expected.MaxY} got {pasted.Bounds.MinX},{pasted.Bounds.MinY}..{pasted.Bounds.MaxX},{pasted.Bounds.MaxY}");
    }

    [Fact]
    public void PastedEntitiesKeepTheirDisplayState()
    {
        var source = CadDocument.Create("Source");
        var line = source.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var stroke = new CadStrokeStyle(CadStrokeCap.Round, CadStrokeCap.Square, CadStrokeCap.Flat, CadStrokeDashStyle.Dot, CadStrokeLineJoin.Bevel);
        line.SetLineWeightState(new CadLineWeight(0.35), false);
        line.SetColorSource(CadColorSource.Explicit);
        line.SetVisible(false);
        line.SetLocked(true);
        line.SetStrokeStyle(stroke);
        line.SetZIndex(6);
        var snapshot = CadClipboardSnapshotFactory.Create(source, [line.Id])!;
        var target = CadDocument.Create("Target");
        var command = new PasteEntitiesCommand(snapshot, Delta);

        command.Execute(target);

        var copy = target.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(new CadLineWeight(0.35), copy.LineWeight);
        Assert.False(copy.UseLayerLineWeight);
        Assert.Equal(CadColorSource.Explicit, copy.ColorSource);
        Assert.False(copy.IsVisible);
        Assert.True(copy.IsLocked);
        Assert.Equal(stroke, copy.StrokeStyle);
        Assert.Equal(6, copy.ZIndex);
    }

    [Fact]
    public void PasteIntoALockedTargetLayerFailsWithoutAddingEntities()
    {
        var source = CadDocument.Create("Source");
        var line = source.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var snapshot = CadClipboardSnapshotFactory.Create(source, [line.Id])!;
        var target = CadDocument.Create("Target");
        var locked = target.CreateLayer("Locked", CadColor.Green, CadLineWeight.Default);
        target.GetLayer(locked).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => new PasteEntitiesCommand(snapshot, Delta, locked).Execute(target));

        Assert.Empty(target.Entities);
    }

    [Fact]
    public void PasteCreatesMissingLayersWithTheirStateAndUndoRemovesThem()
    {
        var source = CadDocument.Create("Source");
        var walls = source.CreateLayer("Walls", CadColor.Blue, new CadLineWeight(0.5));
        var layer = source.GetLayer(walls);
        layer.SetVisible(false);
        layer.SetLocked(true);
        layer.SetFrozen(true);
        var line = source.AddLine(new CadPointD(0, 0), new CadPointD(10, 0), walls);
        var snapshot = CadClipboardSnapshotFactory.Create(source, [line.Id])!;
        var target = CadDocument.Create("Target");
        var command = new PasteEntitiesCommand(snapshot, Delta);

        var executed = command.Execute(target);

        var pasted = target.GetEntity(Assert.Single(command.CreatedEntityIds));
        var created = target.GetLayer(pasted.LayerId);
        Assert.Equal("Walls", created.Name);
        Assert.Equal(CadColor.Blue, created.Color);
        Assert.False(created.IsVisible);
        Assert.True(created.IsLocked);
        Assert.True(created.IsFrozen);
        Assert.True(executed.TableChanges.HasFlag(CadDocumentTableChangeKind.LayerMetadata));
        Assert.False(executed.TableChanges.HasFlag(CadDocumentTableChangeKind.Styles));

        var undone = command.Undo(target);
        Assert.False(target.Layers.ContainsKey(created.Id));
        Assert.True(pasted.IsErased);
        Assert.True(undone.TableChanges.HasFlag(CadDocumentTableChangeKind.LayerMetadata));

        command.Execute(target);
        Assert.Same(created, target.GetLayer(pasted.LayerId));
        Assert.False(pasted.IsErased);
    }

    [Fact]
    public void PasteReusesAnExistingLayerWithTheSameNameAndDoesNotRemoveItOnUndo()
    {
        var source = CadDocument.Create("Source");
        var walls = source.CreateLayer("Walls", CadColor.Blue, new CadLineWeight(0.5));
        var line = source.AddLine(new CadPointD(0, 0), new CadPointD(10, 0), walls);
        var snapshot = CadClipboardSnapshotFactory.Create(source, [line.Id])!;
        var target = CadDocument.Create("Target");
        var existing = target.CreateLayer("WALLS", CadColor.Red, CadLineWeight.Default);
        var command = new PasteEntitiesCommand(snapshot, Delta);

        var executed = command.Execute(target);

        Assert.Equal(existing, target.GetEntity(Assert.Single(command.CreatedEntityIds)).LayerId);
        Assert.Equal(CadDocumentTableChangeKind.None, executed.TableChanges);
        command.Undo(target);
        Assert.True(target.Layers.ContainsKey(existing));
    }

    [Fact]
    public void PasteUndoKeepsACreatedLayerThatNewContentNowUses()
    {
        var source = CadDocument.Create("Source");
        var walls = source.CreateLayer("Walls", CadColor.Blue, new CadLineWeight(0.5));
        var line = source.AddLine(new CadPointD(0, 0), new CadPointD(10, 0), walls);
        var snapshot = CadClipboardSnapshotFactory.Create(source, [line.Id])!;
        var target = CadDocument.Create("Target");
        var command = new PasteEntitiesCommand(snapshot, Delta);
        command.Execute(target);
        var createdLayer = target.GetEntity(command.CreatedEntityIds[0]).LayerId;
        target.AddLine(new CadPointD(0, 5), new CadPointD(5, 5), createdLayer);

        command.Undo(target);

        Assert.True(target.Layers.ContainsKey(createdLayer));
    }

    [Fact]
    public void PasteMatchesGraphicStylesByLooksAndRenamesConflictingOnes()
    {
        var source = CadDocument.Create("Source");
        var sourceStyle = source.CreateGraphicStyle("Pen", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var line = source.AddLine(new CadPointD(0, 0), new CadPointD(10, 0), graphicStyleId: sourceStyle);
        var snapshot = CadClipboardSnapshotFactory.Create(source, [line.Id])!;

        var sameLooks = CadDocument.Create("Same looks");
        sameLooks.CreateGraphicStyle("Other", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var named = sameLooks.CreateGraphicStyle("Pen", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var reuse = new PasteEntitiesCommand(snapshot, Delta);
        var reused = reuse.Execute(sameLooks);
        Assert.Equal(named, ((CadLine)sameLooks.GetEntity(reuse.CreatedEntityIds[0])).GraphicStyleId);
        Assert.False(reused.TableChanges.HasFlag(CadDocumentTableChangeKind.Styles));

        var conflict = CadDocument.Create("Conflict");
        conflict.CreateGraphicStyle("Pen", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var stylesBefore = conflict.Styles.Keys.ToArray();
        var create = new PasteEntitiesCommand(snapshot, Delta);
        var created = create.Execute(conflict);
        var pastedStyle = (CadGraphicStyle)conflict.Styles[((CadLine)conflict.GetEntity(create.CreatedEntityIds[0])).GraphicStyleId!.Value];
        Assert.Equal("Pen 2", pastedStyle.Name);
        Assert.Equal(CadColor.Blue, pastedStyle.StrokeColor);
        Assert.True(created.TableChanges.HasFlag(CadDocumentTableChangeKind.Styles));

        create.Undo(conflict);
        Assert.Equal(stylesBefore, conflict.Styles.Keys);
    }

    [Fact]
    public void SameDocumentPasteKeepsTheOriginalStyleAndLayer()
    {
        var document = CadDocument.Create("Same");
        var layer = document.CreateLayer("Walls", CadColor.Blue, new CadLineWeight(0.5));
        var style = document.CreateGraphicStyle("Pen", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        document.CreateGraphicStyle("Pen twin", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0), layer, style);
        var snapshot = CadClipboardSnapshotFactory.Create(document, [line.Id])!;
        var command = new PasteEntitiesCommand(snapshot, Delta);

        var executed = command.Execute(document);

        var copy = (CadLine)document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(style, copy.GraphicStyleId);
        Assert.Equal(layer, copy.LayerId);
        Assert.Equal(CadDocumentTableChangeKind.None, executed.TableChanges);
        Assert.True(Assert.Single(executed.EntityChanges).Kind.HasFlag(CadEntityChangeKind.Created));
        var undone = Assert.Single(command.Undo(document).EntityChanges);
        Assert.Equal(copy.Id, undone.EntityId);
        Assert.True(undone.Kind.HasFlag(CadEntityChangeKind.Deleted));
    }

    [Fact]
    public void RedoFailsLoudlyWhenAPastedEntityWasRemoved()
    {
        var source = CadDocument.Create("Source");
        var line = source.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var snapshot = CadClipboardSnapshotFactory.Create(source, [line.Id])!;
        var target = CadDocument.Create("Target");
        var command = new PasteEntitiesCommand(snapshot, Delta);
        command.Execute(target);
        var pasted = command.CreatedEntityIds[0];
        command.Undo(target);
        target.RemoveEntity(pasted);

        Assert.Throws<InvalidOperationException>(() => command.Execute(target));
        Assert.Empty(command.Undo(target).EntityChanges);
    }

    private static CadEntity Create(CadDocument document, string kind) => kind switch
    {
        "Line" => document.AddLine(new CadPointD(1, 2), new CadPointD(9, 5)),
        "Circle" => document.AddCircle(new CadPointD(5, 4), 2),
        "Ellipse" => document.AddEllipse(new CadPointD(5, 4), 4, 1.5),
        "EllipseArc" => document.AddEllipseArc(new CadPointD(5, 4), 4, 1.5, 0.2, 2.1),
        "Arc" => document.AddArc(new CadPointD(5, 4), 3, 0.3, 1.9),
        "Rectangle" => document.AddRectangle(CadRectD.FromLTRB(1, 2, 9, 5), 1, 0.5),
        "Polyline" => document.AddPolyline([new(1, 2), new(6, 3), new(4, 8)]),
        "Spline" => document.AddSpline([new(1, 2), new(6, 3), new(4, 8), new(9, 9)]),
        "CompositePath" => document.AddCompositePath(
            new CadPointD(1, 2),
            [
                new CadCompositeLineSegment(new CadPointD(8, 2)),
                new CadCompositeArcSegment(new CadPointD(8, 6), Math.PI / 2),
                new CadCompositeSplineSegment([new CadPointD(2, 9), new CadPointD(0, 12)])
            ]),
        "Region" => AddRegion(document),
        "Text" => document.AddText("Text", new CadPointD(2, 3), 2, rotationRadians: 0.1),
        "ShapeText" => document.AddShapeText("Shape", new CadPointD(2, 3), 2, rotationRadians: 0.1),
        "Image" => document.AddImage(CadRectD.FromLTRB(1, 2, 9, 5), 1, 1, 4, [1, 2, 3, 4]),
        "Ole" => document.AddOleObject(CadRectD.FromLTRB(1, 2, 9, 5), [1, 2, 3]),
        "BlockReference" => AddBlockReference(document),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static CadEntity AddRegion(CadDocument document)
    {
        var outer = document.AddCircle(new CadPointD(5, 4), 3);
        var inner = document.AddCircle(new CadPointD(6, 4), 1);
        var region = document.AddRegion(CadRegionBoolean.Compute([outer, inner], CadBooleanOperation.Difference));
        document.RemoveEntity(outer.Id);
        document.RemoveEntity(inner.Id);
        return region;
    }

    private static CadEntity AddBlockReference(CadDocument document)
    {
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var child = document.AddLine(CadPointD.Origin, new CadPointD(4, 1));
        document.MoveEntityToBlock(child.Id, blockId);
        return document.AddBlockReference(blockId, new CadPointD(2, 3), rotationRadians: 0.1, scaleX: 1.5, scaleY: 1.5);
    }
}
