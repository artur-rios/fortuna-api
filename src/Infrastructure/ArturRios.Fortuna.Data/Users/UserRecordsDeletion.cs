using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Users;

/// <summary>The keys of every record a user owns, read before they are deleted.</summary>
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
    Guid? KeptImportId,
    string[] ObjectKeys);

/// <summary>
///     The dependency-ordered deletion of every record a user owns, shared by account erasure
///     (<see cref="EfUserErasureStore" />), the deletion of an ended subscription's data (<c>EfUserDataPurge</c>) and
///     a <c>replace</c>-mode archive import. It leaves the profile, its audit subject, its sign-in credentials and its
///     billing state, which each caller keeps or removes itself. Bulk deletes bypass the change tracker, and stored
///     objects are the caller's to delete once its transaction commits.
/// </summary>
internal static class UserRecordsDeletion
{
    /// <summary>
    ///     Reads the keys of what the user owns. <paramref name="keptImportId" /> names the archive import that is
    ///     running the deletion (replace mode): its job record, its background job and its uploaded archive stay. Erasure
    ///     and the purge keep none.
    /// </summary>
    public static async Task<UserOwnedRecords> CollectAsync(
        AppDbContext context,
        UserProfile user,
        CancellationToken cancellationToken,
        Guid? keptImportId = null)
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
        var dataImports = await DataImportsOf(context, user.Id, keptImportId)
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
            keptImportId,
            objectKeys);
    }

    public static async Task DeleteRecordsAsync(
        AppDbContext context,
        UserOwnedRecords records,
        CancellationToken cancellationToken)
    {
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
        await DataImportsOf(context, userId, records.KeptImportId).ExecuteDeleteAsync(cancellationToken);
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
    }

    private static IQueryable<DataImport> DataImportsOf(AppDbContext context, long userId, Guid? keptImportId) =>
        keptImportId is { } kept
            ? context.DataImports.Where(item => item.UserId == userId && item.PublicId != kept)
            : context.DataImports.Where(item => item.UserId == userId);
}
