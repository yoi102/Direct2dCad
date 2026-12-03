using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Export;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.Application.Tests;

/// <summary>export_svg, export_pdf and export_png: export_dxf's destination rules over the vector and raster exporters.</summary>
public sealed partial class HeadlessToolExecutionTests
{
    [Theory]
    [InlineData("export_svg", "<svg")]
    [InlineData("export_pdf", "%PDF")]
    public async Task VectorExportsWriteOnlyNewOrAuthorizedSeparateFiles(string tool, string header)
    {
        using var workspace = new HeadlessWorkspace();
        var source = workspace.CreateDocument("Exchange");
        var drawing = source.Session.CadEditor.Document;
        drawing.AddLine(default, new(100, 0));
        drawing.AddCircle(new(50, 50), 10);
        var executor = new CadWorkspaceToolExecutor(workspace);
        var history = source.Session.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();
        var folder = Directory.CreateTempSubdirectory("d2cad-export-");
        try
        {
            var extension = tool == "export_svg" ? ".svg" : ".pdf";
            var path = Path.Combine(folder.FullName, "drawing" + extension);
            var exported = (await Execute(executor, tool, new { file_path = path })).GetProperty("result");
            Assert.True(exported.GetProperty("exported").GetBoolean());
            Assert.Equal(path, exported.GetProperty("file_path").GetString());
            Assert.Equal(source.DocumentId, exported.GetProperty("document_id").GetString());
            Assert.Equal("model_space", exported.GetProperty("space").GetString());
            Assert.Empty(exported.GetProperty("losses").EnumerateObject());
            var written = File.ReadAllBytes(path);
            Assert.Contains(header, Encoding.ASCII.GetString(written, 0, Math.Min(written.Length, 200)));

            // An existing file is a conflict unless overwrite is explicit, and it is left untouched.
            drawing.AddLine(new(0, 10), new(100, 10));
            var conflict = await Execute(executor, tool, new { file_path = path }, success: false);
            Assert.Equal("file_conflict", conflict.GetProperty("code").GetString());
            Assert.Equal(written.Length, conflict.GetProperty("current_revision").GetProperty("length").GetInt64());
            var stale = await Execute(executor, tool, new { file_path = path, overwrite = true, expected_sha256 = new string('0', 64) }, success: false);
            Assert.Equal("file_conflict", stale.GetProperty("code").GetString());
            Assert.Equal(written, File.ReadAllBytes(path));
            var sha256 = Convert.ToHexString(SHA256.HashData(written));
            await Execute(executor, tool, new { file_path = path, overwrite = true, expected_sha256 = sha256 });
            Assert.NotEqual(written, File.ReadAllBytes(path));

            // The document's own file is never an export destination, even with overwrite, and paths must be absolute.
            var own = Path.Combine(folder.FullName, "own.d2cad");
            File.WriteAllText(own, "original");
            workspace.SetFilePath(source.DocumentId, own);
            var refused = await Execute(executor, tool, new { file_path = own, overwrite = true }, success: false);
            Assert.Contains("separate destination", refused.GetProperty("error").GetString());
            Assert.Equal("original", File.ReadAllText(own));
            await Execute(executor, tool, new { file_path = "relative" + extension }, success: false);
            await Execute(executor, tool, new { file_path = Path.Combine(folder.FullName, "x" + extension), expected_sha256 = sha256 }, success: false);

            // Exporting never edits the drawing.
            Assert.True(source.Session.CadEditor.DocumentCommands.UndoHistoryEquals(history));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task VectorExportsUseTheActiveLayout()
    {
        using var workspace = new HeadlessWorkspace();
        var source = workspace.CreateDocument("Sheets");
        var executor = new CadWorkspaceToolExecutor(workspace);
        var layoutId = (await Execute(executor, "create_layout", new { name = "Sheet" }))
            .GetProperty("result").GetProperty("result").GetProperty("layout_id").GetInt64();
        await Execute(executor, "activate_space", new { space = "paper", layout_id = layoutId });
        var folder = Directory.CreateTempSubdirectory("d2cad-export-");
        try
        {
            var exported = (await Execute(executor, "export_pdf", new { file_path = Path.Combine(folder.FullName, "sheet.pdf") })).GetProperty("result");
            Assert.Equal("layout", exported.GetProperty("space").GetString());
            Assert.Equal(layoutId, exported.GetProperty("layout_id").GetInt64());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("export_svg")]
    [InlineData("export_pdf")]
    public async Task VectorExportsReportWhatTheyCouldNotDraw(string tool)
    {
        // The export report was thrown away: the agent got exported=true while Export SVG/PDF showed a loss dialog.
        using var workspace = new HeadlessWorkspace();
        var source = workspace.CreateDocument("Losses");
        source.Session.CadEditor.Document.AddOleObject(CadRectD.FromXYWH(0, 0, 40, 20), [1, 2, 3]);
        var executor = new CadWorkspaceToolExecutor(workspace);
        var folder = Directory.CreateTempSubdirectory("d2cad-export-");
        try
        {
            var path = Path.Combine(folder.FullName, "drawing" + (tool == "export_svg" ? ".svg" : ".pdf"));
            var exported = (await Execute(executor, tool, new { file_path = path })).GetProperty("result");

            // A host without an OLE server exports the object as its frame, and says so as export_dxf reports losses.
            Assert.True(exported.GetProperty("exported").GetBoolean());
            var loss = Assert.Single(exported.GetProperty("losses").EnumerateObject());
            Assert.Equal(CadExportReport.OleObjectKey, loss.Name);
            Assert.Equal(1, loss.Value.GetInt32());
            Assert.True(File.Exists(path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("export_svg")]
    [InlineData("export_pdf")]
    public async Task VectorExportsDrawOleContentWithTheHostsRasterizer(string tool)
    {
        // Every OLE object became an empty frame: the tools never used the host's OLE server as Export SVG/PDF do.
        using var headless = new HeadlessWorkspace();
        var source = headless.CreateDocument("Ole");
        var ole = source.Session.CadEditor.Document.AddOleObject(CadRectD.FromXYWH(0, 0, 25.4, 12.7), [1, 2, 3]);
        var drawn = new List<EntityId>();
        var workspace = new OleServerWorkspace(headless, (oleObject, width, height) =>
        {
            drawn.Add(oleObject.Id);
            var pixels = new byte[width * height * 4];
            for (var i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
            return new CadExportRaster(width, height, width * 4, pixels);
        });
        var executor = new CadWorkspaceToolExecutor(workspace);
        var folder = Directory.CreateTempSubdirectory("d2cad-export-");
        try
        {
            var path = Path.Combine(folder.FullName, "drawing" + (tool == "export_svg" ? ".svg" : ".pdf"));
            var exported = (await Execute(executor, tool, new { file_path = path, document_id = source.DocumentId })).GetProperty("result");

            Assert.Equal(ole.Id, Assert.Single(drawn));
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
            Assert.Contains(tool == "export_svg" ? "<image" : "/Subtype /Image", text, StringComparison.Ordinal);
            Assert.Empty(exported.GetProperty("losses").EnumerateObject());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExportsWriteAndReportTheBlockBeingEdited()
    {
        // While a block was edited, export_svg and export_pdf wrote model space although Export SVG/PDF and export_png
        // write the block, and every export said space=model_space.
        using var workspace = new HeadlessWorkspace();
        var source = workspace.CreateDocument("Block edit");
        var drawing = source.Session.CadEditor.Document;
        drawing.AddLine(new(0, 0), new(1000, 0));
        var block = drawing.CreateBlockDefinition("Part", CadPointD.Origin);
        var circle = drawing.AddCircle(new(0, 0), 5);
        drawing.MoveEntityToBlock(circle.Id, block);
        workspace.PngHandler = (_, _, _) => Task.FromResult(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        var executor = new CadWorkspaceToolExecutor(workspace);
        await Execute(executor, "edit_block", new { block = "Part" });
        var folder = Directory.CreateTempSubdirectory("d2cad-export-");
        try
        {
            foreach (var (tool, extension) in new[] { ("export_svg", ".svg"), ("export_pdf", ".pdf"), ("export_png", ".png") })
            {
                var path = Path.Combine(folder.FullName, "block" + extension);
                var exported = (await Execute(executor, tool, new { file_path = path })).GetProperty("result");
                Assert.Equal("block_edit", exported.GetProperty("space").GetString());
                Assert.Equal(block.Value, exported.GetProperty("block_id").GetInt64());
                Assert.Equal("Part", exported.GetProperty("block_name").GetString());
                Assert.Equal(JsonValueKind.Null, exported.GetProperty("layout_id").ValueKind);
            }

            // The circle plus the margins, not the 1 m line of model space.
            var svg = XDocument.Load(Path.Combine(folder.FullName, "block.svg"));
            Assert.Empty(svg.Descendants(SvgNamespace + "line"));
            Assert.Equal("20mm", (string?)svg.Root!.Attribute("width"));
            Assert.Contains("/MediaBox [0 0 85.0394 85.0394]",
                Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(folder.FullName, "block.pdf"))), StringComparison.Ordinal);

            // Back in model space the exports write and report model space again.
            await Execute(executor, "exit_block_edit", new { });
            var model = (await Execute(executor, "export_svg", new { file_path = Path.Combine(folder.FullName, "model.svg") })).GetProperty("result");
            Assert.Equal("model_space", model.GetProperty("space").GetString());
            Assert.False(model.TryGetProperty("block_id", out _));
            Assert.Single(XDocument.Load(Path.Combine(folder.FullName, "model.svg")).Descendants(SvgNamespace + "line"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PngExportRendersThroughTheHostAndFollowsTheDestinationRules()
    {
        using var workspace = new HeadlessWorkspace();
        var source = workspace.CreateDocument("Raster");
        source.Session.CadEditor.Document.AddCircle(new(0, 0), 5);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var rendered = new List<(string Id, CadDocument Snapshot)>();
        workspace.PngHandler = (id, snapshot, _) =>
        {
            rendered.Add((id, snapshot));
            return Task.FromResult(png);
        };
        var executor = new CadWorkspaceToolExecutor(workspace);
        var folder = Directory.CreateTempSubdirectory("d2cad-export-");
        try
        {
            var path = Path.Combine(folder.FullName, "drawing.png");
            var exported = (await Execute(executor, "export_png", new { file_path = path })).GetProperty("result");
            Assert.True(exported.GetProperty("exported").GetBoolean());
            Assert.Equal(png, File.ReadAllBytes(path));
            var (id, snapshot) = Assert.Single(rendered);
            Assert.Equal(source.DocumentId, id);
            // The host renders an independent snapshot, not the live drawing.
            Assert.NotSame(source.Session.CadEditor.Document, snapshot);
            Assert.Single(snapshot.Entities.Values, entity => !entity.IsErased);

            var conflict = await Execute(executor, "export_png", new { file_path = path }, success: false);
            Assert.Equal("file_conflict", conflict.GetProperty("code").GetString());
            await Execute(executor, "export_png", new { file_path = path, overwrite = true });
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PngExportReportsNotAvailableInAHostWithoutARenderer()
    {
        using var workspace = new HeadlessWorkspace();
        workspace.CreateDocument("Raster");
        var executor = new CadWorkspaceToolExecutor(workspace);
        var folder = Directory.CreateTempSubdirectory("d2cad-export-");
        try
        {
            var path = Path.Combine(folder.FullName, "drawing.png");
            var refused = await Execute(executor, "export_png", new { file_path = path }, success: false);
            Assert.Equal("not_available", refused.GetProperty("code").GetString());
            Assert.Contains("not available in this host", refused.GetProperty("error").GetString());
            Assert.False(File.Exists(path));

            var capabilities = (await Execute(executor, "get_agent_capabilities", new { include_examples = false })).GetProperty("result");
            Assert.False(capabilities.GetProperty("host_capabilities").GetProperty("png_export").GetBoolean());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static readonly XNamespace SvgNamespace = "http://www.w3.org/2000/svg";

    /// <summary>A host with an OLE server: the default export options (the active space) plus its rasterizer.</summary>
    private sealed class OleServerWorkspace(HeadlessWorkspace inner, CadExportOleRasterizer rasterizer) : ICadToolWorkspace
    {
        public CadSvgExportOptions CreateSvgExportOptions(string documentId) =>
            ((ICadToolWorkspace)inner).CreateSvgExportOptions(documentId) with { OleRasterizer = rasterizer };
        public CadPdfExportOptions CreatePdfExportOptions(string documentId) =>
            ((ICadToolWorkspace)inner).CreatePdfExportOptions(documentId) with { OleRasterizer = rasterizer };
        public IReadOnlyList<CadToolWorkspaceDocument> GetDocuments() => inner.GetDocuments();
        public CadToolWorkspaceDocument? GetActiveDocument() => inner.GetActiveDocument();
        public CadToolWorkspaceDocument GetRequiredDocument(string documentId) => inner.GetRequiredDocument(documentId);
        public CadToolWorkspaceDocument CreateDocument(string? name) => inner.CreateDocument(name);
        public Task<CadToolWorkspaceDocument> OpenDocumentAsync(string filePath, CancellationToken token) => inner.OpenDocumentAsync(filePath, token);
        public bool ActivateDocument(string documentId) => inner.ActivateDocument(documentId);
        public bool RenameDocument(string documentId, string name) => inner.RenameDocument(documentId, name);
        public Task<bool> SaveDocumentAsync(string documentId, string? filePath, CancellationToken token) =>
            inner.SaveDocumentAsync(documentId, filePath, token);
        public Task<bool> CloseDocumentAsync(string documentId) => inner.CloseDocumentAsync(documentId);
    }
}
