using System.Net;
using System.Text;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.WebApi.Tests.Billing.Moneta;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>
///     The daily run and the effects of a Moneta event as the API registers them, on PostgreSQL: the stores, the
///     purge and the effects are the real ones; only Hermes, Pluggy and Moneta are fakes.
/// </summary>
[Collection("Billing")]
public sealed class BillingRunWiringTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenGrantPastEndAndDeletionDue_WhenRunResolvedAndExecuted_ThenEndedEmailedAndDataDeleted()
    {
        await using var factory = BillingTestHost.Start(database);
        var now = DateTimeOffset.UtcNow;
        var lapsing = await ProfileAsync(factory, "lapsing@example.test");
        var leaving = await ProfileAsync(factory, "leaving@example.test");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var grant = Subscription.ForUser(lapsing.Id);
            grant.Grant(Plan.SyncOpenFinance, now.AddHours(-1), now.AddDays(-60));
            var ended = Subscription.ForUser(leaving.Id);
            ended.Grant(Plan.Sync, null, now.AddDays(-90));
            ended.End(now.AddDays(-31), 30);
            context.AddRange(grant, ended);
            context.Connections.Add(new Connection(
                await context.UserProfiles.SingleAsync(item => item.Id == lapsing.Id),
                TransactionSourceType.Pluggy, "item-lapsing", [1], now.AddDays(-60)));
            var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");
            context.FinancialAccounts.Add(new FinancialAccount(
                await context.UserProfiles.SingleAsync(item => item.Id == leaving.Id),
                "Checking", null, FinancialAccountType.Checking, currency, 0m, now.AddDays(-90)));
            await context.SaveChangesAsync();
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BillingRun>().ExecuteAsync(now, CancellationToken.None);
        }

        await using var assertion = factory.Services.CreateAsyncScope();
        var data = assertion.ServiceProvider.GetRequiredService<AppDbContext>();
        var lapsed = await data.Subscriptions.SingleAsync(item => item.UserId == lapsing.Id);
        Assert.Equal(SubscriptionState.Ended, lapsed.State);
        Assert.NotNull(lapsed.EndEmailSentAt);
        var connection = await data.Connections.SingleAsync(item => item.UserId == lapsing.Id);
        Assert.Equal(ConnectionStatus.Revoked, connection.Status);
        Assert.NotNull((await data.PluggyItemDeletions.SingleAsync()).CompletedAt);
        Assert.Equal(["item-lapsing"], Pluggy(factory).Deleted);
        Assert.Contains(Email(factory).Sent, sent => sent is ("ended", "lapsing@example.test", _));
        Assert.True(await data.UserProfiles.AnyAsync(item => item.Id == leaving.Id));
        Assert.False(await data.FinancialAccounts.AnyAsync(item => item.UserId == leaving.Id));
        Assert.NotNull((await data.Subscriptions.SingleAsync(item => item.UserId == leaving.Id)).DataDeletedAt);
    }

    [FunctionalFact]
    public async Task GivenSignedCancellation_WhenPosted_ThenConnectionsRevokedItemsDeletedAndEndEmailSent()
    {
        await using var factory = BillingTestHost.Start(database, moneta: true);
        using var client = factory.CreateClient();
        var profile = await ProfileAsync(factory, "member@example.test");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            context.Connections.Add(new Connection(
                await context.UserProfiles.SingleAsync(item => item.Id == profile.Id),
                TransactionSourceType.Pluggy, "item-member", [1], DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        var start = DateTimeOffset.UtcNow.AddHours(-1);
        Assert.Equal(HttpStatusCode.OK, await SendAsync(
            client, "subscription.created", "Active", "price_of_m", profile.PublicId, start));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(
            client, "subscription.canceled", "Canceled", "price_of_m", profile.PublicId, start.AddMinutes(1)));

        await using var assertion = factory.Services.CreateAsyncScope();
        var data = assertion.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await data.Subscriptions.SingleAsync(item => item.UserId == profile.Id);
        Assert.Equal(SubscriptionState.Ended, subscription.State);
        Assert.NotNull(subscription.EndEmailSentAt);
        Assert.Equal(
            ConnectionStatus.Revoked,
            (await data.Connections.SingleAsync(item => item.UserId == profile.Id)).Status);
        Assert.Equal(["item-member"], Pluggy(factory).Deleted);
        var sent = Assert.Single(Email(factory).Sent);
        Assert.Equal(("ended", "member@example.test"), (sent.Kind, sent.To));
        // PostgreSQL keeps microseconds; the email had the time before it was stored.
        Assert.Equal(subscription.DataDeletesAt!.Value, sent.DeletesAt, TimeSpan.FromMilliseconds(1));
    }

    private static FakeBillingEmailSender Email(WebApplicationFactory<Program> factory) =>
        (FakeBillingEmailSender)factory.Services.GetRequiredService<IBillingEmailSender>();

    private static FakePluggyItemGateway Pluggy(WebApplicationFactory<Program> factory) =>
        (FakePluggyItemGateway)factory.Services.GetRequiredService<IPluggyItemGateway>();

    private static async Task<HttpStatusCode> SendAsync(
        HttpClient client,
        string type,
        string state,
        string priceId,
        Guid reference,
        DateTimeOffset createdAt)
    {
        var eventId = $"evt_{Guid.NewGuid():N}";
        var body = MonetaPayloads.Subscription(type, state, "sub_1", priceId, reference.ToString(), createdAt, eventId);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/billing/moneta/webhook");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        foreach (var (name, value) in MonetaSigner.Sign(body, MonetaPayloads.Secret, DateTimeOffset.UtcNow, eventId))
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request);

        return response.StatusCode;
    }

    private static async Task<UserProfile> ProfileAsync(WebApplicationFactory<Program> factory, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");
        var profile = new UserProfile(Guid.NewGuid(), "Billing User", currency, DateTimeOffset.UtcNow.AddDays(-90));
        profile.RecordEmail(email);
        context.UserProfiles.Add(profile);
        await context.SaveChangesAsync();

        return profile;
    }
}
