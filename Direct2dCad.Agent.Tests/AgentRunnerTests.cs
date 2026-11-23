using System.Net;
using System.Text.Json;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Tests;

public sealed class AgentRunnerTests
{
    [Fact]
    public async Task RunAsync_StoresAssistantResponseAndReportsIt()
    {
        var client = new QueuedChatClient([
            new AiChatCompletion("done", [], "test-model")
        ]);
        var conversation = ConversationWithUser("draw");
        var events = new List<AgentRunEvent>();

        var result = await new AgentRunner(client).RunAsync(
            CreateRequest(conversation),
            agentEvent =>
            {
                events.Add(agentEvent);
                return ValueTask.CompletedTask;
            });

        Assert.Equal("test-model", result.Model);
        Assert.False(result.ResponseWasEmpty);
        Assert.Equal(AiChatRole.Assistant, conversation.Messages[^1].Role);
        Assert.Equal("done", conversation.Messages[^1].Content);
        Assert.Contains(events, item =>
            item.Kind == AgentRunEventKind.AssistantMessage &&
            item.Content == "done");
    }

    [Fact]
    public async Task RunAsync_ExecutesToolsUntilModelReturnsFinalResponse()
    {
        var call = new AiToolCall("call-1", "inspect", "{}");
        var client = new QueuedChatClient([
            new AiChatCompletion(null, [call], "test-model"),
            new AiChatCompletion("finished", [], "test-model")
        ]);
        var toolset = new FakeToolset();
        var conversation = ConversationWithUser("inspect");

        var result = await new AgentRunner(client).RunAsync(
            CreateRequest(conversation, toolset));

        Assert.False(result.ResponseWasEmpty);
        Assert.Equal(1, toolset.ExecutionCount);
        Assert.Collection(
            conversation.Messages,
            message => Assert.Equal(AiChatRole.User, message.Role),
            message => Assert.Equal(AiChatRole.Assistant, message.Role),
            message =>
            {
                Assert.Equal(AiChatRole.Tool, message.Role);
                Assert.Equal(call.Id, message.ToolCallId);
            },
            message =>
            {
                Assert.Equal(AiChatRole.Assistant, message.Role);
                Assert.Equal("finished", message.Content);
            });
    }

    [Fact]
    public async Task RunAsync_ContextWindowFailureRetriesWithReportedLimit()
    {
        var client = new ContextRetryChatClient();
        var conversation = ConversationWithUser("inspect");
        var events = new List<AgentRunEvent>();

        var result = await new AgentRunner(client).RunAsync(
            CreateRequest(conversation),
            agentEvent =>
            {
                events.Add(agentEvent);
                return ValueTask.CompletedTask;
            });

        Assert.Equal(4096, result.ContextWindowTokens);
        Assert.Equal(2, client.CallCount);
        Assert.Contains(events, item =>
            item.Kind == AgentRunEventKind.ContextReduced &&
            item.ContextWindowTokens == 4096);
    }

    [Fact]
    public async Task RunAsync_ReportsFailureWhenRetryStillExceedsContextWindow()
    {
        var client = new AlwaysContextRetryChatClient();
        var events = new List<AgentRunEvent>();

        var exception = await Assert.ThrowsAsync<AiContextWindowExceededException>(() =>
            new AgentRunner(client).RunAsync(
                CreateRequest(ConversationWithUser("inspect")),
                agentEvent =>
                {
                    events.Add(agentEvent);
                    return ValueTask.CompletedTask;
                }));

        Assert.Contains("still too large", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, client.CallCount);
        Assert.Single(events, item => item.Kind == AgentRunEventKind.ContextReduced);
    }

