using System.Globalization;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Transactions;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Transactions;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests;

public sealed class RecurringTransactionStoreTests
{
    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenSqliteRules_WhenListedByAmount_ThenTheyAreOrderedByExactAmount(bool descending)
    {
        await WithDatabaseAsync(async context =>
        {
            var data = await StoreTestData.SeedAsync(context);
            var account = data.Account(context, "Checking");
            foreach (var amount in new[] { 100.5m, 9.99m, 100.49m, 20m })
            {
                context.RecurringTransactions.Add(Rule(data, account, amount));
            }

            await context.SaveChangesAsync();

            var page = await Store(context).ListAsync(
                new RecurringTransactionListCriteria(
                    data.User.PublicId,
                    null,
                    false,
                    "Amount",
                    descending,
                    1,
                    3),
                CancellationToken.None);

            Assert.Equal(4, page.TotalItems);
            Assert.Equal(
                descending ? [100.5m, 100.49m, 20m] : [9.99m, 20m, 100.49m],
                page.Rules.Select(rule => rule.Amount));
        });
    }

    // SQLite stores decimals as invariant TEXT ("9.99"). Reading one back in a culture whose
    // group separator is '.' turns it into 999, so the order must not depend on the process culture.
    [FunctionalTheory]
    [InlineData("pt-BR", false)]
    [InlineData("pt-BR", true)]
    [InlineData("de-DE", false)]
    [InlineData("de-DE", true)]
    public async Task GivenCommaDecimalCulture_WhenSqliteRulesAreListedByAmount_ThenTheyAreOrderedByExactAmount(
        string culture,
        bool descending)
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            await WithDatabaseAsync(async context =>
            {
                var data = await StoreTestData.SeedAsync(context);
                var account = data.Account(context, "Checking");
                foreach (var amount in new[] { 100.5m, 9.99m, 100.49m, 20m, 1000m })
                {
                    context.RecurringTransactions.Add(Rule(data, account, amount));
                }

                await context.SaveChangesAsync();

                var page = await Store(context).ListAsync(
                    new RecurringTransactionListCriteria(
                        data.User.PublicId,
                        null,
                        false,
                        "Amount",
                        descending,
                        1,
                        5),
                    CancellationToken.None);

                Assert.Equal(
                    descending ? [1000m, 100.5m, 100.49m, 20m, 9.99m] : [9.99m, 20m, 100.49m, 100.5m, 1000m],
                    page.Rules.Select(rule => rule.Amount));
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [FunctionalFact]
    public async Task GivenRuleDeletedBeforeItsTurn_WhenMaterialized_ThenItIsSkippedWithoutFailingTheRun()
    {
        await WithDatabaseAsync(async context =>
        {
            var data = await StoreTestData.SeedAsync(context);
            var account = data.Account(context, "Checking");
            var rule = Rule(data, account, 10m);
            context.RecurringTransactions.Add(rule);
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            context.ChangeTracker.Tracked += new DeleteOnFirstRuleRead(context, rule.PublicId).OnTracked;

            var result = await Store(context).MaterializeAsync(
                new RecurringMaterializationRun(
                    data.User.PublicId,
                    StoreTestData.Today,
                    StoreTestData.Now),
                CancellationToken.None);

            var ruleResult = Assert.Single(result.Rules);
            Assert.Equal(RecurringMaterializationSkipReason.RuleDeleted, ruleResult.SkipReason);
            Assert.True(ruleResult.IsComplete);
            Assert.Empty(ruleResult.Occurrences);
        });
    }

    [FunctionalFact]
    public async Task GivenOccurrenceDeadlocksOnce_WhenMaterialized_ThenRetriedAndMaterialized()
    {
        await WithDatabaseAsync(async context =>
        {
            var data = await StoreTestData.SeedAsync(context);
            var account = data.Account(context, "Checking");
            context.RecurringTransactions.Add(Rule(data, account, 10m));
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            var deadlocks = 0;
            context.SavingChanges += (_, _) =>
            {
                if (deadlocks == 0 && context.ChangeTracker.Entries<FinancialTransaction>()
                        .Any(entry => entry.State == EntityState.Added))
                {
                    deadlocks++;

                    throw new DbUpdateException("deadlock", new DeadlockException());
                }
            };

            var result = await Store(context).MaterializeAsync(
                new RecurringMaterializationRun(data.User.PublicId, StoreTestData.Today, StoreTestData.Now),
                CancellationToken.None);

            Assert.Equal(1, deadlocks);
            var occurrence = Assert.Single(Assert.Single(result.Rules).Occurrences);
            Assert.Null(occurrence.Error);
            Assert.NotNull(occurrence.TransactionId);
            context.ChangeTracker.Clear();
            Assert.Equal(1, await context.FinancialTransactions.CountAsync());
        });
    }

    [FunctionalFact]
    public async Task GivenOccurrenceDeadlocksTwice_WhenMaterialized_ThenOccurrenceFailedAndRunContinues()
    {
        await WithDatabaseAsync(async context =>
        {
            var data = await StoreTestData.SeedAsync(context);
            var account = data.Account(context, "Checking");
            context.RecurringTransactions.Add(Rule(data, account, 10m));
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            var deadlocks = 0;
            context.SavingChanges += (_, _) =>
            {
                if (deadlocks < 2 && context.ChangeTracker.Entries<FinancialTransaction>()
                        .Any(entry => entry.State == EntityState.Added))
                {
                    deadlocks++;

                    throw new DbUpdateException("deadlock", new DeadlockException());
                }
            };

            var result = await Store(context).MaterializeAsync(
                new RecurringMaterializationRun(data.User.PublicId, StoreTestData.Today, StoreTestData.Now),
                CancellationToken.None);

            Assert.Equal(2, deadlocks);
            var occurrence = Assert.Single(Assert.Single(result.Rules).Occurrences);
            Assert.Equal(RecurringTransactionMessages.OccurrenceFailed, occurrence.Error);
        });
    }

    private static RecurringTransaction Rule(
        StoreTestData data,
        Domain.Accounts.FinancialAccount account,
        decimal amount) => new(
        data.User,
        account,
        null,
        data.Category,
        TransactionDirection.Expense,
        amount,
        RecurrenceFrequency.Monthly,
        StoreTestData.Today,
        null,
        StoreTestData.Now);

    private static EfRecurringTransactionStore Store(AppDbContext context) => new(
        context,
        TimeProvider.System,
        NullLogger<EfRecurringTransactionStore>.Instance);

    private static async Task WithDatabaseAsync(Func<AppDbContext, Task> test)
    {
        var path = SqliteTestDatabase.TemporaryPath("fortuna-recurring");
        try
        {
            await using var context = SqliteTestDatabase.CreateContext(path);
            await context.Database.MigrateAsync();
            await test(context);
        }
        finally
        {
            SqliteTestDatabase.Delete(path);
        }
    }

    // Soft-deletes the rule in the database as soon as the run first reads it, the way a user
    // deleting it while the materialization job runs would.
    private sealed class DeleteOnFirstRuleRead(AppDbContext context, Guid ruleId)
    {
        private bool deleted;

        public void OnTracked(
            object? sender,
            Microsoft.EntityFrameworkCore.ChangeTracking.EntityTrackedEventArgs args)
        {
            if (deleted || args.Entry.Entity is not RecurringTransaction rule || rule.PublicId != ruleId)
            {
                return;
            }

            deleted = true;
            var cascadeId = Guid.NewGuid().ToString().ToUpperInvariant();
            var publicId = ruleId.ToString().ToUpperInvariant();
            context.Database.ExecuteSql(
                $"UPDATE recurring_transaction SET is_deleted = 1, deletion_cascade_id = {cascadeId} WHERE public_id = {publicId}");
        }
    }

    private sealed class DeadlockException() : System.Data.Common.DbException("deadlock detected")
    {
        public override string SqlState => "40P01";
    }
}
