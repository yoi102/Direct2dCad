using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

/// <summary>Save/load defects found by the undo/redo invariant tests in Direct2dCad.Editor.Tests.</summary>
public sealed class UndoInvariantRoundTripTests
{
    // Entities are stored one section per type, so the draw order inside a block (the
    // tie breaker when layer priority and z-index match) used to come back grouped by type.
    [Fact]
    public void DrawOrderInsideBlocksSurvivesSaveAndLoad()
    {
        var document = CadDocument.Create("Order");
        var circle = document.AddCircle(CadPointD.Origin, 5);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(0, 0, 4, 4));
        var block = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var inner = new CadEntity[]
        {
            document.AddText("Label", CadPointD.Origin, 2),
            document.AddLine(CadPointD.Origin, new CadPointD(1, 1)),
            document.AddCircle(CadPointD.Origin, 1),
        };
        foreach (var entity in inner)
            document.MoveEntityToBlock(entity.Id, block);

        var loaded = RoundTrip(document);

        Assert.Equal([circle.Id, line.Id, rectangle.Id], loaded.GetBlock(BlockId.ModelSpace).EntityIds);
        Assert.Equal(inner.Select(entity => entity.Id), loaded.GetBlock(block).EntityIds);
    }

    // No weight with "use layer weight" off means the entity takes its graphic style's
    // weight. Loading turned that into the layer's weight, changing how the entity looks.
    [Fact]
    public void GraphicStyleLineWeightSurvivesSaveAndLoad()
    {
        var document = CadDocument.Create("Weight");
        var style = document.CreateGraphicStyle("Thick", CadColor.Red, new CadLineWeight(0.7), LineTypeId.Continuous);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: style);
        Assert.Null(line.LineWeight);
        Assert.False(line.UseLayerLineWeight);

        var loaded = (CadLine)RoundTrip(document).GetEntity(line.Id);

        Assert.Null(loaded.LineWeight);
        Assert.False(loaded.UseLayerLineWeight);
    }

    // Deleting a layout keeps its paper space (and its now erased entities) in memory for
    // undo, but the layout and so the paper space are not saved: the file failed to load.
    [Fact]
    public void DeletedLayoutWithContentStillSavesALoadableFile()
    {
        var document = CadDocument.Create("Layouts");
        var layoutId = document.CreateLayout("Sheet");
        var paperSpace = document.GetLayout(layoutId).PaperSpaceBlockId;
        var title = document.AddText("Title", CadPointD.Origin, 5);
        document.MoveEntityToBlock(title.Id, paperSpace);
        var kept = document.AddLine(CadPointD.Origin, new CadPointD(1, 0));
        document.DetachLayout(layoutId);
        title.Erase();

        var loaded = RoundTrip(document);

        Assert.False(loaded.Layouts.ContainsKey(layoutId));
        Assert.True(loaded.Entities.ContainsKey(kept.Id));
        Assert.False(loaded.Entities.ContainsKey(title.Id));
    }

    // The built-in Continuous line type exists in every new document, so loading skipped
    // the saved entry and a rename of it was lost.
    [Fact]
    public void RenamedContinuousLineTypeSurvivesSaveAndLoad()
    {
        var document = CadDocument.Create("Line types");
        document.RenameLineType(LineTypeId.Continuous, "Solid");

        var loaded = RoundTrip(document);

        Assert.Equal("Solid", loaded.GetLineType(LineTypeId.Continuous).Name);
    }

    // The default layer may be deleted while another layer remains. Loading starts from a
    // new document that has it, so it came back; a layer reusing its name failed to load.
    [Fact]
    public void DeletedDefaultLayerStaysDeletedAfterSaveAndLoad()
    {
        var document = CadDocument.Create("Layers");
        document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        document.RemoveLayer(LayerId.Default);
        var reused = document.CreateLayer("DefaultLayer", CadColor.Blue, CadLineWeight.Default);

        var loaded = RoundTrip(document);

        Assert.False(loaded.Layers.ContainsKey(LayerId.Default));
        Assert.Equal("DefaultLayer", loaded.GetLayer(reused).Name);
        Assert.Equal(2, loaded.Layers.Count);
    }

    private static CadDocument RoundTrip(CadDocument document)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.d2c");
        try
        {
            var storage = new CadDocumentStorage();
            storage.Save(document, path);
            return storage.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
