using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.ViewModels.Services.Snapping;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class Phase2SnappingReviewTests
{
    [Fact]
    public void ObjectSnapSnapsToLayerZeroBlockChildEvenWhenLayerZeroIsHiddenOrFrozen()
    {
        var document = CadDocument.Create("BlockSnap");
        var visibleLayer = document.CreateLayer("Visible", CadColor.White, CadLineWeight.Default);
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var child = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0), LayerId.Default);
        document.MoveEntityToBlock(child.Id, blockId);
        document.AddBlockReference(blockId, new CadPointD(20, 0), visibleLayer);

        document.GetLayer(LayerId.Default).SetVisible(false);
        document.GetLayer(LayerId.Default).SetFrozen(true);
        document.ViewSettings.Snap = document.ViewSettings.Snap with { Modes = CadObjectSnapModes.Endpoint };

        var editor = new CadEditor(document);
        editor.Viewport.SetView(20, default);
        var snap = new CadObjectSnapController();

        var resolved = snap.Resolve(document, editor.ActiveOwnerBlockId, editor.Viewport, editor.SpatialIndex.Query, new CadPointD(20.1, 0.1), null);
        Assert.Equal(new CadPointD(20, 0), resolved);
        Assert.Equal(CadObjectSnapModes.Endpoint, snap.Current?.Kind);
    }
}
