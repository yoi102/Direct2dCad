using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Codex.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Fact]
    public async Task RunAsync_NormalizesNullAndStringToolArgumentsWithoutDoubleQuoting()
    {
        var receivedArgs = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-args" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-args" } });
                    transport.Send(new
                    {
                        id = 501,
                        method = "item/tool/call",
                        @params = new
                        {
                            threadId = "thread-args",
                            turnId = "turn-args",
                            @namespace = "direct2dcad",
                            tool = "get_document_summary",
                            callId = "call-null",
                            arguments = (object?)null
                        }
                    });
                    transport.Send(new
                    {
                        id = 502,
                        method = "item/tool/call",
                        @params = new
                        {
                            threadId = "thread-args",
                            turnId = "turn-args",
                            @namespace = "direct2dcad",
                            tool = "add_line",
                            callId = "call-string",
                            arguments = "{\"x1\":1,\"y1\":2}"
                        }
                    });
                    break;
            }

            return Task.CompletedTask;
        };

        var replies = 0;
        server.ResponseHandler = (_, _, transport) =>
        {
            if (Interlocked.Increment(ref replies) == 2)
            {
                transport.Send(new
                {
                    method = "turn/completed",
                    @params = new { turn = new { status = "completed" } }
                });
            }
            return Task.CompletedTask;
        };

        using var client = server.CreateClient();
        var toolset = new StubToolset((call, _) =>
        {
            receivedArgs[call.Id] = call.ArgumentsJson;
            return Task.FromResult("""{"success":true}""");
        });

        await client.RunAsync(new CodexAgentRunRequest(
            "run tools",
            string.Empty,
            CreateOptions(),
            toolset));

        Assert.Equal("{}", receivedArgs["call-null"]);
        Assert.Equal("{\"x1\":1,\"y1\":2}", receivedArgs["call-string"]);
    }

    private sealed class StubToolset(Func<AiToolCall, CancellationToken, Task<string>> execute) : IAgentToolset
    {
        public IReadOnlyList<AiToolDefinition> ToolDefinitions => [];
        public IReadOnlyList<AiToolDefinition> SelectTools(string prompt, bool includeImages) => ToolDefinitions;
        public Task<string> ExecuteAsync(AiToolCall call, CancellationToken cancellationToken) => execute(call, cancellationToken);
    }
}
