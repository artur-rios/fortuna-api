using ArturRios.Fortuna.Data.Accounts;
using ArturRios.Fortuna.Data.Attachments;
using ArturRios.Fortuna.Data.Billing;
using ArturRios.Fortuna.Data.Classification;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Data.Tests.Exports;
using ArturRios.Fortuna.Data.Users;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Planning;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Accounts;
using ArturRios.Fortuna.Shared.Classification;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Transactions;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests.Sync;

/// <summary>
///     The statements that bypass the change tracker (a reassignment, a merge, the deletion of every record an account
///     holds), and the deletions it sees, run with sync on and the journal interceptor attached.
/// </summary>
public sealed class SyncBulkJournalTests
{
    private static readonly DateTimeOffset Now = StoreTestData.Now;
    private static readonly DateOnly Today = StoreTestData.Today;

    [FunctionalFact]
    public async Task GivenCategoryReassigned_WhenCommitted_ThenEveryMovedTransactionUpserted()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        Category source, child, target;
        FinancialTransaction[] moved;
        FinancialTransaction stays, deleted;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.AttachRange(data.User, data.Currency, data.Category);
            var account = data.Account(seed, "Checking");
            source = new Category(data.User, "Food", Now);
            child = new Category(data.User, "Lunch", Now, source);
            target = new Category(data.User, "Meals", Now);
            seed.Categories.AddRange(source, child, target);
            moved =
            [
                Transaction(seed, data, account, source), Transaction(seed, data, account, source),
                Transaction(seed, data, account, child)
            ];
            stays = data.Transaction(seed, account, TransactionDirection.Expense, 4m);
            deleted = Transaction(seed, data, account, source);
            deleted.SoftDelete(Now);
            await seed.SaveChangesAsync();
        }

        journal.Requests.Request = new SyncRequest { UserId = data.User.Id };
        await using (var context = journal.CreateContext())
        {
            var result = await new EfCategoryStore(context, Attachments(context)).ReassignAsync(
                new CategoryTransactionReassignment(
                    data.User.PublicId, source.PublicId, target.PublicId, true, Now.AddMinutes(1)),
                CancellationToken.None);
            Assert.Equal(CategoryTransactionReassignmentOutcome.Succeeded, result.Outcome);
            Assert.Equal(3, result.ReassignedCount);
        }

        var changes = await journal.ChangesAsync();
        Assert.All(changes, change => Assert.Equal(SyncChangeKind.Upsert, change.Kind));
        Assert.Equal(
            moved.Select(transaction => ("transactions", transaction.PublicId)).Order(),
            changes.Select(change => (change.Resource, change.PublicId)).Order());
        Assert.DoesNotContain(changes, change => change.PublicId == stays.PublicId);
        Assert.DoesNotContain(changes, change => change.PublicId == deleted.PublicId);
        Assert.Equal(3, await journal.CounterAsync(data.User.Id));
        Assert.Equal(moved.Select(item => item.PublicId).Order(), journal.Requests.Request.Versions.Keys.Order());
    }

    [FunctionalFact]
    public async Task GivenCounterpartiesMerged_WhenCommitted_ThenTransactionsRulesAndSourceUpserted()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        Counterparty source, target;
        FinancialTransaction[] moved;
        FinancialTransaction stays;
        RecurringTransaction rule;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.AttachRange(data.User, data.Currency, data.Category);
            var account = data.Account(seed, "Checking");
            source = new Counterparty(data.User, "Shop", Now);
            target = new Counterparty(data.User, "Store", Now);
            seed.Counterparties.AddRange(source, target);
            moved =
            [
                Transaction(seed, data, account, data.Category, source),
                Transaction(seed, data, account, data.Category, source)
            ];
            stays = Transaction(seed, data, account, data.Category, target);
            rule = new RecurringTransaction(data.User, account, null, data.Category, TransactionDirection.Expense, 20m,
                RecurrenceFrequency.Monthly, Today, null, Now, counterparty: source);
            seed.RecurringTransactions.Add(rule);
            await seed.SaveChangesAsync();
        }

        journal.Requests.Request = new SyncRequest { UserId = data.User.Id };
        await using (var context = journal.CreateContext())
        {
            var result = await new EfCounterpartyStore(context).MergeAsync(
                new CounterpartyMerge(data.User.PublicId, source.PublicId, target.PublicId, Now.AddMinutes(1)),
                CancellationToken.None);
            Assert.Equal(CounterpartyMergeOutcome.Succeeded, result.Outcome);
        }

        var changes = await journal.ChangesAsync();
        Assert.All(changes, change => Assert.Equal(SyncChangeKind.Upsert, change.Kind));
        Assert.Equal(
            moved.Select(transaction => ("transactions", transaction.PublicId))
                .Append(("recurring-transactions", rule.PublicId))
                .Append(("counterparties", source.PublicId))
                .Order(),
            changes.Select(change => (change.Resource, change.PublicId)).Order());
        Assert.DoesNotContain(changes, change => change.PublicId == stays.PublicId);
        Assert.DoesNotContain(changes, change => change.PublicId == target.PublicId);
    }

    [FunctionalFact]
    public async Task GivenAccountHardDeleted_WhenCommitted_ThenAccountItsTransactionsAndTransferPurged()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        FinancialAccount source;
        Transfer transfer;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.AttachRange(data.User, data.Currency, data.Category);
            source = data.Account(seed, "Source");
            var destination = data.Account(seed, "Destination");
            transfer = data.Transfer(seed, source, destination, 25m);
            await seed.SaveChangesAsync();
            var cascade = transfer.SoftDelete(Now).CascadeId;
            transfer.OutboundTransaction.SoftDeleteFromCascade(cascade, Now);
            transfer.InboundTransaction!.SoftDeleteFromCascade(cascade, Now);
            source.SoftDelete(Now);
            await seed.SaveChangesAsync();
        }

        journal.Requests.Request = new SyncRequest { UserId = data.User.Id };
        await using (var context = journal.CreateContext())
        {
            var result = await new EfFinancialAccountStore(context, Attachments(context))
                .HardDeleteAsync(data.User.PublicId, source.PublicId, CancellationToken.None);
            Assert.Equal(FinancialAccountLifecycleOutcome.Succeeded, result.Outcome);
        }

        var changes = await journal.ChangesAsync();
        Assert.All(changes, change => Assert.Equal(SyncChangeKind.Purge, change.Kind));
        Assert.Equal(
            new[]
            {
                ("financial-accounts", source.PublicId), ("transactions", transfer.OutboundTransaction.PublicId),
                ("transactions", transfer.InboundTransaction.PublicId), ("transfers", transfer.PublicId)
            }.Order(),
            changes.Select(change => (change.Resource, change.PublicId)).Order());
        Assert.Equal(0, journal.Writer.LateLocks);
    }

    [FunctionalFact]
    public async Task GivenEndedSubscriptionPurged_WhenCommitted_ThenEveryRecordTombstonedAndProfileKept()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await using (var seed = journal.CreateContext())
        {
            await SeedOwnedRecordsAsync(seed, data);
        }

        await SeedEndedSubscriptionAsync(journal, data);
        var owned = await OwnedAsync(journal, data.User.Id);
        var before = await journal.ChangesAsync();
        // Every record has its journal row but the category, seeded before the journal was on.
        Assert.Equal(
            owned.Where(record => record.PublicId != data.Category.PublicId).Order(),
            before.Select(change => (change.Resource, change.PublicId)).Order());
        var last = before.Max(change => change.Sequence);
        var lateLocks = journal.Writer.LateLocks;

        await PurgeAsync(journal, data);

        var changes = await journal.ChangesAsync();
        Assert.All(changes, change => Assert.Equal(SyncChangeKind.Purge, change.Kind));
        Assert.All(changes, change => Assert.True(change.Sequence > last));
        Assert.Equal(owned.Order(), changes.Select(change => (change.Resource, change.PublicId)).Order());
        Assert.DoesNotContain(changes, change => change.Resource == SyncResources.Profile);
        Assert.Empty(await OwnedAsync(journal, data.User.Id));
        await using var assertion = journal.CreatePlainContext();
        Assert.True(await assertion.UserProfiles.AnyAsync(item => item.Id == data.User.Id));
        Assert.True(await assertion.SyncAccounts.AnyAsync(item => item.UserId == data.User.Id));
        Assert.Equal(lateLocks, journal.Writer.LateLocks);
    }

    [FunctionalFact]
    public async Task GivenRecordsPredatingTheJournal_WhenPurged_ThenTheyAreTombstonedToo()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await using (var seed = journal.CreatePlainContext())
        {
            await SeedOwnedRecordsAsync(seed, data);
        }

        await SeedEndedSubscriptionAsync(journal, data);
        var owned = await OwnedAsync(journal, data.User.Id);
        Assert.Empty(await journal.ChangesAsync());

        await PurgeAsync(journal, data);

        var changes = await journal.ChangesAsync();
        Assert.All(changes, change => Assert.Equal(SyncChangeKind.Purge, change.Kind));
        Assert.Equal(owned.Order(), changes.Select(change => (change.Resource, change.PublicId)).Order());
        Assert.Equal(owned.Count, await journal.CounterAsync(data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenNoAccountScope_WhenRecordsDeleted_ThenCounterLockedBeforeTheFirstDelete()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await using (var seed = journal.CreatePlainContext())
        {
            await SeedOwnedRecordsAsync(seed, data);
        }

        var statements = new SyncLockOrderTests.StatementLog();
        await using (var context = journal.CreateContext(statements))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            var user = await context.UserProfiles.SingleAsync(item => item.Id == data.User.Id);
            var records = await UserRecordsDeletion.CollectAsync(context, user, CancellationToken.None);
            await UserRecordsDeletion.DeleteRecordsAsync(
                context, records, SyncJournalMode.Tombstones, CancellationToken.None);
            await transaction.CommitAsync();
        }

        var all = statements.Commands;
        var locked = all.FindIndex(text => text.Contains("sync_account") && text.Contains("FOR UPDATE"));
        var deleted = all.FindIndex(text => text.Contains("DELETE FROM") || text.Contains("UPDATE fortuna."));
        Assert.InRange(locked, 0, deleted - 1);
        Assert.Equal(0, journal.Writer.LateLocks);
        Assert.All(await journal.ChangesAsync(), change => Assert.Equal(SyncChangeKind.Purge, change.Kind));
    }

    [FunctionalFact]
    public async Task GivenReplaceModeRestore_WhenCommitted_ThenRemovedRecordsTombstonedAndRestoredOnesUpserted()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        Tag replaced;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.Currencies.Add(new Currency("USD", "US Dollar", 2));
            await seed.SaveChangesAsync();
        }

        await using (var seed = journal.CreateContext())
        {
            seed.Attach(data.User);
            replaced = new Tag(data.User, "Replaced", Now);
            seed.Tags.Add(replaced);
            await seed.SaveChangesAsync();
        }

        ArchiveRestoreResult result;
        await using (var context = journal.CreateContext())
        using (SyncAccountScope.Enter(data.User.Id))
        {
            result = await new EfPersonalDataArchiveRestorer(
                    context,
                    new RecordingAttachmentStore(),
                    TimeProvider.System,
                    NullLogger<EfPersonalDataArchiveRestorer>.Instance)
                .RestoreAsync(
                    data.User.Id,
                    Guid.NewGuid(),
                    new MemoryStream(await File.ReadAllBytesAsync(ApiArchiveFixtureTests.FixturePath())),
                    ArchiveImportMode.Replace,
                    CancellationToken.None);
        }

        Assert.True(result.Succeeded, result.Reason);
        var changes = await journal.ChangesAsync();
        var purged = changes.Where(change => change.Kind == SyncChangeKind.Purge)
            .Select(change => (change.Resource, change.PublicId))
            .Order();
        Assert.Equal(new[] { ("categories", data.Category.PublicId), ("tags", replaced.PublicId) }.Order(), purged);
        var restored = await OwnedAsync(journal, data.User.Id);
        Assert.Equal(
            restored.Order(),
            changes.Where(change => change.Kind == SyncChangeKind.Upsert && change.Resource != SyncResources.Profile)
                .Select(change => (change.Resource, change.PublicId))
                .Order());
        Assert.Equal(result.Counts["transactions"], restored.Count(record => record.Resource == "transactions"));
        Assert.Equal(0, journal.Writer.LateLocks);
    }

    [FunctionalFact]
    public async Task GivenOwnExportRestoredAgain_WhenReplaced_ThenEveryRestoredRecordEndsAsAnUpsert()
    {
        // A replace that restores the ids it removes: each record is tombstoned and then made again under its own id in
        // one transaction, and its one journal row must end as the upsert, or the device would delete a live record.
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        await using (var seed = journal.CreatePlainContext())
        {
            seed.Currencies.Add(new Currency("USD", "US Dollar", 2));
            await seed.SaveChangesAsync();
        }

        var archive = await File.ReadAllBytesAsync(ApiArchiveFixtureTests.FixturePath());
        var counters = new List<long?>();
        for (var round = 0; round < 2; round++)
        {
            await using var context = journal.CreateContext();
            using (SyncAccountScope.Enter(data.User.Id))
            {
                var result = await new EfPersonalDataArchiveRestorer(
                        context,
                        new RecordingAttachmentStore(),
                        TimeProvider.System,
                        NullLogger<EfPersonalDataArchiveRestorer>.Instance)
                    .RestoreAsync(data.User.Id, Guid.NewGuid(), new MemoryStream(archive), ArchiveImportMode.Replace,
                        CancellationToken.None);
                Assert.True(result.Succeeded, result.Reason);
            }

            counters.Add(await journal.CounterAsync(data.User.Id));
        }

        // The second restore journaled every record again (its removals and its inserts), under the same ids.
        var restored = await OwnedAsync(journal, data.User.Id);
        Assert.True(counters[1] - counters[0] >= 2 * restored.Count, $"Counters {counters[0]} then {counters[1]}.");
        Assert.NotEmpty(restored);
        var rows = (await journal.ChangesAsync())
            .ToDictionary(change => (change.Resource, change.PublicId), change => change.Kind);
        Assert.All(restored, record => Assert.Equal(SyncChangeKind.Upsert, rows[record]));
        Assert.Equal(0, journal.Writer.LateLocks);
    }

    [FunctionalFact]
    public async Task GivenUserErased_WhenCommitted_ThenNoJournalRowCounterReceiptOrMappingRemains()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var other = await SeedOtherAccountAsync(journal, data);
        await using (var seed = journal.CreateContext())
        {
            await SeedOwnedRecordsAsync(seed, data);
        }

        await SeedReceiptsAsync(journal, data.User.Id, other);
        Assert.NotNull(await journal.CounterAsync(data.User.Id));

        await EraseAsync(journal.CreateContext(), data);

        await AssertForgottenAsync(journal, data.User.Id, other);
    }

    [FunctionalFact]
    public async Task GivenRowsWrittenThenSyncTurnedOff_WhenErased_ThenRowsRemoved()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var other = await SeedOtherAccountAsync(journal, data);
        await using (var seed = journal.CreateContext())
        {
            await SeedOwnedRecordsAsync(seed, data);
        }

        await SeedReceiptsAsync(journal, data.User.Id, other);
        Assert.Contains(await journal.ChangesAsync(), change => change.UserId == data.User.Id);

        // The context of a server whose sync was turned off: no journal writer, no interceptor.
        await EraseAsync(journal.CreatePlainContext(), data);

        await AssertForgottenAsync(journal, data.User.Id, other);
    }

    [UnitFact]
    public async Task GivenNoTransaction_WhenJournalCalled_ThenRefused()
    {
        var writer = new SyncJournalWriter(
            new SyncOptions(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays),
            new StubSyncRequestAccessor(),
            TimeProvider.System);
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseProvider.Configure(builder, DatabaseProvider.PostgreSql, "Host=localhost;Port=1;Database=never-opened");
        await using var context = new AppDbContext(
            builder.Options, NullLoggerFactory.Instance, DatabaseDiagnosticsOptions.Disabled, writer);
        IReadOnlyCollection<Guid> ids = [Guid.NewGuid()];

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncJournal.RecordUpsertsAsync(context, 1, "transactions", ids, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncJournal.TombstoneAsync(
                context, 1, new Dictionary<string, IReadOnlyCollection<Guid>> { ["transactions"] = ids },
                CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncJournal.ForgetAccountAsync(context, 1, CancellationToken.None));
    }

    private static FinancialTransaction Transaction(
        AppDbContext context,
        StoreTestData data,
        FinancialAccount account,
        Category category,
        Counterparty? counterparty = null)
    {
        var transaction = new FinancialTransaction(data.User, account, category, TransactionDirection.Expense, 5m,
            Today, Now, null, counterparty);
        context.FinancialTransactions.Add(transaction);

        return transaction;
    }

    private static EfAttachmentLifecycleStore Attachments(AppDbContext context) =>
        new(context, new RecordingAttachmentStore());

    // A record of every synced kind but installment plans and investment movements, and the links between them.
    private static async Task SeedOwnedRecordsAsync(AppDbContext context, StoreTestData data)
    {
        context.AttachRange(data.User, data.Currency, data.Category);
        var checking = data.Account(context, "Checking");
        var savings = data.Account(context, "Savings");
        var tag = new Tag(data.User, "Trip", Now);
        var shop = new Counterparty(data.User, "Shop", Now);
        context.AddRange(tag, shop);
        var expense = new FinancialTransaction(data.User, checking, data.Category, TransactionDirection.Expense, 5m,
            Today, Now, "Lunch", shop, [tag]);
        context.FinancialTransactions.Add(expense);
        data.Transfer(context, checking, savings, 10m);
        var investment = new Investment(data.User, "Fund", null, InvestmentType.Fund, data.Currency, Now);
        context.Investments.Add(investment);
        context.InvestmentValuations.Add(new InvestmentValuation(investment, 100m, Today, Now));
        context.Goals.Add(new Goal(data.User, "House", 1000m, data.Currency, Today.AddYears(1), [savings],
            [investment], Now));
        context.Budgets.Add(new Budget(data.User, 300m, data.Currency, BudgetPeriodType.Monthly,
            new DateOnly(2026, 9, 1), [data.Category], false, Now));
        context.RecurringTransactions.Add(new RecurringTransaction(data.User, checking, null, data.Category,
            TransactionDirection.Expense, 20m, RecurrenceFrequency.Monthly, Today, null, Now));
        context.Attachments.Add(
            new Attachment(expense, "receipt.txt", "text/plain", 3, "attachments/receipt.txt", Now));
        var card = new CreditCard(data.User, "Card", "Issuer", data.Currency, 1000m, 20, 5, null, Now);
        context.CreditCards.Add(card);
        await context.SaveChangesAsync();

        var charge = await SyncJournalTests.TransactionStore(context)
            .RecordAsync(SyncJournalTests.Charge(data, card, 10m), CancellationToken.None);
        Assert.Equal(TransactionRecordOutcome.Succeeded, charge.Outcome);
    }

    // Every synced record the account holds, read straight from the tables (the profile left out).
    private static async Task<HashSet<(string Resource, Guid PublicId)>> OwnedAsync(
        SyncJournalDatabase journal,
        long userId)
    {
        await using var context = journal.CreatePlainContext();
        var owned = new HashSet<(string, Guid)>();

        async Task Add(string resource, IQueryable<Guid> ids)
        {
            foreach (var id in await ids.ToListAsync())
            {
                owned.Add((resource, id));
            }
        }

        await Add("financial-accounts",
            context.FinancialAccounts.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("credit-cards", context.CreditCards.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("credit-card-statements",
            context.CreditCardStatements.Where(x => x.CreditCard.UserId == userId).Select(x => x.PublicId));
        await Add("investments", context.Investments.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("investment-movements",
            context.InvestmentMovements.Where(x => x.Investment.UserId == userId).Select(x => x.PublicId));
        await Add("investment-valuations",
            context.InvestmentValuations.Where(x => x.Investment.UserId == userId).Select(x => x.PublicId));
        await Add("transactions", context.FinancialTransactions.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("transfers",
            context.Transfers.Where(x => x.OutboundTransaction.UserId == userId).Select(x => x.PublicId));
        await Add("installment-plans",
            context.InstallmentPlans.Where(x => x.CreditCard.UserId == userId).Select(x => x.PublicId));
        await Add("recurring-transactions",
            context.RecurringTransactions.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("categories", context.Categories.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("tags", context.Tags.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("counterparties", context.Counterparties.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("budgets", context.Budgets.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("goals", context.Goals.Where(x => x.UserId == userId).Select(x => x.PublicId));
        await Add("attachments",
            context.Attachments.Where(x => x.Transaction.UserId == userId).Select(x => x.PublicId));

        return owned;
    }

    private static async Task SeedEndedSubscriptionAsync(SyncJournalDatabase journal, StoreTestData data)
    {
        await using var context = journal.CreatePlainContext();
        var subscription = Subscription.ForUser(data.User.Id);
        subscription.Grant(Plan.SyncOpenFinance, null, Now.AddDays(-90));
        subscription.End(Now.AddDays(-31), 30);
        context.Subscriptions.Add(subscription);
        await context.SaveChangesAsync();
    }

    private static async Task PurgeAsync(SyncJournalDatabase journal, StoreTestData data)
    {
        await using var context = journal.CreateContext();
        var purged = await new EfUserDataPurge(context, Attachments(context), NullLogger<EfUserDataPurge>.Instance)
            .PurgeEndedAsync(data.User.Id, Now, CancellationToken.None);
        Assert.True(purged);
    }

    // Another account with a journal row, a counter, a receipt and a mapping: an erasure leaves them.
    private static async Task<long> SeedOtherAccountAsync(SyncJournalDatabase journal, StoreTestData data)
    {
        UserProfile other;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.Attach(data.Currency);
            other = new UserProfile(Guid.NewGuid(), "Other", data.Currency, Now);
            seed.UserProfiles.Add(other);
            await seed.SaveChangesAsync();
        }

        await using (var context = journal.CreateContext())
        {
            context.AttachRange(other, data.Currency);
            context.Tags.Add(new Tag(other, "Other", Now));
            await context.SaveChangesAsync();
        }

        return other.Id;
    }

    private static async Task SeedReceiptsAsync(SyncJournalDatabase journal, long userId, long other)
    {
        await using var context = journal.CreatePlainContext();
        foreach (var owner in new[] { userId, other })
        {
            context.ReplayReceipts.Add(new ReplayReceipt(owner, $"replay-{owner}", Now));
            context.SyncSuperseded.Add(
                new SyncSuperseded(owner, $"replay-{owner}", Guid.NewGuid(), Guid.NewGuid(), Now));
        }

        await context.SaveChangesAsync();
    }

    private static async Task EraseAsync(AppDbContext context, StoreTestData data)
    {
        await using (context)
        {
            var result = await new EfUserErasureStore(
                    context, Attachments(context), NullLogger<EfUserErasureStore>.Instance)
                .EraseAsync(data.User.PublicId, Now, CancellationToken.None);
            Assert.NotNull(result);
        }
    }

    private static async Task AssertForgottenAsync(SyncJournalDatabase journal, long userId, long other)
    {
        await using var context = journal.CreatePlainContext();
        Assert.False(await context.UserProfiles.AnyAsync(item => item.Id == userId));
        Assert.False(await context.SyncChanges.AnyAsync(item => item.UserId == userId));
        Assert.False(await context.SyncAccounts.AnyAsync(item => item.UserId == userId));
        Assert.False(await context.ReplayReceipts.AnyAsync(item => item.UserId == userId));
        Assert.False(await context.SyncSuperseded.AnyAsync(item => item.UserId == userId));
        Assert.True(await context.SyncChanges.AnyAsync(item => item.UserId == other));
        Assert.True(await context.SyncAccounts.AnyAsync(item => item.UserId == other));
        Assert.True(await context.ReplayReceipts.AnyAsync(item => item.UserId == other));
        Assert.True(await context.SyncSuperseded.AnyAsync(item => item.UserId == other));
    }
}
