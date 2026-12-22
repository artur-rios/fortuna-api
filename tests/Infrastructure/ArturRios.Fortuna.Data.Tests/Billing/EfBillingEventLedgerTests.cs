using ArturRios.Billing;
using ArturRios.Fortuna.Data.Billing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Tests.Billing;

/// <summary>The ledger on SQLite; the webhook's functional tests run it on PostgreSQL.</summary>
public sealed class EfBillingEventLedgerTests
{
    private static readonly DateTimeOffset Now = StoreTestData.Now;

    private static BillingProviderEvent Event(
        string eventId,
        string? reference,
        string subscriptionId = "sub_1",
        SubscriptionStates state = SubscriptionStates.Active,
        DateTimeOffset? occurredAt = null) =>
        new(eventId, "subscription.updated", occurredAt ?? Now.AddMinutes(-1), new ProviderSubscription
        {
            Id = subscriptionId,
            CustomerId = "cus_1",
            State = state,
            RawStatus = state.ToString(),
            PlanCode = "sync",
            Cycle = BillingCycles.Monthly,
            Quantity = 1,
            PeriodEndsAt = Now.AddMonths(1),
            Reference = reference
        });

    private static Func<Subscription, Task<SubscriptionChange>> Applying(BillingProviderEvent evt) =>
        subscription => Task.FromResult(subscription.Apply(
            BillingStateMapping.ToSnapshot(evt.Subscription!), evt.OccurredAt, Now, 30));

    private static EfBillingEventLedger Ledger(Configuration.AppDbContext context) =>
        new(context, new FixedTime(Now));

    [FunctionalFact]
    public async Task GivenProfileReference_WhenRecorded_ThenAppliedAndEventLinked()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var evt = Event("evt_1", data.User.PublicId.ToString());

        var outcome = await Ledger(context).RecordAsync("moneta", evt, Applying(evt), CancellationToken.None);

