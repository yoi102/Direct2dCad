using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class Phase2ReviewFixesTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AsymmetricTriangleCenteredLinearGradientMatchesExplodeAfterRotateAndMirror(bool mirror)
    {
        CadPointD[] triangle = [new(0, 0), new(40, 0), new(5, 25)];
        var angle = 35 * Math.PI / 180;

        var exploded = CadDocument.Create("Explode");
        var fill1 = exploded.CreateGradientFillStyle(
            "Band",
            CadGradientKind.Linear,
            [new(0, CadColor.Red), new(1, CadColor.Blue)],
            15 * Math.PI / 180,
            1.0);
        var tri1 = exploded.AddPolyline(triangle, true, fillStyleId: fill1);
        var block = exploded.CreateBlockDefinition("TriBlock", CadPointD.Origin);
        exploded.MoveEntityToBlock(tri1.Id, block);
        var reference = exploded.AddBlockReference(
            block,
            new CadPointD(50, 20),
            rotationRadians: angle,
            scaleX: mirror ? -1 : 1,
            scaleY: 1);
        var explode = new ExplodeEntitiesCommand([reference.Id]);
        explode.Execute(exploded);
        var fromBlock = exploded.GetEntity(Assert.Single(explode.CreatedEntityIds));

        var moved = CadDocument.Create("Transform");
        var fill2 = moved.CreateGradientFillStyle(
            "Band",
            CadGradientKind.Linear,
            [new(0, CadColor.Red), new(1, CadColor.Blue)],
            15 * Math.PI / 180,
            1.0);
        var tri2 = moved.AddPolyline(triangle, true, fillStyleId: fill2);
        if (mirror)
            new MirrorEntitiesCommand([tri2.Id], CadPointD.Origin, Math.PI * 0.5).Execute(moved);
        new RotateEntitiesCommand([tri2.Id], CadPointD.Origin, angle).Execute(moved);
        new MoveEntitiesCommand([tri2.Id], new CadVectorD(50, 20)).Execute(moved);

        var bounds = fromBlock.Bounds;
        for (var i = 0; i <= 4; i++)
        for (var j = 0; j <= 4; j++)
        {
            var pt = new CadPointD(bounds.MinX + bounds.Width * i / 4, bounds.MinY + bounds.Height * j / 4);
            var expected = EvaluateLinearGradient(exploded, fromBlock, pt);
            var actual = EvaluateLinearGradient(moved, tri2, pt);
            Assert.True(Math.Abs(expected - actual) < 1e-6,
                $"Mismatch at {pt}: explode={expected:F6}, transform={actual:F6}");
        }
    }

    [Fact]
    public void RotateRectangleQuarterTurnAndTwo45DegreeTurnsProduceIdenticalWorldHatch()
    {
        var doc90 = CadDocument.Create("90");
        var pat90 = doc90.CreateHatchPattern("Lines", [new CadHatchLineDefinition(45, CadPointD.Origin, new CadVectorD(0, 2))]);
        var hatch90 = doc90.CreateHatchFillStyle("H", pat90, CadColor.Black, 1.0, 0.0);
        var rect90 = doc90.AddRectangle(CadRectD.FromXYWH(0, 0, 10, 6), fillStyleId: hatch90);
        var pivot = rect90.FrameBounds.Center;
        var rotate90 = new RotateEntitiesCommand([rect90.Id], pivot, Math.PI * 0.5);
        rotate90.Execute(doc90);

        var doc45 = CadDocument.Create("45x2");
        var pat45 = doc45.CreateHatchPattern("Lines", [new CadHatchLineDefinition(45, CadPointD.Origin, new CadVectorD(0, 2))]);
        var hatch45 = doc45.CreateHatchFillStyle("H", pat45, CadColor.Black, 1.0, 0.0);
        var rect45 = doc45.AddRectangle(CadRectD.FromXYWH(0, 0, 10, 6), fillStyleId: hatch45);
        new RotateEntitiesCommand([rect45.Id], pivot, Math.PI * 0.25).Execute(doc45);
        new RotateEntitiesCommand([rect45.Id], pivot, Math.PI * 0.25).Execute(doc45);

        var (anchor90, dir90) = WorldHatchFrame(doc90, rect90);
        var (anchor45, dir45) = WorldHatchFrame(doc45, rect45);
        Assert.True(anchor90.NearEquals(anchor45, 1e-9), $"anchor90={anchor90}, anchor45={anchor45}");
        Assert.True(dir90.NearEquals(dir45, 1e-9), $"dir90={dir90}, dir45={dir45}");

        // Undo restores original style and removes created hatch style.
        rotate90.Undo(doc90);
        Assert.Equal(hatch90, rect90.FillStyleId);
    }

    [Fact]
    public void ScaleAndMirrorTransformHatchStyleAndUndoCleansUpCreatedPatternsAndStyles()
    {
        var document = CadDocument.Create("HatchTransform");
        var customPattern = document.CreateHatchPattern(
            "AsymDash",
            [new CadHatchLineDefinition(30, new CadPointD(0, 0), new CadVectorD(1, 2), [4, -2, 1, -2])]);
        var hatchId = document.CreateHatchFillStyle("CustomHatch", customPattern, CadColor.Blue, 1.5, 0.2, new CadPointD(1, 0.5));
        var poly = document.AddPolyline([new(0, 0), new(20, 0), new(20, 10), new(0, 10)], true, fillStyleId: hatchId);

        var stylesBefore = document.Styles.Count;
        var patternsBefore = document.HatchPatterns.Count;

        var scale = new ScaleEntitiesCommand([poly.Id], CadPointD.Origin, 2.0);
        scale.Execute(document);
        var scaledStyle = document.GetStyle<CadHatchFillStyle>(poly.FillStyleId!.Value);
        Assert.Equal(3.0, scaledStyle.HatchScale, 9);

        scale.Undo(document);
        Assert.Equal(hatchId, poly.FillStyleId);
        Assert.Equal(stylesBefore, document.Styles.Count);

        var mirrorKeep = new MirrorEntitiesCommand([poly.Id], CadPointD.Origin, Math.PI * 0.5, keepSource: true);
        mirrorKeep.Execute(document);
        var copy = Assert.IsType<CadPolyline>(document.GetEntity(Assert.Single(mirrorKeep.CreatedEntityIds)));
        var mirroredStyle = document.GetStyle<CadHatchFillStyle>(copy.FillStyleId!.Value);
        Assert.NotEqual(customPattern, mirroredStyle.PatternId);
        Assert.True(document.HatchPatterns.Count > patternsBefore);

        mirrorKeep.Undo(document);
        Assert.Equal(stylesBefore, document.Styles.Count);
        Assert.Equal(patternsBefore, document.HatchPatterns.Count);

        mirrorKeep.Execute(document);
        Assert.True(document.HatchPatterns.ContainsKey(mirroredStyle.PatternId));
        Assert.Equal(mirroredStyle.Id, copy.FillStyleId);
    }

    [Fact]
    public void CreateBlockRemapsAssociativeDimensionOwnerBlockAndUndoRestoresIt()
    {
        var document = CadDocument.Create("BlockDim");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(20, 0));
        var dimDef = new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [
                new CadDimensionAnchor(line.Start, new CadGeometryReference(line.Id.Value, BlockId.ModelSpace.Value, CadReferenceFeature.LineStart)),
                new CadDimensionAnchor(line.End, new CadGeometryReference(line.Id.Value, BlockId.ModelSpace.Value, CadReferenceFeature.LineEnd))
            ],
            new CadPointD(10, 5),
            new CadDimensionStyle());
        var dim = document.AddDimension(dimDef);

        var create = new CreateBlockCommand([line.Id, dim.Id], "DimBlock", new CadPointD(0, 0), BlockId.ModelSpace, LayerId.Default);
        create.Execute(document);

        var blockId = create.CreatedBlockId!.Value;
        Assert.Equal(CadAssociationState.Valid, dim.AssociationState);
        Assert.All(dim.Definition.Anchors, a => Assert.Equal(blockId.Value, a.Reference!.OwnerBlockId));

        create.Undo(document);
        Assert.Equal(CadAssociationState.Valid, dim.AssociationState);
        Assert.All(dim.Definition.Anchors, a => Assert.Equal(BlockId.ModelSpace.Value, a.Reference!.OwnerBlockId));
    }

    [Fact]
    public void ExplodeWithNonZeroBasePointTransformsAssociativeDimensionAccurately()
    {
        var document = CadDocument.Create("ExplodeDim");
        var blockId = document.CreateBlockDefinition("OffsetDim", new CadPointD(10, 10));
        var line = document.AddLine(new CadPointD(10, 10), new CadPointD(30, 10));
        document.MoveEntityToBlock(line.Id, blockId);
        var dimDef = new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [
                new CadDimensionAnchor(line.Start, new CadGeometryReference(line.Id.Value, blockId.Value, CadReferenceFeature.LineStart)),
                new CadDimensionAnchor(line.End, new CadGeometryReference(line.Id.Value, blockId.Value, CadReferenceFeature.LineEnd))
            ],
            new CadPointD(20, 15),
            new CadDimensionStyle());
        var dim = document.AddDimension(dimDef, owner: blockId);
        Assert.Equal(CadAssociationState.Valid, dim.AssociationState);

        // 1) Rotated + scaled block reference with non-zero base point.
        var rotatedRef = document.AddBlockReference(blockId, new CadPointD(100, 50), rotationRadians: Math.PI * 0.5, scaleX: 2, scaleY: 2);
        var explodeRotated = new ExplodeEntitiesCommand([rotatedRef.Id]);
        explodeRotated.Execute(document);
        var explodedLine = explodeRotated.CreatedEntityIds.Select(document.GetEntity).OfType<CadLine>().Single();
        var explodedDim = explodeRotated.CreatedEntityIds.Select(document.GetEntity).OfType<CadDimension>().Single();
        Assert.True(explodedDim.Definition.Anchors[0].Point.NearEquals(explodedLine.Start, 1e-9));
        Assert.True(explodedDim.Definition.Anchors[1].Point.NearEquals(explodedLine.End, 1e-9));

        // 2) Pure translation preserves associative state and updates anchors.
        var translatedRef = document.AddBlockReference(blockId, new CadPointD(50, 25));
        var explodeTranslated = new ExplodeEntitiesCommand([translatedRef.Id]);
        explodeTranslated.Execute(document);
        var tLine = explodeTranslated.CreatedEntityIds.Select(document.GetEntity).OfType<CadLine>().Single();
        var tDim = explodeTranslated.CreatedEntityIds.Select(document.GetEntity).OfType<CadDimension>().Single();
        Assert.Equal(CadAssociationState.Valid, tDim.AssociationState);
        Assert.True(tDim.Definition.Anchors[0].Point.NearEquals(tLine.Start, 1e-9));
        Assert.True(tDim.Definition.Anchors[1].Point.NearEquals(tLine.End, 1e-9));
    }

    [Fact]
    public void ExplodeGuardsDoubleNegativeOleCompositeSplineAndLockedChildLayers()
    {
        var document = CadDocument.Create("ExplodeGuards");
        var splinePath = document.AddCompositePath(
            new CadPointD(0, 0),
            [new CadCompositeSplineSegment([new CadPointD(5, 5), new CadPointD(10, 0)])],
            closed: false);
        Assert.False(ExplodeEntitiesCommand.CanExplode(splinePath));

        var oleBlock = document.CreateBlockDefinition("OleBlock", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddOleObject(CadRectD.FromXYWH(0, 0, 5, 5), [1, 2, 3]).Id, oleBlock);
        var doubleNegRef = document.AddBlockReference(oleBlock, new CadPointD(10, 10), scaleX: -1, scaleY: -1);
        Assert.Throws<NotSupportedException>(() => new ExplodeEntitiesCommand([doubleNegRef.Id]).Execute(document));
        Assert.False(doubleNegRef.IsErased);

        // Locked child layer rejects explode; locked Layer 0 allows Layer-0 child when reference layer is unlocked.
        var lockedLayer = document.CreateLayer("LockedChild", CadColor.Red, CadLineWeight.Default);
        var unlockedLayer = document.CreateLayer("UnlockedRef", CadColor.Green, CadLineWeight.Default);
        var lockedBlock = document.CreateBlockDefinition("LockedBlock", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(5, 0), lockedLayer).Id, lockedBlock);
        var lockedRef = document.AddBlockReference(lockedBlock, CadPointD.Origin, unlockedLayer);
        document.GetLayer(lockedLayer).SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new ExplodeEntitiesCommand([lockedRef.Id]).Execute(document));
        Assert.False(lockedRef.IsErased);

        var layer0Block = document.CreateBlockDefinition("Layer0Block", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(5, 0), LayerId.Default).Id, layer0Block);
        var layer0Ref = document.AddBlockReference(layer0Block, CadPointD.Origin, unlockedLayer);
        document.GetLayer(LayerId.Default).SetLocked(true);
        var okExplode = new ExplodeEntitiesCommand([layer0Ref.Id]);
        okExplode.Execute(document);
        Assert.Equal(unlockedLayer, document.GetEntity(Assert.Single(okExplode.CreatedEntityIds)).LayerId);
    }

    [Fact]
    public void PasteWithoutTargetLayerRejectsExistingLockedLayer()
    {
        var source = CadDocument.Create("Src");
        var walls = source.CreateLayer("Walls", CadColor.Blue, CadLineWeight.Default);
        var line = source.AddLine(new(0, 0), new(10, 0), walls);
        var snapshot = CadClipboardSnapshotFactory.Create(source, [line.Id])!;

        var target = CadDocument.Create("Dst");
        var targetWalls = target.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        target.GetLayer(targetWalls).SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => new PasteEntitiesCommand(snapshot, CadVectorD.Zero).Execute(target));
        Assert.Empty(target.Entities);
    }

    [Fact]
    public void CurveEditingHandlesCollinearOffsetExactCutTrimMajorArcFilletAndClearsFillOnOpen()
    {
        var document = CadDocument.Create("Curves");

        // 1) Collinear consecutive segments offset cleanly.
        var collinear = document.AddPolyline([new(0, 0), new(5, 0), new(10, 0), new(10, 10)], false);
        var offsetPlan = CadCurveEditing.Offset(collinear, 2.0, new CadPointD(5, 5));
        Assert.Single(offsetPlan.Creations);

        // 2) Trim with pick landing directly on a cutting intersection trims one span instead of erasing both.
        var targetLine = document.AddLine(new(0, 0), new(10, 0));
        var cutter = document.AddLine(new(5, -5), new(5, 5));
        var trimPlan = CadCurveEditing.Trim(targetLine, [cutter], new CadPointD(5, 0));
        var trimmedShape = Assert.Single(Assert.Single(trimPlan.Replacements).Shapes);
        Assert.Equal(5.0, trimmedShape.Segments[0].Start.DistanceTo(trimmedShape.Segments[0].End), 6);

        // 3) Closed curve trim with pick on exact cut keeps the opposite arc instead of throwing.
        var circle = document.AddCircle(new(0, 0), 10);
        var cutLine = document.AddLine(new(-20, 0), new(20, 0));
        var circleTrim = CadCurveEditing.Trim(circle, [cutLine], new CadPointD(10, 0));
        var keptArc = Assert.Single(Assert.Single(circleTrim.Replacements).Shapes).Segments[0];
        Assert.Equal(Math.PI, Math.Abs(keptArc.Sweep), 6);

        // 4) EditCurvesCommand opening a filled closed polyline clears FillStyleId and restores on Undo.
        var solidFill = document.CreateSolidFillStyle("Solid", CadColor.Red);
        var box = document.AddPolyline([new(0, 0), new(10, 0), new(10, 10), new(0, 10)], true, fillStyleId: solidFill);
        var openShape = new CadCurveShape([
            CadPlanarPrimitive.Line(new(0, 0), new(10, 0)),
            CadPlanarPrimitive.Line(new(10, 0), new(10, 10))
        ], Closed: false);
        var edit = new EditCurvesCommand("Open Box", CadCurveEditPlan.Replace(box.Id, openShape));
        var editChanges = edit.Execute(document);
        Assert.False(box.Closed);
        Assert.Null(box.FillStyleId);
        Assert.True(editChanges.EntityChanges.Single(c => c.EntityId == box.Id).Kind.HasFlag(CadEntityChangeKind.Fill));

        edit.Undo(document);
        Assert.True(box.Closed);
        Assert.Equal(solidFill, box.FillStyleId);

        // 5) Fillet between a line and an arc keeps G1 tangent continuity even when sweep > 180 degrees.
        var lineA = document.AddLine(new(0, 0), new(10, 0));
        var filletCenter = new CadPointD(8, 2);
        var filletRadius = 2.0;
        var angleB = 3 * Math.PI / 4;
        var arcRadius = 5.0;
        var arcCenter = new CadPointD(
            filletCenter.X + (filletRadius + arcRadius) * Math.Cos(angleB),
            filletCenter.Y + (filletRadius + arcRadius) * Math.Sin(angleB));
        var arcB = document.AddArc(arcCenter, arcRadius, -Math.PI * 0.5, Math.PI);
        // The arc is picked before the tangent point, so its kept part runs on from where the fillet meets it.
        var pickOnArc = new CadPointD(arcCenter.X + arcRadius * Math.Cos(-Math.PI * 4 / 9), arcCenter.Y + arcRadius * Math.Sin(-Math.PI * 4 / 9));
        var filletPlan = CadCurveEditing.Corner(lineA, arcB, new CadPointD(2, 0), pickOnArc, filletRadius, filletRadius, fillet: true, trim: true);
        var filletArc = Assert.Single(filletPlan.Creations).Shape.Segments[0];
        Assert.True(filletArc.Sweep > Math.PI, $"Expected major CCW fillet arc (> pi), got sweep={filletArc.Sweep:F4}");
    }

    [Fact]
    public void StyleMatchColorSourceDeletePurgeAndDimensionUndoFixesHold()
    {
        var document = CadDocument.Create("Commands");

        // MatchProperties clears TextStyleId when source CadText has null, and emits Geometry change.
        var textStyle = document.CreateTextStyle("Notes", "Arial", 3.0);
        var defaultText = document.AddText("Src", new(0, 0), 2.5);
        var styledText = document.AddText("Dst", new(10, 0), 2.5, textStyleId: textStyle);
        var match = new MatchPropertiesCommand(defaultText.Id, [styledText.Id]);
        var matchChanges = match.Execute(document);
        Assert.Null(styledText.TextStyleId);
        Assert.True(matchChanges.EntityChanges.Single(c => c.EntityId == styledText.Id).Kind.HasFlag(CadEntityChangeKind.Geometry));
        var matchUndo = match.Undo(document);
        Assert.Equal(textStyle, styledText.TextStyleId);
        Assert.True(matchUndo.EntityChanges.Single(c => c.EntityId == styledText.Id).Kind.HasFlag(CadEntityChangeKind.Geometry));

        // SetEntityColorSource preserves layer default style LineWeight & LineTypeId and deduplicates styles.
        var dashType = document.CreateLineType("DashA", [4, -2]);
        var layerStyle = document.CreateGraphicStyle("LayerDefault", CadColor.Green, new CadLineWeight(0.5), dashType);
        var styledLayer = document.CreateLayer("Pipe", CadColor.White, CadLineWeight.Default, layerStyle);
        var l1 = document.AddLine(new(0, 0), new(5, 0), styledLayer);
        var l2 = document.AddLine(new(0, 2), new(5, 2), styledLayer);
        var colorSource = new SetEntityColorSourceCommand([l1.Id, l2.Id], CadColorSource.Explicit);
        colorSource.Execute(document);
        Assert.Equal(l1.GraphicStyleId, l2.GraphicStyleId);
        var explicitStyle = document.GetStyle<CadGraphicStyle>(l1.GraphicStyleId!.Value);
        Assert.Equal(new CadLineWeight(0.5), explicitStyle.LineWeight);
        Assert.Equal(dashType, explicitStyle.LineTypeId);

        // DeleteEntitiesCommand.Undo emits Created | Visibility.
        var del = new DeleteEntitiesCommand([l1.Id]);
        del.Execute(document);
        var delUndo = del.Undo(document);
        Assert.Equal(CadEntityChangeKind.Created | CadEntityChangeKind.Visibility, Assert.Single(delUndo.EntityChanges).Kind);

        // SetGraphicStyleProperties rejects unknown LineTypeId.
        Assert.Throws<KeyNotFoundException>(() =>
            new SetGraphicStylePropertiesCommand(layerStyle, lineTypeId: new LineTypeId(99999)).Execute(document));

        // PurgeDocumentCommand partial redo reports accurate counts and empty change set when everything becomes protected.
        var unusedFill = document.CreateSolidFillStyle("TempFill", CadColor.Blue);
        var protect = false;
        var purge = new PurgeDocumentCommand(() => protect ? new PurgeProtection(StyleIds: [unusedFill]) : PurgeProtection.None);
        purge.Execute(document);
        Assert.True(purge.PurgedStyleCount >= 1);
        purge.Undo(document);
        protect = true;
        var partialRedo = purge.Execute(document);
        Assert.Equal(0, purge.PurgedStyleCount);
        Assert.False(partialRedo.DocumentChanged);

        // SetDimensionCommand.Undo restores previous LineWeight and UseLayerLineWeight.
        var dimDef = new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [new CadDimensionAnchor(new(0, 0)), new CadDimensionAnchor(new(10, 0))],
            new CadPointD(5, 3),
            new CadDimensionStyle(LineWeight: 0.18));
        var dim = document.AddDimension(dimDef);
        dim.SetLineWeightState(new CadLineWeight(0.7), useLayerLineWeight: true);
        var setDim = new SetDimensionCommand(dim.Id, dimDef with { Placement = new CadPointD(5, 6) });
        setDim.Execute(document);
        setDim.Undo(document);
        Assert.Equal(new CadLineWeight(0.7), dim.LineWeight);
        Assert.True(dim.UseLayerLineWeight);
    }

    private static double EvaluateLinearGradient(CadDocument document, CadEntity entity, CadPointD point)
    {
        var style = document.GetStyle<CadGradientFillStyle>(entity.GetFillStyleId()!.Value);
        var u = CadGradientFillLayout.GetGradientToOwner(entity, style).Invert().TransformPoint(point);
        var (start, end) = CadGradientFillLayout.GetLinearAxis(style);
        var axis = end - start;
        return ((u.X - start.X) * axis.X + (u.Y - start.Y) * axis.Y) / (axis.X * axis.X + axis.Y * axis.Y);
    }

    private static (CadPointD Anchor, CadVectorD Direction) WorldHatchFrame(CadDocument document, CadRectangle rectangle)
    {
        var hatch = document.GetStyle<CadHatchFillStyle>(rectangle.FillStyleId!.Value);
        var bounds = rectangle.FrameBounds;
        var rotation = CadMatrixD.CreateRotation(rectangle.RotationRadians, bounds.Center);
        var anchor = rotation.TransformPoint(new CadPointD(bounds.MinX + hatch.HatchOrigin.X, bounds.MaxY + hatch.HatchOrigin.Y));
        var angle = hatch.HatchAngle + rectangle.RotationRadians;
        return (anchor, new CadVectorD(Math.Cos(angle), Math.Sin(angle)));
    }
}
