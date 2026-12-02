using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// Exploded children must look as the block drew them. The expectations follow the screen renderer:
/// Direct2DBlockReferenceStyleResolver for colours, Direct2DResourceCache for stroke weight and line type, and
/// Direct2DHatchRenderer for where hatch lines fall.
/// </summary>
public sealed class ExplodeAppearanceTests
{
    [Fact]
    public void AByBlockChildOnItsOwnLayerKeepsTheReferenceLayerColour()
    {
        // The block drew it in the colour of the reference's layer; it came out ByLayer of its own layer instead.
        var document = CadDocument.Create("byblock");
        var doors = document.CreateLayer("Doors", CadColor.Green, new CadLineWeight(0.35));
        var hardware = document.CreateLayer("Hardware", CadColor.FromRgb(255, 255, 0), CadLineWeight.Default);
        var block = document.CreateBlockDefinition("Door", CadPointD.Origin);
        var leaf = document.AddLine(new(0, 0), new(10, 0), hardware);
        leaf.SetColorSource(CadColorSource.ByBlock);
        document.MoveEntityToBlock(leaf.Id, block);
        var reference = document.AddBlockReference(block, new(50, 0), doors);
        var drawn = DrawnInBlock(document, reference, leaf);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(hardware, exploded.LayerId);
        Assert.Equal(drawn, DrawnAtTopLevel(document, exploded));
        Assert.Equal(CadColor.Green, DrawnAtTopLevel(document, exploded).Color);
    }

