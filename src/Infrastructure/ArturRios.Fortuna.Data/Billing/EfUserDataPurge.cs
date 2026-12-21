using System.Data;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Data.Users;
using ArturRios.Fortuna.Domain.Auditing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Data.Billing;

/// <summary>
///     Deletes a user's server data through <see cref="UserRecordsDeletion" />, the order account erasure uses, keeping
///     the profile, its audit subject, its sign-in credentials, its subscription and its billing events (FR-BL-16).
/// </summary>
public sealed class EfUserDataPurge(
    AppDbContext context,
    IAttachmentLifecycleStore attachments,
    ILogger<EfUserDataPurge> logger) : IUserDataPurge
{
    public const string AuditOperation = "DeleteServerData";

    public async Task PurgeAsync(long userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await PurgeWhenAsync(userId, now, null, cancellationToken);

    public Task<bool> PurgeEndedAsync(long userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        PurgeWhenAsync(userId, now, async () =>
        {
            var subscription = await context.Subscriptions.SingleOrDefaultAsync(
                item => item.UserId == userId,
                cancellationToken);
            // The dates are compared here, not in SQL: nullable times are text on SQLite.
            if (subscription is not
                {
                    Source: not null, State: SubscriptionState.Ended, DataDeletedAt: null,
                    DataDeletesAt: { } deletesAt
                } || deletesAt > now)
            {
                return false;
            }

            // Saved first, so a concurrent change to the subscription (the user subscribing again) fails this
            // transaction on its concurrency token, or waits for it, rather than resuming over deleted data unseen.
            subscription.MarkDataDeleted(now);
            await context.SaveChangesAsync(cancellationToken);

            return true;
        }, cancellationToken);

    // The purge writes the account's records under its own scope (its counter is locked first) and runs once more
    // when a deadlock aborts it, from a clean change tracker.
    private async Task<bool> PurgeWhenAsync(
        long userId,
        DateTimeOffset now,
        Func<Task<bool>>? precondition,
        CancellationToken cancellationToken)
    {
        using var scope = SyncAccountScope.Enter(userId);

        return await SyncDeadlock.RetryOnceAsync(
            attempt =>
            {
                if (attempt > 1)
                {
                    context.ChangeTracker.Clear();
                }

                return PurgeOnceAsync(userId, now, precondition, cancellationToken);
            },
            logger);
    }

    private async Task<bool> PurgeOnceAsync(
        long userId,
        DateTimeOffset now,
        Func<Task<bool>>? precondition,
        CancellationToken cancellationToken)
    {
        string[] objectKeys;
        Guid subjectReference;
        Guid userPublicId;
        await using (var transaction = await context.Database.BeginTransactionAsync(
                         IsolationLevel.Serializable,
                         cancellationToken))
        {
            var user = await context.UserProfiles.SingleOrDefaultAsync(item => item.Id == userId, cancellationToken);
            if (user is null || (precondition is not null && !await precondition()))
            {
                return false;
            }

            var auditSubject = await context.AuditSubjects.SingleOrDefaultAsync(
                item => item.UserId == user.Id,
                cancellationToken);
            if (auditSubject is null)
            {
                auditSubject = new AuditSubject(user);
                context.AuditSubjects.Add(auditSubject);
            }

            subjectReference = auditSubject.SubjectReference;
            userPublicId = user.PublicId;

            // A connection still live (its removal at Pluggy failed to be queued) is queued now, before its row goes.
            await EfBillingConnectionStore.RevokeLiveConnectionsAsync(context, userId, now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);

            var records = await UserRecordsDeletion.CollectAsync(context, user, cancellationToken);
            // FR-SY-22: the account stays, so its local copies are told every record is gone.
            await UserRecordsDeletion.DeleteRecordsAsync(context, records, SyncJournalMode.Tombstones, cancellationToken);
            objectKeys = records.ObjectKeys;

            // The receipts' response bodies hold personal data, so they go with it; the tombstones stay.
            await SyncJournal.ForgetReplaysAsync(context, userId, cancellationToken);

            context.AuditEntries.Add(new AuditEntry(
                subjectReference,
                AuditOperation,
                null,
                null,
                AuditOutcome.Succeeded,
                null,
                now));
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        // Bulk deletes bypassed the change tracker: what it still holds of the deleted rows is stale.
        context.ChangeTracker.Clear();

        // Stored objects go only once the deletion is committed; one that cannot be deleted now is reported for
        // manual cleanup rather than undoing the deletion.
        var deletion = await attachments.DeleteObjectsAsync(objectKeys, CancellationToken.None);
        if (deletion.Orphaned.Count > 0)
        {
            logger.LogWarning(
                "Deleting the server data of {SubjectReference} left {Count} stored objects that could not be deleted",
                subjectReference,
                deletion.Orphaned.Count);
        }

        // Files an archive import stored before its process stopped are named by no record: they go by their prefix.
        if (!await attachments.DeleteObjectsUnderAsync(
                ArchiveImportFiles.UserPrefix(userPublicId),
                CancellationToken.None))
        {
            logger.LogWarning(
                "Deleting the server data of {SubjectReference} could not delete the files its archive imports left",
                subjectReference);
        }

        return true;
    }
}
