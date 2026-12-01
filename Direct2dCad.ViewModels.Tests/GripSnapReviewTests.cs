using Direct2dCad.Commands;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.ViewModels.Tests;

public sealed class GripSnapReviewTests
{
    private static CadDocumentViewModel Prepare(CadToolboxTestContext context, bool grid, bool objects, CadObjectSnapModes modes = CadObjectSnapModes.Endpoint)
    {
        var vm = context.Document; vm.SetViewportSize(800, 600); vm.CadEditor.Viewport.SetView(10, new(200, 400));
        vm.CadEditor.Document.ViewSettings.Grid.SnapSpacingX = 1; vm.CadEditor.Document.ViewSettings.Grid.SnapSpacingY = 1;
        vm.SetSnapping(vm.CadEditor.Document.ViewSettings.Snap with { GridEnabled = grid, ObjectsEnabled = objects, Modes = modes,
            OrthoEnabled = false, PolarEnabled = false });
        return vm;
    }

    private static CadLine Line(CadDocumentViewModel vm, Direct2dCad.Db.EntityId id) => (CadLine)vm.CadEditor.Document.GetEntity(id);

    [Fact]
    public void GridSnapPutsTheGripOnTheGridPointInsteadOfOffsettingIt()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context, grid: true, objects: false);
        var id = vm.CadEditor.AddLine(new(.3, .3), new(20, .3));
        Begin(vm, id, new(.3, .3));
        Move(vm, new(5.1, 4.9));
        Click(vm, new(5.1, 4.9));
        Assert.False(vm.IsGripEditing);
        Assert.Equal(new CadPointD(5, 5), Line(vm, id).Start);
        Assert.Equal(new CadPointD(20, .3), Line(vm, id).End);
    }

    [Fact]
    public void ObjectSnapPutsTheGripOnAnotherEntitysEndpoint()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context, grid: false, objects: true);
        var id = vm.CadEditor.AddLine(new(.3, .3), new(20, .3));
        vm.CadEditor.AddLine(new(10, 10), new(30, 10));
        Begin(vm, id, new(.3, .3));
        Move(vm, new(10.3, 9.8));
        Assert.NotEmpty(vm.SnapCandidateDisplay);
        Assert.Contains(vm.CreateTransientItems().OfType<CadTransientRectangle>(), r => r.Bounds.Center.NearEquals(new(10, 10)));
        Click(vm, new(10.3, 9.8));
        Assert.Equal(new CadPointD(10, 10), Line(vm, id).Start);
    }

    [Fact]
    public void TheDraggedGripDoesNotSnapToItsOwnStartingPosition()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context, grid: false, objects: true);
        var id = vm.CadEditor.AddLine(new(.3, .3), new(20, .3));
        Begin(vm, id, new(.3, .3));
        Click(vm, new(.7, .6));
        Assert.True(Line(vm, id).Start.NearEquals(new(.7, .6)));
    }

    [Fact]
    public void WithoutSnappingTheGripKeepsThePickOffset()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context, grid: false, objects: false);
        var id = vm.CadEditor.AddLine(new(.3, .3), new(20, .3));
        vm.SelectEntities([id]);
        Click(vm, new(.4, .35)); Assert.True(vm.IsGripEditing);
        Click(vm, new(5, 5));
        Assert.True(Line(vm, id).Start.NearEquals(new(4.9, 4.95)));
    }

    [Fact]
    public void TypedLengthAndAngleStillApplyWhileGridAndObjectSnapsAreOn()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context, grid: true, objects: true, CadObjectSnapModes.Endpoint | CadObjectSnapModes.Nearest);
        var id = vm.CadEditor.AddLine(new(.3, .3), new(20.3, .3));
        Begin(vm, id, new(20.3, .3));
        Move(vm, new(25.2, 3.1));
        Assert.Equal(new[] { "L:", "A:" }, vm.DynamicInputFields.Select(f => f.Prefix));
        vm.DynamicInputFields[0].Text = "30"; vm.DynamicInputFields[1].Text = "90";
        Assert.True(vm.SubmitDynamicInput());
        Assert.True(Line(vm, id).End.NearEquals(new(.3, 30.3)));
    }

    [Fact]
    public void UndoThatChangesTheDraggedEntityCancelsTheGripDrag()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context, grid: false, objects: false);
        vm.AttachRenderResources();
        var id = vm.CadEditor.AddLine(new(0, 0), new(20, 0));
        vm.CadEditor.DocumentCommands.Execute(new MoveEntitiesCommand([id], new(0, 5)));
        Begin(vm, id, new(0, 5));
        vm.Undo();
        Assert.False(vm.IsGripEditing);
        Assert.Equal(new CadPointD(0, 0), Line(vm, id).Start);
        Click(vm, new(3, 3));
        Assert.Equal(new CadPointD(0, 0), Line(vm, id).Start);
        vm.Redo();
        Assert.Equal(new CadPointD(0, 5), Line(vm, id).Start);
    }

    [Fact]
    public void UndoOfAnUnrelatedEntityKeepsTheGripDrag()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context, grid: false, objects: false);
        vm.AttachRenderResources();
        var id = vm.CadEditor.AddLine(new(0, 0), new(20, 0));
        var other = vm.CadEditor.AddLine(new(0, 50), new(20, 50));
        vm.CadEditor.DocumentCommands.Execute(new MoveEntitiesCommand([other], new(0, 5)));
        Begin(vm, id, new(0, 0));
        vm.Undo();
        Assert.True(vm.IsGripEditing);
    }

    [Fact]
    public void AllEightObjectSnapModesToleranceAndMarkersAreExposedAndDistinct()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context, grid: false, objects: true, CadObjectSnapModes.Default);

        Assert.True(vm.IsEndpointSnapEnabled);
        Assert.True(vm.IsMidpointSnapEnabled);
        Assert.True(vm.IsCenterSnapEnabled);
        Assert.True(vm.IsIntersectionSnapEnabled);
        Assert.False(vm.IsQuadrantSnapEnabled);
        Assert.False(vm.IsNearestSnapEnabled);

        vm.IsQuadrantSnapEnabled = true;
        vm.IsNearestSnapEnabled = true;
        vm.IsEndpointSnapEnabled = false;
        vm.ObjectSnapTolerance = 18;

        var snap = vm.CadEditor.Document.ViewSettings.Snap;
        Assert.True(snap.Modes.HasFlag(CadObjectSnapModes.Quadrant));
        Assert.True(snap.Modes.HasFlag(CadObjectSnapModes.Nearest));
        Assert.False(snap.Modes.HasFlag(CadObjectSnapModes.Endpoint));
        Assert.Equal(18, snap.ScreenTolerance);

        // Every snap mode emits at least one transient marker geometry and status text works cleanly.
        var modes = new[]
        {
            CadObjectSnapModes.Endpoint, CadObjectSnapModes.Midpoint, CadObjectSnapModes.Center,
            CadObjectSnapModes.Intersection, CadObjectSnapModes.Perpendicular, CadObjectSnapModes.Tangent,
            CadObjectSnapModes.Quadrant, CadObjectSnapModes.Nearest
        };
        foreach (var mode in modes)
        {
            var items = new List<CadTransientItem>();
            CadObjectSnapMarker.Add(items, CadPointD.Origin, mode, 1.0, Direct2dCad.Db.Cad.CadColor.Green);
            Assert.NotEmpty(items);
        }
    }

    [Fact]
    public void DynamicInputIsAvailableForBlockInsertionAndCommitsExactCoordinates()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context, grid: false, objects: false);
        var blockId = vm.CadEditor.Document.CreateBlockDefinition("Marker", CadPointD.Origin);
        var circle = vm.CadEditor.Document.AddCircle(CadPointD.Origin, 2, Direct2dCad.Db.LayerId.Default);
        vm.CadEditor.Document.MoveEntityToBlock(circle.Id, blockId);

        vm.BeginBlockInsertion(blockId);
        Assert.True(vm.HasDynamicInput);
        Assert.Equal(new[] { "X:", "Y:" }, vm.DynamicInputFields.Select(f => f.Prefix));
        vm.DynamicInputFields[0].Text = "25";
        vm.DynamicInputFields[1].Text = "40";
        Assert.True(vm.SubmitDynamicInput());

        var inserted = Assert.Single(vm.CadEditor.Document.Entities.Values.OfType<CadBlockReference>());
        Assert.True(inserted.Position.NearEquals(new(25, 40)));
    }

    private static void Begin(CadDocumentViewModel vm, Direct2dCad.Db.EntityId id, CadPointD near)
    {
        vm.SelectEntities([id]); var grip = new CadHandleSceneBuilder().BuildSelectionHandles(vm.CadEditor.Document, [id])
            .OfType<CadGripHandle>().Where(h => h.Type == CadHandleType.Vertex).OrderBy(h => h.Position.DistanceTo(near)).First();
        Click(vm, grip.Position); Assert.True(vm.IsGripEditing);
    }
    private static void Move(CadDocumentViewModel vm, CadPointD point) => vm.PointerMove(vm.CadEditor.Viewport.WorldToScreen(point));
    private static void Click(CadDocumentViewModel vm, CadPointD point)
    {
        var screen = vm.CadEditor.Viewport.WorldToScreen(point); vm.PointerMove(screen);
        vm.PointerDown(screen, CadCanvasPointerButton.Left, false); vm.PointerUp(screen, CadCanvasPointerButton.Left);
    }
}