    [Fact]
    public void AByBlockChildOfAnExplicitReferenceTakesOnlyItsColour()
    {
        // The reference's whole style replaced the child's own line weight and line type.
        var document = CadDocument.Create("byblock");
        var dashed = document.CreateLineType("Dashed", [5, -2.5]);
        var hidden = document.CreateGraphicStyle("Hidden", CadColor.White, new CadLineWeight(0.18), dashed);
        var red = document.CreateGraphicStyle("Red thick", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var block = document.CreateBlockDefinition("Valve", CadPointD.Origin);
        var edge = document.AddLine(new(0, 0), new(10, 0), graphicStyleId: hidden);
        edge.SetColorSource(CadColorSource.ByBlock);
        document.MoveEntityToBlock(edge.Id, block);
        var reference = document.AddBlockReference(block, new(50, 0), graphicStyleId: red);
        Assert.Equal(CadColorSource.Explicit, reference.ColorSource);
        var drawn = DrawnInBlock(document, reference, edge);
        var stylesBefore = document.Styles.Keys.ToHashSet();

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(drawn, DrawnAtTopLevel(document, exploded));
        var style = Assert.IsType<CadGraphicStyle>(document.Styles[exploded.GetGraphicStyleId()!.Value]);
        Assert.Equal((CadColor.Red, new CadLineWeight(0.18), dashed), (style.StrokeColor, style.LineWeight, style.LineTypeId));

        // The style it needed is new: undo takes it away and redo brings the same one back.
        var created = Assert.Single(document.Styles.Keys.Except(stylesBefore));
        command.Undo(document);
        Assert.False(document.Styles.ContainsKey(created));
        command.Execute(document);
        Assert.Same(style, document.Styles[created]);
        Assert.Equal(created, exploded.GetGraphicStyleId());
    }

    [Fact]
    public void AByBlockChildInsideAnotherBlockStaysByBlockUnderAByBlockReference()
    {
        // Exploded while editing a block, the child keeps passing on the colour of whatever references that block.
        var document = CadDocument.Create("nested");
        var inner = document.CreateBlockDefinition("Inner", CadPointD.Origin);
        var line = document.AddLine(new(0, 0), new(1, 0));
        line.SetColorSource(CadColorSource.ByBlock);
        document.MoveEntityToBlock(line.Id, inner);
        var outer = document.CreateBlockDefinition("Outer", CadPointD.Origin);
        var reference = document.AddBlockReference(inner, new(5, 5), ownerBlockId: outer);
        reference.SetColorSource(CadColorSource.ByBlock);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(outer, exploded.OwnerBlockId);
        Assert.Equal(CadColorSource.ByBlock, exploded.ColorSource);
    }

    [Fact]
    public void ExplodedChildrenTakeTheReferencePlaceInTheDrawOrder()
    {
        // They were appended on top of everything with their definition z-index, so a child with a high z-index
        // jumped over every other entity of the drawing.
        var document = CadDocument.Create("order");
        var block = document.CreateBlockDefinition("Stack", CadPointD.Origin);
        var top = document.AddLine(new(0, 0), new(1, 0), name: "top in block");
        top.SetZIndex(3);
        document.MoveEntityToBlock(top.Id, block);
        document.MoveEntityToBlock(document.AddLine(new(0, 1), new(1, 1), name: "bottom in block").Id, block);
        var below = document.AddLine(new(0, 2), new(1, 2), name: "below");
        var reference = document.AddBlockReference(block, new(10, 0));
        var above = document.AddLine(new(0, 3), new(1, 3), name: "above");

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        Assert.Equal(["below", "bottom in block", "top in block", "above"], DrawOrder(document));
        Assert.All(command.CreatedEntityIds, id => Assert.Equal(reference.ZIndex, document.GetEntity(id).ZIndex));

        // Undo leaves the erased pieces at the end, where they were created; redo puts them in the reference's place.
        var model = document.GetBlock(BlockId.ModelSpace);
        command.Undo(document);
        Assert.Equal([below.Id, reference.Id, above.Id, .. command.CreatedEntityIds], model.EntityIds);
        command.Execute(document);
        Assert.Equal(["below", "bottom in block", "top in block", "above"], DrawOrder(document));
    }

    [Fact]
    public void UndoingAnExplodeKeepsTheDrawOrderPositionsEarlierCommandsRestore()
    {
        // Found by the undo invariants: Create Block puts entities back at the draw-order positions they had. Pieces
        // left in the middle of the list by an undone explode shifted those positions, so undoing both commands
        // reordered the drawing.
        var document = CadDocument.Create("order");
        var first = document.AddLine(new(0, 0), new(0, 1)).Id;
        var polyline = document.AddPolyline([new(1, 0), new(2, 0), new(2, 1)], false).Id;
        var middle = document.AddLine(new(3, 0), new(3, 1)).Id;
        var moved = document.AddLine(new(4, 0), new(4, 1)).Id;
        var last = document.AddLine(new(5, 0), new(5, 1)).Id;
        var original = document.GetBlock(BlockId.ModelSpace).EntityIds.ToArray();
        var createBlock = new CreateBlockCommand([moved], "Single", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default);
        createBlock.Execute(document);
        // The polyline's pieces go in before the position the moved line will come back to.
        var explode = new ExplodeEntitiesCommand([polyline, createBlock.CreatedReferenceId!.Value]);
        explode.Execute(document);
        Assert.Equal(polyline, document.GetBlock(BlockId.ModelSpace).EntityIds[1]);
        Assert.Contains(document.GetBlock(BlockId.ModelSpace).EntityIds[2], explode.CreatedEntityIds);
        Assert.Equal([first, polyline, middle, moved, last], original);

        explode.Undo(document);
        createBlock.Undo(document);

        var live = document.GetBlock(BlockId.ModelSpace).EntityIds.Where(id => !document.GetEntity(id).IsErased);
        Assert.Equal(original, live);
    }

    [Fact]
    public void ExplodedCurvePiecesTakeTheCurvePlaceInTheDrawOrder()
    {
        var document = CadDocument.Create("order");
        document.AddLine(new(0, 2), new(1, 2), name: "below");
        var polyline = document.AddPolyline([new(0, 0), new(5, 0), new(5, 5)], false, name: "piece");
        document.AddLine(new(0, 3), new(1, 3), name: "above");

        new ExplodeEntitiesCommand([polyline.Id]).Execute(document);

        Assert.Equal(["below", "piece", "piece", "above"], DrawOrder(document));
    }

    [Theory]
    [InlineData(-1.0, 1.0, 0.0)]
    [InlineData(1.0, -1.0, 0.0)]
    [InlineData(-2.0, 2.0, 0.7)]
    [InlineData(1.5, 1.5, 0.5)]
    [InlineData(-1.0, -1.0, 0.2)]
    public void ExplodedHatchesLieWhereTheBlockDrewThem(double scaleX, double scaleY, double rotation)
    {
        // A 45 degree hatch drawn at 135 degrees by a block mirrored on one axis came out at 45 degrees again.
        var document = CadDocument.Create("hatch");
        var single = document.CreateHatchPattern("Single", [new CadHatchLineDefinition(20, new CadPointD(0.3, 0.1), new CadVectorD(0, 2))]);
        var brick = document.CreateHatchPattern("Brick", CadHatchPatternLines.Brick(4, 2));
        var singleFill = document.CreateHatchFillStyle("Single fill", single, CadColor.Green, 1.5, 0.3, new CadPointD(0.7, -0.2));
        var brickFill = document.CreateHatchFillStyle("Brick fill", brick, CadColor.Red, 1, Math.PI / 4);
        var block = document.CreateBlockDefinition("Panel", new CadPointD(2, 1));
        var children = new CadEntity[]
        {
            document.AddRectangle(CadRectD.FromLTRB(0, 0, 10, 5), fillStyleId: singleFill),
            document.AddPolyline([new(0, 6), new(8, 6), new(3, 11)], true, fillStyleId: brickFill),
            document.AddRectangle(CadRectD.FromLTRB(12, 0, 18, 4), fillStyleId: brickFill),
            document.AddEllipse(new CadPointD(20, 8), 4, 2, fillStyleId: singleFill),
        };
        ((CadRectangle)children[2]).SetRotation(0.4);
        ((CadEllipse)children[3]).SetRotation(-0.3);
        foreach (var child in children)
            document.MoveEntityToBlock(child.Id, block);
        var reference = document.AddBlockReference(block, new(50, 20), rotationRadians: rotation, scaleX: scaleX, scaleY: scaleY);
        var definition = document.GetBlock(block);
        var toWorld = BlockTransform(definition, reference);
        var drawn = children.Select(child => DrawnHatch(document, child, toWorld)).ToArray();

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        Assert.Equal(children.Length, command.CreatedEntityIds.Count);
        for (var index = 0; index < children.Length; index++)
        {
            var exploded = document.GetEntity(command.CreatedEntityIds[index]);
            AssertSameHatch(drawn[index], DrawnHatch(document, exploded, point => point));
        }
    }

    [Fact]
    public void AHatchMirroredByItsBlockComesOutAtTheMirroredAngle()
    {
        var document = CadDocument.Create("hatch");
        var pattern = document.CreateHatchPattern("Lines", CadHatchPatternLines.Horizontal(2));
        var fill = document.CreateHatchFillStyle("Lines 45", pattern, CadColor.Green, 1, Math.PI / 4);
        var gradient = document.CreateGradientFillStyle("Fade", CadGradientKind.Linear,
            [new CadGradientStop(0, CadColor.Red), new CadGradientStop(1, CadColor.Blue)], Math.PI / 6);
        var block = document.CreateBlockDefinition("Tile", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddRectangle(CadRectD.FromLTRB(0, 0, 4, 4), fillStyleId: fill).Id, block);
        document.MoveEntityToBlock(document.AddCircle(new CadPointD(8, 2), 2, fillStyleId: gradient).Id, block);
        var reference = document.AddBlockReference(block, new(20, 0), scaleX: -1);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var hatched = document.GetEntity(command.CreatedEntityIds[0]);
        var hatch = Assert.IsType<CadHatchFillStyle>(document.Styles[hatched.GetFillStyleId()!.Value]);
        Assert.Equal(pattern, hatch.PatternId);
        Assert.Equal(Math.PI * 3 / 4, hatch.HatchAngle, 9);
        var faded = document.GetEntity(command.CreatedEntityIds[1]);
        var mirroredGradient = Assert.IsType<CadGradientFillStyle>(document.Styles[faded.GetFillStyleId()!.Value]);
        Assert.Equal(Math.PI * 5 / 6, mirroredGradient.GradientAngle, 9);
        // The source styles still serve the block itself.
        Assert.Equal(Math.PI / 4, document.GetStyle<CadHatchFillStyle>(fill).HatchAngle);
    }

    [Fact]
    public void AnAsymmetricPatternGetsAMirroredCopyThatUndoRemovesAndRedoRestores()
    {
        var document = CadDocument.Create("hatch");
        var brick = document.CreateHatchPattern("Brick", CadHatchPatternLines.Brick(4, 2));
        var fill = document.CreateHatchFillStyle("Brick fill", brick, CadColor.Red);
        var block = document.CreateBlockDefinition("Wall", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddRectangle(CadRectD.FromLTRB(0, 0, 9, 5), fillStyleId: fill).Id, block);
        var reference = document.AddBlockReference(block, new(20, 0), scaleY: -1);
        var patternsBefore = document.HatchPatterns.Keys.ToHashSet();
        var stylesBefore = document.Styles.Keys.ToHashSet();

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var mirrored = Assert.Single(document.HatchPatterns.Keys.Except(patternsBefore));
        var style = Assert.Single(document.Styles.Keys.Except(stylesBefore));
        Assert.Equal(mirrored, document.GetStyle<CadHatchFillStyle>(style).PatternId);
        var mirroredPattern = document.GetHatchPattern(mirrored);

        command.Undo(document);
        Assert.Equal(patternsBefore, document.HatchPatterns.Keys.ToHashSet());
        Assert.Equal(stylesBefore, document.Styles.Keys.ToHashSet());

        command.Execute(document);
        Assert.Same(mirroredPattern, document.GetHatchPattern(mirrored));
        Assert.Equal(style, document.GetEntity(Assert.Single(command.CreatedEntityIds)).GetFillStyleId());
    }

    [Fact]
    public void AFailedExplodeRemovesTheStylesItMade()
    {
        // The image in the second block refuses the mirror after the first block already needed a new fill style.
        var document = CadDocument.Create("rollback");
        var pattern = document.CreateHatchPattern("Lines", CadHatchPatternLines.Horizontal(2));
        var fill = document.CreateHatchFillStyle("Lines", pattern, CadColor.Green, 1, 0.3);
        var hatched = document.CreateBlockDefinition("Hatched", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddPolyline([new(0, 0), new(4, 0), new(4, 4)], true, fillStyleId: fill).Id, hatched);
        var logo = document.CreateBlockDefinition("Logo", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddImage(CadRectD.FromXYWH(0, 0, 4, 2), 2, 2, 8, new byte[16]).Id, logo);
        var first = document.AddBlockReference(hatched, new(20, 0), rotationRadians: 0.5);
        var second = document.AddBlockReference(logo, new(40, 0), scaleX: -1);
        var styles = document.Styles.Keys.ToHashSet();
        var entities = document.Entities.Keys.ToHashSet();

        Assert.Throws<NotSupportedException>(() => new ExplodeEntitiesCommand([first.Id, second.Id]).Execute(document));

        Assert.Equal(styles, document.Styles.Keys.ToHashSet());
        Assert.Equal(entities, document.Entities.Keys.ToHashSet());
        Assert.False(first.IsErased);
        // On its own the first reference does need a turned fill style, so the failed run had made one.
        new ExplodeEntitiesCommand([first.Id]).Execute(document);
        Assert.Single(document.Styles.Keys.Except(styles));
    }

    [Fact]
    public void ADegenerateCurveAfterAnExplodedOneIsNotErasedWithNothingInItsPlace()
    {
        // The "no geometry" guard counted pieces of the whole command, so once one curve had exploded a later curve
        // of zero length passed it and was erased with nothing in its place.
        var document = CadDocument.Create("degenerate");
        var good = document.AddPolyline([new(0, 0), new(5, 0), new(5, 5)], false);
        var point = document.AddPolyline([new(9, 9), new(9, 9)], false);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ExplodeEntitiesCommand([good.Id, point.Id]).Execute(document));

        Assert.Contains(point.Id.ToString(), error.Message);
        Assert.False(point.IsErased);
        Assert.False(good.IsErased);
        Assert.Equal(2, document.Entities.Count);
    }

