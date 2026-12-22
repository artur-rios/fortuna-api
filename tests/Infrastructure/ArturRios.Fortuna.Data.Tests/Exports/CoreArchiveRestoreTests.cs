using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests.Exports;

/// <summary>
///     Restores the archive written by the native core (committed as core-v1.zip) into a fresh account on a
///     PostgreSQL database of its own and archives it again: the contract must hold in both directions.
/// </summary>
public sealed class CoreArchiveRestoreTests : IAsyncLifetime
{
    private readonly PostgresTestDatabase database = new();
    private readonly RecordingAttachmentStore objects = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync() => await database.DisposeAsync();

    [FunctionalFact]
    public async Task GivenCoreFixture_WhenRestored_ThenEveryRecordRestoredWithIdsTimestampsAndDeletion()
    {
        var fixture = await File.ReadAllBytesAsync(CoreFixturePath());
        Guid userPublicId;
        long userId;
        await using (var context = CreateContext())
        {
            var brl = new Currency("BRL", "Brazilian Real", 2);
            var usd = new Currency("USD", "US Dollar", 2);
            var user = new UserProfile(Guid.NewGuid(), "Restoring Owner", usd, ArchiveFixtureSeed.FixedNow);
            context.AddRange(brl, usd, user);
            await context.SaveChangesAsync();
            userPublicId = user.PublicId;
            userId = user.Id;
        }

        ArchiveRestoreResult result;
        await using (var context = CreateContext())
        {
            result = await new EfPersonalDataArchiveRestorer(
                    context,
                    objects,
                    TimeProvider.System,
                    NullLogger<EfPersonalDataArchiveRestorer>.Instance)
                .RestoreAsync(userId, Guid.NewGuid(), new MemoryStream(fixture), ArchiveImportMode.Empty,
                    CancellationToken.None);
        }

        Assert.True(result.Succeeded, result.Reason);
        await using var reading = CreateContext();
        var built = await new EfPersonalDataArchiveBuilder(reading, objects).BuildAsync(
            userPublicId,
            ArchiveFixtureSeed.FixedNow,
            ArchiveFixtureSeed.FixedNow.AddHours(24),
            CancellationToken.None);
        Assert.Equal(PersonalDataArchiveOutcome.Built, built.Outcome);
        var differences = ArchiveComparer.Compare(fixture, built.Archive!.Content);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    private static string CoreFixturePath() =>
        Path.Combine(Path.GetDirectoryName(ApiArchiveFixtureTests.FixturePath())!, "core-v1.zip");

    private AppDbContext CreateContext()
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseProvider.Configure(builder, DatabaseProvider.PostgreSql, database.GetConnectionString());

        return new AppDbContext(builder.Options, NullLoggerFactory.Instance, DatabaseDiagnosticsOptions.Disabled);
    }
}
