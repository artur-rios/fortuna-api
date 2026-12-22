using System.Net;
using ArturRios.Fortuna.Integration.Email;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Integration.Tests.Billing;

public sealed class HermesClientTests
{
    private const string Key = "hermes-secret-key";
    private const string Address = "person@example.test";

    private static readonly EmailMessage Message = new(Address, "Your Fortuna subscription has ended", "Body text.");

    private readonly RecordingLogger<HermesClient> logger = new();

    [UnitFact]
    public async Task GivenMessage_WhenHermesAccepts_ThenAcceptedAndPostedWithKey()
    {
        var handler = new StubHandler(HttpStatusCode.Accepted);

        var outcome = await Client(handler).SendAsync(Message, CancellationToken.None);

        Assert.Equal(EmailDeliveryOutcome.Accepted, outcome);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(new Uri("https://hermes.test/api/emails"), handler.Uri);
        Assert.Equal("Bearer", handler.Scheme);
        Assert.Equal(Key, handler.Parameter);
        Assert.Equal(
            """{"to":"person@example.test","subject":"Your Fortuna subscription has ended","body":"Body text."}""",
            handler.Body);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task GivenLimitOrFailureAtHermes_WhenSent_ThenRetryLater(HttpStatusCode status)
    {
        var outcome = await Client(new StubHandler(status)).SendAsync(Message, CancellationToken.None);

        Assert.Equal(EmailDeliveryOutcome.RetryLater, outcome);
    }

    [UnitFact]
    public async Task GivenHermesUnreachable_WhenSent_ThenRetryLater()
    {
        var outcome = await Client(new StubHandler(HttpStatusCode.OK) { Throw = true })
            .SendAsync(Message, CancellationToken.None);

        Assert.Equal(EmailDeliveryOutcome.RetryLater, outcome);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task GivenRefusal_WhenSent_ThenRefusedWithoutLoggingAddressBodyOrKey(HttpStatusCode status)
    {
        var outcome = await Client(new StubHandler(status)).SendAsync(Message, CancellationToken.None);

        Assert.Equal(EmailDeliveryOutcome.Refused, outcome);
        Assert.NotEmpty(logger.Lines);
        Assert.DoesNotContain(logger.Lines, line => line.Contains(Address, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Lines, line => line.Contains("Body text", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Lines, line => line.Contains(Key, StringComparison.Ordinal));
    }

    [UnitFact]
    public async Task GivenEndedEmail_WhenSentThroughSender_ThenSubjectAndBodyComposedAndAccepted()
    {
        var handler = new StubHandler(HttpStatusCode.Accepted);
        var sender = new HermesBillingEmailSender(Client(handler));

        var accepted = await sender.SendEndedAsync(
            Address, "Ana", DateTimeOffset.Parse("2027-01-18T03:00:00Z"), CancellationToken.None);

        Assert.True(accepted);
        Assert.Contains("\"subject\":\"Your Fortuna subscription has ended\"", handler.Body);
        Assert.Contains("2027-01-18", handler.Body);
    }

    [UnitFact]
    public async Task GivenHermesDown_WhenWarningSentThroughSender_ThenNotAccepted()
    {
        var sender = new HermesBillingEmailSender(Client(new StubHandler(HttpStatusCode.ServiceUnavailable)));

        var accepted = await sender.SendWarningAsync(
            Address, "Ana", DateTimeOffset.Parse("2027-01-18T03:00:00Z"), CancellationToken.None);

        Assert.False(accepted);
    }

    private HermesClient Client(StubHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://hermes.test/") },
        new BillingOptions(true, 30, 7, new Uri("https://hermes.test/"), Key),
        logger);

    private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public bool Throw { get; init; }
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Scheme { get; private set; }
        public string? Parameter { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (Throw)
            {
                throw new HttpRequestException("Hermes is unreachable.");
            }

            Method = request.Method;
            Uri = request.RequestUri;
            Scheme = request.Headers.Authorization?.Scheme;
            Parameter = request.Headers.Authorization?.Parameter;
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(status);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + exception);
    }
}