    [Fact]
    public void AMirroredBlockWithADimensionExplodesWithTheDimensionMirroredAndReadable()
    {
        // Decision: unlike text, a dimension is allowed. Its strokes are laid out from its points with readable text,
        // as after MIRROR or after exploding a turned block, and the measured value stays the same.
        var document = CadDocument.Create("dimension");
        var block = document.CreateBlockDefinition("Detail", CadPointD.Origin);
        var dimension = document.AddDimension(new CadDimensionDefinition(CadDimensionKind.Aligned,
            [new CadDimensionAnchor(new CadPointD(0, 0)), new CadDimensionAnchor(new CadPointD(10, 0))],
            new CadPointD(5, 3), new CadDimensionStyle()));
        document.MoveEntityToBlock(dimension.Id, block);
        var reference = document.AddBlockReference(block, new(50, 0), scaleX: -1);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = Assert.IsType<CadDimension>(document.GetEntity(Assert.Single(command.CreatedEntityIds)));
        Assert.True(exploded.Definition.Anchors[0].Point.NearEquals(new CadPointD(50, 0), 1e-9));
        Assert.True(exploded.Definition.Anchors[1].Point.NearEquals(new CadPointD(40, 0), 1e-9));
        Assert.Equal(dimension.Measurement, exploded.Measurement, 9);
        Assert.Equal(dimension.DisplayText, exploded.DisplayText);
    }

