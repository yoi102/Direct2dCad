using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Tests;

/// <summary>
/// The bounds pre-check of <see cref="CadPlanarGeometry.Intersections"/> may only skip work: its result must
/// equal the full computation, which accepts points up to 1e-10 of the parameter range past an end.
/// </summary>
public sealed class PlanarIntersectionPruningTests
{
    // The full computation: extending A skips the pre-check, and filtering by Contains undoes the extension.
    private static CadPointD[] Unpruned(CadPlanarPrimitive a, CadPlanarPrimitive b) =>
        CadPlanarGeometry.Intersections(a, b, extendA: true).Where(a.Contains).ToArray();

    private static void AssertPruningKeeps(CadPlanarPrimitive a, CadPlanarPrimitive b)
    {
        Span<CadPointD> buffer = stackalloc CadPointD[4];
        foreach (var (first, second) in new[] { (a, b), (b, a) })
        {
            var expected = Unpruned(first, second);
            Assert.NotEmpty(expected);
            Assert.Equal(expected, CadPlanarGeometry.Intersections(first, second));
            var count = CadPlanarGeometry.TryIntersections(first, second, buffer);
            Assert.Equal(expected, buffer[..count].ToArray());
        }
    }

    [Fact]
    public void LongSegmentKeepsAnIntersectionJustPastItsEnd()
    {
        // 5e-6 past the end of a 100 m segment is t = 1 + 5e-11, inside Contains' slack, but farther than the
        // coordinate tolerance (16 * 1e-7) the pre-check used to pad by.
        var line = CadPlanarPrimitive.Line(new(0, 0), new(100_000, 0));
        var cutter = CadPlanarPrimitive.Line(new(100_000.000005, -1), new(100_000.000005, 1));

        var point = Assert.Single(CadPlanarGeometry.Intersections(line, cutter));
        Assert.Equal(new CadPointD(100_000.000005, 0), point);
        AssertPruningKeeps(line, cutter);
    }

    [Fact]
    public void LargeArcKeepsAnIntersectionJustPastItsEnd()
    {
        // The arc ends at (0, 1e5); a vertical line 5e-6 to its left meets the circle 5e-11 rad past the end.
        var arc = CadPlanarPrimitive.Arc(default, 100_000, 0, Math.PI / 2);
        var cutter = CadPlanarPrimitive.Line(new(-0.000005, 99_999), new(-0.000005, 100_001));

        Assert.Single(CadPlanarGeometry.Intersections(arc, cutter));
        AssertPruningKeeps(arc, cutter);
    }

    [Fact]
    public void LargeEllipticalArcKeepsAnIntersectionJustPastItsEnd()
    {
        var arc = CadPlanarPrimitive.EllipseArc(default, 200_000, 100_000, 0, 0, Math.PI / 2);
        var cutter = CadPlanarPrimitive.Line(new(-0.00001, 99_999), new(-0.00001, 100_001));

        Assert.Single(CadPlanarGeometry.Intersections(arc, cutter));
        AssertPruningKeeps(arc, cutter);
    }

    [Fact]
    public void PrunedResultsMatchTheFullComputationNearEndpointsAtLargeCoordinates()
    {
        var random = new Random(20261201);
        for (var i = 0; i < 300; i++)
        {
            var origin = new CadPointD(random.NextDouble() * 2e4 - 1e4, random.NextDouble() * 2e4 - 1e4);
            var size = 10_000 + random.NextDouble() * 190_000;
            // Ends on an axis direction, so the end is an edge of the bounds and the cutter's box only reaches
            // the subject's box through the overshoot.
            var endAngle = random.Next(4) * Math.PI / 2;
            var sweep = (random.Next(2) * 2 - 1) * (0.3 + random.NextDouble() * 1.2);
            var subject = (i % 3) switch
            {
                0 => CadPlanarPrimitive.Line(origin, origin + new CadVectorD(Math.Cos(endAngle), Math.Sin(endAngle)) * size),
                1 => CadPlanarPrimitive.Arc(origin, size, endAngle - sweep, sweep),
                _ => CadPlanarPrimitive.EllipseArc(origin, size, size * (0.4 + random.NextDouble() * 0.6), 0, endAngle - sweep, sweep)
            };

            // Cross just past the end: a parameter step between half of and almost all of Contains' slack,
            // which is farther than the coordinate tolerance alone.
            var tangent = subject.TangentAt(1);
            var unit = tangent * (1 / tangent.Length);
            var crossing = subject.End + tangent * (CadPlanarPrimitive.ParameterSlack * (0.5 + random.NextDouble() * 0.45));
            var normal = new CadVectorD(-unit.Y, unit.X);
            var cutter = CadPlanarPrimitive.Line(crossing - normal * 3, crossing + normal * 3);
            AssertPruningKeeps(subject, cutter);
        }
    }

    [Fact]
    public void DisjointPrimitivesAreStillPruned()
    {
        var line = CadPlanarPrimitive.Line(new(0, 0), new(100_000, 0));
        var far = CadPlanarPrimitive.Line(new(100_001, -1), new(100_001, 1));

        Assert.Empty(CadPlanarGeometry.Intersections(line, far));
        Assert.Empty(CadPlanarGeometry.Intersections(CadPlanarPrimitive.Arc(default, 10, 0, Math.PI / 2), far));
    }
}
