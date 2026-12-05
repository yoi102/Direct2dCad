using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Export;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.IO.Tests;

/// <summary>What an independent check of the 2026-12-04 review fixes found wrong in them.</summary>
public sealed class ReviewFollowUpIoTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "d2c-follow-up-" + Guid.NewGuid().ToString("N"));

    public ReviewFollowUpIoTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ADrawingWithAnErasedReferenceOppositeALiveOneSavesAndOpens()
    {
        // Insert B into A, undo, insert A into B. Undo only erases, and erased entities are saved, so the file
        // holds an erased A-to-B beside the live B-to-A. Counting the erased one as a cycle refused to save the
        // drawing (and its recovery copies) and to open files of this state written before.
        var document = CadDocument.Create("Undone insert");
        var a = document.CreateBlockDefinition("A", default);
        var b = document.CreateBlockDefinition("B", default);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(1, 0)).Id, a);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(0, 1)).Id, b);
        var undone = document.AddBlockReference(b, new(5, 5), ownerBlockId: a);
        undone.Erase();
        var live = document.AddBlockReference(a, new(2, 2), ownerBlockId: b);
        document.AddBlockReference(b, new(10, 10));

        var path = Path.Combine(_directory, "undone-insert.d2cad");
        var storage = new CadDocumentStorage();
        storage.Save(document, path);
        var loaded = storage.Load(path);

        Assert.True(loaded.GetEntity(undone.Id).IsErased);
        Assert.False(loaded.GetEntity(live.Id).IsErased);
        var snapshot = await storage.CreateIndependentSnapshotAsync(
            document, new CadSnapshotCaptureOptions(() => true, _ => ValueTask.CompletedTask));
        Assert.False(snapshot.GetEntity(live.Id).IsErased);
    }

    [Fact]
    public void ALiveCircularReferenceInAFileIsStillRefused()
    {
        var document = CadDocument.Create("Cycle");
        var a = document.CreateBlockDefinition("A", default);
        var b = document.CreateBlockDefinition("B", default);
        var first = document.AddBlockReference(b, new(5, 5), ownerBlockId: a);
        first.Erase();
        document.AddBlockReference(a, new(2, 2), ownerBlockId: b);
        // What no command leaves behind: both directions live.
        first.Restore();

        var exception = Assert.ThrowsAny<Exception>(() =>
            new CadDocumentStorage().Save(document, Path.Combine(_directory, "cycle.d2cad")));
        Assert.Contains("circular", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AHatchThatNoLongerFitsTheExportBudgetIsLeftOutAndReportedNotThinned()
    {
        // Six tiles of 51 lines against a budget of 60: the first fits and the other five do not. They were drawn
        // with as many lines as were left (nine, then two, ...), a wider pattern that no report mentioned.
        var document = CadDocument.Create("Budget");
        var pattern = document.CreateHatchPattern("Dense", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 1))]);
        var hatch = document.CreateHatchFillStyle("DenseFill", pattern, CadColor.Black, 1.0, 0.0, CadPointD.Origin);
        for (var i = 0; i < 6; i++)
            document.AddRectangle(CadRectD.FromXYWH(i * 60, 0, 50, 50), fillStyleId: hatch);

        using var svg = new MemoryStream();
        var svgReport = new CadSvgExporter().Export(document, svg, new CadSvgExportOptions { MaximumHatchLines = 60 });
        using var pdf = new MemoryStream();
        var pdfReport = new CadPdfExporter().Export(document, pdf, new CadPdfExportOptions { MaximumHatchLines = 60 });

        Assert.Equal(5, svgReport.Losses.GetValueOrDefault(CadExportReport.FillOmittedKey));
        Assert.Equal(5, pdfReport.Losses.GetValueOrDefault(CadExportReport.FillOmittedKey));
    }

    [Theory]
    [InlineData(330)]
    [InlineData(-30)]
    [InlineData(400)]
    public void DxfHatchLinesKeepTheirPatternAngleWhateverTheHatchAngle(double hatchDegrees)
    {
        // Group 52 (the hatch angle) and 53 (each line's angle) were each wrapped into 0..360 on their own, so
        // the reader's 53 - 52 gave -315 for a 45 degree line of a hatch at 330: the same pattern at another
        // rotation came back as a second definition.
        var document = CadDocument.Create("Hatch angles");
        var pattern = document.CreateHatchPattern("Diagonal",
            [new CadHatchLineDefinition(45, CadPointD.Origin, new CadVectorD(-0.5, 0.5)), new CadHatchLineDefinition(-45, CadPointD.Origin, new CadVectorD(0.5, 0.5))]);
        var turned = document.CreateHatchFillStyle("Turned", pattern, CadColor.Black, 1.0, hatchDegrees * Math.PI / 180);
        var plain = document.CreateHatchFillStyle("Plain", pattern, CadColor.Black, 1.0, 10 * Math.PI / 180);
        document.AddRegion([Square(0)], fillStyleId: turned);
        document.AddRegion([Square(40)], fillStyleId: plain);

        var path = Path.Combine(_directory, "hatch-angles.dxf");
        new CadDxfStorage().Export(document, path, allowLoss: true);
        var imported = new CadDxfStorage().Import(path, CadUnit.Millimeter).Document;

        var definition = Assert.Single(imported.HatchPatterns.Values, candidate => candidate.Name.StartsWith("DXF-", StringComparison.Ordinal));
        Assert.Equal([45.0, -45.0], definition.Lines.Select(line => line.Angle));
        Assert.Equal(2, imported.Styles.Values.OfType<CadHatchFillStyle>().Count(style => style.PatternId == definition.Id));
    }

    private static CadRegionContour Square(double x) => new([
        CadPlanarPrimitive.Line(new(x, 0), new(x + 20, 0)), CadPlanarPrimitive.Line(new(x + 20, 0), new(x + 20, 20)),
        CadPlanarPrimitive.Line(new(x + 20, 20), new(x, 20)), CadPlanarPrimitive.Line(new(x, 20), new(x, 0))]);
}
