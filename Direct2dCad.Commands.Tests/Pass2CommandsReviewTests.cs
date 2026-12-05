using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class Pass2CommandsReviewTests
{
    [Fact]
    public void CornerFilletOnAsymmetricCrossing_KeepsSideOfIntersectionContainingPick()
    {
        var document = CadDocument.Create("Asymmetric corner");
        // Line A runs from x=0..100; Line B crosses at x=20. Clicking x=40 is closer to Start (0) than End (100),
        // but lies on the RIGHT side of the intersection (x > 20), so the right segment (20..100) must be kept.
        var lineA = document.AddLine(new CadPointD(0, 0), new CadPointD(100, 0));
        var lineB = document.AddLine(new CadPointD(20, -20), new CadPointD(20, 80));

        var plan = CadCurveEditing.Corner(
            lineA,
            lineB,
            new CadPointD(40, 0),
            new CadPointD(20, 40),
            size: 5,
            secondDistance: 5,
            fillet: true,
            trim: true);

        var replacedA = Assert.Single(plan.Replacements.Single(r => r.SourceId == lineA.Id).Shapes);
        var segA = Assert.Single(replacedA.Segments);
        Assert.True(segA.Start.NearEquals(new CadPointD(100, 0)) || segA.End.NearEquals(new CadPointD(100, 0)));
        Assert.True(segA.Start.NearEquals(new CadPointD(25, 0)) || segA.End.NearEquals(new CadPointD(25, 0)));
    }

    [Fact]
    public void OffsetCompositePath_RejectsCollapsedArcInsteadOfWrappingFullCircle()
    {
        var document = CadDocument.Create("Offset collapsed arc");
        // Open path: horizontal line -> tiny 20-degree arc (radius 5) -> angled line; large inward offset collapses arc.
        var path = document.AddCompositePath(
            new CadPointD(0, 0),
            [
                new CadCompositeLineSegment(new CadPointD(10, 0)),
                new CadCompositeArcSegment(new CadPointD(10, 5), Math.PI / 9),
                new CadCompositeLineSegment(new CadPointD(15, 20))
            ],
            closed: false);

        Assert.Throws<InvalidOperationException>(() =>
            CadCurveEditing.Offset(path, distance: 4.5, side: new CadPointD(5, 5)));
    }

    [Fact]
    public void FullCircleCadArc_IsTreatedAsClosedCurveByCurveEditing()
    {
        var document = CadDocument.Create("Full arc");
        var fullArc = document.AddArc(CadPointD.Origin, 10, 0, Math.PI * 2);

        var shape = CadCurveShape.From(fullArc);
        Assert.True(shape.Closed);
    }

    [Fact]
    public void DeleteLayerCommand_RejectsLockedLayerLockedEntityAndReadOnlyDocument()
    {
        var document = CadDocument.Create("Delete layer guard");
        var lockedLayerId = document.CreateLayer("Locked", CadColor.Red, CadLineWeight.Default);
        document.GetLayer(lockedLayerId).SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new DeleteLayerCommand(lockedLayerId).Execute(document));

        var withLockedEntityId = document.CreateLayer("HasLockedEntity", CadColor.Green, CadLineWeight.Default);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0), withLockedEntityId);
        line.SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new DeleteLayerCommand(withLockedEntityId).Execute(document));

        var unlockedLayerId = document.CreateLayer("Unlocked", CadColor.Blue, CadLineWeight.Default);
        document.SetCompatibilityReadOnly("Locked file.");
        Assert.Throws<InvalidOperationException>(() => new DeleteLayerCommand(unlockedLayerId).Execute(document));
    }

    [Fact]
    public void MatchPropertiesCommand_DoesNotAssignFillStyleToOpenPolyline()
    {
        var document = CadDocument.Create("Match fill");
        var fillId = document.CreateSolidFillStyle("Solid", CadColor.Blue);
        var source = document.AddCircle(CadPointD.Origin, 10, fillStyleId: fillId);
        var openPolyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)], false);

        new MatchPropertiesCommand(source.Id, [openPolyline.Id]).Execute(document);

        Assert.Null(openPolyline.FillStyleId);
    }

    [Fact]
    public void OpeningAClosedCurveThroughItsGeometryKeepsTheFillItShowsAgainWhenClosed()
    {
        // An open curve keeps its fill style and shows no fill (CadEntityStyles.GetEffectiveFillStyleId): unticking
        // Closed in the properties panel and ticking it again brings the fill back. Dropping the style on opening
        // lost it for good, short of undoing both steps.
        var document = CadDocument.Create("Open curves keep their fill style");
        var fillId = document.CreateSolidFillStyle("Solid", CadColor.Green);

        var poly = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)], true, fillStyleId: fillId);
        new SetPolylineGeometryCommand(poly.Id, [new(0, 0), new(10, 0), new(10, 10)], closed: false).Execute(document);
        Assert.Equal(fillId, poly.FillStyleId);
        Assert.Null(poly.GetEffectiveFillStyleId());
        new SetPolylineGeometryCommand(poly.Id, [new(0, 0), new(10, 0), new(10, 10)], closed: true).Execute(document);
        Assert.Equal(fillId, poly.GetEffectiveFillStyleId());

        var spline = document.AddSpline([new(0, 0), new(10, 0), new(5, 10)], closed: true, fillStyleId: fillId);
        new SetSplineGeometryCommand(spline.Id, [new(0, 0), new(10, 0), new(5, 10)], closed: false).Execute(document);
        Assert.Equal(fillId, spline.FillStyleId);
        Assert.Null(spline.GetEffectiveFillStyleId());
        new SetSplineGeometryCommand(spline.Id, [new(0, 0), new(10, 0), new(5, 10)], closed: true).Execute(document);
        Assert.Equal(fillId, spline.GetEffectiveFillStyleId());

        CadCompositePathSegment[] closedSegments =
            [new CadCompositeLineSegment(new(10, 0)), new CadCompositeLineSegment(new(10, 10)), new CadCompositeLineSegment(new(0, 0))];
        var path = document.AddCompositePath(new(0, 0), closedSegments, closed: true, fillStyleId: fillId);
        new SetCompositePathGeometryCommand(
            path.Id, new(0, 0), [new CadCompositeLineSegment(new(10, 0)), new CadCompositeLineSegment(new(10, 10))], closed: false).Execute(document);
        Assert.Equal(fillId, path.FillStyleId);
        Assert.Null(path.GetEffectiveFillStyleId());
        new SetCompositePathGeometryCommand(path.Id, new(0, 0), closedSegments, closed: true).Execute(document);
        Assert.Equal(fillId, path.GetEffectiveFillStyleId());
    }

    [Fact]
    public void DeleteLayoutCommand_DetachesNonDefaultPaperSpaceBlockAndUndoRestoresIt()
    {
        var document = CadDocument.Create("Delete layout");
        var layoutId = document.CreateLayout("Sheet2");
        var paperBlockId = document.GetLayout(layoutId).PaperSpaceBlockId;
        var paperLine = document.AddLine(CadPointD.Origin, new CadPointD(10, 10));
        document.MoveEntityToBlock(paperLine.Id, paperBlockId);

        var cmd = new DeleteLayoutCommand(layoutId);
        cmd.Execute(document);

        Assert.False(document.Blocks.ContainsKey(paperBlockId));
        Assert.False(document.Entities.ContainsKey(paperLine.Id));

        cmd.Undo(document);

        Assert.True(document.Blocks.ContainsKey(paperBlockId));
        Assert.True(document.Entities.ContainsKey(paperLine.Id));
        Assert.False(document.GetEntity(paperLine.Id).IsErased);
    }

    [Fact]
    public void SetBlockReferenceDefinitionCommand_EmitsBlockMetadataTableChange()
    {
        var document = CadDocument.Create("Swap block def");
        var b1 = document.CreateBlockDefinition("B1", CadPointD.Origin);
        var b2 = document.CreateBlockDefinition("B2", CadPointD.Origin);
        var reference = document.AddBlockReference(b1, CadPointD.Origin);

        var cmd = new SetBlockReferenceDefinitionCommand(reference.Id, b2);
        var changes = cmd.Execute(document);

        Assert.True((changes.TableChanges & CadDocumentTableChangeKind.BlockMetadata) != 0);
        Assert.Equal(b2, reference.DefinitionBlockId);
    }
}
