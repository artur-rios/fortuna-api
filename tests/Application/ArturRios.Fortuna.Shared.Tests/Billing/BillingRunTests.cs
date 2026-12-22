using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Shared.Tests.Billing;

/// <summary>The daily run of UC-91 (FR-BL-15 … FR-BL-18), over in-memory stores.</summary>
public sealed class BillingRunTests
{
    private static readonly DateTimeOffset Now = BillingWorld.Now;

    [UnitFact]
    public async Task GivenGrantPastEnd_WhenRun_ThenEndedAndDeletionScheduled()
    {
        var world = new BillingWorld();
        var grant = world.Grant(1, Plan.SyncOpenFinance, until: Now.AddHours(-1));
        var forever = world.Grant(2, Plan.SyncOpenFinance);
        var later = world.Grant(3, Plan.Sync, until: Now.AddDays(1));
        world.Connections.Connect(1, "item-1");

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal(SubscriptionState.Ended, grant.State);
        Assert.Equal(Now, grant.EndedAt);
        Assert.Equal(Now.AddDays(30), grant.DataDeletesAt);
        Assert.Equal(["item-1"], world.Connections.Revoked);
        Assert.Equal(["item-1"], world.Pluggy.Calls);
        Assert.Equal(("ended", "user1@example.test", Now.AddDays(30)), Assert.Single(world.Email.Sent));
        Assert.Equal(SubscriptionState.Active, forever.State);
        Assert.Equal(SubscriptionState.Active, later.State);
        Assert.Empty(world.Provider.Reads);
    }

    [UnitFact]
    public async Task GivenCancelledPastPeriodEndAndMonetaEnded_WhenRun_ThenEnded()
    {
        var world = new BillingWorld();
        var cancelled = world.Paid(1, Plan.SyncOpenFinance, SubscriptionState.Active, Now.AddDays(-2), cancels: true);
        var pastDue = world.Paid(2, Plan.Sync, SubscriptionState.PastDue, Now.AddDays(-3));
        var suspended = world.Paid(3, Plan.Sync, SubscriptionState.Suspended, Now.AddDays(-3));
        foreach (var id in new[] { "sub_1", "sub_2", "sub_3" })
        {
            world.Provider.States[id] = Canceled();
        }

        world.Connections.Connect(1, "item-1");

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.All([cancelled, pastDue, suspended], subscription =>
        {
            Assert.Equal(SubscriptionState.Ended, subscription.State);
            Assert.Equal(Now.AddDays(30), subscription.DataDeletesAt);
        });
        Assert.Equal(["item-1"], world.Connections.Revoked);
        Assert.Equal(3, world.Email.Sent.Count);
    }

