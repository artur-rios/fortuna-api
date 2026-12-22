using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace ArturRios.Fortuna.Data.Users;

/// <summary>
///     The keys of every record a user owns, read before they are deleted. <see cref="SyncedPublicIds" /> holds the
///     public id of every synced record among them (the profile aside) by resource, read only while sync is on.
/// </summary>
internal sealed record UserOwnedRecords(
    long UserId,
    long[] AccountIds,
    long[] CardIds,
    long[] InvestmentIds,
    long[] TransactionIds,
    long[] ImportJobIds,
    Guid[] BackgroundJobIds,
    string[] AttachmentKeys,
    int ExportCount,
    int DataImportCount,
    bool KeepImports,
    string[] ObjectKeys,
    IReadOnlyDictionary<string, IReadOnlyCollection<Guid>> SyncedPublicIds);

/// <summary>What the deletion of a user's records leaves in the sync journal.</summary>
internal enum SyncJournalMode
{
    /// <summary>A tombstone of every deleted record: the account stays and its local copies remove them.</summary>
    Tombstones,

    /// <summary>Nothing: the account is being erased, and its journal, counter and receipts go with it.</summary>
    Forget
}

/// <summary>
///     The dependency-ordered deletion of every record a user owns, shared by account erasure
///     (<see cref="EfUserErasureStore" />), the deletion of an ended subscription's data (<c>EfUserDataPurge</c>) and
///     a <c>replace</c>-mode archive import. It leaves the profile, its audit subject, its sign-in credentials and its
///     billing state, which each caller keeps or removes itself. Bulk deletes bypass the change tracker, so the
///     deletion journals them itself (<see cref="SyncJournalMode" />), and stored objects are the caller's to delete
///     once its transaction commits.
/// </summary>
internal static class UserRecordsDeletion
{
    /// <summary>
    ///     Reads the keys of what the user owns. With <paramref name="keepImports" /> (a replace-mode archive import)
    ///     the user's archive imports stay, with their background jobs and uploaded archives: they are job state, not
    ///     records, and one of them is running the deletion. Erasure and the purge keep none.
    /// </summary>
    public static async Task<UserOwnedRecords> CollectAsync(
        AppDbContext context,
        UserProfile user,
        CancellationToken cancellationToken,
        bool keepImports = false)
    {
        var accountIds = await context.FinancialAccounts
            .Where(item => item.UserId == user.Id)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        var cardIds = await context.CreditCards
            .Where(item => item.UserId == user.Id)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        var investmentIds = await context.Investments
            .Where(item => item.UserId == user.Id)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        var transactionIds = await context.FinancialTransactions
            .Where(item => item.UserId == user.Id)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        var importJobs = await context.ImportJobs
            .Where(item => item.UserId == user.Id)
            .Select(item => new { item.Id, item.PublicId })
            .ToArrayAsync(cancellationToken);
        var exports = await context.DataExports
            .Where(item => item.UserId == user.Id)
            .Select(item => new { item.BackgroundJobId, item.StorageKey })
            .ToArrayAsync(cancellationToken);
        var dataImports = keepImports
            ? []
            : await context.DataImports.Where(item => item.UserId == user.Id)
                .Select(item => new { item.BackgroundJobId, item.StorageKey })
                .ToArrayAsync(cancellationToken);
        var importJobIds = importJobs.Select(item => item.Id).ToArray();
        var importJobPublicIds = importJobs.Select(item => item.PublicId).ToArray();
        var exportJobIds = exports.Select(item => item.BackgroundJobId)
            .Concat(dataImports.Select(item => item.BackgroundJobId))
            .OfType<Guid>()
            .ToArray();
        var importJobKeys = importJobPublicIds
            .SelectMany(id => new[]
            {
                $"excel-import:{id:N}",
                $"pdf-invoice-import:{id:N}",
                $"pluggy-synchronization:{id:N}"
            })
            .ToArray();
        var userPayloadMarker = user.PublicId.ToString("D");
        var keyedJobIds = await context.BackgroundJobs
            .Where(item => exportJobIds.Contains(item.Id) || importJobKeys.Contains(item.IdempotencyKey))
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        // The payload is jsonb on PostgreSQL, where LIKE does not apply: the user's recurring jobs are told apart
        // here, among that one type's jobs.
        var recurringJobs = await context.BackgroundJobs
            .Where(item => item.Type == "recurring-transaction-materialization")
            .Select(item => new { item.Id, item.Payload })
            .ToArrayAsync(cancellationToken);
        var backgroundJobIds = keyedJobIds
            .Concat(recurringJobs
                .Where(item => item.Payload.Contains(userPayloadMarker, StringComparison.Ordinal))
                .Select(item => item.Id))
            .Distinct()
            .ToArray();
        var attachmentKeys = await context.Attachments
            .Where(item => transactionIds.Contains(item.TransactionId))
            .Select(item => item.StorageKey)
            .ToArrayAsync(cancellationToken);
        var objectKeys = attachmentKeys
            .Concat(exports.Select(item => item.StorageKey).OfType<string>())
            .Concat(dataImports.Select(item => item.StorageKey))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var syncedPublicIds = context.SyncJournal is { Enabled: true }
            ? await SyncedPublicIdsAsync(context, user.Id, cardIds, investmentIds, transactionIds, cancellationToken)
            : new Dictionary<string, IReadOnlyCollection<Guid>>();

        return new UserOwnedRecords(
            user.Id,
            accountIds,
            cardIds,
            investmentIds,
            transactionIds,
            importJobIds,
            backgroundJobIds,
            attachmentKeys,
            exports.Length,
            dataImports.Length,
            keepImports,
            objectKeys,
            syncedPublicIds);
    }

