using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class VectorPageHatchTests
{
    [Fact]
    public void VectorPagesDrawHatchesAsLines()
    {
        // Pattern tiles are screen-resolution bitmaps; in a print or XPS page a hatch became a blurred bitmap.
        var document = CadDocument.Create("Vector hatch");
        var pattern = document.CreateHatchPattern("diagonal", [new CadHatchLineDefinition(45, default, new(0, 4))]);
        var fill = document.CreateHatchFillStyle("fill", pattern, CadColor.Green);
        document.AddPolyline([new(-60, -50), new(60, -50), new(60, 50), new(-60, 50)], true, fillStyleId: fill);
        var viewport = new CadViewport();
        viewport.SetSize(200, 200);
        viewport.SetView(1, new CadPointD(100, 100));
        var options = new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false };

        using var page = new Direct2DVectorPage(document, viewport, options);

        Assert.Equal(0, page.RenderStatistics.HatchTileCacheBytes);
        Assert.True(page.RenderStatistics.HatchLineSubmissionCount > 0, "the hatch lines were not drawn");
    }
}