    private static string[] DrawOrder(CadDocument document) =>
        document.GetEntitiesInBlockDrawOrderReverse(BlockId.ModelSpace)
            .Where(entity => !entity.IsErased)
            .Reverse()
            .Select(entity => entity.Name)
            .ToArray();

    private readonly record struct Stroke(CadColor Color, double Weight, LineTypeId LineType);

    // Direct2DBlockReferenceStyleResolver.TryResolve/ResolveChildStrokeColor for a reference in model space, with the
    // weight and line type of the child's own resources (Direct2DResourceCache.CreateEntityResources).
    private static Stroke DrawnInBlock(CadDocument document, CadBlockReference reference, CadEntity child)
    {
        var referenceLayer = document.GetLayer(reference.LayerId);
        var referenceColor = reference.ColorSource == CadColorSource.Explicit && GraphicStyle(document, reference.GraphicStyleId) is { } style
            ? style.StrokeColor
            : LayerStroke(document, referenceLayer);
        var color = child.ColorSource switch
        {
            CadColorSource.ByBlock => referenceColor,
            CadColorSource.ByLayer when child.LayerId.Equals(LayerId.Default) => LayerStroke(document, referenceLayer),
            _ => DrawnAtTopLevel(document, child).Color
        };
        var own = DrawnAtTopLevel(document, child);
        return own with { Color = color };
    }

