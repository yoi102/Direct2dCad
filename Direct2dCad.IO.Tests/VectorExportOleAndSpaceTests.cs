using System.Xml.Linq;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Export;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// OLE objects in vector exports, the loss report, and which space (model space or the block being edited) is exported.
/// </summary>
public sealed class VectorExportOleAndSpaceTests
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    [Fact]
    public void OleObjectsWithoutDrawableContentAreExportedAsTheirFrameAndReported()
    {
        // They vanished from both exports without a word.
        var doc = CadDocument.Create("ole");
        doc.AddOleObject(CadRectD.FromXYWH(0, 0, 40, 20), [1, 2, 3]);

        using var svgStream = new MemoryStream();
        var svgReport = new CadSvgExporter().Export(doc, svgStream);
        svgStream.Position = 0;
        var frame = Assert.Single(XDocument.Load(svgStream).Descendants(Svg + "path"));
        Assert.Equal("M5 25L45 25L45 5L5 5L5 25Z", (string?)frame.Attribute("d"));
        Assert.Equal(1, svgReport.Losses[CadExportReport.OleObjectKey]);

        using var pdfStream = new MemoryStream();
        var pdfReport = new CadPdfExporter().Export(doc, pdfStream, new CadPdfExportOptions(CompressStreams: false));
        var content = new PdfTestFile(pdfStream.ToArray()).PageContents()[0];
        Assert.Contains(" l h S Q", content, StringComparison.Ordinal);
        Assert.Equal(1, pdfReport.Losses[CadExportReport.OleObjectKey]);
    }

    [Fact]
    public void OleObjectsAreExportedAsTheBitmapTheirServerDraws()
    {
        var doc = CadDocument.Create("ole");
        var ole = doc.AddOleObject(CadRectD.FromXYWH(0, 0, 25.4, 12.7), [1, 2, 3]);
        var requests = new List<(int Width, int Height)>();
        CadExportOleRasterizer rasterizer = (o, width, height) =>
        {
            Assert.Same(ole, o);
            requests.Add((width, height));
            var pixels = new byte[width * height * 4];
            for (var i = 0; i < pixels.Length; i += 4)
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)0, (byte)128, (byte)255, (byte)255);
            return new CadExportRaster(width, height, width * 4, pixels);
        };

        using var svgStream = new MemoryStream();
        var svgReport = new CadSvgExporter().Export(doc, svgStream, new CadSvgExportOptions { OleRasterizer = rasterizer });
        svgStream.Position = 0;
        Assert.Single(XDocument.Load(svgStream).Descendants(Svg + "image"));
        Assert.Empty(svgReport.Losses);
        Assert.Equal((200, 100), requests[0]); // 1 x 0.5 inch at 200 dpi

        using var pdfStream = new MemoryStream();
        var pdfReport = new CadPdfExporter().Export(doc, pdfStream, new CadPdfExportOptions { OleRasterizer = rasterizer });
        var pdf = new PdfTestFile(pdfStream.ToArray());
        var image = Assert.Single(pdf.ObjectIds, id => pdf.Body(id).Contains("/Subtype /Image", StringComparison.Ordinal));
        Assert.Contains("/Width 200 /Height 100", pdf.Body(image), StringComparison.Ordinal);
        Assert.DoesNotContain("/SMask", pdf.Body(image), StringComparison.Ordinal); // opaque
        Assert.Equal(new byte[] { 255, 128, 0 }, pdf.StreamData(image)[..3]);
        Assert.Empty(pdfReport.Losses);
    }

    [Fact]
    public void AFailingOleServerFallsBackToTheFrame()
    {
        var doc = CadDocument.Create("ole");
        doc.AddOleObject(CadRectD.FromXYWH(0, 0, 10, 10), [1]);
        CadExportOleRasterizer failing = (_, _, _) => throw new InvalidOperationException("server gone");

        using var stream = new MemoryStream();
        var report = new CadPdfExporter().Export(doc, stream, new CadPdfExportOptions { OleRasterizer = failing });
        Assert.Equal(1, report.Losses[CadExportReport.OleObjectKey]);
        new PdfTestFile(stream.ToArray());
    }

    [Fact]
    public void TheBlockBeingEditedIsExportedInsteadOfModelSpace()
    {
        // SVG and PDF exported model space while the PNG export showed the block being edited.
        var doc = CadDocument.Create("block-edit");
        doc.AddLine(new(0, 0), new(1000, 0));
        var block = doc.CreateBlockDefinition("Part", CadPointD.Origin);
        var circle = doc.AddCircle(new(0, 0), 5);
        doc.MoveEntityToBlock(circle.Id, block);

        using var svgStream = new MemoryStream();
        new CadSvgExporter().Export(doc, svgStream, new CadSvgExportOptions { OwnerBlockId = block });
        svgStream.Position = 0;
        var svg = XDocument.Load(svgStream);
        Assert.Empty(svg.Descendants(Svg + "line"));
        Assert.Single(svg.Descendants(Svg + "path"));
        Assert.Equal("20mm", (string?)svg.Root!.Attribute("width")); // the circle plus margins, not the 1 m line

        using var pdfStream = new MemoryStream();
        new CadPdfExporter().Export(doc, pdfStream, new CadPdfExportOptions(CompressStreams: false) { OwnerBlockId = block });
        Assert.Contains("/MediaBox [0 0 85.0394 85.0394]", new PdfTestFile(pdfStream.ToArray()).Text, StringComparison.Ordinal);
        Assert.Equal(CadRectD.FromLTRB(-5, -5, 5, 5), CadExportContent.ComputeBounds(doc, block));
    }

    [Fact]
    public void ExportBoundsLeaveFrozenAndHiddenLayersOut()
    {
        var doc = CadDocument.Create("bounds");
        doc.AddLine(new(0, 0), new(10, 10));
        var frozen = doc.CreateLayer("Frozen", CadColor.Red, new CadLineWeight(0.25));
        doc.AddLine(new(0, 0), new(500, 500), frozen);
        doc.GetLayer(frozen).SetFrozen(true);
        var hidden = doc.CreateLayer("Hidden", CadColor.Red, new CadLineWeight(0.25));
        doc.AddLine(new(0, 0), new(-500, -500), hidden);
        doc.GetLayer(hidden).SetVisible(false);

        Assert.Equal(CadRectD.FromLTRB(0, 0, 10, 10), CadExportContent.ComputeBounds(doc, BlockId.ModelSpace));
    }
}
