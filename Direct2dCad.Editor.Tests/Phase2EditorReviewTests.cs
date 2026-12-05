using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Editor.Tests;

public sealed class Phase2EditorReviewTests
{
    [Fact]
    public void SetBlockDefinitionBasePointUpdatesSpatialIndexForBlockReferences()
    {
        var document = CadDocument.Create("BasePointIndex");
        var blockId = document.CreateBlockDefinition("Box", CadPointD.Origin);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        document.MoveEntityToBlock(line.Id, blockId);
        var reference = document.AddBlockReference(blockId, CadPointD.Origin);

        var editor = new CadEditor(document);
        Assert.Contains(reference.Id, editor.SpatialIndex.Query(new CadRectD(-1, -1, 11, 1)));

        editor.Execute(new SetBlockDefinitionBasePointCommand(blockId, new CadPointD(-100, 0)));
        Assert.Contains(reference.Id, editor.SpatialIndex.Query(new CadRectD(99, -1, 111, 1)));
        Assert.DoesNotContain(reference.Id, editor.SpatialIndex.Query(new CadRectD(-1, -1, 11, 1)));

        editor.Undo();
        Assert.Contains(reference.Id, editor.SpatialIndex.Query(new CadRectD(-1, -1, 11, 1)));
    }

    [Fact]
    public void DispatcherHandlesDeletedDimensionInDetachedBlockWithoutError()
    {
        var document = CadDocument.Create("DetachedDim");
        var blockId = document.CreateBlockDefinition("DimBlock", CadPointD.Origin);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        document.MoveEntityToBlock(line.Id, blockId);
        var dimDef = new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [
                new CadDimensionAnchor(line.Start, new CadGeometryReference(line.Id.Value, blockId.Value, CadReferenceFeature.LineStart)),
                new CadDimensionAnchor(line.End, new CadGeometryReference(line.Id.Value, blockId.Value, CadReferenceFeature.LineEnd))
            ],
            new CadPointD(5, 5),
            new CadDimensionStyle());
        var dim = document.AddDimension(dimDef, owner: blockId);

        var editor = new CadEditor(document);
        editor.Execute(new PurgeDocumentCommand());
        Assert.False(document.Entities.ContainsKey(dim.Id));
        Assert.False(document.Blocks.ContainsKey(blockId));
    }
}
