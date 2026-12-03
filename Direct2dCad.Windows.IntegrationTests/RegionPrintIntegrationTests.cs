using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class RegionPrintIntegrationTests
{
    [Fact][Trait("Category", "WindowsIntegration")]
    public void VectorPrintingKeepsCircularHoleAndDisconnectedIsland()
    {
        var d = CadDocument.Create("print"); var a = d.AddCircle(default, 10); var b = d.AddCircle(default, 3); var c = d.AddCircle(new(30, 0), 2);
        var ring = d.AddRegion(CadRegionBoolean.Compute([a, b], CadBooleanOperation.Difference));
        var fill = d.CreateSolidFillStyle("print fill", CadColor.Blue);
        d.AddRegion(CadRegionBoolean.Compute([ring, c], CadBooleanOperation.Union), fillStyleId: fill);
        var viewport = new CadViewport(); viewport.SetSize(400, 200); viewport.SetView(8, new(60, 100));

        // The printed page fills the ring and the island, and leaves the hole and the gap between them open (the
        // source outlines are at least 3 units from each point).
        var printed = PrintPageRaster.Render(d, viewport);
        Assert.False(printed.HasInk(new(0, 0)));
        Assert.True(printed.HasInk(new(6.5, 0)));
        Assert.True(printed.HasInk(new(30, 0)));
        Assert.False(printed.HasInk(new(20, 0)));
    }
}
