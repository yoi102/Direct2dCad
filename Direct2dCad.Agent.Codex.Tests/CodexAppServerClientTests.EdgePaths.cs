using System.Text.Json;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Codex.Tests;

// Error and edge paths of the app-server client and its process transport: malformed replies,
// transport failures, unsolicited requests, input budgeting and caller synchronization contexts.
public sealed partial class CodexAppServerClientTests
{
    private static readonly TimeSpan EdgeTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task DefaultClient_ReportsMissingExecutableWithoutStartingAProcess()
    {
        using var client = new CodexAppServerClient();
        var missingPath = Path.Combine(Path.GetTempPath(), $"direct2dcad-missing-codex-{Guid.NewGuid():N}.exe");

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => client.GetModelsAsync(CreateOptions() with { ExecutablePath = missingPath }));
    }

    [Fact]
    public async Task RunAsync_FailsWhenThreadStartOmitsThreadId()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            transport.Reply(id, method == "thread/start" ? new { thread = new { } } : new { });
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(
            new CodexAgentRunRequest("inspect", string.Empty, CreateOptions(), null)));

        Assert.Contains("did not return a thread id", exception.Message);
        Assert.DoesNotContain(server.Messages, message => GetMethod(message) == "turn/start");
    }

    [Fact]
    public async Task RunAsync_ClosesConnectionWhenTurnStartOmitsTurnId()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-no-turn" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { status = "inProgress" } });
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(
            new CodexAgentRunRequest("inspect", string.Empty, CreateOptions(), null)));

        Assert.Contains("did not return a turn id", exception.Message);
        // A turn that was sent but cannot be addressed by id can only be stopped by dropping the connection.
        Assert.True(server.Transport.IsDisposed);
        Assert.DoesNotContain(server.Messages, message => GetMethod(message) == "turn/interrupt");
    }

    [Fact]
    public async Task RunAsync_RejectsImagesThatCannotFitTheTurnBudget()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = CompleteEveryTurn("thread-images");
        using var client = server.CreateClient();
        var images = Enumerable.Range(0, 128)
            .Select(_ => AiChatContentPart.Image("data:image/png;base64,AA=="))
            .ToArray();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(
            new CodexAgentRunRequest("describe", string.Empty, CreateOptions(), null, images)));

        Assert.Contains("image input cannot fit", exception.Message);
        Assert.DoesNotContain(server.Messages, message => GetMethod(message) == "turn/start");
    }

    [Fact]
    public async Task RunAsync_GivesLaterAttachmentsNothingOnceTheBudgetIsSpent()
    {
        using var server = new FakeAppServer();
        JsonElement? turnInput = null;
        server.RequestHandler = CompleteEveryTurn("thread-budget", (method, parameters) =>
        {
            if (method == "turn/start")
                turnInput = parameters.GetProperty("input").Clone();
        });
        using var client = server.CreateClient();
        var events = new List<AgentRunEvent>();

        await client.RunAsync(
            new CodexAgentRunRequest(
                "summarize",
                string.Empty,
                CreateOptions(),
                null,
                [
                    AiChatContentPart.FileText("big.txt", "text/plain", new string('a', 600_000)),
                    AiChatContentPart.FileText("small.txt", "text/plain", "tail notes"),
                    new AiChatContentPart(AiChatContentPartType.Text, Text: string.Empty, FileName: "empty.txt")
                ]),
            agentEvent =>
            {
                events.Add(agentEvent);
                return ValueTask.CompletedTask;
            });

        Assert.NotNull(turnInput);
        var input = turnInput.Value;
        Assert.Equal("summarize", input[0].GetProperty("text").GetString());
        Assert.Contains("[content truncated to fit the model context window]", input[1].GetProperty("text").GetString());
        Assert.Equal(string.Empty, input[2].GetProperty("text").GetString());
        Assert.Equal(string.Empty, input[3].GetProperty("text").GetString());
        Assert.Contains(events, item => item.Kind == AgentRunEventKind.ContextReduced);
    }

    [Theory]
    [InlineData("none", "none")]
    [InlineData("Minimal", "minimal")]
    [InlineData(" LOW ", "low")]
    [InlineData("high", "high")]
    [InlineData("XHigh", "xhigh")]
    [InlineData("unknown", "medium")]
    public async Task RunAsync_NormalizesReasoningEffort(string configured, string expected)
    {
        using var server = new FakeAppServer();
        string? effort = null;
        server.RequestHandler = CompleteEveryTurn("thread-effort", (method, parameters) =>
        {
            if (method == "turn/start")
                effort = parameters.GetProperty("effort").GetString();
        });
        using var client = server.CreateClient();

        await client.RunAsync(new CodexAgentRunRequest(
            "inspect", string.Empty, CreateOptions() with { ReasoningEffort = configured }, null));

        Assert.Equal(expected, effort);
    }

    [Fact]
    public async Task RunAsync_ReusesThreadForTheSameReadOnlyToolCatalog()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = CompleteEveryTurn("thread-catalog");
        using var client = server.CreateClient();
        var toolset = new ReadOnlyCatalogToolset();

        await client.RunAsync(new CodexAgentRunRequest("first", string.Empty, CreateOptions(), toolset));
        await client.RunAsync(new CodexAgentRunRequest("second", string.Empty, CreateOptions(), toolset));

        var threadStart = Assert.Single(server.Messages, message => GetMethod(message) == "thread/start");
        Assert.Equal(
            "close_document",
            threadStart.GetProperty("params").GetProperty("dynamicTools")[0].GetProperty("name").GetString());
        Assert.Equal(2, server.Messages.Count(message => GetMethod(message) == "turn/start"));
    }

    [Fact]
    public async Task ResetConversationAsync_RefusesWhileATurnIsRunning()
    {
        using var server = new FakeAppServer();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-busy" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-busy" } });
                    turnStarted.TrySetResult();
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();
        using var cancellation = new CancellationTokenSource();

        var run = client.RunAsync(
            new CodexAgentRunRequest("wait", string.Empty, CreateOptions(), null),
            cancellationToken: cancellation.Token);
        await turnStarted.Task.WaitAsync(EdgeTimeout);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResetConversationAsync());
        Assert.Contains("while a Codex turn is running", exception.Message);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run).WaitAsync(EdgeTimeout);
        Assert.DoesNotContain(server.Messages, message => GetMethod(message) == "thread/unsubscribe");
    }

    [Fact]
    public async Task RunAsync_ClosesConnectionWhenInterruptIsRejected()
    {
        using var server = new FakeAppServer();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-interrupt" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-interrupt" } });
                    turnStarted.TrySetResult();
                    break;
                case "turn/interrupt":
                    transport.ReplyError(id, -32600, "turn is not interruptible");
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();
        using var cancellation = new CancellationTokenSource();

        var run = client.RunAsync(
            new CodexAgentRunRequest("wait", string.Empty, CreateOptions(), null),
            cancellationToken: cancellation.Token);
        await turnStarted.Task.WaitAsync(EdgeTimeout);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run).WaitAsync(EdgeTimeout);
        Assert.Contains(server.Messages, message => GetMethod(message) == "turn/interrupt");
        // The remote turn may still be running, so the connection that owns it is dropped.
        Assert.True(server.Transport.IsDisposed);
    }

    [Fact]
    public async Task GetModelsAsync_ClosesConnectionWhenAWriteFails()
    {
        using var server = new FakeAppServer();
        server.Transport.WriteFailure = message =>
            GetMethod(message) == "initialize" ? new IOException("The pipe is being closed.") : null;
        using var client = server.CreateClient();

        var exception = await Assert.ThrowsAsync<IOException>(() => client.GetModelsAsync(CreateOptions()));

        Assert.Contains("pipe is being closed", exception.Message);
        Assert.True(server.Transport.IsDisposed);
    }

    [Fact]
    public async Task RunAsync_FailsTheTurnWhenTheServerClosesItsOutput()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-closed" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-closed" } });
                    transport.Send(new
                    {
                        method = "item/completed",
                        @params = new { item = new { type = "agentMessage", text = "working on it" } }
                    });
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        // The output is closed only once the turn is running, so the failure reaches the turn itself.
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(
            new CodexAgentRunRequest("inspect", string.Empty, CreateOptions(), null),
            agentEvent =>
            {
                if (agentEvent.Kind == AgentRunEventKind.AssistantMessage)
                    server.Transport.Dispose();
                return ValueTask.CompletedTask;
            })).WaitAsync(EdgeTimeout);

        Assert.Contains("closed its output stream", exception.Message);
    }

    [Fact]
    public async Task GetModelsAsync_AnswersToolCallsOutsideATurnWithAFailure()
    {
        using var server = new FakeAppServer();
        var toolReply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RequestHandler = (method, id, _, transport) =>
        {
            if (method == "model/list")
            {
                transport.Send(new
                {
                    id = 950,
                    method = "item/tool/call",
                    @params = new { @namespace = "direct2dcad", tool = "inspect", callId = "call-stray" }
                });
                transport.Reply(id, new { data = new[] { new { id = "gpt-5.3-codex" } } });
            }
            else
            {
                transport.Reply(id, new { });
            }
            return Task.CompletedTask;
        };
        server.ResponseHandler = (id, response, _) =>
        {
            if (id == 950)
                toolReply.TrySetResult(response.Clone());
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        Assert.Equal(["gpt-5.3-codex"], await client.GetModelsAsync(CreateOptions()));

        var result = (await toolReply.Task.WaitAsync(EdgeTimeout)).GetProperty("result");
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Contains("No active CAD turn", result.GetProperty("contentItems")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task RunAsync_AnswersToolCallWithoutParametersWithAFailure()
    {
        using var server = new FakeAppServer();
        string? replyText = null;
        bool? replySuccess = null;
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-noparams" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-noparams" } });
                    transport.Send(new { id = 951, method = "item/tool/call" });
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
        server.ResponseHandler = (id, response, transport) =>
        {
            if (id != 951)
                return Task.CompletedTask;
            var result = response.GetProperty("result");
            replySuccess = result.GetProperty("success").GetBoolean();
            replyText = result.GetProperty("contentItems")[0].GetProperty("text").GetString();
            transport.Send(new { method = "turn/completed", @params = new { turn = new { status = "completed" } } });
            return Task.CompletedTask;
        };
        var toolset = new FakeToolset();
        using var client = server.CreateClient();

        await client.RunAsync(new CodexAgentRunRequest("inspect", string.Empty, CreateOptions(), toolset))
            .WaitAsync(EdgeTimeout);

        Assert.False(replySuccess);
        Assert.Contains("Missing tool call parameters", replyText);
        Assert.Equal(0, toolset.ExecutionCount);
    }

    [Fact]
    public async Task RunAsync_MarksNonJsonToolResultAsUnsuccessful()
    {
        using var server = new FakeAppServer();
        string? replyText = null;
        bool? replySuccess = null;
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-text" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-text" } });
                    transport.Send(new
                    {
                        id = 952,
                        method = "item/tool/call",
                        @params = new
                        {
                            threadId = "thread-text",
                            turnId = "turn-text",
                            @namespace = "direct2dcad",
                            tool = "get_document_summary",
                            callId = "call-text"
                        }
                    });
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
        server.ResponseHandler = (id, response, transport) =>
        {
            if (id != 952)
                return Task.CompletedTask;
            var result = response.GetProperty("result");
            replySuccess = result.GetProperty("success").GetBoolean();
            replyText = result.GetProperty("contentItems")[0].GetProperty("text").GetString();
            transport.Send(new { method = "turn/completed", @params = new { turn = new { status = "completed" } } });
            return Task.CompletedTask;
        };
        var toolset = new StubToolset((_, _) => Task.FromResult("summary unavailable"));
        using var client = server.CreateClient();

        await client.RunAsync(new CodexAgentRunRequest("summarize", string.Empty, CreateOptions(), toolset))
            .WaitAsync(EdgeTimeout);

        Assert.Equal("summary unavailable", replyText);
        Assert.False(replySuccess);
    }

    [Fact]
    public async Task RunAsync_PostsEventsToTheCallersSynchronizationContext()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-context" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-context" } });
                    transport.Send(new
                    {
                        method = "item/completed",
                        @params = new { item = new { type = "agentMessage", text = "posted" } }
                    });
                    transport.Send(new { method = "turn/completed", @params = new { turn = new { status = "completed" } } });
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();
        var context = new CountingSynchronizationContext();
        var events = new List<AgentRunEvent>();

        Task<CodexAgentRunResult> run;
        var original = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            run = client.RunAsync(
                new CodexAgentRunRequest("inspect", string.Empty, CreateOptions(), null),
                agentEvent =>
                {
                    events.Add(agentEvent);
                    return ValueTask.CompletedTask;
                });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
        }

        var result = await run.WaitAsync(EdgeTimeout);

        Assert.False(result.ResponseWasEmpty);
        Assert.Contains(events, item => item.Kind == AgentRunEventKind.AssistantMessage && item.Content == "posted");
        Assert.True(context.Posts > 0);
    }

    [Fact]
    public async Task RunAsync_FailsTheTurnWhenTheCallersContextRejectsWork()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-closed-context" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-closed-context" } });
                    transport.Send(new
                    {
                        method = "item/completed",
                        @params = new { item = new { type = "agentMessage", text = "never shown" } }
                    });
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        Task<CodexAgentRunResult> run;
        var original = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new RejectingSynchronizationContext());
        try
        {
            run = client.RunAsync(
                new CodexAgentRunRequest("inspect", string.Empty, CreateOptions(), null),
                _ => ValueTask.CompletedTask);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => run).WaitAsync(EdgeTimeout);
        // The turn was addressable, so it is interrupted rather than left running remotely.
        Assert.Contains(server.Messages, message => GetMethod(message) == "turn/interrupt");
    }

    [Fact]
    public async Task Dispose_ToleratesATransportThatFailsToClose()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = CompleteEveryTurn("thread-dispose");
        var client = server.CreateClient();
        await client.GetModelsAsync(CreateOptions());
        server.Transport.ThrowOnDispose = true;

        client.Dispose();

        Assert.True(server.Transport.IsDisposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetModelsAsync(CreateOptions()));
    }

    [Fact]
    public void TransportFactory_StartsTheProcessTransport()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"direct2dcad-missing-codex-{Guid.NewGuid():N}.exe");

        Assert.Throws<FileNotFoundException>(() => new CodexAppServerTransportFactory().Start(
            CreateOptions() with { ExecutablePath = missingPath }));
    }

    [Fact]
    public void CreateStartInfo_RejectsBatchPathsThatCmdWouldReinterpret()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Assert.Throws<ArgumentException>(() => ProcessCodexAppServerTransport.CreateStartInfo(
            @"C:\Tools\%PATH%\codex.cmd", "default"));
    }

    [Fact]
    public void CreateStartInfo_FastModeForExecutablePassesServiceTierAsArguments()
    {
        var executable = OperatingSystem.IsWindows() ? @"C:\Tools\codex.exe" : "/usr/bin/codex";

        var startInfo = ProcessCodexAppServerTransport.CreateStartInfo(executable, "fast");

        Assert.Equal(executable, startInfo.FileName);
        Assert.Equal(["-c", "service_tier=\"fast\"", "app-server", "--listen", "stdio://"], startInfo.ArgumentList.ToArray());
    }

    [Fact]
    public void ProcessTransport_RejectsBareNameMissingFromPath()
    {
        var name = $"direct2dcad-missing-codex-{Guid.NewGuid():N}";

        var exception = Assert.Throws<FileNotFoundException>(() => new ProcessCodexAppServerTransport(
            CreateOptions() with { ExecutablePath = name }));

        Assert.Contains(name, exception.Message);
    }

    [Fact]
    public async Task ProcessTransport_ResolvesBareNameFromQuotedPathEntry()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = CreateTransportDirectory();
        var name = $"fake-codex-{Guid.NewGuid():N}";
        File.WriteAllText(Path.Combine(directory, name + ".cmd"), "@echo off\r\nset /p line=\r\necho %line%\r\n");
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            // Every process test lives in this class, so none runs while PATH is changed here.
            Environment.SetEnvironmentVariable("PATH", $"  ;\"{directory}\";{originalPath}");
            using var transport = new ProcessCodexAppServerTransport(
                CreateOptions() with { ExecutablePath = name });
            Environment.SetEnvironmentVariable("PATH", originalPath);

            await transport.WriteLineAsync("ping", CancellationToken.None);
            var line = await transport.ReadLineAsync(CancellationToken.None).WaitAsync(EdgeTimeout);

            Assert.Equal("ping", line);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessTransport_ReportsWriteToAnExitedProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = CreateTransportDirectory();
        var scriptPath = Path.Combine(directory, "fake-codex.cmd");
        File.WriteAllText(scriptPath, "@echo off\r\necho codex: crashed on startup 1>&2\r\nexit /b 7\r\n");
        try
        {
            using var transport = new ProcessCodexAppServerTransport(
                CreateOptions() with { ExecutablePath = scriptPath });
            Assert.Null(await transport.ReadLineAsync(CancellationToken.None).WaitAsync(EdgeTimeout));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => transport.WriteLineAsync("ping", CancellationToken.None)).WaitAsync(EdgeTimeout);

            Assert.Contains("Unable to write to Codex app-server", exception.Message);
            Assert.Contains("crashed on startup", exception.Message);
            Assert.IsAssignableFrom<IOException>(exception.InnerException);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessTransport_KeepsOnlyTheLatestStandardErrorLines()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = CreateTransportDirectory();
        var scriptPath = Path.Combine(directory, "fake-codex.cmd");
        File.WriteAllText(
            scriptPath,
            "@echo off\r\nfor /L %%i in (1,1,25) do echo err-line-%%i 1>&2\r\nexit /b 1\r\n");
        try
        {
            using var transport = new ProcessCodexAppServerTransport(
                CreateOptions() with { ExecutablePath = scriptPath });
            Assert.Null(await transport.ReadLineAsync(CancellationToken.None).WaitAsync(EdgeTimeout));

            var lines = transport.GetErrorSummary()
                .Split(Environment.NewLine)
                .Select(line => line.Trim())
                .ToArray();

            Assert.Equal(20, lines.Length);
            Assert.Equal("err-line-6", lines[0]);
            Assert.Equal("err-line-25", lines[^1]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTransportDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"Direct2dCad.CodexTransportTests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    // Answers every request and completes each turn as soon as it starts.
    private static Func<string, long, JsonElement, FakeTransport, Task> CompleteEveryTurn(
        string threadId,
        Action<string, JsonElement>? observe = null)
    {
        var turns = 0;
        return (method, id, parameters, transport) =>
        {
            observe?.Invoke(method, parameters);
            switch (method)
            {
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = threadId } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = $"turn-{Interlocked.Increment(ref turns)}" } });
                    transport.Send(new { method = "turn/completed", @params = new { turn = new { status = "completed" } } });
                    break;
                default:
                    transport.Reply(id, new { });
                    break;
            }
            return Task.CompletedTask;
        };
    }

    // Runs posted work on the thread pool, like a UI dispatcher that is free.
    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            base.Post(d, state);
        }
    }

    // A UI dispatcher that has shut down and refuses new work.
    private sealed class RejectingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) =>
            throw new InvalidOperationException("The dispatcher has shut down.");

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
    }

    private sealed class ReadOnlyCatalogToolset : IAgentToolset
    {
        public IReadOnlyList<AiToolDefinition> ToolDefinitions { get; } = Array.AsReadOnly(
            [new AiToolDefinition("close_document", "Close a document.", JsonSerializer.SerializeToElement(new { type = "object" }))]);

        public IReadOnlyList<AiToolDefinition> SelectTools(string prompt, bool aggressive = false) => ToolDefinitions;

        public Task<string> ExecuteAsync(AiToolCall toolCall, CancellationToken cancellationToken) =>
            Task.FromResult("""{"success":true}""");
    }
}
