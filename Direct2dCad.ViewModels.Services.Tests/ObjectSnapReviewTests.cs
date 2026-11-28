using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.ViewModels.Services.Snapping;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class ObjectSnapReviewTests(ITestOutputHelper output)
{
    private sealed class Fixture
    {
        private readonly double _zoom;
        private CadEditor? _editor;
        public Fixture(double zoom = 20)
        {
            Document = CadDocument.Create("snap review");
            _zoom = zoom;
        }
        public CadDocument Document { get; }
        // Built on first use so the spatial index holds the entities each test adds to the document.
        public CadEditor Editor { get { if (_editor is null) { _editor = new CadEditor(Document); _editor.Viewport.SetView(_zoom, default); } return _editor; } }
        public CadObjectSnapController Snap { get; } = new();
        public CadObjectSnapModes Modes { set => Document.ViewSettings.Snap = Document.ViewSettings.Snap with { Modes = value }; }
        public CadPointD Resolve(CadPointD pointer, CadPointD? anchor = null) =>
            Snap.Resolve(Document, Editor.ActiveOwnerBlockId, Editor.Viewport, Editor.SpatialIndex.Query, pointer, anchor);
        public CadPointD ResolveMemo(CadPointD pointer, long version = 1) =>
            Snap.Resolve(Document, version, Editor.ActiveOwnerBlockId, Editor.Viewport, Editor.SpatialIndex.Query, pointer, null, out _);
    }

    [Fact]
    public void CyclingFromEndpointToMidpointHoldsAcrossResolvesAndSmallMovesThenResets()
    {
        var f = new Fixture(); f.Document.AddLine(default, new(.4, 0));
        f.Modes = CadObjectSnapModes.Endpoint | CadObjectSnapModes.Midpoint;
        f.ResolveMemo(new(.05, .05));
        Assert.Equal(CadObjectSnapModes.Endpoint, f.Snap.Current!.Kind);
        while (f.Snap.Current!.Kind != CadObjectSnapModes.Midpoint) f.Snap.Cycle();
        // The overlay frame resolves the same pointer again; the cycled choice must survive it.
        Assert.Equal(new CadPointD(.2, 0), f.ResolveMemo(new(.05, .05)));
        Assert.Equal(new CadPointD(.2, 0), f.ResolveMemo(new(.06, .04)));
        Assert.Equal(CadObjectSnapModes.Midpoint, f.Snap.Current!.Kind);
        // Gone from the hysteresis band: the choice resets to normal priority.
        Assert.Equal(new CadPointD(5, 5), f.ResolveMemo(new(5, 5)));
        Assert.Null(f.Snap.Current);
        Assert.Equal(CadPointD.Origin, f.ResolveMemo(new(.05, .05)));
    }

    [Fact]
    public void CyclingToNearestFollowsThePointerAlongTheSameCurve()
    {
        var f = new Fixture(); f.Document.AddLine(default, new(10, 0));
        f.Modes = CadObjectSnapModes.Endpoint | CadObjectSnapModes.Nearest;
        f.ResolveMemo(new(.2, .05));
        Assert.Equal(CadObjectSnapModes.Endpoint, f.Snap.Current!.Kind);
        f.Snap.Cycle();
        Assert.Equal(CadObjectSnapModes.Nearest, f.Snap.Current!.Kind);
        Assert.Equal(new CadPointD(.2, 0), f.ResolveMemo(new(.2, .05)));
        Assert.Equal(new CadPointD(.25, 0), f.ResolveMemo(new(.25, .05)));
        Assert.Equal(CadObjectSnapModes.Nearest, f.Snap.Current!.Kind);
    }

    private static CadPointD[] Zigzag(int segments) =>
        Enumerable.Range(0, segments + 1).Select(i => new CadPointD(i * 10, i % 2 * 10)).ToArray();

    [Theory]
    [InlineData(300)]
    [InlineData(600)]
    [InlineData(999)]
    public void LongPolylineOffersNearestIntersectionAndPerpendicularOnLateSegments(int segment)
    {
        var f = new Fixture(); f.Document.AddPolyline(Zigzag(1000));
        var a = new CadPointD(segment * 10, segment % 2 * 10); var b = new CadPointD(segment * 10 + 10, (segment + 1) % 2 * 10);
        var middle = new CadPointD((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        var normal = (b - a).Normalize().Perpendicular();
        f.Document.AddLine(middle + normal * 5, middle - normal * 5);

        f.Modes = CadObjectSnapModes.Nearest;
        var pointer = middle + (b - a).Normalize() * 2 + normal * .1;
        Assert.InRange(f.Resolve(pointer).DistanceTo(middle + (b - a).Normalize() * 2), 0, 1e-9);
        f.Snap.Clear(); f.Modes = CadObjectSnapModes.Intersection;
        Assert.InRange(f.Resolve(middle + new CadVectorD(.1, .05)).DistanceTo(middle), 0, 1e-9);
        f.Snap.Clear(); f.Modes = CadObjectSnapModes.Perpendicular;
        var anchor = middle + (b - a).Normalize() * 1 + normal * 30;
        var foot = middle + (b - a).Normalize() * 1;
        Assert.InRange(f.Resolve(foot + normal * .1, anchor).DistanceTo(foot), 0, 1e-9);
    }

    [Fact]
    public void LongArcContourOffersTangentOnLateArcs()
    {
        var f = new Fixture();
        var edges = Enumerable.Range(0, 400).Select(i => CadPlanarPrimitive.Arc(new(i * 2 + 1, 0), 1, Math.PI, -Math.PI)).ToList();
        edges.AddRange([CadPlanarPrimitive.Line(new(800, 0), new(800, -10)), CadPlanarPrimitive.Line(new(800, -10), new(0, -10)),
            CadPlanarPrimitive.Line(new(0, -10), new(0, 0))]);
        f.Document.AddRegion([new CadRegionContour(edges)]);
        f.Modes = CadObjectSnapModes.Tangent;
        var center = new CadPointD(301 * 2 + 1, 0); var anchor = center + new CadVectorD(0, 5);
        var angle = Math.PI / 2 - Math.Acos(1 / 5d); var tangent = CadPlanarPrimitive.Point(center, 1, angle);
        var actual = f.Resolve(tangent + new CadVectorD(.02, .02), anchor);
        Assert.Equal(CadObjectSnapModes.Tangent, f.Snap.Current?.Kind);
        Assert.InRange(actual.DistanceTo(tangent), 0, 1e-9);
    }

    [Fact]
    [Trait("Category", "Perf")]
    public void PerMoveCostOnAHundredThousandVertexPolylineStaysSmall()
    {
        var f = new Fixture(); f.Document.AddPolyline(Zigzag(100_000));
        f.Modes = CadObjectSnapModes.Endpoint | CadObjectSnapModes.Midpoint | CadObjectSnapModes.Nearest |
            CadObjectSnapModes.Intersection | CadObjectSnapModes.Perpendicular;
        for (var i = 0; i < 5; i++) f.Resolve(new(i * 20 + 3, 3.05), new(0, 30));
        const int moves = 50;
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < moves; i++)
        {
            f.Resolve(new(50_000 + i * 20 + 3, 3.05), new(0, 30));
            Assert.NotNull(f.Snap.Current);
        }
        watch.Stop();
        var perMove = watch.Elapsed.TotalMilliseconds / moves;
        output.WriteLine($"Per-move resolve on a 100k-vertex polyline: {perMove:F3} ms");
        // Debug, measured: 52 ms per move at 4b4abf8 (every segment collected and walked), about 1 ms with the bounds scan.
        Assert.InRange(perMove, 0, 10);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullCircleAndEllipseOfferQuadrantsButNoMidpoint(bool ellipse)
    {
        var f = new Fixture();
        if (ellipse) f.Document.AddEllipse(default, 10, 5); else f.Document.AddCircle(default, 10);
        f.Modes = CadObjectSnapModes.Midpoint | CadObjectSnapModes.Quadrant;
        Assert.InRange(f.Resolve(new(-10.05, .02)).DistanceTo(new(-10, 0)), 0, 1e-9);
        Assert.Equal(CadObjectSnapModes.Quadrant, f.Snap.Current!.Kind);
        Assert.DoesNotContain(f.Snap.Candidates, c => c.Kind == CadObjectSnapModes.Midpoint);
        foreach (var quadrant in new CadPointD[] { new(10, 0), new(0, ellipse ? 5 : 10), new(0, ellipse ? -5 : -10) })
        {
            f.Snap.Clear();
            Assert.InRange(f.Resolve(quadrant + new CadVectorD(.02, .03)).DistanceTo(quadrant), 0, 1e-9);
            Assert.Equal(CadObjectSnapModes.Quadrant, f.Snap.Current!.Kind);
        }
        f.Snap.Clear(); f.Modes = CadObjectSnapModes.Midpoint;
        Assert.Equal(new CadPointD(-10.05, .02), f.Resolve(new(-10.05, .02)));
    }

    private static double DistanceToSpline(CadSpline spline, CadPointD point)
    {
        var nurbs = spline.Nurbs; var best = double.MaxValue;
        for (var i = 0; i <= 200_000; i++)
            best = Math.Min(best, nurbs.Evaluate(nurbs.ParameterStart + (nurbs.ParameterEnd - nurbs.ParameterStart) * i / 200_000).DistanceTo(point));
        return best;
    }

    [Fact]
    public void SplineOffersNearestAndIntersectionSnaps()
    {
        var f = new Fixture();
        var spline = f.Document.AddSpline([new(0, 0), new(10, 8), new(20, -4), new(30, 6)]);
        f.Document.AddLine(new(15, -20), new(15, 20));
        var nurbs = spline.Nurbs; var onCurve = nurbs.Evaluate(nurbs.ParameterStart + (nurbs.ParameterEnd - nurbs.ParameterStart) * .2);
        f.Modes = CadObjectSnapModes.Nearest;
        var nearest = f.Resolve(onCurve + new CadVectorD(.1, -.1));
        Assert.Equal(CadObjectSnapModes.Nearest, f.Snap.Current?.Kind);
        Assert.InRange(DistanceToSpline(spline, nearest), 0, 1e-3);
        Assert.InRange(nearest.DistanceTo(onCurve), 0, .3);

        f.Snap.Clear(); f.Modes = CadObjectSnapModes.Intersection;
        var crossing = Enumerable.Range(0, 100_001).Select(i => nurbs.Evaluate(nurbs.ParameterStart + (nurbs.ParameterEnd - nurbs.ParameterStart) * i / 100_000))
            .MinBy(p => Math.Abs(p.X - 15));
        var intersection = f.Resolve(crossing + new CadVectorD(.1, .1));
        Assert.Equal(CadObjectSnapModes.Intersection, f.Snap.Current?.Kind);
        Assert.Equal(15, intersection.X, 9);
        Assert.InRange(DistanceToSpline(spline, intersection), 0, 1e-3);
    }

    [Theory]
    [InlineData(0, 3, 3)]
    [InlineData(Math.PI / 6, 3, 3)]
    [InlineData(0, 4, 2)]
    public void RoundedRectangleOffersSideCornerAndCenterSnaps(double rotation, double rx, double ry)
    {
        var f = new Fixture();
        var rectangle = f.Document.AddRectangle(CadRectD.FromLTRB(0, 0, 20, 10), rx, ry); rectangle.SetRotation(rotation);
        CadPointD World(double x, double y) => rectangle.GeometryTransform.TransformPoint(new(x, y));
        CadPointD Resolve(CadObjectSnapModes mode, CadPointD expected)
        {
            f.Snap.Clear(); f.Modes = mode;
            var actual = f.Resolve(expected + new CadVectorD(.03, -.02));
            Assert.Equal(mode, f.Snap.Current?.Kind);
            return actual;
        }
        Assert.InRange(Resolve(CadObjectSnapModes.Endpoint, World(rx, 0)).DistanceTo(World(rx, 0)), 0, 1e-9);
        Assert.InRange(Resolve(CadObjectSnapModes.Midpoint, World(10, 0)).DistanceTo(World(10, 0)), 0, 1e-9);
        Assert.InRange(Resolve(CadObjectSnapModes.Center, World(20 - rx, 10 - ry)).DistanceTo(World(20 - rx, 10 - ry)), 0, 1e-9);
        var corner = World(20 - rx + rx * Math.Cos(Math.PI / 4), 10 - ry + ry * Math.Sin(Math.PI / 4));
        var nearest = Resolve(CadObjectSnapModes.Nearest, corner);
        var local = rectangle.ToLocal(nearest) - new CadPointD(20 - rx, 10 - ry);
        Assert.Equal(1, local.X * local.X / (rx * rx) + local.Y * local.Y / (ry * ry), 6);
    }
}
