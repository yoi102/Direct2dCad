using System.Xml.Linq;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;
using Direct2dCad.Rendering;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>SVG, PDF and PNG export what the user is looking at, and leave out what the screen leaves out.</summary>
public sealed class ExportSpaceTests
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    [Fact]
    public void SvgAndPdfExportTheBlockBeingEditedLikePng()
    {
        // SVG and PDF exported model space (or the layout) while PNG exported the block being edited.
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        document.AddLine(new(0, 0), new(1000, 0));
        var reference = (CadBlockReference)CadEntityTestCases.Add(document, TestEntityKind.Block);
        vm.EditBlockDefinition(reference.DefinitionBlockId);

        var space = tab.ResolveExportSpace();
        Assert.Null(space.LayoutId);
        Assert.Equal(reference.DefinitionBlockId, space.OwnerBlockId);

        var svgOptions = EditorTabViewModel.CreateSvgExportOptions(space, null);
        var pdfOptions = EditorTabViewModel.CreatePdfExportOptions(space, null);
        Assert.Equal(reference.DefinitionBlockId, svgOptions.OwnerBlockId);
        Assert.Equal(reference.DefinitionBlockId, pdfOptions.OwnerBlockId);

        using var stream = new MemoryStream();
        new CadSvgExporter().Export(document, stream, svgOptions);
        stream.Position = 0;
        var line = Assert.Single(XDocument.Load(stream).Descendants(Svg + "line"));
        Assert.Equal("45", (string?)line.Attribute("x2")); // the block's 40-unit line plus the 5 mm margin, not the 1 m line
        var pngBounds = EditorTabViewModel.ComputePngExportBounds(document, space.LayoutId, space.OwnerBlockId);
        Assert.True(pngBounds.Width < 100);
    }

    [Fact]
    public void ALayoutBeingViewedIsExportedAsItsSheet()
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        var vm = context.Document;
        var layout = vm.CadEditor.Document.Layouts.Values.First();
        vm.ActivateLayout(layout.Id);

        var space = tab.ResolveExportSpace();
        Assert.Equal(layout.Id, space.LayoutId);
        var options = EditorTabViewModel.CreatePdfExportOptions(space, null);
        Assert.Equal(layout.Id, options.LayoutId);
        Assert.Equal(BlockId.ModelSpace, options.OwnerBlockId);
    }

    [Fact]
    public void PngBoundsLeaveFrozenLayersOut()
    {
        // A frozen layer far away shrank the drawing to a corner of the PNG.
        var document = CadDocument.Create("png");
        document.AddLine(new(0, 0), new(100, 100));
        var frozen = document.CreateLayer("Frozen", CadColor.Red, new CadLineWeight(0.25));
        document.AddLine(new(0, 0), new(100_000, 100_000), frozen);
        document.GetLayer(frozen).SetFrozen(true);

        var bounds = EditorTabViewModel.ComputePngExportBounds(document, null, BlockId.ModelSpace);
        Assert.Equal(CadRectD.FromLTRB(-5, -5, 105, 105), bounds);
    }

    [Fact]
    public void OleContentForVectorExportIsAssembledFromThePrintSizedTiles()
    {
        var requests = new List<CadOleRenderRequest>();
        CadOleRenderCallback draw = request =>
        {
            requests.Add(request);
            var stride = request.PixelWidth * 4 + 8; // padded rows
            var pixels = new byte[stride * request.PixelHeight];
            for (var y = 0; y < request.PixelHeight; y++)
            {
                for (var x = 0; x < request.PixelWidth; x++)
                {
                    pixels[y * stride + x * 4] = (byte)(request.RegionX / 1024);
                    pixels[y * stride + x * 4 + 1] = (byte)(request.RegionY / 1024);
                    pixels[y * stride + x * 4 + 3] = 255;
                }
            }
            return new CadOleRenderData(request.PixelWidth, request.PixelHeight, stride, pixels);
        };
        var document = CadDocument.Create("ole");
        var ole = document.AddOleObject(CadRectD.FromXYWH(0, 0, 10, 10), [1, 2]);

        var raster = EditorTabViewModel.CreateOleRasterizer(draw)!(ole, 1500, 1100);

        Assert.NotNull(raster);
        Assert.Equal(4, requests.Count);
        Assert.All(requests, r => Assert.Equal((1500, 1100), (r.FullPixelWidth, r.FullPixelHeight)));
        Assert.All(requests, r => Assert.Equal(ole.Id, r.RenderKey.EntityId));
        Assert.Equal((1500, 1100, 6000), (raster.PixelWidth, raster.PixelHeight, raster.Stride));
        Assert.Equal(1, raster.Pixels[1099 * 6000 + 1499 * 4]); // bottom-right tile: x 1024..1499
        Assert.Equal(1, raster.Pixels[1099 * 6000 + 1499 * 4 + 1]);
        Assert.Equal(0, raster.Pixels[0]);
        Assert.Null(EditorTabViewModel.CreateOleRasterizer(null));
        Assert.Null(EditorTabViewModel.CreateOleRasterizer(_ => null)!(ole, 10, 10));
    }
}