        Assert.Equal(LedgerOutcome.Applied, outcome);
        await using var assertion = database.CreateContext();
        var subscription = await assertion.Subscriptions.SingleAsync();
        Assert.Equal(data.User.Id, subscription.UserId);
        Assert.Equal(SubscriptionState.Active, subscription.State);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
        var recorded = await assertion.BillingEvents.SingleAsync();
        Assert.Equal(("moneta", "evt_1", "subscription.updated"), (recorded.Provider, recorded.ProviderEventId, recorded.EventType));
        Assert.Equal(data.User.Id, recorded.UserId);
        Assert.True(recorded.Applied);
        Assert.Equal(Now, recorded.ReceivedAt);
    }

    [FunctionalFact]
    public async Task GivenSameEventTwice_WhenRecorded_ThenDuplicateAndAppliedOnce()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var evt = Event("evt_1", data.User.PublicId.ToString());
        var calls = 0;

        Task<SubscriptionChange> Counting(Subscription subscription)
        {
            calls++;

            return Applying(evt)(subscription);
        }

        var first = await Ledger(context).RecordAsync("moneta", evt, Counting, CancellationToken.None);
        await using var second = database.CreateContext();
        var repeat = await Ledger(second).RecordAsync("moneta", evt, Counting, CancellationToken.None);

        Assert.Equal(LedgerOutcome.Applied, first);
        Assert.Equal(LedgerOutcome.Duplicate, repeat);
        Assert.Equal(1, calls);
        await using var assertion = database.CreateContext();
        Assert.Single(await assertion.BillingEvents.ToListAsync());
    }

    [FunctionalFact]
    public async Task GivenNoProfileMatches_WhenRecorded_ThenUnknownProfileAndNothingWritten()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        await StoreTestData.SeedAsync(context);
        var evt = Event("evt_1", Guid.NewGuid().ToString(), "sub_other_app");

        var outcome = await Ledger(context).RecordAsync("moneta", evt, Applying(evt), CancellationToken.None);

        Assert.Equal(LedgerOutcome.UnknownProfile, outcome);
        await using var assertion = database.CreateContext();
        Assert.Empty(await assertion.BillingEvents.ToListAsync());
        Assert.Empty(await assertion.Subscriptions.ToListAsync());
    }

    [FunctionalFact]
    public async Task GivenNoReferenceButHeldSubscription_WhenRecorded_ThenFoundBySubscriptionId()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var activation = Event("evt_1", data.User.PublicId.ToString(), occurredAt: Now.AddMinutes(-10));
        await Ledger(context).RecordAsync("moneta", activation, Applying(activation), CancellationToken.None);
        var pastDue = Event("evt_2", null, state: SubscriptionStates.PastDue);

        await using var second = database.CreateContext();
        var outcome = await Ledger(second).RecordAsync("moneta", pastDue, Applying(pastDue), CancellationToken.None);

        Assert.Equal(LedgerOutcome.Applied, outcome);
        await using var assertion = database.CreateContext();
        Assert.Equal(SubscriptionState.PastDue, (await assertion.Subscriptions.SingleAsync()).State);
    }

    [FunctionalFact]
    public async Task GivenOlderEvent_WhenRecorded_ThenRecordedForProfileNotApplied()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var newer = Event("evt_new", data.User.PublicId.ToString(), state: SubscriptionStates.Canceled);
        var activation = Event("evt_1", data.User.PublicId.ToString(), occurredAt: Now.AddMinutes(-10));
        await Ledger(context).RecordAsync("moneta", activation, Applying(activation), CancellationToken.None);
        await Ledger(context).RecordAsync("moneta", newer, Applying(newer), CancellationToken.None);
        var older = Event("evt_old", data.User.PublicId.ToString(), occurredAt: Now.AddMinutes(-5));

        var outcome = await Ledger(context).RecordAsync("moneta", older, Applying(older), CancellationToken.None);

        Assert.Equal(LedgerOutcome.NotApplied, outcome);
        await using var assertion = database.CreateContext();
        Assert.Equal(SubscriptionState.Ended, (await assertion.Subscriptions.SingleAsync()).State);
        var recorded = await assertion.BillingEvents.SingleAsync(item => item.ProviderEventId == "evt_old");
        Assert.Equal(data.User.Id, recorded.UserId);
        Assert.False(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenConcurrentChange_WhenSaved_ThenRetriedOnceFromStoredState()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var activation = Event("evt_1", data.User.PublicId.ToString(), occurredAt: Now.AddMinutes(-10));
        await Ledger(context).RecordAsync("moneta", activation, Applying(activation), CancellationToken.None);
        var pastDue = Event("evt_2", data.User.PublicId.ToString(), state: SubscriptionStates.PastDue);
        await using var second = database.CreateContext();
        var seen = new List<(Subscription Instance, SubscriptionState State)>();

        async Task<SubscriptionChange> Racing(Subscription subscription)
        {
            seen.Add((subscription, subscription.State));
            if (seen.Count == 1)
            {
                // Another writer changes the row between this read and this save. SQLite allows one writer,
                // so the change goes through the ledger's own connection and transaction.
                await ChangeConcurrencyTokenAsync(second, Now.AddSeconds(30));
            }

            return await Applying(pastDue)(subscription);
        }

        var outcome = await Ledger(second).RecordAsync("moneta", pastDue, Racing, CancellationToken.None);

        Assert.Equal(LedgerOutcome.Applied, outcome);
        Assert.Equal(2, seen.Count);
        Assert.NotSame(seen[0].Instance, seen[1].Instance);
        Assert.Equal([SubscriptionState.Active, SubscriptionState.Active], seen.Select(item => item.State));
        await using var assertion = database.CreateContext();
        Assert.Equal(SubscriptionState.PastDue, (await assertion.Subscriptions.SingleAsync()).State);
        Assert.Equal(2, await assertion.BillingEvents.CountAsync());
        Assert.True((await assertion.BillingEvents.SingleAsync(item => item.ProviderEventId == "evt_2")).Applied);
    }

    [FunctionalFact]
    public async Task GivenConflictOnEveryAttempt_WhenSaved_ThenThrowsAndNothingRecorded()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var activation = Event("evt_1", data.User.PublicId.ToString(), occurredAt: Now.AddMinutes(-10));
        await Ledger(context).RecordAsync("moneta", activation, Applying(activation), CancellationToken.None);
        var pastDue = Event("evt_2", data.User.PublicId.ToString(), state: SubscriptionStates.PastDue);
        await using var second = database.CreateContext();
        var attempts = 0;

        async Task<SubscriptionChange> AlwaysRacing(Subscription subscription)
        {
            attempts++;
            await ChangeConcurrencyTokenAsync(second, Now.AddSeconds(attempts));

            return await Applying(pastDue)(subscription);
        }

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Ledger(second).RecordAsync("moneta", pastDue, AlwaysRacing, CancellationToken.None));

        Assert.Equal(2, attempts);
        await using var assertion = database.CreateContext();
        Assert.Equal(SubscriptionState.Active, (await assertion.Subscriptions.SingleAsync()).State);
        Assert.DoesNotContain(await assertion.BillingEvents.ToListAsync(), item => item.ProviderEventId == "evt_2");
    }

    private static Task ChangeConcurrencyTokenAsync(Configuration.AppDbContext context, DateTimeOffset at) =>
        context.Database.ExecuteSqlAsync($"UPDATE subscription SET updated_at = {at}");

    [FunctionalFact]
    public async Task GivenEventWithoutSubscription_WhenRecorded_ThenUnknownProfile()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        await StoreTestData.SeedAsync(context);
        var evt = new BillingProviderEvent("evt_1", "checkout.paid", Now);

        var outcome = await Ledger(context).RecordAsync(
            "moneta", evt, _ => throw new InvalidOperationException("Never applied."), CancellationToken.None);

        Assert.Equal(LedgerOutcome.UnknownProfile, outcome);
        await using var assertion = database.CreateContext();
        Assert.Empty(await assertion.BillingEvents.ToListAsync());
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