    /// <summary>
    ///     Deletes what <see cref="CollectAsync" /> read, then journals it as <paramref name="mode" /> says. With sync
    ///     on, the account's counter is locked first (a no-op when the transaction's start took it), so no row is
    ///     deleted before the counter is held.
    /// </summary>
    public static async Task DeleteRecordsAsync(
        AppDbContext context,
        UserOwnedRecords records,
        SyncJournalMode mode,
        CancellationToken cancellationToken)
    {
        if (context.SyncJournal is { Enabled: true } journal)
        {
            var transaction = context.Database.CurrentTransaction?.GetDbTransaction() ??
                              throw new InvalidOperationException("A user's records are deleted in a transaction.");
            await journal.LockAccountAsync(context, transaction, records.UserId, cancellationToken);
        }

        var (userId, accountIds, cardIds, investmentIds, transactionIds, importJobIds, backgroundJobIds) =
            (records.UserId, records.AccountIds, records.CardIds, records.InvestmentIds, records.TransactionIds,
                records.ImportJobIds, records.BackgroundJobIds);

        // Link tables are first so Restrict relationships remain an active safety net.
        await context.Set<Dictionary<string, object>>("FinancialTransactionTag")
            .Where(item => transactionIds.Contains(EF.Property<long>(item, "FinancialTransactionId")))
            .ExecuteDeleteAsync(cancellationToken);
        await context.Set<Dictionary<string, object>>("GoalAccount")
            .Where(item => accountIds.Contains(EF.Property<long>(item, "AccountId")))
            .ExecuteDeleteAsync(cancellationToken);
        await context.Set<Dictionary<string, object>>("GoalInvestment")
            .Where(item => investmentIds.Contains(EF.Property<long>(item, "InvestmentId")))
            .ExecuteDeleteAsync(cancellationToken);
        var categoryIds = context.Categories.Where(item => item.UserId == userId).Select(item => item.Id);
        await context.Set<Dictionary<string, object>>("BudgetCategory")
            .Where(item => categoryIds.Contains(EF.Property<long>(item, "CategoryId")))
            .ExecuteDeleteAsync(cancellationToken);

        await context.Attachments
            .Where(item => transactionIds.Contains(item.TransactionId))
            .ExecuteDeleteAsync(cancellationToken);
        var movementIds = context.InvestmentMovements
            .Where(item => investmentIds.Contains(item.InvestmentId))
            .Select(item => item.Id);
        await context.Transfers.Where(item =>
                transactionIds.Contains(item.OutboundTransactionId) ||
                (item.InboundTransactionId.HasValue && transactionIds.Contains(item.InboundTransactionId.Value)) ||
                (item.InboundInvestmentMovementId.HasValue && movementIds.Contains(item.InboundInvestmentMovementId.Value)))
            .ExecuteDeleteAsync(cancellationToken);
        await context.CreditCardStatements
            .Where(item => cardIds.Contains(item.CreditCardId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.SettlementTransactionId, (long?)null), cancellationToken);
        await context.FinancialTransactions
            .Where(item => item.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.InvestmentValuations
            .Where(item => investmentIds.Contains(item.InvestmentId))
            .ExecuteDeleteAsync(cancellationToken);
        await context.InvestmentMovements
            .Where(item => investmentIds.Contains(item.InvestmentId))
            .ExecuteDeleteAsync(cancellationToken);
        await context.CreditCardStatements
            .Where(item => cardIds.Contains(item.CreditCardId))
            .ExecuteDeleteAsync(cancellationToken);
        await context.InstallmentPlans
            .Where(item => cardIds.Contains(item.CreditCardId))
            .ExecuteDeleteAsync(cancellationToken);
        await context.RecurringTransactions
            .Where(item => item.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);

        await context.ConnectionResources
            .Where(item => item.Connection.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.ImportedRecords
            .Where(item => importJobIds.Contains(item.ImportJobId))
            .ExecuteDeleteAsync(cancellationToken);
        await context.ImportJobs
            .Where(item => item.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.DataExports
            .Where(item => item.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        if (!records.KeepImports)
        {
            await context.DataImports.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        }
        await context.BackgroundJobs
            .Where(item => backgroundJobIds.Contains(item.Id))
            .ExecuteDeleteAsync(cancellationToken);

        await context.Budgets.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.Goals.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.Investments.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.CreditCards.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.FinancialAccounts.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.Categories.Where(item => item.UserId == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ParentId, (long?)null), cancellationToken);
        await context.Categories.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.Tags.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.Counterparties.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.Connections.Where(item => item.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await context.ProcessingConsents.Where(item => item.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);

        if (mode == SyncJournalMode.Tombstones)
        {
            await SyncJournal.TombstoneAsync(context, userId, records.SyncedPublicIds, cancellationToken);
        }
        else
        {
            await SyncJournal.ForgetAccountAsync(context, userId, cancellationToken);
        }
    }

    // The records DeleteRecordsAsync removes, by resource: those it deletes by owner, by card, by investment and by
    // transaction, and the transfers of its transfer predicate.
    private static async Task<IReadOnlyDictionary<string, IReadOnlyCollection<Guid>>> SyncedPublicIdsAsync(
        AppDbContext context,
        long userId,
        long[] cardIds,
        long[] investmentIds,
        long[] transactionIds,
        CancellationToken cancellationToken)
    {
        var ids = new Dictionary<string, IReadOnlyCollection<Guid>>(StringComparer.Ordinal);

        async Task Read(PersonalDataArchivePart part, IQueryable<Guid> query) =>
            ids[part.Name] = await query.ToArrayAsync(cancellationToken);

        var movementIds = context.InvestmentMovements
            .Where(item => investmentIds.Contains(item.InvestmentId))
            .Select(item => item.Id);
        await Read(PersonalDataArchiveCoverage.FinancialAccounts,
            context.FinancialAccounts.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.CreditCards,
            context.CreditCards.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.CreditCardStatements,
            context.CreditCardStatements.Where(item => cardIds.Contains(item.CreditCardId))
                .Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.InstallmentPlans,
            context.InstallmentPlans.Where(item => cardIds.Contains(item.CreditCardId)).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Investments,
            context.Investments.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.InvestmentMovements,
            context.InvestmentMovements.Where(item => investmentIds.Contains(item.InvestmentId))
                .Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.InvestmentValuations,
            context.InvestmentValuations.Where(item => investmentIds.Contains(item.InvestmentId))
                .Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Transactions,
            context.FinancialTransactions.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Transfers,
            context.Transfers.Where(item =>
                    transactionIds.Contains(item.OutboundTransactionId) ||
                    (item.InboundTransactionId.HasValue && transactionIds.Contains(item.InboundTransactionId.Value)) ||
                    (item.InboundInvestmentMovementId.HasValue &&
                     movementIds.Contains(item.InboundInvestmentMovementId.Value)))
                .Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Attachments,
            context.Attachments.Where(item => transactionIds.Contains(item.TransactionId))
                .Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.RecurringTransactions,
            context.RecurringTransactions.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Categories,
            context.Categories.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Tags,
            context.Tags.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Counterparties,
            context.Counterparties.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Budgets,
            context.Budgets.Where(item => item.UserId == userId).Select(item => item.PublicId));
        await Read(PersonalDataArchiveCoverage.Goals,
            context.Goals.Where(item => item.UserId == userId).Select(item => item.PublicId));

        return ids;
    }
}
