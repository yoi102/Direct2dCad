using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>Exact geometry of path-corner plans (corners inside one path and all-corner edits).</summary>
public sealed class PathCornerPlanTests
{
    private const int Digits = 9;

    [Fact]
    public void ChamferInsideAPolylineReplacesTheCornerWithTheConnector()
    {
        var document = CadDocument.Create("Path chamfer");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);

        var plan = CadCurveEditing.Corner(polyline, polyline, new CadPointD(5, 0), new CadPointD(10, 5), 2, 3, fillet: false);

        var shape = Assert.Single(Assert.Single(plan.Replacements).Shapes);
        Assert.Equal(3, shape.Segments.Count);
        AssertLine(shape.Segments[0], new(0, 0), new(8, 0));
        AssertLine(shape.Segments[1], new(8, 0), new(10, 3));
        AssertLine(shape.Segments[2], new(10, 3), new(10, 10));
        Assert.Same(shape, Assert.Single(plan.PreviewGeometry!));
    }

    [Fact]
    public void ReversedPicksSwapTheChamferDistancesBackOntoThePickedSegments()
    {
        var document = CadDocument.Create("Reverse chamfer");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);

        var plan = CadCurveEditing.Corner(polyline, polyline, new CadPointD(10, 5), new CadPointD(5, 0), 2, 3, fillet: false);

        var shape = Assert.Single(Assert.Single(plan.Replacements).Shapes);
        AssertLine(shape.Segments[1], new(7, 0), new(10, 2));
    }

    [Fact]
    public void FilletInsideAPolylineWithoutTrimOnlyCreatesTheArc()
    {
        var document = CadDocument.Create("Path fillet");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10)]);

        var plan = CadCurveEditing.Corner(polyline, polyline, new CadPointD(5, 0), new CadPointD(10, 5), 2, 2, fillet: true, trim: false);

        Assert.Empty(plan.Replacements);
        var arc = Assert.Single(Assert.Single(plan.Creations).Shape.Segments);
        Assert.Equal(8, arc.Center.X, Digits);
        Assert.Equal(2, arc.Center.Y, Digits);
        Assert.Equal(2, arc.Radius, Digits);
        Assert.Equal(-Math.PI / 2, arc.StartAngle, Digits);
        Assert.Equal(Math.PI / 2, arc.Sweep, Digits);
    }

    [Fact]
    public void PathCornerRejectsTheSameOrNonAdjacentSegmentsAndInvalidSizes()
    {
        var document = CadDocument.Create("Path errors");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)]);

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(polyline, polyline, new(2, 0), new(5, 0), 1, 1, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(polyline, polyline, new(5, 0), new(5, 10), 1, 1, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Corner(polyline, polyline, new(5, 0), new(10, 5), 0, 1, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.Corner(polyline, polyline, new(5, 0), new(10, 5), 1, double.NaN, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(polyline, polyline, new(5, 0), new(10, 5), 11, 1, false));
    }

    [Fact]
    public void AllCornersChamfersEverySharpCornerOfAnOpenPath()
    {
        var document = CadDocument.Create("All corners");
        var polyline = document.AddPolyline([new(0, 0), new(5, 0), new(10, 0), new(10, 10), new(0, 10)]);

        var shape = Assert.Single(Assert.Single(CadCurveEditing.AllCorners(polyline, 1, 2, fillet: false).Replacements).Shapes);

        Assert.False(shape.Closed);
        Assert.Equal(6, shape.Segments.Count);
        AssertLine(shape.Segments[0], new(0, 0), new(5, 0));
        AssertLine(shape.Segments[1], new(5, 0), new(9, 0));
        AssertLine(shape.Segments[2], new(9, 0), new(10, 2));
        AssertLine(shape.Segments[3], new(10, 2), new(10, 9));
        AssertLine(shape.Segments[4], new(10, 9), new(8, 10));
        AssertLine(shape.Segments[5], new(8, 10), new(0, 10));
    }

    [Fact]
    public void AllCornersOnAClosedSquareIncludesTheSeamCorner()
    {
        var document = CadDocument.Create("Closed corners");
        var square = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true);

        var shape = Assert.Single(Assert.Single(CadCurveEditing.AllCorners(square, 1, 1, fillet: true).Replacements).Shapes);

        Assert.True(shape.Closed);
        Assert.Equal(8, shape.Segments.Count);
        Assert.Equal(4, shape.Segments.Count(segment => !segment.IsLine));
        Assert.Equal(4 * 8 + 2 * Math.PI, shape.Segments.Sum(segment => segment.Length), Digits);
        AssertLine(shape.Segments[0], new(1, 0), new(9, 0));
    }

    [Fact]
    public void AllCornersRejectsPathsWithoutSharpCornersAndOversizedCorners()
    {
        var document = CadDocument.Create("No corners");
        var straight = document.AddPolyline([new(0, 0), new(5, 0), new(10, 0)]);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var square = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true);

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.AllCorners(straight, 1, 1, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.AllCorners(line, 1, 1, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.AllCorners(square, 6, 6, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => CadCurveEditing.AllCorners(square, -1, 1, false));
    }

    [Fact]
    public void CornerBetweenTwoPathsTrimsTheirEndpointSegments()
    {
        var document = CadDocument.Create("Two paths");
        var first = document.AddPolyline([new(-10, 5), new(-10, 0), new(-2, 0)]);
        var second = document.AddPolyline([new(0, 10), new(0, 2)]);

        var plan = CadCurveEditing.Corner(first, second, new CadPointD(-3, 0), new CadPointD(0, 8), 1, 1, fillet: false);

        Assert.Equal(2, plan.Replacements.Count);
        var a = Assert.Single(plan.Replacements[0].Shapes).Segments;
        AssertLine(a[0], new(-10, 5), new(-10, 0));
        AssertLine(a[1], new(-10, 0), new(-1, 0));
        var b = Assert.Single(plan.Replacements[1].Shapes).Segments;
        AssertLine(Assert.Single(b), new(0, 10), new(0, 1));
        AssertLine(Assert.Single(Assert.Single(plan.Creations).Shape.Segments), new(-1, 0), new(0, 1));
    }

    [Fact]
    public void CornerBetweenTwoPathsRequiresEndpointSegments()
    {
        var document = CadDocument.Create("Interior");
        var first = document.AddPolyline([new(-10, 5), new(-10, 0), new(-2, 0), new(-2, -5)]);
        var second = document.AddPolyline([new(0, 10), new(0, 2)]);
        var closed = document.AddPolyline([new(5, 5), new(8, 5), new(8, 8)], true);

        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(first, second, new CadPointD(-5, 0), new CadPointD(0, 3), 1, 1, false));
        Assert.Throws<InvalidOperationException>(() => CadCurveEditing.Corner(closed, second, new CadPointD(6, 5), new CadPointD(0, 3), 1, 1, false));
        _ = CadCurveEditing.Corner(first, second, new CadPointD(-5, 0), new CadPointD(0, 3), 1, 1, false, trim: false);
    }

    [Fact]
    public void PickSegmentReturnsTheNearestSegment()
    {
        var document = CadDocument.Create("Pick");
        var polyline = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)]);

        Assert.Equal(0, CadCurveEditing.PickSegment(polyline, new CadPointD(4, -1)));
        Assert.Equal(1, CadCurveEditing.PickSegment(polyline, new CadPointD(11, 6)));
        Assert.Equal(2, CadCurveEditing.PickSegment(polyline, new CadPointD(3, 9)));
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
