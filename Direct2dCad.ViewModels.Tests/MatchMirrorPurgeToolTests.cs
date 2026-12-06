using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels.Tests;

public sealed class MatchMirrorPurgeToolTests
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
    public void MirrorKeepingTheSourceAcceptsALockedEntityLikeCopy()
    {
        // The tool required the source to be editable although keeping it only adds a copy, as COPYOBJ does.
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var document = vm.CadEditor.Document;
        var lineId = vm.CadEditor.AddLine(new(10, 5), new(20, 5));
        vm.CadEditor.SetEntityLocked(lineId, true);
        vm.MirrorKeepSource = true;
        vm.SelectEntities([lineId]);
        vm.SetToolMode(CadCanvasToolMode.Mirror);

        Click(vm, new(0, 0));
        Click(vm, new(0, 10));

        var copy = Assert.Single(document.Entities.Values.OfType<CadLine>(), line => !line.Id.Equals(lineId));
        Assert.True(copy.Start.NearEquals(new(-10, 5), 1e-6));
        var source = (CadLine)document.GetEntity(lineId);
        Assert.True(source.Start.NearEquals(new(10, 5)));
    }

    [Fact]
    public void MirrorWithoutKeepingTheSourceStillLeavesALockedEntityAlone()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var lineId = vm.CadEditor.AddLine(new(10, 5), new(20, 5));
        vm.CadEditor.SetEntityLocked(lineId, true);
        vm.MirrorKeepSource = false;
        vm.SelectEntities([lineId]);
        vm.SetToolMode(CadCanvasToolMode.Mirror);

        Click(vm, new(0, 0));
        Click(vm, new(0, 10));

        Assert.Single(vm.CadEditor.Document.Entities);
        Assert.True(((CadLine)vm.CadEditor.Document.GetEntity(lineId)).Start.NearEquals(new(10, 5)));
    }

    [Fact]
    public void MatchPropertiesFromASourceOnALockedLayerAppliesAllButTheLayer()
    {
        // Picking the source allowed a locked layer, and then every target failed with "Layer is locked".
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var document = vm.CadEditor.Document;
        var layer = document.CreateLayer("Reference", CadColor.Green, new CadLineWeight(0.35));
        var sourceId = vm.CadEditor.AddCircle(new(0, 0), 5, layer);
        vm.CadEditor.SetEntityColor(sourceId, CadColor.Blue);
        vm.CadEditor.SetLayerState(layer, isVisible: true, isLocked: true, isFrozen: false);
        var targetId = vm.CadEditor.AddCircle(new(25, 0), 5, LayerId.Default);
        vm.SetToolMode(CadCanvasToolMode.MatchProperties);

        Click(vm, new(5, 0));
        var notice = Assert.Single(context.Platform.SnackbarMessages, message => message.Content.ToString()!.Contains("Reference"));
        Assert.Equal(CadMessageLevel.Information, notice.Level);
        Click(vm, new(30, 0));

        var target = document.GetEntity(targetId);
        Assert.Equal(LayerId.Default, target.LayerId);
        Assert.Equal(CadColorSource.Explicit, target.ColorSource);
        Assert.Equal(document.GetEntity(sourceId).GetGraphicStyleId(), target.GetGraphicStyleId());
        vm.Undo();
        Assert.Equal(CadColorSource.ByLayer, target.ColorSource);
    }

    [Fact]
    public void RedoOfAPurgeKeepsAStyleThatBecameADrawingDefaultAfterTheUndo()
    {
        // The view model passed the drawing defaults of the moment, so redo removed a style the next circle uses.
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var document = vm.CadEditor.Document;
        var fill = document.CreateSolidFillStyle("Later", CadColor.Red);

        Assert.NotNull(vm.PurgeUnused());
        Assert.False(document.Styles.ContainsKey(fill));
        vm.Undo();
        vm.DrawingDefaults.CircleFill = new FillStyleChoice(
            new FillStyleOption(fill, "Later", FillStyleOptionKind.Solid), CadColor.Red);
        vm.Redo();

        Assert.True(document.Styles.ContainsKey(fill));
    }
}
