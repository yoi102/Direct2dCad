using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Imaging;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.IO.Tests;

public sealed class VectorExportAndDxfFidelityTests
{
    [Fact]
    public async Task DxfImportResolvesFull256ColorAciPaletteWithoutSubstitutionWarning()
    {
        var entities =
            "0\nLINE\n8\n0\n62\n8\n10\n0\n20\n0\n30\n0\n11\n10\n21\n0\n31\n0\n" +
            "0\nLINE\n8\n0\n62\n30\n10\n0\n20\n5\n30\n0\n11\n10\n21\n5\n31\n0\n" +
            "0\nLINE\n8\n0\n62\n150\n10\n0\n20\n10\n30\n0\n11\n10\n21\n10\n31\n0\n" +
            "0\nLINE\n8\n0\n62\n250\n10\n0\n20\n15\n30\n0\n11\n10\n21\n15\n31\n0\n";

        var result = await ImportDxfAsync(WrapDxf(entities));
        Assert.Empty(result.Unsupported);

        var lines = result.Document.Entities.Values.OfType<CadLine>().OrderBy(l => l.Start.Y).ToArray();
        Assert.Equal(4, lines.Length);

        CadColor ColorOf(CadLine line) =>
            result.Document.GetStyle<CadGraphicStyle>(line.GraphicStyleId!.Value).StrokeColor;

        Assert.Equal(CadColor.FromRgb(0x80, 0x80, 0x80), ColorOf(lines[0])); // ACI 8 gray
        Assert.Equal(CadColor.FromRgb(0xFF, 0x7F, 0x00), ColorOf(lines[1])); // ACI 30 orange
        Assert.Equal(CadColor.FromRgb(0x00, 0x7F, 0xFF), ColorOf(lines[2])); // ACI 150 sky blue
        Assert.Equal(CadColor.FromRgb(0x33, 0x33, 0x33), ColorOf(lines[3])); // ACI 250 dark gray
    }

    [Fact]
    public async Task DxfImportReadsAlignedTextAndStripsMTextFormatting()
    {
        var entities =
            "0\nTEXT\n8\n0\n10\n0\n20\n0\n30\n0\n11\n20\n21\n10\n31\n0\n40\n4\n72\n1\n73\n2\n1\nCENTERED\n" +
            "0\nMTEXT\n8\n0\n10\n50\n20\n20\n30\n0\n40\n3\n71\n1\n11\n0\n21\n1\n31\n0\n" +
            "3\n{\\fArial|b1;Line 1}\\P\n" +
            "1\n{\\C1;\\H2.5;Line\\~2 \\S1^2;}\n";

        var result = await ImportDxfAsync(WrapDxf(entities));
        Assert.Equal(2, result.Imported);
        Assert.DoesNotContain("MTEXT", result.Unsupported.Keys);
        Assert.DoesNotContain("TEXT alignment/shape", result.Unsupported.Keys);

        var texts = result.Document.Entities.Values.OfType<CadText>().OrderBy(t => t.Position.X).ToArray();
        Assert.Equal(2, texts.Length);
        Assert.Equal("CENTERED", texts[0].Text);
        Assert.True(texts[0].Position.X < 20); // shifted left for center alignment
        Assert.Equal("Line 1\nLine 2 1/2", texts[1].Text);
        Assert.Equal(Math.PI * 0.5, texts[1].RotationRadians, 6);
    }

    [Fact]
    public async Task DxfImportReadsStandalonePatternedAndSolidHatchEntities()
    {
        var solidHatch =
            "0\nHATCH\n8\n0\n420\n255\n440\n33554496\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n" +
            "2\nSOLID\n70\n1\n71\n0\n91\n1\n92\n2\n72\n0\n73\n1\n93\n4\n" +
            "10\n0\n20\n0\n10\n10\n20\n0\n10\n10\n20\n5\n10\n0\n20\n5\n97\n0\n75\n0\n76\n1\n98\n0\n";

        var patternedHatch =
            "0\nHATCH\n8\n0\n62\n3\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n" +
            "2\nANSI37\n70\n0\n71\n0\n91\n1\n92\n0\n93\n4\n" +
            "72\n1\n10\n20\n20\n0\n11\n30\n21\n0\n" +
            "72\n1\n10\n30\n20\n0\n11\n30\n21\n10\n" +
            "72\n1\n10\n30\n20\n10\n11\n20\n21\n10\n" +
            "72\n1\n10\n20\n20\n10\n11\n20\n21\n0\n" +
            "97\n0\n75\n0\n76\n1\n52\n30\n41\n2.5\n98\n0\n";

        var result = await ImportDxfAsync(WrapDxf(solidHatch + patternedHatch));
        Assert.Empty(result.Unsupported);

        var regions = result.Document.Entities.Values.OfType<CadRegion>().OrderBy(r => r.Bounds.MinX).ToArray();
        Assert.Equal(2, regions.Length);
        Assert.Equal(50.0, regions[0].Area, 6);
        var solidStyle = Assert.IsType<CadGradientFillStyle>(result.Document.Styles[regions[0].FillStyleId!.Value]);
        Assert.True(solidStyle.IsSolid);
        Assert.Equal(CadColor.FromArgb(64, 0, 0, 255), solidStyle.Stops[0].Color); // 0x02000040: the low byte is the opacity

        Assert.Equal(100.0, regions[1].Area, 6);
        var hatchStyle = Assert.IsType<CadHatchFillStyle>(result.Document.Styles[regions[1].FillStyleId!.Value]);
        Assert.Equal(2.5, hatchStyle.HatchScale, 6);
        Assert.Equal(Math.PI / 6.0, hatchStyle.HatchAngle, 6);
        Assert.Equal(CadColor.Green, hatchStyle.ForegroundColor);
    }

