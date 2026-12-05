using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>What an independent check of the 2026-12-04 review fixes found wrong in them.</summary>
public sealed class ReviewFollowUpCommandsTests
{
    [Theory]
    [InlineData(-20, true)]
    [InlineData(20, true)]
    [InlineData(-20, false)]
    [InlineData(20, false)]
    public void AFilletBetweenAFullCircleAndALineIsTheShortArcWhicheverIsPickedFirst(double pickDegrees, bool circleFirst)
    {
        // A full circle is filleted without trimming, so it has no kept end to say which way round the fillet
        // goes. Its parameter starts at 0 degrees, where this corner is: reading a kept end off it gave a 275
        // degree arc round the far side of the fillet circle for a pick below the line.
        var document = CadDocument.Create("Circle fillet");
        var circle = document.AddCircle(new(0, 0), 10);
        var line = document.AddLine(new(-30, 0), new(30, 0));
        var radians = pickDegrees * Math.PI / 180;
        var onCircle = new CadPointD(10 * Math.Cos(radians), 10 * Math.Sin(radians));
        var onLine = new CadPointD(14, 0);

        var plan = circleFirst
            ? CadCurveEditing.Corner(circle, line, onCircle, onLine, 1, 1, fillet: true, trim: false)
            : CadCurveEditing.Corner(line, circle, onLine, onCircle, 1, 1, fillet: true, trim: false);

        Assert.Empty(plan.Replacements);
        var fillet = Assert.Single(Assert.Single(plan.Creations).Shape.Segments);
        Assert.Equal(1, fillet.Radius, 9);
        // Outside the circle on the side of the pick, touching the circle and the line.
        Assert.Equal(11, fillet.Center.DistanceTo(new(0, 0)), 9);
        Assert.Equal(Math.Sign(pickDegrees), Math.Sign(fillet.Center.Y));
        Assert.InRange(Math.Abs(fillet.Sweep), 1.3, 1.6);
        // One end on the circle, the other on the line.
        Assert.True(OnCurve(fillet.Start, circle) && OnCurve(fillet.End, line) || OnCurve(fillet.Start, line) && OnCurve(fillet.End, circle),
            $"The fillet runs from {fillet.Start} to {fillet.End}.");
    }

    [Fact]
    public void AFilletLongerThanHalfATurnRunsOnSmoothlyAtBothEnds()
    {
        var (document, line, arc, arcCenter) = LineAndArc();
        // Picked before the tangent point: the arc's kept part is the one the fillet runs into.
        var pick = OnArc(arcCenter, -80);

        var plan = CadCurveEditing.Corner(line, arc, new(2, 0), pick, 2, 2, fillet: true, trim: true);

        var fillet = Assert.Single(Assert.Single(plan.Creations).Shape.Segments);
        Assert.True(fillet.Sweep > Math.PI, $"sweep {fillet.Sweep}");
        var keptLine = Assert.Single(Assert.Single(plan.Replacements.Single(r => r.SourceId == line.Id).Shapes).Segments);
        var keptArc = Assert.Single(Assert.Single(plan.Replacements.Single(r => r.SourceId == arc.Id).Shapes).Segments);
        AssertSmooth(keptLine, fillet, fillet.Start);
        AssertSmooth(keptArc, fillet, fillet.End);
        _ = document;
    }

    [Fact]
    public void AFilletWhoseTwoCurvesDisagreeOnItsDirectionIsTheShortArc()
    {
        // Picked beyond the tangent point, the arc's kept part leaves the fillet circle the other way round than
        // the line's arrives: no arc is smooth at both ends. The long one was chosen on the line's word alone and
        // doubled back on the arc after 225 degrees.
        var (_, line, arc, arcCenter) = LineAndArc();

        var plan = CadCurveEditing.Corner(line, arc, new(2, 0), OnArc(arcCenter, 0), 2, 2, fillet: true, trim: true);

        var fillet = Assert.Single(Assert.Single(plan.Creations).Shape.Segments);
        Assert.True(Math.Abs(fillet.Sweep) < Math.PI, $"sweep {fillet.Sweep}");
    }

