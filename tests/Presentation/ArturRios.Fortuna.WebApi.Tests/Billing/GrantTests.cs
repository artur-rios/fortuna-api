using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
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

/// <summary>The administrator's user list and plan grants (UC-90, FR-BL-19, FR-BL-22, FR-BL-23).</summary>
[Collection("Billing")]
public sealed class GrantTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenAdmin_WhenUsersListed_ThenNamesEmailsAndSubscriptionsWithoutFinancialData()
    {
        await using var factory = BillingTestHost.Start(database);
        var paid = await SeedUserAsync(factory, "paid@example.test", "Paying Person");
        await SeedUserAsync(factory, "free@example.test", "Free Person");
        await SeedSubscriptionAsync(factory, paid.Id, subscription =>
            subscription.Apply(
                new SubscriptionSnapshot(
                    "sub_1", "cus_1", SubscriptionState.Active, Plan.SyncOpenFinance, BillingPeriod.Monthly,
                    DateTimeOffset.UtcNow.AddDays(10), false, null, null, null),
                DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow, 30));
        await SeedAccountAsync(factory, paid.Id, "Secret Checking Account", 98765.43m);
        using var client = Admin(factory);

        var response = await client.GetAsync("/api/users?pageNumber=1&pageSize=50");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Secret Checking Account", body, StringComparison.Ordinal);
        Assert.DoesNotContain("98765", body, StringComparison.Ordinal);
        var items = JsonDocument.Parse(body).RootElement.GetProperty("data").EnumerateArray().ToArray();
        var row = Assert.Single(items, item => item.GetProperty("email").GetString() == "paid@example.test");
        Assert.Equal("Paying Person", row.GetProperty("displayName").GetString());
        Assert.NotEqual(JsonValueKind.Null, row.GetProperty("createdAt").ValueKind);
        var subscription = row.GetProperty("subscription");
        Assert.Equal("Paid", subscription.GetProperty("source").GetString());
        Assert.Equal("SyncOpenFinance", subscription.GetProperty("plan").GetString());
        Assert.Equal("Active", subscription.GetProperty("state").GetString());
        var free = Assert.Single(items, item => item.GetProperty("email").GetString() == "free@example.test");
        Assert.True(!free.TryGetProperty("subscription", out var none) || none.ValueKind == JsonValueKind.Null);
    }

    [FunctionalFact]
    public async Task GivenManyUsers_WhenUsersListedByPage_ThenPaged()
    {
        await using var factory = BillingTestHost.Start(database);
        for (var index = 0; index < 3; index++)
        {
            await SeedUserAsync(factory, $"user{index}@example.test", $"User {index}");
        }

        using var client = Admin(factory);

        var response = await client.GetAsync("/api/users?pageNumber=2&pageSize=2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        // The three seeded users and the administrator's own profile, oldest first: the last two are on page 2.
        Assert.Equal(2, root.GetProperty("data").GetArrayLength());
        Assert.Equal(4, root.GetProperty("totalItems").GetInt32());
    }

    [FunctionalFact]
    public async Task GivenUser_WhenUsersListed_Then403()
    {
        await using var factory = BillingTestHost.Start(database);
        using var client = await SubscribedUserAsync(factory);

        var response = await client.GetAsync("/api/users");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenUserWithoutPlan_WhenAdminRoutes_Then403NotSubscriptionRequired()
    {
        await using var factory = BillingTestHost.Start(database);
        using var client = factory.CreateClient();
        BillingTestHost.Authorize(client, Guid.NewGuid(), HeimdallRoles.User);
        var id = Guid.NewGuid();

        var list = await client.GetAsync("/api/users");
        var put = await client.PutAsJsonAsync($"/api/users/{id}/grant", new { plan = "Sync" });
        var delete = await client.DeleteAsync($"/api/users/{id}/grant");
        var erase = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/users/{id}")
        {
            Content = JsonContent.Create(new { Confirmation = "ERASE" })
        });

        Assert.All(
            new[] { list, put, delete, erase },
            response => Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode));
    }

    [FunctionalFact]
    public async Task GivenPaymentsOff_WhenUsersListed_ThenListedWithoutSubscriptions()
    {
        await using var factory = BillingTestHost.Start(database, settings: Off());
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        await SeedSubscriptionAsync(factory, user.Id, subscription =>
            subscription.Grant(Plan.Sync, null, DateTimeOffset.UtcNow));
        using var client = Admin(factory);

        var response = await client.GetAsync("/api/users");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = Assert.Single(
            JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data").EnumerateArray(),
            item => item.GetProperty("email").GetString() == "a@example.test");
        Assert.True(!row.TryGetProperty("subscription", out var none) || none.ValueKind == JsonValueKind.Null);
    }

    [FunctionalFact]
    public async Task GivenUserWithoutSubscription_WhenGranted_ThenActiveGrantAdmitsServer()
    {
        await using var factory = BillingTestHost.Start(database);
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        using var client = Admin(factory);
        var until = DateTimeOffset.UtcNow.AddDays(20);

        var response = await client.PutAsJsonAsync($"/api/users/{user.PublicId}/grant", new { plan = "SyncOpenFinance", until });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await SubscriptionAsync(factory, user.Id);
        Assert.NotNull(stored);
        Assert.Equal(SubscriptionSource.Grant, stored.Source);
        Assert.Equal(Plan.SyncOpenFinance, stored.Plan);
        Assert.Equal(SubscriptionState.Active, stored.State);
        Assert.True(stored.AdmitsServer);
        Assert.NotNull(stored.CurrentPeriodEndsAt);
    }

    [FunctionalFact]
    public async Task GivenEndedSubscription_WhenGranted_ThenDeletionCancelled()
    {
        await using var factory = BillingTestHost.Start(database);
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        await SeedSubscriptionAsync(factory, user.Id, subscription =>
        {
            subscription.Grant(Plan.Sync, null, DateTimeOffset.UtcNow.AddDays(-5));
            subscription.End(DateTimeOffset.UtcNow.AddDays(-1), 30);
        });
        using var client = Admin(factory);

        var response = await client.PutAsJsonAsync($"/api/users/{user.PublicId}/grant", new { plan = "Sync" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await SubscriptionAsync(factory, user.Id);
        Assert.Equal(SubscriptionState.Active, stored!.State);
        Assert.Null(stored.DataDeletesAt);
        Assert.Null(stored.EndedAt);
    }

    [FunctionalFact]
    public async Task GivenLivePaid_WhenGranted_Then409PaidSubscriptionLive()
    {
        await using var factory = BillingTestHost.Start(database);
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        await SeedSubscriptionAsync(factory, user.Id, PaidActive);
        using var client = Admin(factory);

        var response = await client.PutAsJsonAsync($"/api/users/{user.PublicId}/grant", new { plan = "Sync" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("paid-subscription-live", root.GetProperty("data").GetProperty("code").GetString());
        Assert.Equal(SubscriptionSource.Paid, (await SubscriptionAsync(factory, user.Id))!.Source);
    }

    [FunctionalFact]
    public async Task GivenPastUntil_WhenGranted_Then400()
    {
        await using var factory = BillingTestHost.Start(database);
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        using var client = Admin(factory);

        var response = await client.PutAsJsonAsync(
            $"/api/users/{user.PublicId}/grant", new { plan = "Sync", until = DateTimeOffset.UtcNow.AddDays(-1) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await SubscriptionAsync(factory, user.Id));
    }

    [FunctionalFact]
    public async Task GivenUnknownPlanOrUser_WhenGranted_Then400Or404()
    {
        await using var factory = BillingTestHost.Start(database);
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        using var client = Admin(factory);

        var plan = await client.PutAsJsonAsync($"/api/users/{user.PublicId}/grant", new { plan = "99" });
        var missing = await client.PutAsJsonAsync($"/api/users/{Guid.NewGuid()}/grant", new { plan = "Sync" });

        Assert.Equal(HttpStatusCode.BadRequest, plan.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenGrant_WhenRemoved_ThenEndedWithDeletionDate()
    {
        await using var factory = BillingTestHost.Start(database);
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        await SeedSubscriptionAsync(factory, user.Id, subscription =>
            subscription.Grant(Plan.Sync, null, DateTimeOffset.UtcNow.AddDays(-5)));
        using var client = Admin(factory);

        var response = await client.DeleteAsync($"/api/users/{user.PublicId}/grant");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await SubscriptionAsync(factory, user.Id);
        Assert.Equal(SubscriptionState.Ended, stored!.State);
        Assert.NotNull(stored.DataDeletesAt);
        Assert.Contains(
            "a@example.test",
            ((FakeBillingEmailSender)factory.Services.GetRequiredService<IBillingEmailSender>())
            .Sent.Select(item => item.To));
    }

    [FunctionalFact]
    public async Task GivenOpenFinanceGrant_WhenChangedToSync_ThenConnectionsRemoved()
    {
        await using var factory = BillingTestHost.Start(database);
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        await SeedSubscriptionAsync(factory, user.Id, subscription =>
            subscription.Grant(Plan.SyncOpenFinance, null, DateTimeOffset.UtcNow.AddDays(-5)));
        await SeedConnectionAsync(factory, user.Id, "item-1");
        using var client = Admin(factory);

        var response = await client.PutAsJsonAsync($"/api/users/{user.PublicId}/grant", new { plan = "Sync" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.All(
            await context.Connections.Where(item => item.UserId == user.Id).ToListAsync(),
            connection => Assert.Equal(ConnectionStatus.Revoked, connection.Status));
        var deletion = Assert.Single(await context.PluggyItemDeletions.ToListAsync());
        Assert.Equal("item-1", deletion.ExternalReference);
        Assert.Equal(SubscriptionState.Active, (await SubscriptionAsync(factory, user.Id))!.State);
    }

    [FunctionalFact]
    public async Task GivenNoGrant_WhenRemoved_Then404()
    {
        await using var factory = BillingTestHost.Start(database);
        var none = await SeedUserAsync(factory, "a@example.test", "A");
        var paid = await SeedUserAsync(factory, "b@example.test", "B");
        await SeedSubscriptionAsync(factory, paid.Id, PaidActive);
        using var client = Admin(factory);

        var noSubscription = await client.DeleteAsync($"/api/users/{none.PublicId}/grant");
        var paidUser = await client.DeleteAsync($"/api/users/{paid.PublicId}/grant");
        var unknown = await client.DeleteAsync($"/api/users/{Guid.NewGuid()}/grant");

        Assert.Equal(HttpStatusCode.NotFound, noSubscription.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, paidUser.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(SubscriptionState.Active, (await SubscriptionAsync(factory, paid.Id))!.State);
    }

    [FunctionalFact]
    public async Task GivenUser_WhenGrantRoutes_Then403()
    {
        await using var factory = BillingTestHost.Start(database);
        using var client = await SubscribedUserAsync(factory);

        var put = await client.PutAsJsonAsync($"/api/users/{Guid.NewGuid()}/grant", new { plan = "Sync" });
        var delete = await client.DeleteAsync($"/api/users/{Guid.NewGuid()}/grant");

        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenPaymentsOff_WhenGrantRoutes_Then404()
    {
        await using var factory = BillingTestHost.Start(database, settings: Off());
        var user = await SeedUserAsync(factory, "a@example.test", "A");
        using var client = Admin(factory);

        var put = await client.PutAsJsonAsync($"/api/users/{user.PublicId}/grant", new { plan = "Sync" });
        var invalid = await client.PutAsJsonAsync($"/api/users/{user.PublicId}/grant", new { plan = "99" });
        var delete = await client.DeleteAsync($"/api/users/{user.PublicId}/grant");

        Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
        Assert.Null(await SubscriptionAsync(factory, user.Id));
    }

    private static readonly Action<Subscription> PaidActive = subscription =>
        subscription.Apply(
            new SubscriptionSnapshot(
                "sub_1", "cus_1", SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly,
                DateTimeOffset.UtcNow.AddDays(10), false, null, null, null),
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow, 30);

    private static Dictionary<string, string?> Off() => new() { ["FORTUNA_PAYMENTS_ENABLED"] = "false" };

    /// <summary>A signed-in user holding a grant, so the subscription gate lets the role check answer.</summary>
    private static async Task<HttpClient> SubscribedUserAsync(WebApplicationFactory<Program> factory)
    {
        var subject = Guid.NewGuid();
        var client = factory.CreateClient();
        BillingTestHost.Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profile = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        var subscription = Subscription.ForUser(profile.Id);
        subscription.Grant(Plan.Sync, null, DateTimeOffset.UtcNow);
        context.Subscriptions.Add(subscription);
        await context.SaveChangesAsync();

        return client;
    }

    private static HttpClient Admin(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        BillingTestHost.Authorize(client, Guid.NewGuid(), HeimdallRoles.SystemAdmin);

        return client;
    }

    private static async Task<UserProfile> SeedUserAsync(
        WebApplicationFactory<Program> factory, string email, string name)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");
        var profile = new UserProfile(Guid.NewGuid(), name, currency, DateTimeOffset.UtcNow.AddDays(-90));
        profile.RecordEmail(email);
        context.UserProfiles.Add(profile);
        await context.SaveChangesAsync();

        return profile;
    }

    private static async Task SeedSubscriptionAsync(
        WebApplicationFactory<Program> factory, long userId, Action<Subscription> shape)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = Subscription.ForUser(userId);
        shape(subscription);
        context.Subscriptions.Add(subscription);
        await context.SaveChangesAsync();
    }

    private static async Task SeedAccountAsync(
        WebApplicationFactory<Program> factory, long userId, string name, decimal balance)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");
        var user = await context.UserProfiles.SingleAsync(item => item.Id == userId);
        context.FinancialAccounts.Add(new FinancialAccount(
            user, name, null, FinancialAccountType.Checking, currency, balance, DateTimeOffset.UtcNow.AddDays(-30)));
        await context.SaveChangesAsync();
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

    private static async Task<Subscription?> SubscriptionAsync(WebApplicationFactory<Program> factory, long userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Subscriptions
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId);
    }
}
