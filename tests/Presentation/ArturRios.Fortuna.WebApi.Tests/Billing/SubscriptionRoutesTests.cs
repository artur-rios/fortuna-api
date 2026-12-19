using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>
///     The subscription routes (UC-84 to UC-88) end to end, with Moneta replaced by a <see cref="FakeBillingProvider" />
///     and Heimdall's person record by a stub.
/// </summary>
[Collection("Billing")]
public sealed class SubscriptionRoutesTests : IAsyncLifetime
{
    private static readonly DateTimeOffset PeriodEnd = DateTimeOffset.UtcNow.AddDays(10);

    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync(seeded: false);

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenNoSubscription_WhenCheckout_ThenMonetaAskedWithReferenceAndEmail()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake, "owner@example.test");
        using var client = Signed(factory, subject);

        var response = await client.PostAsJsonAsync(
            "/api/subscription/checkout", new { plan = "SyncOpenFinance", period = "Yearly" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal("https://checkout.test/checkout?_ptxn=txn_test", data.GetProperty("checkoutUrl").GetString());
        var profile = await ProfileAsync(factory, subject);
        var request = Assert.Single(fake.Checkouts);
        Assert.Equal(profile.PublicId.ToString(), request.Reference);
        Assert.Equal("owner@example.test", request.CustomerEmail);
        Assert.Equal("sync-open-finance", request.Code);
        Assert.Equal(BillingCycles.Yearly, request.Cycle);
        Assert.Equal(CheckoutStyles.Hosted, request.Style);
        var key = Assert.Single(fake.IdempotencyKeys);
        Assert.StartsWith($"checkout:{profile.PublicId}:SyncOpenFinance:Yearly:", key, StringComparison.Ordinal);
        Assert.Null(await SubscriptionAsync(factory, profile.Id));
    }

    [FunctionalFact]
    public async Task GivenLivePaid_WhenCheckout_Then409SubscriptionExists()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.PastDue, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        await AssertRefusalAsync(response, HttpStatusCode.Conflict, "subscription-exists");
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenGrant_WhenCheckout_ThenAllowed()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedGrantAsync(factory, client, subject);

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenEndedSubscription_WhenCheckout_ThenAllowed()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Ended, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenLocalAccount_WhenCheckout_Then403()
    {
        var fake = new FakeBillingProvider();
        await using var factory = Start(fake);
        using var client = factory.CreateClient();
        var issued = factory.Services.GetRequiredService<ILocalAuthTokenIssuer>().Issue(Guid.NewGuid(), "Local User");
        client.DefaultRequestHeaders.Authorization = new("Bearer", issued.Token);

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenCheckout_Then403()
    {
        var fake = new FakeBillingProvider();
        await using var factory = Start(fake);
        using var client = factory.CreateClient();
        BillingTestHost.Authorize(client, Guid.NewGuid(), HeimdallRoles.SystemAdmin);

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenUnknownPlanOrPeriod_WhenCheckout_Then400()
    {
        var fake = new FakeBillingProvider();
        await using var factory = Start(fake);
        using var client = Signed(factory, Guid.NewGuid());

        var plan = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "99", period = "Monthly" });
        var period = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Weekly" });

        Assert.Equal(HttpStatusCode.BadRequest, plan.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, period.StatusCode);
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenMonetaUnavailable_WhenCheckout_Then503BillingUnavailable()
    {
        var fake = new FakeBillingProvider { CheckoutResult = BillingResult<CheckoutSession>.Unavailable() };
        await using var factory = Start(fake);
        using var client = Signed(factory, Guid.NewGuid());

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        await AssertRefusalAsync(response, HttpStatusCode.ServiceUnavailable, "billing-unavailable");
    }

    [FunctionalFact]
    public async Task GivenMonetaRefuses_WhenCheckout_Then503BillingUnavailable()
    {
        var fake = new FakeBillingProvider { CheckoutResult = BillingResult<CheckoutSession>.Rejected("billing.unknown_plan") };
        await using var factory = Start(fake);
        using var client = Signed(factory, Guid.NewGuid());

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        await AssertRefusalAsync(response, HttpStatusCode.ServiceUnavailable, "billing-unavailable");
    }

    [FunctionalFact]
    public async Task GivenNoEmailAndHeimdallDown_WhenCheckout_Then503BillingUnavailable()
    {
        var fake = new FakeBillingProvider();
        await using var factory = Start(fake, email: null);
        using var client = Signed(factory, Guid.NewGuid());

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        await AssertRefusalAsync(response, HttpStatusCode.ServiceUnavailable, "billing-unavailable");
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenEmailAppearsLater_WhenCheckout_ThenAskedWithRequestTokenAndRecorded()
    {
        var fake = new FakeBillingProvider();
        var gateway = new StubPersonGateway { Email = null };
        var subject = Guid.NewGuid();
        await using var factory = Start(fake, gateway: gateway);
        using var client = Signed(factory, subject);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        gateway.Email = "late@example.test";

        var response = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("late@example.test", Assert.Single(fake.Checkouts).CustomerEmail);
        Assert.Equal(client.DefaultRequestHeaders.Authorization!.Parameter, gateway.Token);
        Assert.Equal("late@example.test", (await ProfileAsync(factory, subject)).Email);
    }

    [FunctionalFact]
    public async Task GivenSyncMonthly_WhenChangedToOpenFinance_ThenAppliesNow()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsJsonAsync(
            "/api/subscription/change", new { plan = "SyncOpenFinance", period = "Monthly" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var data = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal("now", data.GetProperty("applies").GetString());
        var change = Assert.Single(fake.PlanChanges);
        Assert.Equal(("sub_1", "sync-open-finance", BillingCycles.Monthly), change);
    }

    [FunctionalFact]
    public async Task GivenYearly_WhenChangedToMonthly_ThenAppliesAtPeriodEnd()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Yearly);

        var response = await client.PostAsJsonAsync("/api/subscription/change", new { plan = "Sync", period = "Monthly" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var data = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal("periodEnd", data.GetProperty("applies").GetString());
        Assert.Equal(PeriodEnd, data.GetProperty("at").GetDateTimeOffset(), TimeSpan.FromSeconds(1));
        Assert.Single(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenYearlySync_WhenChangedToMonthlyOpenFinance_ThenAppliesAtPeriodEnd()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(new FakeBillingProvider());
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Yearly);

        var response = await client.PostAsJsonAsync(
            "/api/subscription/change", new { plan = "SyncOpenFinance", period = "Monthly" });

        var data = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal("periodEnd", data.GetProperty("applies").GetString());
        Assert.Equal(PeriodEnd, data.GetProperty("at").GetDateTimeOffset(), TimeSpan.FromSeconds(1));
    }

    [FunctionalFact]
    public async Task GivenMonthlyOpenFinance_WhenChangedToYearlySync_ThenAppliesNow()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(new FakeBillingProvider());
        using var client = Signed(factory, subject);
        await SeedPaidAsync(
            factory, client, subject, SubscriptionState.Active, Plan.SyncOpenFinance, BillingPeriod.Monthly);

        var response = await client.PostAsJsonAsync("/api/subscription/change", new { plan = "Sync", period = "Yearly" });

        Assert.Equal("now", Data(await response.Content.ReadAsStringAsync()).GetProperty("applies").GetString());
    }

    [FunctionalFact]
    public async Task GivenSamePlan_WhenChanged_Then400()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsJsonAsync("/api/subscription/change", new { plan = "Sync", period = "Monthly" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenSuspended_WhenChanged_Then409PaymentOverdue()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Suspended, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsJsonAsync("/api/subscription/change", new { plan = "SyncOpenFinance", period = "Monthly" });

        await AssertRefusalAsync(response, HttpStatusCode.Conflict, "payment-overdue");
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenGrantOrNone_WhenChanged_Then409NoPaidSubscription()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        var none = await client.PostAsJsonAsync("/api/subscription/change", new { plan = "Sync", period = "Monthly" });
        await SeedGrantAsync(factory, client, subject);

        var grant = await client.PostAsJsonAsync("/api/subscription/change", new { plan = "Sync", period = "Monthly" });

        await AssertRefusalAsync(none, HttpStatusCode.Conflict, "no-paid-subscription");
        await AssertRefusalAsync(grant, HttpStatusCode.Conflict, "no-paid-subscription");
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenMonetaRefusesChange_WhenChanged_Then503BillingUnavailable()
    {
        var fake = new FakeBillingProvider { ChangePlanResult = BillingResult<bool>.Rejected("moneta.refused") };
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsJsonAsync("/api/subscription/change", new { plan = "SyncOpenFinance", period = "Monthly" });

        await AssertRefusalAsync(response, HttpStatusCode.ServiceUnavailable, "billing-unavailable");
    }

    [FunctionalFact]
    public async Task GivenActive_WhenCancelled_ThenAtPeriodEndAnswered()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsync("/api/subscription/cancellation", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var data = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal(PeriodEnd, data.GetProperty("endsAt").GetDateTimeOffset(), TimeSpan.FromSeconds(1));
        Assert.Equal("sub_1", Assert.Single(fake.CanceledSubscriptions));
    }

    [FunctionalFact]
    public async Task GivenCancelled_WhenCancelledAgain_ThenMonetaNotAskedAgain()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(
            factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly, cancels: true);

        var response = await client.PostAsync("/api/subscription/cancellation", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(
            PeriodEnd, Data(await response.Content.ReadAsStringAsync()).GetProperty("endsAt").GetDateTimeOffset(),
            TimeSpan.FromSeconds(1));
        Assert.Empty(fake.CanceledSubscriptions);
    }

    [FunctionalFact]
    public async Task GivenGrant_WhenCancelled_Then409NoPaidSubscription()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedGrantAsync(factory, client, subject);

        var response = await client.PostAsync("/api/subscription/cancellation", null);

        await AssertRefusalAsync(response, HttpStatusCode.Conflict, "no-paid-subscription");
        Assert.Empty(fake.CanceledSubscriptions);
    }

    [FunctionalFact]
    public async Task GivenMonetaDown_WhenCancelled_Then503BillingUnavailable()
    {
        var fake = new FakeBillingProvider { CancelSubscriptionResult = BillingResult<bool>.Unavailable() };
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsync("/api/subscription/cancellation", null);

        await AssertRefusalAsync(response, HttpStatusCode.ServiceUnavailable, "billing-unavailable");
    }

    [FunctionalFact]
    public async Task GivenMonetaRefusesCancelOfOneItCancelled_WhenCancelled_ThenEndedHereAndAccepted()
    {
        var fake = new FakeBillingProvider
        {
            CancelSubscriptionResult = BillingResult<bool>.Rejected("subscription_canceled"),
            SubscriptionStateResult =
                BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.Canceled)
        };
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly);
        var before = DateTimeOffset.UtcNow;

        var response = await client.PostAsync("/api/subscription/cancellation", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var endsAt = Data(await response.Content.ReadAsStringAsync()).GetProperty("endsAt").GetDateTimeOffset();
        Assert.InRange(endsAt, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(["sub_1"], fake.SubscriptionStateReads);
        var subscription = await SubscriptionAsync(factory, (await ProfileAsync(factory, subject)).Id);
        Assert.Equal(SubscriptionState.Ended, subscription!.State);
        Assert.Equal(endsAt, subscription.EndedAt!.Value, TimeSpan.FromSeconds(1));
        Assert.NotNull(subscription.DataDeletesAt);
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenMonetaRefusesCancelAndCannotSayOrSaysLive_WhenCancelled_Then503AndKept(bool live)
    {
        var fake = new FakeBillingProvider
        {
            CancelSubscriptionResult = BillingResult<bool>.Rejected("invalid_request"),
            SubscriptionStateResult = live
                ? BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.NotCanceled)
                : BillingResult<SubscriptionCancellationStates>.Unavailable()
        };
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsync("/api/subscription/cancellation", null);

        await AssertRefusalAsync(response, HttpStatusCode.ServiceUnavailable, "billing-unavailable");
        Assert.Equal(["sub_1"], fake.SubscriptionStateReads);
        var subscription = await SubscriptionAsync(factory, (await ProfileAsync(factory, subject)).Id);
        Assert.Equal(SubscriptionState.Active, subscription!.State);
    }

    [FunctionalFact]
    public async Task GivenPaidOnce_WhenPortal_ThenUrlAnswered()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Ended, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsync("/api/subscription/portal", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://portal.test/session", Data(await response.Content.ReadAsStringAsync()).GetProperty("url").GetString());
        Assert.Equal(("cus_1", "sub_1"), Assert.Single(fake.PortalSessions));
    }

    [FunctionalFact]
    public async Task GivenPastPayerNowGranted_WhenPortal_ThenUrlAnswered()
    {
        var fake = new FakeBillingProvider();
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Ended, Plan.Sync, BillingPeriod.Monthly);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profile = await ProfileAsync(factory, subject);
            var subscription = await context.Subscriptions.SingleAsync(item => item.UserId == profile.Id);
            subscription.Grant(Plan.SyncOpenFinance, null, DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        var response = await client.PostAsync("/api/subscription/portal", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("cus_1", (string?)null), Assert.Single(fake.PortalSessions));
    }

    [FunctionalFact]
    public async Task GivenNeverPaid_WhenPortal_Then409()
    {
        var fake = new FakeBillingProvider();
        await using var factory = Start(fake);
        using var client = Signed(factory, Guid.NewGuid());

        var response = await client.PostAsync("/api/subscription/portal", null);

        await AssertRefusalAsync(response, HttpStatusCode.Conflict, "no-paid-subscription");
        Assert.Empty(fake.PortalSessions);
    }

    [FunctionalFact]
    public async Task GivenMonetaDown_WhenPortal_Then503BillingUnavailable()
    {
        var fake = new FakeBillingProvider { PortalResult = BillingResult<Uri>.Unavailable() };
        var subject = Guid.NewGuid();
        await using var factory = Start(fake);
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly);

        var response = await client.PostAsync("/api/subscription/portal", null);

        await AssertRefusalAsync(response, HttpStatusCode.ServiceUnavailable, "billing-unavailable");
    }

    [FunctionalFact]
    public async Task GivenUsage_WhenRead_ThenAllowancesAndHoldsData()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(new FakeBillingProvider());
        using var client = Signed(factory, subject);
        await SeedPaidAsync(
            factory, client, subject, SubscriptionState.Active, Plan.SyncOpenFinance, BillingPeriod.Yearly,
            cancels: true, scheduled: (Plan.Sync, BillingPeriod.Yearly));
        await SeedAccountAsync(factory, subject);

        var response = await client.GetAsync("/api/subscription");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal("Paid", data.GetProperty("source").GetString());
        Assert.Equal("SyncOpenFinance", data.GetProperty("plan").GetString());
        Assert.Equal("Yearly", data.GetProperty("period").GetString());
        Assert.Equal("Active", data.GetProperty("state").GetString());
        Assert.True(data.GetProperty("admitsServer").GetBoolean());
        Assert.Equal(PeriodEnd, data.GetProperty("currentPeriodEndsAt").GetDateTimeOffset(), TimeSpan.FromSeconds(1));
        Assert.True(data.GetProperty("cancelsAtPeriodEnd").GetBoolean());
        var scheduled = data.GetProperty("scheduledChange");
        Assert.Equal("Sync", scheduled.GetProperty("plan").GetString());
        Assert.Equal("Yearly", scheduled.GetProperty("period").GetString());
        Assert.Equal(1073741824L, data.GetProperty("attachmentBytesAllowed").GetInt64());
        Assert.Equal(0L, data.GetProperty("attachmentBytes").GetInt64());
        Assert.Equal(5, data.GetProperty("connectionsAllowed").GetInt32());
        Assert.Equal(0, data.GetProperty("connections").GetInt32());
        Assert.True(data.GetProperty("holdsData").GetBoolean());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("dataDeletesAt").ValueKind);
    }

    [FunctionalFact]
    public async Task GivenNeverSubscribed_WhenRead_ThenNoSourceAndNotAdmitted()
    {
        await using var factory = Start(new FakeBillingProvider());
        using var client = Signed(factory, Guid.NewGuid());

        var response = await client.GetAsync("/api/subscription");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("source").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("plan").ValueKind);
        Assert.False(data.GetProperty("admitsServer").GetBoolean());
        Assert.False(data.GetProperty("holdsData").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenEnded_WhenRead_ThenNotAdmittedAndDeletionDateShown()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(new FakeBillingProvider());
        using var client = Signed(factory, subject);
        await SeedPaidAsync(factory, client, subject, SubscriptionState.Ended, Plan.Sync, BillingPeriod.Monthly);

        var data = Data(await client.GetStringAsync("/api/subscription"));

        Assert.Equal("Ended", data.GetProperty("state").GetString());
        Assert.False(data.GetProperty("admitsServer").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, data.GetProperty("dataDeletesAt").ValueKind);
    }

    [FunctionalFact]
    public async Task GivenPaymentsOff_WhenAnyRoute_Then404()
    {
        var fake = new FakeBillingProvider();
        await using var factory = Start(fake, off: true);
        using var client = Signed(factory, Guid.NewGuid());

        var read = await client.GetAsync("/api/subscription");
        var checkout = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "Sync", period = "Monthly" });
        var invalid = await client.PostAsJsonAsync("/api/subscription/checkout", new { plan = "99", period = "Monthly" });
        var change = await client.PostAsJsonAsync("/api/subscription/change", new { plan = "Sync", period = "Monthly" });
        var cancel = await client.PostAsync("/api/subscription/cancellation", null);
        var portal = await client.PostAsync("/api/subscription/portal", null);

        Assert.All(
            new[] { read, checkout, invalid, change, cancel, portal },
            response => Assert.Equal(HttpStatusCode.NotFound, response.StatusCode));
        Assert.Empty(fake.Checkouts);
    }

    private WebApplicationFactory<Program> Start(
        FakeBillingProvider fake,
        string? email = "owner@example.test",
        StubPersonGateway? gateway = null,
        bool off = false) =>
        BillingTestHost.Start(
            database,
            services =>
            {
                services.AddSingleton<IBillingProvider>(fake);
                services.AddSingleton<IHeimdallPersonGateway>(gateway ?? new StubPersonGateway { Email = email });
            },
            off ? new Dictionary<string, string?> { ["FORTUNA_PAYMENTS_ENABLED"] = "false" } : null);

    private static HttpClient Signed(WebApplicationFactory<Program> factory, Guid subject)
    {
        var client = factory.CreateClient();
        BillingTestHost.Authorize(client, subject, HeimdallRoles.User);

        return client;
    }

    private static JsonElement Data(string body) => JsonDocument.Parse(body).RootElement.GetProperty("data");

    private static async Task AssertRefusalAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(code, root.GetProperty("data").GetProperty("code").GetString());
    }

    /// <summary>The first authorized request provisions the profile; the subscription is then written for it.</summary>
    private static async Task SeedPaidAsync(
        WebApplicationFactory<Program> factory,
        HttpClient client,
        Guid subject,
        SubscriptionState state,
        Plan plan,
        BillingPeriod period,
        bool cancels = false,
        (Plan Plan, BillingPeriod Period)? scheduled = null)
    {
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var profile = await ProfileAsync(factory, subject);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = Subscription.ForUser(profile.Id);
        var now = DateTimeOffset.UtcNow;
        if (state == SubscriptionState.Ended)
        {
            // An end only concerns a subscription held, so it is first held.
            subscription.Apply(
                new SubscriptionSnapshot("sub_1", "cus_1", SubscriptionState.Active, plan, period, PeriodEnd, false, null, null, null),
                now.AddMinutes(-10), now, 30);
        }

        subscription.Apply(
            new SubscriptionSnapshot(
                "sub_1", "cus_1", state, plan, period, PeriodEnd, cancels,
                scheduled?.Plan, scheduled?.Period, scheduled is null ? null : PeriodEnd),
            now.AddMinutes(-5), now, 30);
        context.Subscriptions.Add(subscription);
        await context.SaveChangesAsync();
    }

    private static async Task SeedGrantAsync(WebApplicationFactory<Program> factory, HttpClient client, Guid subject)
    {
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var profile = await ProfileAsync(factory, subject);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = Subscription.ForUser(profile.Id);
        subscription.Grant(Plan.Sync, null, DateTimeOffset.UtcNow);
        context.Subscriptions.Add(subscription);
        await context.SaveChangesAsync();
    }

    private static async Task SeedAccountAsync(WebApplicationFactory<Program> factory, Guid subject)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profile = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        context.Categories.Add(new Category(profile, "Food", DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    private static async Task<Domain.Users.UserProfile> ProfileAsync(WebApplicationFactory<Program> factory, Guid subject)
    {
        await using var scope = factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserProfiles
            .AsNoTracking()
            .SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
    }

    private static async Task<Subscription?> SubscriptionAsync(WebApplicationFactory<Program> factory, long userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Subscriptions
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId);
    }

    private sealed class StubPersonGateway : IHeimdallPersonGateway
    {
        public string? Email { get; set; }
        public string? Token { get; private set; }

        public Task<string?> GetEmailAsync(string bearerToken, Guid subjectId, CancellationToken cancellationToken)
        {
            Token = bearerToken;

            return Task.FromResult(Email);
        }
    }
}
