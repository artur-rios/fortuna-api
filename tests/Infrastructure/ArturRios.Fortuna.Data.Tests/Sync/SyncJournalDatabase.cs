using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ArturRios.Fortuna.Data.Tests.Sync;

/// <summary>
///     A PostgreSQL copy of the migrated template whose contexts write the sync journal through one
///     <see cref="SyncJournalWriter" /> over a <see cref="StubSyncRequestAccessor" />. Seed with
///     <see cref="CreatePlainContext" />: it journals nothing, so the counters start at zero.
/// </summary>
internal sealed class SyncJournalDatabase : IAsyncDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly List<NpgsqlDataSource> sources = [];

    private SyncJournalDatabase(bool enabled)
    {
        Options = enabled
            ? new SyncOptions(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays)
            : SyncOptions.Disabled;
        Writer = new SyncJournalWriter(Options, Requests, new FixedTime(StoreTestData.Now));
    }

    /// <summary>The settings the database's writer journals under.</summary>
    public SyncOptions Options { get; }

    public StubSyncRequestAccessor Requests { get; } = new();
    public SyncJournalWriter Writer { get; }

    public static async Task<SyncJournalDatabase> CreateAsync(bool enabled = true)
    {
        var journal = new SyncJournalDatabase(enabled);
        await journal.database.StartAsync();

        return journal;
    }

    /// <summary>A context that journals; with <paramref name="npgsqlLogs" />, every statement Npgsql runs is logged there.</summary>
    public AppDbContext CreateContext(ILoggerFactory? npgsqlLogs = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        if (npgsqlLogs is null)
        {
            DatabaseProvider.Configure(builder, DatabaseProvider.PostgreSql, database.GetConnectionString());
        }
        else
        {
            var source = new NpgsqlDataSourceBuilder(database.GetConnectionString())
                .UseLoggerFactory(npgsqlLogs)
                .Build();
            sources.Add(source);
            builder.UseNpgsql(source);
        }

        return new AppDbContext(builder.Options, NullLoggerFactory.Instance, DatabaseDiagnosticsOptions.Disabled, Writer);
    }

    /// <summary>A context that journals nothing; its statements pass through <paramref name="interceptors" />.</summary>
    public AppDbContext CreatePlainContext(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseProvider.Configure(builder, DatabaseProvider.PostgreSql, database.GetConnectionString());
        builder.AddInterceptors(interceptors);

        return new AppDbContext(builder.Options, NullLoggerFactory.Instance, DatabaseDiagnosticsOptions.Disabled);
    }

    public string ConnectionString => database.GetConnectionString();

    public async Task<IReadOnlyList<SyncChange>> ChangesAsync()
    {
        await using var context = CreatePlainContext();

        return await context.SyncChanges.AsNoTracking().OrderBy(item => item.Sequence).ToListAsync();
    }

    /// <summary>The account's last sequence; null when it has no counter row.</summary>
    public async Task<long?> CounterAsync(long? userId)
    {
        await using var context = CreatePlainContext();
        var counter = await context.SyncAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.UserId == userId);

        return counter?.LastSequence;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var source in sources)
        {
            await source.DisposeAsync();
        }

        await database.DisposeAsync();
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
