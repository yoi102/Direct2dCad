using Direct2dCad.CommandLine;
using Direct2dCad.Commands;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.ViewModels.Tests;

public sealed class TransformAndMeasureToolTests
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
    public void MirrorEntitiesCommandKeepSourcePreservesOriginalAndRoundTripsUndoRedo()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var lineId = vm.CadEditor.AddLine(new(10, 5), new(20, 15));

        var command = new MirrorEntitiesCommand([lineId], CadPointD.Origin, Math.PI * 0.5, keepSource: true);
        vm.CadEditor.DocumentCommands.Execute(command);

        var copyId = Assert.Single(command.CreatedEntityIds);
        var original = (CadLine)vm.CadEditor.Document.GetEntity(lineId);
        var copy = (CadLine)vm.CadEditor.Document.GetEntity(copyId);
        Assert.False(original.IsErased);
        Assert.False(copy.IsErased);
        Assert.True(original.Start.NearEquals(new(10, 5)));
        Assert.True(copy.Start.NearEquals(new(-10, 5), 1e-6));
        Assert.True(copy.End.NearEquals(new(-20, 15), 1e-6));

        vm.Undo();
        Assert.False(original.IsErased);
        Assert.True(copy.IsErased);

        vm.Redo();
        Assert.False(original.IsErased);
        Assert.False(copy.IsErased);
        Assert.True(copy.Start.NearEquals(new(-10, 5), 1e-6));
    }

    [Fact]
    public void InteractiveMoveUsesPreSelectionBaseAndDestinationAndSupportsUndo()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var lineId = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        vm.SelectEntities([lineId]);

        Assert.True(vm.HandleShortcut(CadShortcuts.FindById("tool.Move")!, isRepeat: false).Handled);
        Assert.Equal(CadCanvasToolMode.Move, vm.CadCanvasToolMode);
        Assert.True(vm.HasEditHudSurface);
        Assert.True(vm.HasDynamicInput);

        Click(vm, new(0, 0));
        Click(vm, new(15, 25));

        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        var moved = (CadLine)vm.CadEditor.Document.GetEntity(lineId);
        Assert.True(moved.Start.NearEquals(new(15, 25), 1e-6));
        Assert.True(moved.End.NearEquals(new(25, 25), 1e-6));

        vm.Undo();
        Assert.True(moved.Start.NearEquals(new(0, 0), 1e-6));
    }

    [Fact]
    public void InteractiveCopyPlacesMultipleCopiesUntilEnterFinishes()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var lineId = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        vm.SelectEntities([lineId]);
        vm.SetToolMode(CadCanvasToolMode.Copy);

        Click(vm, new(0, 0));
        Click(vm, new(20, 0));
        Assert.Equal(CadCanvasToolMode.Copy, vm.CadCanvasToolMode);
        Click(vm, new(0, 30));
        Assert.Equal(CadCanvasToolMode.Copy, vm.CadCanvasToolMode);
        Assert.True(vm.CompleteCurrentDrawing().Handled);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);

        var lines = vm.CadEditor.Document.Entities.Values.OfType<CadLine>().Where(e => !e.IsErased).ToArray();
        Assert.Equal(3, lines.Length);
        Assert.Contains(lines, l => l.Start.NearEquals(new(20, 0), 1e-6));
        Assert.Contains(lines, l => l.Start.NearEquals(new(0, 30), 1e-6));
    }

    [Fact]
    public void InteractiveRotateAndScaleAcceptExactDynamicInputAndCliScalars()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var lineId = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        var cli = new CadCommandLineService();

        vm.SelectEntities([lineId]);
        Assert.True(cli.Execute("ROTATE", vm).Success);
        Click(vm, new(0, 0));
        Assert.Equal(new[] { "Angle" }, vm.DynamicInputFields.Select(f => f.Key));
        vm.DynamicInputFields[0].Text = "90";
        Assert.True(vm.SubmitDynamicInput());

        var line = (CadLine)vm.CadEditor.Document.GetEntity(lineId);
        Assert.True(line.End.NearEquals(new(0, 10), 1e-6));

        vm.SelectEntities([lineId]);
        Assert.True(cli.Execute("SCALE", vm).Success);
        Click(vm, new(0, 0));
        Assert.True(cli.Execute("2.5", vm).Success);
        Assert.True(line.End.NearEquals(new(0, 25), 1e-6));
    }

    [Fact]
    public void InteractiveMirrorRespectsKeepSourceToggleAndRejectsDegenerateAxis()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var lineId = vm.CadEditor.AddLine(new(5, 0), new(15, 10));
        vm.SelectEntities([lineId]);
        vm.SetToolMode(CadCanvasToolMode.Mirror);
        Assert.True(vm.MirrorKeepSource);

        Click(vm, new(0, 0));
        Click(vm, new(0, 0));
        Assert.NotEmpty(vm.StepInputError);
        Assert.Equal(CadCanvasToolMode.Mirror, vm.CadCanvasToolMode);

        Click(vm, new(0, 20));
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        var lines = vm.CadEditor.Document.Entities.Values.OfType<CadLine>().Where(e => !e.IsErased).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Contains(lines, l => l.Start.NearEquals(new(-5, 0), 1e-6) && l.End.NearEquals(new(-15, 10), 1e-6));
    }

    [Fact]
    public void MoveCommitsTheSnapPointThePointerShowsInsteadOfSnappingItAgain()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        vm.CadEditor.AddLine(new(0, 0), new(20, 0));
        // Its endpoint lies inside the aperture around the line's midpoint but outside the one around the pointer:
        // a second snap around (10, 0) would prefer it to the midpoint.
        vm.CadEditor.AddLine(new(10, 0.5), new(10, 20));
        var circle = vm.CadEditor.AddCircle(new(50, 50), 2);
        vm.SetSnapping(vm.CadEditor.Document.ViewSettings.Snap with
        {
            ObjectsEnabled = true,
            Modes = CadObjectSnapModes.Endpoint | CadObjectSnapModes.Midpoint | CadObjectSnapModes.Center
        });
        vm.SelectEntities([circle]);
        vm.SetToolMode(CadCanvasToolMode.Move);
        Click(vm, new(50, 50));

        var pointer = vm.CadEditor.Viewport.WorldToScreen(new CadPointD(10, -0.8));
        vm.PointerMove(pointer);
        var shown = new CadPointD(vm.CurrentPointerWorldX, vm.CurrentPointerWorldY);
        Assert.True(shown.NearEquals(new(10, 0), 1e-9));
        vm.PointerDown(pointer, CadCanvasPointerButton.Left, false);

        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        Assert.True(((CadCircle)vm.CadEditor.Document.GetEntity(circle)).Center.NearEquals(shown, 1e-9));
    }

    [Fact]
    public void TargetsChangedOutsideTheToolArePrunedAndTheToolEndsWhenNoneRemain()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        vm.AttachRenderResources();
        var kept = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        var erased = vm.CadEditor.AddLine(new(0, 5), new(10, 5));
        vm.SelectEntities([kept, erased]);
        vm.SetToolMode(CadCanvasToolMode.Move);
        Click(vm, new(0, 0));

        // An AI or MCP tool erases one target mid-operation: the preview and the commit drop it.
        vm.CadEditor.DeleteEntities([erased]);
        Assert.Equal(CadCanvasToolMode.Move, vm.CadCanvasToolMode);
        Assert.Equal(kept, Assert.Single(vm.CadEditor.Selection.EntityIds));
        vm.PointerMove(vm.CadEditor.Viewport.WorldToScreen(new CadPointD(3, 4)));
        var group = Assert.Single(vm.CreateTransientItems().OfType<Direct2dCad.Rendering.Transient.CadTransientGroup>());
        Assert.Equal(kept, Assert.IsType<Direct2dCad.Rendering.Transient.CadTransientEntityReference>(Assert.Single(group.Items)).EntityId);

        // Locking the last target from the property panel ends the tool instead of failing every click.
        vm.CadEditor.DocumentCommands.Execute(new SetEntityLockedCommand([kept], true));
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        Assert.DoesNotContain(vm.CreateTransientItems(), item => item is Direct2dCad.Rendering.Transient.CadTransientGroup);
        Assert.True(((CadLine)vm.CadEditor.Document.GetEntity(kept)).Start.NearEquals(new(0, 0)));
    }

    [Fact]
    public void ADetachedCanvasRevalidatesTargetsBeforeTheNextClick()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var kept = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        var locked = vm.CadEditor.AddLine(new(0, 5), new(10, 5));
        vm.SelectEntities([kept, locked]);
        vm.SetToolMode(CadCanvasToolMode.Rotate);
        Click(vm, new(0, 0));

        vm.CadEditor.DocumentCommands.Execute(new SetEntityLockedCommand([locked], true));
        Click(vm, new(0, 10));

        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        Assert.True(((CadLine)vm.CadEditor.Document.GetEntity(kept)).End.NearEquals(new(0, 10), 1e-6));
        Assert.True(((CadLine)vm.CadEditor.Document.GetEntity(locked)).End.NearEquals(new(10, 5), 1e-6));
    }

    [Fact]
    public void DeletingTheTargetsEndsTheTransformAndAnErasedMatchSourceIsAskedForAgain()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var line = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        vm.SelectEntities([line]);
        vm.SetToolMode(CadCanvasToolMode.Scale);
        Click(vm, new(0, 0));

        Assert.True(vm.DeleteSelection().Handled);
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);

        vm.Undo();
        vm.AttachRenderResources();
        vm.SelectEntities([line]);
        vm.SetToolMode(CadCanvasToolMode.MatchProperties);
        Assert.Equal(line, Assert.Single(vm.CadEditor.Selection.EntityIds));
        vm.CadEditor.DeleteEntities([line]);
        Assert.Equal(CadUiText.Get("MatchSelectSource"), vm.EditInstruction);
    }

    [Fact]
    public void RotateLeavesOutObjectsItCannotRotateWithOneMessageAndRotatesTheRest()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var line = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        var ole = vm.CadEditor.AddOleObject(CadRectD.FromXYWH(20, 20, 10, 10), [1, 2, 3]);
        var locked = vm.CadEditor.AddLine(new(0, 5), new(10, 5));
        vm.CadEditor.DocumentCommands.Execute(new SetEntityLockedCommand([locked], true));
        vm.SelectEntities([line, ole, locked]);
        context.Platform.SnackbarMessages.Clear();

        vm.SetToolMode(CadCanvasToolMode.Rotate);

        Assert.Equal(line, Assert.Single(vm.CadEditor.Selection.EntityIds));
        var message = Assert.Single(context.Platform.SnackbarMessages);
        Assert.Contains("2", message.Content.ToString());
        Click(vm, new(0, 0));
        vm.PointerMove(vm.CadEditor.Viewport.WorldToScreen(new CadPointD(0, 10)));
        var group = Assert.Single(vm.CreateTransientItems().OfType<Direct2dCad.Rendering.Transient.CadTransientGroup>());
        Assert.Single(group.Items);
        Click(vm, new(0, 10));

        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
        Assert.True(((CadLine)vm.CadEditor.Document.GetEntity(line)).End.NearEquals(new(0, 10), 1e-6));
        Assert.Equal(CadRectD.FromXYWH(20, 20, 10, 10), vm.CadEditor.Document.GetEntity(ole).Bounds);
    }

    [Fact]
    public void RotateWithOnlyUnsupportedObjectsAsksForOthersAndMirrorRejectsAnObliqueAxisForOle()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var ole = vm.CadEditor.AddOleObject(CadRectD.FromXYWH(20, 20, 10, 10), [1, 2, 3]);
        vm.SelectEntities([ole]);
        context.Platform.SnackbarMessages.Clear();

        vm.SetToolMode(CadCanvasToolMode.Rotate);
        Assert.Single(context.Platform.SnackbarMessages);
        Assert.Empty(vm.CadEditor.Selection.EntityIds);
        Assert.False(vm.CanAdvanceEdit);

        vm.Escape();
        vm.SelectEntities([ole]);
        vm.SetToolMode(CadCanvasToolMode.Mirror);
        Click(vm, new(0, 0));
        Click(vm, new(10, 10));
        Assert.Equal(CadCanvasToolMode.Mirror, vm.CadCanvasToolMode);
        Assert.Equal(CadUiText.Get("TransformMirrorAxisUnsupported"), vm.StepInputError);
        Click(vm, new(0, 10));
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
    }

    [Fact]
    public void MeasureComputesDistanceDeltasAreaWorksReadOnlyAndNeverMutatesHistory()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        vm.CadEditor.Document.SetCompatibilityReadOnly("read-only check");
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();

        Assert.True(vm.SetToolMode(CadCanvasToolMode.Measure).Handled);
        Assert.True(vm.IsMeasureTool);
        Assert.True(vm.HasEditHudSurface);
        Assert.True(vm.CanUseEditHud);

        Click(vm, new(0, 0));
        Click(vm, new(30, 40));
        Assert.True(vm.HasMeasureSummary);
        Assert.Contains("50", vm.MeasureSummaryText);

        Click(vm, new(30, 0));
        Assert.Contains("600", vm.MeasureSummaryText); // triangle (0,0)-(30,40)-(30,0) area = 0.5*30*40 = 600 mm²

        vm.PointerLeave();
        Assert.True(vm.UndoCurrentDrawingStep().Handled);
        Assert.DoesNotContain("600", vm.MeasureSummaryText);

        Assert.True(vm.CompleteCurrentDrawing().Handled);
        Assert.Equal(string.Empty, vm.MeasureSummaryText);
        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
    }
}
