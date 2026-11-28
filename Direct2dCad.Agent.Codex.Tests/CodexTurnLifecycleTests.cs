using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Codex.Tests;

public sealed class CodexTurnLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static CodexAgentOptions Options => new("fake-codex", "test-model", "medium", "default", Environment.CurrentDirectory);
    private static CodexAgentRunRequest Request(IAgentToolset? tools = null) => new("inspect", "", Options, tools);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Cancellation_CancelsToolAndWaitsForExitBeforeReleasingRunGate()
    {
        using var server = new Server();
        var tool = new DelayedTool();
        server.StartTurn = (id, n) => { server.Reply(id, new { turn = new { id = $"turn-{n}" } }); server.Tool(100, "turn-1"); };
        using var client = new CodexAppServerClient(new Factory(server));
        using var cancellation = new CancellationTokenSource();
        var events = new ConcurrentQueue<AgentRunEvent>();
        var run = client.RunAsync(Request(tool), e => { events.Enqueue(e); return ValueTask.CompletedTask; }, cancellation.Token);
        await tool.Started.Task.WaitAsync(Timeout);
        cancellation.Cancel();
        await server.Interrupted.Task.WaitAsync(Timeout);

        Assert.True(tool.Token.IsCancellationRequested);
        Assert.False(run.IsCompleted);
        Assert.Equal("turn-1", server.InterruptParams.GetProperty("turnId").GetString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(Request()));
        tool.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        Assert.False(tool.Committed);
        // The tool had started and stopped without a receipt, so Codex and the user both learn
        // that its outcome is unknown, as AgentRunner reports it.
        var result = (await server.Replies.Reader.ReadAsync().AsTask().WaitAsync(Timeout)).GetProperty("result");
        Assert.False(result.GetProperty("success").GetBoolean());
        var text = result.GetProperty("contentItems")[0].GetProperty("text").GetString()!;
        Assert.Contains("\"code\":\"execution_interrupted\"", text);
        Assert.Contains("\"may_have_committed\":true", text);
        Assert.Contains(events, e => e.Kind == AgentRunEventKind.ToolResult && e.Content == text);
    }

    [Fact]
    public async Task CancellationAfterAToolCommitted_SendsItsReceiptAndShowsIt()
    {
        using var server = new Server();
        var tool = new CommittingTool();
        server.StartTurn = (id, n) => { server.Reply(id, new { turn = new { id = $"turn-{n}" } }); server.Tool(100, "turn-1"); };
        using var client = new CodexAppServerClient(new Factory(server));
        using var cancellation = new CancellationTokenSource();
        var events = new ConcurrentQueue<AgentRunEvent>();
        var run = client.RunAsync(Request(tool), e => { events.Enqueue(e); return ValueTask.CompletedTask; }, cancellation.Token);
        await tool.Started.Task.WaitAsync(Timeout);
        cancellation.Cancel();
        await server.Interrupted.Task.WaitAsync(Timeout);
        tool.Release.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        var result = (await server.Replies.Reader.ReadAsync().AsTask().WaitAsync(Timeout)).GetProperty("result");
        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Contains("\"entity_id\":7", result.GetProperty("contentItems")[0].GetProperty("text").GetString());
        Assert.Contains(events, e => e.Kind == AgentRunEventKind.ToolResult && e.Content!.Contains("\"entity_id\":7"));
    }

    [Fact]
    public async Task UnansweredInitialize_TimesOutAndReleasesTheClientForTheNextAttempt()
    {
        using var silent = new Server { AnswerInitialize = false };
        using var healthy = new Server();
        var factory = new Factory(silent, healthy);
        using var client = new CodexAppServerClient(factory) { RequestTimeout = TimeSpan.FromMilliseconds(300) };

        var exception = await Assert.ThrowsAsync<TimeoutException>(() => client.GetModelsAsync(Options).WaitAsync(Timeout));

        Assert.Contains("'initialize'", exception.Message);
        Assert.True(silent.Disposed);
        Assert.Equal(["test-model"], await client.GetModelsAsync(Options).WaitAsync(Timeout));
    }

    [Fact]
    public async Task UnansweredUnsubscribe_DoesNotBlockResetAndTheNextTurnStartsANewThread()
    {
        using var first = new Server { AnswerUnsubscribe = false };
        using var second = new Server();
        foreach (var server in new[] { first, second })
            server.StartTurn = (id, n) => { server.Reply(id, new { turn = new { id = $"turn-{n}" } }); server.Complete($"turn-{n}"); };
        using var client = new CodexAppServerClient(new Factory(first, second)) { RequestTimeout = TimeSpan.FromMilliseconds(300) };

        await client.RunAsync(Request()).WaitAsync(Timeout);
        await client.ResetConversationAsync().WaitAsync(Timeout);
        await client.RunAsync(Request()).WaitAsync(Timeout);

        Assert.Equal(1, first.ThreadStarts);
        Assert.Equal(1, second.ThreadStarts);
    }

    [Fact]
    public async Task AppServerOutput_IsParsedOffTheCallersSynchronizationContext()
    {
        using var server = new Server();
        using var client = new CodexAppServerClient(new Factory(server));
        var context = new CodexAppServerClientTests.NeverRunSynchronizationContext();
        Task<IReadOnlyList<string>> models;
        var original = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            models = client.GetModelsAsync(Options);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
        }

        Assert.Equal(["test-model"], await models.WaitAsync(Timeout));
        Assert.Equal(0, context.Posts);
    }

    [Theory]
    [InlineData("thread-1", "turn-1")]
    [InlineData("other-thread", "turn-2")]
    public async Task LateEventsAndTools_CannotAffectCurrentTurn(string staleThread, string staleTurn)
    {
        using var server = new Server();
        var starts = new[] { Signal(), Signal() };
        server.StartTurn = (id, n) => { server.Reply(id, new { turn = new { id = $"turn-{n}" } }); starts[n - 1].TrySetResult(); };
        using var client = new CodexAppServerClient(new Factory(server));
        using var cancel = new CancellationTokenSource();
        var first = client.RunAsync(Request(), cancellationToken: cancel.Token);
        await starts[0].Task.WaitAsync(Timeout);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        var tool = new CountingTool();
        var events = new ConcurrentQueue<AgentRunEvent>();
        var second = client.RunAsync(Request(tool), e => { events.Enqueue(e); return ValueTask.CompletedTask; });
        await starts[1].Task.WaitAsync(Timeout);
        server.Message(staleTurn, "stale answer", staleThread);
        server.Complete(staleTurn, staleThread);
        server.Tool(200, staleTurn, staleThread);
        var rejected = await server.Replies.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.False(rejected.GetProperty("result").GetProperty("success").GetBoolean());
        Assert.False(second.IsCompleted);
        server.Message("turn-2", "current answer");
        server.Complete("turn-2");
        await second.WaitAsync(Timeout);
        Assert.Equal(0, tool.Count);
        Assert.Equal("current answer", Assert.Single(events).Content);
    }

    [Fact]
    public async Task NotificationsBeforeStartReply_AreBufferedWithoutBlockingResponseReader()
    {
        using var server = new Server();
        server.StartTurn = (id, _) =>
        {
            server.Message("turn-1", "early answer");
            server.Complete("turn-1");
            server.Reply(id, new { turn = new { id = "turn-1" } });
        };
        using var client = new CodexAppServerClient(new Factory(server));
        var events = new ConcurrentQueue<AgentRunEvent>();
        var result = await client.RunAsync(Request(), e => { events.Enqueue(e); return ValueTask.CompletedTask; }).WaitAsync(Timeout);
        Assert.False(result.ResponseWasEmpty);
        Assert.Equal("early answer", Assert.Single(events).Content);
    }

    [Fact]
    public async Task ReaderFailure_ClosesConnectionAndNextRequestReinitializes()
    {
        using var first = new Server();
        using var second = new Server();
        first.StartTurn = (id, _) => { first.Reply(id, new { turn = new { id = "turn-1" } }); first.SendRaw("invalid-json"); };
        var factory = new Factory(first, second);
        using var client = new CodexAppServerClient(factory);
        await Assert.ThrowsAnyAsync<Exception>(() => client.RunAsync(Request()).WaitAsync(Timeout));
        var models = await client.GetModelsAsync(Options).WaitAsync(Timeout);
        Assert.Equal(["test-model"], models);
        Assert.Equal(2, factory.Starts);
        Assert.True(first.Disposed);
        Assert.Equal(1, second.Initializations);
    }

    [Fact]
    public async Task CancellationBeforeStartReply_ClosesUnownedTurnConnection()
    {
        using var first = new Server();
        using var second = new Server();
        var started = Signal();
        first.StartTurn = (_, _) => started.TrySetResult();
        var factory = new Factory(first, second);
        using var client = new CodexAppServerClient(factory);
        using var cancel = new CancellationTokenSource();
        var run = client.RunAsync(Request(), cancellationToken: cancel.Token);
        await started.Task.WaitAsync(Timeout);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        Assert.True(first.Disposed);
        Assert.Equal(["test-model"], await client.GetModelsAsync(Options).WaitAsync(Timeout));
        Assert.Equal(2, factory.Starts);
    }

    [Fact]
    public async Task Dispose_CompletesRunWaitingForProvider()
    {
        using var server = new Server();
        var started = Signal();
        server.StartTurn = (id, _) => { server.Reply(id, new { turn = new { id = "turn-1" } }); started.TrySetResult(); };
        var client = new CodexAppServerClient(new Factory(server));
        var run = client.RunAsync(Request());
        await started.Task.WaitAsync(Timeout);
        client.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(Timeout));
        Assert.True(server.Disposed);
    }

    [Fact]
    public async Task ToolImage_IsSentAsImageContentAndNotLoggedAsBase64()
    {
        using var server = new Server();
        server.StartTurn = (id, _) => { server.Reply(id, new { turn = new { id = "turn-1" } }); server.Tool(300, "turn-1"); };
        using var client = new CodexAppServerClient(new Factory(server));
        var events = new ConcurrentQueue<AgentRunEvent>();
        var tool = new CountingTool { Result = """{"success":true,"result":{"image":{"mime_type":"image/png","data_base64":"aGVsbG8=","width":1,"height":1}}}""" };
        var run = client.RunAsync(Request(tool), e => { events.Enqueue(e); return ValueTask.CompletedTask; });
        var reply = await server.Replies.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        var content = reply.GetProperty("result").GetProperty("contentItems");
        Assert.Equal("inputImage", content[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,aGVsbG8=", content[1].GetProperty("imageUrl").GetString());
        Assert.DoesNotContain("data_base64", content[0].GetProperty("text").GetString());
        server.Complete("turn-1");
        await run.WaitAsync(Timeout);
        Assert.DoesNotContain("aGVsbG8=", Assert.Single(events).Content);
    }

    [Fact]
    public async Task CancelBeforeTheTurnStartReplyInterruptsThatTurnAndKeepsTheConnection()
    {
        // The cancel lands while turn/start is unanswered. The turn's id came too late, so the client used to
        // close the whole app-server connection; it now waits briefly for the reply and interrupts the turn.
        using var server = new Server();
        using var cancel = new CancellationTokenSource();
        var secondStarted = Signal();
        server.StartTurn = (id, n) =>
        {
            if (n == 1) { cancel.Cancel(); _ = Task.Delay(100).ContinueWith(_ => server.Reply(id, new { turn = new { id = "turn-1" } })); }
            else { server.Reply(id, new { turn = new { id = $"turn-{n}" } }); secondStarted.TrySetResult(); }
        };
        using var client = new CodexAppServerClient(new Factory(server));
        var first = client.RunAsync(Request(), cancellationToken: cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        await server.Interrupted.Task.WaitAsync(Timeout);
        Assert.Equal("turn-1", server.InterruptParams.GetProperty("turnId").GetString());

        var second = client.RunAsync(Request());
        await secondStarted.Task.WaitAsync(Timeout);
        server.Complete("turn-2");
        await second.WaitAsync(Timeout);
        Assert.Equal(1, server.Initializations);
    }

    [Fact]
    public async Task TimeoutDuringCancelGraceRemainsACancellationInsteadOfTimeoutException()
    {
        using var server = new Server();
        using var cancel = new CancellationTokenSource();
        var started = Signal();
        server.StartTurn = (_, _) => started.TrySetResult();
        using var client = new CodexAppServerClient(new Factory(server))
        {
            RequestTimeout = TimeSpan.FromMilliseconds(250),
            TurnStartCancelGrace = TimeSpan.FromSeconds(5)
        };
        var run = client.RunAsync(Request(), cancellationToken: cancel.Token);
        await started.Task.WaitAsync(Timeout);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
    }

    [Fact]
    public async Task UnansweredTurnStartWithoutUserCancelThrowsTimeoutException()
    {
        using var server = new Server();
        var started = Signal();
        server.StartTurn = (_, _) => started.TrySetResult();
        using var client = new CodexAppServerClient(new Factory(server))
        {
            RequestTimeout = TimeSpan.FromMilliseconds(200)
        };
        var run = client.RunAsync(Request());
        await started.Task.WaitAsync(Timeout);
        await Assert.ThrowsAsync<TimeoutException>(() => run.WaitAsync(Timeout));
    }

    [Fact]
    public async Task CancelledBeforeTurnStartAndServerRpcErrorKeepHealthyConnectionAlive()
    {
        using var server = new Server();
        var turnStarts = 0;
        server.StartTurn = (id, n) =>
        {
            turnStarts++;
            if (n == 1) server.ReplyError(id, -32602, "invalid model");
            else server.Reply(id, new { turn = new { id = $"turn-{n}" } });
        };
        using var client = new CodexAppServerClient(new Factory(server));

        // 1. Cancel after connection + thread are ready, before turn/start is sent (during ContextReduced event).
        using var cancel = new CancellationTokenSource();
        var hugePrompt = new string('x', 600_000);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RunAsync(
            new CodexAgentRunRequest(hugePrompt, "", Options, new CountingTool()),
            reportEvent: e =>
            {
                if (e.Kind == AgentRunEventKind.ContextReduced) cancel.Cancel();
                return ValueTask.CompletedTask;
            },
            cancellationToken: cancel.Token).WaitAsync(Timeout));
        Assert.Equal(0, turnStarts);
        Assert.Equal(1, server.Initializations);

        // 2. A normal JSON-RPC error response to turn/start throws InvalidOperationException without killing the connection.
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(Request()).WaitAsync(Timeout));
        Assert.Equal(1, turnStarts);
        Assert.Equal(1, server.Initializations);

        // 3. The next turn still reuses the exact same healthy connection without re-initializing.
        var ok = client.RunAsync(Request());
        while (Volatile.Read(ref turnStarts) < 2) await Task.Delay(10);
        server.Complete("turn-2");
        await ok.WaitAsync(Timeout);
        Assert.Equal(1, server.Initializations);
    }

    private sealed class DelayedTool : CountingTool
    {
        public TaskCompletionSource Started = Signal(), Release = Signal();
        public CancellationToken Token;
        public bool Committed;
        public override async Task<string> ExecuteAsync(AiToolCall call, CancellationToken token)
        {
            Token = token; Started.TrySetResult(); await Release.Task;
            token.ThrowIfCancellationRequested(); Committed = true; return Result;
        }
    }

    // Ignores cancellation: by the time it returns, its edit has committed.
    private sealed class CommittingTool : CountingTool
    {
        public TaskCompletionSource Started = Signal(), Release = Signal();
        public override async Task<string> ExecuteAsync(AiToolCall call, CancellationToken token)
        {
            Started.TrySetResult(); await Release.Task;
            return """{"success":true,"entity_id":7}""";
        }
    }

    private class CountingTool : IAgentToolset
    {
        public int Count;
        public string Result = "{\"success\":true}";
        public IReadOnlyList<AiToolDefinition> ToolDefinitions => [new("mutate", "test", JsonSerializer.SerializeToElement(new { type = "object" }))];
        public IReadOnlyList<AiToolDefinition> SelectTools(string prompt, bool aggressive = false) => ToolDefinitions;
        public virtual Task<string> ExecuteAsync(AiToolCall call, CancellationToken token) { Count++; return Task.FromResult(Result); }
    }

    private sealed class Factory(params Server[] servers) : ICodexAppServerTransportFactory
    {
        public int Starts;
        public ICodexAppServerTransport Start(CodexAgentOptions options) => servers[Starts++];
    }

    private sealed class Server : ICodexAppServerTransport
    {
        private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>();
        public Action<long, int>? StartTurn;
        private int _turns;
        public int Initializations;
        public int ThreadStarts;
        public bool AnswerInitialize = true;
        public bool AnswerUnsubscribe = true;
        public bool Disposed;
        public JsonElement InterruptParams;
        public TaskCompletionSource Interrupted = Signal();
        public Channel<JsonElement> Replies = Channel.CreateUnbounded<JsonElement>();
        public async Task<string?> ReadLineAsync(CancellationToken token)
        {
            try { return await _incoming.Reader.ReadAsync(token).ConfigureAwait(false); } catch (ChannelClosedException) { return null; }
        }
        public Task WriteLineAsync(string line, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var rid)) return Task.CompletedTask;
            var id = rid.GetInt64();
            if (!root.TryGetProperty("method", out var method)) { Replies.Writer.TryWrite(root.Clone()); return Task.CompletedTask; }
            switch (method.GetString())
            {
                case "initialize": Initializations++; if (AnswerInitialize) Reply(id, new { }); break;
                case "thread/unsubscribe": if (AnswerUnsubscribe) Reply(id, new { }); break;
                case "turn/interrupt":
                    InterruptParams = root.GetProperty("params").Clone();
                    Assert.False(string.IsNullOrWhiteSpace(InterruptParams.GetProperty("turnId").GetString()));
                    Reply(id, new { }); Interrupted.TrySetResult(); break;
                case "thread/start": ThreadStarts++; Reply(id, new { thread = new { id = "thread-1" } }); break;
                case "turn/start": StartTurn!(id, ++_turns); break;
                case "model/list": Reply(id, new { data = new[] { new { model = "test-model" } } }); break;
            }
            return Task.CompletedTask;
        }
        public string GetErrorSummary() => "";
        public void Reply(long id, object result) => Send(new { id, result });
        public void ReplyError(long id, int code, string message) => Send(new { id, error = new { code, message } });
        public void Send(object value) => SendRaw(JsonSerializer.Serialize(value));
        public void SendRaw(string value) => _incoming.Writer.TryWrite(value);
        public void Tool(long id, string turnId, string threadId = "thread-1") => Send(new { id, method = "item/tool/call", @params = new { threadId, turnId, @namespace = "direct2dcad", tool = "mutate", callId = $"call-{id}", arguments = new { } } });
        public void Message(string turnId, string text, string threadId = "thread-1") => Send(new { method = "item/completed", @params = new { threadId, turnId, item = new { type = "agentMessage", text } } });
        public void Complete(string turnId, string threadId = "thread-1") => Send(new { method = "turn/completed", @params = new { threadId, turn = new { id = turnId, status = "completed" } } });
        public void Dispose() { Disposed = true; _incoming.Writer.TryComplete(); }
    }
}
