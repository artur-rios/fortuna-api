using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Tests.Billing;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Fortuna.Data.Tests.Sync;

public sealed class SyncPersistenceTests
{
    private static readonly DateTimeOffset Now = StoreTestData.Now;

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTwoRowsForOneRecord_WhenSaved_ThenUniqueViolation(bool exchangeRates)
    {
        await using var database = await BillingTestDatabase.CreateAsync(BillingTestDatabase.PostgreSql);
        var recordId = Guid.NewGuid();
        await using var context = database.CreateContext();
        long? userId = null;
        if (!exchangeRates)
        {
            userId = (await StoreTestData.SeedAsync(context)).User.Id;
        }

        context.SyncChanges.Add(new SyncChange(userId, "tags", recordId, 1, SyncChangeKind.Upsert, null, Now));
        await context.SaveChangesAsync();
        context.SyncChanges.Add(new SyncChange(userId, "tags", recordId, 2, SyncChangeKind.Purge, null, Now));

        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("ux_sync_change_record", failure.InnerException?.Message ?? failure.Message);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenMigratedDatabase_WhenRead_ThenExactlyOneRateCounter(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        await using var context = database.CreateContext();

        var counters = await context.SyncAccounts.ToListAsync();

        var counter = Assert.Single(counters);
        Assert.Null(counter.UserId);
        Assert.Equal(0, counter.LastSequence);
        Assert.Equal(0, counter.RemovedThrough);
    }

    [FunctionalFact]
    public async Task GivenTheRateCounter_WhenASecondCounterWithoutAUserIsInserted_ThenUniqueViolation()
    {
        // The exchange rates have one counter: the unique index treats NULL user ids as equal (NULLS NOT DISTINCT).
        await using var database = await BillingTestDatabase.CreateAsync(BillingTestDatabase.PostgreSql);
        await using var context = database.CreateContext();

        var failure = await Assert.ThrowsAsync<PostgresException>(() => context.Database.ExecuteSqlRawAsync(
            "INSERT INTO fortuna.sync_account (user_id, last_sequence, removed_through) VALUES (NULL, 0, 0)"));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
        Assert.Equal("ix_sync_account_user_id", failure.ConstraintName);
        Assert.Single(await context.SyncAccounts.ToListAsync());
    }

    [FunctionalFact]
    public async Task GivenReceiptAndSupersededRows_WhenSavedOnSqlite_ThenTheyRoundTrip()
    {
        await using var database = await BillingTestDatabase.CreateAsync(BillingTestDatabase.Sqlite);
        long userId;
        var deviceId = Guid.NewGuid();
        var serverId = Guid.NewGuid();
        await using (var context = database.CreateContext())
        {
            userId = (await StoreTestData.SeedAsync(context)).User.Id;
            var receipt = new ReplayReceipt(userId, Guid.NewGuid().ToString("D"), Now);
            context.AddRange(receipt, new SyncSuperseded(userId, receipt.ReplayId, deviceId, serverId, Now));
            // Completed as the receipt store's upsert writes it: the entity has no way to complete itself.
            var completed = context.Entry(receipt);
            completed.Property(item => item.Status).CurrentValue = 201;
            completed.Property(item => item.HeadersJson).CurrentValue = "{\"a\":1}";
            completed.Property(item => item.Body).CurrentValue = [1, 2, 3];
            completed.Property(item => item.CompletedAt).CurrentValue = Now.AddSeconds(1);
            await context.SaveChangesAsync();
        }

        await using var assertion = database.CreateContext();
        var read = await assertion.ReplayReceipts.SingleAsync();
        var superseded = await assertion.SyncSuperseded.SingleAsync();

        Assert.Equal(201, read.Status);
        Assert.Equal("{\"a\":1}", read.HeadersJson);
        Assert.Equal(new byte[] { 1, 2, 3 }, read.Body);
        Assert.Equal(Now.AddSeconds(1), read.CompletedAt);
        Assert.Equal(deviceId, superseded.DeviceId);
        Assert.Equal(serverId, superseded.ServerId);
    }
}
