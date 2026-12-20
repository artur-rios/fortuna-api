using ArturRios.Fortuna.Data.Attachments;
using ArturRios.Fortuna.Data.Billing;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Users;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests.Billing;

public sealed class SubscriptionPersistenceTests
{
    private static readonly DateTimeOffset Now = StoreTestData.Now;

    [FunctionalFact]
    public async Task GivenSubscription_WhenSavedAndRead_ThenEveryFieldRoundTrips()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        long userId;
        await using (var context = database.CreateContext())
        {
            var data = await StoreTestData.SeedAsync(context);
            userId = data.User.Id;
            var store = new EfSubscriptionStore(context);
            var subscription = await store.GetOrCreateAsync(userId, CancellationToken.None);
            subscription.Apply(
                new SubscriptionSnapshot(
                    "sub_1", "cus_1", SubscriptionState.PastDue, Plan.SyncOpenFinance, BillingPeriod.Yearly,
                    Now.AddDays(30), true, Plan.Sync, BillingPeriod.Monthly, Now.AddDays(30)),
                Now.AddMinutes(-5),
                Now,
                30);
            subscription.MarkEndEmailSent(Now.AddHours(1));
            subscription.MarkWarningEmailSent(Now.AddHours(2));
            await store.SaveAsync(CancellationToken.None);
        }

        await using var assertion = database.CreateContext();
        var read = await new EfSubscriptionStore(assertion).FindByUserAsync(userId, CancellationToken.None);

