using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Tests;

/// <summary>
/// The two public seams that replaced direct mutator access outside Db: rendering's detached copies and the
/// history's purge of rolled-back tombstones.
/// </summary>
public sealed class EntityEncapsulationSeamReviewTests
{
    [Fact]
    public void PurgeErasedEntity_RemovesOnlyAnErasedEntity()
    {
        var document = CadDocument.Create("Purge");
        var live = document.AddLine(new CadPointD(0, 0), new CadPointD(1, 1));
        var erased = document.AddCircle(new CadPointD(5, 5), 2);
        erased.Erase();

        Assert.False(document.PurgeErasedEntity(live.Id));
        Assert.True(document.PurgeErasedEntity(erased.Id));
        Assert.False(document.PurgeErasedEntity(erased.Id));

        Assert.Same(live, document.GetEntity(live.Id));
        Assert.False(document.TryGetEntity(erased.Id, out _));
        Assert.DoesNotContain(erased.Id, document.GetBlock(BlockId.ModelSpace).EntityIds);
        Assert.Contains(live.Id, document.GetBlock(BlockId.ModelSpace).EntityIds);
    }

    [Fact]
    public void TranslatedCopy_IsDetachedAndKeepsDisplayState()
    {
        var document = CadDocument.Create("Copies");
        var fill = document.CreateSolidFillStyle("Fill", CadColor.Red);
        var ellipse = document.AddEllipse(new CadPointD(1000, 2000), 20, 10, fillStyleId: fill);
        ellipse.SetRotation(0.5);
        ellipse.SetStrokeStyle(ellipse.StrokeStyle with { StartCap = CadStrokeCap.Round });
        ellipse.SetLineWeightState(new CadLineWeight(0.7), useLayerLineWeight: false);
        ellipse.SetColorSource(CadColorSource.Explicit);
        ellipse.SetVisible(false);
        var entityCount = document.Entities.Count;

        var copy = Assert.IsType<CadEllipse>(
            CadDetachedEntityCopies.CreateTranslatedCopy(ellipse, new CadVectorD(-1000, -2000)));

        Assert.NotSame(ellipse, copy);
        Assert.Equal(ellipse.Id, copy.Id);
        Assert.Equal(new CadPointD(0, 0), copy.Center);
        Assert.Equal(new CadPointD(1000, 2000), ellipse.Center);
        Assert.Equal(ellipse.RotationRadians, copy.RotationRadians);
        Assert.Equal(fill, copy.FillStyleId);
        Assert.Equal(ellipse.StrokeStyle, copy.StrokeStyle);
        Assert.Equal(ellipse.LineWeight, copy.LineWeight);
        Assert.False(copy.UseLayerLineWeight);
        Assert.Equal(CadColorSource.Explicit, copy.ColorSource);
        Assert.False(copy.IsVisible);
        Assert.Equal(entityCount, document.Entities.Count);
        Assert.Same(ellipse, document.GetEntity(ellipse.Id));
    }

    [Fact]
    public void TranslatedCopy_PreservesDimensionAssociationState()
    {
        var document = CadDocument.Create("DimensionCopy");
        var line = document.AddLine(new CadPointD(10_000, 20_000), new CadPointD(10_100, 20_000));
        var dimension = document.AddDimension(new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [
                new CadDimensionAnchor(line.Start, new CadGeometryReference(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineStart)),
                new CadDimensionAnchor(line.End, new CadGeometryReference(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineEnd))
            ],
            new CadPointD(10_050, 20_020),
            new CadDimensionStyle()));
        dimension.RestoreAssociationState(CadAssociationState.Broken);

        var copy = Assert.IsType<CadDimension>(
            CadDetachedEntityCopies.CreateTranslatedCopy(dimension, new CadVectorD(-10_000, -20_000)));

        Assert.Equal(CadAssociationState.Broken, copy.AssociationState);
    }
}
