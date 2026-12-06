using System.IO;
using System.Text.Json;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>The desktop host behind export_png and purge_unused: the Export PNG renderer and the Purge protection.</summary>
public sealed class ToolHostExportAndPurgeTests
{
    [Fact]
    public async Task ExportPngRendersLikeExportPngAndNeedsTheCaptureService()
    {
        using var context = new MainWindowTestContext();
        var folder = Directory.CreateTempSubdirectory("d2cad-png-");
        try
        {
            var bare = context.CreateToolWorkspace();
            Assert.False(bare.SupportsPngExport);
            var bareDocument = bare.CreateDocument("Bare");
            var path = Path.Combine(folder.FullName, "bare.png");
            var refused = await Run(new CadWorkspaceToolExecutor(bare), "export_png", new { document_id = bareDocument.DocumentId, file_path = path });
            Assert.Equal("not_available", refused.GetProperty("code").GetString());
            Assert.False(File.Exists(path));

            var capture = new RecordingCaptureService();
            var workspace = context.CreateToolWorkspace(capture);
            Assert.True(workspace.SupportsPngExport);
            var created = workspace.CreateDocument("Raster");
            var vm = ((EditorTabViewModel)created.Host).CadDocumentViewModel;
            vm.CadEditor.AddLine(CadPointD.Origin, new CadPointD(200, 100));
            path = Path.Combine(folder.FullName, "raster.png");

            var exported = await Run(new CadWorkspaceToolExecutor(workspace), "export_png", new { document_id = created.DocumentId, file_path = path });

            Assert.True(exported.GetProperty("success").GetBoolean(), exported.GetRawText());
            Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
            var request = Assert.Single(capture.Requests);
            // The Export PNG request: 2400 pixels on the long edge, no grips or grid, an independent snapshot.
            Assert.Equal(2400, request.Width);
            Assert.False(request.Options.DrawGripHandles);
            Assert.False(request.Options.DrawGrid);
            Assert.NotSame(vm.CadEditor.Document, request.Document);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PurgeUnusedKeepsWhatThePurgeCommandKeeps()
    {
        using var context = new MainWindowTestContext();
        var workspace = context.CreateToolWorkspace();
        var created = workspace.CreateDocument("Purge");
        var vm = ((EditorTabViewModel)created.Host).CadDocumentViewModel;
        var doc = vm.CadEditor.Document;
        var circleFill = doc.CreateSolidFillStyle("Next circle", CadColor.Red);
        var textStyle = doc.CreateTextStyle("Next text", "Arial", 2.5);
        var unusedFill = doc.CreateSolidFillStyle("Unused", CadColor.Blue);
        var drawingLayer = doc.CreateLayer("Drawing", CadColor.Green, new CadLineWeight(1));
        var unusedLayer = doc.CreateLayer("Unused", CadColor.Green, new CadLineWeight(1));
        vm.DrawingDefaults.CircleFill = new FillStyleChoice(
            new FillStyleOption(circleFill, "Next circle", FillStyleOptionKind.Solid), CadColor.Red);
        vm.DrawingDefaults.TextStyleId = textStyle;
        vm.DrawingLayerId = drawingLayer;

        var purged = await Run(new CadWorkspaceToolExecutor(workspace), "purge_unused", new { document_id = created.DocumentId, confirm = true });

        Assert.True(purged.GetProperty("success").GetBoolean(), purged.GetRawText());
        Assert.True(doc.Styles.ContainsKey(circleFill));
        Assert.True(doc.Styles.ContainsKey(textStyle));
        Assert.True(doc.Layers.ContainsKey(drawingLayer));
        Assert.False(doc.Styles.ContainsKey(unusedFill));
        Assert.False(doc.Layers.ContainsKey(unusedLayer));
    }

    [Theory]
    [InlineData("explode the block reference 12", "explode_entities")]
    [InlineData("分解这个多段线", "explode_entities")]
    [InlineData("purge unused layers and styles", "purge_unused")]
    [InlineData("清理未使用的图层", "purge_unused")]
    [InlineData("match properties from 12 onto 13 and 14", "match_properties")]
    [InlineData("export the drawing as svg", "export_svg")]
    [InlineData("导出PDF", "export_pdf")]
    [InlineData("export png of the sheet", "export_png")]
    public void TheAssistantFindsTheNewToolsByIntent(string prompt, string tool)
    {
        var selected = Direct2dCad.ViewModels.Agents.CadAgentToolSelector.Select(prompt, CadWorkspaceToolExecutor.ToolDefinitions);

        Assert.Contains(selected, definition => definition.Name == tool);
    }

    private static async Task<JsonElement> Run(CadWorkspaceToolExecutor executor, string tool, object args)
    {
        var result = await executor.ExecuteAsync(new AiToolCall(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Serialize(args)), default);
        using var json = JsonDocument.Parse(result);
        return json.RootElement.Clone();
    }

    private sealed class RecordingCaptureService : ICadViewCaptureService
    {
        public List<CadViewCaptureRequest> Requests { get; } = [];

        public Task<CadToolImage> CaptureAsync(CadViewCaptureRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new CadToolImage([1, 2, 3], "image/png", request.Width, request.Height));
        }
    }
}
