using System.Text.Json;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Mcp;
using Direct2dCad.Mcp.Stdio;

namespace Direct2dCad.Application.Tests;

public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public void ToolDocumentSessionBlockEditClearsActiveLayoutAndExitsWhenBlockCreationIsUndone()
    {
        var document = CadDocument.Create("SessionParity");
        var layoutId = document.CreateLayout("Sheet 1", 297, 210);
        using var session = new CadToolDocumentSession(document);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var blockId = session.CadEditor.CreateBlock([line.Id], "PartA", CadPointD.Origin, LayerId.Default).CreatedBlockId!.Value;

        session.ActivateLayout(layoutId);
        Assert.Equal(layoutId, session.ActiveLayoutId);
        session.EditBlockDefinition(blockId);

        Assert.Equal(blockId, session.EditingBlockId);
        Assert.Null(session.ActiveLayoutId);
        Assert.Null(session.ActiveLayoutViewportId);

        // Undoing block creation removes the block definition; session must exit block edit cleanly.
        session.CadEditor.Undo();
        Assert.Null(session.EditingBlockId);
        Assert.Equal(BlockId.ModelSpace, session.CadEditor.ActiveOwnerBlockId);
    }

    [Fact]
    public async Task SetGraphicStylePropertiesReportsAffectedEntitiesAndLayers()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("GraphicAffected").Session.CadEditor.Document;
        var styleId = document.CreateGraphicStyle("WallPen", CadColor.Red, new CadLineWeight(0.25), LineTypeId.Continuous);
        var layerId = document.CreateLayer("Walls", CadColor.White, CadLineWeight.Default, styleId);
        var line1 = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0), graphicStyleId: styleId);
        var line2 = document.AddLine(new CadPointD(0, 5), new CadPointD(10, 5), graphicStyleId: styleId);
        document.AddLine(new CadPointD(0, 10), new CadPointD(10, 10));

        var executor = new CadWorkspaceToolExecutor(workspace);
        var changed = DocumentResult(await Execute(executor, "set_graphic_style_properties", new
        {
            graphic_style = "WallPen",
            color = "#00FF00"
        }));

        Assert.True(changed.GetProperty("changed").GetBoolean());
        var affectedEntities = changed.GetProperty("affected_entity_ids").EnumerateArray().Select(x => x.GetInt64()).ToArray();
        var affectedLayers = changed.GetProperty("affected_layer_ids").EnumerateArray().Select(x => x.GetInt64()).ToArray();
        Assert.Equal(new[] { line1.Id.Value, line2.Id.Value }.Order().ToArray(), affectedEntities);
        Assert.Equal(new[] { layerId.Value }, affectedLayers);

        // No-op call returns changed=false and empty affected arrays.
        var unchanged = DocumentResult(await Execute(executor, "set_graphic_style_properties", new
        {
            graphic_style = "WallPen",
            color = "#00FF00"
        }));
        Assert.False(unchanged.GetProperty("changed").GetBoolean());
        Assert.Empty(unchanged.GetProperty("affected_entity_ids").EnumerateArray());
        Assert.Empty(unchanged.GetProperty("affected_layer_ids").EnumerateArray());
    }

    [Fact]
    public async Task FriendlyDistCommandSupportsRelativeSecondPoint()
    {
        using var workspace = new HeadlessWorkspace();
        workspace.CreateDocument("DistRelative");
        var service = new CadToolCommandLineService(workspace);

        var execution = await service.TryExecuteAsync("DIST 10,20 @30,40", CancellationToken.None);
        Assert.NotNull(execution);
        Assert.True(execution!.Success, execution.Message);
        Assert.Contains("Distance: 50 mm", execution.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void McpCliArgumentParsingSkipsOptionValues()
    {
        // "--mcp-stdio" passed as the value of --mcp-token must not trigger stdio mode.
        Assert.False(CadMcpStdioBridge.IsRequested(["--mcp-token", "--mcp-stdio"]));
        Assert.True(CadMcpStdioBridge.IsRequested(["--mcp-token", "secret", "--mcp-stdio"]));

        // "--no-launch" passed as the value of --mcp-token must not disable launch.
        var parsed = CadMcpStdioOptions.Parse(["--mcp-stdio", "--mcp-token", "--no-launch"]);
        Assert.True(parsed.Launch);
        Assert.Equal("--no-launch", parsed.AccessToken);

        // "--mcp" passed as the value of --mcp-token must not enable MCP port.
        Assert.Null(CadMcpServer.GetRequestedPort(["--mcp-token", "--mcp"]));
        Assert.Equal(5277, CadMcpServer.GetRequestedPort(["--mcp-token", "tok", "--mcp"]));
    }

    [Fact]
    public async Task McpStdioReportsUnauthorizedDuringToolCallWithoutAmbiguousExecutionClaim()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var workspace = new HeadlessWorkspace();
        workspace.CreateDocument("AuthRotation");
        using var uiContext = new McpUiContext();
        var server = await CadMcpServer.StartAsync(0, uiContext, workspace,
            accessToken: "token-v1", cancellationToken: timeout.Token);
        var port = server.Port;
        var launcher = new FakeLauncher();
        await using var bridge = await StdioBridge.StartAsync(
            Options(port, token: "token-v1", launch: false), launcher, timeout.Token);

        // First call succeeds and establishes a live client lease.
        var first = await bridge.Client.CallToolAsync("list_documents", cancellationToken: timeout.Token);
        Assert.False(first.IsError);

        // Rotate the desktop server on the same port with a new token; the active lease receives HTTP 401.
        await server.DisposeAsync();
        await using var rotated = await CadMcpServer.StartAsync(port, uiContext, workspace,
            accessToken: "token-v2", cancellationToken: timeout.Token);

        var second = await bridge.Client.CallToolAsync("list_documents", cancellationToken: timeout.Token);
        Assert.True(second.IsError);
        var message = Text(second);
        Assert.Contains("rejected the MCP access token", message, StringComparison.Ordinal);
        Assert.DoesNotContain("may or may not have completed", message, StringComparison.Ordinal);
    }
}
