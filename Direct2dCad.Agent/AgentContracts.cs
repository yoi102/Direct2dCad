using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent;

public interface IAgentToolset
{
    IReadOnlyList<AiToolDefinition> ToolDefinitions { get; }

    IReadOnlyList<AiToolDefinition> SelectTools(string prompt, bool aggressive = false);

    Task<string> ExecuteAsync(AiToolCall toolCall, CancellationToken cancellationToken);
}

public sealed class AgentConversation
{
    // Images stay in the current turn and the one before it, as far back as a follow-up usually
    // refers. Older data URLs would otherwise hold megabytes for the whole session; the model keeps
    // a short note that an image was there.
    internal const int ImageRetentionTurns = 2;
    internal const string RemovedImagePlaceholder = "[An earlier image was removed from the conversation history.]";

    private readonly List<AiChatMessage> _messages = [];

    public IReadOnlyList<AiChatMessage> Messages => _messages;

    public void AddUser(
        string content,
        IReadOnlyList<AiChatContentPart>? contentParts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        _messages.Add(AiChatMessage.User(content, contentParts));
        RemoveImagesBeforeRecentTurns();
    }

    public void Clear() => _messages.Clear();

    /// <summary>
    /// Rolls back a just-added user turn if the request failed or was cancelled before any assistant or tool
    /// message was recorded, preventing consecutive user turns from violating strict role-alternating chat APIs.
    /// </summary>
    public void RemoveTrailingUserMessage(int expectedCount)
    {
        if (_messages.Count == expectedCount &&
            expectedCount > 0 &&
            _messages[^1].Role == AiChatRole.User &&
            !_messages[^1].IsToolResultAttachment)
        {
            _messages.RemoveAt(_messages.Count - 1);
        }
    }

    // A plain reply keeps no tool-call list at all, so it is never sent as "tool_calls": [].
    internal void AddAssistant(AiChatCompletion completion) =>
        _messages.Add(AiChatMessage.Assistant(
            completion.Content,
            completion.ToolCalls.Count == 0 ? null : completion.ToolCalls));

    private void RemoveImagesBeforeRecentTurns()
    {
        var turnsSeen = 0;
        for (var index = _messages.Count - 1; index >= 0; index--)
        {
            var message = _messages[index];
            if (turnsSeen >= ImageRetentionTurns && message.ContentParts is { } parts &&
                parts.Any(part => part.Type == AiChatContentPartType.Image))
            {
                _messages[index] = message with
                {
                    ContentParts = parts
                        .Select(part => part.Type == AiChatContentPartType.Image
                            ? AiChatContentPart.TextPart(RemovedImagePlaceholder)
                            : part)
                        .ToArray()
                };
            }
            if (message.Role == AiChatRole.User && !message.IsToolResultAttachment)
                turnsSeen++;
        }
    }

    internal AiToolResultContent AddToolResult(AiToolCall toolCall, string result)
    {
        var content = AiToolResultContent.Parse(result);
        _messages.Add(AiChatMessage.Tool(toolCall.Id, content.Text));
        return content;
    }

    internal void AddToolImages(string toolName, IReadOnlyList<AiChatContentPart> images)
    {
        var source = $"[Tool image from {toolName}] Inspect the captured document image together with the preceding tool result.";
        _messages.Add(AiChatMessage.User(source, [AiChatContentPart.TextPart(source), .. images]) with { IsToolResultAttachment = true });
    }
}

public sealed record AgentRunRequest(
    string Endpoint,
    string Model,
    string SystemPrompt,
    string UserPrompt,
    AgentConversation Conversation,
    int ContextWindowTokens,
    double Temperature,
    IAgentToolset? Toolset = null,
    int MaximumToolRounds = 12,
    // Asked before a tool call that cannot be undone runs; see AgentToolApprovalPolicy. Without it
    // such calls are declined.
    Func<AgentToolApprovalRequest, CancellationToken, Task<bool>>? ApproveToolCall = null);

public enum AgentRunEventKind
{
    AssistantMessage,
    ToolResult,
    ContextReduced,
    // A piece of assistant text that is still being generated. The AssistantMessage that follows
    // carries the complete text; ContextReduced means the partial text was discarded for a retry.
    AssistantDelta,
    // The model's reply stopped before it was complete. Content names the cause for the user.
    ResponseIncomplete
}

public sealed record AgentRunEvent(
    AgentRunEventKind Kind,
    string? Content = null,
    string? ToolName = null,
    int? ContextWindowTokens = null);

public sealed record AgentRunResult(
    string? Model,
    int ContextWindowTokens,
    bool ResponseWasEmpty);

public interface IAgentRunner
{
    Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        Func<AgentRunEvent, ValueTask>? reportEvent = null,
        CancellationToken cancellationToken = default);
}
