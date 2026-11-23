using System.Text.Json;

namespace Direct2dCad.AI.Contracts;

public enum AiChatRole
{
    System,
    User,
    Assistant,
    Tool
}

public sealed record AiToolCall(string Id, string Name, string ArgumentsJson);

public enum AiChatContentPartType
{
    Text,
    Image
}

public sealed record AiChatContentPart(
    AiChatContentPartType Type,
    string? Text = null,
    string? DataUrl = null,
    string? FileName = null,
    string? ContentType = null)
{
    public static AiChatContentPart TextPart(string text) =>
        new(AiChatContentPartType.Text, Text: text);

    public static AiChatContentPart Image(string dataUrl) =>
        new(AiChatContentPartType.Image, DataUrl: dataUrl);

    public static AiChatContentPart FileText(
        string fileName,
        string contentType,
        string text) =>
        new(
            AiChatContentPartType.Text,
            Text: $"[Attached file: {fileName} ({contentType})]\n{text}",
            FileName: fileName,
            ContentType: contentType);
}

public sealed record AiChatMessage(
    AiChatRole Role,
    string? Content,
    IReadOnlyList<AiToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    IReadOnlyList<AiChatContentPart>? ContentParts = null,
    bool IsToolResultAttachment = false)
{
    public AiChatMessage CanonicalizeContent()
    {
        if (ContentParts is not { Count: > 0 } parts)
            return this;
        // Content is a fallback representation, often duplicated by the UI's first text part.
        // Keep one complete representation for both token budgeting and serialization.
        if (!string.IsNullOrEmpty(Content) && !parts.Any(part =>
                part.Type == AiChatContentPartType.Text && part.Text == Content))
            parts = new[] { AiChatContentPart.TextPart(Content) }.Concat(parts).ToArray();
        return this with { Content = null, ContentParts = parts };
    }

    public static AiChatMessage System(string content) => new(AiChatRole.System, content);
    public static AiChatMessage User(
        string content,
        IReadOnlyList<AiChatContentPart>? contentParts = null) =>
        new(AiChatRole.User, content, ContentParts: contentParts);
    public static AiChatMessage Assistant(string? content, IReadOnlyList<AiToolCall>? toolCalls = null) =>
        new(AiChatRole.Assistant, content, toolCalls);
    public static AiChatMessage Tool(string toolCallId, string content) =>
        new(AiChatRole.Tool, content, ToolCallId: toolCallId);
}

public sealed record AiToolDefinition(
    string Name,
    string Description,
    JsonElement Parameters);

public sealed record AiChatRequest(
    string Endpoint,
    string Model,
    IReadOnlyList<AiChatMessage> Messages,
    IReadOnlyList<AiToolDefinition> Tools,
    double Temperature = 0.2,
    int MaxOutputTokens = 1024,
    // When set, the client asks the server to stream and reports each piece of assistant text as it
    // arrives. The returned completion is the same either way; servers that ignore streaming still work.
    Func<string, ValueTask>? OnContentDelta = null);

public sealed record AiChatCompletion(
    string? Content,
    IReadOnlyList<AiToolCall> ToolCalls,
    string? Model)
{
    // Null when the model finished normally. Otherwise the text may stop mid-sentence and the last
    // tool call's arguments may be cut off mid-JSON, so neither can be taken as the model's whole answer.
    public AiChatIncompleteReason? IncompleteReason { get; init; }
}

public enum AiChatIncompleteReason
{
    // The server stopped because the reply reached max_tokens (finish_reason "length").
    OutputTokenLimit,
    // The response stream closed without its end marker or a finish reason.
    StreamEnded
}

public interface IAiChatClient
{
    Task<IReadOnlyList<string>> GetModelsAsync(
        string endpoint,
        CancellationToken cancellationToken = default);

    Task<AiChatCompletion> CompleteAsync(
        AiChatRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class AiContextWindowExceededException : HttpRequestException
{
    public AiContextWindowExceededException(
        string message,
        System.Net.HttpStatusCode? statusCode,
        int? promptTokens,
        int? contextWindowTokens)
        : base(message, null, statusCode)
    {
        PromptTokens = promptTokens;
        ContextWindowTokens = contextWindowTokens;
    }

    public int? PromptTokens { get; }
    public int? ContextWindowTokens { get; }
}

public interface IAiAssistantSettingsStore
{
    AiAssistantSettings Load();
    void Save(AiAssistantSettings settings);
}
