using System.Data;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Auditing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Data.Users;

/// <summary>Executes the irreversible, dependency-ordered user erasure boundary.</summary>
public sealed class EfUserErasureStore(
    AppDbContext context,
    IAttachmentLifecycleStore attachments,
    ILogger<EfUserErasureStore> logger) : IUserErasureStore
{
    public async Task<UserErasureResult?> EraseAsync(
        Guid userId,
        DateTimeOffset erasedAt,
        CancellationToken cancellationToken,
        bool queuePluggyDeletions = false)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var user = await context.UserProfiles.SingleOrDefaultAsync(
            item => item.PublicId == userId,
            cancellationToken);
        if (user is null)
        {
            return null;
        }

        var auditSubject = await context.AuditSubjects.SingleOrDefaultAsync(
            item => item.UserId == user.Id,
            cancellationToken);
        if (auditSubject is null)
        {
            auditSubject = new AuditSubject(user);
            context.AuditSubjects.Add(auditSubject);
            await context.SaveChangesAsync(cancellationToken);
        }
        var subjectReference = auditSubject.SubjectReference;

        var records = await UserRecordsDeletion.CollectAsync(context, user, cancellationToken);
        var (accountIds, cardIds, investmentIds, transactionIds) =
            (records.AccountIds, records.CardIds, records.InvestmentIds, records.TransactionIds);
        var importJobIds = records.ImportJobIds;
        var backgroundJobIds = records.BackgroundJobIds;
        var objectKeys = records.ObjectKeys;

        var movementIds = context.InvestmentMovements
            .Where(item => investmentIds.Contains(item.InvestmentId))
            .Select(item => item.Id);
        var importedRecordCount = await context.ImportedRecords.CountAsync(
            item => importJobIds.Contains(item.ImportJobId), cancellationToken);
        var connectionResourceCount = await context.ConnectionResources.CountAsync(
            item => item.Connection.UserId == user.Id, cancellationToken);
        var financialRecordCount = transactionIds.Length + accountIds.Length + cardIds.Length +
            investmentIds.Length +
            await context.Transfers.CountAsync(item =>
                transactionIds.Contains(item.OutboundTransactionId) ||
                (item.InboundTransactionId.HasValue && transactionIds.Contains(item.InboundTransactionId.Value)) ||
                (item.InboundInvestmentMovementId.HasValue && movementIds.Contains(item.InboundInvestmentMovementId.Value)),
                cancellationToken) +
            await context.CreditCardStatements.CountAsync(
                item => cardIds.Contains(item.CreditCardId), cancellationToken) +
            await context.InstallmentPlans.CountAsync(
                item => cardIds.Contains(item.CreditCardId), cancellationToken) +
            await context.InvestmentMovements.CountAsync(
                item => investmentIds.Contains(item.InvestmentId), cancellationToken) +
            await context.InvestmentValuations.CountAsync(
                item => investmentIds.Contains(item.InvestmentId), cancellationToken) +
            await context.Budgets.CountAsync(item => item.UserId == user.Id, cancellationToken) +
            await context.Goals.CountAsync(item => item.UserId == user.Id, cancellationToken) +
            await context.RecurringTransactions.CountAsync(
                item => item.UserId == user.Id, cancellationToken);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["attachments"] = records.AttachmentKeys.Length,
            ["exports"] = records.ExportCount,
            ["imports"] = importJobIds.Length + importedRecordCount + records.DataImportCount,
            ["jobs"] = backgroundJobIds.Length,
            ["credentials"] = await context.LocalAccounts.CountAsync(
                item => item.UserId == user.Id, cancellationToken),
            ["recoveryCodes"] = await context.RecoveryCodes.CountAsync(
                item => item.LocalAccount.UserId == user.Id, cancellationToken),
            ["connections"] = await context.Connections.CountAsync(
                item => item.UserId == user.Id, cancellationToken) + connectionResourceCount,
            ["processingConsents"] = await context.ProcessingConsents.CountAsync(
                item => item.UserId == user.Id, cancellationToken),
            ["financialRecords"] = financialRecordCount,
            ["classificationRecords"] =
                await context.Categories.CountAsync(item => item.UserId == user.Id, cancellationToken) +
                await context.Tags.CountAsync(item => item.UserId == user.Id, cancellationToken) +
                await context.Counterparties.CountAsync(item => item.UserId == user.Id, cancellationToken),
            ["profiles"] = 1
        };

        var liveConnections = await context.Connections
            .Where(item => item.UserId == user.Id && item.Status != ConnectionStatus.Revoked)
            .ToListAsync(cancellationToken);
        // FR-BL-20: the Pluggy items' deletions are queued with the erasure, so they commit or roll back with it
        // (the queue holds no reference to the user); the caller tries them once the erasure has committed.
        List<string> queuedItems = [];
        foreach (var connection in liveConnections)
        {
            connection.Revoke(erasedAt);
            if (queuePluggyDeletions && connection.DataSourceType == TransactionSourceType.Pluggy)
            {
                context.PluggyItemDeletions.Add(new PluggyItemDeletion(connection.ExternalReference, erasedAt));
                queuedItems.Add(connection.ExternalReference);
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        await UserRecordsDeletion.DeleteRecordsAsync(context, records, SyncJournalMode.Forget, cancellationToken);
        await DeleteAccountStateAsync(user.Id, cancellationToken);

        if (liveConnections.Count > 0)
        {
            context.AuditEntries.Add(new AuditEntry(
                subjectReference,
                "RevokeConnectionsForUserErasure",
                null,
                null,
                AuditOutcome.Succeeded,
                null,
                erasedAt));
        }

        context.AuditEntries.Add(new AuditEntry(
            subjectReference,
            "EraseUserCommand",
            null,
            null,
            AuditOutcome.Succeeded,
            null,
            erasedAt));
        await context.SaveChangesAsync(cancellationToken);

        // Bulk deletes deliberately bypass the change tracker; clear it before the two
        // identity roots so stale required navigations cannot trigger an implicit cascade.
        context.ChangeTracker.Clear();
        await context.AuditSubjects
            .Where(item => item.UserId == user.Id)
            .ExecuteDeleteAsync(cancellationToken);
        // Once more right before the profile: a save since the records' deletion may have journaled again.
        await SyncJournal.ForgetAccountAsync(context, user.Id, cancellationToken);
        await context.UserProfiles
            .Where(item => item.Id == user.Id)
            .ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // Stored objects are removed only once the erasure is committed, so a failed erasure
        // never leaves records pointing at deleted files. An object that cannot be deleted
        // now is reported for manual cleanup instead of undoing the committed erasure.
        var deletion = await attachments.DeleteObjectsAsync(objectKeys, CancellationToken.None);
        if (deletion.Orphaned.Count > 0)
        {
            logger.LogWarning(
                "User erasure {SubjectReference} left {Count} stored objects that could not be deleted",
                subjectReference,
                deletion.Orphaned.Count);
        }

        // Files an archive import stored before its process stopped are named by no record: they go by their prefix.
        if (!await attachments.DeleteObjectsUnderAsync(ArchiveImportFiles.UserPrefix(userId), CancellationToken.None))
        {
            logger.LogWarning(
                "User erasure {SubjectReference} could not delete the files its archive imports left",
                subjectReference);
        }

        return new UserErasureResult(
            subjectReference,
            counts,
            liveConnections.Count,
            deletion.Orphaned.Count == 0 ? null : deletion.Orphaned,
            queuedItems);
    }

    /// <summary>
    ///     What only an erasure removes, after the user's records (<see cref="UserRecordsDeletion" />): the billing
    ///     state and the sign-in credentials.
    /// </summary>
    private async Task DeleteAccountStateAsync(long userId, CancellationToken cancellationToken)
    {
        // Billing state is not the user's record: the subscription goes, the provider's events stay unlinked.
        await context.BillingEvents.Where(item => item.UserId == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UserId, (long?)null), cancellationToken);
        await context.Subscriptions.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.RecoveryCodes
            .Where(item => item.LocalAccount.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.LocalAccounts.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
    }
}
