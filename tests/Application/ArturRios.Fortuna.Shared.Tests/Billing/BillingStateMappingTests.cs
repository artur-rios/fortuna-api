using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Shared.Tests.Billing;

public sealed class BillingStateMappingTests
{
    private static readonly DateTimeOffset PeriodEnd = DateTimeOffset.Parse("2027-01-19T00:00:00Z");

    private static ProviderSubscription Moneta(
        SubscriptionStates state,
        string? planCode = "sync",
        BillingCycles? cycle = BillingCycles.Monthly) => new()
        {
            Id = "sub_1",
            CustomerId = "cus_1",
            State = state,
            RawStatus = state.ToString(),
            PlanCode = planCode,
            Cycle = planCode is null ? null : cycle,
            Quantity = 1,
            PeriodEndsAt = PeriodEnd,
            CancelsAtPeriodEnd = true,
            Reference = Guid.NewGuid().ToString()
        };

    [UnitTheory]
    [InlineData(SubscriptionStates.Active, SubscriptionState.Active)]
    [InlineData(SubscriptionStates.Trialing, SubscriptionState.Active)]
    [InlineData(SubscriptionStates.PastDue, SubscriptionState.PastDue)]
    [InlineData(SubscriptionStates.Unpaid, SubscriptionState.Suspended)]
    [InlineData(SubscriptionStates.Canceled, SubscriptionState.Ended)]
    [InlineData(SubscriptionStates.IncompleteExpired, SubscriptionState.Ended)]
    [InlineData(SubscriptionStates.TrialEnded, SubscriptionState.Ended)]
    [InlineData(SubscriptionStates.Paused, SubscriptionState.Ended)]
    public void GivenMonetaState_WhenMapped_ThenFortunaState(SubscriptionStates moneta, SubscriptionState expected)
    {
        var snapshot = BillingStateMapping.ToSnapshot(Moneta(moneta));

        Assert.Equal(expected, snapshot.State);
    }

    [UnitTheory]
    [InlineData(SubscriptionStates.Incomplete)]
    [InlineData(SubscriptionStates.Unknown)]
    public void GivenStateFortunaDoesNotApply_WhenMapped_ThenNoState(SubscriptionStates moneta)
    {
        var snapshot = BillingStateMapping.ToSnapshot(Moneta(moneta));

        Assert.Null(snapshot.State);
        Assert.Equal("sub_1", snapshot.SubscriptionId);
    }

    [UnitFact]
    public void GivenActiveYearlyOpenFinance_WhenMapped_ThenEveryFieldCarried()
    {
        var snapshot = BillingStateMapping.ToSnapshot(
            Moneta(SubscriptionStates.Active, "sync-open-finance", BillingCycles.Yearly));

        Assert.Equal(
            new SubscriptionSnapshot(
                "sub_1", "cus_1", SubscriptionState.Active, Plan.SyncOpenFinance, BillingPeriod.Yearly,
                PeriodEnd, true, null, null, null),
            snapshot);
    }

    [UnitTheory]
    [InlineData(null, SubscriptionStates.Active, SubscriptionState.Active)]
    [InlineData("starter", SubscriptionStates.Canceled, SubscriptionState.Ended)]
    [InlineData("SYNC", SubscriptionStates.Unpaid, SubscriptionState.Suspended)]
    public void GivenUnknownPriceCode_WhenMapped_ThenNoPlanNorPeriodButStateMapped(
        string? planCode,
        SubscriptionStates moneta,
        SubscriptionState expected)
    {
        var snapshot = BillingStateMapping.ToSnapshot(Moneta(moneta, planCode));

        Assert.Null(snapshot.Plan);
        Assert.Null(snapshot.Period);
        Assert.Equal(expected, snapshot.State);
    }
}
