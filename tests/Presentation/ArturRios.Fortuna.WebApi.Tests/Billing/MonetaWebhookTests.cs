using System.Net;
using System.Text;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.WebApi.Tests.Billing.Moneta;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>
///     POST /api/billing/moneta/webhook (UC-89, FR-BL-06) end to end: the API runs with <c>ArturRios.Billing.Moneta</c>
///     registered from the <c>FORTUNA_MONETA_*</c> test settings, and each request is a subscription event signed the
///     way Moneta signs it, its reference (the profile's public id) proved with the webhook secret. Reading a webhook
///     calls nothing at Moneta.
/// </summary>
[Collection("Billing")]
public sealed class MonetaWebhookTests : IAsyncLifetime
{
    private const string Route = "/api/billing/moneta/webhook";

    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow.AddHours(-1);

    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenSignedActivation_WhenPosted_ThenProfileSubscribedPaid()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory);

        var (status, eventId) = await SendAsync(
            client, "subscription.created", "Active", "sub_1", profile.PublicId.ToString(), Start);

        Assert.Equal(HttpStatusCode.OK, status);
        var subscription = await SubscriptionAsync(factory, profile.Id);
        Assert.NotNull(subscription);
        Assert.Equal(SubscriptionSource.Paid, subscription.Source);
        Assert.Equal(SubscriptionState.Active, subscription.State);
        Assert.Equal(Plan.Sync, subscription.Plan);
        Assert.Equal(BillingPeriod.Monthly, subscription.Period);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
        Assert.Equal("cus_fortuna", subscription.ProviderCustomerId);
        var recorded = Assert.Single(await EventsAsync(factory));
        Assert.Equal(("moneta", eventId, "subscription.created"), (recorded.Provider, recorded.ProviderEventId, recorded.EventType));
        Assert.Equal(profile.Id, recorded.UserId);
        Assert.True(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenBadSignature_WhenPosted_Then401AndNothingRecorded()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory);
        var eventId = NewId("evt");
        var body = MonetaPayloads.Subscription(
            "subscription.created", "Active", "sub_1", "price_sync_m", profile.PublicId.ToString(), Start, eventId);
        var forged = MonetaSigner.Sign(
            body, "whsec_" + Convert.ToBase64String("another-secret"u8.ToArray()), DateTimeOffset.UtcNow, eventId);

        var forgedStatus = await PostAsync(client, body, eventId, forged);
        var unsignedStatus = await PostAsync(client, body, eventId, new Dictionary<string, string>());

        Assert.Equal(HttpStatusCode.Unauthorized, forgedStatus);
        Assert.Equal(HttpStatusCode.Unauthorized, unsignedStatus);
        Assert.Empty(await EventsAsync(factory));
        Assert.Null(await SubscriptionAsync(factory, profile.Id));
    }

    [FunctionalFact]
    public async Task GivenUnreadableBody_WhenPosted_Then400()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var eventId = NewId("evt");

        var status = await PostAsync(client, "{\"not\":\"an event\"}", eventId);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(await EventsAsync(factory));
    }

    [FunctionalFact]
    public async Task GivenSameEventTwice_WhenPosted_ThenAppliedOnce()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory);
        var eventId = NewId("evt");
        var body = MonetaPayloads.Subscription(
            "subscription.created", "Active", "sub_1", "price_sync_m", profile.PublicId.ToString(), Start, eventId);

        var first = await PostAsync(client, body, eventId);
        var before = await SubscriptionAsync(factory, profile.Id);
        var second = await PostAsync(client, body, eventId);

        Assert.Equal(HttpStatusCode.OK, first);
        Assert.Equal(HttpStatusCode.OK, second);
        Assert.Single(await EventsAsync(factory));
        var after = await SubscriptionAsync(factory, profile.Id);
        Assert.Equal(before!.UpdatedAt, after!.UpdatedAt);
    }

    [FunctionalFact]
    public async Task GivenNewerCancelThenOlderUpdate_WhenPosted_ThenStaysEnded()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory);
        var reference = profile.PublicId.ToString();
        await SendAsync(client, "subscription.created", "Active", "sub_1", reference, Start);
        await SendAsync(client, "subscription.canceled", "Canceled", "sub_1", reference, Start.AddMinutes(10));

        var (status, olderId) = await SendAsync(
            client, "subscription.updated", "Active", "sub_1", reference, Start.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, status);
        var subscription = await SubscriptionAsync(factory, profile.Id);
        Assert.Equal(SubscriptionState.Ended, subscription!.State);
        Assert.NotNull(subscription.DataDeletesAt);
        var older = (await EventsAsync(factory)).Single(item => item.ProviderEventId == olderId);
        Assert.Equal(profile.Id, older.UserId);
        Assert.False(older.Applied);
    }

    [FunctionalFact]
    public async Task GivenEventForAnotherApp_WhenPosted_Then200AndNothingRecorded()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        await ProfileAsync(factory);

        var (unknownReference, _) = await SendAsync(
            client, "subscription.created", "Active", "sub_other", Guid.NewGuid().ToString(), Start,
            priceId: "price_other_app");
        var (noReference, _) = await SendAsync(
            client, "subscription.updated", "PastDue", "sub_other", null, Start.AddMinutes(1),
            priceId: "price_other_app");
        var (notAGuid, _) = await SendAsync(
            client, "subscription.updated", "Active", "sub_other", "account-42", Start.AddMinutes(2));

        Assert.Equal(HttpStatusCode.OK, unknownReference);
        Assert.Equal(HttpStatusCode.OK, noReference);
        Assert.Equal(HttpStatusCode.OK, notAGuid);
        Assert.Empty(await EventsAsync(factory));
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<AppDbContext>().Subscriptions.ToListAsync());
    }

    [FunctionalFact]
    public async Task GivenIncompleteState_WhenPosted_ThenRecordedNotApplied()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory);

        var (status, eventId) = await SendAsync(
            client, "subscription.created", "Incomplete", "sub_1", profile.PublicId.ToString(), Start);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(await SubscriptionAsync(factory, profile.Id));
        var recorded = Assert.Single(await EventsAsync(factory));
        Assert.Equal(eventId, recorded.ProviderEventId);
        Assert.Equal(profile.Id, recorded.UserId);
        Assert.False(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenSuspendedEvent_WhenPosted_ThenStateSuspended()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory);
        await SendAsync(
            client, "subscription.created", "Active", "sub_1", profile.PublicId.ToString(), Start,
            priceId: "price_of_y");

        // Moneta's later events need not carry the reference: the subscription id finds the profile.
        var (status, _) = await SendAsync(
            client, "subscription.suspended", "Suspended", "sub_1", null, Start.AddMinutes(1), priceId: "price_of_y");

        Assert.Equal(HttpStatusCode.OK, status);
        var subscription = await SubscriptionAsync(factory, profile.Id);
        Assert.Equal(SubscriptionState.Suspended, subscription!.State);
        Assert.Equal(Plan.SyncOpenFinance, subscription.Plan);
        Assert.Equal(BillingPeriod.Yearly, subscription.Period);
        Assert.Equal(2, (await EventsAsync(factory)).Count(item => item.Applied));
    }

    [FunctionalFact]
    public async Task GivenHeldSubscription_WhenCanceledOnUnknownPrice_ThenEnded()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory);
        await SendAsync(client, "subscription.created", "Active", "sub_1", profile.PublicId.ToString(), Start);

        // The price was removed from FORTUNA_MONETA_PRICE_IDS after the profile subscribed to it.
        var (status, eventId) = await SendAsync(
            client, "subscription.canceled", "Canceled", "sub_1", null, Start.AddMinutes(1),
            priceId: "price_retired");

        Assert.Equal(HttpStatusCode.OK, status);
        var subscription = await SubscriptionAsync(factory, profile.Id);
        Assert.Equal(SubscriptionState.Ended, subscription!.State);
        Assert.NotNull(subscription.EndedAt);
        Assert.NotNull(subscription.DataDeletesAt);
        Assert.Equal(Plan.Sync, subscription.Plan);
        Assert.Equal(BillingPeriod.Monthly, subscription.Period);
        Assert.True((await EventsAsync(factory)).Single(item => item.ProviderEventId == eventId).Applied);
    }

    [FunctionalFact]
    public async Task GivenPaymentsOff_WhenPosted_Then404()
    {
        await using var factory = BillingTestHost.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_PAYMENTS_ENABLED"] = "false" });
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory);

        var (status, _) = await SendAsync(
            client, "subscription.created", "Active", "sub_1", profile.PublicId.ToString(), Start);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Empty(await EventsAsync(factory));
    }

    [FunctionalFact]
    public async Task GivenAnotherProvider_WhenPosted_Then404()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var eventId = NewId("evt");
        var body = MonetaPayloads.Subscription(
            "subscription.created", "Active", "sub_1", "price_sync_m", Guid.NewGuid().ToString(), Start, eventId);

        var status = await PostAsync(client, body, eventId, route: "/api/billing/stripe/webhook");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Empty(await EventsAsync(factory));
    }

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}";

    /// <summary>Posts <paramref name="body" />, signed with the test secret unless other headers are given.</summary>
    private static async Task<HttpStatusCode> PostAsync(
        HttpClient client,
        string body,
        string eventId,
        IReadOnlyDictionary<string, string>? headers = null,
        string route = Route)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        foreach (var (name, value) in headers ??
                                      MonetaSigner.Sign(body, MonetaPayloads.Secret, DateTimeOffset.UtcNow, eventId))
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request);

        return response.StatusCode;
    }

    /// <summary>Sends one Moneta-signed subscription event; answers the status and the event's id.</summary>
    private static async Task<(HttpStatusCode Status, string EventId)> SendAsync(
        HttpClient client,
        string type,
        string state,
        string subscriptionId,
        string? reference,
        DateTimeOffset createdAt,
        string priceId = "price_sync_m")
    {
        var eventId = NewId("evt");
        var body = MonetaPayloads.Subscription(type, state, subscriptionId, priceId, reference, createdAt, eventId);

        return (await PostAsync(client, body, eventId), eventId);
    }

    private static async Task<UserProfile> ProfileAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");
        var profile = new UserProfile(Guid.NewGuid(), "Billing User", currency, DateTimeOffset.UtcNow);
        context.UserProfiles.Add(profile);
        await context.SaveChangesAsync();

        return profile;
    }

    private static async Task<Subscription?> SubscriptionAsync(WebApplicationFactory<Program> factory, long userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Subscriptions
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId);
    }

    private static async Task<List<BillingEvent>> EventsAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().BillingEvents
            .AsNoTracking()
            .ToListAsync();
    }
}
