using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor.Commands;

namespace Direct2dCad.Editor.Tests;

/// <summary>Box and polygon selection against the real (rotated, nested, oriented) geometry.</summary>
public sealed class SelectionReviewTests
{
    private static EntityId[] BoxSelect(CadEditor editor, CadRectD area, bool window = false)
    {
        editor.Execute(new BoxSelectCommand(area, requireContained: window));
        return editor.Selection.EntityIds.ToArray();
    }

    private static EntityId[] PolygonSelect(CadEditor editor, CadPointD[] polygon, bool window = false)
    {
        editor.Execute(new PolygonSelectCommand(polygon, requireContained: window));
        return editor.Selection.EntityIds.ToArray();
    }

    /// <summary>A square of the given half size around a point, turned 45 degrees so it is never axis-aligned.</summary>
    private static CadPointD[] Diamond(CadPointD center, double halfSize) =>
    [
        new(center.X + halfSize, center.Y),
        new(center.X, center.Y + halfSize),
        new(center.X - halfSize, center.Y),
        new(center.X, center.Y - halfSize)
    ];

    [Fact]
    public void CrossingFollowsRotatedEllipsesAndEllipticalArcs()
    {
        var document = CadDocument.Create("Rotated ellipses");
        var ellipse = document.AddEllipse(CadPointD.Origin, 200, 20);
        ellipse.SetRotation(Math.PI / 4);
        var arc = document.AddEllipseArc(new CadPointD(1000, 0), 200, 20, 0, Math.PI / 2);
        arc.SetRotation(Math.PI / 4);
        var editor = new CadEditor(document);

        var tip = ellipse.GetPointAtAngle(0);
        Assert.Equal([ellipse.Id], BoxSelect(editor, CadRectD.FromCenter(tip, 4, 4)));
        Assert.Equal([ellipse.Id], PolygonSelect(editor, Diamond(tip, 3)));
        // On the unrotated outline but nowhere near the rotated one.
        var unrotated = new CadPointD(200 * Math.Cos(-0.785), 20 * Math.Sin(-0.785));
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(unrotated, 4, 4)));
        Assert.Empty(PolygonSelect(editor, Diamond(unrotated, 3)));

        var middle = arc.GetPointAtAngle(Math.PI / 4);
        Assert.Equal([arc.Id], BoxSelect(editor, CadRectD.FromCenter(middle, 4, 4)));
        Assert.Equal([arc.Id], PolygonSelect(editor, Diamond(middle, 3)));
        var unrotatedArc = new CadPointD(1000 + 200 * Math.Cos(Math.PI / 4), 20 * Math.Sin(Math.PI / 4));
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(unrotatedArc, 4, 4)));
        Assert.Empty(PolygonSelect(editor, Diamond(unrotatedArc, 3)));
    }

    [Fact]
    public void WindowFollowsRotatedEllipsesAndEllipticalArcs()
    {
        var document = CadDocument.Create("Rotated windows");
        var ellipse = document.AddEllipse(CadPointD.Origin, 200, 20);
        ellipse.SetRotation(Math.PI / 4);
        var arc = document.AddEllipseArc(CadPointD.Origin, 200, 20, Math.PI, Math.PI / 2);
        arc.SetRotation(Math.PI / 4);
        var editor = new CadEditor(document);
        // A window along the ellipse's own axes holds it although its axis-aligned bounds stick out.
        var rotate = CadMatrixD.CreateRotation(Math.PI / 4);
        CadPointD[] window = [.. new CadPointD[] { new(-205, -25), new(205, -25), new(205, 25), new(-205, 25) }.Select(rotate.TransformPoint)];
        Assert.Equal([ellipse.Id, arc.Id], PolygonSelect(editor, window, window: true).Order());

        // The arc's lower-left quarter only.
        CadPointD[] quarter = [.. new CadPointD[] { new(-205, -25), new(1, -25), new(1, 1), new(-205, 1) }.Select(rotate.TransformPoint)];
        Assert.Equal([arc.Id], PolygonSelect(editor, quarter, window: true));
        Assert.Equal([ellipse.Id, arc.Id], BoxSelect(editor, ellipse.Bounds.Inflate(2), window: true).Order());
        Assert.Empty(BoxSelect(editor, ellipse.Bounds.Inflate(-5), window: true));
    }

    [Fact]
    public void AreaSelectionWithoutAFilterSkipsHiddenFrozenAndInvisibleEntitiesLikeAClick()
    {
        var document = CadDocument.Create("Access");
        var hidden = document.CreateLayer("Hidden", CadColor.Red, CadLineWeight.Default);
        var frozen = document.CreateLayer("Frozen", CadColor.Red, CadLineWeight.Default);
        var locked = document.CreateLayer("Locked", CadColor.Red, CadLineWeight.Default);
        var onHidden = document.AddLine(new(0, 0), new(10, 0), hidden);
        var onFrozen = document.AddLine(new(0, 10), new(10, 10), frozen);
        var onLocked = document.AddLine(new(0, 20), new(10, 20), locked);
        var invisible = document.AddLine(new(0, 30), new(10, 30));
        invisible.SetVisible(false);
        var shown = document.AddLine(new(0, 40), new(10, 40));
        var editor = new CadEditor(document);
        document.GetLayer(hidden).SetVisible(false);
        document.GetLayer(frozen).SetFrozen(true);
        document.GetLayer(locked).SetLocked(true);
        EntityId[] expected = [onLocked.Id, shown.Id];

        var everything = CadRectD.FromLTRB(-5, -5, 15, 45);
        Assert.Equal(expected.Order(), BoxSelect(editor, everything).Order());
        Assert.Equal(expected.Order(), BoxSelect(editor, everything, window: true).Order());
        Assert.Equal(expected.Order(), PolygonSelect(editor, Diamond(new(5, 20), 60)).Order());
        Assert.Equal(expected.Order(), PolygonSelect(editor, Diamond(new(5, 20), 60), window: true).Order());
        // The same rule as a click: a filter cannot widen it.
        editor.Execute(new BoxSelectCommand(everything, selectionFilter: _ => true));
        Assert.Equal(expected.Order(), editor.Selection.EntityIds.Order());
        Assert.DoesNotContain(onHidden.Id, editor.Selection.EntityIds);
        Assert.DoesNotContain(onFrozen.Id, editor.Selection.EntityIds);
        Assert.DoesNotContain(invisible.Id, editor.Selection.EntityIds);
    }

    [Fact]
    public void CrossingInTheEmptyCornerOfAnLShapedBlockDoesNotSelectIt()
    {
        var document = CadDocument.Create("L block");
        var definition = document.CreateBlockDefinition("L", CadPointD.Origin);
        var hidden = document.CreateLayer("Hidden", CadColor.Red, CadLineWeight.Default);
        var horizontal = document.AddLine(new(0, 0), new(100, 0));
        var vertical = document.AddLine(new(0, 0), new(0, 100));
        // Hidden content of the block does not count either.
        var diagonal = document.AddLine(new(100, 0), new(0, 100), hidden);
        foreach (var child in new[] { horizontal, vertical, diagonal })
            document.MoveEntityToBlock(child.Id, definition);
        var reference = document.AddBlockReference(definition, new(1000, 1000), rotationRadians: 0.3, scaleX: 2, scaleY: 0.5);
        document.GetLayer(hidden).SetVisible(false);
        var editor = new CadEditor(document);
        var transform = CadBlockTransform.Create(document.GetBlock(definition), reference);

        var corner = transform.TransformPoint(new(80, 80));
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(corner, 10, 10)));
        Assert.Empty(PolygonSelect(editor, Diamond(corner, 8)));
        var onDiagonal = transform.TransformPoint(new(50, 50));
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(onDiagonal, 10, 10)));
        var onEdge = transform.TransformPoint(new(50, 0));
        Assert.Equal([reference.Id], BoxSelect(editor, CadRectD.FromCenter(onEdge, 10, 10)));
        Assert.Equal([reference.Id], PolygonSelect(editor, Diamond(onEdge, 8)));
    }

    [Fact]
    public void WindowAroundARotatedBlockUsesItsContentNotTheDefinitionBox()
    {
        var document = CadDocument.Create("Rotated block");
        var definition = document.CreateBlockDefinition("Diagonal", CadPointD.Origin);
        var line = document.AddLine(new(0, 0), new(100, 100));
        document.MoveEntityToBlock(line.Id, definition);
        // Turned so the diagonal lies along the x axis; the definition box turns into a diamond.
        var reference = document.AddBlockReference(definition, CadPointD.Origin, rotationRadians: -Math.PI / 4);
        var editor = new CadEditor(document);
        var length = 100 * Math.Sqrt(2);

        Assert.Equal([reference.Id], BoxSelect(editor, CadRectD.FromLTRB(-3, -3, length + 3, 3), window: true));
        Assert.Empty(BoxSelect(editor, CadRectD.FromLTRB(3, -3, length + 3, 3), window: true));
    }

    [Fact]
    public void CrossingUsesTheOutlineOfRotatedAndRoundedRectangles()
    {
        var document = CadDocument.Create("Rectangles");
        var rotated = document.AddRectangle(CadRectD.FromXYWH(0, 0, 100, 100));
        rotated.SetRotation(Math.PI / 4);
        var rounded = document.AddRectangle(CadRectD.FromXYWH(500, 0, 100, 100), cornerRadiusX: 40, cornerRadiusY: 40);
        var editor = new CadEditor(document);

        // The corners of the rotated square's axis-aligned bounds are empty.
        var boundsCorner = new CadPointD(rotated.Bounds.MinX + 8, rotated.Bounds.MinY + 8);
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(boundsCorner, 10, 10)));
        Assert.Empty(PolygonSelect(editor, Diamond(boundsCorner, 6)));
        var corner = rotated.GeometryTransform.TransformPoint(new(0, 0));
        Assert.Equal([rotated.Id], BoxSelect(editor, CadRectD.FromCenter(corner, 10, 10)));

        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(new(505, 5), 6, 6)));
        Assert.Empty(PolygonSelect(editor, Diamond(new(505, 5), 4)));
        var onArc = new CadPointD(540 - 40 * Math.Cos(Math.PI / 4), 40 - 40 * Math.Sin(Math.PI / 4));
        Assert.Equal([rounded.Id], BoxSelect(editor, CadRectD.FromCenter(onArc, 4, 4)));
    }

    [Fact]
    public void CrossingUsesTheOrientedTextBox()
    {
        var document = CadDocument.Create("Text");
        var text = document.AddText("Label", CadPointD.Origin, 10, rotationRadians: Math.PI / 4);
        text.SetLocalBounds(CadRectD.FromXYWH(0, 0, 100, 20));
        var editor = new CadEditor(document);
        var toWorld = CadMatrixD.CreateRotation(Math.PI / 4);

        var outside = toWorld.TransformPoint(new(50, -30));
        Assert.True(text.Bounds.Contains(outside));
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(outside, 4, 4)));
        Assert.Empty(PolygonSelect(editor, Diamond(outside, 3)));
        var inside = toWorld.TransformPoint(new(50, 10));
        Assert.Equal([text.Id], BoxSelect(editor, CadRectD.FromCenter(inside, 4, 4)));
        Assert.Equal([text.Id], PolygonSelect(editor, Diamond(inside, 3)));
        CadPointD[] window = [.. new CadPointD[] { new(-3, -3), new(103, -3), new(103, 23), new(-3, 23) }.Select(toWorld.TransformPoint)];
        Assert.Equal([text.Id], PolygonSelect(editor, window, window: true));
        Assert.Empty(PolygonSelect(editor, [.. window.Take(3).Append(toWorld.TransformPoint(new(-3, 15)))], window: true));
    }

    [Fact]
    public void CrossingUsesTheEdgesOfRegionsCompositePathsAndDimensions()
    {
        var document = CadDocument.Create("Edges");
        CadPointD[] l = [new(0, 0), new(100, 0), new(100, 30), new(30, 30), new(30, 100), new(0, 100)];
        var region = document.AddRegion([new CadRegionContour(l.Select((p, i) => CadPlanarPrimitive.Line(p, l[(i + 1) % l.Length])))]);
        var path = document.AddCompositePath(new CadPointD(500, 0),
            [new CadCompositeLineSegment(new(600, 0)), new CadCompositeArcSegment(new(600, 50), Math.PI / 2)]);
        var dimension = document.AddDimension(new CadDimensionDefinition(CadDimensionKind.Aligned,
            [new(new(1000, 0)), new(new(1200, 0))], new CadPointD(1100, 100), new CadDimensionStyle()));
        var editor = new CadEditor(document);

        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(new(70, 70), 20, 20)));
        Assert.Empty(PolygonSelect(editor, Diamond(new(70, 70), 15)));
        Assert.Equal([region.Id], BoxSelect(editor, CadRectD.FromCenter(new(65, 30), 6, 6)));

        Assert.True(path.Bounds.Contains(new CadPointD(520, 40)));
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(new(520, 40), 10, 10)));
        Assert.Equal([path.Id], BoxSelect(editor, CadRectD.FromCenter(new(600 + 50 * Math.Cos(-Math.PI / 4), 50 + 50 * Math.Sin(-Math.PI / 4)), 4, 4)));

        // Find an empty spot inside the dimension's bounds, well away from every stroke.
        var empty = Enumerable.Range(0, 40).SelectMany(x => Enumerable.Range(0, 40).Select(y => new CadPointD(
                dimension.Bounds.MinX + dimension.Bounds.Width * (x + 0.5) / 40,
                dimension.Bounds.MinY + dimension.Bounds.Height * (y + 0.5) / 40)))
            .First(point => dimension.Strokes.All(stroke => DistanceToSegment(point, stroke.Start, stroke.End) > 8));
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(empty, 6, 6)));
        var stroke = dimension.Strokes[0];
        Assert.Equal([dimension.Id], BoxSelect(editor, CadRectD.FromCenter(
            new((stroke.Start.X + stroke.End.X) / 2, (stroke.Start.Y + stroke.End.Y) / 2), 2, 2)));
    }

    [Fact]
    public void PolygonWindowUsesGeometryAndPolygonCrossingMatchesTheBox()
    {
        var document = CadDocument.Create("Polygon");
        // Fully inside the 45-degree window, while two corners of its bounds are outside it.
        var line = document.AddLine(new(-20, -60), new(60, 20));
        var circle = document.AddCircle(new(1000, 0), 500);
        var editor = new CadEditor(document);

        Assert.Equal([line.Id], PolygonSelect(editor, Diamond(CadPointD.Origin, 100), window: true));
        Assert.Empty(PolygonSelect(editor, Diamond(CadPointD.Origin, 70), window: true));

        // A crossing area inside a circle does not touch the circle, for a box and for a polygon.
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(new(1000, 0), 100, 100)));
        Assert.Empty(PolygonSelect(editor, Diamond(new(1000, 0), 100)));
        Assert.Equal([circle.Id], PolygonSelect(editor, Diamond(new(1500, 0), 10)));
    }

    [Fact]
    public void AreaSelectionHandlesFarCoordinatesAndRepeatedPoints()
    {
        const double far = 1e8;
        var document = CadDocument.Create("Far");
        var polyline = document.AddPolyline([new(far, far), new(far, far), new(far + 100, far), new(far + 100, far), new(far + 100, far + 100)]);
        var dot = document.AddPolyline([new(far + 500, far), new(far + 500, far)]);
        var editor = new CadEditor(document);

        Assert.Equal([polyline.Id], BoxSelect(editor, CadRectD.FromCenter(new(far + 50, far), 4, 4)));
        Assert.Equal([polyline.Id], PolygonSelect(editor, Diamond(new(far + 100, far + 50), 3)));
        Assert.Empty(BoxSelect(editor, CadRectD.FromCenter(new(far + 50, far + 50), 4, 4)));
        Assert.Equal([polyline.Id], PolygonSelect(editor, Diamond(new(far + 50, far + 50), 110), window: true));
        Assert.Equal([dot.Id], PolygonSelect(editor, Diamond(new(far + 500, far), 3)));
    }

    [Fact]
    public void ClickAfterALayerLineWeightChangeUsesTheNewStrokePadding()
    {
        var document = CadDocument.Create("Line weight");
        var layer = document.CreateLayer("Thin", CadColor.Red, new CadLineWeight(0.25));
        var line = document.AddLine(new(0, 0), new(100, 0), layer);
        var editor = new CadEditor(document);
        var command = new ClickSelectCommand(new CadPointD(50, 2), 0.1);
        editor.Execute(command);
        Assert.Null(command.SelectedEntityId);

        // 2 mm is about 7.6 px wide, so its stroke reaches 2 units from the centre line at zoom 1.
        editor.Execute(new Direct2dCad.Commands.SetLayerAppearanceCommand(layer, CadColor.Red, new CadLineWeight(2)));
        command = new ClickSelectCommand(new CadPointD(50, 2), 0.1);
        editor.Execute(command);
        Assert.Equal(line.Id, command.SelectedEntityId);
    }

    private static double DistanceToSegment(CadPointD point, CadPointD start, CadPointD end)
    {
        var direction = end - start;
        var t = direction.LengthSquared == 0 ? 0 : Math.Clamp((point - start).Dot(direction) / direction.LengthSquared, 0, 1);
        return point.DistanceTo(start + direction * t);
    }
}