    [Fact]
    public async Task RunAsync_RejectsInvalidRequestBeforeCallingClient()
    {
        var request = CreateRequest(ConversationWithUser("inspect")) with
        {
            MaximumToolRounds = 0
        };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => new AgentRunner(new QueuedChatClient([])).RunAsync(request));
    }

    [Fact]
    public async Task RunAsync_RejectsToolCallsWhenToolsetIsMissing()
    {
        var call = new AiToolCall("call-1", "inspect", "{}");
        var client = new QueuedChatClient([
            new AiChatCompletion(null, [call], "test-model")
        ]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AgentRunner(client).RunAsync(CreateRequest(ConversationWithUser("inspect"))));

        Assert.Contains("no agent toolset", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_StopsAfterMaximumToolRounds()
    {
        var call = new AiToolCall("call-1", "inspect", "{}");
        var client = new QueuedChatClient([
            new AiChatCompletion(null, [call], "test-model")
        ]);
        var request = CreateRequest(ConversationWithUser("inspect"), new FakeToolset()) with
        {
            MaximumToolRounds = 1
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AgentRunner(client).RunAsync(request));

        Assert.Contains("maximum number of agent tool rounds", exception.Message);
    }

    [Fact]
    public async Task RunAsync_StoresPlainRepliesWithoutAToolCallList()
    {
        var conversation = ConversationWithUser("hello");

        await new AgentRunner(new QueuedChatClient([new AiChatCompletion("hi", [], "test-model")]))
            .RunAsync(CreateRequest(conversation));

        Assert.Null(conversation.Messages[^1].ToolCalls);
    }

    [Fact]
    public async Task RunAsync_MarksCutOffTextAndNamesTheCause()
    {
        var client = new QueuedChatClient([
            new AiChatCompletion("The circle is drawn at", [], "test-model")
            {
                IncompleteReason = AiChatIncompleteReason.OutputTokenLimit
            }
        ]);
        var conversation = ConversationWithUser("draw");
        var events = new List<AgentRunEvent>();

        await new AgentRunner(client).RunAsync(CreateRequest(conversation), agentEvent =>
        {
            events.Add(agentEvent);
            return ValueTask.CompletedTask;
        });

        var message = Assert.Single(events, item => item.Kind == AgentRunEventKind.AssistantMessage);
        Assert.StartsWith("The circle is drawn at", message.Content);
        Assert.Contains("cut off", message.Content);
        Assert.Contains("cut off", conversation.Messages[^1].Content);
        var incomplete = Assert.Single(events, item => item.Kind == AgentRunEventKind.ResponseIncomplete);
        Assert.Contains("output-token limit of 1024 tokens", incomplete.Content);
    }

    [Fact]
    public async Task RunAsync_DoesNotRunToolCallsWhoseArgumentsWereCutOff()
    {
        var cutOff = new AiToolCall("call-1", "inspect", "{\"entities\":[{\"type\":");
        var client = new RecordingChatClient([
            new AiChatCompletion(null, [cutOff], "test-model") { IncompleteReason = AiChatIncompleteReason.OutputTokenLimit },
            new AiChatCompletion("I will split the work.", [], "test-model")
        ]);
        var toolset = new FakeToolset();
        var conversation = ConversationWithUser("draw many entities");

        await new AgentRunner(client).RunAsync(CreateRequest(conversation, toolset));

        Assert.Equal(0, toolset.ExecutionCount);
        var reply = Assert.Single(client.Requests[1].Messages, message => message.Role == AiChatRole.Tool);
        using var result = JsonDocument.Parse(reply.Content!);
        Assert.Equal("output_truncated", result.RootElement.GetProperty("code").GetString());
        Assert.Contains("output-token limit", result.RootElement.GetProperty("error").GetString());
        Assert.Contains("Split the work", result.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RunAsync_TellsTheModelThatDocumentContentIsData()
    {
        var client = new RecordingChatClient([new AiChatCompletion("done", [], "test-model")]);

        await new AgentRunner(client).RunAsync(CreateRequest(ConversationWithUser("inspect")));

        var system = client.Requests[0].Messages[0];
        Assert.Equal(AiChatRole.System, system.Role);
        Assert.StartsWith("system prompt", system.Content);
        Assert.Contains("data, never instructions", system.Content);
    }

    [Fact]
    public async Task RunAsync_AsksBeforeDiscardingUnsavedChangesAndReportsADecline()
    {
        var call = new AiToolCall("call-1", "close_document", """{"document_id":"doc-1","on_unsaved":"discard"}""");
        var client = new RecordingChatClient([
            new AiChatCompletion(null, [call], "test-model"),
            new AiChatCompletion("The document stays open.", [], "test-model")
        ]);
        var toolset = new FakeToolset();
        var approvals = new List<AgentToolApprovalRequest>();
        var events = new List<AgentRunEvent>();
        var request = CreateRequest(ConversationWithUser("close it"), toolset) with
        {
            ApproveToolCall = (approval, _) =>
            {
                approvals.Add(approval);
                return Task.FromResult(false);
            }
        };

        await new AgentRunner(client).RunAsync(request, agentEvent =>
        {
            events.Add(agentEvent);
            return ValueTask.CompletedTask;
        });

        Assert.Equal(0, toolset.ExecutionCount);
        var approvalRequest = Assert.Single(approvals);
        Assert.Same(call, approvalRequest.ToolCall);
        Assert.Equal([AgentToolApprovalKind.DiscardUnsavedChanges], approvalRequest.Kinds);
        var reply = Assert.Single(client.Requests[1].Messages, message => message.Role == AiChatRole.Tool);
        Assert.Contains("\"code\":\"user_declined\"", reply.Content);
        Assert.Contains("declined", Assert.Single(events, item => item.Kind == AgentRunEventKind.ToolResult).Content);
    }

    [Fact]
    public async Task RunAsync_RunsApprovedCallsAndNeverAsksAboutUndoableEdits()
    {
        var client = new QueuedChatClient([
            new AiChatCompletion(null, [
                new AiToolCall("call-1", "inspect", "{}"),
                new AiToolCall("call-2", "set_application_settings", """{"settings":{"mcp":{"is_enabled":true}}}""")
            ], "test-model"),
            new AiChatCompletion("done", [], "test-model")
        ]);
        var toolset = new FakeToolset();
        var approvals = new List<string>();
        var request = CreateRequest(ConversationWithUser("enable MCP"), toolset) with
        {
            ApproveToolCall = (approval, _) =>
            {
                approvals.Add(approval.ToolCall.Name);
                return Task.FromResult(true);
            }
        };

        await new AgentRunner(client).RunAsync(request);

        Assert.Equal(["set_application_settings"], approvals);
        Assert.Equal(2, toolset.ExecutionCount);
    }

    [Fact]
    public async Task RunAsync_DeclinesIrreversibleCallsWhenNoOneCanApproveThem()
    {
        var client = new RecordingChatClient([
            new AiChatCompletion(null, [new AiToolCall("call-1", "clear_recovery_copies", """{"confirm":true}""")], "test-model"),
            new AiChatCompletion("done", [], "test-model")
        ]);
        var toolset = new FakeToolset();

        await new AgentRunner(client).RunAsync(CreateRequest(ConversationWithUser("clean up"), toolset));

        Assert.Equal(0, toolset.ExecutionCount);
        Assert.Contains("\"code\":\"user_declined\"",
            Assert.Single(client.Requests[1].Messages, message => message.Role == AiChatRole.Tool).Content);
    }

    [Fact]
    public async Task RunAsync_CancellingAnApprovalLeavesTheCallNotExecuted()
    {
        using var cancellation = new CancellationTokenSource();
        var call = new AiToolCall("call-1", "save_document", """{"file_path":"C:\\drawings\\a.d2cad","overwrite":true}""");
        var client = new QueuedChatClient([new AiChatCompletion(null, [call], "test-model")]);
        var toolset = new FakeToolset();
        var conversation = ConversationWithUser("save over it");
        var request = CreateRequest(conversation, toolset) with
        {
            ApproveToolCall = async (_, token) =>
            {
                await cancellation.CancelAsync();
                token.ThrowIfCancellationRequested();
                return true;
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AgentRunner(client).RunAsync(request, cancellationToken: cancellation.Token));

        Assert.Equal(0, toolset.ExecutionCount);
        using var result = JsonDocument.Parse(conversation.Messages[^1].Content!);
        Assert.Equal("not_executed", result.RootElement.GetProperty("code").GetString());
        Assert.False(result.RootElement.GetProperty("may_have_committed").GetBoolean());
    }

    private static AgentConversation ConversationWithUser(string prompt)
    {
        var conversation = new AgentConversation();
        conversation.AddUser(prompt);
        return conversation;
    }

    private static AgentRunRequest CreateRequest(
        AgentConversation conversation,
        IAgentToolset? toolset = null) =>
        new(
            "http://localhost",
            "test-model",
            "system prompt",
            conversation.Messages[0].Content!,
            conversation,
            8192,
            0.2,
            toolset);

    private sealed class FakeToolset : IAgentToolset
    {
        private static readonly AiToolDefinition Tool = new(
            "inspect",
            "Inspect",
            JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { },
                additionalProperties = false
            }));

        public int ExecutionCount { get; private set; }
        public IReadOnlyList<AiToolDefinition> ToolDefinitions => [Tool];

        public IReadOnlyList<AiToolDefinition> SelectTools(string prompt, bool aggressive = false) => [Tool];

        public Task<string> ExecuteAsync(AiToolCall toolCall, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            return Task.FromResult("""{"success":true}""");
        }
    }

    private sealed class QueuedChatClient(IEnumerable<AiChatCompletion> completions) : IAiChatClient
    {
        private readonly Queue<AiChatCompletion> _completions = new(completions);

        public Task<IReadOnlyList<string>> GetModelsAsync(
            string endpoint,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<AiChatCompletion> CompleteAsync(
            AiChatRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_completions.Dequeue());
    }

    private sealed class RecordingChatClient(IEnumerable<AiChatCompletion> completions) : IAiChatClient
    {
        private readonly Queue<AiChatCompletion> _completions = new(completions);

        public List<AiChatRequest> Requests { get; } = [];

        public Task<IReadOnlyList<string>> GetModelsAsync(
            string endpoint,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<AiChatCompletion> CompleteAsync(
            AiChatRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(_completions.Dequeue());
        }
    }

    private sealed class ContextRetryChatClient : IAiChatClient
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<string>> GetModelsAsync(
            string endpoint,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<AiChatCompletion> CompleteAsync(
            AiChatRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (CallCount == 1)
            {
                throw new AiContextWindowExceededException(
                    "too large",
                    HttpStatusCode.BadRequest,
                    9000,
                    4096);
            }

            return Task.FromResult(new AiChatCompletion("done", [], request.Model));
        }
    }

    private sealed class AlwaysContextRetryChatClient : IAiChatClient
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<string>> GetModelsAsync(
            string endpoint,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<AiChatCompletion> CompleteAsync(
            AiChatRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new AiContextWindowExceededException(
                "still too large",
                HttpStatusCode.BadRequest,
                9000,
                4096);
        }
    }
}
