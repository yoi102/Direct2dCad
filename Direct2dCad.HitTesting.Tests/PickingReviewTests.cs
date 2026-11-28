using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting.Tests;

public sealed class PickingReviewTests
{
    private const double PickPixels = 3.0;

    // A 0.25 mm line is about 0.94 px wide, so its stroke adds about 0.47 px to the pick radius.
    private static readonly double StrokePixels = 0.25 * CadHitTestOptions.DefaultScreenUnitsPerMillimeter * 0.5;

    // Exact distances: a stroke padding of about 1e-12 world units.
    private static readonly CadHitTestOptions NoStroke = new()
    {
        KeepStrokeWidthScreenConstant = false,
        MinimumScreenStrokeWidth = 0,
        EntityLineWeightWorldScale = 1e-12
    };

    private static (CadDocument Document, CadBlockReference Reference) BlockWithLine(
        CadPointD start, CadPointD end, double scaleX, double scaleY, double rotation = 0, CadPointD? position = null)
    {
        var document = CadDocument.Create("Blocks");
        var definition = document.CreateBlockDefinition("Part", new CadPointD(3, -2));
        var line = document.AddLine(start, end);
        line.SetLineWeight(new CadLineWeight(0.25));
        document.MoveEntityToBlock(line.Id, definition);
        var reference = document.AddBlockReference(definition, position ?? new CadPointD(40, 25),
            rotationRadians: rotation, scaleX: scaleX, scaleY: scaleY);
        return (document, reference);
    }

    private static CadPointD WorldOf(CadDocument document, CadBlockReference reference, CadPointD local) =>
        CadBlockTransform.TransformPoint(document.GetBlock(reference.DefinitionBlockId), reference, local);

    [Theory]
    [InlineData(0.01)]
    [InlineData(10)]
    [InlineData(1000)]
    public void BlockPickDistanceOnScreenDoesNotDependOnInsertionScale(double scale)
    {
        var (document, reference) = BlockWithLine(new(0, 0), new(100, 0), scale, scale, rotation: 0.4);
        // The view zooms so that the block looks the same size whatever its insertion scale.
        var zoom = 1.0 / scale;
        var options = new CadHitTestOptions(zoom) { MinimumScreenStrokeWidth = 0 };
        var service = new CadHitTestService(document);
        var onLine = WorldOf(document, reference, new(50, 0));
        var normal = (WorldOf(document, reference, new(50, 1)) - onLine).Normalize();
        var radius = PickPixels + StrokePixels;

        bool Hit(double pixels) => service.HitTestEntityEdge(reference.Id, onLine + normal * (pixels / zoom),
            PickPixels / zoom, options, out _);

        Assert.True(Hit(radius - 0.1));
        Assert.False(Hit(radius + 0.1));
        // The query widening is the same screen-sized stroke padding, not the padding times the scale.
        Assert.Equal(StrokePixels / zoom, service.GetMaxStrokeHitPadding(options), 9);
        Assert.Equal(StrokePixels / zoom, service.GetStrokeHitPadding(reference, options), 9);
    }