        Assert.NotNull(read);
        Assert.Equal(SubscriptionSource.Paid, read.Source);
        Assert.Equal(Plan.SyncOpenFinance, read.Plan);
        Assert.Equal(BillingPeriod.Yearly, read.Period);
        Assert.Equal(SubscriptionState.PastDue, read.State);
        Assert.Equal(Now.AddDays(30), read.CurrentPeriodEndsAt);
        Assert.True(read.CancelsAtPeriodEnd);
        Assert.Equal(Plan.Sync, read.ScheduledPlan);
        Assert.Equal(BillingPeriod.Monthly, read.ScheduledPeriod);
        Assert.Equal(Now.AddDays(30), read.ScheduledAt);
        Assert.Equal("sub_1", read.ProviderSubscriptionId);
        Assert.Equal("cus_1", read.ProviderCustomerId);
        Assert.Equal(Now.AddMinutes(-5), read.LastEventAt);
        Assert.Equal(Now.AddHours(1), read.EndEmailSentAt);
        Assert.Equal(Now.AddHours(2), read.WarningEmailSentAt);
        Assert.Equal(Now.AddHours(2), read.UpdatedAt);
    }

    [FunctionalFact]
    public async Task GivenNothingApplied_WhenSaved_ThenNoSubscriptionIsStored()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var store = new EfSubscriptionStore(context);

        await store.GetOrCreateAsync(data.User.Id, CancellationToken.None);
        await store.SaveAsync(CancellationToken.None);

        Assert.Null(await store.FindByUserAsync(data.User.Id, CancellationToken.None));
        Assert.Empty(await database.CreateContext().Subscriptions.ToListAsync());
    }

    [FunctionalFact]
    public async Task GivenFreshUnsavedSubscription_WhenBillingEventSaved_ThenNoErrorAndNoSubscription()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var store = new EfSubscriptionStore(context);
        await store.GetOrCreateAsync(data.User.Id, CancellationToken.None);

        // Another writer on the same context saves while the subscription is still unapplied.
        context.BillingEvents.Add(new BillingEvent("moneta", "evt_1", "subscription.updated", Now, Now));
        await context.SaveChangesAsync();

        await using var assertion = database.CreateContext();
        Assert.Single(await assertion.BillingEvents.ToListAsync());
        Assert.Empty(await assertion.Subscriptions.ToListAsync());
    }

    [FunctionalFact]
    public async Task GivenFreshSubscription_WhenAppliedAndSaved_ThenStoredOnce()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        long userId;
        await using (var context = database.CreateContext())
        {
            var data = await StoreTestData.SeedAsync(context);
            userId = data.User.Id;
            var store = new EfSubscriptionStore(context);
            var first = await store.GetOrCreateAsync(userId, CancellationToken.None);
            var second = await store.GetOrCreateAsync(userId, CancellationToken.None);
            Assert.Same(first, second);
            first.Grant(Plan.Sync, null, Now);
            await store.SaveAsync(CancellationToken.None);
            await store.SaveAsync(CancellationToken.None);
        }

        await using var assertion = database.CreateContext();
        var stored = await assertion.Subscriptions.SingleAsync();
        Assert.Equal(userId, stored.UserId);
        Assert.Equal(SubscriptionSource.Grant, stored.Source);
    }

    [FunctionalFact]
    public async Task GivenSameProviderEvent_WhenInsertedTwice_ThenUniqueViolation()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        context.BillingEvents.Add(new BillingEvent("moneta", "evt_1", "subscription.updated", Now, Now));
        await context.SaveChangesAsync();
        context.BillingEvents.Add(new BillingEvent("moneta", "evt_1", "subscription.updated", Now, Now));

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [FunctionalFact]
    public async Task GivenAttachmentsAndSoftDeletedOne_WhenUsageRead_ThenBothCount()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var account = data.Account(context, "Main");
        await context.SaveChangesAsync();
        var transaction = data.Transaction(context, account, TransactionDirection.Expense, 5m);
        await context.SaveChangesAsync();
        var kept = new Attachment(transaction, "a.txt", "text/plain", 100, "attachments/a", Now);
        var removed = new Attachment(transaction, "b.txt", "text/plain", 250, "attachments/b", Now);
        removed.SoftDelete(Now);
        context.Attachments.AddRange(kept, removed);
        await context.SaveChangesAsync();

        var usage = await new EfSubscriptionStore(context).UsageAsync(data.User.Id, CancellationToken.None);

        Assert.Equal(350, usage.AttachmentBytes);
        Assert.True(usage.HoldsData);
    }

    [FunctionalFact]
    public async Task GivenRevokedConnection_WhenUsageRead_ThenItIsNotCounted()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var live = new Connection(data.User, TransactionSourceType.Pluggy, "item-1", [1], Now);
        var revoked = new Connection(data.User, TransactionSourceType.Pluggy, "item-2", [2], Now);
        revoked.Revoke(Now);
        context.Connections.AddRange(live, revoked);
        await context.SaveChangesAsync();

        var usage = await new EfSubscriptionStore(context).UsageAsync(data.User.Id, CancellationToken.None);

        Assert.Equal(1, usage.Connections);
        Assert.Equal(0, usage.AttachmentBytes);
        Assert.True(usage.HoldsData);
    }

    [FunctionalFact]
    public async Task GivenOnlyProfile_WhenUsageRead_ThenHoldsNoData()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var currency = new ArturRios.Fortuna.Domain.Currencies.Currency("BRL", "Brazilian Real", 2);
        var user = new ArturRios.Fortuna.Domain.Users.UserProfile(Guid.NewGuid(), "Bare", currency, Now);
        context.AddRange(currency, user);
        await context.SaveChangesAsync();

        var usage = await new EfSubscriptionStore(context).UsageAsync(user.Id, CancellationToken.None);

        Assert.Equal(new ArturRios.Fortuna.Shared.Billing.BillingUsage(0, 0, false), usage);
    }

    [FunctionalFact]
    public async Task GivenUserErased_WhenErasureRuns_ThenSubscriptionGoneAndEventsUnlinked()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        Guid publicId;
        long userId;
        await using (var context = database.CreateContext())
        {
            var data = await StoreTestData.SeedAsync(context);
            publicId = data.User.PublicId;
            userId = data.User.Id;
            var subscription = Subscription.ForUser(userId);
            subscription.Grant(Plan.Sync, null, Now);
            context.Subscriptions.Add(subscription);
            var applied = new BillingEvent("moneta", "evt_1", "subscription.updated", Now, Now);
            applied.AppliedTo(userId);
            context.BillingEvents.Add(applied);
            await context.SaveChangesAsync();

            var result = await new EfUserErasureStore(
                context,
                new EfAttachmentLifecycleStore(context, new NoObjects()),
                NullLogger<EfUserErasureStore>.Instance).EraseAsync(publicId, Now, CancellationToken.None);
            Assert.NotNull(result);
        }

        await using var assertion = database.CreateContext();
        Assert.Empty(await assertion.Subscriptions.ToListAsync());
        var kept = await assertion.BillingEvents.SingleAsync();
        Assert.Null(kept.UserId);
        Assert.True(kept.Applied);
    }

    private sealed class NoObjects : IAttachmentStore
    {
        public Task WriteAsync(string key, Stream content, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(AttachmentReadResult.NotFound);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
