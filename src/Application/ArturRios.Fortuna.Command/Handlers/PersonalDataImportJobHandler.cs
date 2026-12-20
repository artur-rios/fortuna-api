using System.Data.Common;
using System.Text.Json;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Jobs;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Output;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Handlers;

/// <summary>
///     Runs an archive import (UC-92): claims it exclusively, checks the archive's attachments against the plan's
///     allowance (FR-BL-14), restores it all or nothing (<see cref="IPersonalDataArchiveRestorer" />), records the
///     outcome and deletes the uploaded archive. A run the process stopped is claimed again and starts over; a
///     serialization failure or deadlock is retried a bounded number of times. A store that cannot be reached or a
///     lost database connection leaves the import running and asks for the job to be retried
///     (<see cref="BackgroundJobRetryException" />): each retry is a claim, so <see cref="MaximumClaims" /> bounds them.
/// </summary>
public sealed class PersonalDataImportJobHandler(
    IDataImportStore imports,
    IPersonalDataArchiveRestorer restorer,
    IPersonalDataArchiveInspector inspector,
    IAttachmentStore storage,
    ISubscriptionStore subscriptions,
    BillingOptions billing,
    DataExportOptions options,
    TimeProvider timeProvider,
    ILogger<PersonalDataImportJobHandler> logger) : IBackgroundJobHandler
{
    /// <summary>How many times one run restores an import whose restore met a serialization failure or deadlock.</summary>
    public const int MaximumRestoreAttempts = 3;

    /// <summary>How many runs may claim an import before one the process keeps stopping is failed instead.</summary>
    public const int MaximumClaims = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // PostgreSQL's serialization failure and deadlock: the restore was abandoned and may run again.
    private static readonly HashSet<string> TransientStates = new(StringComparer.Ordinal) { "40001", "40P01" };

    public string JobType => PersonalDataImportJob.Type;

    public async Task<ProcessOutput> ExecuteAsync(string payload, CancellationToken cancellationToken)
    {
        if (!JobPayload.TryRead<PersonalDataImportJobPayload>(payload, out var job, JsonOptions))
        {
            return ProcessOutput.New.WithError(BackgroundJobMessages.PayloadInvalid);
        }

        DataImportClaim claim;
        try
        {
            claim = await imports.ClaimAsync(job.ImportId, timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (Exception exception) when (IsConnectionFailure(exception) && !cancellationToken.IsCancellationRequested)
        {
            throw Retry(job.ImportId, "claiming it lost the database connection", exception);
        }

        await using var held = claim;
        switch (claim.Outcome)
        {
            case DataImportClaimOutcome.NotFound:
                return ProcessOutput.New.WithError(ArchiveImportMessages.NotFound);
            case DataImportClaimOutcome.Busy:
                // Another run holds the import and records its outcome; this one must not touch it. The shared
                // background job ends failed, not done: if the holder dies before recording the outcome, start-up
                // reconciliation reopens it (IBackgroundJobReconciliation).
                logger.LogInformation("Archive import {ImportId} is being restored by another run", job.ImportId);

                return ProcessOutput.New.WithError(ArchiveImportMessages.ImportBusy);
            case DataImportClaimOutcome.Finished:
                // A run that finished may have stopped before it deleted the upload.
                if (claim.StorageKey is not null)
                {
                    await TryDeleteAsync(claim.StorageKey);
                }

                return ProcessOutput.New;
        }

        var work = claim.Work!;
        ImportOutcome outcome;
        try
        {
            outcome = work.Attempt > MaximumClaims
                ? await InterruptedAsync(work, cancellationToken)
                : await RunAsync(work, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown: the restore rolled back, the job is requeued and the import, still running, is claimed
            // again from its stored archive.
            throw;
        }
        catch (BackgroundJobRetryException)
        {
            // The import stays running with its stored archive; the next claim runs it again.
            throw;
        }
        catch (Exception exception) when (IsConnectionFailure(exception) && !cancellationToken.IsCancellationRequested)
        {
            throw Retry(work.ImportId, "the restore lost the database connection", exception);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Archive import {ImportId} failed", work.ImportId);
            await RecordAsync(work, ImportOutcome.Failed(ArchiveImportMessages.RestoreFailed));
            throw;
        }

        return await RecordAsync(work, outcome);
    }

    /// <summary>
    ///     An import claimed more often than <see cref="MaximumClaims" /> is not restored again, but the last run may
    ///     have committed before it stopped: its commit marker completes the import instead of failing it. Otherwise
    ///     the files its stopped runs stored, which no record names, are deleted before it fails.
    /// </summary>
    private async Task<ImportOutcome> InterruptedAsync(DataImportWorkItem work, CancellationToken cancellationToken)
    {
        if (await imports.IsRestoredAsync(work.ImportId, cancellationToken))
        {
            return ImportOutcome.Completed(null);
        }

        var prefix = ArchiveImportFiles.ImportPrefix(work.UserPublicId, work.ImportId);
        try
        {
            await storage.DeleteByPrefixAsync(prefix, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // Best effort: an erasure or the deletion of the account's data removes them later.
            logger.LogWarning(exception, "Could not delete the files under {Prefix} of an interrupted import", prefix);
        }

        return ImportOutcome.Failed(ArchiveImportMessages.ImportInterrupted);
    }

    private async Task<ImportOutcome> RunAsync(DataImportWorkItem work, CancellationToken cancellationToken)
    {
        var read = await storage.OpenReadAsync(work.StorageKey, cancellationToken);
        if (read.Status == AttachmentReadStatus.NotFound)
        {
            return ImportOutcome.Failed(ArchiveImportMessages.ArchiveMissing);
        }

        if (!read.IsFound)
        {
            throw Retry(work.ImportId, "its stored archive could not be read");
        }

        await using var archive = await SeekableAsync(read.Content, cancellationToken);
        if (await PassesQuotaAsync(work, archive, cancellationToken) is false)
        {
            return ImportOutcome.Failed(ArchiveImportMessages.AttachmentQuota);
        }

        for (var attempt = 1; ; attempt++)
        {
            archive.Position = 0;
            ArchiveRestoreResult result;
            try
            {
                result = await restorer.RestoreAsync(work.UserId, work.ImportId, archive, work.Mode, cancellationToken);
            }
            catch (Exception exception) when (IsTransient(exception) && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    exception,
                    "Restoring archive import {ImportId} met a concurrent change (attempt {Attempt} of {Maximum})",
                    work.ImportId,
                    attempt,
                    MaximumRestoreAttempts);
                if (attempt >= MaximumRestoreAttempts)
                {
                    return ImportOutcome.Failed(ArchiveImportMessages.RestoreConflicted);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), timeProvider, cancellationToken);
                continue;
            }

            if (result.Succeeded)
            {
                return ImportOutcome.Completed(result.Counts);
            }

            if (result.StorageFailed)
            {
                throw Retry(work.ImportId, $"the store refused a file ({result.Reason})");
            }

            // A run committed the restore and stopped before it recorded so: the import is done, its counts unknown.
            return result.Reason == ArchiveImportMessages.ImportAlreadyRestored
                ? ImportOutcome.Completed(null)
                : ImportOutcome.Failed(string.IsNullOrWhiteSpace(result.Reason)
                    ? ArchiveImportMessages.RestoreFailed
                    : result.Reason);
        }
    }

    /// <summary>
    ///     FR-BL-14, under the request's own rule (<see cref="ArchiveImportQuota" />): the archive's attachments, plus in
    ///     <c>empty</c> mode what the account stores, must fit the plan's allowance. The archive's records are read for
    ///     their sizes here, since the sizes its ZIP entries declare (checked at the request) may understate them; the
    ///     restore then checks each record against its file.
    /// </summary>
    private async Task<bool?> PassesQuotaAsync(
        DataImportWorkItem work,
        Stream archive,
        CancellationToken cancellationToken)
    {
        if (!billing.PaymentsEnabled || !work.Billed)
        {
            return null;
        }

        var allowance = ArchiveImportQuota.Allowance(
            billing,
            work.Billed,
            await subscriptions.FindByUserAsync(work.UserId, cancellationToken));
        if (allowance is null)
        {
            return null;
        }

        var recorded = await inspector.RecordedAttachmentBytesAsync(archive, cancellationToken);
        archive.Position = 0;
        if (recorded is null)
        {
            // An archive that cannot be read that far is refused by the restore, with its reason.
            return null;
        }

        var archived = Math.Max(recorded.Value, inspector.DeclaredAttachmentBytes(archive) ?? 0);
        var stored = work.Mode == ArchiveImportMode.Empty
            ? (await subscriptions.UsageAsync(work.UserId, cancellationToken)).AttachmentBytes
            : 0;

        return archived <= allowance.Value - stored;
    }

    private async Task<ProcessOutput> RecordAsync(DataImportWorkItem work, ImportOutcome outcome)
    {
        // The outcome is decided; host shutdown must not leave the import running.
        var now = timeProvider.GetUtcNow();
        var transition = outcome.Succeeded
            ? await imports.CompleteAsync(work.ImportId, outcome.Counts, now, options.Retention, CancellationToken.None)
            : await imports.FailAsync(work.ImportId, outcome.Reason!, now, options.Retention, CancellationToken.None);
        await TryDeleteAsync(work.StorageKey);

        if (transition != JobTransitionOutcome.Applied)
        {
            return ProcessOutput.New.WithError(transition == JobTransitionOutcome.NotFound
                ? ArchiveImportMessages.NotFound
                : ArchiveImportMessages.NoLongerRunning);
        }

        return outcome.Succeeded ? ProcessOutput.New : ProcessOutput.New.WithError(outcome.Reason!);
    }

    /// <summary>
    ///     The archive as a seekable stream: a ZIP is read from its end, and every restore attempt reads it again. A
    ///     stream that cannot seek (an object-store read) is copied to a temporary file once.
    /// </summary>
    private static async Task<Stream> SeekableAsync(Stream content, CancellationToken cancellationToken)
    {
        if (content.CanSeek)
        {
            return content;
        }

        await using (content)
        {
            var copy = new FileStream(
                Path.Combine(Path.GetTempPath(), $"fortuna-import-{Guid.NewGuid():N}.zip"),
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                81920,
                FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            try
            {
                await content.CopyToAsync(copy, cancellationToken);
            }
            catch
            {
                await copy.DisposeAsync();
                throw;
            }

            return copy;
        }
    }

    private static bool IsTransient(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: { } state } && TransientStates.Contains(state))
            {
                return true;
            }
        }

        return false;
    }

    // A lost connection (Npgsql marks it transient), not the serialization failure or deadlock the restore retries.
    private static bool IsConnectionFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { IsTransient: true } failure &&
                (failure.SqlState is null || !TransientStates.Contains(failure.SqlState)))
            {
                return true;
            }
        }

        return false;
    }

    private BackgroundJobRetryException Retry(Guid importId, string cause, Exception? exception = null)
    {
        logger.LogWarning(exception, "Archive import {ImportId} will be retried: {Cause}", importId, cause);

        return new BackgroundJobRetryException($"Archive import {importId} will be retried: {cause}.", exception);
    }

    private async Task TryDeleteAsync(string storageKey)
    {
        try
        {
            await storage.DeleteAsync(storageKey, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // Cleanup is best effort; the import's outcome is what gets reported.
            logger.LogWarning(exception, "Could not delete the uploaded archive {StorageKey}", storageKey);
        }
    }

    private sealed record ImportOutcome(bool Succeeded, IReadOnlyDictionary<string, int>? Counts, string? Reason)
    {
        public static ImportOutcome Completed(IReadOnlyDictionary<string, int>? counts) => new(true, counts, null);

        public static ImportOutcome Failed(string reason) => new(false, null, reason);
    }
}
