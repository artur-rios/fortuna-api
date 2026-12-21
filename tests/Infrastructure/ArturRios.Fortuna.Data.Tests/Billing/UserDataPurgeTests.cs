using ArturRios.Fortuna.Data.Attachments;
using ArturRios.Fortuna.Data.Billing;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Auditing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests.Billing;

/// <summary>
///     The deletion of an ended subscription's data (FR-BL-16), the removal of its connections (FR-BL-15) and what the
///     daily run reads, on both providers.
/// </summary>
public sealed class UserDataPurgeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T03:00:00Z");

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenDeletionDue_WhenPurged_ThenRecordsGoneProfileSubscriptionEventsAndAuditKept(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        var objects = new MemoryObjectStore();
        Seeded seeded;
        bool purged;
        await using (var context = database.CreateContext())
        {
            seeded = await SeedAsync(context, objects, ended: Now.AddDays(-31));

            purged = await Purge(context, objects).PurgeEndedAsync(seeded.UserId, Now, CancellationToken.None);
        }

        Assert.True(purged);
        await using var assertion = database.CreateContext();
        Assert.True(await assertion.UserProfiles.AnyAsync(item => item.Id == seeded.UserId));
        var subscription = await assertion.Subscriptions.SingleAsync(item => item.UserId == seeded.UserId);
        Assert.Equal(Now, subscription.DataDeletedAt);
        Assert.Equal(SubscriptionState.Ended, subscription.State);
        Assert.True(await assertion.BillingEvents.AnyAsync(item => item.UserId == seeded.UserId));
        Assert.True(await assertion.AuditSubjects.AnyAsync(item => item.UserId == seeded.UserId));
        Assert.True(await assertion.LocalAccounts.AnyAsync(item => item.UserId == seeded.UserId));
        Assert.Equal(0, await OwnedRecordCountAsync(assertion, seeded.UserId));
        Assert.True(await OwnedRecordCountAsync(assertion, seeded.OtherUserId) > 0);
        Assert.Equal(["attachments/other.txt"], objects.Keys);
        var deletion = await assertion.PluggyItemDeletions.SingleAsync();
        Assert.Equal("item-live", deletion.ExternalReference);
        Assert.Null(deletion.CompletedAt);
        Assert.True(await assertion.AuditEntries.AnyAsync(item =>
            item.SubjectReference == seeded.AuditReference && item.Operation == EfUserDataPurge.AuditOperation));
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenAnAccountWithReplayReceiptsAndSupersededMappings_WhenItsDataIsPurged_ThenBothAreDeletedAndItsTombstonesStay(
        string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        var objects = new MemoryObjectStore();
        Seeded seeded;
        var tombstoneId = Guid.NewGuid();
        await using (var context = database.CreateContext())
        {
            seeded = await SeedAsync(context, objects, ended: Now.AddDays(-31));
            foreach (var userId in new[] { seeded.UserId, seeded.OtherUserId })
            {
                if (!await context.SyncAccounts.AnyAsync(item => item.UserId == userId))
                {
                    context.SyncAccounts.Add(new SyncAccount(userId));
                }

                context.ReplayReceipts.Add(new ReplayReceipt(userId, Guid.NewGuid().ToString(), Now.AddDays(-1)));
                context.SyncSuperseded.Add(new SyncSuperseded(
                    userId, Guid.NewGuid().ToString(), Guid.NewGuid(), Guid.NewGuid(), Now.AddDays(-1)));
                context.SyncChanges.Add(new SyncChange(
                    userId, "transactions", userId == seeded.UserId ? tombstoneId : Guid.NewGuid(), 1, SyncChangeKind.Purge,
                    null, Now.AddDays(-1)));
            }

            await context.SaveChangesAsync();

            Assert.True(await Purge(context, objects).PurgeEndedAsync(seeded.UserId, Now, CancellationToken.None));
        }

        await using var assertion = database.CreateContext();
        Assert.False(await assertion.ReplayReceipts.AnyAsync(item => item.UserId == seeded.UserId));
        Assert.False(await assertion.SyncSuperseded.AnyAsync(item => item.UserId == seeded.UserId));
        Assert.True(await assertion.SyncChanges.AnyAsync(item =>
            item.UserId == seeded.UserId && item.PublicId == tombstoneId));
        Assert.True(await assertion.SyncAccounts.AnyAsync(item => item.UserId == seeded.UserId));
        Assert.True(await assertion.ReplayReceipts.AnyAsync(item => item.UserId == seeded.OtherUserId));
        Assert.True(await assertion.SyncSuperseded.AnyAsync(item => item.UserId == seeded.OtherUserId));
        Assert.True(await assertion.SyncChanges.AnyAsync(item => item.UserId == seeded.OtherUserId));
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenDeadlockOnFirstAttempt_WhenPurged_ThenRetriedInTheUsersScopeAndPurged(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        var objects = new MemoryObjectStore();
        Seeded seeded;
        bool purged;
        var deadlocks = 0;
        var scopes = new List<long?>();
        await using (var context = database.CreateContext())
        {
            seeded = await SeedAsync(context, objects, ended: Now.AddDays(-31));
            context.ChangeTracker.Clear();
            context.SavingChanges += (_, _) =>
            {
                scopes.Add(ArturRios.Fortuna.Shared.Sync.SyncAccountScope.Current?.UserId);
                if (deadlocks++ == 0)
                {
                    throw new DbUpdateException("deadlock", new DeadlockException());
                }
            };

            purged = await Purge(context, objects).PurgeEndedAsync(seeded.UserId, Now, CancellationToken.None);
        }

        Assert.True(purged);
        Assert.True(deadlocks > 1);
        Assert.All(scopes, scope => Assert.Equal(seeded.UserId, scope));
        await using var assertion = database.CreateContext();
        Assert.Equal(0, await OwnedRecordCountAsync(assertion, seeded.UserId));
        Assert.Equal(Now, (await assertion.Subscriptions.SingleAsync(item => item.UserId == seeded.UserId)).DataDeletedAt);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenResubscribedBeforeDeletion_WhenPurged_ThenNothingDeleted(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        var objects = new MemoryObjectStore();
        Seeded seeded;
        int before;
        bool purged;
        await using (var context = database.CreateContext())
        {
            seeded = await SeedAsync(context, objects, ended: Now.AddDays(-31));
            var subscription = await context.Subscriptions.SingleAsync(item => item.UserId == seeded.UserId);
            subscription.Grant(Plan.Sync, null, Now.AddHours(-1));
            await context.SaveChangesAsync();
            before = await OwnedRecordCountAsync(context, seeded.UserId);

            purged = await Purge(context, objects).PurgeEndedAsync(seeded.UserId, Now, CancellationToken.None);
        }

        Assert.False(purged);
        await using var assertion = database.CreateContext();
        Assert.Equal(before, await OwnedRecordCountAsync(assertion, seeded.UserId));
        Assert.Null((await assertion.Subscriptions.SingleAsync(item => item.UserId == seeded.UserId)).DataDeletedAt);
        Assert.Equal(3, objects.Keys.Count);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenDeletionNotDueOrAlreadyDone_WhenPurged_ThenNothingMore(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        var objects = new MemoryObjectStore();
        Seeded seeded;
        await using (var context = database.CreateContext())
        {
            seeded = await SeedAsync(context, objects, ended: Now.AddDays(-29));

            Assert.False(await Purge(context, objects).PurgeEndedAsync(seeded.UserId, Now, CancellationToken.None));
            Assert.True(await OwnedRecordCountAsync(context, seeded.UserId) > 0);
            Assert.True(await Purge(context, objects)
                .PurgeEndedAsync(seeded.UserId, Now.AddDays(2), CancellationToken.None));
        }

        await using (var context = database.CreateContext())
        {
            Assert.False(await Purge(context, objects)
                .PurgeEndedAsync(seeded.UserId, Now.AddDays(3), CancellationToken.None));
        }

        await using var assertion = database.CreateContext();
        Assert.Equal(
            Now.AddDays(2),
            (await assertion.Subscriptions.SingleAsync(item => item.UserId == seeded.UserId)).DataDeletedAt);
        Assert.Equal(1, await assertion.AuditEntries.CountAsync(item => item.Operation == EfUserDataPurge.AuditOperation));
    }

    [FunctionalFact]
    public async Task GivenPurgeFailsBeforeCommit_WhenPurged_ThenNothingDeletedAndNoStoredObjectRemoved()
    {
        await using var database = await BillingTestDatabase.CreateAsync(BillingTestDatabase.Sqlite);
        var objects = new MemoryObjectStore();
        Seeded seeded;
        int before;
        await using (var context = database.CreateContext())
        {
            seeded = await SeedAsync(context, objects, ended: Now.AddDays(-31));
            before = await OwnedRecordCountAsync(context, seeded.UserId);
            using var cancellation = new CancellationTokenSource();
            var saves = 0;
            context.SavingChanges += (_, _) =>
            {
                if (++saves == 3)
                {
                    cancellation.Cancel();
                }
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Purge(context, objects).PurgeEndedAsync(seeded.UserId, Now, cancellation.Token));
        }

        await using var assertion = database.CreateContext();
        Assert.Equal(before, await OwnedRecordCountAsync(assertion, seeded.UserId));
        Assert.Null((await assertion.Subscriptions.SingleAsync(item => item.UserId == seeded.UserId)).DataDeletedAt);
        Assert.Equal(3, objects.Keys.Count);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenLiveConnections_WhenRevokedForBilling_ThenTokensWipedSyncStoppedAndItemsQueued(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        var objects = new MemoryObjectStore();
        Seeded seeded;
        IReadOnlyList<PluggyItemDeletion> queued;
        await using (var context = database.CreateContext())
        {
            seeded = await SeedAsync(context, objects, ended: Now.AddDays(-1));

            queued = await new EfBillingConnectionStore(context)
                .RevokeAllAsync(seeded.UserId, Now, CancellationToken.None);
            Assert.Empty(await new EfBillingConnectionStore(context)
                .RevokeAllAsync(seeded.UserId, Now, CancellationToken.None));
        }

        Assert.Equal(["item-live"], queued.Select(item => item.ExternalReference));
        await using var assertion = database.CreateContext();
        var connections = await assertion.Connections.Where(item => item.UserId == seeded.UserId).ToListAsync();
        Assert.All(connections, connection =>
        {
            Assert.Equal(ConnectionStatus.Revoked, connection.Status);
            Assert.Empty(connection.AccessTokenCipher);
        });
        Assert.DoesNotContain(
            await assertion.ImportJobs.Where(item => item.UserId == seeded.UserId).ToListAsync(),
            job => job.Status is ImportJobStatus.Pending or ImportJobStatus.Running);
        Assert.Equal(1, await assertion.PluggyItemDeletions.CountAsync());
        Assert.Equal(
            ConnectionStatus.Active,
            (await assertion.Connections.SingleAsync(item => item.UserId == seeded.OtherUserId)).Status);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenSubscriptionsOfEveryKind_WhenUsersBeyondPlanListed_ThenOnlyEndedOrSyncHoldingConnections(
        string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        await using var context = database.CreateContext();
        var currency = new Currency("BRL", "Brazilian Real", 2);
        context.Add(currency);
        var ended = await UserWithConnectionAsync(context, currency, "ended");
        var sync = await UserWithConnectionAsync(context, currency, "sync");
        var openFinance = await UserWithConnectionAsync(context, currency, "open-finance");
        var suspended = await UserWithConnectionAsync(context, currency, "suspended");
        var none = await UserWithConnectionAsync(context, currency, "none");
        var endedRevoked = await UserWithConnectionAsync(context, currency, "ended-revoked");
        AddGrant(context, ended, Plan.SyncOpenFinance).End(Now, 30);
        AddGrant(context, sync, Plan.Sync);
        AddGrant(context, openFinance, Plan.SyncOpenFinance);
        AddPaid(context, suspended, Plan.SyncOpenFinance, SubscriptionState.Suspended);
        AddGrant(context, endedRevoked, Plan.SyncOpenFinance).End(Now, 30);
        (await context.Connections.SingleAsync(item => item.UserId == endedRevoked.Id)).Revoke(Now);
        await context.SaveChangesAsync();

        var users = await new EfBillingConnectionStore(context).UsersBeyondPlanAsync(CancellationToken.None);

        Assert.Equal(new[] { ended.Id, sync.Id }.Order(), users.Order());
        Assert.DoesNotContain(none.Id, users);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenSubscriptionsOfEveryKind_WhenRunCandidatesListed_ThenOnlyThoseTheRunMayActOnUntracked(
        string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        await using var context = database.CreateContext();
        var currency = new Currency("BRL", "Brazilian Real", 2);
        context.Add(currency);
        var grantWithEnd = await UserAsync(context, currency, "grant-end");
        var grantForever = await UserAsync(context, currency, "grant-forever");
        var paidActive = await UserAsync(context, currency, "paid-active");
        var paidCancelling = await UserAsync(context, currency, "paid-cancelling");
        var paidPastDue = await UserAsync(context, currency, "paid-past-due");
        var endedPending = await UserAsync(context, currency, "ended-pending");
        var endedDeleted = await UserAsync(context, currency, "ended-deleted");
        context.Subscriptions.Add(Granted(grantWithEnd, Plan.Sync, Now.AddDays(-1)));
        context.Subscriptions.Add(Granted(grantForever, Plan.Sync, null));
        AddPaid(context, paidActive, Plan.Sync, SubscriptionState.Active);
        AddPaid(context, paidCancelling, Plan.Sync, SubscriptionState.Active, cancels: true);
        AddPaid(context, paidPastDue, Plan.Sync, SubscriptionState.PastDue);
        AddGrant(context, endedPending, Plan.Sync).End(Now, 30);
        var deleted = AddGrant(context, endedDeleted, Plan.Sync);
        deleted.End(Now.AddDays(-40), 30);
        deleted.MarkDataDeleted(Now.AddDays(-10));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var candidates = await new EfSubscriptionStore(context).ListRunCandidatesAsync(CancellationToken.None);

        Assert.Equal(
            new[] { grantWithEnd.Id, paidActive.Id, paidCancelling.Id, paidPastDue.Id, endedPending.Id }.Order(),
            candidates.Select(item => item.UserId).Order());
        Assert.Empty(context.ChangeTracker.Entries<Subscription>());
    }

    private static EfUserDataPurge Purge(AppDbContext context, MemoryObjectStore objects) => new(
        context,
        new EfAttachmentLifecycleStore(context, objects),
        NullLogger<EfUserDataPurge>.Instance);

    private static async Task<Seeded> SeedAsync(AppDbContext context, MemoryObjectStore objects, DateTimeOffset ended)
    {
        var created = Now.AddDays(-90);
        var currency = new Currency("BRL", "Brazilian Real", 2);
        var user = new UserProfile(Guid.NewGuid(), "Ended", currency, created);
        user.RecordEmail("ended@example.test");
        var other = new UserProfile(Guid.NewGuid(), "Other", currency, created);
        context.AddRange(currency, user, other);
        await context.SaveChangesAsync();

        var subject = new AuditSubject(user);
        var local = new LocalAccount(user, "Local", [1], [2], LocalAccountStorageMode.InMemory, created);
        var account = new FinancialAccount(user, "Checking", null, FinancialAccountType.Checking, currency, 0m, created);
        var otherAccount = new FinancialAccount(other, "Other", null, FinancialAccountType.Cash, currency, 0m, created);
        var category = new Category(user, "Food", created);
        var otherCategory = new Category(other, "Food", created);
        var live = new Connection(user, TransactionSourceType.Pluggy, "item-live", [4], created);
        var revoked = new Connection(user, TransactionSourceType.Pluggy, "item-revoked", [5], created);
        revoked.Revoke(created);
        var otherConnection = new Connection(other, TransactionSourceType.Pluggy, "item-other", [6], created);
        var consent = new ProcessingConsent(user, ProcessingConsentPurpose.ExternalDataProcessing, "1.0", created);
        var subscription = Subscription.ForUser(user.Id);
        subscription.Grant(Plan.SyncOpenFinance, null, created);
        subscription.End(ended, 30);
        var billingEvent = new BillingEvent("moneta", "evt_1", "subscription.updated", created, created);
        billingEvent.RecordedFor(user.Id);
        context.AddRange(subject, local, account, otherAccount, category, otherCategory, live, revoked,
            otherConnection, consent, subscription, billingEvent);
        await context.SaveChangesAsync();

        var transaction = new FinancialTransaction(user, account, category, TransactionDirection.Expense, 5m,
            new DateOnly(2026, 11, 1), created, "Lunch");
        var otherTransaction = new FinancialTransaction(other, otherAccount, otherCategory,
            TransactionDirection.Expense, 5m, new DateOnly(2026, 11, 1), created, "Lunch");
        context.AddRange(transaction, otherTransaction, new ImportJob(user, live, null, null, created));
        await context.SaveChangesAsync();
        foreach (var (owner, key) in new[]
                 {
                     (transaction, "attachments/one.txt"), (transaction, "attachments/two.txt"),
                     (otherTransaction, "attachments/other.txt")
                 })
        {
            context.Attachments.Add(new Attachment(owner, key[12..], "text/plain", 7, key, created));
            await objects.WriteAsync(key, new MemoryStream([1, 2, 3]), CancellationToken.None);
        }

        await context.SaveChangesAsync();

        return new Seeded(user.Id, other.Id, subject.SubjectReference);
    }

    private static async Task<UserProfile> UserAsync(AppDbContext context, Currency currency, string name)
    {
        var user = new UserProfile(Guid.NewGuid(), name, currency, Now.AddDays(-90));
        context.Add(user);
        await context.SaveChangesAsync();

        return user;
    }

    private static async Task<UserProfile> UserWithConnectionAsync(
        AppDbContext context,
        Currency currency,
        string name)
    {
        var user = await UserAsync(context, currency, name);
        context.Add(new Connection(user, TransactionSourceType.Pluggy, $"item-{name}", [1], Now.AddDays(-90)));
        await context.SaveChangesAsync();

        return user;
    }

    private static Subscription Granted(UserProfile user, Plan plan, DateTimeOffset? until)
    {
        var subscription = Subscription.ForUser(user.Id);
        subscription.Grant(plan, until, Now.AddDays(-60));

        return subscription;
    }

    private static Subscription AddGrant(AppDbContext context, UserProfile user, Plan plan)
    {
        var subscription = Granted(user, plan, null);
        context.Subscriptions.Add(subscription);

        return subscription;
    }

    private static void AddPaid(
        AppDbContext context,
        UserProfile user,
        Plan plan,
        SubscriptionState state,
        bool cancels = false)
    {
        var subscription = Subscription.ForUser(user.Id);
        subscription.Apply(
            new SubscriptionSnapshot($"sub_{user.Id}", $"cus_{user.Id}", state, plan, BillingPeriod.Monthly,
                Now.AddDays(-3), cancels, null, null, null),
            Now.AddDays(-30),
            Now.AddDays(-30),
            30);
        context.Subscriptions.Add(subscription);
    }

    private static async Task<int> OwnedRecordCountAsync(AppDbContext context, long userId) =>
        await context.FinancialAccounts.CountAsync(item => item.UserId == userId) +
        await context.FinancialTransactions.CountAsync(item => item.UserId == userId) +
        await context.Attachments.CountAsync(item => item.Transaction.UserId == userId) +
        await context.Categories.CountAsync(item => item.UserId == userId) +
        await context.Connections.CountAsync(item => item.UserId == userId) +
        await context.ProcessingConsents.CountAsync(item => item.UserId == userId) +
        await context.ImportJobs.CountAsync(item => item.UserId == userId);

    private sealed record Seeded(long UserId, long OtherUserId, Guid AuditReference);

    private sealed class MemoryObjectStore : IAttachmentStore
    {
        private readonly Dictionary<string, byte[]> objects = new(StringComparer.Ordinal);

        public IReadOnlyCollection<string> Keys => objects.Keys;

        public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            objects[key] = copy.ToArray();
        }

        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(objects.TryGetValue(key, out var content)
                ? AttachmentReadResult.Found(new MemoryStream(content, writable: false))
                : AttachmentReadResult.NotFound);

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            objects.Remove(key);

            return Task.CompletedTask;
        }

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken)
        {
            foreach (var key in objects.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                objects.Remove(key);
            }

            return Task.CompletedTask;
        }

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class DeadlockException() : System.Data.Common.DbException("deadlock detected")
    {
        public override string SqlState => "40P01";
    }
}
