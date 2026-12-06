using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Tests;

public sealed class RegionBooleanTests
{
    [Fact]
    public void AnalyticMembershipMatchesIndependentCirclePredicates()
    {
        var random = new Random(38191); var d = CadDocument.Create("membership");
        for (var sample = 0; sample < 12; sample++)
        {
            var a = d.AddCircle(new(random.NextDouble() * 20, random.NextDouble() * 20), 3 + random.NextDouble() * 12);
            var b = d.AddCircle(new(random.NextDouble() * 20, random.NextDouble() * 20), 3 + random.NextDouble() * 12);
            foreach (var op in Enum.GetValues<CadBooleanOperation>())
            {
                var contours = CadRegionBoolean.Compute([a, b], op);
                for (var i = 0; i < 400; i++)
                {
                    var p = new CadPointD(random.NextDouble() * 50 - 15, random.NextDouble() * 50 - 15);
                    if (Math.Abs(p.DistanceTo(a.Center) - a.Radius) < 1e-5 || Math.Abs(p.DistanceTo(b.Center) - b.Radius) < 1e-5) continue;
                    var inA = p.DistanceTo(a.Center) < a.Radius; var inB = p.DistanceTo(b.Center) < b.Radius;
                    var expected = op switch { CadBooleanOperation.Union => inA || inB, CadBooleanOperation.Intersection => inA && inB, _ => inA && !inB };
                    Assert.Equal(expected, CadRegionGeometry.Contains(contours, p));
                }
            }
        }
    }
    [Fact]
    public void SplitSubjectAndNestedIslandKeepEveryContour()
    {
        var d = CadDocument.Create("islands"); var a = d.AddRectangle(CadRectD.FromLTRB(0, 0, 20, 10)); var b = d.AddRectangle(CadRectD.FromLTRB(8, -5, 12, 15));
        var r = d.AddRegion(CadRegionBoolean.Compute([a, b], CadBooleanOperation.Difference));
        Assert.Equal(2, r.Contours.Count); Assert.Equal(160, r.Area, 7); Assert.False(r.Contains(new(10, 5)));
        var outer = d.AddCircle(default, 20); var hole = d.AddCircle(default, 10); var island = d.AddCircle(default, 3);
        var ring = d.AddRegion(CadRegionBoolean.Compute([outer, hole], CadBooleanOperation.Difference));
        var nested = d.AddRegion(CadRegionBoolean.Compute([ring, island], CadBooleanOperation.Union));
        Assert.Equal(3, nested.Contours.Count); Assert.Equal(Math.PI * 309, nested.Area, 7);
        Assert.True(nested.Contains(default)); Assert.False(nested.Contains(new(5, 0))); Assert.True(nested.Contains(new(15, 0)));
    }
    [Theory][InlineData(.00001)][InlineData(1)][InlineData(100000)]
    public void ScaleIndependentCircularResults(double scale)
    {
        var d = CadDocument.Create("scale"); var a = d.AddCircle(default, 10 * scale); var b = d.AddCircle(new(10 * scale, 0), 10 * scale);
        var r = d.AddRegion(CadRegionBoolean.Compute([a, b], CadBooleanOperation.Intersection));
        Assert.Equal(200 * Math.PI / 3 - 50 * Math.Sqrt(3), r.Area / (scale * scale), 5);
    }
    [Fact]
    public void ClosedRepeatedEndpointAndRotatedRectangleAreSupported()
    {
        var d = CadDocument.Create("path"); var p = d.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10), new(0, 0)], true);
        var rectangle = d.AddRectangle(CadRectD.FromLTRB(2, 2, 8, 8)); rectangle.SetRotation(.5);
        var r = d.AddRegion(CadRegionBoolean.Compute([p, rectangle], CadBooleanOperation.Difference));
        Assert.Equal(64, r.Area, 7); Assert.Equal(2, r.Contours.Count);
    }
    [Fact]
    public void WorkerRespectsCancellationAndInputBudget()
    {
        var circle = new CadRegionContour([CadPlanarPrimitive.Arc(default, 10, 0, Math.PI * 2)]);
        IReadOnlyList<CadRegionContour>[] operands = [[circle], [circle]];
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => CadRegionBoolean.Compute(operands, CadBooleanOperation.Union, token: cancel.Token));
        var tooMany = Enumerable.Repeat<IReadOnlyList<CadRegionContour>>([circle], 2049).ToArray();
        Assert.Throws<NotSupportedException>(() => CadRegionBoolean.Compute(tooMany, CadBooleanOperation.Union));
    }
    [Theory]
    [InlineData(CadBooleanOperation.Union, 150)]
    [InlineData(CadBooleanOperation.Intersection, 50)]
    [InlineData(CadBooleanOperation.Difference, 50)]
    public void OverlappingRectangles(CadBooleanOperation operation, double area)
    {
        var d = CadDocument.Create("boolean");
        var a = d.AddRectangle(CadRectD.FromLTRB(0, 0, 10, 10)); var b = d.AddRectangle(CadRectD.FromLTRB(5, 0, 15, 10));
        var r = d.AddRegion(CadRegionBoolean.Compute([a, b], operation));
        Assert.Equal(area, r.Area, 7); Assert.Single(r.Contours);
        Assert.Equal(operation != CadBooleanOperation.Intersection, r.Contains(new(2, 5)));
    }
    [Fact]
    public void DifferenceCreatesExactCircularHoleAndRegionCanBeReused()
    {
        var d = CadDocument.Create("hole"); var a = d.AddCircle(default, 10); var b = d.AddCircle(default, 3);
        var r = d.AddRegion(CadRegionBoolean.Compute([a, b], CadBooleanOperation.Difference));
        Assert.Equal(Math.PI * 91, r.Area, 7); Assert.Equal(Math.PI * 26, r.Length, 7);
        Assert.Equal(2, r.Contours.Count); Assert.False(r.Contains(default)); Assert.True(r.Contains(new(5, 0)));
        Assert.All(r.Contours.SelectMany(c => c.Edges), p => Assert.False(p.IsLine));
        var refill = d.AddRegion(CadRegionBoolean.Compute([r, b], CadBooleanOperation.Union));
        Assert.Equal(Math.PI * 100, refill.Area, 7); Assert.Single(refill.Contours);
    }
    [Theory][InlineData(CadBooleanOperation.Union)][InlineData(CadBooleanOperation.Intersection)][InlineData(CadBooleanOperation.Difference)]
    public void IdenticalOperands(CadBooleanOperation operation)
    {
        var d = CadDocument.Create("same"); var a = d.AddCircle(default, 10); var b = d.AddCircle(default, 10);
        var contours = CadRegionBoolean.Compute([a, b], operation);
        if (operation == CadBooleanOperation.Difference) Assert.Empty(contours);
        else Assert.Equal(Math.PI * 100, d.AddRegion(contours).Area, 7);
    }
    [Fact]
    public void SharedEdgesAndDisconnectedIslands()
    {
        var d = CadDocument.Create("adjacent"); var a = d.AddRectangle(CadRectD.FromLTRB(0, 0, 10, 10));
        var b = d.AddRectangle(CadRectD.FromLTRB(10, 0, 20, 10)); var c = d.AddRectangle(CadRectD.FromLTRB(30, 0, 40, 10));
        var r = d.AddRegion(CadRegionBoolean.Compute([a, b, c], CadBooleanOperation.Union));
        Assert.Equal(300, r.Area, 7); Assert.Equal(2, r.Contours.Count); Assert.Equal(100, r.Length, 7);
        Assert.Empty(CadRegionBoolean.Compute([a, b], CadBooleanOperation.Intersection));
    }
    [Fact]
    public void CircleLensKeepsAnalyticArcs()
    {
        var d = CadDocument.Create("lens"); var a = d.AddCircle(default, 10); var b = d.AddCircle(new(10, 0), 10);
        var r = d.AddRegion(CadRegionBoolean.Compute([a, b], CadBooleanOperation.Intersection));
        Assert.Equal(200 * Math.PI / 3 - 50 * Math.Sqrt(3), r.Area, 7);
        Assert.All(r.Contours.SelectMany(c => c.Edges), p => Assert.Equal(10, p.Radius));
        Assert.True(r.Contains(new(5, 0))); Assert.False(r.Contains(new(-5, 0)));
    }
    [Fact]
    public void TangenciesAndPointContactsDoNotProduceZeroAreaContours()
    {
        var d = CadDocument.Create("tangent"); var a = d.AddCircle(default, 10); var b = d.AddCircle(new(20, 0), 10);
        Assert.Empty(CadRegionBoolean.Compute([a, b], CadBooleanOperation.Intersection));
        var r = d.AddRegion(CadRegionBoolean.Compute([a, b], CadBooleanOperation.Union));
        Assert.Equal(Math.PI * 200, r.Area, 7); Assert.Equal(2, r.Contours.Count);
        var x = d.AddRectangle(CadRectD.FromLTRB(0, 0, 10, 10)); var y = d.AddRectangle(CadRectD.FromLTRB(10, 10, 20, 20));
        Assert.Equal(2, CadRegionBoolean.Compute([x, y], CadBooleanOperation.Union).Count);
    }
    [Theory]
    [InlineData(0d, 1.2, 1d)]
    [InlineData(0d, 1.5, -1d)]
    [InlineData(1e6, 1.5, 1d)]
    [InlineData(1e6, 1.2, -1d)]
    public void VertexBetweenOneAndFourTolerancesFromAnEdgeClosesEveryResult(double origin, double tolerances, double side)
    {
        // The triangle's tip lies 1.2-1.5 tolerances outside (side 1) or inside (side -1) the square's right edge.
        // Cutting accepts it as a node on that edge at 4x tolerance, so tracing must join it at 4x too.
        var tip = CadGeometryTolerance.For(origin + 20) * tolerances * side;
        CadRegionContour Polygon(params (double X, double Y)[] xy)
        {
            var points = xy.Select(p => new CadPointD(origin + p.X, origin + p.Y)).ToArray();
            return new(points.Select((p, i) => CadPlanarPrimitive.Line(p, points[(i + 1) % points.Length])));
        }
        var square = Polygon((0, 0), (10, 0), (10, 10), (0, 10));
        var triangle = Polygon((10 + tip, 5), (20, 0), (5, 8));
        // The triangle (area 2.5) overlaps the square in the triangle (10,5), (5,8), (10,16/3).
        var overlap = 5.0 / 6;
        foreach (var (operation, area) in new[]
        {
            (CadBooleanOperation.Union, 100 + 2.5 - overlap),
            (CadBooleanOperation.Intersection, overlap),
            (CadBooleanOperation.Difference, 100 - overlap)
        })
        {
            var contours = CadRegionBoolean.Compute([[square], [triangle]], operation);
            var contour = Assert.Single(contours);
            Assert.All(contour.Edges.Select((e, i) => (e, next: contour.Edges[(i + 1) % contour.Edges.Count])),
                pair => Assert.True(CadGeometryTolerance.Coincident(pair.e.End, pair.next.Start)));
            Assert.Equal(area, contour.SignedArea, 1e-4);
        }
    }
    [Theory]
    [InlineData(0d, 1.3, 30d)]
    [InlineData(0d, 1.9, 10d)]
    [InlineData(1e6, 1.6, 30d)]
    [InlineData(1e6, 1.9, 20d)]
    public void CurvesSeparatedByADroppedSliverMeetSoTheResultIsAnOperandAgain(double origin, double tolerances, double degrees)
    {
        // B's circle crosses A's circle 1.3-1.9 tolerances above A's seam at (10, 0), leaning `degrees` from vertical.
        // B is cut at the crossing and at the seam's projection; the sliver between them is dropped, so tracing joins a
        // piece of B to a piece of A across a 1x-2x gap. That gap used to be bridged by a line whose far end lay within
        // the next Boolean's vertex test of A, which then rejected the result as self-intersecting.
        var o = new CadPointD(origin, origin);
        var lift = CadGeometryTolerance.For(origin + 10) * tolerances / 10;
        var crossing = new CadPointD(o.X + 10 * Math.Cos(lift), o.Y + 10 * Math.Sin(lift));
        var lean = degrees * Math.PI / 180;
        var bCenter = crossing + new CadVectorD(-Math.Cos(lean), -Math.Sin(lean)) * 10;
        var a = SplitCircle(o, 10, 0, 2);
        var b = SplitCircle(bCenter, 10, Math.Atan2(crossing.Y - bCenter.Y, crossing.X - bCenter.X) + 1, 2);
        var cCenter = new CadPointD(o.X - 3, o.Y - 2);
        var c = SplitCircle(cCenter, 4, 0, 2);
        var d = bCenter.DistanceTo(o);
        var lens = 200 * Math.Acos(d / 20) - d / 2 * Math.Sqrt(400 - d * d);
        var random = new Random(4113);
        foreach (var (operation, area) in new[]
        {
            (CadBooleanOperation.Union, 200 * Math.PI - lens),
            (CadBooleanOperation.Intersection, lens),
            (CadBooleanOperation.Difference, 100 * Math.PI - lens)
        })
        {
            var first = CadRegionBoolean.Compute([[a], [b]], operation);
            Assert.DoesNotContain(first.SelectMany(contour => contour.Edges), e => e.IsLine);
            Assert.Equal(area, CadRegionGeometry.Area(first), 1e-6);
            foreach (var next in Enum.GetValues<CadBooleanOperation>())
            {
                var second = CadRegionBoolean.Compute([first, [c]], next);
                for (var i = 0; i < 200; i++)
                {
                    var p = new CadPointD(o.X + random.NextDouble() * 40 - 15, o.Y + random.NextDouble() * 40 - 25);
                    var (da, db, dc) = (p.DistanceTo(o), p.DistanceTo(bCenter), p.DistanceTo(cCenter));
                    if (Math.Abs(da - 10) < 1e-4 || Math.Abs(db - 10) < 1e-4 || Math.Abs(dc - 4) < 1e-4) continue;
                    var inFirst = operation switch
                    {
                        CadBooleanOperation.Union => da < 10 || db < 10,
                        CadBooleanOperation.Intersection => da < 10 && db < 10,
                        _ => da < 10 && db >= 10
                    };
                    var expected = next switch
                    {
                        CadBooleanOperation.Union => inFirst || dc < 4,
                        CadBooleanOperation.Intersection => inFirst && dc < 4,
                        _ => inFirst && dc >= 4
                    };
                    Assert.Equal(expected, CadRegionGeometry.Contains(second, p));
                }
            }
        }
    }
    [Theory]
    [InlineData(0d, 2)]
    [InlineData(0d, 11)]
    [InlineData(1e6, 3)]
    [InlineData(1e6, 12)]
    public void RepeatedBooleansAcrossNearlyCoincidentSeamsKeepEveryResultAnOperand(double origin, int seed)
    {
        // Each step lays a circle's boundary across a seam of the current result (two pieces of one curve), passing
        // within +-4 tolerances of it: at any angle (where cutting drops sub-tolerance slivers and tracing closes the
        // gaps they leave), or every other step tangent to the seam's curve or nearly so (where the shapes touch within
        // tolerance without crossing). A step may refuse, but every result it returns must be accepted by the next
        // Boolean and hold exactly the material an independent predicate gives.
        var random = new Random(seed);
        var o = new CadPointD(origin, origin);
        IReadOnlyList<CadRegionContour> far = [SplitCircle(new(o.X + 1000, o.Y), 1, 0, 2)];
        var completed = 0;
        for (var trial = 0; trial < 24; trial++)
        {
            IReadOnlyList<CadRegionContour> region = [SplitCircle(o, 10, random.NextDouble() * 6, 2 + random.Next(3))];
            Func<CadPointD, bool> inside = p => p.DistanceTo(o) < 10;
            var circles = new List<(CadPointD Center, double Radius)> { (o, 10) };
            for (var step = 0; step < 5 && region.Count > 0; step++)
            {
                var seams = region.SelectMany(contour => contour.Edges.Where((e, i) =>
                    CadConicIntersections.SameSupport(e, contour.Edges[(i + 1) % contour.Edges.Count]))).ToArray();
                if (seams.Length == 0)
                    break;
                var seamEdge = seams[random.Next(seams.Length)];
                var seam = seamEdge.End;
                var tangent = seamEdge.TangentAt(1).Normalize();
                var offset = (random.NextDouble() * 8 - 4) * CadGeometryTolerance.For(Math.Max(Math.Abs(seam.X), Math.Abs(seam.Y)));
                var angle = random.Next(2) == 0
                    ? random.NextDouble() * 2 * Math.PI
                    : Math.Atan2(tangent.X, -tangent.Y) + random.Next(2) * Math.PI + (random.Next(3) == 0 ? (random.NextDouble() - .5) * 1e-3 : 0);
                var normal = new CadVectorD(Math.Cos(angle), Math.Sin(angle));
                var radius = 2 + random.NextDouble() * 13;
                var center = seam - normal * (radius + offset);
                var shape = SplitCircle(center, radius, random.Next(2) == 0 ? angle : random.NextDouble() * 6, 2 + random.Next(3));
                var operation = (CadBooleanOperation)random.Next(3);
                IReadOnlyList<CadRegionContour> result;
                try { result = CadRegionBoolean.Compute([region, [shape]], operation); }
                catch (InvalidOperationException) { continue; }
                completed++;
                var previous = inside;
                inside = operation switch
                {
                    CadBooleanOperation.Union => p => previous(p) || p.DistanceTo(center) < radius,
                    CadBooleanOperation.Intersection => p => previous(p) && p.DistanceTo(center) < radius,
                    _ => p => previous(p) && p.DistanceTo(center) >= radius
                };
                circles.Add((center, radius));
                Assert.DoesNotContain(result.SelectMany(contour => contour.Edges), e => e.IsLine);
                CadRegionBoolean.Compute([result, far], CadBooleanOperation.Union);
                for (var i = 0; i < 100; i++)
                {
                    var p = new CadPointD(o.X + random.NextDouble() * 60 - 30, o.Y + random.NextDouble() * 60 - 30);
                    if (circles.Any(circle => Math.Abs(p.DistanceTo(circle.Center) - circle.Radius) < 1e-4)) continue;
                    Assert.Equal(inside(p), CadRegionGeometry.Contains(result, p));
                }
                region = result;
            }
        }
        Assert.True(completed >= 30, $"Only {completed} steps completed.");
    }
    [Theory]
    [InlineData(0d, 1.5)]
    [InlineData(0d, 3.5)]
    [InlineData(1e6, 1.5)]
    [InlineData(1e6, 3.5)]
    public void ShapesTouchingWithinToleranceWithoutCrossingGiveOperandsAgain(double origin, double tolerances)
    {
        // In each pair a vertex (a seam or a corner) of one shape lies 1.5-3.5 tolerances from the other's boundary
        // without crossing it, outside it or just inside it. Tracing joins ends up to 4x apart, so the results used to
        // keep two contours 1x-4x apart there, which the next Boolean rejected as self-intersecting. Every result must
        // keep the material the operands give and be accepted again, also by a Boolean whose shape crosses the contact.
        var o = new CadPointD(origin, origin);
        var g = CadGeometryTolerance.For(origin + 20) * tolerances;
        var direction = new CadVectorD(Math.Cos(.5), Math.Sin(.5));
        var diagonal = new CadVectorD(Math.Sqrt(.5), Math.Sqrt(.5));
        var lens = CadRegionBoolean.Compute([[SplitCircle(o, 10, 1, 2)], [SplitCircle(new(o.X + 10, o.Y), 10, 2, 2)]], CadBooleanOperation.Intersection);
        var corner = new CadPointD(o.X + 5, o.Y + 10 * Math.Sqrt(3) / 2);
        var cases = new (string Name, IReadOnlyList<CadRegionContour> A, IReadOnlyList<CadRegionContour> B, bool Inside, CadPointD Contact)[]
        {
            ("circles at an extremum", [SplitCircle(o, 10, 0, 2)], [SplitCircle(new(o.X + 20 + g, o.Y), 10, Math.PI, 2)], false, new(o.X + 10, o.Y)),
            // No vertex at the contact, but it is the middle of both pieces between extrema.
            ("circles between extrema", [SplitCircle(o, 10, 0, 2)], [SplitCircle(o + diagonal * (20 + g), 10, 0, 2)], false, o + diagonal * 10),
            ("circles with seams", [SplitCircle(o, 10, .5, 2)], [SplitCircle(o + direction * (17 + g), 7, .5 + Math.PI, 3)], false, o + direction * 10),
            ("circle with a seam", [SplitCircle(o, 10, .5, 2)], [SplitCircle(o + direction * (17 + g), 7, 1.5, 3)], false, o + direction * 10),
            ("circle inside", [SplitCircle(o, 10, .5, 2)], [SplitCircle(o + direction * (5 - g), 5, .5, 3)], true, o + direction * 10),
            ("ellipses at an extremum", [SplitEllipse(o, 0)], [SplitEllipse(new(o.X + 20 + g, o.Y), Math.PI)], false, new(o.X + 10, o.Y)),
            ("corner outside an edge", [Polygon(o, (0, 0), (10, 0), (10, 10), (0, 10))], [Polygon(o, (10 + g, 5), (20, 1), (20, 9))], false, new(o.X + 10, o.Y + 5)),
            ("corner inside an edge", [Polygon(o, (0, 0), (10, 0), (10, 10), (0, 10))], [Polygon(o, (10 - g, 5), (2, 2), (2, 8))], true, new(o.X + 10, o.Y + 5)),
            ("corner at a corner", [Polygon(o, (0, 0), (10, 0), (10, 10), (0, 10))], [Polygon(o, (10 + g, 10 + g / 2), (20, 10), (20, 20), (10, 20))], false, new(o.X + 10, o.Y + 10)),
            ("curved corner outside an edge", lens, [Polygon(corner, (-3, g), (3, g), (3, 3), (-3, 3))], false, corner),
            ("curved corner inside an edge", [Polygon(corner, (-12, -20), (12, -20), (12, g), (-12, g))], lens, true, corner)
        };
        static bool Apply(CadBooleanOperation operation, bool a, bool b) =>
            operation switch { CadBooleanOperation.Union => a || b, CadBooleanOperation.Intersection => a && b, _ => a && !b };
        var random = new Random(5101);
        foreach (var (name, a, b, inside, contact) in cases)
        {
            var (areaA, areaB) = (CadRegionGeometry.Area(a), CadRegionGeometry.Area(b));
            IReadOnlyList<CadRegionContour> c = [SplitCircle(contact + new CadVectorD(.6, .35), 2.3, .3, 2)];
            IReadOnlyList<CadRegionContour> far = [SplitCircle(new(o.X + 1000, o.Y), 1, 0, 2)];
            var edges = a.Concat(b).Concat(c).SelectMany(contour => contour.Edges).ToArray();
            foreach (var (operation, area) in new[]
            {
                (CadBooleanOperation.Union, inside ? areaA : areaA + areaB),
                (CadBooleanOperation.Intersection, inside ? areaB : 0),
                (CadBooleanOperation.Difference, inside ? areaA - areaB : areaA)
            })
            {
                var first = CadRegionBoolean.Compute([a, b], operation);
                Assert.True(Math.Abs(CadRegionGeometry.Area(first) - area) < 1e-4, $"{name} {operation}: area {CadRegionGeometry.Area(first)}, expected {area}");
                CadRegionBoolean.Compute([first, far], CadBooleanOperation.Union);
                foreach (var next in Enum.GetValues<CadBooleanOperation>())
                {
                    var second = CadRegionBoolean.Compute([first, c], next);
                    for (var i = 0; i < 60; i++)
                    {
                        var p = new CadPointD(contact.X + random.NextDouble() * 24 - 12, contact.Y + random.NextDouble() * 24 - 12);
                        if (edges.Any(e => CadRegionGeometry.Distance(e, p) < 1e-4)) continue;
                        var expected = Apply(next, Apply(operation, CadRegionGeometry.Contains(a, p), CadRegionGeometry.Contains(b, p)), CadRegionGeometry.Contains(c, p));
                        Assert.True(expected == CadRegionGeometry.Contains(second, p), $"{name} {operation} then {next} at {p}");
                    }
                }
            }
        }
    }
    [Theory]
    [InlineData(0d, 1.5)]
    [InlineData(1e6, 3.5)]
    public void CurvedCornerTouchingACurveWithinToleranceIsRefusedRatherThanReturnedUnusable(double origin, double tolerances)
    {
        // A lens corner (two arcs) 1.5-3.5 tolerances outside a circle: no shared vertex can be made exactly (arc ends
        // stay on their arcs), so the union either refuses or returns something the next Boolean accepts.
        var o = new CadPointD(origin, origin);
        var g = CadGeometryTolerance.For(origin + 20) * tolerances;
        var lens = CadRegionBoolean.Compute([[SplitCircle(o, 10, 1, 2)], [SplitCircle(new(o.X + 10, o.Y), 10, 2, 2)]], CadBooleanOperation.Intersection);
        IReadOnlyList<CadRegionContour> circle = [SplitCircle(new(o.X + 5, o.Y + 10 * Math.Sqrt(3) / 2 + 3 + g), 3, .3, 2)];
        IReadOnlyList<CadRegionContour> union;
        try { union = CadRegionBoolean.Compute([lens, circle], CadBooleanOperation.Union); }
        catch (InvalidOperationException) { return; }
        CadRegionBoolean.Compute([union, [SplitCircle(new(o.X + 1000, o.Y), 1, 0, 2)]], CadBooleanOperation.Union);
    }
    private static CadRegionContour SplitCircle(CadPointD center, double radius, double start, int pieces) =>
        new(Enumerable.Range(0, pieces).Select(i => CadPlanarPrimitive.Arc(center, radius, start + i * 2 * Math.PI / pieces, 2 * Math.PI / pieces)));
    private static CadRegionContour SplitEllipse(CadPointD center, double start) =>
        new([CadPlanarPrimitive.EllipseArc(center, 10, 5, 0, start, Math.PI), CadPlanarPrimitive.EllipseArc(center, 10, 5, 0, start + Math.PI, Math.PI)]);
    private static CadRegionContour Polygon(CadPointD origin, params (double X, double Y)[] xy)
    {
        var points = xy.Select(p => new CadPointD(origin.X + p.X, origin.Y + p.Y)).ToArray();
        return new(points.Select((p, i) => CadPlanarPrimitive.Line(p, points[(i + 1) % points.Length])));
    }
    [Fact]
    public void RejectOpenUnsupportedAndSelfIntersectingInputs()
    {
        var d = CadDocument.Create("invalid"); var a = d.AddCircle(default, 10); var line = d.AddLine(default, new(10, 0));
        Assert.False(CadRegionBoolean.Supports(line));
        Assert.Throws<NotSupportedException>(() => CadRegionBoolean.Compute([a, line], CadBooleanOperation.Union));
        var bow = d.AddPolyline([new(0, 0), new(10, 10), new(0, 7), new(8, 0)], true);
        Assert.Throws<InvalidOperationException>(() => CadRegionBoolean.Compute([a, bow], CadBooleanOperation.Union));
    }
}
