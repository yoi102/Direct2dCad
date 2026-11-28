using Direct2dCad.Mcp;
using ModelContextProtocol.Protocol;

namespace Direct2dCad.Application.Tests;

public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public async Task McpShutdownAnswersCallsItDropsInsteadOfLeavingThemPending()
    {
        // Stopping the server cancelled the running and the queued call; a cancelled request got no reply, so a
        // client waited for one until its own timeout. Both now get an error result saying the server stopped.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Shutdown answers");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiExited = false;
        workspace.CaptureHandler = async (_, _, token) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Shutdown capture resumed.");
            }
            catch (OperationCanceledException)
            {
                // Verify linked CTS is not disposed prematurely while the UI handler unwinds.
                _ = token.WaitHandle;
                await Task.Delay(50);
                uiExited = true;
                throw;
            }
        };
        using var ui = new McpUiContext();
        await using var server = await CadMcpServer.StartAsync(0, ui, workspace, cancellationToken: timeout.Token);
        var queuedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnToolCallQueued = name =>
        {
            if (name == "add_line")
                queuedEntered.TrySetResult();
        };
        await using var client = await ConnectMcpAsync(server.Endpoint, "2026-07-28", timeout.Token);
        var capture = client.CallToolAsync("capture_view", cancellationToken: timeout.Token).AsTask();
        await started.Task.WaitAsync(timeout.Token);
        var queued = client.CallToolAsync("add_line", LineArguments(), cancellationToken: timeout.Token).AsTask();
        await queuedEntered.Task.WaitAsync(timeout.Token);

        await server.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        Assert.True(uiExited);

        var captureResult = await capture.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);
        Assert.True(captureResult.IsError);
        var captureText = Assert.IsType<TextContentBlock>(Assert.Single(captureResult.Content)).Text;
        Assert.Contains("stopping", captureText);
        Assert.Contains("may or may not have completed", captureText);

        var queuedResult = await queued.WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);
        Assert.True(queuedResult.IsError);
        var queuedText = Assert.IsType<TextContentBlock>(Assert.Single(queuedResult.Content)).Text;
        Assert.Contains("stopping", queuedText);
        Assert.Contains("was not started", queuedText);
        Assert.Empty(document.Session.CadEditor.Document.Entities);
    }
}
