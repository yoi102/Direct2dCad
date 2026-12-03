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
    public void AnExplicitLayerZeroChildWithoutAStyleKeepsTheReferenceLayerColourAndNeedsNoStyle()
    {
        // Its explicit colour falls back to its layer's, which in a block is the reference's (the screen renderer and
        // SVG/PDF export); explode took layer 0's and gave the child a new style in that colour.
        var document = CadDocument.Create("explicit");
        document.GetLayer(LayerId.Default).SetColor(CadColor.White);
        var walls = document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        var block = document.CreateBlockDefinition("Tick", CadPointD.Origin);
        var line = document.AddLine(new(0, 0), new(10, 0));
        line.SetColorSource(CadColorSource.Explicit);
        document.MoveEntityToBlock(line.Id, block);
        var reference = document.AddBlockReference(block, new(50, 0), walls);
        var drawn = DrawnInBlock(document, reference, line);
        var styles = document.Styles.Count;

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal((walls, CadColorSource.Explicit, (StyleId?)null),
            (exploded.LayerId, exploded.ColorSource, exploded.GetGraphicStyleId()));
        Assert.Equal(drawn, DrawnAtTopLevel(document, exploded));
        Assert.Equal(CadColor.Red, drawn.Color);
        Assert.Equal(styles, document.Styles.Count);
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
    public void InsideABlockAByBlockChildOfALayerZeroReferenceKeepsFollowingTheOuterReference()
    {
        // The renderer hands a layer-0 reference inside a block the layer of whatever draws that block, so its ByBlock
        // child took that layer's colour; explode fixed it to layer 0's own colour. ByBlock still follows the outer
        // reference (exact unless that reference is explicitly coloured); a layer-0 ByLayer child stays ByLayer.
        var document = CadDocument.Create("nested");
        var walls = document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        var inner = document.CreateBlockDefinition("Inner", CadPointD.Origin);
        var edge = document.AddLine(new(0, 0), new(1, 0), walls);
        edge.SetColorSource(CadColorSource.ByBlock);
        document.MoveEntityToBlock(edge.Id, inner);
        document.MoveEntityToBlock(document.AddLine(new(0, 1), new(1, 1)).Id, inner);
        var outer = document.CreateBlockDefinition("Outer", CadPointD.Origin);
        var reference = document.AddBlockReference(inner, new(5, 5), ownerBlockId: outer);
        document.AddBlockReference(outer, new(50, 0), walls);
        var styles = document.Styles.Count;

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = command.CreatedEntityIds.Select(document.GetEntity).ToArray();
        Assert.Equal([(walls, CadColorSource.ByBlock), (LayerId.Default, CadColorSource.ByLayer)],
            exploded.Select(entity => (entity.LayerId, entity.ColorSource)));
        Assert.All(exploded, entity => Assert.Equal(outer, entity.OwnerBlockId));
        Assert.Equal(styles, document.Styles.Count);
    }

    [Fact]
    public void InsideABlockALayerZeroChildOfAScaledLayerZeroReferenceKeepsTakingTheOuterLayerStroke()
    {
        // Without a style of its own it is drawn with the colour and line type of the layer of whatever references the
        // outer block (Direct2DBlockReferenceStyleResolver.ResolveChildStrokeColor/ResolveChildStroke): red and
        // continuous here. To scale its dashes, explode gave it a copy of layer 0's dashed default style, so it drew in
        // layer 0's colour, dashed.
        var document = CadDocument.Create("nested");
        var hidden = document.CreateLineType("Hidden", [5, -2.5]);
        document.SetLayerDefaultGraphicStyle(LayerId.Default,
            document.CreateGraphicStyle("Layer 0 pen", CadColor.White, CadLineWeight.ByLayer, hidden));
        var walls = document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        var inner = document.CreateBlockDefinition("Inner", CadPointD.Origin);
        var child = document.AddLine(new(0, 0), new(10, 0));
        child.SetColorSource(CadColorSource.Explicit);
        document.MoveEntityToBlock(child.Id, inner);
        var outer = document.CreateBlockDefinition("Outer", CadPointD.Origin);
        var reference = document.AddBlockReference(inner, new(5, 5), scaleX: 2, scaleY: 2, ownerBlockId: outer);
        document.AddBlockReference(outer, new(50, 0), walls);
        var (lineTypes, styles) = (document.LineTypes.Count, document.Styles.Count);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal((outer, LayerId.Default, CadColorSource.Explicit), (exploded.OwnerBlockId, exploded.LayerId, exploded.ColorSource));
        Assert.Null(exploded.GetGraphicStyleId());
        Assert.Equal((lineTypes, styles), (document.LineTypes.Count, document.Styles.Count));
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

    [Theory]
    [InlineData(CadGradientKind.Radial, false)]
    [InlineData(CadGradientKind.Linear, true)]
    public void AnOffCentreGradientKeepsItsCentreWhereTheBlockDrewIt(CadGradientKind kind, bool mirrored)
    {
        // The centre is the frame's centre plus GradientOrigin (CadGradientFillLayout); the block turned and scaled it,
        // and the exploded child's frame is measured anew, so the origin has to be measured again from it.
        var document = CadDocument.Create("gradient");
        var gradient = document.CreateGradientFillStyle("Off centre", kind,
            [new CadGradientStop(0, CadColor.White), new CadGradientStop(1, CadColor.Blue)],
            gradientOrigin: new CadPointD(5, 2), isCentered: false);
        var block = document.CreateBlockDefinition("Tile", CadPointD.Origin);
        var child = document.AddPolyline([new(0, 0), new(40, 0), new(40, 20), new(0, 20)], true, fillStyleId: gradient);
        document.MoveEntityToBlock(child.Id, block);
        var reference = document.AddBlockReference(block, new(100, 0), rotationRadians: Math.PI / 2, scaleX: mirrored ? -2 : 2, scaleY: 2);
        var style = document.GetStyle<CadGradientFillStyle>(gradient);
        var drawnCentre = (CadGradientFillLayout.GetGradientToOwner(child, style) *
                           CadBlockTransform.Create(document.GetBlock(block), reference))
            .TransformPoint(CadGradientFillLayout.RadialCenter);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        var explodedStyle = Assert.IsType<CadGradientFillStyle>(document.Styles[exploded.GetFillStyleId()!.Value]);
        Assert.False(explodedStyle.IsCentered);
        var centre = CadGradientFillLayout.GetGradientToOwner(exploded, explodedStyle).TransformPoint(CadGradientFillLayout.RadialCenter);
        Assert.True(centre.DistanceTo(drawnCentre) < 1e-9, $"The centre moved from {drawnCentre} to {centre}.");
        // The block itself keeps drawing with the source style.
        Assert.Equal(new CadPointD(5, 2), style.GradientOrigin);
    }

    [Theory]
    [InlineData(2.0, 2.0, 0.6)]
    [InlineData(-2.0, 2.0, 0.6)]
    [InlineData(1.0, -1.0, 1.1)]
    [InlineData(3.0, 3.0, 0.0)]
    public void ALinearGradientKeepsItsColourAtEveryPointWhereTheBlockDrewIt(double scaleX, double scaleY, double rotation)
    {
        // A linear gradient's angle lives in the unit square stretched over the fill frame (CadGradientFillLayout,
        // Direct2DGradientFillBrush), so its bands are only perpendicular to the angle on a square frame. A polyline's
        // frame is its bounds: turned by the block, carrying the angle as a drawing direction tilted and stretched the
        // bands (a 30 degree gradient on a 30 x 10 triangle in a block turned by 0.6 rad came out up to a tenth of the
        // gradient off), and the turned bounds' centre moved them too.
        var document = CadDocument.Create("gradient");
        GradientStyle(document, "Fade", isCentered: true, out var centred);
        GradientStyle(document, "Off centre", isCentered: false, out var offCentre);
        var block = document.CreateBlockDefinition("Tile", new CadPointD(3, 1));
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(40, 0, 60, 8), fillStyleId: centred);
        rectangle.SetRotation(0.4);
        var children = new CadEntity[]
        {
            document.AddPolyline([new(0, 0), new(30, 0), new(0, 10)], true, fillStyleId: centred),
            document.AddPolyline([new(0, 20), new(12, 20), new(12, 50)], true, fillStyleId: offCentre),
            rectangle,
            document.AddCircle(new CadPointD(80, 5), 5, fillStyleId: centred),
        };
        foreach (var child in children)
            document.MoveEntityToBlock(child.Id, block);
        var reference = document.AddBlockReference(block, new(100, 50), rotationRadians: rotation, scaleX: scaleX, scaleY: scaleY);
        var blockTransform = CadBlockTransform.Create(document.GetBlock(block), reference);
        var samples = children.Select(child => SamplePoints(child.Bounds).Select(blockTransform.TransformPoint).ToArray()).ToArray();
        var drawn = children.Select((child, index) => StopPositions(document, child, blockTransform, samples[index])).ToArray();

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        Assert.Equal(children.Length, command.CreatedEntityIds.Count);
        for (var index = 0; index < children.Length; index++)
        {
            var exploded = document.GetEntity(command.CreatedEntityIds[index]);
            var positions = StopPositions(document, exploded, CadMatrixD.Identity, samples[index]);
            for (var sample = 0; sample < positions.Length; sample++)
            {
                Assert.True(Math.Abs(positions[sample] - drawn[index][sample]) < 1e-9,
                    $"Child {index} at {samples[index][sample]}: stop position {positions[sample]} instead of {drawn[index][sample]}.");
            }
        }
        // The block itself keeps drawing with the source styles.
        Assert.Equal(Math.PI / 6, document.GetStyle<CadGradientFillStyle>(centred).GradientAngle);

        static void GradientStyle(CadDocument document, string name, bool isCentered, out StyleId styleId) =>
            styleId = document.CreateGradientFillStyle(name, CadGradientKind.Linear,
                [new CadGradientStop(0, CadColor.Red), new CadGradientStop(1, CadColor.Blue)], Math.PI / 6, 1.3,
                new CadPointD(2, -3), isCentered);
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
    public void AFailedExplodeRemovesTheLineTypesItMade()
    {
        // The second reference's image refuses the mirror after the first one's dashes needed a longer line type.
        var document = CadDocument.Create("rollback");
        var dashed = document.CreateGraphicStyle("Dashed", CadColor.Red, CadLineWeight.Default, document.CreateLineType("Dash", [2, -1]));
        var frame = document.CreateBlockDefinition("Frame", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(4, 0), graphicStyleId: dashed).Id, frame);
        var logo = document.CreateBlockDefinition("Logo", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddImage(CadRectD.FromXYWH(0, 0, 4, 2), 2, 2, 8, new byte[16]).Id, logo);
        var first = document.AddBlockReference(frame, new(20, 0), scaleX: 3, scaleY: 3);
        var second = document.AddBlockReference(logo, new(40, 0), scaleX: -1);
        var (lineTypes, styles) = (document.LineTypes.Keys.ToHashSet(), document.Styles.Keys.ToHashSet());

        Assert.Throws<NotSupportedException>(() => new ExplodeEntitiesCommand([first.Id, second.Id]).Execute(document));

        Assert.Equal(lineTypes, document.LineTypes.Keys.ToHashSet());
        Assert.Equal(styles, document.Styles.Keys.ToHashSet());
        // On its own the first reference does need one, so the failed run had made it.
        new ExplodeEntitiesCommand([first.Id]).Execute(document);
        Assert.Single(document.LineTypes.Keys.Except(lineTypes));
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

    [Theory]
    [InlineData(2.0, 2.0)]
    [InlineData(-2.0, 2.0)]
    [InlineData(0.5, -0.5)]
    public void ExplodedChildrenKeepTheDashLengthsTheScaledBlockDrewThem(double scaleX, double scaleY)
    {
        // The block draws line-type dashes in the definition's units, scaled with the reference; the exploded copies
        // were drawn with the unscaled pattern, so a dashed edge in a block at scale 2 came out with half-length dashes.
        var document = CadDocument.Create("dashes");
        var hidden = document.CreateLineType("Hidden", [5, -2.5], "Hidden ___ ___");
        var hiddenStyle = document.CreateGraphicStyle("Hidden edge", CadColor.Red, new CadLineWeight(0.35), hidden);
        var block = document.CreateBlockDefinition("Frame", CadPointD.Origin);
        var edge = document.AddLine(new(0, 0), new(10, 0), graphicStyleId: hiddenStyle);
        document.MoveEntityToBlock(edge.Id, block);
        var reference = document.AddBlockReference(block, new(50, 0), scaleX: scaleX, scaleY: scaleY);
        var scale = Math.Abs(scaleX);
        var lineTypesBefore = document.LineTypes.Keys.ToHashSet();
        var stylesBefore = document.Styles.Keys.ToHashSet();

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        var style = document.GetStyle<CadGraphicStyle>(exploded.GetGraphicStyleId()!.Value);
        var lineType = document.GetLineType(style.LineTypeId);
        Assert.Equal([5 * scale, -2.5 * scale], lineType.DashPattern);
        Assert.Equal($"Hidden x{scale.ToString(System.Globalization.CultureInfo.InvariantCulture)}", lineType.Name);
        Assert.Equal("Hidden ___ ___", lineType.Description);
        // Only the dashes change: the colour, weight and colour source are the style's own.
        Assert.Equal((CadColor.Red, new CadLineWeight(0.35)), (style.StrokeColor, style.LineWeight));
        Assert.Equal(edge.ColorSource, exploded.ColorSource);
        Assert.Equal(hidden, document.GetStyle<CadGraphicStyle>(hiddenStyle).LineTypeId);

        // Undo takes away the line type and style it made; redo brings the same ones back.
        var createdLineType = Assert.Single(document.LineTypes.Keys.Except(lineTypesBefore));
        var createdStyle = Assert.Single(document.Styles.Keys.Except(stylesBefore));
        command.Undo(document);
        Assert.Equal(lineTypesBefore, document.LineTypes.Keys.ToHashSet());
        Assert.Equal(stylesBefore, document.Styles.Keys.ToHashSet());
        command.Execute(document);
        Assert.Same(lineType, document.GetLineType(createdLineType));
        Assert.Same(style, document.Styles[createdStyle]);
        Assert.Equal(createdStyle, exploded.GetGraphicStyleId());
    }

    [Fact]
    public void AByBlockDashedChildOfAScaledExplicitReferenceGetsOneStyleWithTheColourAndTheLongerDashes()
    {
        var document = CadDocument.Create("dashes");
        var hidden = document.CreateLineType("Hidden", [5, -2.5]);
        var hiddenStyle = document.CreateGraphicStyle("Hidden edge", CadColor.White, new CadLineWeight(0.18), hidden);
        var red = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var block = document.CreateBlockDefinition("Valve", CadPointD.Origin);
        var edge = document.AddLine(new(0, 0), new(10, 0), graphicStyleId: hiddenStyle);
        edge.SetColorSource(CadColorSource.ByBlock);
        document.MoveEntityToBlock(edge.Id, block);
        var reference = document.AddBlockReference(block, new(50, 0), graphicStyleId: red, scaleX: 4, scaleY: -4);
        var (lineTypes, styles) = (document.LineTypes.Count, document.Styles.Count);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = document.GetEntity(Assert.Single(command.CreatedEntityIds));
        var style = document.GetStyle<CadGraphicStyle>(exploded.GetGraphicStyleId()!.Value);
        Assert.Equal((CadColor.Red, new CadLineWeight(0.18)), (style.StrokeColor, style.LineWeight));
        Assert.Equal([20.0, -10], document.GetLineType(style.LineTypeId).DashPattern);
        Assert.Equal(CadColorSource.Explicit, exploded.ColorSource);
        Assert.Equal((lineTypes + 1, styles + 1), (document.LineTypes.Count, document.Styles.Count));

        command.Undo(document);
        Assert.Equal((lineTypes, styles), (document.LineTypes.Count, document.Styles.Count));
    }

    [Fact]
    public void AScaledDashPatternReusesAnEqualLineTypeAndStyle()
    {
        var document = CadDocument.Create("dashes");
        var hidden = document.CreateLineType("Hidden", [5, -2.5]);
        var twice = document.CreateLineType("Hidden2", [10, -5]);
        var hiddenStyle = document.CreateGraphicStyle("Hidden edge", CadColor.Red, CadLineWeight.Default, hidden);
        var twiceStyle = document.CreateGraphicStyle("Hidden2 edge", CadColor.Red, CadLineWeight.Default, twice);
        var block = document.CreateBlockDefinition("Frame", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(10, 0), graphicStyleId: hiddenStyle).Id, block);
        document.MoveEntityToBlock(document.AddArc(new(0, 0), 4, 0, 2, graphicStyleId: hiddenStyle).Id, block);
        var references = new[]
        {
            document.AddBlockReference(block, new(50, 0), scaleX: 2, scaleY: 2),
            document.AddBlockReference(block, new(90, 0), scaleX: -2, scaleY: 2),
        };
        var lineTypes = document.LineTypes.Count;
        var styles = document.Styles.Count;

        var command = new ExplodeEntitiesCommand(references.Select(reference => reference.Id));
        command.Execute(document);

        Assert.Equal(4, command.CreatedEntityIds.Count);
        Assert.All(command.CreatedEntityIds, id => Assert.Equal(twiceStyle, document.GetEntity(id).GetGraphicStyleId()));
        Assert.Equal((lineTypes, styles), (document.LineTypes.Count, document.Styles.Count));
    }

    [Fact]
    public void AByLayerChildKeepsFollowingItsLayerWithTheScaledDashes()
    {
        // The line type came from the layer's default style; the copy needs a style of its own for the longer
        // dashes, but its colour and weight still follow the layer.
        var document = CadDocument.Create("dashes");
        var center = document.CreateLineType("Center", [8, -2, 2, -2]);
        var layerStyle = document.CreateGraphicStyle("Axes", CadColor.Blue, CadLineWeight.ByLayer, center);
        var axes = document.CreateLayer("Axes", CadColor.Green, new CadLineWeight(0.5), layerStyle);
        var block = document.CreateBlockDefinition("Axis", CadPointD.Origin);
        var axis = document.AddLine(new(0, 0), new(10, 0), axes);
        document.MoveEntityToBlock(axis.Id, block);
        var plain = document.AddBlockReference(block, new(0, 20));
        var reference = document.AddBlockReference(block, new(50, 0), scaleX: 3, scaleY: 3);

        var command = new ExplodeEntitiesCommand([plain.Id, reference.Id]);
        command.Execute(document);

        // At scale 1 nothing changes; at scale 3 the dashes are three times as long.
        var unscaled = document.GetEntity(command.CreatedEntityIds[0]);
        Assert.Null(unscaled.GetGraphicStyleId());
        var exploded = document.GetEntity(command.CreatedEntityIds[1]);
        Assert.Equal(axes, exploded.LayerId);
        Assert.Equal(CadColorSource.ByLayer, exploded.ColorSource);
        Assert.True(exploded.UseLayerLineWeight);
        var style = document.GetStyle<CadGraphicStyle>(exploded.GetGraphicStyleId()!.Value);
        Assert.Equal([24.0, -6, 6, -6], document.GetLineType(style.LineTypeId).DashPattern);
        Assert.Equal((CadColor.Blue, CadLineWeight.ByLayer), (style.StrokeColor, style.LineWeight));
        Assert.Equal("Axes x3", style.Name);
        // A layer's stroke colour is its default style's.
        document.SetLayerDefaultGraphicStyle(axes, null);
        var drawn = DrawnAtTopLevel(document, exploded);
        Assert.Equal((CadColor.Green, 0.5), (drawn.Color, drawn.Weight));
    }

    [Fact]
    public void ANestedReferenceKeepsItsDashesThroughItsOwnScale()
    {
        // Its own scale takes on the outer reference's, which scales its children's dashes already.
        var document = CadDocument.Create("dashes");
        var hiddenStyle = document.CreateGraphicStyle("Hidden edge", CadColor.Red, CadLineWeight.Default,
            document.CreateLineType("Hidden", [5, -2.5]));
        var inner = document.CreateBlockDefinition("Inner", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(10, 0), graphicStyleId: hiddenStyle).Id, inner);
        var outer = document.CreateBlockDefinition("Outer", CadPointD.Origin);
        document.AddBlockReference(inner, new(1, 1), graphicStyleId: hiddenStyle, ownerBlockId: outer);
        var reference = document.AddBlockReference(outer, new(50, 0), scaleX: 2, scaleY: 2);
        var lineTypes = document.LineTypes.Count;

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var nested = Assert.IsType<CadBlockReference>(document.GetEntity(Assert.Single(command.CreatedEntityIds)));
        Assert.Equal((2.0, 2.0), (nested.ScaleX, nested.ScaleY));
        Assert.Equal(hiddenStyle, nested.GraphicStyleId);
        Assert.Equal(lineTypes, document.LineTypes.Count);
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
            // Without a style of its own an explicit colour falls back to the layer's, here the reference's.
            CadColorSource.Explicit when child.LayerId.Equals(LayerId.Default) &&
                                         GraphicStyle(document, child.GetGraphicStyleId()) is null =>
                LayerStroke(document, referenceLayer),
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

    private static IEnumerable<CadPointD> SamplePoints(CadRectD bounds) =>
        from row in Enumerable.Range(0, 5)
        from column in Enumerable.Range(0, 5)
        select new CadPointD(bounds.MinX + bounds.Width * column / 4, bounds.MinY + bounds.Height * row / 4);

    // Where along a linear gradient's stops each drawing point lies, as Direct2D's linear gradient brush finds it: the
    // point taken back into gradient space (the brush transform, CadGradientFillLayout.GetGradientToOwner, under
    // whatever the entity is drawn through) and projected onto the axis from the first stop to the last.
    private static double[] StopPositions(CadDocument document, CadEntity entity, CadMatrixD ownerToWorld, CadPointD[] points)
    {
        var style = document.GetStyle<CadGradientFillStyle>(entity.GetFillStyleId()!.Value);
        var worldToGradient = (CadGradientFillLayout.GetGradientToOwner(entity, style) * ownerToWorld).Invert();
        var (start, end) = CadGradientFillLayout.GetLinearAxis(style);
        var axis = end - start;
        return points.Select(point => (worldToGradient.TransformPoint(point) - start).Dot(axis) / axis.Dot(axis)).ToArray();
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
