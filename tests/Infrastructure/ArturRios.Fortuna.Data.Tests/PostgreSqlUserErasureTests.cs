using ArturRios.Fortuna.Data.Attachments;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Users;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests;

public sealed class PostgreSqlUserErasureTests : IAsyncLifetime
{
    private const string RecurringType = "recurring-transaction-materialization";

    private readonly PostgresTestDatabase database = new();

    public async ValueTask InitializeAsync()
    {
        await database.StartAsync();
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync() => await database.DisposeAsync();

    [FunctionalFact]
    public async Task GivenUserWithRecurringJob_WhenErasedOnPostgreSql_ThenErasedAndOtherUsersJobKept()
    {
        var now = DateTimeOffset.Parse("2026-09-09T20:00:00Z");
        Guid userId;
        Guid otherUserId;
        await using (var context = CreateContext())
        {
            var currency = new Currency("BRL", "Brazilian Real", 2);
            var user = new UserProfile(Guid.NewGuid(), "Erase Me", currency, now);
            var other = new UserProfile(Guid.NewGuid(), "Keep Me", currency, now);
            context.AddRange(currency, user, other, RecurringJob(user.PublicId, now), RecurringJob(other.PublicId, now));
            await context.SaveChangesAsync();
            userId = user.PublicId;
            otherUserId = other.PublicId;
        }

        UserErasureResult? result;
        await using (var context = CreateContext())
        {
            var objects = new NoObjectStore();
            var store = new EfUserErasureStore(
                context,
                new EfAttachmentLifecycleStore(context, objects),
                NullLogger<EfUserErasureStore>.Instance);

            result = await store.EraseAsync(userId, now.AddHours(2), CancellationToken.None);
        }

        Assert.NotNull(result);
        await using var assertion = CreateContext();
        Assert.False(await assertion.UserProfiles.AnyAsync(item => item.PublicId == userId));
        Assert.True(await assertion.UserProfiles.AnyAsync(item => item.PublicId == otherUserId));
        var remaining = await assertion.BackgroundJobs.SingleAsync();
        Assert.Contains(otherUserId.ToString("D"), remaining.Payload, StringComparison.Ordinal);
    }

    private static BackgroundJob RecurringJob(Guid userId, DateTimeOffset now) => BackgroundJob.Create(
        RecurringType,
        $"{{\"userId\":\"{userId:D}\",\"through\":\"2026-09-30\"}}",
        $"{RecurringType}:{userId:N}:20260930",
        userId.ToString("D"),
        now);

    private AppDbContext CreateContext()
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseProvider.Configure(builder, DatabaseProvider.PostgreSql, database.GetConnectionString());

        return new AppDbContext(
            builder.Options,
            NullLoggerFactory.Instance,
            DatabaseDiagnosticsOptions.Disabled);
    }

    private sealed class NoObjectStore : IAttachmentStore
    {
        public Task WriteAsync(string key, Stream content, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(AttachmentReadResult.NotFound);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
