using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Domain.Tests.Billing;

public sealed class SubscriptionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static SubscriptionSnapshot Snapshot(
        SubscriptionState? state = SubscriptionState.Active,
        Plan? plan = Plan.Sync) =>
        new("sub_1", "cus_1", state, plan, BillingPeriod.Monthly, T0.AddDays(30), false, null, null, null);

    private static Subscription Paid(Plan plan = Plan.Sync)
    {
        var subscription = Subscription.ForUser(1);
        subscription.Apply(Snapshot(plan: plan), T0, T0, 30);

        return subscription;
    }

    [UnitFact]
    public void GivenNoSubscription_WhenRead_ThenItAdmitsNothing()
    {
        var subscription = Subscription.ForUser(7);

        Assert.Equal(7, subscription.UserId);
        Assert.Null(subscription.Source);
        Assert.False(subscription.AdmitsServer);
        Assert.False(subscription.IsLive);
        Assert.False(subscription.IncludesOpenFinance);
    }

    [UnitFact]
    public void GivenActiveSnapshot_WhenApplied_ThenPaidActiveAdmitsServer()
    {
        var subscription = Subscription.ForUser(1);

        var change = subscription.Apply(Snapshot(), T0, T0.AddSeconds(5), 30);

        Assert.True(change.Changed);
        Assert.Equal(SubscriptionSource.Paid, subscription.Source);
        Assert.Equal(Plan.Sync, subscription.Plan);
        Assert.Equal(BillingPeriod.Monthly, subscription.Period);
        Assert.Equal(SubscriptionState.Active, subscription.State);
        Assert.Equal(T0.AddDays(30), subscription.CurrentPeriodEndsAt);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
        Assert.Equal("cus_1", subscription.ProviderCustomerId);
        Assert.Equal(T0, subscription.LastEventAt);
        Assert.True(subscription.AdmitsServer);
        Assert.True(subscription.IsLivePaid);
    }

    [UnitFact]
    public void GivenSamePaidSubscription_WhenSnapshotHasNoPlanOrPeriod_ThenBothKept()
    {
        var subscription = Paid(Plan.SyncOpenFinance);

        // A price no longer in the settings: Moneta's state still applies, on the plan and period held.
        var change = subscription.Apply(
            new SubscriptionSnapshot("sub_1", "cus_1", SubscriptionState.PastDue, null, null, T0.AddDays(30), false,
                null, null, null),
            T0.AddMinutes(1),
            T0.AddMinutes(1),
            30);

        Assert.True(change.Changed);
        Assert.False(change.LostOpenFinance);
        Assert.Equal(SubscriptionState.PastDue, subscription.State);
        Assert.Equal(Plan.SyncOpenFinance, subscription.Plan);
        Assert.Equal(BillingPeriod.Monthly, subscription.Period);
    }

    [UnitFact]
    public void GivenSnapshotOlderThanLastEvent_WhenApplied_ThenNothingChanges()
    {
        var subscription = Paid();

        var change = subscription.Apply(
            Snapshot(SubscriptionState.Ended), T0.AddMinutes(-1), T0.AddHours(1), 30);

        Assert.False(change.Changed);
        Assert.Equal(SubscriptionState.Active, subscription.State);
        Assert.Equal(T0, subscription.LastEventAt);
        Assert.Null(subscription.DataDeletesAt);
    }

    [UnitFact]
    public void GivenSuspendedSnapshot_WhenApplied_ThenServerAdmittedAndSynchronizationPaused()
    {
        var subscription = Paid();

        subscription.Apply(Snapshot(SubscriptionState.Suspended), T0.AddDays(1), T0.AddDays(1), 30);

        Assert.True(subscription.AdmitsServer);
        Assert.True(subscription.PausesSynchronization);
    }

    [UnitFact]
    public void GivenEndedSnapshot_WhenApplied_ThenDeletionIsRetentionDaysAfterEnd()
    {
        var subscription = Paid();
        var now = T0.AddDays(2);

        var change = subscription.Apply(Snapshot(SubscriptionState.Ended), now, now, 30);

        Assert.True(change.Changed);
        Assert.True(change.Ended);
        Assert.Equal(now, subscription.EndedAt);
        Assert.Equal(now.AddDays(30), subscription.DataDeletesAt);
        Assert.False(subscription.AdmitsServer);
        Assert.False(subscription.IsLive);
    }

    [UnitFact]
    public void GivenEndedSubscription_WhenEndedAgain_ThenDeletionDateIsKept()
    {
        var subscription = Paid();
        var ended = T0.AddDays(2);
        subscription.Apply(Snapshot(SubscriptionState.Ended), ended, ended, 30);

        var again = subscription.Apply(
            Snapshot(SubscriptionState.Ended), ended.AddHours(1), ended.AddDays(5), 30);
        var viaEnd = subscription.End(ended.AddDays(6), 30);

        Assert.False(again.Changed);
        Assert.False(again.Ended);
        Assert.False(viaEnd.Changed);
        Assert.False(viaEnd.Ended);
        Assert.Equal(ended.AddDays(30), subscription.DataDeletesAt);
    }

    [UnitFact]
    public void GivenEndedSubscription_WhenActiveSnapshotArrives_ThenDeletionIsCancelledAndResumed()
    {
        var subscription = Paid();
        subscription.Apply(Snapshot(SubscriptionState.Ended), T0.AddDays(2), T0.AddDays(2), 30);

        var change = subscription.Apply(Snapshot(), T0.AddDays(3), T0.AddDays(3), 30);

        Assert.True(change.Changed);
        Assert.True(change.Resumed);
        Assert.Null(subscription.DataDeletesAt);
        Assert.Null(subscription.EndedAt);
        Assert.True(subscription.AdmitsServer);
    }

    [UnitFact]
    public void GivenOpenFinancePlan_WhenSyncApplies_ThenLostOpenFinance()
    {
        var subscription = Paid(Plan.SyncOpenFinance);
        Assert.True(subscription.IncludesOpenFinance);

        var change = subscription.Apply(Snapshot(plan: Plan.Sync), T0.AddDays(1), T0.AddDays(1), 30);

        Assert.True(change.LostOpenFinance);
        Assert.False(subscription.IncludesOpenFinance);
    }

    [UnitFact]
    public void GivenOpenFinancePlan_WhenItEnds_ThenLostOpenFinance()
    {
        var subscription = Paid(Plan.SyncOpenFinance);

        var change = subscription.Apply(
            Snapshot(SubscriptionState.Ended, Plan.SyncOpenFinance), T0.AddDays(1), T0.AddDays(1), 30);

        Assert.True(change.LostOpenFinance);
        Assert.True(change.Ended);
    }

    [UnitFact]
    public void GivenGrant_WhenPaidSnapshotArrives_ThenPaidReplacesGrant()
    {
        var subscription = Subscription.ForUser(1);
        subscription.Grant(Plan.SyncOpenFinance, T0.AddDays(90), T0);

        var change = subscription.Apply(Snapshot(), T0.AddDays(1), T0.AddDays(1), 30);

        Assert.True(change.Changed);
        Assert.Equal(SubscriptionSource.Paid, subscription.Source);
        Assert.Equal(Plan.Sync, subscription.Plan);
        Assert.Equal(T0.AddDays(30), subscription.CurrentPeriodEndsAt);
        Assert.True(change.LostOpenFinance);
    }

    [UnitFact]
    public void GivenLivePaid_WhenGranted_ThenRefused()
    {
        var subscription = Paid();

        Assert.Throws<InvalidOperationException>(
            () => subscription.Grant(Plan.Sync, null, T0.AddDays(1)));
    }

    [UnitFact]
    public void GivenGrantWithEnd_WhenEnded_ThenEndedWithDeletionDate()
    {
        var subscription = Subscription.ForUser(1);
        subscription.Grant(Plan.Sync, T0.AddDays(10), T0);
        Assert.Equal(SubscriptionSource.Grant, subscription.Source);
        Assert.Null(subscription.Period);
        Assert.True(subscription.AdmitsServer);
        var now = T0.AddDays(10);

        var change = subscription.End(now, 30);

        Assert.True(change.Changed);
        Assert.True(change.Ended);
        Assert.Equal(SubscriptionState.Ended, subscription.State);
        Assert.Equal(now.AddDays(30), subscription.DataDeletesAt);
    }

    [UnitFact]
    public void GivenEndedSubscription_WhenGranted_ThenDeletionIsCancelledAndResumed()
    {
        var subscription = Paid();
        subscription.End(T0.AddDays(2), 30);

        var change = subscription.Grant(Plan.Sync, null, T0.AddDays(3));

        Assert.True(change.Resumed);
        Assert.Null(subscription.DataDeletesAt);
        Assert.Equal(SubscriptionSource.Grant, subscription.Source);
        Assert.Null(subscription.ProviderSubscriptionId);
        Assert.True(subscription.AdmitsServer);
    }

    [UnitFact]
    public void GivenIncompleteSnapshot_WhenApplied_ThenNotChanged()
    {
        var subscription = Subscription.ForUser(1);

        var change = subscription.Apply(Snapshot(state: null), T0, T0, 30);

        Assert.False(change.Changed);
        Assert.Null(subscription.Source);
        Assert.Null(subscription.LastEventAt);
    }

    [UnitFact]
    public void GivenEndedSubscription_WhenDataDeleted_ThenItIsMarked()
    {
        var subscription = Paid();
        subscription.End(T0.AddDays(2), 30);

        subscription.MarkDataDeleted(T0.AddDays(32));
        subscription.MarkEndEmailSent(T0.AddDays(2));
        subscription.MarkWarningEmailSent(T0.AddDays(25));

        Assert.Equal(T0.AddDays(32), subscription.DataDeletedAt);
        Assert.Equal(T0.AddDays(2), subscription.EndEmailSentAt);
        Assert.Equal(T0.AddDays(25), subscription.WarningEmailSentAt);
    }

    [UnitFact]
    public void GivenLiveGrant_WhenEndedPaidSnapshotArrives_ThenGrantKept()
    {
        var subscription = Subscription.ForUser(1);
        subscription.Grant(Plan.Sync, null, T0);

        var change = subscription.Apply(
            Snapshot(SubscriptionState.Ended), T0.AddDays(1), T0.AddDays(1), 30);

        Assert.False(change.Changed);
        Assert.False(change.Ended);
        Assert.Equal(SubscriptionSource.Grant, subscription.Source);
        Assert.Equal(SubscriptionState.Active, subscription.State);
        Assert.Null(subscription.DataDeletesAt);
    }

    [UnitFact]
    public void GivenPaidSubscriptionB_WhenEndedSnapshotForOldSubscriptionA_ThenNothingChanges()
    {
        var subscription = Subscription.ForUser(1);
        subscription.Apply(Snapshot() with { SubscriptionId = "sub_B" }, T0, T0, 30);

        var change = subscription.Apply(
            Snapshot(SubscriptionState.Ended) with { SubscriptionId = "sub_A" },
            T0.AddDays(1), T0.AddDays(1), 30);

        Assert.False(change.Changed);
        Assert.Equal("sub_B", subscription.ProviderSubscriptionId);
        Assert.Equal(SubscriptionState.Active, subscription.State);
        Assert.Equal(T0, subscription.LastEventAt);
    }

    [UnitFact]
    public void GivenNoSubscription_WhenEndedSnapshotArrives_ThenNoChange()
    {
        var subscription = Subscription.ForUser(1);

        var change = subscription.Apply(Snapshot(SubscriptionState.Ended), T0, T0, 30);

        Assert.False(change.Changed);
        Assert.False(change.Ended);
        Assert.Null(subscription.Source);
        Assert.Null(subscription.DataDeletesAt);
    }

    [UnitFact]
    public void GivenEndDeleteResumeEnd_WhenEndedAgain_ThenNewDeletionDateAndDataDeletedAtCleared()
    {
        var subscription = Paid();
        subscription.End(T0.AddDays(2), 30);
        subscription.MarkDataDeleted(T0.AddDays(32));
        subscription.Apply(Snapshot(), T0.AddDays(40), T0.AddDays(40), 30);
        Assert.Null(subscription.DataDeletedAt);

        var change = subscription.End(T0.AddDays(50), 30);

        Assert.True(change.Ended);
        Assert.Null(subscription.DataDeletedAt);
        Assert.Equal(T0.AddDays(80), subscription.DataDeletesAt);
    }
    [UnitFact]
    public void GivenLivePaidA_WhenLiveSnapshotForB_ThenAIsHeldAndNothingChanges()
    {
        var subscription = Paid(Plan.SyncOpenFinance);
        var updatedAt = subscription.UpdatedAt;
        var rival = Snapshot(plan: Plan.Sync) with { SubscriptionId = "sub_B", CustomerId = "cus_B" };

        var isRival = subscription.IsRivalOf(rival);
        var change = subscription.Apply(rival, T0.AddDays(1), T0.AddDays(1), 30);

        Assert.True(isRival);
        Assert.Equal(SubscriptionChange.None, change);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
        Assert.Equal("cus_1", subscription.ProviderCustomerId);
        Assert.Equal(Plan.SyncOpenFinance, subscription.Plan);
        Assert.Equal(T0, subscription.LastEventAt);
        Assert.Equal(updatedAt, subscription.UpdatedAt);
    }

    [UnitFact]
    public void GivenRivalBRefused_WhenEndedSnapshotForB_ThenNothingChanges()
    {
        var subscription = Paid();
        subscription.Apply(Snapshot() with { SubscriptionId = "sub_B" }, T0.AddDays(1), T0.AddDays(1), 30);

        var change = subscription.Apply(
            Snapshot(SubscriptionState.Ended) with { SubscriptionId = "sub_B" }, T0.AddDays(2), T0.AddDays(2), 30);

        Assert.Equal(SubscriptionChange.None, change);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
        Assert.Equal(SubscriptionState.Active, subscription.State);
        Assert.Null(subscription.DataDeletesAt);
    }

    [UnitFact]
    public void GivenRivalBRefused_WhenEndedSnapshotForA_ThenAEnds()
    {
        var subscription = Paid();
        subscription.Apply(Snapshot() with { SubscriptionId = "sub_B" }, T0.AddDays(1), T0.AddDays(1), 30);

        var change = subscription.Apply(Snapshot(SubscriptionState.Ended), T0.AddDays(2), T0.AddDays(2), 30);

        Assert.True(change.Ended);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
        Assert.Equal(SubscriptionState.Ended, subscription.State);
        Assert.Equal(T0.AddDays(32), subscription.DataDeletesAt);
    }

    [UnitFact]
    public void GivenHeldEndedAtProvider_WhenLiveSnapshotForB_ThenBReplacesA()
    {
        var subscription = Paid(Plan.SyncOpenFinance);
        var rival = Snapshot(plan: Plan.Sync) with { SubscriptionId = "sub_B", CustomerId = "cus_B" };

        var change = subscription.Apply(rival, T0.AddDays(1), T0.AddDays(1), 30, heldEndedAtProvider: true);

        Assert.True(change.Changed);
        Assert.True(change.LostOpenFinance);
        Assert.Equal("sub_B", subscription.ProviderSubscriptionId);
        Assert.Equal("cus_B", subscription.ProviderCustomerId);
        Assert.Equal(Plan.Sync, subscription.Plan);
        Assert.True(subscription.IsLivePaid);
    }

    [UnitFact]
    public void GivenGrantEndedOrSameSubscription_WhenLiveSnapshot_ThenNoRival()
    {
        var grant = Subscription.ForUser(1);
        grant.Grant(Plan.Sync, null, T0);
        var ended = Paid();
        ended.Apply(Snapshot(SubscriptionState.Ended), T0.AddDays(1), T0.AddDays(1), 30);
        var paid = Paid();
        var other = Snapshot() with { SubscriptionId = "sub_B" };

        Assert.False(grant.IsRivalOf(other));
        Assert.False(ended.IsRivalOf(other));
        Assert.False(Subscription.ForUser(1).IsRivalOf(other));
        Assert.False(paid.IsRivalOf(Snapshot(SubscriptionState.PastDue)));
        Assert.False(paid.IsRivalOf(Snapshot(SubscriptionState.Ended) with { SubscriptionId = "sub_B" }));
        Assert.False(paid.IsRivalOf(Snapshot(null) with { SubscriptionId = "sub_B" }));
    }
    [UnitFact]
    public void GivenPaidEndedOnProviderWord_WhenStaleCancellingSnapshotArrives_ThenStaysEnded()
    {
        var subscription = Paid();
        var runAt = T0.AddDays(31);

        var ended = subscription.End(runAt, 30, providerConfirmed: true);
        var stale = subscription.Apply(
            Snapshot() with { CancelsAtPeriodEnd = true }, T0.AddDays(20), runAt.AddMinutes(5), 30);

        Assert.True(ended.Ended);
        Assert.Equal(runAt, subscription.LastEventAt);
        Assert.False(stale.Changed);
        Assert.Equal(SubscriptionState.Ended, subscription.State);
        Assert.Equal(runAt.AddDays(30), subscription.DataDeletesAt);
    }

    [UnitFact]
    public void GivenLaterLastEvent_WhenEndedOnProviderWord_ThenLastEventKept()
    {
        var subscription = Paid();
        subscription.Apply(Snapshot(SubscriptionState.PastDue), T0.AddDays(5), T0.AddDays(5), 30);

        subscription.End(T0.AddDays(4), 30, providerConfirmed: true);

        Assert.Equal(T0.AddDays(5), subscription.LastEventAt);
    }

    [UnitFact]
    public void GivenGrant_WhenEnded_ThenLastEventNotMoved()
    {
        var subscription = Subscription.ForUser(1);
        subscription.Grant(Plan.Sync, T0.AddDays(1), T0);

        subscription.End(T0.AddDays(1), 30);

        Assert.Null(subscription.LastEventAt);
    }
    [UnitFact]
    public void GivenPastPayer_WhenGranted_ThenCustomerKeptForTheCustomerArea()
    {
        var subscription = Paid();
        subscription.End(T0.AddDays(2), 30);

        subscription.Grant(Plan.SyncOpenFinance, null, T0.AddDays(3));

        Assert.Equal("cus_1", subscription.ProviderCustomerId);
        Assert.Null(subscription.ProviderSubscriptionId);
    }
}
