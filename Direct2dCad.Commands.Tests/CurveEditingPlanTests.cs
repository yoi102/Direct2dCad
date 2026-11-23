using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>Exact geometry of the pure curve-editing plans (offset, trim, extend, break, join, corner).</summary>
public sealed class CurveEditingPlanTests
{
    private const int Digits = 9;

    [Theory]
    [InlineData(5, -3, -2)]
    [InlineData(5, 3, 2)]
    public void OffsetLineMovesItToThePickedSide(double sideX, double sideY, double expectedY)
    {
        var document = CadDocument.Create("Offset");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));

        var plan = CadCurveEditing.Offset(line, 2, new CadPointD(sideX, sideY));

        Assert.Empty(plan.Replacements);
        var creation = Assert.Single(plan.Creations);
        Assert.Equal(line.Id, creation.StyleSourceId);
        AssertLine(Assert.Single(creation.Shape.Segments), new(0, expectedY), new(10, expectedY));
    }

    [Theory]
    [InlineData(0, Math.PI / 2, 10, 10, 7)]
    [InlineData(0, Math.PI / 2, 1, 1, 3)]
    [InlineData(Math.PI / 2, -Math.PI / 2, 10, 10, 7)]
    [InlineData(Math.PI / 2, -Math.PI / 2, 1, 1, 3)]
    public void OffsetArcChangesTheRadiusTowardThePickedSide(double start, double sweep, double sideX, double sideY, double expectedRadius)
    {
        var document = CadDocument.Create("Offset arc");
        var arc = document.AddArc(CadPointD.Origin, 5, start, sweep);

        var segment = Assert.Single(Assert.Single(CadCurveEditing.Offset(arc, 2, new CadPointD(sideX, sideY)).Creations).Shape.Segments);

        Assert.Equal(expectedRadius, segment.Radius, Digits);
        Assert.Equal(CadPointD.Origin, segment.Center);
        Assert.Equal(start, segment.StartAngle, Digits);
        Assert.Equal(sweep, segment.Sweep, Digits);
    }

    [Fact]
    public void OffsetRejectsInvalidDistancesAPickOnTheCurveAndCollapsingArcs()
    {
        var document = CadDocument.Create("Offset errors");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var arc = document.AddArc(CadPointD.Origin, 5, 0, Math.PI / 2);

        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Offset(line, 0, new CadPointD(5, 5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Offset(line, -1, new CadPointD(5, 5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Offset(line, double.NaN, new CadPointD(5, 5)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Offset(line, 1, new CadPointD(5, 0)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Offset(arc, 5, new CadPointD(1, 1)));
    }

    [Fact]
    public void OffsetOpenPolylineJoinsTheShiftedSegmentsAtTheirCorner()
    {
        var document = CadDocument.Create("Offset polyline");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);

        var shape = Assert.Single(CadCurveEditing.Offset(polyline, 1, new CadPointD(5, 5)).Creations).Shape;

        Assert.False(shape.Closed);
        Assert.Equal(2, shape.Segments.Count);
        AssertLine(shape.Segments[0], new(0, 1), new(9, 1));
        AssertLine(shape.Segments[1], new(9, 1), new(9, 10));
    }

    [Fact]
    public void OffsetClosedSquareOutwardGrowsEveryEdge()
    {
        var document = CadDocument.Create("Offset square");
        var square = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true);

        var shape = Assert.Single(CadCurveEditing.Offset(square, 1, new CadPointD(20, 5)).Creations).Shape;

        Assert.True(shape.Closed);
        Assert.Equal(4, shape.Segments.Count);
        AssertLine(shape.Segments[0], new(-1, -1), new(11, -1));
        AssertLine(shape.Segments[1], new(11, -1), new(11, 11));
        AssertLine(shape.Segments[2], new(11, 11), new(-1, 11));
        AssertLine(shape.Segments[3], new(-1, 11), new(-1, -1));
    }

    [Theory]
    [InlineData(8, 0, 4)]
    [InlineData(1, 4, 10)]
    public void TrimOpenLineKeepsTheSideAwayFromThePick(double pickX, double keptStart, double keptEnd)
    {
        var document = CadDocument.Create("Trim");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var boundary = document.AddLine(new CadPointD(4, -5), new CadPointD(4, 5));

        var plan = CadCurveEditing.Trim(line, [line, boundary], new CadPointD(pickX, 0.5));

        var replacement = Assert.Single(plan.Replacements);
        Assert.Equal(line.Id, replacement.SourceId);
        AssertLine(Assert.Single(Assert.Single(replacement.Shapes).Segments), new(keptStart, 0), new(keptEnd, 0));
        var removed = Assert.Single(Assert.Single(plan.PreviewGeometry!).Segments);
        Assert.Equal(pickX > 4 ? 4 : 0, removed.Start.X, Digits);
        Assert.Equal(pickX > 4 ? 10 : 4, removed.End.X, Digits);
    }

    [Fact]
    public void TrimPolylineRemovesTheBoundedSpanAcrossAVertex()
    {
        var document = CadDocument.Create("Trim polyline");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);
        var vertical = document.AddLine(new CadPointD(5, -5), new CadPointD(5, 5));
        var horizontal = document.AddLine(new CadPointD(5, 5), new CadPointD(15, 5));

        var plan = CadCurveEditing.Trim(polyline, [vertical, horizontal], new CadPointD(10, 1));

        var shapes = Assert.Single(plan.Replacements).Shapes;
        Assert.Equal(2, shapes.Count);
        AssertLine(Assert.Single(shapes[0].Segments), new(0, 0), new(5, 0));
        AssertLine(Assert.Single(shapes[1].Segments), new(10, 5), new(10, 10));
        var removed = Assert.Single(plan.PreviewGeometry!).Segments;
        Assert.Equal(2, removed.Count);
        AssertLine(removed[0], new(5, 0), new(10, 0));
        AssertLine(removed[1], new(10, 0), new(10, 5));
    }

    [Fact]
    public void TrimClosedSquareRemovesThePickedSpanBetweenTheTwoCuts()
    {
        var document = CadDocument.Create("Trim square");
        var square = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true);
        var cutter = document.AddLine(new CadPointD(-5, 3), new CadPointD(15, 3));

        var plan = CadCurveEditing.Trim(square, [cutter], new CadPointD(10.5, 7));

        var remaining = Assert.Single(Assert.Single(plan.Replacements).Shapes);
        Assert.False(remaining.Closed);
        Assert.Equal(3, remaining.Segments.Count);
        AssertLine(remaining.Segments[0], new(0, 3), new(0, 0));
        AssertLine(remaining.Segments[1], new(0, 0), new(10, 0));
        AssertLine(remaining.Segments[2], new(10, 0), new(10, 3));
        Assert.Equal(24, Assert.Single(plan.PreviewGeometry!).Segments.Sum(segment => segment.Length), Digits);
    }

    [Fact]
    public void TrimFailsWithoutAnInteriorCut()
    {
        var document = CadDocument.Create("Trim errors");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var atEnd = document.AddLine(new CadPointD(10, -5), new CadPointD(10, 5));
        var far = document.AddLine(new CadPointD(50, -5), new CadPointD(50, 5));
        var circle = document.AddCircle(CadPointD.Origin, 5);
        var tangent = document.AddLine(new CadPointD(-10, 5), new CadPointD(10, 5));

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Trim(line, [far], new CadPointD(5, 0)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Trim(line, [atEnd], new CadPointD(5, 0)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Trim(line, [line], new CadPointD(5, 0)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Trim(circle, [tangent], new CadPointD(0, -5)));
    }

    [Theory]
    [InlineData(1, -5, 10)]
    [InlineData(9, 0, 15)]
    public void ExtendLineReachesTheNearestBoundaryBeyondThePickedEnd(double pickX, double expectedStart, double expectedEnd)
    {
        var document = CadDocument.Create("Extend");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var boundaries = new CadEntity[]
        {
            document.AddLine(new CadPointD(-5, -5), new CadPointD(-5, 5)),
            document.AddLine(new CadPointD(-9, -5), new CadPointD(-9, 5)),
            document.AddLine(new CadPointD(20, -5), new CadPointD(20, 5)),
            document.AddLine(new CadPointD(15, -5), new CadPointD(15, 5)),
            document.AddLine(new CadPointD(5, -5), new CadPointD(5, 5)),
            line
        };

        var plan = CadCurveEditing.Extend(line, boundaries, new CadPointD(pickX, 0));

        AssertLine(Assert.Single(Assert.Single(Assert.Single(plan.Replacements).Shapes).Segments), new(expectedStart, 0), new(expectedEnd, 0));
        var added = Assert.Single(Assert.Single(plan.PreviewGeometry!).Segments);
        Assert.Equal(pickX < 5 ? -5 : 10, added.Start.X, Digits);
        Assert.Equal(pickX < 5 ? 0 : 15, added.End.X, Digits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExtendArcFollowsItsCircleToTheBoundary(bool pickStart)
    {
        var document = CadDocument.Create("Extend arc");
        var arc = document.AddArc(CadPointD.Origin, 5, Math.PI / 4, Math.PI / 4);
        var boundary = pickStart
            ? document.AddLine(new CadPointD(4, -10), new CadPointD(4, 10))
            : document.AddLine(new CadPointD(-3, -10), new CadPointD(-3, 10));
        var pick = pickStart ? arc.StartPoint : arc.EndPoint;

        var plan = CadCurveEditing.Extend(arc, [boundary], pick);

        var segment = Assert.Single(Assert.Single(Assert.Single(plan.Replacements).Shapes).Segments);
        Assert.Equal(5, segment.Radius, Digits);
        var target = pickStart ? new CadPointD(4, 3) : new CadPointD(-3, 4);
        var moved = pickStart ? segment.Start : segment.End;
        Assert.Equal(target.X, moved.X, Digits);
        Assert.Equal(target.Y, moved.Y, Digits);
        var kept = pickStart ? segment.End : segment.Start;
        var original = pickStart ? arc.EndPoint : arc.StartPoint;
        Assert.Equal(original.X, kept.X, Digits);
        Assert.Equal(original.Y, kept.Y, Digits);
        var added = Assert.Single(Assert.Single(plan.PreviewGeometry!).Segments);
        Assert.Equal(segment.Length - arc.Length, added.Length, Digits);
    }

    [Fact]
    public void ExtendRejectsClosedCurvesAndMissingBoundaries()
    {
        var document = CadDocument.Create("Extend errors");
        var circle = document.AddCircle(CadPointD.Origin, 5);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var behind = document.AddLine(new CadPointD(5, -5), new CadPointD(5, 5));
        var crossing = document.AddLine(new CadPointD(-1, -5), new CadPointD(-1, 5));

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Extend(circle, [line], new CadPointD(5, 0)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Extend(line, [behind], new CadPointD(9, 0)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Extend(line, [crossing, line], new CadPointD(9, 0)));
    }

    [Fact]
    public void BreakAtOnePointSplitsTheCurveThere()
    {
        var document = CadDocument.Create("Break");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));

        var shapes = Assert.Single(CadCurveEditing.Break(line, new CadPointD(4, 1)).Replacements).Shapes;

        Assert.Equal(2, shapes.Count);
        AssertLine(Assert.Single(shapes[0].Segments), new(0, 0), new(4, 0));
        AssertLine(Assert.Single(shapes[1].Segments), new(4, 0), new(10, 0));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Break(line, new CadPointD(0, 0)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Break(line, new CadPointD(12, 0)));
    }

    [Fact]
    public void BreakBetweenTwoPointsRemovesTheSpanInEitherPickOrder()
    {
        var document = CadDocument.Create("Break span");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));

        var shapes = Assert.Single(CadCurveEditing.Break(line, new CadPointD(6, 0), new CadPointD(2, 0)).Replacements).Shapes;

        Assert.Equal(2, shapes.Count);
        AssertLine(Assert.Single(shapes[0].Segments), new(0, 0), new(2, 0));
        AssertLine(Assert.Single(shapes[1].Segments), new(6, 0), new(10, 0));

        var tail = Assert.Single(Assert.Single(CadCurveEditing.Break(line, new CadPointD(0, 0), new CadPointD(3, 0)).Replacements).Shapes);
        AssertLine(Assert.Single(tail.Segments), new(3, 0), new(10, 0));
        var head = Assert.Single(Assert.Single(CadCurveEditing.Break(line, new CadPointD(7, 0), new CadPointD(10, 0)).Replacements).Shapes);
        AssertLine(Assert.Single(head.Segments), new(0, 0), new(7, 0));

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Break(line, new CadPointD(3, 0), new CadPointD(3, 1)));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Break(line, new CadPointD(0, 0), new CadPointD(10, 0)));
    }

    [Fact]
    public void BreakClosedCircleKeepsTheArcOutsideThePickedSpan()
    {
        var document = CadDocument.Create("Break circle");
        var circle = document.AddCircle(CadPointD.Origin, 5);

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Break(circle, new CadPointD(5, 0)));
        var shape = Assert.Single(Assert.Single(CadCurveEditing.Break(circle, new CadPointD(0, 5), new CadPointD(5, 0)).Replacements).Shapes);

        var arc = Assert.Single(shape.Segments);
        Assert.Equal(5 * 1.5 * Math.PI, arc.Length, Digits);
        Assert.Equal(0, arc.Start.X, Digits);
        Assert.Equal(5, arc.Start.Y, Digits);
        Assert.Equal(5, arc.End.X, Digits);
        Assert.Equal(0, arc.End.Y, Digits);
    }

    [Fact]
    public void JoinOrientsReversedAndPrependedPiecesIntoOneChain()
    {
        var document = CadDocument.Create("Join");
        var middle = document.AddLine(new CadPointD(10, 0), new CadPointD(20, 0));
        var reversedTail = document.AddLine(new CadPointD(30, 0), new CadPointD(20, 0));
        var head = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));

        var plan = CadCurveEditing.Join([middle, reversedTail, head]);

        Assert.Equal(new[] { middle.Id, reversedTail.Id, head.Id }, plan.Replacements.Select(replacement => replacement.SourceId));
        Assert.All(plan.Replacements, replacement => Assert.Empty(replacement.Shapes));
        var creation = Assert.Single(plan.Creations);
        Assert.Equal(middle.Id, creation.StyleSourceId);
        Assert.False(creation.Shape.Closed);
        Assert.Equal(3, creation.Shape.Segments.Count);
        AssertLine(creation.Shape.Segments[0], new(0, 0), new(10, 0));
        AssertLine(creation.Shape.Segments[1], new(10, 0), new(20, 0));
        AssertLine(creation.Shape.Segments[2], new(20, 0), new(30, 0));
    }

    [Fact]
    public void JoinReversesAPieceSharingTheStartPointAndDetectsClosure()
    {
        var document = CadDocument.Create("Join closed");
        var first = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var sharedStart = document.AddLine(new CadPointD(0, 0), new CadPointD(5, 8));
        var closing = document.AddLine(new CadPointD(10, 0), new CadPointD(5, 8));

        var shape = Assert.Single(CadCurveEditing.Join([first, sharedStart, closing]).Creations).Shape;

        Assert.True(shape.Closed);
        Assert.Equal(3, shape.Segments.Count);
        AssertLine(shape.Segments[0], new(5, 8), new(0, 0));
        AssertLine(shape.Segments[1], new(0, 0), new(10, 0));
        AssertLine(shape.Segments[2], new(10, 0), new(5, 8));
    }

    [Fact]
    public void JoinRejectsTooFewDisconnectedBranchingClosedOrMismatchedCurves()
    {
        var document = CadDocument.Create("Join errors");
        var layer = document.CreateLayer("Other", CadColor.Green, CadLineWeight.Default);
        var a = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var b = document.AddLine(new CadPointD(10, 0), new CadPointD(20, 0));
        var c = document.AddLine(new CadPointD(10, 0), new CadPointD(10, 10));
        var far = document.AddLine(new CadPointD(50, 0), new CadPointD(60, 0));
        var otherLayer = document.AddLine(new CadPointD(10, 0), new CadPointD(20, 5), layer);
        var hidden = document.AddLine(new CadPointD(10, 0), new CadPointD(20, 6));
        hidden.SetVisible(false);
        var circle = document.AddCircle(new CadPointD(15, 0), 5);

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Join([a]));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Join([a, far]));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Join([a, b, c]));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Join([a, otherLayer]));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Join([a, hidden]));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Join([a, circle]));
    }

    [Fact]
    public void ChamferBetweenLinesCutsEachLineByItsOwnDistance()
    {
        var document = CadDocument.Create("Chamfer");
        var a = document.AddLine(new CadPointD(20, 0), new CadPointD(0, 0));
        var b = document.AddLine(new CadPointD(0, 0), new CadPointD(0, 20));

        var plan = CadCurveEditing.Corner(a, b, new CadPointD(18, 0), new CadPointD(0, 18), 2, 3, fillet: false);

        AssertLine(Assert.Single(Assert.Single(plan.Creations).Shape.Segments), new(2, 0), new(0, 3));
        Assert.Equal(2, plan.Replacements.Count);
        Assert.Equal(a.Id, plan.Replacements[0].SourceId);
        AssertLine(Assert.Single(Assert.Single(plan.Replacements[0].Shapes).Segments), new(20, 0), new(2, 0));
        Assert.Equal(b.Id, plan.Replacements[1].SourceId);
        AssertLine(Assert.Single(Assert.Single(plan.Replacements[1].Shapes).Segments), new(0, 3), new(0, 20));
    }

    [Fact]
    public void FilletBetweenLinesCreatesTheTangentArcAndOptionallyKeepsTheLines()
    {
        var document = CadDocument.Create("Fillet");
        var a = document.AddLine(new CadPointD(0, 0), new CadPointD(20, 0));
        var b = document.AddLine(new CadPointD(0, 20), new CadPointD(0, 0));

        var plan = CadCurveEditing.Corner(a, b, new CadPointD(18, 0), new CadPointD(0, 18), 2, 99, fillet: true, trim: false);

        Assert.Empty(plan.Replacements);
        var arc = Assert.Single(Assert.Single(plan.Creations).Shape.Segments);
        Assert.Equal(2, arc.Radius, Digits);
        Assert.Equal(2, arc.Center.X, Digits);
        Assert.Equal(2, arc.Center.Y, Digits);
        Assert.Equal(-Math.PI / 2, arc.StartAngle, Digits);
        Assert.Equal(-Math.PI / 2, arc.Sweep, Digits);
        Assert.Equal(2, arc.Start.X, Digits);
        Assert.Equal(0, arc.Start.Y, Digits);
        Assert.Equal(0, arc.End.X, Digits);
        Assert.Equal(2, arc.End.Y, Digits);

        var trimmed = CadCurveEditing.Corner(a, b, new CadPointD(18, 0), new CadPointD(0, 18), 2, 99, fillet: true);
        AssertLine(Assert.Single(Assert.Single(trimmed.Replacements[0].Shapes).Segments), new(20, 0), new(2, 0));
        AssertLine(Assert.Single(Assert.Single(trimmed.Replacements[1].Shapes).Segments), new(0, 2), new(0, 20));
    }

    [Fact]
    public void FilletAtAnObtuseCornerUsesTheHalfAngleDistance()
    {
        var document = CadDocument.Create("Obtuse fillet");
        var a = document.AddLine(new CadPointD(0, 0), new CadPointD(20, 0));
        var b = document.AddLine(new CadPointD(0, 0), new CadPointD(-20, 20));

        var arc = Assert.Single(Assert.Single(CadCurveEditing.Corner(a, b, new CadPointD(18, 0), new CadPointD(-18, 18), 1, 1, true).Creations).Shape.Segments);

        // 135 degree corner: tangent distance = r / tan(67.5 deg), centre distance = r / sin(67.5 deg).
        var tangentDistance = 1 / Math.Tan(3 * Math.PI / 8);
        Assert.Equal(tangentDistance, arc.Start.X, Digits);
        Assert.Equal(0, arc.Start.Y, Digits);
        Assert.Equal(1, arc.Center.Y, Digits);
        Assert.Equal(1 / Math.Sin(3 * Math.PI / 8), arc.Center.DistanceTo(CadPointD.Origin), Digits);
        Assert.Equal(1, arc.Radius, Digits);
    }

    [Fact]
    public void LineCornerRejectsInvalidSizesParallelLinesAndOversizedCorners()
    {
        var document = CadDocument.Create("Corner errors");
        var a = document.AddLine(new CadPointD(0, 0), new CadPointD(20, 0));
        var b = document.AddLine(new CadPointD(0, 0), new CadPointD(0, 20));
        var parallel = document.AddLine(new CadPointD(0, 5), new CadPointD(20, 5));

        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Corner(a, b, new(18, 0), new(0, 18), 0, 1, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Corner(a, b, new(18, 0), new(0, 18), 1, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Corner(a, b, new(18, 0), new(0, 18), double.NaN, 1, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Corner(a, b, new(18, 0), new(0, 18), 1, double.PositiveInfinity, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(a, parallel, new(18, 0), new(18, 5), 1, 1, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(a, b, new(18, 0), new(0, 18), 20, 1, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(a, b, new(18, 0), new(0, 18), 1, 20, false));
    }

    [Fact]
    public void CurvedFilletWithoutTrimKeepsBothCurvesAndTouchesTheArc()
    {
        var document = CadDocument.Create("Curved fillet");
        var line = document.AddLine(new CadPointD(-20, 0), new CadPointD(20, 0));
        var arc = document.AddArc(new CadPointD(0, 5), 5, Math.PI, Math.PI);

        var plan = CadCurveEditing.Corner(line, arc, new CadPointD(15, 0), new CadPointD(5, 5), 2, 2, fillet: true, trim: false);

        Assert.Empty(plan.Replacements);
        var connector = Assert.Single(Assert.Single(plan.Creations).Shape.Segments);
        Assert.Equal(2, connector.Center.Y, Digits);
        Assert.Equal(7, connector.Center.DistanceTo(new CadPointD(0, 5)), Digits);
        Assert.Equal(0, connector.Start.Y, Digits);
        Assert.Equal(5, connector.End.DistanceTo(new CadPointD(0, 5)), Digits);
    }

    [Fact]
    public void CurvedFilletTrimsBothCurvesToTheTangentPoints()
    {
        var document = CadDocument.Create("Curved fillet trim");
        var line = document.AddLine(new CadPointD(-20, 0), new CadPointD(20, 0));
        var arc = document.AddArc(new CadPointD(0, 5), 5, Math.PI, Math.PI);

        var plan = CadCurveEditing.Corner(line, arc, new CadPointD(15, 0), new CadPointD(5, 5), 2, 2, fillet: true);
        var connector = Assert.Single(Assert.Single(plan.Creations).Shape.Segments);

        Assert.Equal(2, plan.Replacements.Count);
        var keptLine = Assert.Single(Assert.Single(plan.Replacements[0].Shapes).Segments);
        Assert.Equal(connector.Start.X, keptLine.Start.X, Digits);
        Assert.Equal(20, keptLine.End.X, Digits);
        var keptArc = Assert.Single(Assert.Single(plan.Replacements[1].Shapes).Segments);
        Assert.Equal(connector.End.X, keptArc.Start.X, Digits);
        Assert.Equal(connector.End.Y, keptArc.Start.Y, Digits);
        Assert.Equal(5, keptArc.End.X, Digits);
        Assert.Equal(5, keptArc.End.Y, Digits);
    }

    [Fact]
    public void CurvedCornerRejectsInvalidSizesAndTrimmedFullCircles()
    {
        var document = CadDocument.Create("Curved errors");
        var line = document.AddLine(new CadPointD(-20, 0), new CadPointD(20, 0));
        var arc = document.AddArc(new CadPointD(0, 5), 5, Math.PI, Math.PI);
        var circle = document.AddCircle(new CadPointD(0, 3), 5);
        var farArc = document.AddArc(new CadPointD(0, 50), 5, 0, Math.PI);

        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Corner(line, arc, new(15, 0), new(5, 5), 0, 2, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Corner(line, arc, new(15, 0), new(5, 5), 2, double.NaN, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(line, circle, new(15, 0), new(5, 3), 1, 1, true));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(line, farArc, new(15, 0), new(5, 50), 1, 1, false));
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(2, 0)]
    public void TrimClosedSquareOnTheSeamSideRemovesTheWrappedSpan(double pickX, double pickY)
    {
        var document = CadDocument.Create("Seam");
        var square = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true);
        var cutter = document.AddLine(new CadPointD(5, -5), new CadPointD(5, 15));

        var plan = CadCurveEditing.Trim(square, [cutter], new CadPointD(pickX, pickY));

        var remaining = Assert.Single(Assert.Single(plan.Replacements).Shapes).Segments;
        Assert.Equal(3, remaining.Count);
        AssertLine(remaining[0], new(5, 0), new(10, 0));
        AssertLine(remaining[1], new(10, 0), new(10, 10));
        AssertLine(remaining[2], new(10, 10), new(5, 10));
        var removed = Assert.Single(plan.PreviewGeometry!).Segments;
        Assert.Equal(3, removed.Count);
        AssertLine(removed[0], new(5, 10), new(0, 10));
        AssertLine(removed[1], new(0, 10), new(0, 0));
        AssertLine(removed[2], new(0, 0), new(5, 0));
    }

    [Fact]
    public void TrimClosedSquareAwayFromTheSeamRemovesTheInnerSpan()
    {
        var document = CadDocument.Create("Inner");
        var square = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true);
        var cutter = document.AddLine(new CadPointD(5, -5), new CadPointD(5, 15));

        var plan = CadCurveEditing.Trim(square, [cutter], new CadPointD(10, 5));

        var remaining = Assert.Single(Assert.Single(plan.Replacements).Shapes).Segments;
        AssertLine(remaining[0], new(5, 10), new(0, 10));
        AssertLine(remaining[^1], new(0, 0), new(5, 0));
        Assert.Equal(20, remaining.Sum(segment => segment.Length), Digits);
        var removed = Assert.Single(plan.PreviewGeometry!).Segments;
        AssertLine(removed[0], new(5, 0), new(10, 0));
        AssertLine(removed[^1], new(10, 10), new(5, 10));
    }

    [Fact]
    public void TrimClosedCurveNeedsTwoCuts()
    {
        var document = CadDocument.Create("One cut");
        var square = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true);
        var cutter = document.AddLine(new CadPointD(5, -5), new CadPointD(5, 5));

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Trim(square, [cutter], new CadPointD(2, 0)));
    }

    [Fact]
    public void TrimOpenPolylineAtAnInteriorVertexKeepsTheOtherSegment()
    {
        var document = CadDocument.Create("Vertex cut");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);
        var cutter = document.AddLine(new CadPointD(5, 5), new CadPointD(15, -5));

        var plan = CadCurveEditing.Trim(polyline, [cutter], new CadPointD(10, 8));

        AssertLine(Assert.Single(Assert.Single(Assert.Single(plan.Replacements).Shapes).Segments), new(0, 0), new(10, 0));
    }

    [Theory]
    [InlineData(10, 9, false)]
    [InlineData(1, 0, true)]
    public void ExtendPolylineMovesOnlyThePickedEndSegment(double pickX, double pickY, bool startEnd)
    {
        var document = CadDocument.Create("Extend polyline");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);
        var top = document.AddLine(new CadPointD(-20, 15), new CadPointD(20, 15));
        var left = document.AddLine(new CadPointD(-5, -20), new CadPointD(-5, 20));

        var segments = Assert.Single(Assert.Single(CadCurveEditing.Extend(polyline, [top, left], new CadPointD(pickX, pickY)).Replacements).Shapes).Segments;

        Assert.Equal(2, segments.Count);
        AssertLine(segments[0], startEnd ? new(-5, 0) : new(0, 0), new(10, 0));
        AssertLine(segments[1], new(10, 0), startEnd ? new(10, 10) : new(10, 15));
    }

    [Fact]
    public void ExtendIgnoresBoundariesThatOnlyMeetTheExtensionWhenThemselvesExtended()
    {
        var document = CadDocument.Create("Short boundary");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var shortBoundary = document.AddLine(new CadPointD(15, 1), new CadPointD(15, 5));
        var far = document.AddLine(new CadPointD(20, -5), new CadPointD(20, 5));

        var segment = Assert.Single(Assert.Single(Assert.Single(CadCurveEditing.Extend(line, [shortBoundary, far], new CadPointD(9, 0)).Replacements).Shapes).Segments);

        AssertLine(segment, new(0, 0), new(20, 0));
    }

    [Fact]
    public void ExtendRejectsAClosedPolyline()
    {
        var document = CadDocument.Create("Closed extend");
        var square = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true);
        var boundary = document.AddLine(new CadPointD(-5, -20), new CadPointD(-5, 20));

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Extend(square, [boundary], new CadPointD(1, 0)));
    }

    [Theory]
    [InlineData(Math.PI / 4, Math.PI / 4, true, 4, 3)]
    [InlineData(Math.PI / 4, Math.PI / 4, false, -3, 4)]
    [InlineData(Math.PI / 2, -Math.PI / 4, true, -3, 4)]
    [InlineData(Math.PI / 2, -Math.PI / 4, false, 4, 3)]
    public void ExtendArcChoosesTheNearestBoundaryAlongTheArcDirection(double start, double sweep, bool pickStart, double expectedX, double expectedY)
    {
        var document = CadDocument.Create("Arc boundaries");
        var arc = document.AddArc(CadPointD.Origin, 5, start, sweep);
        CadEntity[] boundaries =
        [
            document.AddLine(new CadPointD(-3, -10), new CadPointD(-3, 10)),
            document.AddLine(new CadPointD(-4, -10), new CadPointD(-4, 10)),
            document.AddLine(new CadPointD(4, -10), new CadPointD(4, 10))
        ];

        var segment = Assert.Single(Assert.Single(Assert.Single(
            CadCurveEditing.Extend(arc, boundaries, pickStart ? arc.StartPoint : arc.EndPoint).Replacements).Shapes).Segments);

        var moved = pickStart ? segment.Start : segment.End;
        Assert.Equal(expectedX, moved.X, Digits);
        Assert.Equal(expectedY, moved.Y, Digits);
        Assert.Equal(Math.Sign(sweep), Math.Sign(segment.Sweep));
        Assert.True(Math.Abs(segment.Sweep) > Math.Abs(sweep));
    }

    private static void AssertLine(CadPlanarPrimitive segment, CadPointD start, CadPointD end)
    {
        Assert.True(segment.IsLine, "expected a line segment");
        Assert.Equal(start.X, segment.Start.X, Digits);
        Assert.Equal(start.Y, segment.Start.Y, Digits);
        Assert.Equal(end.X, segment.End.X, Digits);
        Assert.Equal(end.Y, segment.End.Y, Digits);
    }
}
