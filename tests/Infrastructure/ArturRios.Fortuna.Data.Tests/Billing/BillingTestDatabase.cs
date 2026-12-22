using ArturRios.Fortuna.Data.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests.Billing;

/// <summary>
///     A migrated database of either provider, so a billing test runs on SQLite (the desktop) and on PostgreSQL
///     (production) alike: their nullable time columns are stored differently (text on SQLite).
/// </summary>
internal sealed class BillingTestDatabase : IAsyncDisposable
{
    public const string Sqlite = "sqlite";
    public const string PostgreSql = "postgresql";

    private readonly SqliteTestDatabase? sqlite;
    private readonly PostgresTestDatabase? postgres;

    private BillingTestDatabase(SqliteTestDatabase? sqlite, PostgresTestDatabase? postgres)
    {
        this.sqlite = sqlite;
        this.postgres = postgres;
    }

    public static async Task<BillingTestDatabase> CreateAsync(string provider)
    {
        if (provider == Sqlite)
        {
            return new BillingTestDatabase(await SqliteTestDatabase.CreateAsync(), null);
        }

        var postgres = new PostgresTestDatabase();
        await postgres.StartAsync();

        return new BillingTestDatabase(null, postgres);
    }

    public AppDbContext CreateContext()
    {
        if (sqlite is not null)
        {
            return sqlite.CreateContext();
        }

        var builder = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseProvider.Configure(builder, DatabaseProvider.PostgreSql, postgres!.GetConnectionString());

        return new AppDbContext(builder.Options, NullLoggerFactory.Instance, DatabaseDiagnosticsOptions.Disabled);
    }

    public async ValueTask DisposeAsync()
    {
        if (sqlite is not null)
        {
            await sqlite.DisposeAsync();
        }

        if (postgres is not null)
        {
            await postgres.DisposeAsync();
        }
    }
}
