using System.Data.Common;
using System.IO.Compression;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Data.Tests.Exports;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ArturRios.Fortuna.Data.Tests.Sync;

/// <summary>An account's change feed, read from its journal on PostgreSQL with sync on.</summary>
public sealed class SyncFeedReaderTests
{
    private static readonly DateTimeOffset Now = StoreTestData.Now;
    private static readonly DateOnly Today = StoreTestData.Today;

    [FunctionalFact]
    public async Task GivenSeededAccount_WhenFeedRead_ThenEveryRecordEqualsItsArchiveRecord()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var objects = new RecordingAttachmentStore();
        UserProfile user;
        await using (var seed = journal.CreatePlainContext())
        {
            var brl = new Currency("BRL", "Brazilian Real", 2);
            user = new UserProfile(ArchiveFixtureSeed.Id(1, 1), "Fixture Owner", brl, ArchiveFixtureSeed.FixedNow);
            seed.AddRange(brl, user);
            await seed.SaveChangesAsync();
            await ArchiveFixtureSeed.SeedAsync(seed, user.Id, new FixedTime(ArchiveFixtureSeed.FixedNow), objects);
        }

        var archive = await ArchivePartsAsync(journal, user.PublicId, objects);
        await using (var context = journal.CreateContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            await SyncJournal.RecordUpsertsAsync(context, user.Id, SyncResources.Profile, [user.PublicId], default);
            foreach (var (resource, records) in archive)
            {
                await SyncJournal.RecordUpsertsAsync(
                    context, user.Id, resource, records.Keys.ToArray(), default);
            }

            await transaction.CommitAsync();
        }

        var page = await ReadAsync(journal, user.PublicId, SyncCursor.Start(user.PublicId), 1000);

        Assert.False(page.HasMore);
        Assert.All(page.Changes, change => Assert.Equal(SyncChangeKind.Upsert, change.Kind));
        var profile = Assert.Single(page.Changes, change => change.Resource == SyncResources.Profile);
        Assert.True(JsonNode.DeepEquals(
            new JsonObject { ["displayName"] = "Fixture Owner", ["displayCurrency"] = "BRL" }, profile.Record));
        var compared = 0;
        foreach (var (resource, records) in archive)
        {
            foreach (var (id, expected) in records)
            {
                var change = Assert.Single(page.Changes, item => item.Id == id);
                Assert.Equal(resource, change.Resource);
                Assert.Equal(change.Sequence, change.Version);
                var actual = change.Record!.DeepClone().AsObject();
                if (resource == PersonalDataArchiveCoverage.Attachments.Name)
                {
                    // The file is downloaded separately: the feed names no path inside an archive.
                    Assert.Null(actual["archivePath"]);
                    Assert.True(actual.Remove("archivePath"));
                    Assert.True(expected.Remove("archivePath"));
                }

                Assert.True(JsonNode.DeepEquals(expected, actual), $"{resource} {id}: {expected} != {actual}");
                compared++;
            }
        }

