using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests.Sync;

/// <summary>
///     The daily clean-up's store: expired purge rows go with the account's <c>removed_through</c> raised in the same
///     transaction; receipts, abandoned claims and superseded mappings go by their creation time.
/// </summary>
public sealed class SyncCleanupStoreTests
{
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-06-01T00:00:00Z");
    private static readonly DateTimeOffset Old = Cutoff.AddDays(-1);
    private static readonly DateTimeOffset Recent = Cutoff.AddDays(1);

    [FunctionalFact]
    public async Task GivenOldAndNewTombstones_WhenRemoved_ThenOnlyOldGoneAndRemovedThroughIsTheNewestRemoved()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var user = data.User.Id;
        await SeedChangesAsync(journal, user, 9,
            (1, SyncChangeKind.Purge, Old), (2, SyncChangeKind.Purge, Old.AddDays(-5)),
            (3, SyncChangeKind.Purge, Recent), (4, SyncChangeKind.Purge, Old));

        var removed = await RemoveTombstonesAsync(journal);

        Assert.Equal(3, removed);
        Assert.Equal([3L], (await journal.ChangesAsync()).Select(change => change.Sequence));
        Assert.Equal((9L, 4L), await CounterAsync(journal, user));
    }

    [FunctionalFact]
    public async Task GivenRemovedThroughAlreadyHigher_WhenRemoved_ThenItNeverGoesDown()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await SeedChangesAsync(journal, data.User.Id, 9, (1, SyncChangeKind.Purge, Old));
        await using (var context = journal.CreatePlainContext())
        {
            await context.Database.ExecuteSqlRawAsync("UPDATE fortuna.sync_account SET removed_through = 7");
        }

        await RemoveTombstonesAsync(journal);

        Assert.Equal((9L, 7L), await CounterAsync(journal, data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenOldUpsertRow_WhenRemoved_ThenKept()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await SeedChangesAsync(journal, data.User.Id, 5, (2, SyncChangeKind.Upsert, Old));

        var removed = await RemoveTombstonesAsync(journal);

        Assert.Equal(0, removed);
        Assert.Equal([2L], (await journal.ChangesAsync()).Select(change => change.Sequence));
        Assert.Equal((5L, 0L), await CounterAsync(journal, data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenTwoAccounts_WhenRemoved_ThenEachKeepsItsOwnRemovedThrough()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var first = await SyncJournalTests.SeedAsync(journal);
        var second = await SeedUserAsync(journal, first);
        await SeedChangesAsync(journal, first.User.Id, 5, (5, SyncChangeKind.Purge, Old));
        await SeedChangesAsync(journal, second, 8, (2, SyncChangeKind.Purge, Old), (8, SyncChangeKind.Purge, Recent));

        await RemoveTombstonesAsync(journal);

        Assert.Equal((5L, 5L), await CounterAsync(journal, first.User.Id));
        Assert.Equal((8L, 2L), await CounterAsync(journal, second));
    }

    [FunctionalFact]
    public async Task GivenOldRatePurge_WhenRemoved_ThenTheRateCounterRaisesItsRemovedThrough()
    {
        // Deleted exchange rates are journaled as purges on the counter with no user; it is cleaned the same way.
        await using var journal = await SyncJournalDatabase.CreateAsync();
        await SeedChangesAsync(journal, null, 4, (3, SyncChangeKind.Purge, Old), (4, SyncChangeKind.Purge, Recent));

        var removed = await RemoveTombstonesAsync(journal);

        Assert.Equal(1, removed);
        Assert.Equal([4L], (await journal.ChangesAsync()).Select(change => change.Sequence));
        Assert.Equal((4L, 3L), await CounterAsync(journal, null));
    }

    [FunctionalFact]
    public async Task GivenOldReceiptAndOldClaim_WhenRemoved_ThenBothGone()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await using (var context = journal.CreatePlainContext())
        {
            context.ReplayReceipts.AddRange(
                new ReplayReceipt(data.User.Id, "completed-old", Old),
                new ReplayReceipt(data.User.Id, "claim-old", Old),
                new ReplayReceipt(data.User.Id, "claim-live", Recent));
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE fortuna.replay_receipt SET status = 200, completed_at = created_at WHERE replay_id = 'completed-old'");
        }

        var removed = await RemoveReceiptsAsync(journal);

        Assert.Equal(2, removed);
        await using var check = journal.CreatePlainContext();
        Assert.Equal(["claim-live"], await check.ReplayReceipts.Select(item => item.ReplayId).ToListAsync());
    }

    [FunctionalFact]
    public async Task GivenOldAndNewSupersededMappings_WhenReceiptsRemoved_ThenOnlyOldGone()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await using (var context = journal.CreatePlainContext())
        {
            context.SyncSuperseded.AddRange(
                new SyncSuperseded(data.User.Id, "old", Guid.NewGuid(), Guid.NewGuid(), Old),
                new SyncSuperseded(data.User.Id, "new", Guid.NewGuid(), Guid.NewGuid(), Recent));
            await context.SaveChangesAsync();
        }

        var removed = await RemoveReceiptsAsync(journal);

        Assert.Equal(1, removed);
        await using var check = journal.CreatePlainContext();
        Assert.Equal(["new"], await check.SyncSuperseded.Select(item => item.ReplayId).ToListAsync());
    }

    private static async Task<int> RemoveTombstonesAsync(SyncJournalDatabase journal)
    {
        await using var context = journal.CreatePlainContext();

        return await Store(journal, context).RemoveTombstonesAsync(Cutoff, CancellationToken.None);
    }

    private static async Task<int> RemoveReceiptsAsync(SyncJournalDatabase journal)
    {
        await using var context = journal.CreatePlainContext();

        return await Store(journal, context).RemoveReceiptsAsync(Cutoff, CancellationToken.None);
    }

    private static EfSyncCleanupStore Store(SyncJournalDatabase journal, Data.Configuration.AppDbContext context) =>
        new(context, journal.Writer, NullLogger<EfSyncCleanupStore>.Instance);

    // One row per (sequence, kind, changedAt) for the user (null: the exchange rates), and the counter row.
    private static async Task SeedChangesAsync(
        SyncJournalDatabase journal,
        long? userId,
        long lastSequence,
        params (long Sequence, SyncChangeKind Kind, DateTimeOffset ChangedAt)[] rows)
    {
        await using var context = journal.CreatePlainContext();
        foreach (var row in rows)
        {
            context.SyncChanges.Add(new SyncChange(
                userId, "tags", Guid.NewGuid(), row.Sequence, row.Kind, null, row.ChangedAt));
        }

        await context.SaveChangesAsync();
        await context.Database.ExecuteSqlRawAsync(
            $"INSERT INTO fortuna.sync_account (user_id, last_sequence, removed_through) VALUES ({userId?.ToString() ?? "NULL"}, {lastSequence}, 0) "
            + "ON CONFLICT (user_id) DO UPDATE SET last_sequence = EXCLUDED.last_sequence");
    }

    private static async Task<(long Last, long Removed)> CounterAsync(SyncJournalDatabase journal, long? userId)
    {
        await using var context = journal.CreatePlainContext();
        var counter = await context.SyncAccounts.AsNoTracking().SingleAsync(item => item.UserId == userId);

        return (counter.LastSequence, counter.RemovedThrough);
    }

    private static async Task<long> SeedUserAsync(SyncJournalDatabase journal, StoreTestData data)
    {
        await using var context = journal.CreatePlainContext();
        context.Attach(data.Currency);
        var user = new UserProfile(Guid.NewGuid(), "Other", data.Currency, StoreTestData.Now);
        context.UserProfiles.Add(user);
        await context.SaveChangesAsync();

        return user.Id;
    }
}