    [Fact]
    public void RotatedHatchedFramesShareAStyleOnlyWhenTheirFillsLandTheSame()
    {
        // The lookup of an existing hatch style is keyed by the origin too. Frames that end up with the same
        // angle and origin still share one style; others get their own.
        var document = CadDocument.Create("Hatch styles");
        var pattern = document.CreateHatchPattern("Lines", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 1))]);
        var hatch = document.CreateHatchFillStyle("Fill", pattern, CadColor.Black, 1.0, 0.0, new CadPointD(0.25, -0.5));
        var first = document.AddPolyline([new(0, 0), new(10, 0), new(10, 6), new(0, 6)], true, fillStyleId: hatch);
        // The same shape elsewhere: its fill lands the same way against its own bounds.
        var twin = document.AddPolyline([new(70, -20), new(80, -20), new(80, -14), new(70, -14)], true, fillStyleId: hatch);
        var other = document.AddPolyline([new(40, 3), new(52, 3), new(52, 8), new(40, 8)], true, fillStyleId: hatch);

        var command = new RotateEntitiesCommand([first.Id, twin.Id, other.Id], new(1, 2), Math.PI / 6);
        command.Execute(document);

        Assert.NotEqual(hatch, first.FillStyleId);
        Assert.Equal(first.FillStyleId, twin.FillStyleId);
        Assert.NotEqual(first.FillStyleId, other.FillStyleId);
        var styles = document.Styles.Values.OfType<CadHatchFillStyle>().Count();
        command.Undo(document);
        Assert.Equal([hatch, hatch, hatch], new[] { first.FillStyleId, twin.FillStyleId, other.FillStyleId });
        Assert.Equal(styles - 2, document.Styles.Values.OfType<CadHatchFillStyle>().Count());
    }

    [Fact]
    [Trait("Category", "Perf")]
    public void RotatingManyHatchedFramesDoesNotCompareEveryNewStyleWithEveryOther()
    {
        // Each frame has a width of its own, so each gets a hatch style of its own (same angle, its own origin). Looked up by angle alone, the
        // n-th was compared with the n - 1 before it: 20,000 frames took 2 s and 40,000 took 13 s; they take 0.06 s and
        // 0.14 s. The bound leaves room for a slow machine and still fails on the quadratic lookup.
        var document = CadDocument.Create("Many hatches");
        var pattern = document.CreateHatchPattern("Lines", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 1))]);
        var hatch = document.CreateHatchFillStyle("Fill", pattern, CadColor.Black);
        var ids = new List<EntityId>();
        for (var i = 0; i < 40_000; i++)
        {
            var x = i % 200 * 12.5;
            var y = i / 200 * 7.25;
            var width = 10 + i * 0.0001;
            ids.Add(document.AddPolyline([new(x, y), new(x + width, y), new(x + width, y + 6), new(x, y + 6)], true, fillStyleId: hatch).Id);
        }

        var watch = Stopwatch.StartNew();
        new RotateEntitiesCommand(ids, new(0, 0), Math.PI / 6).Execute(document);
        watch.Stop();

        Assert.True(document.Styles.Values.OfType<CadHatchFillStyle>().Count() > 30_000);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Rotating 40,000 hatched frames took {watch.Elapsed.TotalSeconds:F1} s.");
    }
    [Fact]
    public void UndoingAPolarArrayOfAHatchedFrameTakesBackEveryStyleItMade()
    {
        var document = CadDocument.Create("Polar hatch");
        var pattern = document.CreateHatchPattern("Lines", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 1))]);
        var hatch = document.CreateHatchFillStyle("Fill", pattern, CadColor.Black);
        var frame = document.AddPolyline([new(20, 0), new(30, 0), new(30, 6), new(20, 6)], true, fillStyleId: hatch);
        var stylesBefore = document.Styles.Keys.Order().ToArray();
        var command = new ArrayEntitiesCommand([frame.Id], new(0, 0), 24, Math.PI * 2);

        command.Execute(document);
        // Each turned copy draws its hatch turned with it, through a style of its own.
        Assert.Equal(23, document.Styles.Count - stylesBefore.Length);
        command.Undo(document);
        Assert.Equal(stylesBefore, document.Styles.Keys.Order());
        Assert.Equal(hatch, frame.FillStyleId);

        command.Execute(document);
        Assert.Equal(23, document.Styles.Count - stylesBefore.Length);
        Assert.All(command.CreatedEntityIds, id => Assert.True(document.Styles.ContainsKey(document.GetEntity(id).GetFillStyleId()!.Value)));
        command.Undo(document);
        Assert.Equal(stylesBefore, document.Styles.Keys.Order());
    }

    [Fact]
    [Trait("Category", "Perf")]
    public void UndoingAPolarArrayLooksForUnusedStylesOnceNotOncePerCopy()
    {
        // Each of the 999 turned copies made a fill style and, undone, read every entity of the drawing to see
        // whether the style was still used: 999 passes over 300,000 entities.
        var document = CadDocument.Create("Polar hatch in a large drawing");
        for (var i = 0; i < 300_000; i++)
            document.AddLine(new(i % 1000, i / 1000), new(i % 1000 + 0.5, i / 1000 + 0.5));
        var pattern = document.CreateHatchPattern("Lines", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 1))]);
        var hatch = document.CreateHatchFillStyle("Fill", pattern, CadColor.Black);
        var frame = document.AddPolyline([new(2000, 0), new(2010, 0), new(2010, 6), new(2000, 6)], true, fillStyleId: hatch);
        var command = new ArrayEntitiesCommand([frame.Id], new(1500, 0), 1000, Math.PI * 2);
        command.Execute(document);

        // Measured against one such pass on this machine, so the bound holds on a slow one and still fails on 999.
        var onePass = Enumerable.Range(0, 5).Min(_ =>
        {
            var pass = Stopwatch.StartNew();
            document.GetLiveStyleIdsInUse();
            return pass.Elapsed;
        });

        var watch = Stopwatch.StartNew();
        command.Undo(document);
        watch.Stop();

        Assert.True(watch.Elapsed < onePass * 150 + TimeSpan.FromMilliseconds(100),
            $"Undoing the array took {watch.Elapsed.TotalMilliseconds:F0} ms; one pass over the drawing takes {onePass.TotalMilliseconds:F1} ms.");
    }


    [Fact]
    public void EditingAnEntityOfAReadOnlyDrawingSaysTheDrawingIsReadOnly()
    {
        var document = CadDocument.Create("Read only");
        var line = document.AddLine(new(0, 0), new(10, 0));
        document.SetCompatibilityReadOnly("Opened from a newer version.");

        var exception = Assert.Throws<InvalidOperationException>(() => CadEntityAccessPolicy.EnsureEditable(document, line));

        Assert.Equal("Opened from a newer version.", exception.Message);
    }

    private static (CadDocument Document, CadLine Line, CadArc Arc, CadPointD ArcCenter) LineAndArc()
    {
        // The only circle of radius 2 touching both is centred at (8, 2): it touches the line at (8, 0) and the
        // arc 45 degrees below its rightmost point.
        var document = CadDocument.Create("Line and arc");
        var line = document.AddLine(new(0, 0), new(10, 0));
        var arcCenter = new CadPointD(8 + 7 * Math.Cos(3 * Math.PI / 4), 2 + 7 * Math.Sin(3 * Math.PI / 4));
        var arc = document.AddArc(arcCenter, 5, -Math.PI / 2, Math.PI);
        return (document, line, arc, arcCenter);
    }

    private static CadPointD OnArc(CadPointD center, double degrees) =>
        new(center.X + 5 * Math.Cos(degrees * Math.PI / 180), center.Y + 5 * Math.Sin(degrees * Math.PI / 180));

    private static bool OnCurve(CadPointD point, CadEntity curve) => curve switch
    {
        CadCircle circle => Math.Abs(point.DistanceTo(circle.Center) - circle.Radius) < 1e-7,
        CadLine line => Math.Abs(point.Y - line.Start.Y) < 1e-7,
        _ => false
    };

    /// <summary>The kept curve and the fillet pass through <paramref name="joint"/> in one direction.</summary>
    private static void AssertSmooth(CadPlanarPrimitive kept, CadPlanarPrimitive fillet, CadPointD joint)
    {
        var filletAtStart = joint.DistanceTo(fillet.Start) < 1e-7;
        Assert.True(filletAtStart || joint.DistanceTo(fillet.End) < 1e-7, "The joint is not an end of the fillet.");
        var keptAtEnd = joint.DistanceTo(kept.End) < 1e-7;
        Assert.True(keptAtEnd || joint.DistanceTo(kept.Start) < 1e-7, "The kept curve does not reach the fillet.");
        // Travelling kept curve -> fillet when the fillet starts here, fillet -> kept curve when it ends here.
        var keptDirection = Direction(kept, keptAtEnd);
        var filletDirection = Direction(fillet, !filletAtStart);
        var along = filletAtStart == keptAtEnd ? keptDirection.Dot(filletDirection) : -keptDirection.Dot(filletDirection);
        Assert.True(along > 0.999999, $"The curves meet at an angle (cosine {along}).");
    }

    private static CadVectorD Direction(CadPlanarPrimitive primitive, bool atEnd)
    {
        if (primitive.IsLine)
            return (primitive.End - primitive.Start).Normalize();
        var angle = primitive.StartAngle + (atEnd ? primitive.Sweep : 0);
        var sign = Math.Sign(primitive.Sweep);
        return new CadVectorD(-Math.Sin(angle) * sign, Math.Cos(angle) * sign);
    }
}
