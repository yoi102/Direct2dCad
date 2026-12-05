using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting.Tests;

public sealed class Phase2HitTestingReviewTests
{
    [Fact]
    public void LayerZeroBlockChildInheritsReferenceLayerStrokeWidthForHitTestAndSelection()
    {
        var document = CadDocument.Create("BlockStroke");
        var thickLayer = document.CreateLayer("Thick", CadColor.Red, new CadLineWeight(4.0));
        var blockId = document.CreateBlockDefinition("LineBlock", CadPointD.Origin);
        var child = document.AddLine(new CadPointD(0, 0), new CadPointD(20, 0), LayerId.Default);
        document.MoveEntityToBlock(child.Id, blockId);
        var reference = document.AddBlockReference(blockId, CadPointD.Origin, thickLayer);

        var options = new CadHitTestOptions
        {
            ViewportZoom = 1.0,
            KeepStrokeWidthScreenConstant = false,
            EntityLineWeightWorldScale = 1.0,
            MinimumScreenStrokeWidth = 0.0
        };
        var service = new CadHitTestService(document);

        // Layer 0 weight is 0.25 mm (padding 0.125 mm), while thickLayer is 4.0 mm (padding 2.0 mm).
        Assert.True(service.GetStrokeHitPadding(reference, options) >= 1.9);
        Assert.True(service.HitTestEntityEdge(reference.Id, new CadPointD(10, 1.5), tolerance: 0.1, options, out _));

        CadPointD[] box = [new(9, 1.2), new(11, 1.2), new(11, 3.0), new(9, 3.0)];
        Assert.True(CadSelectionGeometry.Touches(document, reference, box, options));
    }

    [Fact]
    public void InvertedShapeTextHitsFillInInvertedBackgroundBoundsWhilePlainShapeTextDoesNot()
    {
        var document = CadDocument.Create("InvertedShapeText");
        var invertedShape = document.AddShapeText("A", new CadPointD(50, 0), 10, isInverted: true, invertedMarginFactor: 0.5);
        var shapeMarginPoint = new CadPointD(invertedShape.TextBounds.MinX - 2.0, invertedShape.TextBounds.Center.Y);
        Assert.True(CadEntityHitTester.HitTestFill(document, invertedShape, shapeMarginPoint, out var shapeHit));
        Assert.Equal(CadHitTestKind.Fill, shapeHit.Kind);

        var plainShape = document.AddShapeText("A", new CadPointD(100, 0), 10, isInverted: false);
        Assert.False(CadEntityHitTester.HitTestFill(document, plainShape, plainShape.TextBounds.Center, out _));
    }
}
