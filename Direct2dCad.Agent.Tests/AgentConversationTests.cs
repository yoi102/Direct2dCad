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
}
