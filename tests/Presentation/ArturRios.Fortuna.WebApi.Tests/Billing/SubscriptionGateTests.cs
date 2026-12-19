using System.Net;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>The server gate (FR-BL-11): a non-local Heimdall user needs a subscription that admits the server.</summary>
[Collection("Billing")]
public sealed class SubscriptionGateTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync(seeded: false);

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenNoSubscription_WhenAccountsListed_Then402SubscriptionRequired()
    {
        await using var factory = GateSupport.Start(database);
        using var client = GateSupport.Signed(factory, Guid.NewGuid());

        var response = await client.GetAsync("/api/accounts");

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, "subscription-required");
    }

    [FunctionalTheory]
    [InlineData("/api/me")]
    [InlineData("/API/ME/")]
    [InlineData("/api/me/consents")]
    [InlineData("/api/me/data-export")]
    [InlineData("/API/me/data-export/")]
    [InlineData("/api/me/data-export/6f1d5a52-0000-4000-8000-000000000000")]
    [InlineData("/api/me/erasure")]
    [InlineData("/api/server")]
    [InlineData("/api/subscription")]
    [InlineData("/Api/Subscription/")]
    [InlineData("/api/billing/moneta/webhook")]
    [InlineData("/api/auth/registration-mode")]
    [InlineData("/api/currencies")]
    [InlineData("/healthcheck")]
    [InlineData("/healthcheck/")]
    public async Task GivenNoSubscription_WhenOpenRoutesCalled_ThenNot402(string path)
    {
        await using var factory = GateSupport.Start(database);
        using var client = GateSupport.Signed(factory, Guid.NewGuid());

        var response = await client.GetAsync(path);

        Assert.NotEqual(HttpStatusCode.PaymentRequired, response.StatusCode);
    }

    [FunctionalTheory]
    [InlineData("/api/me/profile")]
    [InlineData("/api/me/consents-extra")]
    [InlineData("/api/meeting")]
    [InlineData("/api/transactions")]
    public async Task GivenNoSubscription_WhenOtherRoutesCalled_Then402(string path)
    {
        await using var factory = GateSupport.Start(database);
        using var client = GateSupport.Signed(factory, Guid.NewGuid());

        var response = await client.GetAsync(path);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, "subscription-required");
    }

    [FunctionalTheory]
    [InlineData(SubscriptionState.Active)]
    [InlineData(SubscriptionState.PastDue)]
    [InlineData(SubscriptionState.Suspended)]
    public async Task GivenAdmittingState_WhenAccountsListed_Then200(SubscriptionState state)
    {
        var subject = Guid.NewGuid();
        await using var factory = GateSupport.Start(database);
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, state, Plan.Sync);

        var response = await client.GetAsync("/api/accounts");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenEnded_WhenAccountsListed_Then402()
    {
        var subject = Guid.NewGuid();
        await using var factory = GateSupport.Start(database);
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Ended, Plan.Sync);

        var response = await client.GetAsync("/api/accounts");

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, "subscription-required");
    }

    [FunctionalFact]
    public async Task GivenLocalActor_WhenAnyRoute_ThenNotGated()
    {
        await using var factory = GateSupport.Start(database, localAuth: true);
        using var client = factory.CreateClient();
        var issued = factory.Services.GetRequiredService<ILocalAuthTokenIssuer>().Issue(Guid.NewGuid(), "Local User");
        client.DefaultRequestHeaders.Authorization = new("Bearer", issued.Token);

        var response = await client.GetAsync("/api/accounts");

        // A local account has no Fortuna profile, so the handler answers 404: what matters is that the gate did not answer.
        Assert.NotEqual(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.DoesNotContain("subscription-required", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenHealthDetailed_ThenNotGated()
    {
        await using var factory = GateSupport.Start(database);
        using var client = GateSupport.Signed(factory, Guid.NewGuid(), HeimdallRoles.SystemAdmin);

        var response = await client.GetAsync("/healthcheck/detailed");

        Assert.NotEqual(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenPaymentsOff_WhenNoSubscription_ThenNothingGated()
    {
        await using var factory = GateSupport.Start(database, paymentsOn: false);
        using var client = GateSupport.Signed(factory, Guid.NewGuid());

        var response = await client.GetAsync("/api/accounts");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
