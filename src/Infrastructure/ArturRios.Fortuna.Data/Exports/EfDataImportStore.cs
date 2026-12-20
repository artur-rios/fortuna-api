using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Jobs;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     The archive imports' job records (UC-92). A run claims its import exclusively: on PostgreSQL with a session
///     advisory lock held on a connection of its own for the whole restore, which the server releases the moment that
///     session ends, a crash included; on SQLite, which one process owns, with an in-process lock. Under the lock the
///     import moves to Running with a guarded update, committed at once, that counts the claim. The lock takes the
///     two-key form, the import's whole 64-bit key split in halves: PostgreSQL keeps that key space apart from the
///     single-key one the rest of Fortuna locks in, and archive imports are its only user.
/// </summary>
public sealed class EfDataImportStore(AppDbContext context)
    : IDataImportStore, IBackgroundJobReconciliation, IPeriodicJobReconciliation
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // SQLite has one process: imports claimed by a run of it.
    private static readonly ConcurrentDictionary<string, byte> LocalClaims = new(StringComparer.Ordinal);

    public async Task<DataImportOwner?> FindOwnerAsync(Guid userPublicId, CancellationToken cancellationToken)
    {
        var user = await context.UserProfiles.AsNoTracking()
            .Where(item => item.PublicId == userPublicId)
            .Select(item => new { item.Id, item.PublicId })
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return null;
        }

        var holdsRecords = await EfPersonalDataArchiveRestorer.HoldsRecordsAsync(context, user.Id, cancellationToken);

        return new DataImportOwner(user.Id, user.PublicId, holdsRecords);
    }

    public async Task<QueueDataImportResult> QueueAsync(
        QueueDataImportRequest request,
        CancellationToken cancellationToken)
    {
        var user = await context.UserProfiles.SingleAsync(item => item.Id == request.UserId, cancellationToken);
        var import = new DataImport(
            user,
            request.ImportId,
            request.Mode,
            request.StorageKey,
            request.Billed,
            request.RequestedAt);
        var backgroundJob = BackgroundJob.Create(
            PersonalDataImportJob.Type,
            JsonSerializer.Serialize(new PersonalDataImportJobPayload(import.PublicId), JsonOptions),
            $"{PersonalDataImportJob.Type}:{import.PublicId:N}",
            request.CorrelationId,
            request.RequestedAt);
        import.AttachBackgroundJob(backgroundJob);
        context.AddRange(backgroundJob, import);
        await context.SaveChangesAsync(cancellationToken);

        return new QueueDataImportResult(import.PublicId, backgroundJob.Id);
    }

    public async Task<DataImportClaim> ClaimAsync(
        Guid importId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var found = await FindStateAsync(importId, cancellationToken);
        if (found is null)
        {
            return new DataImportClaim(DataImportClaimOutcome.NotFound);
        }

        if (IsFinished(found.Status))
        {
            return new DataImportClaim(DataImportClaimOutcome.Finished, storageKey: found.StorageKey);
        }

        var hold = await TryHoldAsync(found.Id, importId, cancellationToken);
        if (hold is null)
        {
            return new DataImportClaim(DataImportClaimOutcome.Busy);
        }

        try
        {
            // Committed at once, guarded on the state read under the lock: a run that held the lock before this one
            // may have finished the import in between.
            var claimed = await context.DataImports
                .Where(item => item.PublicId == importId &&
                               (item.Status == DataImportStatus.Pending || item.Status == DataImportStatus.Running))
                .ExecuteUpdateAsync(
                    update => update
                        .SetProperty(item => item.Status, DataImportStatus.Running)
                        .SetProperty(item => item.Attempts, item => item.Attempts + 1)
                        .SetProperty(item => item.UpdatedAt, now),
                    cancellationToken);
            var current = await FindStateAsync(importId, cancellationToken);
            if (claimed != 1 || current is null)
            {
                await hold.DisposeAsync();

                return current is null
                    ? new DataImportClaim(DataImportClaimOutcome.NotFound)
                    : new DataImportClaim(DataImportClaimOutcome.Finished, storageKey: current.StorageKey);
            }

            var work = new DataImportWorkItem(
                importId,
                current.UserId,
                current.UserPublicId,
                current.Mode == DataImportMode.Replace ? ArchiveImportMode.Replace : ArchiveImportMode.Empty,
                current.StorageKey,
                current.Attempts,
                current.Billed);

            return new DataImportClaim(DataImportClaimOutcome.Claimed, work, hold: hold);
        }
        catch
        {
            await hold.DisposeAsync();
            throw;
        }
    }

    public Task<bool> IsRestoredAsync(Guid importId, CancellationToken cancellationToken) =>
        context.AuditEntries.AnyAsync(
            item => item.Operation == EfPersonalDataArchiveRestorer.AuditOperation && item.EntityPublicId == importId,
            cancellationToken);

    /// <summary>
    ///     Start-up reconciliation: an import still pending or running whose background job has finished was left by a
    ///     run that found it held by another, whose holder then stopped (or by a holder's requeue after another
    ///     instance had already started). Its job is reopened, to be queued with the recovered ones.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> ReconcileAsync(CancellationToken cancellationToken)
    {
        var jobs = await context.DataImports
            .Where(item => item.Status == DataImportStatus.Pending || item.Status == DataImportStatus.Running)
            .Select(item => item.BackgroundJob!)
            .Where(job => job.State == BackgroundJobState.Succeeded || job.State == BackgroundJobState.Failed)
            .ToListAsync(cancellationToken);
        foreach (var job in jobs)
        {
            job.Reopen();
        }

        await context.SaveChangesAsync(cancellationToken);

        return jobs.Select(job => job.Id).ToArray();
    }

    /// <summary>
    ///     The periodic sweep: an import still pending or running, unchanged since <paramref name="idleSince" />, whose
    ///     lock no run holds was left by a run whose connection or instance went away while this instance kept serving,
    ///     so no start-up recovery will queue it. Its background job is put back (reopened when it finished, requeued
    ///     when it was left running) and answered for the queue; the claim that runs it counts against MaximumClaims.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> ReconcileIdleAsync(
        DateTimeOffset idleSince,
        CancellationToken cancellationToken)
    {
        var open = await context.DataImports
            .Where(item => item.Status == DataImportStatus.Pending || item.Status == DataImportStatus.Running)
            .Select(item => new { item.Id, item.PublicId, item.UpdatedAt, item.BackgroundJob })
            .ToListAsync(cancellationToken);
        var queued = new List<Guid>();

        // The times are compared here, not in SQL: they are text on SQLite.
        foreach (var import in open.Where(item => item.UpdatedAt <= idleSince && item.BackgroundJob is not null))
        {
            var hold = await TryHoldAsync(import.Id, import.PublicId, cancellationToken);
            if (hold is null)
            {
                // A run holds it and records its outcome.
                continue;
            }

            await hold.DisposeAsync();
            var job = import.BackgroundJob!;
            switch (job.State)
            {
                case BackgroundJobState.Succeeded or BackgroundJobState.Failed:
                    job.Reopen();

                    break;
                case BackgroundJobState.Running:
                    job.Requeue();

                    break;
            }

            queued.Add(job.Id);
        }

        await context.SaveChangesAsync(cancellationToken);

        return queued;
    }

    public async Task<JobTransitionOutcome> CompleteAsync(
        Guid importId,
        IReadOnlyDictionary<string, int>? counts,
        DateTimeOffset completedAt,
        TimeSpan retention,
        CancellationToken cancellationToken)
    {
        var import = await context.DataImports.SingleOrDefaultAsync(
            item => item.PublicId == importId,
            cancellationToken);
        if (import is null)
        {
            return JobTransitionOutcome.NotFound;
        }

        if (import.Status != DataImportStatus.Running)
        {
            return JobTransitionOutcome.NotRunning;
        }

        import.Complete(
            counts is null ? null : JsonSerializer.Serialize(counts, JsonOptions),
            completedAt,
            retention);
        await context.SaveChangesAsync(cancellationToken);

        return JobTransitionOutcome.Applied;
    }

    public async Task<JobTransitionOutcome> FailAsync(
        Guid importId,
        string reason,
        DateTimeOffset failedAt,
        TimeSpan retention,
        CancellationToken cancellationToken)
    {
        var import = await context.DataImports.SingleOrDefaultAsync(
            item => item.PublicId == importId,
            cancellationToken);
        if (import is null)
        {
            return JobTransitionOutcome.NotFound;
        }

        if (IsFinished(import.Status))
        {
            return JobTransitionOutcome.NotRunning;
        }

        import.Fail(reason, failedAt, retention);
        await context.SaveChangesAsync(cancellationToken);

        return JobTransitionOutcome.Applied;
    }

    public async Task<DataImportSnapshot?> FindOwnedAsync(
        Guid userPublicId,
        Guid importId,
        CancellationToken cancellationToken)
    {
        var import = await context.DataImports
            .AsNoTracking()
            .Where(item => item.User.PublicId == userPublicId && item.PublicId == importId)
            .Select(item => new
            {
                item.PublicId,
                item.Mode,
                item.Status,
                item.CountsJson,
                item.Reason,
                item.CreatedAt,
                item.UpdatedAt,
                item.ExpiresAt
            })
            .SingleOrDefaultAsync(cancellationToken);

        return import is null
            ? null
            : new DataImportSnapshot(
                import.PublicId,
                import.Mode,
                import.Status,
                import.CountsJson is null
                    ? null
                    : JsonSerializer.Deserialize<Dictionary<string, int>>(import.CountsJson, JsonOptions),
                import.Reason,
                import.CreatedAt,
                import.UpdatedAt,
                import.ExpiresAt);
    }

    private static bool IsFinished(DataImportStatus status) =>
        status is DataImportStatus.Completed or DataImportStatus.Failed;

    private Task<ImportState?> FindStateAsync(Guid importId, CancellationToken cancellationToken) =>
        context.DataImports
            .AsNoTracking()
            .Where(item => item.PublicId == importId)
            .Select(item => new ImportState(
                item.Id,
                item.UserId,
                item.User.PublicId,
                item.Mode,
                item.Status,
                item.StorageKey,
                item.Attempts,
                item.Billed))
            .SingleOrDefaultAsync(cancellationToken);

    private async Task<IAsyncDisposable?> TryHoldAsync(long key, Guid importId, CancellationToken cancellationToken)
    {
        if (context.Database.IsNpgsql())
        {
            return await AdvisoryHold.TryAcquireAsync(
                (NpgsqlConnection)context.Database.GetDbConnection(),
                (int)(key >> 32),
                unchecked((int)key),
                cancellationToken);
        }

        if (!context.Database.IsSqlite())
        {
            throw new NotSupportedException(
                $"Database provider '{context.Database.ProviderName}' does not support Fortuna's locking strategy.");
        }

        var claimKey = $"{context.Database.GetConnectionString()}|{importId:N}";

        return LocalClaims.TryAdd(claimKey, 0) ? new LocalHold(claimKey) : null;
    }

    private sealed record ImportState(
        long Id,
        long UserId,
        Guid UserPublicId,
        DataImportMode Mode,
        DataImportStatus Status,
        string StorageKey,
        int Attempts,
        bool Billed);

    private sealed class LocalHold(string key) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            LocalClaims.TryRemove(key, out _);

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    ///     A session advisory lock on a connection of its own, unpooled so that closing it ends the session: the lock
    ///     outlives every transaction of the restore and is released when the run ends, or by the server when the
    ///     process dies and its session with it.
    /// </summary>
    private sealed class AdvisoryHold(NpgsqlConnection connection) : IAsyncDisposable
    {
        public static async Task<AdvisoryHold?> TryAcquireAsync(
            NpgsqlConnection template,
            int high,
            int low,
            CancellationToken cancellationToken)
        {
            var settings = new NpgsqlConnectionStringBuilder(template.ConnectionString) { Pooling = false };
            var connection = template.CloneWith(settings.ConnectionString);
            try
            {
                await connection.OpenAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_try_advisory_lock(@high, @low)";
                command.Parameters.AddWithValue("high", high);
                command.Parameters.AddWithValue("low", low);
                if (await command.ExecuteScalarAsync(cancellationToken) is true)
                {
                    return new AdvisoryHold(connection);
                }
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }

            await connection.DisposeAsync();

            return null;
        }

        public async ValueTask DisposeAsync()
        {
            // Closing the unpooled connection ends the session, which releases its advisory locks.
            if (connection.State == ConnectionState.Open)
            {
                await connection.CloseAsync();
            }

            await connection.DisposeAsync();
        }
    }
}
