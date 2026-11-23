using Direct2dCad.AI.Contracts;

// Contract lives with the agent runtime so presentation code can depend on it without
// referencing the Codex app-server implementation (Direct2dCad.Agent.Codex).
namespace Direct2dCad.Agent.Codex;

// There is no context-window setting here: the app server manages its own thread context, and
// the LM Studio window in the assistant settings does not describe Codex models.
public sealed record CodexAgentOptions(
    string ExecutablePath,
    string Model,
    string ReasoningEffort,
    string ServiceTier,
    string WorkingDirectory);

public sealed record CodexAgentRunRequest(
    string Prompt,
    string WorkspaceContext,
    CodexAgentOptions Options,
    IAgentToolset? Toolset,
    IReadOnlyList<AiChatContentPart>? ContentParts = null,
    // Asked before a tool call that cannot be undone runs; see AgentToolApprovalPolicy. Without it
    // such calls are declined.
    Func<AgentToolApprovalRequest, CancellationToken, Task<bool>>? ApproveToolCall = null);

public sealed record CodexAgentRunResult(
    string? Model,
    bool ResponseWasEmpty);

public interface ICodexAgentClient
{
    Task<IReadOnlyList<string>> GetModelsAsync(
        CodexAgentOptions options,
        CancellationToken cancellationToken = default);

    Task<CodexAgentRunResult> RunAsync(
        CodexAgentRunRequest request,
        Func<AgentRunEvent, ValueTask>? reportEvent = null,
        CancellationToken cancellationToken = default);

    Task ResetConversationAsync(CancellationToken cancellationToken = default);
}
