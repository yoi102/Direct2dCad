using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>The desktop host behind export_svg and export_pdf: the options Export SVG and Export PDF use.</summary>
public sealed class ToolHostVectorExportTests
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    [Fact]
    public async Task VectorExportToolsWriteWhatExportSvgAndExportPdfWrite()
    {
        // The tools built their own options: OLE objects became empty frames, the loss report was dropped, and while
        // a block was being edited they wrote model space.
        using var context = new MainWindowTestContext();
        var draws = 0;
        context.OleDraw = request =>
        {
            Interlocked.Increment(ref draws);
            var stride = request.PixelWidth * 4;
            var pixels = new byte[stride * request.PixelHeight];
            for (var i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
            return new CadOleDrawData(request.PixelWidth, request.PixelHeight, stride, pixels);
        };
        var workspace = context.CreateToolWorkspace();
        var created = workspace.CreateDocument("Vector");
        var tab = (EditorTabViewModel)created.Host;
        var vm = tab.CadDocumentViewModel;
        var document = vm.CadEditor.Document;
        document.AddOleObject(CadRectD.FromXYWH(0, 0, 25.4, 12.7), [1, 2, 3]);
        var executor = new CadWorkspaceToolExecutor(workspace);
        var folder = Directory.CreateTempSubdirectory("d2cad-vector-");
        try
        {
            // The OLE server draws the object's content, so nothing is lost.
            var olePath = Path.Combine(folder.FullName, "ole.svg");
            var ole = await Run(executor, "export_svg", new { document_id = created.DocumentId, file_path = olePath });
            Assert.Single(XDocument.Load(olePath).Descendants(Svg + "image"));
            Assert.True(draws > 0);
            Assert.Empty(ole.GetProperty("losses").EnumerateObject());

            // While a block is being edited, both tools write the block as the commands do, and say so.
            var reference = (CadBlockReference)CadEntityTestCases.Add(document, TestEntityKind.Block);
            vm.EditBlockDefinition(reference.DefinitionBlockId);
            Assert.Equal(tab.ResolveExportSpace().OwnerBlockId, workspace.CreatePdfExportOptions(created.DocumentId).OwnerBlockId);
            var pdf = await Run(executor, "export_pdf",
                new { document_id = created.DocumentId, file_path = Path.Combine(folder.FullName, "block.pdf") });
            Assert.Equal("block_edit", pdf.GetProperty("space").GetString());
            Assert.Equal(reference.DefinitionBlockId.Value, pdf.GetProperty("block_id").GetInt64());
            var blockPath = Path.Combine(folder.FullName, "block.svg");
            var svg = await Run(executor, "export_svg", new { document_id = created.DocumentId, file_path = blockPath });
            Assert.Equal("block_edit", svg.GetProperty("space").GetString());
            var written = XDocument.Load(blockPath);
            var line = Assert.Single(written.Descendants(Svg + "line"));
            Assert.Equal("45", (string?)line.Attribute("x2")); // the block's 40-unit line plus the 5 mm margin
            Assert.Empty(written.Descendants(Svg + "image")); // the OLE object is in model space
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static async Task<JsonElement> Run(CadWorkspaceToolExecutor executor, string tool, object args)
    {
        var result = await executor.ExecuteAsync(new AiToolCall(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Serialize(args)), default);
        using var json = JsonDocument.Parse(result);
        Assert.True(json.RootElement.GetProperty("success").GetBoolean(), result);
        return json.RootElement.GetProperty("result").Clone();
    }
}
