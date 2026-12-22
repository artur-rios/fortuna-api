using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     A write request names its account before its handler runs, so every transaction it opens takes the account's
///     counter lock first (the lock order), the bulk statements' included: none locks late.
/// </summary>
[Collection("Billing")]
public sealed class SyncRequestLockOrderTests : IAsyncLifetime
{
    // SyncJournalWriter's read of the request account's user id.
    private const string AccountLookup = "SELECT id FROM fortuna.\"user\" WHERE public_id = ";

    private readonly FreshDatabase database = new();
    private readonly TransactionLog statements = new();
    private readonly WarningLog warnings = new();
    private NpgsqlDataSource? source;

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        if (source is not null)
        {
            await source.DisposeAsync();
        }

        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenCategoryReassigned_WhenSent_ThenItsTransactionLocksTheCounterFirst()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory);
        var accountId = await CreateAsync(client, "/api/accounts", Account());
        var sourceId = await CreateAsync(client, "/api/categories", new { Name = "Source" });
        var targetId = await CreateAsync(client, "/api/categories", new { Name = "Target" });
        await CreateAsync(client, "/api/transactions", Expense(accountId, sourceId, null));

        using var response = await client.PostAsJsonAsync(
            $"/api/categories/{sourceId}/reassign", new { TargetCategoryId = targetId });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        AssertLockedFirst(statements.Containing("UPDATE fortuna.financial_transaction"));
        AssertNoLateLock(factory);
    }

    [FunctionalFact]
    public async Task GivenCounterpartiesMerged_WhenSent_ThenItsTransactionLocksTheCounterFirst()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory);
        var accountId = await CreateAsync(client, "/api/accounts", Account());
        var categoryId = await CreateAsync(client, "/api/categories", new { Name = "Shopping" });
        var sourceId = await CreateAsync(client, "/api/counterparties", new { Name = "Old Merchant" });
        var targetId = await CreateAsync(client, "/api/counterparties", new { Name = "New Merchant" });
        await CreateAsync(client, "/api/transactions", Expense(accountId, categoryId, "Old Merchant"));

        using var response = await client.PostAsJsonAsync(
            $"/api/counterparties/{sourceId}/merge", new { TargetId = targetId });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        AssertLockedFirst(statements.Containing("UPDATE fortuna.financial_transaction"));
        AssertNoLateLock(factory);
    }

    [FunctionalFact]
    public async Task GivenAccountErased_WhenSent_ThenItsTransactionLocksTheCounterFirst()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory);
        await CreateAsync(client, "/api/accounts", Account());

        using var response = await client.PostAsJsonAsync("/api/me/erasure", new { Confirmation = "ERASE" });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        AssertLockedFirst(statements.Containing("DELETE FROM fortuna.\"user\""));
        AssertNoLateLock(factory);
    }

    [FunctionalFact]
    public async Task GivenCardCharge_WhenSent_ThenLockedFirstAndNoLateLockWarning()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory);
        var cardId = await CreateAsync(client, "/api/credit-cards", new
        {
            Name = "Card",
            Issuer = "Example Bank",
            CurrencyCode = "BRL",
            CreditLimit = 1000m,
            ClosingDay = 10,
            DueDay = 20,
            LastFourDigits = "1234"
        });
        var categoryId = await CreateAsync(client, "/api/categories", new { Name = "General" });

        await CreateAsync(client, "/api/transactions", new
        {
            CreditCardId = cardId,
            CategoryId = categoryId,
            Direction = TransactionDirection.Expense,
            Amount = 25m,
            OccurredOn = new DateOnly(2026, 9, 4)
        });

        AssertLockedFirst(statements.Containing("INSERT INTO fortuna.financial_transaction"));
        AssertNoLateLock(factory);
    }

    /// <summary>
    ///     The counter lock is the transaction's first statement, but for the read that turns the request's account
    ///     into its user id, which locks nothing.
    /// </summary>
    private void AssertLockedFirst(IReadOnlyList<string> transaction)
    {
        var locked = transaction.ToList().FindIndex(text => text.Contains("sync_account") && text.Contains("FOR UPDATE"));
        Assert.True(locked >= 0, "The counter was never locked: " + string.Join(" | ", transaction));
        Assert.All(transaction.Take(locked), text => Assert.Contains(AccountLookup, text, StringComparison.Ordinal));
    }

    private void AssertNoLateLock(WebApplicationFactory<Program> factory)
    {
        Assert.Equal(0, factory.Services.GetRequiredService<SyncJournalWriter>().LateLocks);
        Assert.Empty(warnings.Messages);
    }

    private WebApplicationFactory<Program> Start()
    {
        source = new NpgsqlDataSourceBuilder(database.GetConnectionString()).UseLoggerFactory(statements).Build();

        return SyncTestHost.Start(database, configure: services =>
        {
            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
            services.AddDbContext<AppDbContext>(options => options.UseNpgsql(source));
            services.RemoveAll<SyncJournalWriter>();
            services.AddSingleton(provider => new SyncJournalWriter(
                provider.GetRequiredService<SyncOptions>(),
                provider.GetRequiredService<ISyncRequestAccessor>(),
                provider.GetRequiredService<TimeProvider>(),
                warnings));
        });
    }

    private static async Task<HttpClient> SignedAsync(WebApplicationFactory<Program> factory)
    {
        var client = GateSupport.Signed(factory, Guid.NewGuid());
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();

        return client;
    }

    private static async Task<Guid> CreateAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        return root.GetProperty("data").GetProperty("id").GetGuid();
    }

    private static object Account() => new
    {
        Name = $"Account {Guid.NewGuid():N}",
        AccountType = FinancialAccountType.Checking,
        CurrencyCode = "BRL",
        OpeningBalance = 0m
    };

    private static object Expense(Guid accountId, Guid categoryId, string? counterparty) => new
    {
        OccurredOn = new DateOnly(2026, 9, 4),
        Amount = 10m,
        Direction = TransactionDirection.Expense,
        FinancialAccountId = accountId,
        CategoryId = categoryId,
        Counterparty = counterparty,
        Description = "Expense"
    };

    /// <summary>The statements Npgsql runs, grouped by transaction (per connection, from its start to its end).</summary>
    private sealed class TransactionLog : ILoggerFactory, ILoggerProvider
    {
        private readonly object gate = new();
        private readonly Dictionary<object, List<string>> open = [];
        private readonly List<List<string>> transactions = [];

        /// <summary>The one transaction that ran a statement containing <paramref name="text" />.</summary>
        public IReadOnlyList<string> Containing(string text)
        {
            lock (gate)
            {
                var found = transactions.Where(transaction => transaction.Any(statement =>
                    statement.Contains(text, StringComparison.Ordinal))).ToList();
                Assert.True(found.Count == 1,
                    $"{found.Count} transactions ran '{text}': " +
                    string.Join(" || ", transactions.Select(transaction => string.Join(" | ", transaction))));

                return found[0].ToList();
            }
        }

        public ILogger CreateLogger(string categoryName) => new Recorder(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private void Record(string category, string message, object? connector)
        {
            if (connector is null)
            {
                return;
            }

            lock (gate)
            {
                if (category.EndsWith("Transaction", StringComparison.Ordinal))
                {
                    if (message.StartsWith("Start", StringComparison.Ordinal))
                    {
                        var transaction = new List<string>();
                        open[connector] = transaction;
                        transactions.Add(transaction);
                    }
                    else if (message.StartsWith("Commit", StringComparison.Ordinal) ||
                             message.StartsWith("Roll", StringComparison.Ordinal))
                    {
                        open.Remove(connector);
                    }
                }
                else if (category.EndsWith("Command", StringComparison.Ordinal) &&
                         message.StartsWith("Executing", StringComparison.Ordinal) &&
                         !message.StartsWith("Executing internal", StringComparison.Ordinal) &&
                         open.TryGetValue(connector, out var current))
                {
                    current.Add(message);
                }
            }
        }

        private sealed class Recorder(TransactionLog log, string category) : ILogger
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
                var connector = (state as IEnumerable<KeyValuePair<string, object?>>)?
                    .FirstOrDefault(pair => pair.Key == "ConnectorId").Value;
                log.Record(category, formatter(state, exception), connector);
            }
        }
    }

    private sealed class WarningLog : ILogger<SyncJournalWriter>
    {
        private readonly List<string> messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (messages)
                {
                    return messages.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                lock (messages)
                {
                    messages.Add(formatter(state, exception));
                }
            }
        }
    }
}
