using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// EXPLODE of a scaled, turned reference and SCALE + ROTATE + MOVE of the same shape place its gradient the same way:
/// each path solves the moved gradient on its own (ExplodeBlockAppearance and CadGradientFillTransform), so a shape
/// could come out of a block with other colour bands than the same shape transformed in the drawing.
/// </summary>
public sealed class ExplodeTransformGradientAgreementTests
{
    private const double Turn = 30 * Math.PI / 180;
    private static readonly CadPointD Insertion = new(100, 50);

    [Theory]
    [InlineData("circle", "centred linear")]
    [InlineData("circle", "off-centre linear")]
    [InlineData("circle", "off-centre radial")]
    [InlineData("rectangle", "centred linear")]
    [InlineData("rectangle", "off-centre linear")]
    [InlineData("rectangle", "off-centre radial")]
    [InlineData("ellipse", "centred linear")]
    [InlineData("ellipse", "off-centre linear")]
    [InlineData("ellipse", "off-centre radial")]
    [InlineData("polyline", "centred linear")]
    [InlineData("polyline", "off-centre linear")]
    [InlineData("region", "centred linear")]
    [InlineData("region", "off-centre linear")]
    [InlineData("path", "off-centre linear")]
    public void ExplodingATurnedReferencePlacesTheGradientAsTransformingTheShapeDoes(string shape, string gradient)
    {
        var exploded = CadDocument.Create("explode");
        var child = Shape(exploded, shape, Gradient(exploded, gradient));
        var block = exploded.CreateBlockDefinition("Symbol", CadPointD.Origin);
        exploded.MoveEntityToBlock(child.Id, block);
        var reference = exploded.AddBlockReference(block, Insertion, rotationRadians: Turn, scaleX: 2, scaleY: 2);
        var explode = new ExplodeEntitiesCommand([reference.Id]);
        explode.Execute(exploded);
        var fromBlock = exploded.GetEntity(Assert.Single(explode.CreatedEntityIds));

        var moved = CadDocument.Create("transform");
        var shapeInDrawing = Shape(moved, shape, Gradient(moved, gradient));
        new ScaleEntitiesCommand([shapeInDrawing.Id], CadPointD.Origin, 2).Execute(moved);
        new RotateEntitiesCommand([shapeInDrawing.Id], CadPointD.Origin, Turn).Execute(moved);
        new MoveEntitiesCommand([shapeInDrawing.Id], new CadVectorD(Insertion.X, Insertion.Y)).Execute(moved);

        var frame = CadGradientFillLayout.GetFrameBounds(fromBlock).Transform(CadGradientFillLayout.GetFrameToOwner(fromBlock));
        for (var i = 0; i <= 4; i++)
        for (var j = 0; j <= 4; j++)
        {
            var point = new CadPointD(frame.MinX + frame.Width * i / 4, frame.MinY + frame.Height * j / 4);
            var expected = Value(moved, shapeInDrawing, point);
            var actual = Value(exploded, fromBlock, point);
            Assert.True(Math.Abs(expected - actual) < 1e-6,
                $"{shape}, {gradient}: colour position {actual:F4} after EXPLODE, {expected:F4} after SCALE/ROTATE/MOVE at {point}.");
        }
    }

    private static StyleId Gradient(CadDocument document, string gradient) => gradient switch
    {
        "off-centre radial" => document.CreateGradientFillStyle("Highlight", CadGradientKind.Radial,
            [new(0, CadColor.White), new(0.4, CadColor.Red), new(1, CadColor.Blue)], 0.0, 0.8, new CadPointD(-8, 6), isCentered: false),
        "off-centre linear" => document.CreateGradientFillStyle("Sweep", CadGradientKind.Linear,
            [new(0, CadColor.Red), new(1, CadColor.Blue)], 20 * Math.PI / 180, 0.7, new CadPointD(5, -3), isCentered: false),
        _ => document.CreateGradientFillStyle("Band", CadGradientKind.Linear,
            [new(0, CadColor.Red), new(1, CadColor.Blue)], 20 * Math.PI / 180, 1.3)
    };

    private static CadEntity Shape(CadDocument document, string shape, StyleId fill)
    {
        CadPointD[] corners = [new(-10, 5), new(38, 5), new(38, 35), new(-10, 35)];
        return shape switch
        {
            "circle" => document.AddCircle(new CadPointD(12, -7), 25, fillStyleId: fill),
            "rectangle" => document.AddRectangle(CadRectD.FromXYWH(-10, 5, 48, 30), fillStyleId: fill),
            "ellipse" => document.AddEllipse(new CadPointD(12, -7), 30, 18, fillStyleId: fill),
            "polyline" => document.AddPolyline(corners, true, fillStyleId: fill),
            "region" => document.AddRegion(
                [new CadRegionContour(corners.Select((corner, i) => CadPlanarPrimitive.Line(corner, corners[(i + 1) % 4])))],
                fillStyleId: fill),
            _ => document.AddCompositePath(corners[0],
                [new CadCompositeLineSegment(corners[1]), new CadCompositeLineSegment(corners[2]), new CadCompositeLineSegment(corners[3])],
                true, fillStyleId: fill)
        };
    }

    /// <summary>Where the colour at <paramref name="point"/> lies on the stops: 0 at the first, 1 at the last.</summary>
    private static double Value(CadDocument document, CadEntity entity, CadPointD point)
    {
        var style = document.GetStyle<CadGradientFillStyle>(entity.GetFillStyleId()!.Value);
        var u = CadGradientFillLayout.GetGradientToOwner(entity, style).Invert().TransformPoint(point);
        if (style.GradientKind == CadGradientKind.Radial)
        {
            var center = CadGradientFillLayout.RadialCenter;
            return Math.Sqrt((u.X - center.X) * (u.X - center.X) + (u.Y - center.Y) * (u.Y - center.Y)) /
                   CadGradientFillLayout.RadialRadius;
        }

        var (start, end) = CadGradientFillLayout.GetLinearAxis(style);
        var axis = end - start;
        return ((u.X - start.X) * axis.X + (u.Y - start.Y) * axis.Y) / (axis.X * axis.X + axis.Y * axis.Y);
    }
}
