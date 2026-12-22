using System.Net;
using System.Text;
using ArturRios.Fortuna.Integration.Ingestion;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Integration.Tests.Billing;

public sealed class PluggyItemGatewayTests
{
    private const string ItemId = "1b0f3cd5-c902-4836-b68b-04cbd847f99a";

    [UnitTheory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task GivenItemDeletedOrAlreadyGone_WhenDeleted_ThenGone(HttpStatusCode status)
    {
        var handler = new RecordingHandler(
            Response(HttpStatusCode.OK, "{\"apiKey\":\"api-key\"}"),
            Response(status, "{}"));

        var gone = await Gateway(handler).DeleteAsync(ItemId, CancellationToken.None);

        Assert.True(gone);
        Assert.Equal(2, handler.Requests.Count);
        var delete = handler.Requests[1];
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Equal(new Uri($"https://pluggy.example/items/{ItemId}"), delete.Uri);
        Assert.Equal("api-key", delete.ApiKey);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task GivenPluggyRefusesOrFails_WhenDeleted_ThenNotGone(HttpStatusCode status)
    {
        var handler = new RecordingHandler(
            Response(HttpStatusCode.OK, "{\"apiKey\":\"api-key\"}"),
            Response(status, "{}"));

        Assert.False(await Gateway(handler).DeleteAsync(ItemId, CancellationToken.None));
    }

    [UnitFact]
    public async Task GivenCredentialsRejectedOrPluggyUnreachable_WhenDeleted_ThenNotGone()
    {
        var rejected = await Gateway(new RecordingHandler(Response(HttpStatusCode.Unauthorized, "{}")))
            .DeleteAsync(ItemId, CancellationToken.None);
        var unreachable = await Gateway(new RecordingHandler { Throw = true })
            .DeleteAsync(ItemId, CancellationToken.None);

        Assert.False(rejected);
        Assert.False(unreachable);
    }

    [UnitFact]
    public async Task GivenPluggyNotConfigured_WhenDeleted_ThenNotGoneAndNothingSent()
    {
        var handler = new RecordingHandler();
        var gateway = new PluggyItemGateway(
            new HttpClient(handler) { BaseAddress = new Uri("https://pluggy.example/") },
            new PluggySourceOptions(null, null, null, true));

        Assert.False(await gateway.DeleteAsync(ItemId, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    private static PluggyItemGateway Gateway(HttpMessageHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://pluggy.example/") },
        new PluggySourceOptions("client", "secret", new Uri("https://pluggy.example/"), true));

    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed record SentRequest(HttpMethod Method, Uri? Uri, string? ApiKey);

    private sealed class RecordingHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> queue = new(responses);

        public bool Throw { get; init; }
        public List<SentRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (Throw)
            {
                throw new HttpRequestException("Pluggy is unreachable.");
            }

            Requests.Add(new SentRequest(
                request.Method,
                request.RequestUri,
                request.Headers.TryGetValues("X-API-KEY", out var keys) ? keys.Single() : null));

            return Task.FromResult(queue.Dequeue());
        }
    }
}