    [Theory]
    [InlineData(1, 25, 0)]
    [InlineData(25, 1, 0.5)]
    [InlineData(-3, 12, 0.3)]
    [InlineData(4, -0.5, -1.1)]
    public void NonUniformAndMirroredBlocksMeasureThePickInWorldSpace(double scaleX, double scaleY, double rotation)
    {
        // The local line is diagonal, so a non-uniform scale changes both its direction and the local
        // metric; the pick radius must still be the world tolerance plus the stroke, in every direction.
        var (document, reference) = BlockWithLine(new(-10, -10), new(10, 10), scaleX, scaleY, rotation);
        var options = new CadHitTestOptions(2.0) { MinimumScreenStrokeWidth = 0 };
        var service = new CadHitTestService(document);
        var a = WorldOf(document, reference, new(-10, -10));
        var b = WorldOf(document, reference, new(10, 10));
        var onLine = new CadPointD((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        var normal = (b - a).Perpendicular().Normalize();
        var tolerance = PickPixels / options.ViewportZoom;
        var radius = tolerance + StrokePixels / options.ViewportZoom;

        Assert.True(service.HitTestEntityEdge(reference.Id, onLine + normal * (radius * 0.97), tolerance, options, out var hit));
        Assert.Equal(radius * 0.97, hit.Distance, 6);
        Assert.Equal([reference.Id, hit.LeafEntityId], hit.EntityPath);
        Assert.False(service.HitTestEntityEdge(reference.Id, onLine + normal * (radius * 1.03), tolerance, options, out _));
        Assert.False(service.HitTestEntityEdge(reference.Id, onLine - normal * (radius * 1.03), tolerance, options, out _));
    }

    [Fact]
    public void NonUniformBlockCircleIsPickedAlongItsStretchedOutline()
    {
        var document = CadDocument.Create("Stretched");
        var definition = document.CreateBlockDefinition("Hole", CadPointD.Origin);
        var circle = document.AddCircle(CadPointD.Origin, 10);
        document.MoveEntityToBlock(circle.Id, definition);
        var reference = document.AddBlockReference(definition, CadPointD.Origin, scaleX: 1, scaleY: 5);

        // In world space the circle is an ellipse with semi-axes 10 and 50.
        Assert.True(CadEntityHitTester.HitTestEdge(document, reference, new(0, 50.9), 1, NoStroke, out _));
        Assert.False(CadEntityHitTester.HitTestEdge(document, reference, new(0, 51.5), 1, NoStroke, out _));
        Assert.True(CadEntityHitTester.HitTestEdge(document, reference, new(10.9, 0), 1, NoStroke, out _));
        Assert.False(CadEntityHitTester.HitTestEdge(document, reference, new(11.5, 0), 1, NoStroke, out _));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.65)]
    [InlineData(-2.2)]
    public void EllipseEdgeUsesTheTrueNearestPoint(double rotation)
    {
        var document = CadDocument.Create("Ellipse");
        var ellipse = document.AddEllipse(new CadPointD(7, -3), 10, 2);
        ellipse.SetRotation(rotation);
        // 0.3 inside the flat side at x = 5: the parameter-angle shortcut measured 0.75 here.
        var y = 2 * Math.Sqrt(1 - 0.25) - 0.3;
        var point = CadMatrixD.CreateRotation(rotation, ellipse.Center).TransformPoint(new CadPointD(7 + 5, -3 + y));

        Assert.True(CadEntityHitTester.HitTestEdge(document, ellipse, point, 0.5, NoStroke, out var hit));
        Assert.Equal(BruteForceDistance(t => ellipse.GetPointAtAngle(t), 0, Math.PI * 2, point), hit.Distance, 6);
        Assert.True(hit.Distance < 0.3);
    }

    [Fact]
    public void EllipticalArcEdgeUsesTheTrueNearestPointWithinItsRange()
    {
        var document = CadDocument.Create("Arc");
        var arc = document.AddEllipseArc(CadPointD.Origin, 10, 2, 0, Math.PI / 2);
        arc.SetRotation(0.4);
        var rotate = CadMatrixD.CreateRotation(0.4, CadPointD.Origin);
        var y = 2 * Math.Sqrt(1 - 0.25) - 0.3;

        Assert.True(CadEntityHitTester.HitTestEdge(document, arc, rotate.TransformPoint(new(5, y)), 0.5, NoStroke, out var hit));
        Assert.True(hit.Distance < 0.3);
        // The mirror point is as close to the full ellipse but outside the arc's range.
        Assert.False(CadEntityHitTester.HitTestEdge(document, arc, rotate.TransformPoint(new(-5, y)), 0.5, NoStroke, out _));
        // Just past the arc's end the nearest point is the endpoint.
        var beyondStart = rotate.TransformPoint(new(10.2, -0.2));
        Assert.True(CadEntityHitTester.HitTestEdge(document, arc, beyondStart, 0.5, NoStroke, out hit));
        Assert.Equal(beyondStart.DistanceTo(arc.StartPoint), hit.Distance, 6);
    }

    [Fact]
    [Trait("Category", "Scale")] // 300 cases against 200k-sample brute force: about 15 s.
    public void EllipseDistanceMatchesBruteForceForEccentricEllipsesAndArcs()
    {
        var random = new Random(20261123);
        var document = CadDocument.Create("Random");
        for (var i = 0; i < 300; i++)
        {
            var rx = Math.Pow(10, random.NextDouble() * 3 - 1);
            var ry = rx * Math.Pow(10, -random.NextDouble() * 2.5);
            var rotation = random.NextDouble() * 7 - 3.5;
            var start = random.NextDouble() * 7 - 3.5;
            var sweep = (random.NextDouble() * 2 - 1) * Math.PI * 1.9;
            var center = new CadPointD(random.NextDouble() * 100 - 50, random.NextDouble() * 100 - 50);
            var point = center + new CadVectorD((random.NextDouble() * 2.4 - 1.2) * rx, (random.NextDouble() * 2.4 - 1.2) * rx);
            var arc = document.AddEllipseArc(center, rx, ry, start, sweep);
            arc.SetRotation(rotation);
            var expected = BruteForceDistance(arc.GetPointAtAngle, arc.StartAngleRadians, arc.SweepAngleRadians, point);

            Assert.True(CadEntityHitTester.HitTestEdge(document, arc, point, 1e6, NoStroke, out var hit));
            Assert.True(Math.Abs(expected - hit.Distance) <= 1e-6 * Math.Max(1, expected), $"#{i} rx={rx:R} ry={ry:R} rot={arc.RotationRadians:R} start={arc.StartAngleRadians:R} sweep={arc.SweepAngleRadians:R} c={center} p={point} exp={expected:R} act={hit.Distance:R}");
        }
    }

    [Fact]
    public void BlockChildrenOnHiddenOrFrozenLayersOrHiddenThemselvesAreNotPicked()
    {
        var document = CadDocument.Create("Layers");
        var frozen = document.CreateLayer("Frozen", CadColor.Red, CadLineWeight.Default);
        var hidden = document.CreateLayer("Hidden", CadColor.Red, CadLineWeight.Default);
        var fill = document.CreateSolidFillStyle("Solid", CadColor.Green);
        var definition = document.CreateBlockDefinition("Mixed", CadPointD.Origin);
        var frozenLine = document.AddLine(new(0, 0), new(10, 0), frozen);
        var hiddenCircle = document.AddCircle(new(30, 0), 5, hidden, fillStyleId: fill);
        var invisibleLine = document.AddLine(new(0, 20), new(10, 20));
        invisibleLine.SetVisible(false);
        var visibleLine = document.AddLine(new(0, 40), new(10, 40));
        foreach (var child in new CadEntity[] { frozenLine, hiddenCircle, invisibleLine, visibleLine })
            document.MoveEntityToBlock(child.Id, definition);
        var reference = document.AddBlockReference(definition, CadPointD.Origin);
        document.GetLayer(frozen).SetFrozen(true);
        document.GetLayer(hidden).SetVisible(false);
        var service = new CadHitTestService(document);

        Assert.False(service.HitTestEntityEdge(reference.Id, new(5, 0), 0.5, out _));
        Assert.False(service.HitTestEntityEdge(reference.Id, new(35, 0), 0.5, out _));
        Assert.False(service.HitTestEntityFill(reference.Id, new(30, 0), out _));
        Assert.False(service.HitTestEntityEdge(reference.Id, new(5, 20), 0.5, out _));
        Assert.True(service.HitTestEntityEdge(reference.Id, new(5, 40), 0.5, out var hit));
        Assert.Equal(visibleLine.Id, hit.LeafEntityId);

        // Content on layer 0 draws on its reference's layer, so layer 0's own state does not hide it.
        document.GetLayer(LayerId.Default).SetVisible(false);
        var shown = document.CreateLayer("Shown", CadColor.Red, CadLineWeight.Default);
        var other = document.AddBlockReference(definition, new(100, 0), shown);
        Assert.True(service.HitTestEntityEdge(other.Id, new(105, 40), 0.5, out _));
    }

    [Fact]
    public void RegionWithoutEdgesIsNotHitAndDoesNotThrow()
    {
        // The public API rejects empty contours; a damaged file or a future edit could still produce one.
        var document = CadDocument.Create("Empty region");
        var region = document.AddRegion([new CadRegionContour([
            CadPlanarPrimitive.Line(new(0, 0), new(10, 0)),
            CadPlanarPrimitive.Line(new(10, 0), new(10, 10)),
            CadPlanarPrimitive.Line(new(10, 10), new(0, 0))])]);
        typeof(CadRegion).GetProperty(nameof(CadRegion.Contours))!.SetValue(region, Array.Empty<CadRegionContour>());

        Assert.False(CadEntityHitTester.HitTestEdge(document, region, new(5, 0), 1, out _));
        Assert.False(new CadHitTestService(document).HitTestEntityEdge(region.Id, new(5, 0), 1, out _));
    }

    [Fact]
    public void DimensionWithoutStrokesIsNotHitAndDoesNotThrow()
    {
        var document = CadDocument.Create("Empty dimension");
        var dimension = document.AddDimension(new CadDimensionDefinition(CadDimensionKind.Aligned,
            [new(new(0, 0)), new(new(10, 0))], new CadPointD(5, 5), new CadDimensionStyle()));
        typeof(CadDimension)
            .GetField("_strokes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(dimension, Array.Empty<Db.Data.Text.CadStrokeTextSegment>());

        Assert.False(CadEntityHitTester.HitTestEdge(document, dimension, new(5, 5), 1, out _));
    }

    [Fact]
    [Trait("Category", "Perf")]
    public void SplinePickWorkStaysBoundedWhenZoomedFarIn()
    {
        var document = CadDocument.Create("Spline");
        var fitPoints = Enumerable.Range(0, 400)
            .Select(i => new CadPointD(i * 25.0, 40 * Math.Sin(i * 0.7)))
            .ToArray();
        var spline = document.AddSpline(fitPoints);
        var onCurve = spline.Nurbs.Evaluate(spline.Nurbs.ParameterStart +
            (spline.Nurbs.ParameterEnd - spline.Nurbs.ParameterStart) * 0.613);
        // About a million pixels per unit: the old 0.1 x tolerance tessellation ran into its node budget.
        const double tolerance = 3e-6;
        CadEntityHitTester.HitTestEdge(document, spline, onCurve, tolerance, NoStroke, out _);

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            Assert.True(CadEntityHitTester.HitTestEdge(document, spline, onCurve, tolerance, NoStroke, out var hit));
            Assert.True(hit.Distance <= 1e-7);
            Assert.False(CadEntityHitTester.HitTestEdge(document, spline, new(onCurve.X, onCurve.Y + 1e-4), tolerance, NoStroke, out _));
        }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"40 deep-zoom spline picks took {watch.Elapsed}.");
    }

