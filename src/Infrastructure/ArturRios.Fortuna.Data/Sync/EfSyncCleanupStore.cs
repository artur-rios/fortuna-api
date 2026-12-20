using System.Data;
using System.Data.Common;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     The daily clean-up's SQL (PostgreSQL only: it runs with sync on). An account's tombstones go in one transaction
///     whose first statement is the account's counter lock (<see cref="SyncJournalWriter.LockAccountAsync(DbContext, DbTransaction, long?, CancellationToken)" />),
///     and that raises <c>removed_through</c> before it commits, so the feed reader's snapshot sees both changes or
///     neither.
/// </summary>
public sealed class EfSyncCleanupStore(
    AppDbContext context,
    SyncJournalWriter journal,
    ILogger<EfSyncCleanupStore> logger) : ISyncCleanupStore
{
    private const short Purge = (short)Domain.Sync.SyncChangeKind.Purge;

    private static readonly string Changes = $"{AppDbContext.Schema}.sync_change";
    private static readonly string Accounts = $"{AppDbContext.Schema}.sync_account";
    private static readonly string Receipts = $"{AppDbContext.Schema}.replay_receipt";
    private static readonly string Mappings = $"{AppDbContext.Schema}.sync_superseded";

    public async Task<int> RemoveTombstonesAsync(DateTimeOffset changedBefore, CancellationToken cancellationToken)
    {
        var total = 0;
        foreach (var userId in await AccountsWithTombstonesAsync(changedBefore, cancellationToken))
        {
            try
            {
                total += await SyncDeadlock.RetryOnceAsync(
                    _ => RemoveAccountTombstonesAsync(userId, changedBefore, cancellationToken), logger);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // The type alone: a message may quote what the database was given. The next run tries again.
                logger.LogError(
                    "Removing an account's expired tombstones failed ({Failure}); the other accounts go on",
                    exception.GetType().Name);
            }
        }

        return total;
    }

    public async Task<int> RemoveReceiptsAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var removed = 0;
        foreach (var table in new[] { Receipts, Mappings })
        {
            removed += await ExecuteAsync(
                $"DELETE FROM {table} WHERE created_at < @before", createdBefore, transaction.GetDbTransaction(),
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return removed;
    }

    // The users with an expired tombstone; null is the exchange rates' journal.
    private async Task<List<long?>> AccountsWithTombstonesAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        var users = new List<long?>();
        await context.Database.OpenConnectionAsync(cancellationToken);
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT DISTINCT user_id FROM {Changes} WHERE kind = {Purge} AND changed_at < @before";
        Parameter(command, before);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetInt64(0));
        }

        return users;
    }

    private async Task<int> RemoveAccountTombstonesAsync(long? userId, DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var db = transaction.GetDbTransaction();

        // First statement: the counter lock. The helper locks nothing for a null user (the exchange rates have no
        // account), whose counter row is locked by the statement below instead.
        await journal.LockAccountAsync(context, db, userId, cancellationToken);
        var scope = userId is null ? "user_id IS NULL" : $"user_id = {userId}";
        if (userId is null)
        {
            await ExecuteAsync($"SELECT id FROM {Accounts} WHERE {scope} FOR UPDATE", null, db, cancellationToken);
        }

        long? newest;
        int removed;
        await using (var command = context.Database.GetDbConnection().CreateCommand())
        {
            command.Transaction = db;
            command.CommandText =
                $"WITH gone AS (DELETE FROM {Changes} WHERE {scope} AND kind = {Purge} AND changed_at < @before " +
                "RETURNING sequence) SELECT COUNT(*), MAX(sequence) FROM gone";
            Parameter(command, before);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            removed = (int)reader.GetInt64(0);
            newest = await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetInt64(1);
        }

        if (newest is { } sequence)
        {
            await ExecuteAsync(
                $"UPDATE {Accounts} SET removed_through = GREATEST(removed_through, {sequence}) WHERE {scope}",
                null, db, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return removed;
    }

    private async Task<int> ExecuteAsync(
        string sql,
        DateTimeOffset? before,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        if (before is { } value)
        {
            Parameter(command, value);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Parameter(DbCommand command, DateTimeOffset before)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = "before";
        parameter.Value = before;
        parameter.DbType = DbType.DateTimeOffset;
        command.Parameters.Add(parameter);
    }
}
