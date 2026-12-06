using Direct2dCad.CommandLine;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

public sealed class ExplodePurgeAndParityTests
{
    private static CadDocumentViewModel Prepare(CadToolboxTestContext context)
    {
        var vm = context.Document;
        vm.SetViewportSize(800, 600);
        vm.CadEditor.Viewport.SetView(10, new(200, 400));
        vm.SetSnapping(vm.CadEditor.Document.ViewSettings.Snap with
        {
            GridEnabled = false,
            ObjectsEnabled = false,
            OrthoEnabled = false,
            PolarEnabled = false
        });
        return vm;
    }

    private static void Click(CadDocumentViewModel vm, CadPointD world)
    {
        var screen = vm.CadEditor.Viewport.WorldToScreen(world);
        vm.PointerMove(screen);
        vm.PointerDown(screen, CadCanvasPointerButton.Left, false);
        vm.PointerUp(screen, CadCanvasPointerButton.Left);
    }

    [Fact]
    public void ExplodeBlockReferenceTransformsChildrenResolvesByBlockAndRoundTripsUndoRedo()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;
        var layerId = doc.CreateLayer("ExplodedLayer", CadColor.Green, new CadLineWeight(1));
        var blockId = doc.CreateBlockDefinition("Bracket", new CadPointD(1, 0));
        var innerLine = doc.AddLine(new(1, 0), new(6, 0), LayerId.Default);
        doc.MoveEntityToBlock(innerLine.Id, blockId);
        vm.CadEditor.SetEntityColorSource(innerLine.Id, CadColorSource.ByBlock);

        var refId = vm.CadEditor.InsertBlockReference(blockId, new(10, 20), layerId, Math.PI * 0.5, 2.0, 2.0, "BracketRef");
        vm.CadEditor.SetEntityColor(refId, CadColor.Red);

        var cmd = vm.CadEditor.ExplodeEntities([refId]);
        Assert.Single(cmd.ExplodedEntityIds);
        var createdId = Assert.Single(cmd.CreatedEntityIds);
        Assert.True(doc.GetEntity(refId).IsErased);

        var exploded = Assert.IsType<CadLine>(doc.GetEntity(createdId));
        Assert.False(exploded.IsErased);
        Assert.Equal(layerId, exploded.LayerId);
        Assert.Equal(CadColorSource.Explicit, exploded.ColorSource);
        Assert.True(exploded.Start.NearEquals(new(10, 20), 1e-6));
        Assert.True(exploded.End.NearEquals(new(10, 30), 1e-6));

        vm.Undo();
        Assert.False(doc.GetEntity(refId).IsErased);
        Assert.True(doc.GetEntity(createdId).IsErased);

