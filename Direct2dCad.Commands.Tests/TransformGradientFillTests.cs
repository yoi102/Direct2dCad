using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// ROTATE, SCALE and MIRROR move a gradient with its shape: the moved entity draws the old gradient moved by the same
/// transform. Only the geometry moved before, so an off-centre highlight stayed where it was (or kept its old length
/// after a scale) and a linear gradient on an upright frame kept its direction. Compared at model level through
/// CadGradientFillLayout, which the screen, print, SVG and PDF all place gradients with.
/// </summary>
public sealed class TransformGradientFillTests
{
    private static readonly CadPointD Pivot = new(100, 50);

    public static TheoryData<string, string, string> ExactCases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var shape in new[] { "circle", "rectangle", "turned rectangle", "ellipse", "turned ellipse", "polyline", "region", "path" })
        foreach (var transform in new[] { "rotate 90", "rotate -90", "rotate 30", "scale 2", "scale 0.5", "mirror vertical", "mirror 45", "mirror 30", "mirror keep source 30" })
        foreach (var gradient in new[] { "off-centre radial", "off-centre linear", "centred linear" })
        {
            // A bounding-box frame is the upright box of the moved shape; a radial gradient keeps its share of it, so
            // only its centre is exact there (see OnlyTheCentreOfARadialGradientIsExactOnATurnedBoundingBox).
            if (IsBoundingBoxFrame(shape) && IsOddAngle(transform) && gradient.EndsWith("radial", StringComparison.Ordinal))
                continue;
            data.Add(shape, transform, gradient);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ExactCases))]
    public void TheMovedShapeDrawsTheGradientMovedByTheSameTransform(string shape, string transform, string gradient)
    {
        var document = CadDocument.Create("gradient");
        var fill = Gradient(document, gradient);
        var entity = Shape(document, shape, fill);
        var before = Snapshot(document, entity);

        var (command, map) = Command(transform, entity.Id);
        command.Execute(document);
        var moved = Moved(document, command, entity);

        foreach (var point in SamplePoints(before.Frame))
        {
            var expected = before.ValueAt(point);
            var actual = GradientValue(document, moved, map.TransformPoint(point));
            Assert.True(Math.Abs(expected - actual) <= 1e-7,
                $"{shape}, {transform}, {gradient}: at {point} the colour position is {actual}, drawn before at {expected}.");
        }
        Assert.Equal(fill, before.StyleId);
        AssertUnchanged(document, fill, gradient);
    }

    [Theory]
    [InlineData("polyline", "rotate 30")]
    [InlineData("region", "mirror 30")]
    [InlineData("path", "rotate 30")]
    public void OnlyTheCentreOfARadialGradientIsExactOnATurnedBoundingBox(string shape, string transform)
    {
        var document = CadDocument.Create("gradient");
        var entity = Shape(document, shape, Gradient(document, "off-centre radial"));
        var before = Snapshot(document, entity);
        var center = before.GradientToOwner.TransformPoint(CadGradientFillLayout.RadialCenter);

        var (command, map) = Command(transform, entity.Id);
        command.Execute(document);

        Assert.True(Math.Abs(GradientValue(document, Moved(document, command, entity), map.TransformPoint(center))) <= 1e-9);
    }

    [Fact]
    public void MirroringAnOffCentreHighlightMovesItToTheOtherSide()
    {
        // The review's case: a highlight at the upper left of a circle, mirrored about a vertical axis, stayed upper left.
        var document = CadDocument.Create("gradient");
        var fill = document.CreateGradientFillStyle("Highlight", CadGradientKind.Radial,
            [new(0, CadColor.White), new(1, CadColor.Blue)], gradientOrigin: new CadPointD(-25, 25), isCentered: false);
        var circle = document.AddCircle(new CadPointD(0, 0), 60, fillStyleId: fill);

        new MirrorEntitiesCommand([circle.Id], new CadPointD(200, 0), Math.PI / 2).Execute(document);

        var style = FillOf(document, circle);
        Assert.True(circle.Center.NearEquals(new CadPointD(400, 0), 1e-9));
        Assert.False(style.IsCentered);
        Assert.True(style.GradientOrigin.NearEquals(new CadPointD(25, 25), 1e-12), style.GradientOrigin.ToString());
        Assert.Equal(new CadPointD(-25, 25), document.GetStyle<CadGradientFillStyle>(fill).GradientOrigin);
    }

    [Fact]
    public void ScalingAShapeScalesItsCentreOffset()
    {
        var document = CadDocument.Create("gradient");
        var fill = document.CreateGradientFillStyle("Highlight", CadGradientKind.Radial,
            [new(0, CadColor.White), new(1, CadColor.Blue)], gradientOrigin: new CadPointD(-25, 25), isCentered: false);
        var rectangle = document.AddRectangle(CadRectD.FromXYWH(0, 0, 100, 80), fillStyleId: fill);

        new ScaleEntitiesCommand([rectangle.Id], CadPointD.Origin, 2).Execute(document);

        Assert.True(FillOf(document, rectangle).GradientOrigin.NearEquals(new CadPointD(-50, 50), 1e-12));
    }

    [Fact]
    public void UndoPointsBackAtTheOldStyleAndRemovesTheNewOneRedoAddsTheSameStyleBack()
    {
        var document = CadDocument.Create("gradient");
        var fill = Gradient(document, "off-centre radial");
        var circle = document.AddCircle(new CadPointD(10, 20), 30, fillStyleId: fill);
        var styles = document.Styles.Count;
        var command = new RotateEntitiesCommand([circle.Id], Pivot, Math.PI / 2);

        var changes = command.Execute(document);
        var created = FillOf(document, circle);
        Assert.NotEqual(fill, created.Id);
        Assert.Equal(styles + 1, document.Styles.Count);
        Assert.True((changes.TableChanges & CadDocumentTableChangeKind.Styles) != 0);
        Assert.Contains(changes.EntityChanges, change => change.EntityId == circle.Id && (change.Kind & CadEntityChangeKind.Fill) != 0);

        changes = command.Undo(document);
        Assert.Equal(fill, circle.FillStyleId);
        Assert.Equal(styles, document.Styles.Count);
        Assert.False(document.Styles.ContainsKey(created.Id));
        Assert.Contains(changes.EntityChanges, change => change.EntityId == circle.Id && (change.Kind & CadEntityChangeKind.Fill) != 0);

        command.Execute(document);
        Assert.Equal(created.Id, circle.FillStyleId);
        Assert.Same(created, document.Styles[created.Id]);
    }

    [Fact]
    public void EntitiesThatNeedTheSameValuesShareOneNewStyleAndAFullTurnFindsTheOriginal()
    {
        var document = CadDocument.Create("gradient");
        var fill = Gradient(document, "off-centre radial");
        var first = document.AddCircle(new CadPointD(10, 20), 30, fillStyleId: fill);
        var second = document.AddCircle(new CadPointD(-70, 5), 30, fillStyleId: fill);
        var unmoved = document.AddCircle(new CadPointD(300, 5), 30, fillStyleId: fill);
        var styles = document.Styles.Count;

        new RotateEntitiesCommand([first.Id, second.Id], Pivot, Math.PI / 2).Execute(document);

        Assert.Equal(styles + 1, document.Styles.Count);
        Assert.Equal(first.FillStyleId, second.FillStyleId);
        Assert.Equal(fill, unmoved.FillStyleId);

        for (var turn = 0; turn < 3; turn++)
            new RotateEntitiesCommand([first.Id, second.Id], Pivot, Math.PI / 2).Execute(document);

        Assert.Equal(fill, first.FillStyleId);
        Assert.Equal(fill, second.FillStyleId);
        Assert.Equal(styles + 3, document.Styles.Count);
    }

    [Theory]
    [InlineData("rotate 30")]
    [InlineData("scale 2")]
    [InlineData("mirror 30")]
    public void ACentredRadialGradientKeepsItsStyle(string transform)
    {
        var document = CadDocument.Create("gradient");
        var fill = document.CreateGradientFillStyle("Sphere", CadGradientKind.Radial,
            [new(0, CadColor.White), new(1, CadColor.Blue)], gradientScale: 1.5);
        var polyline = document.AddPolyline([new(0, 0), new(40, 0), new(10, 30)], true, fillStyleId: fill);
        var styles = document.Styles.Count;

        var changes = Command(transform, polyline.Id).Command.Execute(document);

        Assert.Equal(fill, polyline.FillStyleId);
        Assert.Equal(styles, document.Styles.Count);
        Assert.Equal(CadDocumentTableChangeKind.None, changes.TableChanges & CadDocumentTableChangeKind.Styles);
    }

    [Fact]
    public void MirroringACopyGivesTheCopyTheMirroredGradientAndUndoRemovesItsStyle()
    {
        var document = CadDocument.Create("gradient");
        var fill = Gradient(document, "off-centre linear");
        var source = document.AddRectangle(CadRectD.FromXYWH(0, 0, 40, 30), fillStyleId: fill);
        var styles = document.Styles.Count;
        var command = new MirrorEntitiesCommand([source.Id], new CadPointD(100, 0), Math.PI / 2, keepSource: true);

        command.Execute(document);
        var copy = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        var created = copy.GetFillStyleId()!.Value;
        Assert.NotEqual(fill, created);
        Assert.Equal(fill, source.FillStyleId);
        Assert.Equal(styles + 1, document.Styles.Count);

        command.Undo(document);
        Assert.True(copy.IsErased);
        Assert.False(document.Styles.ContainsKey(created));

        command.Execute(document);
        Assert.False(copy.IsErased);
        Assert.Equal(created, copy.GetFillStyleId());
        Assert.True(document.Styles.ContainsKey(created));
    }

    [Fact]
    public void ManyShapesNeedingTheirOwnPlacementGetUniqueNamesWithoutComparingEveryPair()
    {
        // Each triangle's bounding box moves differently on it, so each needs its own centre offset.
        var document = CadDocument.Create("gradient");
        var fill = Gradient(document, "off-centre radial");
        var ids = new List<EntityId>();
        for (var i = 0; i < 3000; i++)
            ids.Add(document.AddPolyline([new(i * 50, 0), new(i * 50 + 20 + i % 17, 0), new(i * 50 + 3, 10 + i % 13)], true, fillStyleId: fill).Id);
        var existing = document.Styles.Keys.ToHashSet();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var command = new RotateEntitiesCommand(ids, Pivot, 0.5);
        command.Execute(document);
        command.Undo(document);
        Assert.Equal(existing.Count, document.Styles.Count);
        command.Execute(document);

        watch.Stop();
        var created = document.Styles.Values.Where(style => !existing.Contains(style.Id)).ToArray();
        // One per distinct triangle (17 x 13 of them), never one per entity.
        Assert.InRange(created.Length, 2, 17 * 13);
        Assert.Equal(created.Length, created.Select(style => style.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed.TotalSeconds:F1} s");
    }

    private static bool IsBoundingBoxFrame(string shape) => shape is "polyline" or "region" or "path";

    private static bool IsOddAngle(string transform) => transform.EndsWith(" 30", StringComparison.Ordinal);

    private static StyleId Gradient(CadDocument document, string gradient) => gradient switch
    {
        "off-centre radial" => document.CreateGradientFillStyle("Highlight", CadGradientKind.Radial,
            [new(0, CadColor.White), new(0.4, CadColor.Red), new(1, CadColor.Blue)], 0.0, 0.8, new CadPointD(-8, 6), isCentered: false),
        "off-centre linear" => document.CreateGradientFillStyle("Sweep", CadGradientKind.Linear,
            [new(0, CadColor.Red), new(1, CadColor.Blue)], 20 * Math.PI / 180, 0.7, new CadPointD(5, -3), isCentered: false),
        _ => document.CreateGradientFillStyle("Band", CadGradientKind.Linear,
            [new(0, CadColor.Red), new(1, CadColor.Blue)], 20 * Math.PI / 180, 1.3)
    };

    private static void AssertUnchanged(CadDocument document, StyleId styleId, string gradient)
    {
        var style = document.GetStyle<CadGradientFillStyle>(styleId);
        Assert.Equal(gradient.StartsWith("off-centre", StringComparison.Ordinal), !style.IsCentered);
        Assert.Equal(gradient switch { "off-centre radial" => 0.8, "off-centre linear" => 0.7, _ => 1.3 }, style.GradientScale);
    }

    private static CadEntity Shape(CadDocument document, string shape, StyleId fill)
    {
        switch (shape)
        {
            case "circle":
                return document.AddCircle(new CadPointD(12, -7), 25, fillStyleId: fill);
            case "rectangle":
                return document.AddRectangle(CadRectD.FromXYWH(-10, 5, 48, 30), fillStyleId: fill);
            case "turned rectangle":
                var rectangle = document.AddRectangle(CadRectD.FromXYWH(-10, 5, 48, 30), fillStyleId: fill);
                rectangle.SetRotation(0.5);
                return rectangle;
            case "ellipse":
                return document.AddEllipse(new CadPointD(12, -7), 30, 18, fillStyleId: fill);
            case "turned ellipse":
                var ellipse = document.AddEllipse(new CadPointD(12, -7), 30, 18, fillStyleId: fill);
                ellipse.SetRotation(-0.35);
                return ellipse;
            case "polyline":
                // A rectangle, so its bounding box centre stays on the shape when it turns.
                return document.AddPolyline([new(-10, 5), new(38, 5), new(38, 35), new(-10, 35)], true, fillStyleId: fill);
            case "region":
                CadPointD[] corners = [new(-10, 5), new(38, 5), new(38, 35), new(-10, 35)];
                return document.AddRegion(
                    [new CadRegionContour(corners.Select((corner, i) => CadPlanarPrimitive.Line(corner, corners[(i + 1) % 4])))],
                    fillStyleId: fill);
            default:
                return document.AddCompositePath(new CadPointD(-10, 5),
                    [new CadCompositeLineSegment(new(38, 5)), new CadCompositeLineSegment(new(38, 35)), new CadCompositeLineSegment(new(-10, 35))],
                    true, fillStyleId: fill);
        }
    }

    private static (ICadCommand Command, CadMatrixD Map) Command(string transform, EntityId id)
    {
        const double degrees = Math.PI / 180;
        var axisPoint = new CadPointD(10, -20);
        return transform switch
        {
            "rotate 90" => (new RotateEntitiesCommand([id], Pivot, 90 * degrees), CadMatrixD.CreateRotation(90 * degrees, Pivot)),
            "rotate -90" => (new RotateEntitiesCommand([id], Pivot, -90 * degrees), CadMatrixD.CreateRotation(-90 * degrees, Pivot)),
            "rotate 30" => (new RotateEntitiesCommand([id], Pivot, 30 * degrees), CadMatrixD.CreateRotation(30 * degrees, Pivot)),
            "scale 2" => (new ScaleEntitiesCommand([id], Pivot, 2), CadMatrixD.CreateScale(2, 2, Pivot)),
            "scale 0.5" => (new ScaleEntitiesCommand([id], Pivot, 0.5), CadMatrixD.CreateScale(0.5, 0.5, Pivot)),
            "mirror vertical" => (new MirrorEntitiesCommand([id], axisPoint, 90 * degrees), Mirror(axisPoint, 90 * degrees)),
            "mirror 45" => (new MirrorEntitiesCommand([id], axisPoint, 45 * degrees), Mirror(axisPoint, 45 * degrees)),
            "mirror 30" => (new MirrorEntitiesCommand([id], axisPoint, 30 * degrees), Mirror(axisPoint, 30 * degrees)),
            "mirror keep source 30" => (new MirrorEntitiesCommand([id], axisPoint, 30 * degrees, keepSource: true), Mirror(axisPoint, 30 * degrees)),
            _ => throw new ArgumentOutOfRangeException(nameof(transform))
        };
    }

    // Reflection about the line through point at angle: x' = p + R(2a) S (x - p), S flipping y.
    private static CadMatrixD Mirror(CadPointD point, double angle) =>
        CadMatrixD.CreateTranslation(-point.X, -point.Y) *
        new CadMatrixD(Math.Cos(2 * angle), Math.Sin(2 * angle), Math.Sin(2 * angle), -Math.Cos(2 * angle), 0, 0) *
        CadMatrixD.CreateTranslation(point.X, point.Y);

    private static CadEntity Moved(CadDocument document, ICadCommand command, CadEntity entity) =>
        command is MirrorEntitiesCommand { CreatedEntityIds.Count: 1 } keep
            ? document.GetEntity(keep.CreatedEntityIds[0])
            : entity;

    private sealed record Drawn(StyleId StyleId, CadRectD Frame, CadMatrixD GradientToOwner, CadGradientFillStyle Style)
    {
        public double ValueAt(CadPointD point) => Value(Style, GradientToOwner, point);
    }

    private static Drawn Snapshot(CadDocument document, CadEntity entity)
    {
        var style = FillOf(document, entity);
        var frame = CadGradientFillLayout.GetFrameBounds(entity).Transform(CadGradientFillLayout.GetFrameToOwner(entity));
        return new Drawn(style.Id, frame, CadGradientFillLayout.GetGradientToOwner(entity, style), style);
    }

    private static double GradientValue(CadDocument document, CadEntity entity, CadPointD point)
    {
        var style = FillOf(document, entity);
        return Value(style, CadGradientFillLayout.GetGradientToOwner(entity, style), point);
    }

    /// <summary>Where the colour at <paramref name="point"/> lies on the stops: 0 at the first, 1 at the last.</summary>
    private static double Value(CadGradientFillStyle style, CadMatrixD gradientToOwner, CadPointD point)
    {
        var u = gradientToOwner.Invert().TransformPoint(point);
        if (style.GradientKind == CadGradientKind.Radial)
        {
            var center = CadGradientFillLayout.RadialCenter;
            return Math.Sqrt((u.X - center.X) * (u.X - center.X) + (u.Y - center.Y) * (u.Y - center.Y)) / CadGradientFillLayout.RadialRadius;
        }

        var (start, end) = CadGradientFillLayout.GetLinearAxis(style);
        var axis = end - start;
        return ((u.X - start.X) * axis.X + (u.Y - start.Y) * axis.Y) / (axis.X * axis.X + axis.Y * axis.Y);
    }

    private static IEnumerable<CadPointD> SamplePoints(CadRectD frame)
    {
        for (var i = 0; i <= 4; i++)
        for (var j = 0; j <= 4; j++)
            yield return new CadPointD(frame.MinX + frame.Width * i / 4, frame.MinY + frame.Height * j / 4);
    }

    private static CadGradientFillStyle FillOf(CadDocument document, CadEntity entity) =>
        document.GetStyle<CadGradientFillStyle>(entity.GetFillStyleId()!.Value);
}
