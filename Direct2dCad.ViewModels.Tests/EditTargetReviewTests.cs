using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.ViewModels.Tests;

public sealed class EditTargetReviewTests(ITestOutputHelper output)
{
    private static readonly CadColor Removed = CadColor.FromArgb(255, 255, 92, 92);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UndoingTheCreationOfAChosenBoundaryDropsItBeforeTheTrim(bool attached)
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        if (attached) vm.AttachRenderResources();
        var target = vm.CadEditor.AddLine(default, new(100, 0));
        var boundary = vm.CadEditor.AddLine(new(50, -30), new(50, 30));
        vm.SetToolMode(CadCanvasToolMode.Trim); Click(vm, new(50, 20));
        vm.FinishStepCommand.Execute(null);
        Assert.True(vm.CanAdvanceEdit);
        vm.Undo();
        Assert.True(vm.CadEditor.Document.GetEntity(boundary).IsErased);
        Assert.DoesNotContain(boundary, vm.CadEditor.Selection.EntityIds);
        Move(vm, new(75, 0));
        Assert.DoesNotContain(vm.CreateTransientItems().OfType<CadTransientLine>(), l => l.Style.StrokeColor == Removed);
        Click(vm, new(75, 0));
        var line = (CadLine)vm.CadEditor.Document.GetEntity(target);
        Assert.False(line.IsErased);
        Assert.Equal(new CadPointD(100, 0), line.End);
        Assert.Equal(CadCanvasToolMode.Trim, vm.CadCanvasToolMode);
        // The tool went back to choosing boundaries: that click picked the target as a boundary.
        Assert.Equal(target, Assert.Single(vm.CadEditor.Selection.EntityIds));
    }

    [Fact]
    public void ErasingOneOfSeveralBoundariesKeepsTheOthersReady()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context); vm.AttachRenderResources();
        var target = vm.CadEditor.AddLine(default, new(100, 0));
        var kept = vm.CadEditor.AddLine(new(30, -30), new(30, 30));
        var erased = vm.CadEditor.AddLine(new(60, -30), new(60, 30));
        vm.SelectEntities([kept, erased]); vm.SetToolMode(CadCanvasToolMode.Trim);
        vm.Undo();
        Assert.Equal(kept, Assert.Single(vm.CadEditor.Selection.EntityIds));
        Click(vm, new(75, 0));
        var pieces = vm.CadEditor.Document.Entities.Values.OfType<CadLine>().Where(l => !l.IsErased && Near(l.Start.Y, 0) && Near(l.End.Y, 0)).ToArray();
        // Trimmed at the kept boundary (x = 30) only; the erased one at x = 60 no longer cuts.
        Assert.Contains(pieces, l => l.Start.NearEquals(default) && l.End.NearEquals(new(30, 0)) || l.Start.NearEquals(new(30, 0)) && l.End.NearEquals(default));
        Assert.DoesNotContain(pieces, l => Near(l.Start.X, 60) || Near(l.End.X, 60));
    }

    [Theory]
    [InlineData(CadCanvasToolMode.Trim)]
    [InlineData(CadCanvasToolMode.Extend)]
    public void PreviewFollowsBoundaryChangesAfterCaching(CadCanvasToolMode mode)
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context); vm.AttachRenderResources();
        vm.CadEditor.AddLine(default, new(mode == CadCanvasToolMode.Trim ? 100 : 25, 0));
        var crossing = vm.CadEditor.AddLine(new(50, -30), new(50, 30));
        // Starts clear of the target, so the cached boundary set leaves it out until the document changes.
        var late = mode == CadCanvasToolMode.Trim ? 60 : 40;
        var moved = vm.CadEditor.AddLine(new(late, 100), new(late, 160));
        vm.SelectEntities([crossing, moved]); vm.SetToolMode(mode);
        var point = new CadPointD(mode == CadCanvasToolMode.Trim ? 75 : 20, 0);
        Move(vm, point);
        Assert.Contains(vm.CreateTransientItems().OfType<CadTransientLine>(), l => Near(l.Start.Y, 0) && (Near(l.Start.X, 50) || Near(l.End.X, 50)));
        vm.CadEditor.DocumentCommands.Execute(new Direct2dCad.Commands.MoveEntitiesCommand([moved], new(0, -130)));
        Move(vm, point + new CadVectorD(.5, 0));
        var items = vm.CreateTransientItems().OfType<CadTransientLine>().Where(l => Near(l.Start.Y, 0) && Near(l.End.Y, 0)).ToArray();
        Assert.Contains(items, l => Near(l.Start.X, late) || Near(l.End.X, late));
        Assert.DoesNotContain(items, l => Near(l.Start.X, 50) || Near(l.End.X, 50));
    }

    [Fact]
    [Trait("Category", "Perf")]
    public void TrimPreviewWithManyBoundariesDoesNotIntersectEveryBoundaryOnEachMove()
    {
        using var context = new CadToolboxTestContext(); var vm = Prepare(context);
        vm.CadEditor.Viewport.SetView(1, new(400, 300));
        vm.CadEditor.AddLine(new(0, 0), new(1000, 0));
        var boundaries = new List<Direct2dCad.Db.EntityId>
        {
            vm.CadEditor.AddLine(new(300, -50), new(300, 50)), vm.CadEditor.AddLine(new(700, -50), new(700, 50))
        };
        // Selected boundaries that never reach the target: long zigzag polylines above it.
        for (var i = 0; i < 1000; i++)
            boundaries.Add(vm.CadEditor.AddPolyline(Enumerable.Range(0, 100).Select(k => new CadPointD(k * 10, 100 + i * 3 + k % 2))));
        vm.SelectEntities(boundaries); vm.SetToolMode(CadCanvasToolMode.Trim);
        for (var i = 0; i < 3; i++) { Move(vm, new(500 + i, 0)); vm.CreateTransientItems(); }
        const int moves = 40;
        var watch = new Stopwatch();
        for (var i = 0; i < moves; i++)
        {
            Move(vm, new(450 + i * 2.5, 0));
            // Only the overlay frame is timed: it builds the trim preview for the new pointer.
            watch.Start(); var items = vm.CreateTransientItems(); watch.Stop();
            Assert.Contains(items.OfType<CadTransientLine>(), l => l.Style.StrokeColor == Removed &&
                Near(Math.Min(l.Start.X, l.End.X), 300) && Near(Math.Max(l.Start.X, l.End.X), 700));
        }
        var perMove = watch.Elapsed.TotalMilliseconds / moves;
        output.WriteLine($"Trim preview with {boundaries.Count} boundaries: {perMove:F3} ms per frame");
        // Debug, measured: 34 ms per frame at 4b4abf8 (every boundary intersected each frame), about 0.2 ms with the cached set.
        Assert.InRange(perMove, 0, 5);
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-7;
    private static CadDocumentViewModel Prepare(CadToolboxTestContext context)
    { var vm = context.Document; vm.SetViewportSize(800, 600); return vm; }
    private static void Move(CadDocumentViewModel vm, CadPointD point) => vm.PointerMove(vm.CadEditor.Viewport.WorldToScreen(point));
    private static void Click(CadDocumentViewModel vm, CadPointD point)
    {
        var screen = vm.CadEditor.Viewport.WorldToScreen(point); vm.PointerMove(screen);
        vm.PointerDown(screen, CadCanvasPointerButton.Left, false); vm.PointerUp(screen, CadCanvasPointerButton.Left);
    }
}
