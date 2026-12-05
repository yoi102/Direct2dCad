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

    [Fact]
    public async Task ATruncatedReplySentAsOneJsonDocumentDoesNotFabricateEmptyArgumentsEither()
    {
        // A server that ignores "stream" answers with one JSON document. The cut-off call was still given "{}"
        // there and ran with defaults: delete_entities {} acts on the current selection.
        const string json =
            "{\"model\":\"local\",\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"role\":\"assistant\",\"content\":null," +
            "\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"delete_entities\",\"arguments\":\"\"}}]}}]}";
        using var handler = new SingleResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler);

        var completion = await new LmStudioChatClient(http).CompleteAsync(
            new AiChatRequest("http://localhost:1234/v1", "local", [AiChatMessage.User("delete")], [],
                OnContentDelta: _ => ValueTask.CompletedTask));

        Assert.Equal(AiChatIncompleteReason.OutputTokenLimit, completion.IncompleteReason);
        Assert.Equal(string.Empty, Assert.Single(completion.ToolCalls).ArgumentsJson);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"start\":[0,")]
    [InlineData("[1,2]")]
    public async Task ACutOffToolCallInTheHistoryIsSentBackWithArgumentsAServerAccepts(string cutOff)
    {
        // The cut-off call stays in the conversation, answered with an error. Its half-written arguments went back
        // as they were with every later request, and a server that checks them refused each one.
        string? sent = null;
        using var handler = new SingleResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"model\":\"local\",\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}]}",
                Encoding.UTF8, "application/json")
        }, request => sent = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        using var http = new HttpClient(handler);

        await new LmStudioChatClient(http).CompleteAsync(new AiChatRequest(
            "http://localhost:1234/v1",
            "local",
            [
                AiChatMessage.User("draw"),
                AiChatMessage.Assistant(null, [new AiToolCall("call_1", "add_line", cutOff), new AiToolCall("call_2", "add_circle", "{\"radius\":2}")]),
                AiChatMessage.Tool("call_1", "The call was cut off."),
                AiChatMessage.Tool("call_2", "done")
            ],
            [],
            OnContentDelta: _ => ValueTask.CompletedTask));

        using var body = System.Text.Json.JsonDocument.Parse(sent!);
        var calls = body.RootElement.GetProperty("messages")[1].GetProperty("tool_calls");
        Assert.Equal("{}", calls[0].GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal("{\"radius\":2}", calls[1].GetProperty("function").GetProperty("arguments").GetString());
    }

    private sealed class SingleResponseHandler(Func<HttpResponseMessage> factory, Action<HttpRequestMessage>? observe = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            observe?.Invoke(request);
            return Task.FromResult(factory());
        }
    }
}
