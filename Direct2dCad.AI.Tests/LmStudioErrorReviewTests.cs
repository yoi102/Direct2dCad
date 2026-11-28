using System.Net;
using System.Text;
using Direct2dCad.AI.Contracts;
using Direct2dCad.AI.LmStudio;

namespace Direct2dCad.AI.Tests;

/// <summary>A server error is one short line; what the server said is kept apart, truncated, for a details view.</summary>
public sealed class LmStudioErrorReviewTests
{
    [Fact]
    public async Task AnErrorResponseKeepsTheServerTextOutOfTheMessage()
    {
        var response = "{\"error\":\"" + new string('e', 3000) + "\"}";
        var client = new LmStudioChatClient(new HttpClient(new Responder(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(response, Encoding.UTF8, "application/json")
        })));

        var exception = await Assert.ThrowsAsync<AiServiceException>(() => client.CompleteAsync(
            new AiChatRequest("http://localhost:1234/v1", "local-model", [AiChatMessage.User("hello")], [])));

        Assert.Equal("LM Studio returned 500 (Internal Server Error).", exception.Message);
        Assert.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);
        Assert.Equal("Internal Server Error", exception.ReasonPhrase);
        Assert.Equal(AiServiceException.MaximumServerResponseLength, exception.ServerResponse!.Length);
        Assert.StartsWith("{\"error\":\"eee", exception.ServerResponse, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnErrorInTheStreamIsAServiceErrorWithItsDetails()
    {
        const string events = "data: {\"error\":{\"message\":\"model unloaded\"}}\n\n";
        var client = new LmStudioChatClient(new HttpClient(new Responder(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(events, Encoding.UTF8, "text/event-stream")
        })));

        var exception = await Assert.ThrowsAsync<AiServiceException>(() => client.CompleteAsync(new AiChatRequest(
            "http://localhost:1234/v1", "local-model", [AiChatMessage.User("draw")], [],
            OnContentDelta: _ => ValueTask.CompletedTask)));

        Assert.Equal("LM Studio stopped the response with an error.", exception.Message);
        Assert.Null(exception.StatusCode);
        Assert.Equal("model unloaded", exception.ServerResponse);
    }

    [Fact]
    public void AnEmptyServerTextLeavesNoDetails()
    {
        Assert.Null(new AiServiceException("failed", HttpStatusCode.BadGateway, " ", "  ").ServerResponse);
        Assert.Null(new AiServiceException("failed", HttpStatusCode.BadGateway, " ", "  ").ReasonPhrase);
    }

    [Fact]
    public async Task EmptyReasonPhraseAndTruncateEdgeCasesAreHandledCleanly()
    {
        var client = new LmStudioChatClient(new HttpClient(new Responder(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            ReasonPhrase = string.Empty,
            Content = new StringContent("bad", Encoding.UTF8, "text/plain")
        })));
        var exception = await Assert.ThrowsAsync<AiServiceException>(() => client.CompleteAsync(
            new AiChatRequest("http://localhost:1234/v1", "local-model", [AiChatMessage.User("hello")], [])));
        Assert.Equal("LM Studio returned 500.", exception.Message);

        Assert.Throws<ArgumentOutOfRangeException>(() => AiServiceException.Truncate("abc", 0));
        Assert.Equal("…", AiServiceException.Truncate("abc", 1));
        // Surrogate pair (😀 = 2 UTF-16 code units) must not leave a lone high surrogate before the ellipsis.
        var truncated = AiServiceException.Truncate("ab😀cd", 4);
        Assert.Equal("ab…", truncated);
    }

    [Fact]
    public async Task StreamingNullErrorFieldIsIgnored()
    {
        const string events =
            "data: {\"model\":\"local\",\"error\":null,\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";
        var client = new LmStudioChatClient(new HttpClient(new Responder(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(events, Encoding.UTF8, "text/event-stream")
        })));

        var completion = await client.CompleteAsync(new AiChatRequest(
            "http://localhost:1234/v1", "local", [AiChatMessage.User("hi")], [],
            OnContentDelta: _ => ValueTask.CompletedTask));

        Assert.Equal("ok", completion.Content);
    }

    private sealed class Responder(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond());
    }
}
