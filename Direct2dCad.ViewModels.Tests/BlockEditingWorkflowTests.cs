using Direct2dCad.CommandLine;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels.Tests;

public sealed class BlockEditingWorkflowTests
{
    [Fact]
    public void InsertionPlacesAReferenceWithTheChosenTransformAndReturnsToSelect()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var reference = (CadBlockReference)CadEntityTestCases.Add(vm.CadEditor.Document, TestEntityKind.Block);
        var blockId = reference.DefinitionBlockId;

        Assert.True(vm.BeginBlockInsertion(blockId).Handled);
        Assert.Equal(CadCanvasToolMode.InsertBlock, vm.CadCanvasToolMode);
        Assert.Equal(blockId, vm.BlockInsertionDefinitionId);
        Assert.True(vm.UpdateBlockInsertionTransform(90, 2, 3));

        Click(vm, new CadPointD(100, 50));

        var placed = Assert.IsType<CadBlockReference>(vm.CadEditor.Document.GetEntity(Assert.Single(vm.CadEditor.Selection.EntityIds)));
        Assert.NotEqual(reference.Id, placed.Id);
        Assert.Equal(blockId, placed.DefinitionBlockId);
        Assert.Equal(Math.PI / 2, placed.RotationRadians, 9);
        Assert.Equal(2, placed.ScaleX);
        Assert.Equal(3, placed.ScaleY);
        Assert.True(placed.Position.NearEquals(new CadPointD(100, 50), 1e-6));
        Assert.Equal("Fixture", placed.Name);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        Assert.Null(vm.BlockInsertionDefinitionId);

