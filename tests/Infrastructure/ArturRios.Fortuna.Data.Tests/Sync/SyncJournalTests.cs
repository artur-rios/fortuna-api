using ArturRios.Fortuna.Data.Attachments;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Data.Transactions;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Planning;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Transactions;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests.Sync;

public sealed class SyncJournalTests
{
    private static readonly DateTimeOffset Now = StoreTestData.Now;
    private static readonly DateOnly Today = StoreTestData.Today;

    [FunctionalFact]
    public async Task GivenSyncOff_WhenAccountCreated_ThenNoJournalRow()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync(enabled: false);
        var data = await SeedAsync(journal);

        await using (var context = journal.CreateContext())
        {
            context.Attach(data.User);
            data.Account(context, "Checking");
            await context.SaveChangesAsync();
        }

        Assert.Empty(await journal.ChangesAsync());
        Assert.Null(await journal.CounterAsync(data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenAccountCreated_WhenSaved_ThenOneUpsertRowAndCounterOne()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        FinancialAccount account;

        await using (var context = journal.CreateContext())
        {
            context.Attach(data.User);
            account = data.Account(context, "Checking");
            await context.SaveChangesAsync();
        }

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal((data.User.Id, "financial-accounts", account.PublicId, 1L, SyncChangeKind.Upsert, Now),
            (change.UserId!.Value, change.Resource, change.PublicId, change.Sequence, change.Kind, change.ChangedAt));
        Assert.Equal(1, await journal.CounterAsync(data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenAccountUpdatedTwice_WhenSaved_ThenOneRowAtTheLatestSequence()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        await using var context = journal.CreateContext();
        context.Attach(data.User);
        var account = data.Account(context, "Checking");
        await context.SaveChangesAsync();

        account.UpdateDetails("Savings", null, FinancialAccountType.Checking, Now.AddMinutes(1));
        await context.SaveChangesAsync();
        account.UpdateDetails("Wallet", null, FinancialAccountType.Checking, Now.AddMinutes(2));
        await context.SaveChangesAsync();

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal((account.PublicId, 3L, SyncChangeKind.Upsert), (change.PublicId, change.Sequence, change.Kind));
        Assert.Equal(3, await journal.CounterAsync(data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenTwoAccounts_WhenEachWrites_ThenSequencesAreIndependent()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var first = await SeedAsync(journal);
        var second = await SeedOtherUserAsync(journal, first.Currency);

        await using (var context = journal.CreateContext())
        {
            context.AttachRange(first.User, second);
            first.Account(context, "First");
            context.FinancialAccounts.Add(new FinancialAccount(
                second, "Second", null, FinancialAccountType.Checking, first.Currency, 0m, Now));
            await context.SaveChangesAsync();
        }

        var changes = await journal.ChangesAsync();
        Assert.Equal(2, changes.Count);
        Assert.All(changes, change => Assert.Equal(1, change.Sequence));
        Assert.Equal([first.User.Id, second.Id], changes.Select(change => change.UserId!.Value).Order());
    }

    [FunctionalFact]
    public async Task GivenNewStatementForACharge_WhenSaved_ThenOwnedByTheCardsUser()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        var card = await SeedCardAsync(journal, data);

        await using (var context = journal.CreateContext())
        {
            var result = await TransactionStore(context).RecordAsync(Charge(data, card, 10m), CancellationToken.None);
            Assert.Equal(TransactionRecordOutcome.Succeeded, result.Outcome);
        }

        var statement = Assert.Single(await journal.ChangesAsync(), change => change.Resource == "credit-card-statements");
        Assert.Equal(data.User.Id, statement.UserId);
        Assert.Contains(await journal.ChangesAsync(), change => change.Resource == "transactions");
    }

    [FunctionalFact]
    public async Task GivenTransactionTaggedAndUntagged_WhenSaved_ThenTransactionUpsertedEachTime()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        FinancialTransaction transaction;
        Tag tag;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.AttachRange(data.User, data.Category);
            var account = data.Account(seed, "Checking");
            transaction = data.Transaction(seed, account, TransactionDirection.Expense, 5m);
            tag = new Tag(data.User, "Trip", Now);
            seed.Tags.Add(tag);
            await seed.SaveChangesAsync();
        }

        // Only the link changes: the transaction itself is never loaded, so no row of it is modified.
        await using (var context = journal.CreateContext())
        {
            context.Set<Dictionary<string, object>>("FinancialTransactionTag").Add(Link(transaction.Id, tag.Id));
            await context.SaveChangesAsync();
        }

        Assert.Equal(1, Assert.Single(await journal.ChangesAsync(), change => change.PublicId == transaction.PublicId).Sequence);

        await using (var context = journal.CreateContext())
        {
            context.Set<Dictionary<string, object>>("FinancialTransactionTag").Remove(Link(transaction.Id, tag.Id));
            await context.SaveChangesAsync();
        }

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal(("transactions", transaction.PublicId, 2L, SyncChangeKind.Upsert, data.User.Id),
            (change.Resource, change.PublicId, change.Sequence, change.Kind, change.UserId!.Value));

        static Dictionary<string, object> Link(long transactionId, long tagId) => new()
        {
            ["FinancialTransactionId"] = transactionId,
            ["TagId"] = tagId
        };
    }

    [FunctionalFact]
    public async Task GivenBudgetCategoriesChanged_WhenSaved_ThenBudgetUpserted()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        Budget budget;
        Category other;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.AttachRange(data.User, data.Category, data.Currency);
            other = new Category(data.User, "Other", Now);
            budget = new Budget(data.User, 100m, data.Currency, BudgetPeriodType.Monthly,
                new DateOnly(2026, 9, 1), [data.Category], false, Now);
            seed.AddRange(other, budget);
            await seed.SaveChangesAsync();
        }

        await using (var context = journal.CreateContext())
        {
            context.Set<Dictionary<string, object>>("BudgetCategory").Add(new Dictionary<string, object>
            {
                ["BudgetId"] = budget.Id,
                ["CategoryId"] = other.Id
            });
            await context.SaveChangesAsync();
        }

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal(("budgets", budget.PublicId, SyncChangeKind.Upsert, data.User.Id),
            (change.Resource, change.PublicId, change.Kind, change.UserId!.Value));
    }

