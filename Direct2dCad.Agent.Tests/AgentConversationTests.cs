using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Tests;

public sealed class AgentConversationTests
{
    [Fact]
    public void AddUser_KeepsImageDataOnlyForRecentTurns()
    {
        var conversation = new AgentConversation();
        conversation.AddUser("first", [AiChatContentPart.TextPart("first"), AiChatContentPart.Image("data:image/png;base64,AAAA")]);
        conversation.AddToolImages("capture_view", [AiChatContentPart.Image("data:image/png;base64,BBBB")]);
        conversation.AddUser("second", [AiChatContentPart.TextPart("second"), AiChatContentPart.Image("data:image/png;base64,CCCC")]);
        conversation.AddAssistant(new AiChatCompletion("answer", [], null));
        conversation.AddUser("third", [AiChatContentPart.TextPart("third"), AiChatContentPart.Image("data:image/png;base64,DDDD")]);

        var images = conversation.Messages
            .SelectMany(message => message.ContentParts ?? [])
            .Where(part => part.Type == AiChatContentPartType.Image)
            .Select(part => part.DataUrl);
        Assert.Equal(["data:image/png;base64,CCCC", "data:image/png;base64,DDDD"], images);

        // The oldest turn keeps its text and says that an image was there.
        Assert.Equal(
            ["first", AgentConversation.RemovedImagePlaceholder],
            conversation.Messages[0].ContentParts!.Select(part => part.Text));
        Assert.Contains(AgentConversation.RemovedImagePlaceholder,
            conversation.Messages[1].ContentParts!.Select(part => part.Text));
        Assert.True(conversation.Messages[1].IsToolResultAttachment);
    }

    [Fact]
    public void AddUser_JoinsAnUnansweredQuestionInsteadOfAddingASecondUserTurn()
    {
        // A run that fails or is stopped before the assistant answers leaves its question last. Strict chat templates
        // refuse two user turns in a row; the earlier one was removed for that, and the next message lost what it
        // referred to.
        var conversation = new AgentConversation();
        conversation.AddUser("make every circle red");
        conversation.AddUser("no, blue");
        Assert.Equal("make every circle red\n\nno, blue", Assert.Single(conversation.Messages).Content);

        // Answered, the next question is a turn of its own; so is one after the images of a tool result.
        conversation.AddAssistant(new AiChatCompletion("done", [], null));
        conversation.AddUser("and the lines?");
        conversation.AddToolImages("capture_view", [AiChatContentPart.Image("data:image/png;base64,BBBB")]);
        conversation.AddUser("what is that?");
        Assert.Equal(
            [AiChatRole.User, AiChatRole.Assistant, AiChatRole.User, AiChatRole.User, AiChatRole.User],
            conversation.Messages.Select(message => message.Role));
        Assert.Equal("what is that?", conversation.Messages[^1].Content);
    }
}