    [Fact]
    public void SvgExporterProducesValidXmlForModelAndPaperSpaceWithBlocksRegionsAndDimensions()
    {
        var doc = CreateRichDocument(out var layoutId);
        var exporter = new CadSvgExporter();

        using var modelStream = new MemoryStream();
        exporter.Export(doc, modelStream);
        modelStream.Position = 0;
        var svg = XDocument.Load(modelStream);
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Equal(ns + "svg", svg.Root!.Name);
        Assert.EndsWith("mm", (string)svg.Root.Attribute("width")!);
        Assert.EndsWith("mm", (string)svg.Root.Attribute("height")!);
        Assert.NotEmpty(svg.Descendants(ns + "line"));
        Assert.NotEmpty(svg.Descendants(ns + "path"));
        Assert.Contains(svg.Descendants(ns + "text"), t => t.Value.Contains("Bracket A", StringComparison.Ordinal));
        Assert.Contains(svg.Descendants(ns + "path"), p => (string?)p.Attribute("fill-rule") == "evenodd");
        Assert.Contains(svg.Descendants(ns + "g"), g => (string?)g.Attribute("data-layer") == "Geometry");

        using var layoutStream = new MemoryStream();
        exporter.Export(doc, layoutStream, new CadSvgExportOptions(LayoutId: layoutId));
        layoutStream.Position = 0;
        var layoutSvg = XDocument.Load(layoutStream);
        Assert.Equal("297mm", (string)layoutSvg.Root!.Attribute("width")!);
        Assert.Equal("210mm", (string)layoutSvg.Root.Attribute("height")!);
        Assert.NotEmpty(layoutSvg.Descendants(ns + "clipPath"));
    }

    [Fact]
    public void PdfExporterProducesStructurallyValidSingleAndMultiLayoutVectorPdfs()
    {
        var doc = CreateRichDocument(out var layoutId);
        doc.CreateLayout("Sheet 2", 420, 297);
        var exporter = new CadPdfExporter();

        using var singleStream = new MemoryStream();
        exporter.Export(doc, singleStream, new CadPdfExportOptions(LayoutId: layoutId, CompressStreams: false));
        var pdfText = Encoding.Latin1.GetString(singleStream.ToArray());
        Assert.StartsWith("%PDF-1.4\n", pdfText);
        Assert.EndsWith("%%EOF\n", pdfText);
        Assert.Contains("/MediaBox [0 0 841.8898 595.2756]", pdfText); // exact A4 landscape mm -> pt
        Assert.Contains(" W n\n", pdfText); // clipped layout viewport
        Assert.Contains("B* Q\n", pdfText); // even-odd region fill
        Assert.Contains("(Bracket A) Tj", pdfText);

        // Verify xref table points to actual object headers
        var xrefIndex = pdfText.LastIndexOf("startxref\n", StringComparison.Ordinal);
        Assert.True(xrefIndex > 0);
        var xrefOffset = long.Parse(pdfText[(xrefIndex + "startxref\n".Length)..].Split('\n')[0]);
        Assert.Equal("xref", pdfText.Substring((int)xrefOffset, 4));

        // Multi-layout export
        using var multiStream = new MemoryStream();
        exporter.Export(doc, multiStream, new CadPdfExportOptions(ExportAllLayouts: true, CompressStreams: true));
        var multiText = Encoding.Latin1.GetString(multiStream.ToArray());
        Assert.Contains($"/Count {doc.Layouts.Count}", multiText);
        Assert.Contains("/Filter /FlateDecode", multiText);
    }

