using System.Collections.Concurrent;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Transactions;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ArturRios.Fortuna.Data.Tests.Sync;

public sealed class SyncLockOrderTests
{
    private static readonly DateTimeOffset Now = StoreTestData.Now;

    [FunctionalFact]
    public async Task GivenJobScope_WhenStoreTransactionStarts_ThenCounterLockedBeforeAnyOtherStatement()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var card = await SyncJournalTests.SeedCardAsync(journal, data);
        var statements = new StatementLog();

        using (SyncAccountScope.Enter(data.User.Id))
        {
            await using var context = journal.CreateContext(statements);
            var result = await SyncJournalTests.TransactionStore(context)
                .RecordAsync(SyncJournalTests.Charge(data, card, 10m), CancellationToken.None);
            Assert.Equal(TransactionRecordOutcome.Succeeded, result.Outcome);
        }

        Assert.Contains("sync_account", statements.FirstAfterBegin());
        Assert.Contains("FOR UPDATE", statements.FirstAfterBegin());
        Assert.Equal(0, journal.Writer.LateLocks);
    }

    [FunctionalFact]
    public async Task GivenNoScope_WhenLoneSaveChanges_ThenCounterLockedBeforeTheWrite()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var statements = new StatementLog();

        await using (var context = journal.CreateContext(statements))
        {
            context.Attach(data.User);
            data.Account(context, "Checking");
            await context.SaveChangesAsync();
        }

        var all = statements.Commands;
        var locked = all.FindIndex(text => text.Contains("sync_account") && text.Contains("FOR UPDATE"));
        var written = all.FindIndex(text => text.Contains("INSERT INTO fortuna.financial_account"));
        Assert.InRange(locked, 0, written - 1);
        Assert.Equal(0, journal.Writer.LateLocks);
    }

    [FunctionalFact]
    public async Task GivenNoScope_WhenStoreTransactionWrites_ThenLockedLateAndCounted()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var card = await SyncJournalTests.SeedCardAsync(journal, data);

        await using (var context = journal.CreateContext())
        {
            var result = await SyncJournalTests.TransactionStore(context)
                .RecordAsync(SyncJournalTests.Charge(data, card, 10m), CancellationToken.None);
            Assert.Equal(TransactionRecordOutcome.Succeeded, result.Outcome);
        }

        Assert.Equal(1, journal.Writer.LateLocks);
        Assert.Contains(await journal.ChangesAsync(), change => change.Resource == "transactions");
    }

    [FunctionalFact]
    public async Task GivenJobAndRequestOnOneCycle_WhenRunTogether_ThenBothCommitWithoutDeadlock()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var card = await SyncJournalTests.SeedCardAsync(journal, data);

        async Task<TransactionRecordResult> AsJobAsync()
        {
            using var scope = SyncAccountScope.Enter(data.User.Id);
            await using var context = journal.CreateContext();

            return await SyncJournalTests.TransactionStore(context)
                .RecordAsync(SyncJournalTests.Charge(data, card, 10m), CancellationToken.None);
        }

        async Task<TransactionRecordResult> AsRequestAsync()
        {
            journal.Requests.Request = new SyncRequest { AccountId = data.User.PublicId };
            await using var context = journal.CreateContext();

            return await SyncJournalTests.TransactionStore(context)
                .RecordAsync(SyncJournalTests.Charge(data, card, 15m), CancellationToken.None);
        }

        for (var round = 0; round < 3; round++)
        {
            var results = await Task.WhenAll(Task.Run(AsJobAsync), Task.Run(AsRequestAsync));
            Assert.All(results, result => Assert.Equal(TransactionRecordOutcome.Succeeded, result.Outcome));
        }

        Assert.Equal(0, journal.Writer.LateLocks);
        Assert.Equal(6, (await journal.ChangesAsync()).Count(change => change.Resource == "transactions"));
    }

    [FunctionalFact]
    public async Task GivenDeadlockedWrite_WhenRetriedOnce_ThenCommittedOnceWithOneJournalRow()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        long first;
        long second;
        await using (var seed = journal.CreatePlainContext())
        {
            seed.Attach(data.User);
            var a = data.Account(seed, "First");
            var b = data.Account(seed, "Second");
            await seed.SaveChangesAsync();
            (first, second) = (a.Id, b.Id);
        }

        var otherHoldsFirst = new TaskCompletionSource();
        var loserHoldsSecond = new TaskCompletionSource();
        var attempts = new List<int>();

        // The other side: locks the first account, then (once the loser waits on it) the second.
        var other = Task.Run(async () =>
        {
            await using var connection = new NpgsqlConnection(journal.ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await ExecuteAsync(connection, "SET LOCAL deadlock_timeout = '30s'");
            await ExecuteAsync(connection, $"SELECT id FROM fortuna.financial_account WHERE id = {first} FOR UPDATE");
            otherHoldsFirst.SetResult();
            await loserHoldsSecond.Task;
            await Task.Delay(200);
            await ExecuteAsync(connection, $"SELECT id FROM fortuna.financial_account WHERE id = {second} FOR UPDATE");
            await transaction.CommitAsync();
        });

        // The loser: renames the second account (journaled), then wants the first; its shorter deadlock_timeout makes
        // it the one PostgreSQL aborts.
        await SyncDeadlock.RetryOnceAsync(async attempt =>
        {
            attempts.Add(attempt);
            await using var context = journal.CreateContext();
            await using var transaction = await context.Database.BeginTransactionAsync();
            await context.Database.ExecuteSqlRawAsync("SET LOCAL deadlock_timeout = '1s'");
            if (attempt == 1)
            {
                await otherHoldsFirst.Task;
            }

            var account = await context.FinancialAccounts.SingleAsync(item => item.Id == second);
            account.UpdateDetails($"Renamed on attempt {attempt}", null, FinancialAccountType.Checking, Now);
            await context.SaveChangesAsync();
            if (attempt == 1)
            {
                loserHoldsSecond.SetResult();
            }

            await context.Database.ExecuteSqlAsync(
                $"SELECT id FROM fortuna.financial_account WHERE id = {first} FOR UPDATE");
            await transaction.CommitAsync();
        });
        await other;

        Assert.Equal([1, 2], attempts);
        var change = Assert.Single(await journal.ChangesAsync());
        Assert.Equal(1, change.Sequence);
        await using var assertion = journal.CreatePlainContext();
        Assert.Equal("Renamed on attempt 2",
            (await assertion.FinancialAccounts.SingleAsync(item => item.Id == second)).Name);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every statement Npgsql runs for one data source, and where each transaction began, in order.</summary>
    internal sealed class StatementLog : ILoggerFactory, ILoggerProvider
    {
        private const string Begin = "<begin>";
        private readonly ConcurrentQueue<string> entries = new();

        public List<string> Commands => entries.Where(entry => entry != Begin).ToList();

        public string FirstAfterBegin()
        {
            var all = entries.ToList();
            var begin = all.IndexOf(Begin);
            Assert.True(begin >= 0, "No transaction was started: " + string.Join(" | ", all));

            return all.Skip(begin + 1).First(entry => entry != Begin);
        }

        public ILogger CreateLogger(string categoryName) => new Recorder(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Recorder(StatementLog log, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                if (category.EndsWith("Transaction", StringComparison.Ordinal) &&
                    message.StartsWith("Start", StringComparison.Ordinal))
                {
                    log.entries.Enqueue(Begin);
                }
                else if (category.EndsWith("Command", StringComparison.Ordinal) &&
                         message.StartsWith("Executing", StringComparison.Ordinal) &&
                         !message.StartsWith("Executing internal", StringComparison.Ordinal))
                {
                    log.entries.Enqueue(message);
                }
            }
        }
    }
}
