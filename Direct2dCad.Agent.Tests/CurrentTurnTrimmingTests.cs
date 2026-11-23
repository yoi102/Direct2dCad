using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Tests;

public sealed class CurrentTurnTrimmingTests
{
    [Fact]
    public void Build_KeepsEveryToolCallAndReceiptOfTheCurrentTurnWhenOverBudget()
    {
        var conversation = new List<AiChatMessage>
        {
            AiChatMessage.User("old request"),
            AiChatMessage.Assistant("old answer"),
            AiChatMessage.User("draw four parts")
        };
        var calls = Enumerable.Range(0, 4)
            .Select(index => new AiToolCall($"call-{index}", "add_entities", "{\"entities\":[]}"))
            .ToArray();
        foreach (var call in calls)
        {
            conversation.Add(AiChatMessage.Assistant(null, [call]));
            conversation.Add(AiChatMessage.Tool(call.Id, $"{{\"success\":true,\"created\":\"{new string('x', 5800)}\"}}"));
        }

        var context = AgentRequestContextBuilder.Build("system", conversation, [], 4096);

        // Older turns are dropped whole; the current turn's exchanges all survive, shortened.
        Assert.DoesNotContain(context.Messages, message => message.Content == "old request");
        Assert.Contains(context.Messages, message => message.Content == "draw four parts");
        Assert.Equal(
            calls.Select(call => call.Id),
            context.Messages.SelectMany(message => message.ToolCalls ?? []).Select(call => call.Id));
        var receipts = context.Messages.Where(message => message.Role == AiChatRole.Tool).ToArray();
        Assert.Equal(calls.Select(call => call.Id), receipts.Select(message => message.ToolCallId));
        Assert.Contains(receipts, message =>
            message.Content!.Contains("[content truncated to fit the model context window]", StringComparison.Ordinal));
        Assert.All(receipts, message => Assert.StartsWith("{\"success\":true", message.Content));
    }
}