        vm.Redo();
        Assert.True(doc.GetEntity(refId).IsErased);
        Assert.False(doc.GetEntity(createdId).IsErased);
    }

    [Fact]
    public void ExplodePolylineAndRoundedRectangleCreatesPrimitivesAndUndoRestoresOriginal()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;
        var polyId = vm.CadEditor.AddPolyline([new(0, 0), new(10, 0), new(10, 10)], closed: true);
        var rectId = vm.CadEditor.AddRectangle(CadRectD.FromXYWH(20, 0, 20, 10), cornerRadiusX: 2, cornerRadiusY: 2);

        vm.SelectEntities([polyId, rectId]);
        var (explodedCount, createdCount) = vm.ExplodeSelection();
        Assert.Equal(2, explodedCount);
        Assert.Equal(3 + 8, createdCount); // 3 polyline segments + 4 sides + 4 rounded corner arcs
        Assert.True(doc.GetEntity(polyId).IsErased);
        Assert.True(doc.GetEntity(rectId).IsErased);

        vm.Undo();
        Assert.False(doc.GetEntity(polyId).IsErased);
        Assert.False(doc.GetEntity(rectId).IsErased);
    }

    [Fact]
    public void PurgeUnusedRemovesUnusedNestedBlocksLayersStylesPatternsAndLineTypesWithFullUndo()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;

        var usedLayer = doc.CreateLayer("UsedLayer", CadColor.Blue, new CadLineWeight(1));
        var unusedLayer = doc.CreateLayer("UnusedLayer", CadColor.Green, new CadLineWeight(1));
        doc.AddLine(new(0, 0), new(10, 0), usedLayer);

        var childBlock = doc.CreateBlockDefinition("UnusedChild", CadPointD.Origin);
        var childLine = doc.AddLine(new(0, 0), new(2, 0));
        doc.MoveEntityToBlock(childLine.Id, childBlock);

        var parentBlock = doc.CreateBlockDefinition("UnusedParent", CadPointD.Origin);
        doc.AddBlockReference(childBlock, CadPointD.Origin, LayerId.Default, ownerBlockId: parentBlock);

        var unusedLineType = doc.CreateLineType("UnusedDash", [4, -2]);
        var unusedStyle = doc.CreateGraphicStyle("UnusedGraphic", CadColor.Red, new CadLineWeight(2), unusedLineType);
        var unusedPattern = doc.CreateHatchPattern("UnusedPattern", CadHatchPatternLines.Horizontal(5));
        var unusedHatchStyle = doc.CreateHatchFillStyle("UnusedHatch", unusedPattern, CadColor.White);

        var purge = vm.PurgeUnused();
        Assert.NotNull(purge);
        Assert.Equal(2, purge!.PurgedBlockCount);
        Assert.Equal(1, purge.PurgedLayerCount);
        Assert.Equal(2, purge.PurgedStyleCount); // the built-in default graphic style stays
        Assert.Equal(1, purge.PurgedHatchPatternCount);
        Assert.Equal(1, purge.PurgedLineTypeCount);

        Assert.True(doc.Layers.ContainsKey(usedLayer));
        Assert.False(doc.Layers.ContainsKey(unusedLayer));
        Assert.False(doc.Blocks.ContainsKey(parentBlock));
        Assert.False(doc.Blocks.ContainsKey(childBlock));
        Assert.False(doc.Styles.ContainsKey(unusedStyle));
        Assert.False(doc.Styles.ContainsKey(unusedHatchStyle));
        Assert.False(doc.HatchPatterns.ContainsKey(unusedPattern));
        Assert.False(doc.LineTypes.ContainsKey(unusedLineType));

        vm.Undo();
        Assert.True(doc.Layers.ContainsKey(unusedLayer));
        Assert.True(doc.Blocks.ContainsKey(parentBlock));
        Assert.True(doc.Blocks.ContainsKey(childBlock));
        Assert.True(doc.Styles.ContainsKey(unusedStyle));
        Assert.True(doc.HatchPatterns.ContainsKey(unusedPattern));
        Assert.True(doc.LineTypes.ContainsKey(unusedLineType));
    }

    [Fact]
    public void APurgeThatFindsNothingAddsNoUndoStepAndKeepsRedo()
    {
        // It used to run anyway: an empty "Purge Unused" undo step that marked a saved drawing modified and dropped
        // the redo history.
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var commands = vm.CadEditor.DocumentCommands;
        Assert.NotNull(vm.PurgeUnused()); // clears whatever a new document starts with
        vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        vm.CadEditor.AddLine(new(0, 5), new(10, 5));
        vm.Undo();
        Assert.True(commands.CanRedo);
        var history = commands.CreateUndoHistorySnapshot();

        var purge = vm.PurgeUnused();

        Assert.NotNull(purge);
        Assert.Equal(0, purge!.TotalPurgedCount);
        Assert.True(commands.UndoHistoryEquals(history));
        Assert.True(commands.CanRedo);
    }

    [Fact]
    public void PurgeKeepsTheFillAndTextStylesTheNextDrawingWillUse()
    {
        // Nothing uses these styles until the next circle or text is drawn. Purging them made the next circle come
        // out without its fill and the next text without its style, with no message.
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;
        var circleFill = doc.CreateSolidFillStyle("Next circle", CadColor.Red);
        var textStyle = doc.CreateTextStyle("Next text", "Arial", 2.5);
        var unusedFill = doc.CreateSolidFillStyle("Unused", CadColor.Blue);
        vm.DrawingDefaults.CircleFill = new FillStyleChoice(
            new FillStyleOption(circleFill, "Next circle", FillStyleOptionKind.Solid), CadColor.Red);
        vm.DrawingDefaults.TextStyleId = textStyle;

        var purge = vm.PurgeUnused();

        Assert.NotNull(purge);
        Assert.True(doc.Styles.ContainsKey(circleFill));
        Assert.True(doc.Styles.ContainsKey(textStyle));
        Assert.False(doc.Styles.ContainsKey(unusedFill));
    }

    [Fact]
    public void InteractiveMatchPropertiesCopiesLayerStrokeAndFillAndSupportsUndo()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;
        var layer = doc.CreateLayer("TargetLayer", CadColor.Red, new CadLineWeight(2));
        var fill = doc.CreateSolidFillStyle("SolidRed", CadColor.Red);
        var sourceId = vm.CadEditor.AddCircle(new(0, 0), 5, layer, fillStyleId: fill);
        vm.CadEditor.SetEntityColor(sourceId, CadColor.Blue);
        vm.CadEditor.SetEntityStrokeStyle(sourceId, CadStrokeStyle.Default with { DashStyle = CadStrokeDashStyle.Dash });

        var targetId = vm.CadEditor.AddCircle(new(25, 0), 5, LayerId.Default);
        var target = (CadCircle)doc.GetEntity(targetId);
        vm.SelectEntities([sourceId]);
        vm.SetToolMode(CadCanvasToolMode.MatchProperties);
        Assert.True(vm.IsMatchPropertiesTool);

        Click(vm, new(30, 0)); // click edge of target circle at (25+5, 0)
        Assert.Equal(layer, target.LayerId);
        Assert.Equal(CadColorSource.Explicit, target.ColorSource);
        Assert.Equal(CadStrokeDashStyle.Dash, target.StrokeStyle.DashStyle);
        Assert.Equal(fill, target.FillStyleId);

        vm.Undo();
        Assert.Equal(LayerId.Default, target.LayerId);
        Assert.Null(target.FillStyleId);
    }

    [Fact]
    public void KeepInsertingBlockAllowsMultiplePlacementsUntilEscape()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;
        var blockId = doc.CreateBlockDefinition("Bolt", CadPointD.Origin);
        var circle = doc.AddCircle(CadPointD.Origin, 2);
        doc.MoveEntityToBlock(circle.Id, blockId);

        vm.KeepInsertingBlock = true;
        vm.BeginBlockInsertion(blockId);
        Click(vm, new(10, 10));
        Assert.Equal(CadCanvasToolMode.InsertBlock, vm.CadCanvasToolMode);
        Click(vm, new(30, 10));
        Assert.Equal(CadCanvasToolMode.InsertBlock, vm.CadCanvasToolMode);
        vm.Escape();
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);

        Assert.Equal(2, doc.Entities.Values.OfType<CadBlockReference>().Count(e => !e.IsErased));
    }

    [Fact]
    public void PropertyInspectorExposesEntityLockAndHatchScaleAngle()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;
        var pattern = doc.CreateHatchPattern("Diag", CadHatchPatternLines.Diagonal45(10));
        var hatchStyle = doc.CreateHatchFillStyle("DiagStyle", pattern, CadColor.White, hatchScale: 1.0, hatchAngle: 0.0);
        var circle = doc.AddCircle(new(0, 0), 10, LayerId.Default, fillStyleId: hatchStyle);

        vm.SelectEntities([circle.Id]);
        context.Properties.Attach(vm);
        var panel = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
        Assert.True(panel.SupportsEntityLock);
        Assert.False(panel.IsLocked);
        Assert.True(panel.HasHatchFill);
        Assert.Equal(1.0, panel.HatchScale, 6);
        Assert.Equal(0.0, panel.HatchAngleDegrees, 6);

        panel.HatchScale = 2.5;
        panel.HatchAngleDegrees = 45.0;
        var updatedHatch = Assert.IsType<CadHatchFillStyle>(doc.Styles[circle.FillStyleId!.Value]);
        Assert.Equal(2.5, updatedHatch.HatchScale, 6);
        Assert.Equal(Math.PI * 0.25, updatedHatch.HatchAngle, 6);

        panel.IsLocked = true;
        Assert.True(circle.IsLocked);
        Assert.True(vm.HasLockedSelectedEntities);
        Assert.True(vm.UnlockSelectedEntitiesCommand.CanExecute(null));
        vm.UnlockSelectedEntitiesCommand.Execute(null);
        Assert.False(circle.IsLocked);
        Assert.False(vm.HasLockedSelectedEntities);
    }

    [Fact]
    public void EntitySearchMatchesTextAndBlockNamesAndSelectAllResultsSelectsMatches()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;
        var t1 = doc.AddText("Room 101", new(0, 0), 5);
        var t2 = doc.AddText("Room 102", new(20, 0), 5);
        var line = doc.AddLine(new(0, 20), new(10, 20));
        var blockId = doc.CreateBlockDefinition("ValveAssembly", CadPointD.Origin);
        var bLine = doc.AddLine(new(0, 0), new(2, 0));
        doc.MoveEntityToBlock(bLine.Id, blockId);
        var blockRef = doc.AddBlockReference(blockId, new(40, 0), LayerId.Default, name: "InstanceA");

        context.Search.IsOpen = true;
        context.Search.Attach(vm);

        context.Search.SearchText = "Room";
        Assert.Equal(2, context.Search.Results.Count);
        Assert.True(context.Search.SelectAllResultsCommand.CanExecute(null));
        context.Search.SelectAllResultsCommand.Execute(null);
        Assert.Equal(2, vm.CadEditor.Selection.EntityIds.Count);
        Assert.Contains(t1.Id, vm.CadEditor.Selection.EntityIds);
        Assert.Contains(t2.Id, vm.CadEditor.Selection.EntityIds);
        Assert.DoesNotContain(line.Id, vm.CadEditor.Selection.EntityIds);

        context.Search.SearchText = "ValveAssembly";
        var found = Assert.Single(context.Search.Results);
        Assert.Equal(blockRef.Id, found.EntityId);
    }

    [Fact]
    public void CliSupportsInsertExplodePurgeMatchPropAndZoomOptions()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var doc = vm.CadEditor.Document;
        var cli = new CadCommandLineService();

        var blockId = doc.CreateBlockDefinition("Pin", CadPointD.Origin);
        var bCircle = doc.AddCircle(CadPointD.Origin, 1);
        doc.MoveEntityToBlock(bCircle.Id, blockId);

        Assert.True(cli.Execute("INSERT Pin", vm).Success);
        Assert.Equal(CadCanvasToolMode.InsertBlock, vm.CadCanvasToolMode);
        vm.Escape();

        var polyId = vm.CadEditor.AddPolyline([new(0, 0), new(10, 0), new(10, 5)], closed: false);
        vm.SelectEntities([polyId]);
        Assert.True(cli.Execute("ZOOM O", vm).Success);
        Assert.True(cli.Execute("EXPLODE", vm).Success);
        Assert.True(doc.GetEntity(polyId).IsErased);

        Assert.True(cli.Execute("PURGE", vm).Success);
        Assert.False(doc.Blocks.ContainsKey(blockId));

        Assert.True(cli.Execute("MA", vm).Success);
        Assert.Equal(CadCanvasToolMode.MatchProperties, vm.CadCanvasToolMode);
    }
}