    [FunctionalFact]
    public async Task GivenGoalAccountsChanged_WhenSaved_ThenGoalUpserted()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        Goal goal;
        FinancialAccount account;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.AttachRange(data.User, data.Currency);
            var first = data.Account(seed, "Checking");
            account = data.Account(seed, "Savings");
            goal = new Goal(data.User, "Trip", 1000m, data.Currency, Today.AddYears(1), [first], [], Now);
            seed.Goals.Add(goal);
            await seed.SaveChangesAsync();
        }

        await using (var context = journal.CreateContext())
        {
            context.Set<Dictionary<string, object>>("GoalAccount").Add(new Dictionary<string, object>
            {
                ["GoalId"] = goal.Id,
                ["AccountId"] = account.Id
            });
            await context.SaveChangesAsync();
        }

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal(("goals", goal.PublicId, SyncChangeKind.Upsert, data.User.Id),
            (change.Resource, change.PublicId, change.Kind, change.UserId!.Value));
    }

    [FunctionalFact]
    public async Task GivenInstallmentPlanRemovedWithChargesUnloaded_WhenSaved_ThenPlanAndEveryChargePurged()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        var card = await SeedCardAsync(journal, data);
        InstallmentPlan plan;
        List<Guid> charges = [];
        await using (var seed = journal.CreatePlainContext())
        {
            seed.AttachRange(data.User, data.Category, card);
            plan = new InstallmentPlan(card, 300m, 3, Today, Now);
            for (short number = 1; number <= 3; number++)
            {
                var charge = new FinancialTransaction(data.User, card, data.Category, TransactionDirection.Expense,
                    100m, Today.AddMonths(number - 1), Now);
                plan.AddInstallment(charge, number, Now);
                seed.FinancialTransactions.Add(charge);
                charges.Add(charge.PublicId);
            }

            seed.InstallmentPlans.Add(plan);
            await seed.SaveChangesAsync();
        }

        await using (var context = journal.CreateContext())
        {
            context.InstallmentPlans.Remove(await context.InstallmentPlans.SingleAsync(item => item.Id == plan.Id));
            await context.SaveChangesAsync();
        }

        var changes = await journal.ChangesAsync();
        Assert.All(changes, change => Assert.Equal((SyncChangeKind.Purge, data.User.Id), (change.Kind, change.UserId!.Value)));
        Assert.Equal(
            charges.Append(plan.PublicId).Order(),
            changes.Select(change => change.PublicId).Order());
        Assert.Equal(4, await journal.CounterAsync(data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenTransactionWithTransferRemoved_WhenSaved_ThenTransferPurged()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        Transfer transfer;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.AttachRange(data.User, data.Category);
            transfer = data.Transfer(seed, data.Account(seed, "From"), data.Account(seed, "To"), 20m);
            await seed.SaveChangesAsync();
        }

        await using (var context = journal.CreateContext())
        {
            context.FinancialTransactions.Remove(
                await context.FinancialTransactions.SingleAsync(item => item.Id == transfer.OutboundTransactionId));
            await context.SaveChangesAsync();
        }

        var changes = await journal.ChangesAsync();
        Assert.Contains(changes, change => change is { Resource: "transfers", Kind: SyncChangeKind.Purge } &&
            change.PublicId == transfer.PublicId);
        Assert.Contains(changes, change => change is { Resource: "transactions", Kind: SyncChangeKind.Purge });
    }

    [FunctionalFact]
    public async Task GivenSoftDelete_WhenSaved_ThenUpsertNotPurge()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        await using var context = journal.CreateContext();
        context.Attach(data.User);
        var account = data.Account(context, "Checking");
        await context.SaveChangesAsync();

        account.SoftDelete(Now.AddMinutes(1));
        await context.SaveChangesAsync();

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal((SyncChangeKind.Upsert, 2L), (change.Kind, change.Sequence));
    }

    [FunctionalFact]
    public async Task GivenProfileProvisioned_WhenSaved_ThenProfileUpsertUnderItsPublicId()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        UserProfile profile;

        await using (var context = journal.CreateContext())
        {
            context.Attach(data.Currency);
            profile = new UserProfile(Guid.NewGuid(), "New user", data.Currency, Now);
            context.UserProfiles.Add(profile);
            await context.SaveChangesAsync();
        }

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal(("profile", profile.PublicId, SyncChangeKind.Upsert, profile.Id, 1L),
            (change.Resource, change.PublicId, change.Kind, change.UserId!.Value, change.Sequence));
    }

    [FunctionalFact]
    public async Task GivenProfileRestoredWithAnotherName_WhenSaved_ThenProfileUpsertUnderItsPublicId()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);

        // As the archive restore sets it: through the entry, the profile having no setter.
        await using (var context = journal.CreateContext())
        {
            var profile = context.Entry(await context.UserProfiles.SingleAsync(item => item.Id == data.User.Id));
            profile.Property(nameof(UserProfile.DisplayName)).CurrentValue = "Restored name";
            await context.SaveChangesAsync();
        }

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal(("profile", data.User.PublicId, SyncChangeKind.Upsert, data.User.Id),
            (change.Resource, change.PublicId, change.Kind, change.UserId!.Value));
    }

    [FunctionalFact]
    public async Task GivenProfileEmailRecorded_WhenSaved_ThenNoProfileRow()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);

        await using (var context = journal.CreateContext())
        {
            var profile = await context.UserProfiles.SingleAsync(item => item.Id == data.User.Id);
            profile.RecordEmail("owner@example.com");
            await context.SaveChangesAsync();
        }

        Assert.Empty(await journal.ChangesAsync());
    }

    [FunctionalFact]
    public async Task GivenPublishedRate_WhenSaved_ThenRateRowWithoutOwnerOnTheRateCounter()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        Currency dollar;
        await using (var seed = journal.CreatePlainContext())
        {
            dollar = new Currency("USD", "US Dollar", 2);
            seed.Currencies.Add(dollar);
            await seed.SaveChangesAsync();
        }

        ExchangeRate rate;
        await using (var context = journal.CreateContext())
        {
            rate = new ExchangeRate(dollar.Id, data.Currency.Id, 5.1234m, Today, ExchangeRateSource.Published);
            context.ExchangeRates.Add(rate);
            await context.SaveChangesAsync();
        }

        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Null(change.UserId);
        Assert.Equal(("exchange-rates", SyncRateKey.ToPublicId(rate.Id), 1L, SyncChangeKind.Upsert),
            (change.Resource, change.PublicId, change.Sequence, change.Kind));
        Assert.Equal(1, await journal.CounterAsync(null));
    }

    [FunctionalFact]
    public async Task GivenRequestInScope_WhenRateSaved_ThenTheRequestRecordsNoRate()
    {
        // A rate is the instance's, on its own counter: its id and sequence are no record of the request's account.
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        Currency dollar;
        await using (var seed = journal.CreatePlainContext())
        {
            dollar = new Currency("USD", "US Dollar", 2);
            seed.Currencies.Add(dollar);
            await seed.SaveChangesAsync();
        }

        var request = new SyncRequest { AccountId = data.User.PublicId };
        journal.Requests.Request = request;
        await using (var context = journal.CreateContext())
        {
            context.ExchangeRates.Add(
                new ExchangeRate(dollar.Id, data.Currency.Id, 5.1234m, Today, ExchangeRateSource.Published));
            await context.SaveChangesAsync();
        }

        Assert.Single(await journal.ChangesAsync());
        Assert.Equal(0, request.ChangeCount);
        Assert.Null(request.Range);
    }

    [FunctionalFact]
    public async Task GivenTransactionWritingAnotherAccountFirst_WhenTheRequestsRecordIsStale_ThenMismatchThrown()
    {
        // The other account's rows are journaled first (lower user id): checking the expectation there finds nothing
        // and must not stand for the request's own account, whose record moved past the base.
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var first = await SeedAsync(journal);
        var second = await SeedOtherUserAsync(journal, first.Currency);
        FinancialAccount firsts;
        FinancialAccount seconds;
        await using (var context = journal.CreateContext())
        {
            context.AttachRange(first.User, second);
            firsts = first.Account(context, "First");
            seconds = new FinancialAccount(second, "Second", null, FinancialAccountType.Checking, first.Currency, 0m, Now);
            context.FinancialAccounts.Add(seconds);
            await context.SaveChangesAsync();
            seconds.UpdateDetails("Moved on", null, FinancialAccountType.Checking, Now);
            await context.SaveChangesAsync();
        }

        Assert.True(first.User.Id < second.Id);
        journal.Requests.Request = new SyncRequest
        {
            AccountId = second.PublicId,
            Expected = new SyncExpectation(seconds.PublicId, 1)
        };
        await using (var context = journal.CreateContext())
        {
            (await context.FinancialAccounts.SingleAsync(item => item.Id == firsts.Id))
                .UpdateDetails("First renamed", null, FinancialAccountType.Checking, Now);
            (await context.FinancialAccounts.SingleAsync(item => item.Id == seconds.Id))
                .UpdateDetails("Stale write", null, FinancialAccountType.Checking, Now);

            var refusal = await Assert.ThrowsAsync<SyncVersionMismatchException>(() => context.SaveChangesAsync());
            Assert.Equal(seconds.PublicId, refusal.PublicId);
        }

        await using var assertion = journal.CreatePlainContext();
        Assert.Equal("Moved on", (await assertion.FinancialAccounts.SingleAsync(item => item.Id == seconds.Id)).Name);
    }

    [FunctionalFact]
    public async Task GivenReplayId_WhenSaved_ThenRowCarriesIt()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        var replayId = Guid.NewGuid().ToString("D");
        var request = new SyncRequest { ReplayId = replayId };
        journal.Requests.Request = request;

        FinancialAccount account;
        await using (var context = journal.CreateContext())
        {
            context.Attach(data.User);
            account = data.Account(context, "Checking");
            await context.SaveChangesAsync();
        }

        Assert.Equal(replayId, Assert.Single(await journal.ChangesAsync()).ReplayId);
        Assert.Equal(1, request.Versions[account.PublicId]);
    }

    [FunctionalFact]
    public async Task GivenSaveFails_WhenSaved_ThenNoRowAndNoSequenceTaken()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);

        await using (var context = journal.CreateContext())
        {
            context.AttachRange(data.User, data.Currency);
            data.Account(context, "Checking");
            // Same external subject as the seeded owner: the unique index refuses the whole save.
            context.UserProfiles.Add(new UserProfile(
                Guid.Parse(data.User.ExternalSubject!), "Twin", data.Currency, Now));

            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Null(context.Database.CurrentTransaction);
        }

        Assert.Empty(await journal.ChangesAsync());
        Assert.Null(await journal.CounterAsync(data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenStoreTransactionWithTwoSaves_WhenCommitted_ThenBothJournaledAndRolledBackTogether()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        await using var context = journal.CreateContext();
        context.Attach(data.User);

        await using (var rolledBack = await context.Database.BeginTransactionAsync())
        {
            data.Account(context, "Discarded one");
            await context.SaveChangesAsync();
            data.Account(context, "Discarded two");
            await context.SaveChangesAsync();
            await rolledBack.RollbackAsync();
        }

        context.ChangeTracker.Clear();
        context.Attach(data.User);
        Assert.Empty(await journal.ChangesAsync());

        await using (var committed = await context.Database.BeginTransactionAsync())
        {
            data.Account(context, "Kept one");
            await context.SaveChangesAsync();
            data.Account(context, "Kept two");
            await context.SaveChangesAsync();
            await committed.CommitAsync();
        }

        Assert.Equal([1L, 2L], (await journal.ChangesAsync()).Select(change => change.Sequence));
        Assert.Equal(2, await journal.CounterAsync(data.User.Id));
    }

    [FunctionalFact]
    public async Task GivenTwoConcurrentChargesInOneCycle_WhenBothRecorded_ThenBothCommitWithConsecutiveSequences()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        var card = await SeedCardAsync(journal, data);

        async Task<TransactionRecordResult> ChargeAsync(decimal amount)
        {
            journal.Requests.Request = new SyncRequest { AccountId = data.User.PublicId };
            await using var context = journal.CreateContext();

            return await TransactionStore(context).RecordAsync(Charge(data, card, amount), CancellationToken.None);
        }

        var results = await Task.WhenAll(Task.Run(() => ChargeAsync(10m)), Task.Run(() => ChargeAsync(15m)));

        Assert.All(results, result => Assert.Equal(TransactionRecordOutcome.Succeeded, result.Outcome));
        var changes = await journal.ChangesAsync();
        Assert.Equal(2, changes.Count(change => change.Resource == "transactions"));
        Assert.Single(changes, change => change.Resource == "credit-card-statements");
        Assert.Equal(changes.Count, changes.Select(change => change.Sequence).Distinct().Count());
        Assert.Equal(changes.Max(change => change.Sequence), await journal.CounterAsync(data.User.Id));
        Assert.Equal(0, journal.Writer.LateLocks);
        await using var assertion = journal.CreatePlainContext();
        Assert.Equal(25m, (await assertion.CreditCardStatements.SingleAsync()).PurchaseTotal);
    }

    [FunctionalFact]
    public async Task GivenBaseBelowCurrent_WhenSaved_ThenMismatchThrownAndNothingCommits()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        FinancialAccount account;
        await using (var context = journal.CreateContext())
        {
            context.Attach(data.User);
            account = data.Account(context, "Checking");
            await context.SaveChangesAsync();
            account.UpdateDetails("Second", null, FinancialAccountType.Checking, Now);
            await context.SaveChangesAsync();
        }

        journal.Requests.Request = new SyncRequest { Expected = new SyncExpectation(account.PublicId, 1) };
        await using (var context = journal.CreateContext())
        {
            var stale = await context.FinancialAccounts.SingleAsync(item => item.Id == account.Id);
            stale.UpdateDetails("Stale write", null, FinancialAccountType.Checking, Now);

            var refusal = await Assert.ThrowsAsync<SyncVersionMismatchException>(() => context.SaveChangesAsync());
            Assert.Equal((account.PublicId, 2L), (refusal.PublicId, refusal.Current));
        }

        Assert.False(journal.Requests.Request.ExpectationVerified);
        Assert.Equal(2, Assert.Single(await journal.ChangesAsync()).Sequence);
        Assert.Equal(2, await journal.CounterAsync(data.User.Id));
        await using var assertion = journal.CreatePlainContext();
        Assert.Equal("Second", (await assertion.FinancialAccounts.SingleAsync()).Name);
    }

    [FunctionalTheory]
    [InlineData(1L)]
    [InlineData(5L)]
    public async Task GivenBaseAtOrAboveCurrent_WhenSaved_ThenSaved(long baseVersion)
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SeedAsync(journal);
        FinancialAccount account;
        await using (var context = journal.CreateContext())
        {
            context.Attach(data.User);
            account = data.Account(context, "Checking");
            await context.SaveChangesAsync();
        }

        var request = new SyncRequest { Expected = new SyncExpectation(account.PublicId, baseVersion) };
        journal.Requests.Request = request;
        await using (var context = journal.CreateContext())
        {
            var current = await context.FinancialAccounts.SingleAsync(item => item.Id == account.Id);
            current.UpdateDetails("Renamed", null, FinancialAccountType.Checking, Now);
            await context.SaveChangesAsync();
        }

        Assert.True(request.ExpectationVerified);
        Assert.Equal(2, Assert.Single(await journal.ChangesAsync()).Sequence);
    }

    [FunctionalFact]
    public async Task GivenSqliteContextWithWriter_WhenSyncOff_ThenSavesAsBefore()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var writer = new SyncJournalWriter(SyncOptions.Disabled, new StubSyncRequestAccessor(), TimeProvider.System);
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseProvider.Configure(builder, DatabaseProvider.SQLite, database.Path);

        await using (var context = new AppDbContext(
                         builder.Options, NullLoggerFactory.Instance, DatabaseDiagnosticsOptions.Disabled, writer))
        {
            var data = await StoreTestData.SeedAsync(context);
            data.Account(context, "Checking");
            await context.SaveChangesAsync();
        }

        await using var assertion = database.CreateContext();
        Assert.Equal(1, await assertion.FinancialAccounts.CountAsync());
        Assert.Empty(await assertion.SyncChanges.ToListAsync());
    }

    [UnitTheory]
    [InlineData(1L)]
    [InlineData(255L)]
    [InlineData(long.MaxValue)]
    public void GivenRateKey_WhenRoundTripped_ThenSameId(long rateId)
    {
        var publicId = SyncRateKey.ToPublicId(rateId);

        Assert.True(SyncRateKey.TryFromPublicId(publicId, out var read));
        Assert.Equal(rateId, read);
        Assert.StartsWith("00000000-0000-0000-", publicId.ToString("D"));
        Assert.False(SyncRateKey.TryFromPublicId(Guid.NewGuid(), out _));
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-0000000000ff"), SyncRateKey.ToPublicId(255));
    }

    internal static async Task<StoreTestData> SeedAsync(SyncJournalDatabase journal)
    {
        await using var context = journal.CreatePlainContext();

        return await StoreTestData.SeedAsync(context);
    }

    internal static async Task<CreditCard> SeedCardAsync(SyncJournalDatabase journal, StoreTestData data)
    {
        await using var context = journal.CreatePlainContext();
        context.AttachRange(data.User, data.Currency);
        var card = new CreditCard(data.User, "Card", "Issuer", data.Currency, 1000m, 20, 5, null, Now);
        context.CreditCards.Add(card);
        await context.SaveChangesAsync();

        return card;
    }

    internal static TransactionRecord Charge(StoreTestData data, CreditCard card, decimal amount) => new(
        data.User.PublicId, null, card.PublicId, data.Category.PublicId, TransactionDirection.Expense, amount, null,
        Today, null, null, [], Now);

    internal static EfTransactionStore TransactionStore(AppDbContext context) =>
        new(context, new EfAttachmentLifecycleStore(context, new RecordingAttachmentStore()));

    private static async Task<UserProfile> SeedOtherUserAsync(SyncJournalDatabase journal, Currency currency)
    {
        await using var context = journal.CreatePlainContext();
        context.Attach(currency);
        var user = new UserProfile(Guid.NewGuid(), "Other", currency, Now);
        context.UserProfiles.Add(user);
        await context.SaveChangesAsync();

        return user;
    }
}