    private static Stroke DrawnAtTopLevel(CadDocument document, CadEntity entity)
    {
        var layer = document.GetLayer(entity.LayerId);
        var graphic = GraphicStyle(document, entity.GetGraphicStyleId() ?? layer.DefaultGraphicStyleId);
        var color = entity.ColorSource == CadColorSource.Explicit
            ? graphic?.StrokeColor ?? LayerStroke(document, layer)
            : LayerStroke(document, layer);
        var weight = entity.UseLayerLineWeight
            ? layer.LineWeight
            : entity.LineWeight is { IsByLayer: false } own
                ? own
                : graphic?.LineWeight is { IsByLayer: false } styleWeight ? styleWeight : layer.LineWeight;
        return new Stroke(color, weight.Value, graphic?.LineTypeId ?? LineTypeId.Continuous);
    }

    private static CadGraphicStyle? GraphicStyle(CadDocument document, StyleId? styleId) =>
        styleId is { } id && document.TryGetStyle(id, out var style) ? style as CadGraphicStyle : null;

    private static CadColor LayerStroke(CadDocument document, CadLayer layer) =>
        GraphicStyle(document, layer.DefaultGraphicStyleId)?.StrokeColor ?? layer.Color;

    private static Func<CadPointD, CadPointD> BlockTransform(CadBlockDefinition definition, CadBlockReference reference)
    {
        var cosine = Math.Cos(reference.RotationRadians);
        var sine = Math.Sin(reference.RotationRadians);
        return point =>
        {
            var x = (point.X - definition.BasePoint.X) * reference.ScaleX;
            var y = (point.Y - definition.BasePoint.Y) * reference.ScaleY;
            return new CadPointD(reference.Position.X + x * cosine - y * sine, reference.Position.Y + x * sine + y * cosine);
        };
    }