        Assert.Equal(compared + 1, page.Changes.Count);
        Assert.True(compared > 50, $"Only {compared} records were compared.");
    }

    [FunctionalFact]
    public async Task GivenRecordChangedTwice_WhenRead_ThenOnceAtItsLatestVersion()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        FinancialAccount first, second;
        await using (var context = journal.CreateContext())
        {
            context.AttachRange(data.User, data.Currency);
            first = data.Account(context, "First");
            await context.SaveChangesAsync();
            second = data.Account(context, "Second");
            await context.SaveChangesAsync();
            first.UpdateDetails("Renamed", null, FinancialAccountType.Checking, Now.AddMinutes(1));
            await context.SaveChangesAsync();
            first.UpdateDetails("Renamed again", null, FinancialAccountType.Checking, Now.AddMinutes(2));
            await context.SaveChangesAsync();
        }

        var page = await ReadAsync(journal, data.User.PublicId, SyncCursor.Start(data.User.PublicId), 10);

        Assert.Equal(
            [(second.PublicId, 2L), (first.PublicId, 4L)],
            page.Changes.Select(change => (change.Id, change.Version)));
        Assert.Equal("Renamed again", page.Changes[1].Record!["name"]!.GetValue<string>());
        Assert.Equal(new SyncCursor(data.User.PublicId, 4, 0), page.Cursor);
    }

    [FunctionalFact]
    public async Task GivenFiveChanges_WhenReadTwoAtATime_ThenThreePagesWithoutGapOrRepeat()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await CreateAccountsAsync(journal, data, 5);
        var cursor = SyncCursor.Start(data.User.PublicId);
        var pages = new List<SyncFeedPage>();

        do
        {
            var page = await ReadAsync(journal, data.User.PublicId, cursor, 2);
            pages.Add(page);
            cursor = page.Cursor;
        } while (pages[^1].HasMore && pages.Count < 10);

        Assert.Equal([2, 2, 1], pages.Select(page => page.Changes.Count));
        Assert.Equal([true, true, false], pages.Select(page => page.HasMore));
        Assert.Equal([1L, 2, 3, 4, 5], pages.SelectMany(page => page.Changes).Select(change => change.Sequence));
        Assert.Equal(new SyncCursor(data.User.PublicId, 5, 0), cursor);
    }

    [FunctionalFact]
    public async Task GivenChangeCommittedAfterAPage_WhenNextPageRead_ThenItArrives()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var accounts = await CreateAccountsAsync(journal, data, 2);
        var first = await ReadAsync(journal, data.User.PublicId, SyncCursor.Start(data.User.PublicId), 10);

        await using (var context = journal.CreateContext())
        {
            var account = await context.FinancialAccounts.SingleAsync(item => item.PublicId == accounts[0]);
            account.UpdateDetails("Renamed", null, FinancialAccountType.Checking, Now.AddMinutes(1));
            await context.SaveChangesAsync();
        }

        var next = await ReadAsync(journal, data.User.PublicId, first.Cursor, 10);

        Assert.False(first.HasMore);
        var change = Assert.Single(next.Changes);
        Assert.Equal((accounts[0], 3L, SyncChangeKind.Upsert), (change.Id, change.Version, change.Kind));
        Assert.Equal("Renamed", change.Record!["name"]!.GetValue<string>());
    }

    [FunctionalFact]
    public async Task GivenPurge_WhenRead_ThenNoRecord()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var account = (await CreateAccountsAsync(journal, data, 1))[0];
        await using (var context = journal.CreateContext())
        {
            context.FinancialAccounts.Remove(
                await context.FinancialAccounts.SingleAsync(item => item.PublicId == account));
            await context.SaveChangesAsync();
        }

        var page = await ReadAsync(journal, data.User.PublicId, SyncCursor.Start(data.User.PublicId), 10);

        var change = Assert.Single(page.Changes);
        Assert.Equal(
            (2L, "financial-accounts", account, SyncChangeKind.Purge, 2L),
            (change.Sequence, change.Resource, change.Id, change.Kind, change.Version));
        Assert.Null(change.Record);
    }

    [FunctionalFact]
    public async Task GivenUpsertRowWhoseRecordIsGone_WhenRead_ThenAnsweredAsAPurge()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var gone = Guid.NewGuid();
        await using (var context = journal.CreateContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            await SyncJournal.RecordUpsertsAsync(context, data.User.Id, "tags", [gone], default);
            await transaction.CommitAsync();
        }

        var page = await ReadAsync(journal, data.User.PublicId, SyncCursor.Start(data.User.PublicId), 10);

        var change = Assert.Single(page.Changes);
        Assert.Equal((1L, "tags", gone, SyncChangeKind.Purge, 1L, (JsonObject?)null),
            (change.Sequence, change.Resource, change.Id, change.Kind, change.Version, change.Record));
    }

    [FunctionalFact]
    public async Task GivenRates_WhenRead_ThenAfterTheChangesWithTheirExactRate()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        Currency dollar;
        await using (var seed = journal.CreatePlainContext())
        {
            dollar = new Currency("USD", "US Dollar", 2);
            seed.Currencies.Add(dollar);
            await seed.SaveChangesAsync();
        }

        var account = (await CreateAccountsAsync(journal, data, 1))[0];
        await using (var context = journal.CreateContext())
        {
            context.ExchangeRates.Add(new ExchangeRate(
                dollar.Id, data.Currency.Id, 5.12345678m, Today, ExchangeRateSource.Published));
            await context.SaveChangesAsync();
            context.ExchangeRates.Add(new ExchangeRate(
                data.Currency.Id, dollar.Id, 0.19m, Today.AddDays(-1), ExchangeRateSource.Manual));
            await context.SaveChangesAsync();
        }

        var page = await ReadAsync(journal, data.User.PublicId, SyncCursor.Start(data.User.PublicId), 10);
        var after = await ReadAsync(journal, data.User.PublicId, page.Cursor, 10);

        Assert.Equal(account, Assert.Single(page.Changes).Id);
        Assert.Equal(
            [
                new SyncRateChange("USD", "BRL", Today, ExchangeRateSource.Published, 5.12345678m),
                new SyncRateChange("BRL", "USD", Today.AddDays(-1), ExchangeRateSource.Manual, 0.19m)
            ],
            page.Rates);
        Assert.Equal("5.12345678", page.Rates[0].Rate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(new SyncCursor(data.User.PublicId, 1, 2), page.Cursor);
        Assert.Empty(after.Changes);
        Assert.Empty(after.Rates);
    }

    [FunctionalFact]
    public async Task GivenAnotherAccount_WhenRead_ThenNoneOfItsRows()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        UserProfile other;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.Attach(data.Currency);
            other = new UserProfile(Guid.NewGuid(), "Other", data.Currency, Now);
            seed.UserProfiles.Add(other);
            await seed.SaveChangesAsync();
        }

        var own = (await CreateAccountsAsync(journal, data, 1))[0];
        await using (var context = journal.CreateContext())
        {
            context.AttachRange(other, data.Currency);
            context.FinancialAccounts.Add(new FinancialAccount(
                other, "Theirs", null, FinancialAccountType.Checking, data.Currency, 0m, Now));
            context.FinancialAccounts.Add(new FinancialAccount(
                other, "Theirs too", null, FinancialAccountType.Checking, data.Currency, 0m, Now));
            await context.SaveChangesAsync();
        }

        var page = await ReadAsync(journal, data.User.PublicId, SyncCursor.Start(data.User.PublicId), 10);

        Assert.Equal(own, Assert.Single(page.Changes).Id);
        Assert.Equal(new SyncCursor(data.User.PublicId, 1, 0), page.Cursor);
    }

    [FunctionalTheory]
    [InlineData(2L, true)]
    [InlineData(5L, false)]
    [InlineData(6L, false)]
    public async Task GivenRemovedTombstones_WhenReadAfterACursor_ThenExpiredOnlyBelowThem(long after, bool expired)
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await CreateAccountsAsync(journal, data, 6);
        await using (var context = journal.CreatePlainContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE fortuna.sync_account SET removed_through = 5 WHERE user_id = {0}", data.User.Id);
        }

        var page = await ReadAsync(journal, data.User.PublicId, new SyncCursor(data.User.PublicId, after, 0), 10);

        Assert.Equal(expired, page.Expired);
    }

    [FunctionalFact]
    public async Task GivenCleanUpCommittingBetweenTheCounterAndTheRows_WhenRead_ThenTheFullPageOrExpired()
    {
        // Accounts 1-4 (sequences 1-4); 2 and 3 purged (5, 6); account 5 (7). The device read through 4.
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var accounts = await CreateAccountsAsync(journal, data, 4);
        await using (var context = journal.CreateContext())
        {
            context.FinancialAccounts.RemoveRange(await context.FinancialAccounts
                .Where(item => item.PublicId == accounts[1] || item.PublicId == accounts[2])
                .OrderBy(item => item.Id)
                .ToListAsync());
            await context.SaveChangesAsync();
        }

        await using (var context = journal.CreateContext())
        {
            context.AttachRange(data.User, data.Currency);
            data.Account(context, "Account 5");
            await context.SaveChangesAsync();
        }

        // The daily clean-up (Task 11) removes the tombstones and raises removed_through in one transaction; here it
        // commits after the reader has read the counter and before it reads the journal rows.
        var cleanUp = new BeforeFirstJournalRead(async () =>
        {
            await using var cleaning = journal.CreatePlainContext();
            await using var transaction = await cleaning.Database.BeginTransactionAsync();
            await cleaning.SyncChanges
                .Where(row => row.UserId == data.User.Id && row.Kind == SyncChangeKind.Purge)
                .ExecuteDeleteAsync();
            await cleaning.Database.ExecuteSqlRawAsync(
                "UPDATE fortuna.sync_account SET removed_through = 6 WHERE user_id = {0}", data.User.Id);
            await transaction.CommitAsync();
        });
        await using var reading = journal.CreatePlainContext(cleanUp);

        var page = await new EfSyncFeedReader(reading).ReadChangesAsync(
            data.User.PublicId, new SyncCursor(data.User.PublicId, 4, 0), 10, default);

        Assert.True(cleanUp.Ran);
        var purged = page.Changes
            .Where(change => change.Kind == SyncChangeKind.Purge)
            .Select(change => change.Id)
            .Order()
            .ToArray();
        Assert.True(
            page.Expired || purged.SequenceEqual(new[] { accounts[1], accounts[2] }.Order()),
            $"A page without the removed tombstones that is not expired: purges [{string.Join(", ", purged)}].");
    }

    [FunctionalFact]
    public async Task GivenChangesAndRates_WhenCurrentRead_ThenTheCursorOfBothCountersAndTheAccountSequence()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await CreateAccountsAsync(journal, data, 3);
        await using (var context = journal.CreatePlainContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE fortuna.sync_account SET last_sequence = 9 WHERE user_id IS NULL");
        }

        await using var reading = journal.CreatePlainContext();
        var current = await new EfSyncFeedReader(reading).CurrentAsync(data.User.PublicId, default);

        Assert.Equal((new SyncCursor(data.User.PublicId, 3, 9), 3L), current);
    }

    private static async Task<SyncFeedPage> ReadAsync(
        SyncJournalDatabase journal,
        Guid accountId,
        SyncCursor after,
        int limit)
    {
        await using var context = journal.CreatePlainContext();

        return await new EfSyncFeedReader(context).ReadChangesAsync(accountId, after, limit, default);
    }

    /// <summary>Creates <paramref name="count" /> accounts, one save each, so each takes the next sequence.</summary>
    private static async Task<Guid[]> CreateAccountsAsync(SyncJournalDatabase journal, StoreTestData data, int count)
    {
        var ids = new List<Guid>();
        await using var context = journal.CreateContext();
        context.AttachRange(data.User, data.Currency);
        for (var index = 0; index < count; index++)
        {
            ids.Add(data.Account(context, $"Account {index}").PublicId);
            await context.SaveChangesAsync();
        }

        return ids.ToArray();
    }

    /// <summary>The account's archive records of every synced part but the profile, by part and public id.</summary>
    private static async Task<Dictionary<string, Dictionary<Guid, JsonObject>>> ArchivePartsAsync(
        SyncJournalDatabase journal,
        Guid userId,
        RecordingAttachmentStore objects)
    {
        await using var context = journal.CreatePlainContext();
        var built = await new EfPersonalDataArchiveBuilder(context, objects).BuildAsync(
            userId, ArchiveFixtureSeed.FixedNow, ArchiveFixtureSeed.FixedNow.AddHours(24), default);
        using var zip = new ZipArchive(new MemoryStream(built.Archive!.Content), ZipArchiveMode.Read);
        var parts = new Dictionary<string, Dictionary<Guid, JsonObject>>(StringComparer.Ordinal);
        foreach (var resource in SyncResources.All.Where(item => item.Name != SyncResources.Profile))
        {
            await using var stream = zip.GetEntry($"data/{resource.Name}.json")!.Open();
            var records = (await JsonNode.ParseAsync(stream))!["records"]!.AsArray();
            parts[resource.Name] = records.Select(record => record!.AsObject())
                .ToDictionary(record => record["publicId"]!.GetValue<Guid>(), record => record.DeepClone().AsObject());
        }

        return parts;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Runs <paramref name="action" /> once, just before the first query that reads the journal's rows.</summary>
    private sealed class BeforeFirstJournalRead(Func<Task> action) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!Ran && command.CommandText.Contains("sync_change", StringComparison.Ordinal))
            {
                Ran = true;
                await action();
            }

            return result;
        }
    }
}