    [UnitFact]
    public async Task GivenMonetaStillActive_WhenRun_ThenNotEnded()
    {
        var world = new BillingWorld();
        var cancelled = world.Paid(1, Plan.Sync, SubscriptionState.Active, Now.AddDays(-2), cancels: true);
        world.Provider.States["sub_1"] =
            BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.NotCanceled);

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal(["sub_1"], world.Provider.Reads);
        Assert.Equal(SubscriptionState.Active, cancelled.State);
        Assert.Null(cancelled.DataDeletesAt);
        Assert.Empty(world.Email.Sent);
    }

    [UnitFact]
    public async Task GivenPeriodEndWithinTheDayOfGrace_WhenRun_ThenMonetaNotAsked()
    {
        var world = new BillingWorld();
        world.Paid(1, Plan.Sync, SubscriptionState.Active, Now.AddHours(-12), cancels: true);
        world.Paid(2, Plan.Sync, SubscriptionState.Active, Now.AddHours(-12));
        world.Paid(3, Plan.Sync, SubscriptionState.Active, Now.AddDays(20));
        world.Provider.States["sub_1"] = Canceled();
        world.Provider.States["sub_2"] = Canceled();
        world.Provider.States["sub_3"] = Canceled();

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Empty(world.Provider.Reads);
    }

    [UnitFact]
    public async Task GivenActiveNotCancellingADayPastPeriodEnd_WhenRun_ThenMonetaAskedAndEndedIfEnded()
    {
        var world = new BillingWorld();
        var lost = world.Paid(1, Plan.SyncOpenFinance, SubscriptionState.Active, Now.AddDays(-5));
        var renewed = world.Paid(2, Plan.Sync, SubscriptionState.Active, Now.AddDays(-5));
        world.Provider.States["sub_1"] = Canceled();
        world.Provider.States["sub_2"] =
            BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.NotCanceled);

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal(["sub_1", "sub_2"], world.Provider.Reads.Order());
        Assert.Equal(SubscriptionState.Ended, lost.State);
        Assert.Equal(Now.AddDays(30), lost.DataDeletesAt);
        Assert.Equal(SubscriptionState.Active, renewed.State);
    }

    [UnitFact]
    public async Task GivenEndedOnMonetaWord_WhenStaleCancellingEventArrives_ThenStaysEnded()
    {
        var world = new BillingWorld();
        var cancelled = world.Paid(1, Plan.Sync, SubscriptionState.Active, Now.AddDays(-2), cancels: true);
        world.Provider.States["sub_1"] = Canceled();

        await world.Run().ExecuteAsync(Now, CancellationToken.None);
        var stale = cancelled.Apply(
            new SubscriptionSnapshot("sub_1", "cus_1", SubscriptionState.Active, Plan.Sync, BillingPeriod.Monthly,
                Now.AddDays(-2), true, null, null, null),
            Now.AddDays(-3),
            Now.AddMinutes(5),
            30);

        Assert.Equal(Now, cancelled.LastEventAt);
        Assert.False(stale.Changed);
        Assert.Equal(SubscriptionState.Ended, cancelled.State);
    }

    [UnitFact]
    public async Task GivenMonetaDown_WhenRun_ThenOthersStillProcessed()
    {
        var world = new BillingWorld();
        var unreachable = world.Paid(1, Plan.Sync, SubscriptionState.PastDue, Now.AddDays(-3));
        var ended = world.Paid(2, Plan.Sync, SubscriptionState.PastDue, Now.AddDays(-3));
        var grant = world.Grant(3, Plan.Sync, until: Now.AddDays(-1));
        world.Provider.States["sub_2"] = Canceled();

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal(SubscriptionState.PastDue, unreachable.State);
        Assert.Equal(SubscriptionState.Ended, ended.State);
        Assert.Equal(SubscriptionState.Ended, grant.State);

        world.Provider.States["sub_1"] = Canceled();
        await world.Run().ExecuteAsync(Now.AddDays(1), CancellationToken.None);

        Assert.Equal(SubscriptionState.Ended, unreachable.State);
    }

    [UnitFact]
    public async Task GivenEndedSevenDaysBeforeDeletion_WhenRun_ThenWarningSentOnce()
    {
        var world = new BillingWorld();
        var due = world.Ended(1, Now.AddDays(-23));
        var notYet = world.Ended(2, Now.AddDays(-22));
        due.MarkEndEmailSent(Now.AddDays(-23));
        notYet.MarkEndEmailSent(Now.AddDays(-22));

        await world.Run().ExecuteAsync(Now, CancellationToken.None);
        await world.Run().ExecuteAsync(Now.AddHours(1), CancellationToken.None);

        Assert.Equal(("warning", "user1@example.test", Now.AddDays(7)), Assert.Single(world.Email.Sent));
        Assert.Equal(Now, due.WarningEmailSentAt);
        Assert.Null(notYet.WarningEmailSentAt);
    }

    [UnitFact]
    public async Task GivenEndEmailNeverSent_WhenRun_ThenSentOnce()
    {
        var world = new BillingWorld();
        var ended = world.Ended(1, Now.AddDays(-2));

        await world.Run().ExecuteAsync(Now, CancellationToken.None);
        await world.Run().ExecuteAsync(Now.AddDays(1), CancellationToken.None);

        Assert.Equal(("ended", "user1@example.test", Now.AddDays(28)), Assert.Single(world.Email.Sent));
        Assert.Equal(Now, ended.EndEmailSentAt);
    }

    [UnitFact]
    public async Task GivenDeletionDue_WhenRun_ThenRecordsGoneProfileAndSubscriptionKept()
    {
        var world = new BillingWorld();
        var due = world.Ended(1, Now.AddDays(-30));
        var notDue = world.Ended(2, Now.AddDays(-29));

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal([1L], world.Purge.Purged);
        Assert.Equal(Now, due.DataDeletedAt);
        Assert.Same(due, world.Subscriptions.Items[1]);
        Assert.Null(notDue.DataDeletedAt);
    }

    [UnitFact]
    public async Task GivenResubscribedBeforeDeletion_WhenRun_ThenNothingDeleted()
    {
        var world = new BillingWorld();
        var subscription = world.Ended(1, Now.AddDays(-40));
        subscription.Grant(Plan.Sync, null, Now.AddDays(-1));

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Empty(world.Purge.Purged);
        Assert.Null(subscription.DataDeletesAt);
        Assert.Empty(world.Email.Sent);
    }

    [UnitFact]
    public async Task GivenHermesDown_WhenRun_ThenDeletionNotDelayed()
    {
        var world = new BillingWorld();
        var subscription = world.Ended(1, Now.AddDays(-31));
        world.Email.Available = false;

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal([1L], world.Purge.Purged);
        Assert.Equal(Now, subscription.DataDeletedAt);
    }

    [UnitFact]
    public async Task GivenHermesDownOnTheDay_WhenRunNextDay_ThenEmailRetried()
    {
        var world = new BillingWorld();
        var subscription = world.Ended(1, Now.AddDays(-1));
        world.Email.Available = false;

        await world.Run().ExecuteAsync(Now, CancellationToken.None);
        world.Email.Available = true;
        await world.Run().ExecuteAsync(Now.AddDays(1), CancellationToken.None);

        Assert.Single(world.Email.Sent);
        Assert.Equal(Now.AddDays(1), subscription.EndEmailSentAt);
    }

    [UnitFact]
    public async Task GivenPluggyRefuses_WhenRun_ThenDeletionRetriedNextRun()
    {
        var world = new BillingWorld();
        world.Grant(1, Plan.SyncOpenFinance, until: Now.AddHours(-1));
        world.Connections.Connect(1, "item-1");
        world.Pluggy.Available = false;

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        var deletion = Assert.Single(world.Connections.Deletions);
        Assert.Equal(["item-1"], world.Connections.Revoked);
        Assert.Null(deletion.CompletedAt);

        world.Pluggy.Available = true;
        await world.Run().ExecuteAsync(Now.AddDays(1), CancellationToken.None);

        Assert.Equal(Now.AddDays(1), deletion.CompletedAt);
        Assert.Equal(2, world.Pluggy.Calls.Count);
        Assert.Equal(1, deletion.Attempts);
    }

    [UnitFact]
    public async Task GivenEndedOrSyncStillHoldingConnections_WhenRun_ThenRevokedAndItemsDeleted()
    {
        var world = new BillingWorld();
        world.Ended(1, Now.AddDays(-2), Plan.SyncOpenFinance);
        world.Grant(2, Plan.Sync);
        world.Grant(3, Plan.SyncOpenFinance);
        world.Paid(4, Plan.SyncOpenFinance, SubscriptionState.Suspended, Now.AddDays(10));
        world.Connections.Connect(1, "item-1");
        world.Connections.Connect(2, "item-2");
        world.Connections.Connect(3, "item-3");
        world.Connections.Connect(4, "item-4");

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal(["item-1", "item-2"], world.Connections.Revoked.Order());
        Assert.Equal(["item-1", "item-2"], world.Pluggy.Calls.Order());
        Assert.All(world.Connections.Deletions, deletion => Assert.Equal(Now, deletion.CompletedAt));
    }

    [UnitFact]
    public async Task GivenOnePurgeFails_WhenRun_ThenOthersStillPurgedAndItsChangesDiscarded()
    {
        var world = new BillingWorld();
        world.Ended(1, Now.AddDays(-31));
        world.Ended(2, Now.AddDays(-31));
        world.Purge.Failing.Add(1);

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal([2L], world.Purge.Purged);
        Assert.Equal(1, world.Subscriptions.Discards);
    }

    [UnitFact]
    public async Task GivenRunRepeatedTheSameDay_WhenRun_ThenTheSecondChangesNothing()
    {
        var world = new BillingWorld();
        world.Grant(1, Plan.SyncOpenFinance, until: Now.AddHours(-1));
        world.Ended(2, Now.AddDays(-23)).MarkEndEmailSent(Now.AddDays(-23));
        world.Ended(3, Now.AddDays(-31));
        world.Connections.Connect(1, "item-1");
        await world.Run().ExecuteAsync(Now, CancellationToken.None);
        var emails = world.Email.Attempts;
        var calls = world.Pluggy.Calls.Count;
        var purged = world.Purge.Purged.Count;
        var subscriptions = world.Subscriptions.Items.Values
            .Select(item => (item.State, item.EndedAt, item.DataDeletesAt, item.DataDeletedAt, item.UpdatedAt))
            .ToArray();

        await world.Run().ExecuteAsync(Now.AddHours(2), CancellationToken.None);

        Assert.Equal(emails, world.Email.Attempts);
        Assert.Equal(calls, world.Pluggy.Calls.Count);
        Assert.Equal(purged, world.Purge.Purged.Count);
        Assert.Equal(subscriptions, world.Subscriptions.Items.Values
            .Select(item => (item.State, item.EndedAt, item.DataDeletesAt, item.DataDeletedAt, item.UpdatedAt))
            .ToArray());
    }

    [UnitFact]
    public async Task GivenPaymentsOff_WhenRun_ThenNothingHappens()
    {
        var world = new BillingWorld(paymentsEnabled: false);
        var grant = world.Grant(1, Plan.SyncOpenFinance, until: Now.AddDays(-1));
        world.Ended(2, Now.AddDays(-40));
        world.Paid(3, Plan.Sync, SubscriptionState.PastDue, Now.AddDays(-3));
        world.Provider.States["sub_3"] = Canceled();
        world.Connections.Connect(1, "item-1");

        await world.Run().ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal(SubscriptionState.Active, grant.State);
        Assert.Empty(world.Purge.Purged);
        Assert.Empty(world.Email.Sent);
        Assert.Empty(world.Provider.Reads);
        Assert.Empty(world.Connections.Revoked);
        Assert.Empty(world.Pluggy.Calls);
        Assert.Equal(0, world.Subscriptions.Saves);
    }

    private static BillingResult<SubscriptionCancellationStates> Canceled() =>
        BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.Canceled);
}