    private readonly record struct HatchFamily(double Direction, double Spacing, double Phase);

    // Direct2DHatchRenderer.DrawLineSet: each family is the lines through anchor + scale * rotate(origin + k * offset,
    // hatch angle) in direction (line angle + hatch angle), drawn in the entity's own turned frame
    // (Direct2DEntityRenderer.TryGetGeometryRotation) and then through any block transform.
    private static HatchFamily[] DrawnHatch(CadDocument document, CadEntity entity, Func<CadPointD, CadPointD> toWorld)
    {
        var style = document.GetStyle<CadHatchFillStyle>(entity.GetFillStyleId()!.Value);
        var pattern = document.GetHatchPattern(style.PatternId);
        var (turn, center, bounds) = entity switch
        {
            CadRectangle rectangle => (rectangle.RotationRadians, rectangle.FrameBounds.Center, rectangle.FrameBounds),
            CadEllipse ellipse => (ellipse.RotationRadians, ellipse.Center,
                CadRectD.FromCenter(ellipse.Center, ellipse.RadiusX * 2, ellipse.RadiusY * 2)),
            _ => (0.0, entity.Bounds.Center, entity.Bounds)
        };
        CadPointD World(CadPointD framePoint) => toWorld(center + Rotate(framePoint - center, turn));
        var anchor = new CadPointD(bounds.MinX + style.HatchOrigin.X, bounds.MaxY + style.HatchOrigin.Y);

        return pattern.Lines.Select(line =>
        {
            var direction = line.Angle * Math.PI / 180 + style.HatchAngle;
            var onLine = anchor + Rotate(line.Origin - CadPointD.Origin, style.HatchAngle) * style.HatchScale;
            var along = onLine + new CadVectorD(Math.Cos(direction), Math.Sin(direction));
            var nextLine = onLine + Rotate(line.Offset, style.HatchAngle) * style.HatchScale;
            var (w0, w1, w2) = (World(onLine), World(along), World(nextLine));
            var unit = (w1 - w0) / (w1 - w0).Length;
            var angle = Math.Atan2(unit.Y, unit.X);
            if (angle < 0)
                angle += Math.PI;
            if (angle >= Math.PI - 1e-12)
                angle -= Math.PI;
            var normal = new CadVectorD(-Math.Sin(angle), Math.Cos(angle));
            var spacing = Math.Abs((w2 - w0).Dot(normal));
            var phase = (w0 - CadPointD.Origin).Dot(normal) % spacing;
            return new HatchFamily(angle, spacing, phase < 0 ? phase + spacing : phase);
        }).ToArray();
    }

    private static void AssertSameHatch(HatchFamily[] expected, HatchFamily[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var index = 0; index < expected.Length; index++)
        {
            var (e, a) = (expected[index], actual[index]);
            var turn = Math.Abs(e.Direction - a.Direction);
            Assert.True(Math.Min(turn, Math.PI - turn) < 1e-9, $"Family {index} direction {a.Direction} instead of {e.Direction}.");
            Assert.True(Math.Abs(e.Spacing - a.Spacing) < 1e-9, $"Family {index} spacing {a.Spacing} instead of {e.Spacing}.");
            var phase = Math.Abs(e.Phase - a.Phase) % e.Spacing;
            Assert.True(Math.Min(phase, e.Spacing - phase) < 1e-7, $"Family {index} lines shifted: phase {a.Phase} instead of {e.Phase}.");
        }
    }

    private static CadVectorD Rotate(CadVectorD vector, double angle) => new(
        vector.X * Math.Cos(angle) - vector.Y * Math.Sin(angle),
        vector.X * Math.Sin(angle) + vector.Y * Math.Cos(angle));
}
