using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Tests.Sync;

/// <summary>
///     The superseded mappings of a write carrying a replay id are stored in that write's own transaction
///     (<c>sync_superseded</c>, contract §2): they commit with it, roll back with it, and are stored once. A request
///     that supersedes without writing anything (a resend whose records all exist) stores them in a transaction of
///     their own before it answers.
/// </summary>
public sealed class SyncSupersededStorageTests
{
    private const string Role = "counterparty:ACME";

    [FunctionalFact]
    public async Task GivenSupersededMapping_WhenSavedWithAReplayId_ThenStoredInTheSavesTransaction()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var (request, device, server) = Superseding(data.User.Id, Guid.NewGuid().ToString("D"));
        journal.Requests.Request = request;

        await using (var context = journal.CreateContext())
        {
            context.Attach(data.User);
            data.Account(context, "Checking");
            await context.SaveChangesAsync();
        }

        var stored = Assert.Single(await MappingsAsync(journal));
        Assert.Equal((data.User.Id, request.ReplayId, device, server),
            (stored.UserId, stored.ReplayId, stored.DeviceId, stored.ServerId));
        Assert.Equal([device], request.StoredSuperseded);
    }

    [FunctionalFact]
    public async Task GivenSupersededMapping_WhenStoreTransactionRollsBack_ThenNoMappingRow()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var (request, _, _) = Superseding(data.User.Id, Guid.NewGuid().ToString("D"));
        journal.Requests.Request = request;

        await using (var context = journal.CreateContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Attach(data.User);
            data.Account(context, "Checking");
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        Assert.Empty(await MappingsAsync(journal));
        Assert.Empty(request.StoredSuperseded);
    }

    [FunctionalFact]
    public async Task GivenAttemptRolledBack_WhenTheWorkRunsAgain_ThenTheRetryStoresTheMappingOnce()
    {
        // A deadlock retry (R19): the aborted attempt's row went with its transaction, so the retry stores it again.
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var (request, device, server) = Superseding(data.User.Id, Guid.NewGuid().ToString("D"));
        journal.Requests.Request = request;
        await using (var context = journal.CreateContext())
        {
            await using var aborted = await context.Database.BeginTransactionAsync();
            context.Attach(data.User);
            data.Account(context, "Aborted");
            await context.SaveChangesAsync();
            await aborted.RollbackAsync();
        }

        request.BeginAttempt();
        request.AssignedIds.Supersede(Role, server);
        await using (var context = journal.CreateContext())
        {
            await using var retried = await context.Database.BeginTransactionAsync();
            context.Attach(data.User);
            data.Account(context, "Retried");
            await context.SaveChangesAsync();
            await retried.CommitAsync();
        }

        var stored = Assert.Single(await MappingsAsync(journal));
        Assert.Equal((device, server), (stored.DeviceId, stored.ServerId));
        Assert.Equal([device], request.StoredSuperseded);
    }

    [FunctionalFact]
    public async Task GivenSameMappingTwice_WhenStored_ThenOneRow()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var replayId = Guid.NewGuid().ToString("D");
        var mapping = new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() };

        await using (var context = journal.CreateContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            await journal.Writer.RecordSupersededAsync(context, data.User.Id, replayId, mapping, CancellationToken.None);
            await journal.Writer.RecordSupersededAsync(context, data.User.Id, replayId, mapping, CancellationToken.None);
            await transaction.CommitAsync();
        }

        var stored = Assert.Single(await MappingsAsync(journal));
        Assert.Equal(mapping.Single(), new KeyValuePair<Guid, Guid>(stored.DeviceId, stored.ServerId));
    }

    [FunctionalFact]
    public async Task GivenMappingStored_WhenTheRequestSavesAgain_ThenNotStoredTwice()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var (request, _, _) = Superseding(data.User.Id, Guid.NewGuid().ToString("D"));
        journal.Requests.Request = request;

        await using (var context = journal.CreateContext())
        {
            context.Attach(data.User);
            data.Account(context, "First");
            await context.SaveChangesAsync();
            data.Account(context, "Second");
            await context.SaveChangesAsync();
        }

        Assert.Single(await MappingsAsync(journal));
    }

    [FunctionalFact]
    public async Task GivenNoReplayId_WhenSaved_ThenNothingStored()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var (request, _, _) = Superseding(data.User.Id, replayId: null);
        journal.Requests.Request = request;

        await using (var context = journal.CreateContext())
        {
            context.Attach(data.User);
            data.Account(context, "Checking");
            await context.SaveChangesAsync();
        }

        Assert.Empty(await MappingsAsync(journal));
        Assert.Empty(request.StoredSuperseded);
    }

    [FunctionalFact]
    public async Task GivenSupersedeWithoutAWrite_WhenTheUnstoredAreStored_ThenStoredInTheirOwnTransaction()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var (request, device, server) = Superseding(data.User.Id, Guid.NewGuid().ToString("D"));
        journal.Requests.Request = request;

        await using (var context = journal.CreateContext())
        {
            await journal.Writer.StoreUnstoredSupersededAsync(context, CancellationToken.None);
            Assert.Null(context.Database.CurrentTransaction);
        }

        var stored = Assert.Single(await MappingsAsync(journal));
        Assert.Equal((request.ReplayId, device, server), (stored.ReplayId, stored.DeviceId, stored.ServerId));
        Assert.Equal([device], request.StoredSuperseded);
    }

    [FunctionalFact]
    public async Task GivenMappingStoredByTheWrite_WhenTheUnstoredAreStored_ThenNothingMoreIsWritten()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var (request, _, _) = Superseding(data.User.Id, Guid.NewGuid().ToString("D"));
        journal.Requests.Request = request;
        await using var context = journal.CreateContext();
        context.Attach(data.User);
        data.Account(context, "Checking");
        await context.SaveChangesAsync();
        var changes = await ChangesAsync(journal);

        await journal.Writer.StoreUnstoredSupersededAsync(context, CancellationToken.None);

        Assert.Single(await MappingsAsync(journal));
        Assert.Equal(changes, await ChangesAsync(journal));
    }

    [FunctionalFact]
    public async Task GivenNoReplayId_WhenTheUnstoredAreStored_ThenNothingStored()
    {
        await using var journal = await SyncJournalDatabase.CreateAsync();
        var data = await SyncJournalTests.SeedAsync(journal);
        var (request, _, _) = Superseding(data.User.Id, replayId: null);
        journal.Requests.Request = request;

        await using (var context = journal.CreateContext())
        {
            await journal.Writer.StoreUnstoredSupersededAsync(context, CancellationToken.None);
        }

        Assert.Empty(await MappingsAsync(journal));
    }

    private static (SyncRequest Request, Guid Device, Guid Server) Superseding(long userId, string? replayId)
    {
        var device = Guid.NewGuid();
        var server = Guid.NewGuid();
        Assert.True(AssignedIds.TryParse($$"""{"{{Role}}":"{{device:D}}"}""", out var ids));
        ids.Supersede(Role, server);

        return (new SyncRequest { UserId = userId, ReplayId = replayId, AssignedIds = ids }, device, server);
    }

    private static async Task<int> ChangesAsync(SyncJournalDatabase journal)
    {
        await using var context = journal.CreatePlainContext();

        return await context.SyncChanges.CountAsync();
    }

    private static async Task<IReadOnlyList<SyncSuperseded>> MappingsAsync(SyncJournalDatabase journal)
    {
        await using var context = journal.CreatePlainContext();

        return await context.SyncSuperseded.AsNoTracking().ToListAsync();
    }
}
