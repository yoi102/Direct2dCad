using System.Net;
using System.Text;
using Direct2dCad.AI.Contracts;
using Direct2dCad.AI.LmStudio;

namespace Direct2dCad.AI.Tests;

public sealed class Pass2LmStudioReviewTests
{
    [Fact]
    public async Task StreamCompleteAsync_TruncatedEmptyToolCallDoesNotFabricateEmptyJsonObject()
    {
        var sse =
            "data: {\"model\":\"local\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"add_line\",\"arguments\":\"\"}}]},\"finish_reason\":\"length\"}]}\n\n" +
            "data: [DONE]\n\n";

        using var handler = new SingleResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var client = new LmStudioChatClient(http);

        var completion = await client.CompleteAsync(
            new AiChatRequest(
                "http://localhost:1234/v1",
                "local",
                [AiChatMessage.User("draw")],
                [],
                OnContentDelta: _ => ValueTask.CompletedTask));

        Assert.Equal(AiChatIncompleteReason.OutputTokenLimit, completion.IncompleteReason);
        var call = Assert.Single(completion.ToolCalls);
        Assert.Equal("add_line", call.Name);
        Assert.Equal(string.Empty, call.ArgumentsJson);
    }

    [Fact]
    public async Task StreamCompleteAsync_NormalCompleteEmptyToolCall_StillNormalizesToEmptyJsonObject()
    {
        var sse =
            "data: {\"model\":\"local\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"get_document_summary\",\"arguments\":\"\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
            "data: [DONE]\n\n";

        using var handler = new SingleResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var client = new LmStudioChatClient(http);

        var completion = await client.CompleteAsync(
            new AiChatRequest(
                "http://localhost:1234/v1",
                "local",
                [AiChatMessage.User("summary")],
                [],
                OnContentDelta: _ => ValueTask.CompletedTask));

        Assert.Null(completion.IncompleteReason);
        var call = Assert.Single(completion.ToolCalls);
        Assert.Equal("{}", call.ArgumentsJson);
    }

    private sealed class SingleResponseHandler(Func<HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(factory());
    }
}