        vm.Undo();
        Assert.True(placed.IsErased);
    }

    [Fact]
    public void InvalidInsertionRequestsAreRefused()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var reference = (CadBlockReference)CadEntityTestCases.Add(vm.CadEditor.Document, TestEntityKind.Block);

        Assert.Throws<InvalidOperationException>(() => vm.BeginBlockInsertion(BlockId.ModelSpace));
        Assert.Throws<ArgumentOutOfRangeException>(() => vm.BeginBlockInsertion(reference.DefinitionBlockId, scaleX: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => vm.BeginBlockInsertion(reference.DefinitionBlockId, scaleY: double.NaN));
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        // Not inserting, so a transform update has nothing to change.
        Assert.False(vm.UpdateBlockInsertionTransform(0, 1, 1));

        vm.BeginBlockInsertion(reference.DefinitionBlockId);
        Assert.Throws<ArgumentOutOfRangeException>(() => vm.UpdateBlockInsertionTransform(double.PositiveInfinity, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => vm.UpdateBlockInsertionTransform(0, 1e-12, 1));
        Assert.True(vm.UpdateBlockInsertionTransform(0, 1, 1));
    }

    [Fact]
    public void InsertionOntoALockedLayerWarnsAndPlacesNothing()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var reference = (CadBlockReference)CadEntityTestCases.Add(vm.CadEditor.Document, TestEntityKind.Block);
        vm.BeginBlockInsertion(reference.DefinitionBlockId);
        vm.CadEditor.Document.GetLayer(vm.DrawingLayerId).SetLocked(true);
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();

        Click(vm, new CadPointD(100, 50));

        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        Assert.Equal(CadMessageLevel.Warning, context.Platform.SnackbarMessages[^1].Level);
        Assert.Equal(CadCanvasToolMode.InsertBlock, vm.CadCanvasToolMode);
    }

    [Fact]
    public void InsertingTheBlockBeingEditedIntoItselfIsRefusedWithoutAnException()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var reference = (CadBlockReference)CadEntityTestCases.Add(vm.CadEditor.Document, TestEntityKind.Block);
        var blockId = reference.DefinitionBlockId;
        vm.EditBlockDefinition(blockId);
        vm.BeginBlockInsertion(blockId);
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();

        Click(vm, new CadPointD(10, 10));

        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        Assert.Single(vm.CadEditor.Document.GetBlock(blockId).EntityIds);
        Assert.Contains(context.Platform.SnackbarMessages, message => message.Level == CadMessageLevel.Error);
    }

    [Fact]
    public void InsertionWhoseDefinitionWasRemovedIsCancelledInsteadOfFailing()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var line = vm.CadEditor.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var created = vm.CadEditor.CreateBlock([line], "Part", CadPointD.Origin, vm.DrawingLayerId);
        var blockId = created.CreatedBlockId!.Value;
        vm.BeginBlockInsertion(blockId);

        // Undoing the creation removes the definition while the insertion is still waiting.
        vm.Undo();
        Assert.False(vm.CadEditor.Document.Blocks.ContainsKey(blockId));
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();
        Click(vm, new CadPointD(50, 50));

        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        Assert.Null(vm.BlockInsertionDefinitionId);
    }

    [Fact]
    public void EditingABlockDrawsIntoItAndExitingReturnsToModelSpace()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var document = vm.CadEditor.Document;
        var reference = (CadBlockReference)CadEntityTestCases.Add(document, TestEntityKind.Block);
        var blockId = reference.DefinitionBlockId;
        vm.SelectEntities([reference.Id]);

        vm.EditBlockDefinition(blockId);

        Assert.True(vm.IsEditingBlock);
        Assert.Equal(blockId, vm.EditingBlockId);
        Assert.Equal("Fixture", vm.EditingBlockName);
        Assert.Equal(blockId, vm.CadEditor.ActiveOwnerBlockId);
        Assert.Empty(vm.CadEditor.Selection.EntityIds);

        vm.SetToolMode(CadCanvasToolMode.Line);
        Submit(vm, new CadPointD(0, 0));
        Submit(vm, new CadPointD(5, 5));
        Assert.Equal(2, document.GetBlock(blockId).EntityIds.Count);

        vm.CadEditor.RenameBlock(blockId, "Renamed");
        Assert.Equal("Renamed", vm.EditingBlockName);

        vm.ExitBlockEditingCommand.Execute(null);
        Assert.False(vm.IsEditingBlock);
        Assert.Equal(BlockId.ModelSpace, vm.CadEditor.ActiveOwnerBlockId);
        // Exiting twice is harmless.
        vm.ExitBlockEditing();
        Assert.False(vm.IsEditingBlock);
    }

    [Fact]
    public void ReadOnlyAndSystemBlocksCannotBeEdited()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var document = vm.CadEditor.Document;
        var readOnly = document.CreateBlockDefinition("Locked", CadPointD.Origin, isReadOnly: true);

        Assert.Throws<InvalidOperationException>(() => vm.EditBlockDefinition(readOnly));
        Assert.Throws<InvalidOperationException>(() => vm.EditBlockDefinition(BlockId.ModelSpace));
        Assert.False(vm.IsEditingBlock);
        Assert.Equal(BlockId.ModelSpace, vm.CadEditor.ActiveOwnerBlockId);
    }

    [Fact]
    public void UndoingTheCreationOfTheEditedBlockLeavesBlockEditing()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var line = vm.CadEditor.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var created = vm.CadEditor.CreateBlock([line], "Part", CadPointD.Origin, vm.DrawingLayerId);
        var blockId = created.CreatedBlockId!.Value;
        vm.EditBlockDefinition(blockId);
        Assert.True(vm.IsEditingBlock);

        vm.Undo();

        Assert.False(vm.CadEditor.Document.Blocks.ContainsKey(blockId));
        Assert.False(vm.IsEditingBlock);
        Assert.Equal(BlockId.ModelSpace, vm.CadEditor.ActiveOwnerBlockId);
        // Drawing still works and lands in model space.
        vm.SetToolMode(CadCanvasToolMode.Line);
        Submit(vm, new CadPointD(0, 20));
        Submit(vm, new CadPointD(10, 20));
        Assert.Contains(vm.CadEditor.Document.Entities.Values, entity =>
            !entity.IsErased && entity.OwnerBlockId == BlockId.ModelSpace && entity.Bounds.MinY == 20);
    }

    private static CadDocumentViewModel Prepare(CadToolboxTestContext context)
    {
        var vm = context.Document;
        vm.SetViewportSize(800, 600);
        vm.IsObjectSnapEnabled = false;
        vm.IsGridSnapEnabled = false;
        return vm;
    }

    private static void Click(CadDocumentViewModel vm, CadPointD world)
    {
        var screen = vm.CadEditor.Viewport.WorldToScreen(world);
        vm.PointerMove(screen);
        vm.PointerDown(screen, CadCanvasPointerButton.Left, false);
        vm.PointerUp(screen, CadCanvasPointerButton.Left);
    }

    private static void Submit(CadDocumentViewModel vm, CadPointD point) =>
        Assert.True(((ICadCommandLineContext)vm).SubmitDrawingPoint(new(point.X, point.Y)));
}
