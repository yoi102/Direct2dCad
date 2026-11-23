using System.Text.Json;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent;

/// <summary>
/// Tool results the agent loops send when a CAD tool did not run or its receipt was lost. Each one
/// states whether the operation ran, so the model never repeats an edit that may already be committed.
/// </summary>
public static class AgentToolReceipts
{
    /// <summary>
    /// True when the result is a CAD tool's explicit JSON success/failure receipt. Arbitrary text
    /// cannot prove that an operation committed, so only the receipt survives a racing cancellation.
    /// </summary>
    public static bool HasExecutionReceipt(string result)
    {
        try
        {
            using var json = JsonDocument.Parse(result);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("success", out var success) &&
                success.ValueKind is JsonValueKind.True or JsonValueKind.False;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>The call started but ended without a receipt, so it may have committed.</summary>
    public static string Interrupted(bool cancelled) => CadJson.Serialize(new
    {
        success = false,
        code = "execution_interrupted",
        outcome = "unknown",
        may_have_committed = true,
        error = "Tool execution was interrupted. Inspect the document before retrying; its outcome is unknown.",
        reason = cancelled ? "cancelled" : "failed"
    });

    /// <summary>The call was never started.</summary>
    public static string NotExecuted(bool cancelled) => CadJson.Serialize(new
    {
        success = false,
        code = "not_executed",
        outcome = "not_executed",
        may_have_committed = false,
        error = "This tool call was not executed because the exchange ended early.",
        reason = cancelled ? "cancelled" : "failed"
    });

    /// <summary>The user declined the call in the assistant panel, or no panel could ask them.</summary>
    public static string Declined(string toolName, bool approvalAvailable) => CadJson.Serialize(new
    {
        success = false,
        code = "user_declined",
        outcome = "not_executed",
        may_have_committed = false,
        error = approvalAvailable
            ? $"The user declined this {toolName} call in the assistant panel, so it was not executed. Do not retry it or work around it unless the user asks again."
            : $"This {toolName} call needs the user's approval, but this host cannot ask for it, so it was not executed."
    });

    /// <summary>
    /// The model's reply stopped before this call's arguments were complete. Running the fragment
    /// would only fail validation and invite the same oversized call again, so the model is told why.
    /// </summary>
    public static string OutputCutOff(AiChatIncompleteReason reason, int maxOutputTokens) => CadJson.Serialize(new
    {
        success = false,
        code = "output_truncated",
        outcome = "not_executed",
        may_have_committed = false,
        error = reason == AiChatIncompleteReason.OutputTokenLimit
            ? $"The arguments of this call were cut off because your reply reached the output-token limit ({maxOutputTokens} tokens), so it was not executed. Split the work into several smaller calls, for example fewer entities per call, instead of repeating it."
            : "The arguments of this call were cut off because the response stream ended before your reply was complete, so it was not executed. Send the call again; if it is large, split it into several smaller calls."
    });

    internal static bool IsJsonObject(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }
}
