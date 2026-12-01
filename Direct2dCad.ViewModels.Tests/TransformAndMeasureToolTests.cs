using Direct2dCad.CommandLine;
using Direct2dCad.Commands;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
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
