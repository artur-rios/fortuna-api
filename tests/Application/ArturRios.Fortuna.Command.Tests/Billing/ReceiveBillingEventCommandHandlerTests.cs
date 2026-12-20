using ArturRios.Billing;
using ArturRios.Fortuna.Command.Handlers;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Tests.Billing;

/// <summary>A second live paid subscription while one is live (C1): held, reported, never applied.</summary>
public sealed class ReceiveBillingEventCommandHandlerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T12:00:00Z");

    [UnitFact]
    public async Task GivenLivePaidA_WhenLiveEventForBAndMonetaSaysANotCanceled_ThenAHeldAndErrorLogged()
    {
        var world = new World();
        world.Provider.States["sub_A"] =
            BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.NotCanceled);

        var result = await world.ReceiveAsync("evt_B", "sub_B", SubscriptionStates.Active);

        Assert.True(result.Success);
        Assert.False(result.Data!.Applied);
        Assert.Equal("sub_A", world.Subscription.ProviderSubscriptionId);
        Assert.Equal(["sub_A"], world.Provider.StateReads);
        Assert.Empty(world.Effects.Changes);
        var error = Assert.Single(world.Logger.Lines, line => line.Level == LogLevel.Error);
        Assert.Contains("evt_B", error.Text);
        Assert.Contains("sub_A", error.Text);
        Assert.Contains("sub_B", error.Text);
    }

    [UnitFact]
    public async Task GivenLivePaidA_WhenLiveEventForBAndMonetaUnavailable_ThenAHeldAndErrorLogged()
    {
        var world = new World();

        var result = await world.ReceiveAsync("evt_B", "sub_B", SubscriptionStates.Active);

        Assert.False(result.Data!.Applied);
        Assert.Equal("sub_A", world.Subscription.ProviderSubscriptionId);
        var error = Assert.Single(world.Logger.Lines, line => line.Level == LogLevel.Error);
        Assert.Contains("sub_B", error.Text);
    }

    [UnitFact]
    public async Task GivenLivePaidAEndedAtMoneta_WhenLiveEventForB_ThenBReplacesA()
    {
        var world = new World();
        world.Provider.States["sub_A"] =
            BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.Canceled);

        var result = await world.ReceiveAsync("evt_B", "sub_B", SubscriptionStates.Active);

        Assert.True(result.Data!.Applied);
        Assert.Equal("sub_B", world.Subscription.ProviderSubscriptionId);
        Assert.True(world.Subscription.IsLivePaid);
        Assert.Single(world.Effects.Changes);
        Assert.DoesNotContain(world.Logger.Lines, line => line.Level == LogLevel.Error);
    }

    [UnitFact]
    public async Task GivenLivePaidA_WhenEventForA_ThenMonetaNotAsked()
    {
        var world = new World();

        var result = await world.ReceiveAsync("evt_A", "sub_A", SubscriptionStates.PastDue);

        Assert.True(result.Data!.Applied);
        Assert.Equal(SubscriptionState.PastDue, world.Subscription.State);
        Assert.Empty(world.Provider.StateReads);
    }

    [UnitFact]
    public async Task GivenGrant_WhenLiveEventOnPriceOfNoPlan_ThenErrorLogged()
    {
        var subscription = Subscription.ForUser(1);
        subscription.Grant(Plan.Sync, null, Now.AddDays(-1));
        var world = new World(subscription);

        var result = await world.ReceiveAsync("evt_X", "sub_X", SubscriptionStates.Active, planCode: "unknown");

        Assert.False(result.Data!.Applied);
        Assert.Equal(SubscriptionSource.Grant, world.Subscription.Source);
        var error = Assert.Single(world.Logger.Lines, line => line.Level == LogLevel.Error);
        Assert.Contains("evt_X", error.Text);
    }

    [UnitFact]
    public async Task GivenNoSubscription_WhenIncompleteEvent_ThenNotAppliedAtInformation()
    {
        var world = new World(Subscription.ForUser(1));

        var result = await world.ReceiveAsync("evt_I", "sub_I", SubscriptionStates.Incomplete, planCode: null);

        Assert.False(result.Data!.Applied);
        Assert.DoesNotContain(world.Logger.Lines, line => line.Level >= LogLevel.Warning);
    }

    private sealed class World
    {
        public World(Subscription? subscription = null)
        {
            if (subscription is null)
            {
                subscription = Subscription.ForUser(1);
                subscription.Apply(
                    new SubscriptionSnapshot("sub_A", "cus_A", SubscriptionState.Active, Plan.SyncOpenFinance,
                        BillingPeriod.Monthly, Now.AddDays(20), false, null, null, null),
                    Now.AddDays(-10),
                    Now.AddDays(-10),
                    30);
            }

            Subscription = subscription;
        }

        public Subscription Subscription { get; }
        public StubBillingProvider Provider { get; } = new();
        public RecordingEffects Effects { get; } = new();
        public RecordingLogger<ReceiveBillingEventCommandHandler> Logger { get; } = new();

        public Task<ArturRios.Output.DataOutput<Output.ReceiveBillingEventCommandOutput?>> ReceiveAsync(
            string eventId,
            string subscriptionId,
            SubscriptionStates state,
            string? planCode = "sync")
        {
            Provider.Reading = new WebhookReading.Event(new BillingProviderEvent(
                eventId,
                "subscription.updated",
                Now.AddMinutes(-1),
                new ProviderSubscription
                {
                    Id = subscriptionId,
                    CustomerId = "cus_" + subscriptionId,
                    State = state,
                    RawStatus = state.ToString(),
                    PlanCode = planCode,
                    Cycle = planCode is null ? null : BillingCycles.Monthly,
                    Quantity = 1,
                    PeriodEndsAt = Now.AddDays(30),
                    Reference = Guid.NewGuid().ToString()
                },
                null));
            var handler = new ReceiveBillingEventCommandHandler(
                new BillingOptions(true, 30, 7, new Uri("https://hermes.test/"), "key"),
                Provider,
                new StubLedger(Subscription),
                Effects,
                new FixedClock(Now),
                Logger);

            return handler.HandleAsync(new ReceiveBillingEventCommand
            {
                Provider = "moneta",
                Headers = new Dictionary<string, string>(),
                Body = "{}"
            });
        }
    }
}