    [Fact]
    public void PngWriterEncodesValidPngWithAccurateUnpremultipliedRgbaPixels()
    {
        const int width = 4;
        const int height = 3;
        const int stride = width * 4;
        var pixels = new byte[height * stride];
        // Pixel (0, 0): opaque red in BGRA -> B=0, G=0, R=255, A=255
        pixels[0] = 0;
        pixels[1] = 0;
        pixels[2] = 255;
        pixels[3] = 255;
        // Pixel (1, 0): 50% green premultiplied -> B=0, G=128, R=0, A=128 -> unpremultiplied G=255, A=128
        pixels[4] = 0;
        pixels[5] = 128;
        pixels[6] = 0;
        pixels[7] = 128;

        var png = CadPngWriter.EncodeBgra32(pixels, width, height, stride, premultipliedAlpha: true);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        // Verify IHDR
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(width, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(height, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        Assert.Equal(8, png[24]);
        Assert.Equal(6, png[25]);

        // Decode IDAT zlib payload and undo Sub filter to verify exact pixel values
        var idatLen = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33, 4));
        Assert.Equal("IDAT", Encoding.ASCII.GetString(png, 37, 4));
        using var zlib = new ZLibStream(new MemoryStream(png, 41, idatLen), CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        zlib.CopyTo(decoded);
        var rows = decoded.ToArray();
        Assert.Equal(height * (stride + 1), rows.Length);

        // Row 0 starts with filter byte 1 (Sub), followed by pixel 0 (R,G,B,A) and pixel 1 delta
        Assert.Equal(1, rows[0]);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, rows[1..5]);
        var p1r = unchecked((byte)(rows[5] + rows[1]));
        var p1g = unchecked((byte)(rows[6] + rows[2]));
        var p1b = unchecked((byte)(rows[7] + rows[3]));
        var p1a = unchecked((byte)(rows[8] + rows[4]));
        Assert.Equal(new byte[] { 0, 255, 0, 128 }, new[] { p1r, p1g, p1b, p1a });

        // Verify trailing IEND chunk
        var iendStart = 41 + idatLen + 4;
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(iendStart, 4)));
        Assert.Equal("IEND", Encoding.ASCII.GetString(png, iendStart + 4, 4));
    }

    private static CadDocument CreateRichDocument(out LayoutId layoutId)
    {
        var doc = CadDocument.Create("export-rich");
        var geomLayer = doc.CreateLayer("Geometry", CadColor.FromRgb(20, 40, 200), new CadLineWeight(0.35));
        doc.AddLine(new(0, 0), new(80, 0), geomLayer);
        doc.AddCircle(new(40, 20), 10, geomLayer);
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 80, 40), cornerRadiusX: 3, cornerRadiusY: 3, layerId: geomLayer);
        doc.AddSpline([new(0, 45), new(25, 60), new(55, 35), new(80, 50)], closed: false, layerId: geomLayer);

        var pattern = doc.CreateHatchPattern("Diag", CadHatchPatternLines.Diagonal45(4));
        var hatchStyle = doc.CreateHatchFillStyle("DiagFill", pattern, CadColor.FromArgb(180, 200, 60, 20));
        var solidStyle = doc.CreateSolidFillStyle("SolidBlue", CadColor.FromArgb(128, 30, 140, 240));
        var outer = new CadRegionContour([CadPlanarPrimitive.Arc(new(110, 20), 15, 0, Math.PI * 2)]);
        var hole = new CadRegionContour([CadPlanarPrimitive.Arc(new(110, 20), 6, 0, -Math.PI * 2)]);
        doc.AddRegion([outer, hole], geomLayer, fillStyleId: solidStyle);
        doc.AddCircle(new(110, 55), 8, geomLayer, fillStyleId: hatchStyle);

        doc.AddText("Bracket A", new(5, 5), 4, layerId: geomLayer);
        doc.AddShapeText("SHP", new(5, 15), 3, layerId: geomLayer);
        doc.AddDimension(new CadDimensionDefinition(
            CadDimensionKind.LinearX,
            [new CadDimensionAnchor(new(0, 0)), new CadDimensionAnchor(new(80, 0))],
            new CadPointD(40, -10),
            CadDimensionStyles.Get("ISO", doc.DocumentSettings.Unit)), geomLayer);

        var blockId = doc.CreateBlockDefinition("Bolt", CadPointD.Origin);
        var bLine = doc.AddLine(new(-2, 0), new(2, 0));
        bLine.SetColorSource(CadColorSource.ByBlock);
        doc.MoveEntityToBlock(bLine.Id, blockId);
        var refStyle = doc.CreateGraphicStyle("RedBlock", CadColor.Red, new CadLineWeight(0.25), LineTypeId.Continuous);
        var blockRef = doc.AddBlockReference(blockId, new(40, 20), geomLayer, graphicStyleId: refStyle);
        blockRef.SetColorSource(CadColorSource.Explicit);

        var layout = doc.Layouts.Values.First();
        layout.SetPaper(297, 210, 10, 10, 10, 10);
        doc.AddLayoutViewport(layout.Id, CadRectD.FromXYWH(15, 15, 267, 180), new CadPointD(60, 25), 1.5);
        layoutId = layout.Id;
        return doc;
    }

    private static string WrapDxf(string entities) =>
        "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
        $"0\nSECTION\n2\nENTITIES\n{entities}0\nENDSEC\n0\nEOF\n";

    private static async Task<CadDxfResult> ImportDxfAsync(string dxf)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path, dxf);
        try { return await new CadDxfStorage().ImportAsync(path); }
        finally { File.Delete(path); }
    }
}
