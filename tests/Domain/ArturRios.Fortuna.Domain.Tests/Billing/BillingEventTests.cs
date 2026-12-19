using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Domain.Tests.Billing;

public sealed class BillingEventTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [UnitFact]
    public void GivenNewEvent_WhenAppliedTo_ThenItIsAppliedForTheUser()
    {
        var billingEvent = new BillingEvent("moneta", "evt_1", "subscription.updated", Now, Now.AddSeconds(1));
        Assert.False(billingEvent.Applied);

        billingEvent.AppliedTo(5);

        Assert.True(billingEvent.Applied);
        Assert.Equal(5, billingEvent.UserId);
    }

    [UnitFact]
    public void GivenNewEvent_WhenRecordedFor_ThenItIsNotApplied()
    {
        var billingEvent = new BillingEvent("moneta", "evt_1", "x", Now, Now);

        billingEvent.RecordedFor(5);

        Assert.False(billingEvent.Applied);
        Assert.Equal(5, billingEvent.UserId);
    }

    [UnitFact]
    public void GivenDeletion_WhenFailedThenCompleted_ThenAttemptsAreCounted()
    {
        var deletion = new PluggyItemDeletion("item-1", Now);

        deletion.Failed();
        deletion.Failed();
        deletion.Completed(Now.AddMinutes(1));

        Assert.Equal(2, deletion.Attempts);
        Assert.Equal(Now.AddMinutes(1), deletion.CompletedAt);
    }
}
