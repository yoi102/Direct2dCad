using Direct2dCad.CommandLine;
using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.ViewModels.Tests;

public sealed class NavigationReviewTests
{
    private static CadDocumentViewModel Prepare(CadToolboxTestContext context)
    {
        var vm = context.Document; vm.SetViewportSize(800, 600); vm.CadEditor.Viewport.SetView(10, new(200, 400));
        vm.SetSnapping(vm.CadEditor.Document.ViewSettings.Snap with
        {
            GridEnabled = false, ObjectsEnabled = false, OrthoEnabled = false, PolarEnabled = false
        });
        return vm;
    }

    [Fact]
    public void PressDragReleaseOnAGripCommitsOnRelease()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        var id = vm.CadEditor.AddLine(new(0, 0), new(20, 0));
        vm.SelectEntities([id]);
        var grip = new CadHandleSceneBuilder().BuildSelectionHandles(vm.CadEditor.Document, [id])
            .OfType<CadGripHandle>().Where(h => h.Type == CadHandleType.Vertex)
            .OrderBy(h => h.Position.DistanceTo(new(0, 0))).First();
        var start = vm.CadEditor.Viewport.WorldToScreen(grip.Position);
        var end = vm.CadEditor.Viewport.WorldToScreen(new CadPointD(5, 5));
        vm.PointerMove(start);
        vm.PointerDown(start, CadCanvasPointerButton.Left, false);
        Assert.True(vm.IsGripEditing);
        vm.PointerMove(end);
        vm.PointerUp(end, CadCanvasPointerButton.Left);
        Assert.False(vm.IsGripEditing);
        Assert.True(((CadLine)vm.CadEditor.Document.GetEntity(id)).Start.NearEquals(new(5, 5)));
    }

    [Fact]
    public void ClickingAGripKeepsTheClickMoveClickWorkflow()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        var id = vm.CadEditor.AddLine(new(0, 0), new(20, 0));
        vm.SelectEntities([id]);
        var screen = vm.CadEditor.Viewport.WorldToScreen(new CadPointD(0, 0));
        vm.PointerMove(screen);
        vm.PointerDown(screen, CadCanvasPointerButton.Left, false);
        vm.PointerUp(screen, CadCanvasPointerButton.Left);
        Assert.True(vm.IsGripEditing);
    }

    [Fact]
    public void EnterOnAnIdleCanvasRepeatsTheLastTool()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        vm.SetToolMode(CadCanvasToolMode.Line);
        vm.Escape();
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        Assert.True(vm.HandleShortcut(CadShortcutAction.Confirm, isRepeat: false).Handled);
        Assert.Equal(CadCanvasToolMode.Line, vm.CadCanvasToolMode);

        vm.Escape();
        Assert.True(vm.HandleShortcut(CadShortcutAction.Confirm, isRepeat: true).Handled);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
    }

    [Fact]
    public void KeyboardZoomStepsAboutTheViewCenter()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        var center = new CadPointD(400, 300);
        var worldCenter = vm.CadEditor.Viewport.ScreenToWorld(center);
        double Scale() => vm.CadEditor.Viewport.WorldToScreen(new CadPointD(worldCenter.X + 1, worldCenter.Y)).DistanceTo(center);
        var before = Scale();
        Assert.True(vm.HandleShortcut(CadShortcutAction.ZoomIn, isRepeat: false).Handled);
        Assert.True(Scale() > before);
        Assert.True(vm.CadEditor.Viewport.WorldToScreen(worldCenter).NearEquals(center, 1e-6));
        Assert.True(vm.HandleShortcut(CadShortcutAction.ZoomOut, isRepeat: false).Handled);
        Assert.Equal(before, Scale(), 6);
    }

    [Fact]
    public void ZoomSelectionFramesTheSelectedEntitiesAndSelectionCountIsShown()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        Assert.Equal(string.Empty, vm.SelectionCountDisplay);
        var id = vm.CadEditor.AddLine(new(1000, 1000), new(1010, 1000));
        vm.SelectEntities([id]);
        Assert.Contains("1", vm.SelectionCountDisplay);
        Assert.True(vm.HandleShortcut(CadShortcutAction.ZoomSelection, isRepeat: false).Handled);
        var screen = vm.CadEditor.Viewport.WorldToScreen(new CadPointD(1005, 1000));
        Assert.True(screen.NearEquals(new CadPointD(400, 300), 1e-6));
    }

    [Fact]
    public void KeyboardZoomAndFitWhileAdjustingANewLayoutViewportAreUndoneByEscape()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        vm.CadEditor.AddLine(new(0, 0), new(100, 50));
        vm.ActivateLayout(LayoutId.Default);
        var layout = vm.CadEditor.Document.GetLayout(LayoutId.Default);
        var viewportCount = layout.Viewports.Count;
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();
        var commandLine = (ICadCommandLineContext)vm;
        var paper = layout.PaperBounds;

        vm.BeginLayoutViewportCreation();
        Assert.True(commandLine.SubmitDrawingPoint(new(paper.MinX + 10, paper.MinY + 10)));
        Assert.True(commandLine.SubmitDrawingPoint(new(paper.MinX + 60, paper.MinY + 50)));
        Assert.True(vm.IsLayoutViewportActive);
        Assert.Equal(viewportCount + 1, layout.Viewports.Count);
        Assert.True(vm.HandleShortcut(CadShortcutAction.ZoomIn, isRepeat: false).Handled);
        Assert.True(vm.HandleShortcut(CadShortcutAction.FitToWindow, isRepeat: false).Handled);
        Assert.True(vm.HandleShortcut(CadShortcutAction.ZoomOut, isRepeat: false).Handled);

        vm.Escape();

        Assert.Equal(viewportCount, layout.Viewports.Count);
        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
    }

    [Fact]
    public void ZoomPreviousRestoresTheLastViewNotTheLastSelection()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        var id = vm.CadEditor.AddLine(new(1000, 1000), new(1010, 1000));
        var cli = new CadCommandLineService();
        var initial = View(vm);

        var none = cli.Execute("ZOOM P", vm);
        Assert.False(none.Success);
        Assert.Equal(CadUiText.Get("L10nTerminalNoPreviousView"), none.Message);
        Assert.True(cli.Execute("ZOOM E", vm).Success);
        Assert.NotEqual(initial, View(vm));
        // A click selection lands in the editor history; the view history ignores it.
        var screen = vm.CadEditor.Viewport.WorldToScreen(new CadPointD(1005, 1000));
        vm.PointerMove(screen);
        vm.PointerDown(screen, CadCanvasPointerButton.Left, false);
        vm.PointerUp(screen, CadCanvasPointerButton.Left);
        Assert.Equal(id, Assert.Single(vm.CadEditor.Selection.EntityIds));

        var restored = cli.Execute("ZOOM P", vm);

        Assert.True(restored.Success);
        Assert.Equal(CadUiText.Get("L10nTerminalViewRestored"), restored.Message);
        Assert.Equal(initial, View(vm));
        Assert.Equal(id, Assert.Single(vm.CadEditor.Selection.EntityIds));
        Assert.False(cli.Execute("ZOOM P", vm).Success);
    }

    [Fact]
    public void ZoomPreviousStepsBackThroughZoomObjectPanAndOneEntryPerWheelOrKeyRun()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        var id = vm.CadEditor.AddLine(new(1000, 1000), new(1010, 1000));
        var cli = new CadCommandLineService();
        var initial = View(vm);
        vm.SelectEntities([id]);
        Assert.True(cli.Execute("ZOOM O", vm).Success);
        var framed = View(vm);
        Assert.NotEqual(initial, framed);

        for (var i = 0; i < 3; i++)
            vm.MouseWheel(new CadPointD(300, 200), 120);
        Assert.True(vm.HandleShortcut(CadShortcutAction.ZoomIn, isRepeat: false).Handled);
        var zoomed = View(vm);
        vm.PointerDown(new CadPointD(400, 300), CadCanvasPointerButton.Middle, false);
        vm.PointerMove(new CadPointD(450, 320));
        vm.PointerUp(new CadPointD(450, 320), CadCanvasPointerButton.Middle);
        Assert.NotEqual(zoomed, View(vm));

        Assert.True(cli.Execute("ZOOM P", vm).Success);
        Assert.Equal(zoomed, View(vm));
        Assert.True(cli.Execute("ZOOM P", vm).Success);
        Assert.Equal(framed, View(vm));
        Assert.True(cli.Execute("ZOOM P", vm).Success);
        Assert.Equal(initial, View(vm));
        Assert.False(cli.Execute("ZOOM P", vm).Success);
    }

    [Fact]
    public void ZoomPreviousKeepsSpacesApartAndRestoresALayoutViewportView()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        vm.CadEditor.AddLine(new(0, 0), new(100, 50));
        var cli = new CadCommandLineService();
        var model = View(vm);
        vm.MouseWheel(new CadPointD(300, 200), 120);

        // Opening a layout fits its paper; that fit starts from the model view and must not become its previous view.
        vm.ActivateLayout(LayoutId.Default);
        Assert.False(cli.Execute("ZOOM P", vm).Success);
        var viewport = vm.CadEditor.Document.GetLayout(LayoutId.Default).Viewports[0];
        vm.ActivateLayoutViewport(viewport.Id);
        var before = (viewport.Scale, viewport.ModelCenter);
        vm.MouseWheel(new CadPointD(300, 200), 240);
        Assert.NotEqual(before, (viewport.Scale, viewport.ModelCenter));
        Assert.True(cli.Execute("ZOOM P", vm).Success);
        Assert.Equal(before, (viewport.Scale, viewport.ModelCenter));

        vm.ActivateModelSpace();
        Assert.True(cli.Execute("ZOOM P", vm).Success);
        Assert.Equal(model, View(vm));
    }

    [Fact]
    public void ALoadedDrawingStartsWithoutPreviousViews()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        var cli = new CadCommandLineService();
        vm.MouseWheel(new CadPointD(300, 200), 120);

        var document = Direct2dCad.Db.Cad.CadDocument.Create("Plan");
        document.AddLine(new(0, 0), new(100, 50));
        tab.Load(document, Path.Combine(Path.GetTempPath(), "plan.d2cad"));

        // Neither the previous drawing's views nor the placeholder view the load fitted from come back.
        Assert.False(cli.Execute("ZOOM P", vm).Success);
        var fitted = View(vm);
        vm.MouseWheel(new CadPointD(300, 200), 120);
        Assert.True(cli.Execute("ZOOM P", vm).Success);
        Assert.Equal(fitted, View(vm));
    }

    private static (double Zoom, CadPointD Offset) View(CadDocumentViewModel vm) =>
        (vm.CadEditor.Viewport.Zoom, vm.CadEditor.Viewport.Offset);

    [Fact]
    public void DoubleClickingASelectedBlockReferenceOpensTheBlockEditor()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        var blockId = vm.CadEditor.Document.CreateBlockDefinition("Marker", CadPointD.Origin);
        var circle = vm.CadEditor.Document.AddCircle(CadPointD.Origin, 2, Direct2dCad.Db.LayerId.Default);
        vm.CadEditor.Document.MoveEntityToBlock(circle.Id, blockId);
        vm.BeginBlockInsertion(blockId);
        vm.DynamicInputFields[0].Text = "25";
        vm.DynamicInputFields[1].Text = "40";
        Assert.True(vm.SubmitDynamicInput());
        vm.SetToolMode(CadCanvasToolMode.Select);
        var reference = Assert.Single(vm.CadEditor.Document.Entities.Values.OfType<CadBlockReference>());
        vm.SelectEntities([reference.Id]);

        var result = vm.HandleDoubleClick(vm.CadEditor.Viewport.WorldToScreen(new CadPointD(25, 41)));
        Assert.True(result.Handled);
        Assert.True(vm.IsEditingBlock);
        Assert.Equal(blockId, vm.CadEditor.ActiveOwnerBlockId);
    }
}
