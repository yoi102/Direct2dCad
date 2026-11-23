using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class EditCurvesCommandTests
{
    [Fact]
    public void SplitReportsDeletedSourceAndCreatedPiecesAndUndoReversesThem()
    {
        var document = CadDocument.Create("Split");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var command = new EditCurvesCommand("Break", CadCurveEditing.Break(line, new CadPointD(4, 0)));

        var executed = command.Execute(document);

        Assert.True(line.IsErased);
        Assert.Equal(2, command.ResultEntityIds.Count);
        Assert.Equal(CadEntityChangeKind.Deleted, Kind(executed, line.Id) & (CadEntityChangeKind.Deleted | CadEntityChangeKind.Created));
        Assert.All(command.ResultEntityIds, id => Assert.True(Kind(executed, id).HasFlag(CadEntityChangeKind.Created)));

        var undone = command.Undo(document);
        Assert.False(line.IsErased);
        Assert.All(command.ResultEntityIds, id => Assert.True(document.GetEntity(id).IsErased));
        Assert.True(Kind(undone, line.Id).HasFlag(CadEntityChangeKind.Created));
        Assert.All(command.ResultEntityIds, id => Assert.True(Kind(undone, id).HasFlag(CadEntityChangeKind.Deleted)));

        command.Execute(document);
        Assert.True(line.IsErased);
        Assert.All(command.ResultEntityIds, id => Assert.False(document.GetEntity(id).IsErased));
        var pieces = command.ResultEntityIds.Select(id => (CadLine)document.GetEntity(id)).ToArray();
        Assert.Equal(new CadPointD(4, 0), pieces[0].End);
        Assert.Equal(new CadPointD(4, 0), pieces[1].Start);
    }

    [Fact]
    public void InPlaceEditKeepsTheIdentityAndReportsGeometryChanges()
    {
        var document = CadDocument.Create("In place");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var boundary = document.AddLine(new CadPointD(15, -5), new CadPointD(15, 5));
        var command = new EditCurvesCommand("Extend", CadCurveEditing.Extend(line, [boundary], new CadPointD(9, 0)));

        var executed = command.Execute(document);
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, Kind(executed, line.Id) & ~CadEntityChangeKind.Rotation);
        Assert.Equal(new CadPointD(15, 0), line.End);

        var undone = command.Undo(document);
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, Kind(undone, line.Id) & ~CadEntityChangeKind.Rotation);
        Assert.Equal(new CadPointD(10, 0), line.End);
        Assert.False(line.IsErased);
    }

    [Fact]
    public void BreakingAnArcEndModifiesTheArcInPlace()
    {
        var document = CadDocument.Create("Arc");
        var arc = document.AddArc(CadPointD.Origin, 5, 0, Math.PI);
        var command = new EditCurvesCommand("Break", CadCurveEditing.Break(arc, arc.StartPoint, new CadPointD(0, 5)));

        command.Execute(document);

        Assert.Equal(arc.Id, Assert.Single(command.ResultEntityIds));
        Assert.False(arc.IsErased);
        Assert.Equal(Math.PI / 2, arc.StartAngleRadians, 9);
        Assert.Equal(Math.PI / 2, arc.SweepAngleRadians, 9);
        command.Undo(document);
        Assert.Equal(0, arc.StartAngleRadians, 9);
        Assert.Equal(Math.PI, arc.SweepAngleRadians, 9);
    }

    [Fact]
    public void BreakingAPolylineEndModifiesThePolylineInPlace()
    {
        var document = CadDocument.Create("Polyline");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);
        var command = new EditCurvesCommand("Break", CadCurveEditing.Break(polyline, new CadPointD(0, 0), new CadPointD(3, 0)));

        command.Execute(document);

        Assert.Equal(polyline.Id, Assert.Single(command.ResultEntityIds));
        Assert.Equal(new CadPointD[] { new(3, 0), new(10, 0), new(10, 10) }, polyline.Points);
        Assert.False(polyline.Closed);
        command.Undo(document);
        Assert.Equal(new CadPointD[] { new(0, 0), new(10, 0), new(10, 10) }, polyline.Points);
    }

    [Fact]
    public void CreatedCurvesCopyTheSourceAppearanceLayerAndOwner()
    {
        var document = CadDocument.Create("Appearance");
        var layer = document.CreateLayer("Curves", CadColor.Green, CadLineWeight.Default);
        var style = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var source = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0), layer, style, "Edge");
        var stroke = new CadStrokeStyle(CadStrokeCap.Round, CadStrokeCap.Round, CadStrokeCap.Flat, CadStrokeDashStyle.Dash, CadStrokeLineJoin.Round);
        source.SetLineWeightState(new CadLineWeight(0.35), false);
        source.SetColorSource(CadColorSource.Explicit);
        source.SetStrokeStyle(stroke);
        source.SetZIndex(4);
        source.SetVisible(false);
        var block = document.CreateBlockDefinition("Owner", CadPointD.Origin);
        document.MoveEntityToBlock(source.Id, block);
        var command = new EditCurvesCommand("Offset", CadCurveEditing.Offset(source, 2, new CadPointD(5, 5)));

        command.Execute(document);

        var copy = Assert.IsType<CadLine>(document.GetEntity(Assert.Single(command.ResultEntityIds)));
        Assert.Equal(layer, copy.LayerId);
        Assert.Equal(style, copy.GraphicStyleId);
        Assert.Equal("Edge", copy.Name);
        Assert.Equal(block, copy.OwnerBlockId);
        Assert.Equal(new CadLineWeight(0.35), copy.LineWeight);
        Assert.False(copy.UseLayerLineWeight);
        Assert.Equal(CadColorSource.Explicit, copy.ColorSource);
        Assert.Equal(stroke, copy.StrokeStyle);
        Assert.Equal(4, copy.ZIndex);
        Assert.False(copy.IsVisible);
    }

    [Fact]
    public void OpenResultsDropTheFillAndFullCirclesBecomeCircles()
    {
        var document = CadDocument.Create("Fill");
        var fill = document.CreateSolidFillStyle("Blue", CadColor.Blue);
        var open = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)], fillStyleId: fill);
        var offset = new EditCurvesCommand("Offset", CadCurveEditing.Offset(open, 1, new CadPointD(5, 5)));

        offset.Execute(document);

        var copy = Assert.IsType<CadPolyline>(document.GetEntity(Assert.Single(offset.ResultEntityIds)));
        Assert.Null(copy.FillStyleId);

        var circle = document.AddCircle(CadPointD.Origin, 5, fillStyleId: fill);
        var ring = new EditCurvesCommand("Offset", CadCurveEditing.Offset(circle, 1, new CadPointD(10, 0)));
        ring.Execute(document);
        var outer = Assert.IsType<CadCircle>(document.GetEntity(Assert.Single(ring.ResultEntityIds)));
        Assert.Equal(6, outer.Radius, 9);
        Assert.Equal(fill, outer.FillStyleId);
    }

    [Fact]
    public void LockedSourcesAreRejectedWithoutCreatingAnything()
    {
        var document = CadDocument.Create("Locked");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var plan = CadCurveEditing.Break(line, new CadPointD(4, 0));
        line.SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => new EditCurvesCommand("Break", plan).Execute(document));

        Assert.Single(document.Entities);
        Assert.False(line.IsErased);

        line.SetLocked(false);
        var layer = document.CreateLayer("Frozen", CadColor.Green, CadLineWeight.Default);
        var other = document.AddLine(new CadPointD(0, 1), new CadPointD(10, 1), layer);
        var otherPlan = CadCurveEditing.Offset(other, 1, new CadPointD(5, 5));
        document.GetLayer(layer).SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new EditCurvesCommand("Offset", otherPlan).Execute(document));
        Assert.Equal(2, document.Entities.Count);
    }

    [Fact]
    public void InvalidPlannedShapesAreRejectedBeforeAnyChange()
    {
        var document = CadDocument.Create("Invalid");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var degenerate = new CadCurveShape([CadPlanarPrimitive.Line(new CadPointD(1, 1), new CadPointD(1, 1))]);
        var plan = new CadCurveEditPlan([new CadCurveReplacement(line.Id, [degenerate])], []);

        Assert.Throws<InvalidOperationException>(() => new EditCurvesCommand("Bad", plan).Execute(document));

        Assert.Equal(new CadPointD(10, 0), line.End);
        Assert.Single(document.Entities);
    }

    private static CadEntityChangeKind Kind(CadDocumentChangeSet changes, EntityId id) =>
        Assert.Single(changes.EntityChanges, change => change.EntityId == id).Kind;
}
