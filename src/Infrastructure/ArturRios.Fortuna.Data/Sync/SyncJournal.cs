using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     The journal of what a bulk statement (<c>ExecuteUpdate</c>, <c>ExecuteDelete</c>) changed: those bypass the
///     change tracker, so the interceptor never sees them, and the store that runs one records its records here, in
///     the statement's own transaction. Each method refuses to run outside a transaction.
/// </summary>
public static class SyncJournal
{
    /// <summary>
    ///     Records an upsert of each of <paramref name="publicIds" /> (records of <paramref name="resource" />, owned
    ///     by <paramref name="userId" />). Nothing while sync is off.
    /// </summary>
    public static Task RecordUpsertsAsync(
        AppDbContext context,
        long userId,
        string resource,
        IReadOnlyCollection<Guid> publicIds,
        CancellationToken cancellationToken) =>
        RecordAsync(
            context,
            userId,
            publicIds.Select(id => new SyncJournalEntry(resource, id, SyncChangeKind.Upsert)).ToList(),
            cancellationToken);

    /// <summary>
    ///     Records a tombstone (a purge) of each record of <paramref name="publicIdsByResource" />, owned by
    ///     <paramref name="userId" />, journaled before or not. Nothing while sync is off.
    /// </summary>
    public static Task TombstoneAsync(
        AppDbContext context,
        long userId,
        IReadOnlyDictionary<string, IReadOnlyCollection<Guid>> publicIdsByResource,
        CancellationToken cancellationToken) =>
        RecordAsync(
            context,
            userId,
            publicIdsByResource
                .SelectMany(resource => resource.Value.Select(id =>
                    new SyncJournalEntry(resource.Key, id, SyncChangeKind.Purge)))
                .ToList(),
            cancellationToken);

    /// <summary>
    ///     Deletes everything sync holds of <paramref name="userId" />'s account: its journal rows, its counter, its
    ///     replay receipts and its superseded-id mappings. Whatever the setting: rows written while sync was on go with
    ///     an erasure made after it was turned off.
    /// </summary>
    public static async Task ForgetAccountAsync(AppDbContext context, long userId, CancellationToken cancellationToken)
    {
        RequireTransaction(context);
        await context.SyncChanges.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.ReplayReceipts.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.SyncSuperseded.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.SyncAccounts.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    ///     Deletes the replay receipts (whose response bodies hold personal data) and the superseded-id mappings of
    ///     <paramref name="userId" />'s account, keeping its journal rows (the tombstones) and its counter: the account
    ///     stays and its devices still learn of what was deleted.
    /// </summary>
    public static async Task ForgetReplaysAsync(AppDbContext context, long userId, CancellationToken cancellationToken)
    {
        RequireTransaction(context);
        await context.ReplayReceipts.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.SyncSuperseded.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
    }

    private static async Task RecordAsync(
        AppDbContext context,
        long userId,
        IReadOnlyCollection<SyncJournalEntry> entries,
        CancellationToken cancellationToken)
    {
        RequireTransaction(context);
        if (context.SyncJournal is { Enabled: true } writer)
        {
            await writer.RecordAsync(context, userId, entries, cancellationToken);
        }
    }

    private static void RequireTransaction(AppDbContext context)
    {
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "The sync journal is written in the transaction of the bulk statement it records.");
        }
    }
}