    [Fact]
    public void PickingWorksAtFarCoordinates()
    {
        const double far = 1e8;
        var document = CadDocument.Create("Far");
        var line = document.AddLine(new(far, far), new(far + 10, far + 5));
        var polyline = document.AddPolyline([new(far, far + 100), new(far + 10, far + 100), new(far + 10, far + 110)]);
        var ellipse = document.AddEllipse(new(far + 200, far), 10, 2);
        ellipse.SetRotation(0.3);
        var spline = document.AddSpline([new(far + 300, far), new(far + 310, far + 8), new(far + 320, far)]);
        var definition = document.CreateBlockDefinition("Far part", new(far, far));
        var child = document.AddLine(new(far, far), new(far + 10, far));
        document.MoveEntityToBlock(child.Id, definition);
        var reference = document.AddBlockReference(definition, new(far + 400, far), rotationRadians: 0.5, scaleX: 2, scaleY: 2);
        var service = new CadHitTestService(document);

        var mid = new CadPointD(far + 5, far + 2.5);
        var normal = new CadVectorD(-5, 10).Normalize();
        Assert.True(service.HitTestEntityEdge(line.Id, mid + normal * 0.009, 0.01, NoStroke, out _));
        Assert.False(service.HitTestEntityEdge(line.Id, mid + normal * 0.011, 0.01, NoStroke, out _));
        Assert.True(service.HitTestEntityEdge(polyline.Id, new(far + 10.009, far + 105), 0.01, NoStroke, out _));
        Assert.False(service.HitTestEntityEdge(polyline.Id, new(far + 10.011, far + 105), 0.01, NoStroke, out _));
        var tip = ellipse.GetPointAtAngle(0);
        var outward = new CadVectorD(Math.Cos(0.3), Math.Sin(0.3));
        Assert.True(service.HitTestEntityEdge(ellipse.Id, tip + outward * 0.009, 0.01, NoStroke, out _));
        Assert.False(service.HitTestEntityEdge(ellipse.Id, tip + outward * 0.011, 0.01, NoStroke, out _));
        var top = spline.Nurbs.EvaluateNormalized(0.5);
        Assert.True(service.HitTestEntityEdge(spline.Id, top, 0.01, NoStroke, out _));
        Assert.False(service.HitTestEntityEdge(spline.Id, new(top.X, top.Y + 0.5), 0.01, NoStroke, out _));
        var onChild = WorldOf(document, reference, new(far + 5, far));
        var childNormal = new CadVectorD(-Math.Sin(0.5), Math.Cos(0.5));
        Assert.True(service.HitTestEntityEdge(reference.Id, onChild + childNormal * 0.009, 0.01, NoStroke, out _));
        Assert.False(service.HitTestEntityEdge(reference.Id, onChild + childNormal * 0.011, 0.01, NoStroke, out _));
    }

