using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>An erasure cancels a live paid subscription at Moneta first (UC-78 AF-06, FR-BL-20).</summary>
[Collection("Billing")]
public sealed class ErasureBillingTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenLivePaid_WhenErased_ThenCancelledImmediatelyThenErased()
    {
        var fake = new FakeBillingProvider();
        await using var factory = Start(fake);
        var user = await SeedUserAsync(factory, withPaid: true);
        await SeedConnectionAsync(factory, user.Id, "item-erased");
        using var client = Admin(factory);

        var response = await Erase(client, user.PublicId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["sub_erase"], fake.CanceledSubscriptions);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await context.UserProfiles.AnyAsync(item => item.Id == user.Id));
        Assert.False(await context.Subscriptions.AnyAsync(item => item.UserId == user.Id));
        var deletion = Assert.Single(await context.PluggyItemDeletions.ToListAsync());
        Assert.Equal("item-erased", deletion.ExternalReference);
        Assert.NotNull(deletion.CompletedAt);
        Assert.Equal(
            ["item-erased"],
            ((FakePluggyItemGateway)factory.Services.GetRequiredService<IPluggyItemGateway>()).Deleted);
    }

    [FunctionalFact]
    public async Task GivenMonetaDown_WhenErasedWithLivePaid_Then503AndNothingErased()
    {
        var fake = new FakeBillingProvider
        {
            CancelSubscriptionResult = BillingResult<bool>.Unavailable()
        };
        await using var factory = Start(fake);
        var user = await SeedUserAsync(factory, withPaid: true);
        await SeedConnectionAsync(factory, user.Id, "item-kept");
        using var client = Admin(factory);

        var response = await Erase(client, user.PublicId);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("billing-unavailable", root.GetProperty("data").GetProperty("code").GetString());
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await context.UserProfiles.AnyAsync(item => item.Id == user.Id));
        Assert.True(await context.Subscriptions.AnyAsync(item => item.UserId == user.Id));
        Assert.Empty(await context.PluggyItemDeletions.ToListAsync());
        Assert.All(
            await context.Connections.Where(item => item.UserId == user.Id).ToListAsync(),
            connection => Assert.NotEqual(ConnectionStatus.Revoked, connection.Status));
    }

    [FunctionalFact]
    public async Task GivenMonetaDown_WhenSelfErasedWithLivePaid_Then503AndNothingErased()
    {
        var fake = new FakeBillingProvider { CancelSubscriptionResult = BillingResult<bool>.Unavailable() };
        await using var factory = Start(fake);
        var subject = Guid.NewGuid();
        using var client = factory.CreateClient();
        BillingTestHost.Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        long userId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            userId = (await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"))).Id;
            var subscription = Subscription.ForUser(userId);
            var now = DateTimeOffset.UtcNow;
            subscription.Apply(
                new SubscriptionSnapshot(
                    "sub_self", "cus_1", SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly,
                    now.AddDays(10), false, null, null, null),
                now.AddMinutes(-5), now, 30);
            context.Subscriptions.Add(subscription);
            await context.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync("/api/me/erasure", new { Confirmation = "ERASE" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("billing-unavailable", root.GetProperty("data").GetProperty("code").GetString());
        await using var check = factory.Services.CreateAsyncScope();
        Assert.True(await check.ServiceProvider.GetRequiredService<AppDbContext>().UserProfiles
            .AnyAsync(item => item.Id == userId));
    }

    [FunctionalFact]
    public async Task GivenMonetaRefusesCancelOfOneItCancelled_WhenErased_ThenErased()
    {
        var fake = new FakeBillingProvider
        {
            CancelSubscriptionResult = BillingResult<bool>.Rejected("subscription_canceled"),
            SubscriptionStateResult =
                BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.Canceled)
        };
        await using var factory = Start(fake);
        var user = await SeedUserAsync(factory, withPaid: true);
        using var client = Admin(factory);

        var response = await Erase(client, user.PublicId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["sub_erase"], fake.SubscriptionStateReads);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserProfiles
            .AnyAsync(item => item.Id == user.Id));
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenMonetaRefusesCancelAndCannotSayOrSaysLive_WhenErased_Then503AndNothingErased(bool live)
    {
        var fake = new FakeBillingProvider
        {
            CancelSubscriptionResult = BillingResult<bool>.Rejected("invalid_request"),
            SubscriptionStateResult = live
                ? BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.NotCanceled)
                : BillingResult<SubscriptionCancellationStates>.Unavailable()
        };
        await using var factory = Start(fake);
        var user = await SeedUserAsync(factory, withPaid: true);
        using var client = Admin(factory);

        var response = await Erase(client, user.PublicId);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("billing-unavailable", root.GetProperty("data").GetProperty("code").GetString());
        Assert.Equal(["sub_erase"], fake.SubscriptionStateReads);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserProfiles
            .AnyAsync(item => item.Id == user.Id));
    }

    [FunctionalFact]
    public async Task GivenGrant_WhenErased_ThenMonetaNotAskedAndErased()
    {
        var fake = new FakeBillingProvider();
        await using var factory = Start(fake);
        var user = await SeedUserAsync(factory, withPaid: false);
        using var client = Admin(factory);

        var response = await Erase(client, user.PublicId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(fake.CanceledSubscriptions);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserProfiles
            .AnyAsync(item => item.Id == user.Id));
    }

    private WebApplicationFactory<Program> Start(FakeBillingProvider fake) =>
        BillingTestHost.Start(database, services => services.AddSingleton<IBillingProvider>(fake));

    private static Task<HttpResponseMessage> Erase(HttpClient client, Guid id) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/users/{id}")
        {
            Content = JsonContent.Create(new { Confirmation = "ERASE" })
        });

    private static HttpClient Admin(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        BillingTestHost.Authorize(client, Guid.NewGuid(), HeimdallRoles.SystemAdmin);

        return client;
    }

    private static async Task<UserProfile> SeedUserAsync(WebApplicationFactory<Program> factory, bool withPaid)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");
        var profile = new UserProfile(Guid.NewGuid(), "Erased Person", currency, DateTimeOffset.UtcNow.AddDays(-90));
        context.UserProfiles.Add(profile);
        await context.SaveChangesAsync();
        var subscription = Subscription.ForUser(profile.Id);
        var now = DateTimeOffset.UtcNow;
        if (withPaid)
        {
            subscription.Apply(
                new SubscriptionSnapshot(
                    "sub_erase", "cus_1", SubscriptionState.Active, Plan.SyncOpenFinance, BillingPeriod.Monthly,
                    now.AddDays(10), false, null, null, null),
                now.AddMinutes(-5), now, 30);
        }
        else
        {
            subscription.Grant(Plan.Sync, null, now);
        }

        context.Subscriptions.Add(subscription);
        await context.SaveChangesAsync();

        return profile;
    }

    private static async Task SeedConnectionAsync(WebApplicationFactory<Program> factory, long userId, string item)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        context.Connections.Add(new Connection(
            await context.UserProfiles.SingleAsync(user => user.Id == userId),
            TransactionSourceType.Pluggy, item, [1], DateTimeOffset.UtcNow.AddDays(-3)));
        await context.SaveChangesAsync();
    }
}
