using System.Security.Cryptography;
using System.Text;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db.Cad;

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
}