    [Fact]
    public void PolylinesWithZeroLengthSegmentsArePickedNormally()
    {
        var document = CadDocument.Create("Repeated points");
        var polyline = document.AddPolyline([new(0, 0), new(0, 0), new(10, 0), new(10, 0), new(10, 10), new(10, 10)], true);
        var collapsed = document.AddPolyline([new(50, 50), new(50, 50), new(50, 50)]);

        Assert.True(CadEntityHitTester.HitTestEdge(document, polyline, new(5, 0.05), 0.1, NoStroke, out var hit));
        Assert.Equal(0.05, hit.Distance, 9);
        Assert.True(CadEntityHitTester.HitTestEdge(document, polyline, new(10.05, 5), 0.1, NoStroke, out _));
        Assert.True(CadEntityHitTester.HitTestEdge(document, polyline, new(5, 5.05), 0.1, NoStroke, out _));
        Assert.False(CadEntityHitTester.HitTestEdge(document, polyline, new(5, 2), 0.1, NoStroke, out _));
        Assert.True(CadEntityHitTester.HitTestEdge(document, collapsed, new(50, 50.05), 0.1, NoStroke, out hit));
        Assert.Equal(0.05, hit.Distance, 9);
        Assert.False(CadEntityHitTester.HitTestEdge(document, collapsed, new(50, 50.2), 0.1, NoStroke, out _));
    }

    private static double BruteForceDistance(Func<double, CadPointD> curve, double start, double sweep, CadPointD point)
    {
        const int samples = 200_000;
        var best = double.PositiveInfinity;
        var bestIndex = 0;
        for (var i = 0; i <= samples; i++)
        {
            var distance = curve(start + sweep * i / samples).DistanceTo(point);
            if (distance < best)
            {
                best = distance;
                bestIndex = i;
            }
        }

        // Refine around the best sample by ternary search.
        var low = start + sweep * Math.Max(0, bestIndex - 1) / samples;
        var high = start + sweep * Math.Min(samples, bestIndex + 1) / samples;
        for (var i = 0; i < 100; i++)
        {
            var a = low + (high - low) / 3;
            var b = high - (high - low) / 3;
            if (curve(a).DistanceTo(point) < curve(b).DistanceTo(point))
                high = b;
            else
                low = a;
        }
        return Math.Min(best, curve((low + high) / 2).DistanceTo(point));
    }
}
