using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting.Tests;

public sealed class Pass2HitTestingReviewTests
{
    [Fact]
    public void DimensionStrokeWidth_ContributesToHitPadding()
    {
        var document = CadDocument.Create("Dimension hit padding");
        var dim = document.AddDimension(new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [new CadDimensionAnchor(new CadPointD(0, 0)), new CadDimensionAnchor(new CadPointD(20, 0))],
            new CadPointD(10, 5),
            new CadDimensionStyle(LineWeight: 2.0)));

        var options = new CadHitTestOptions
        {
            ViewportZoom = 1.0,
            KeepStrokeWidthScreenConstant = false,
            EntityLineWeightWorldScale = 1.0,
            MinimumScreenStrokeWidth = 0.0
        };
        var service = new CadHitTestService(document);

        var padding = service.GetStrokeHitPadding(dim, options);
        Assert.Equal(1.0, padding, precision: 6);
    }
}
