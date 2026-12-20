using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Currencies;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Data.Transactions;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Investments;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Investments;

public sealed class EfInvestmentMovementStore(AppDbContext context, ISyncRequestAccessor? syncRequests = null)
    : IInvestmentMovementStore
{
    public async Task<InvestmentMovementRecordResult> RecordAsync(
        InvestmentMovementRecord record,
        CancellationToken cancellationToken)
    {
        await using var databaseTransaction = await context.Database.BeginTransactionAsync(
            cancellationToken);
        var investment = await context.Investments
            .Include(item => item.User)
            .Include(item => item.Currency)
            .SingleOrDefaultAsync(item =>
                item.PublicId == record.InvestmentId &&
                item.User.PublicId == record.UserId &&
                !item.IsDeleted,
                cancellationToken);
        if (investment is null)
        {
            return Result(InvestmentMovementRecordOutcome.InvestmentNotFound);
        }

        var ids = AssignedIds.Of(syncRequests);
        if (await AssignedIdentifiers.FindExistingAsync<InvestmentMovement>(
                context, ids, investment.UserId, cancellationToken,
                belongs: item => item.InvestmentId == investment.Id) is { } existing)
        {
            var funding = await context.Transfers
                .Include(item => item.OutboundTransaction)
                .ThenInclude(item => item.FinancialAccount!)
                .ThenInclude(item => item.Currency)
                .SingleOrDefaultAsync(item => item.InboundInvestmentMovementId == existing.Id, cancellationToken);

            return Result(
                InvestmentMovementRecordOutcome.Succeeded,
                await SnapshotAsync(investment, existing, funding, cancellationToken));
        }

        FinancialAccount? account = null;
        ExchangeRate? exchangeRate = null;
        var movementAmount = record.Amount;
        if (record.FinancialAccountId.HasValue)
        {
            account = await context.FinancialAccounts
                .Include(item => item.User)
                .Include(item => item.Currency)
                .SingleOrDefaultAsync(item =>
                    item.PublicId == record.FinancialAccountId.Value &&
                    item.User.PublicId == record.UserId &&
                    !item.IsDeleted,
                    cancellationToken);
            if (account is null)
            {
                return Result(InvestmentMovementRecordOutcome.FinancialAccountNotFound);
            }

            if (account.Currency.Code != investment.Currency.Code)
            {
                exchangeRate = await ExchangeRateLookup.FindLatestAsync(
                    context,
                    account.Currency.Code,
                    investment.Currency.Code,
                    record.OccurredOn,
                    cancellationToken);
                if (exchangeRate is null)
                {
                    return Result(InvestmentMovementRecordOutcome.ExchangeRateUnavailable);
                }

                movementAmount = decimal.Round(
                    record.Amount * exchangeRate.Rate,
                    investment.Currency.MinorUnitDigits,
                    MidpointRounding.AwayFromZero);
                if (movementAmount <= 0m)
                {
                    return Result(InvestmentMovementRecordOutcome.ConvertedAmountTooSmall);
                }
            }
        }

        var movement = new InvestmentMovement(
            investment,
            record.MovementType,
            movementAmount,
            record.OccurredOn,
            record.CreatedAt);
        AssignedIdentifiers.Apply(movement, ids, SyncRoles.Id);
        context.InvestmentMovements.Add(movement);

        FinancialTransaction? outbound = null;
        Transfer? transfer = null;
        if (account is not null)
        {
            var transferCategory = await TransactionCategoryResolver.GetOrCreateTransfersAsync(
                context,
                account.User,
                record.CreatedAt,
                ids,
                cancellationToken);
            outbound = new FinancialTransaction(
                account.User,
                account,
                transferCategory,
                TransactionDirection.Expense,
                record.Amount,
                record.OccurredOn,
                record.CreatedAt);
            transfer = new Transfer(
                outbound,
                movement,
                exchangeRate?.Rate,
                exchangeRate?.RateDate,
                record.CreatedAt);
            AssignedIdentifiers.Apply(outbound, ids, SyncRoles.Outbound);
            AssignedIdentifiers.Apply(transfer, ids, SyncRoles.Transfer);
            context.FinancialTransactions.Add(outbound);
            context.Transfers.Add(transfer);
        }

        await context.SaveChangesAsync(cancellationToken);
        var snapshot = await SnapshotAsync(investment, movement, transfer, cancellationToken);
        await databaseTransaction.CommitAsync(cancellationToken);

        return Result(InvestmentMovementRecordOutcome.Succeeded, snapshot);
    }

    /// <summary>
    ///     The movement as its create answers it, with the account transfer that funded it, if one did. The recomputed
    ///     position (UC-25) is the one every other reader reports: the latest valuation plus the movements that follow
    ///     it, not the sum of every movement.
    /// </summary>
    private async Task<InvestmentMovementSnapshot> SnapshotAsync(
        Investment investment,
        InvestmentMovement movement,
        Transfer? funding,
        CancellationToken cancellationToken)
    {
        var movements = await context.InvestmentMovements
            .Where(item => item.InvestmentId == investment.Id)
            .ToArrayAsync(cancellationToken);
        var valuations = await context.InvestmentValuations
            .Where(item => item.InvestmentId == investment.Id)
            .ToArrayAsync(cancellationToken);
        var position = InvestmentPositionCalculator.Calculate(movements, valuations).Value;
        var outbound = funding?.OutboundTransaction;
        var account = outbound?.FinancialAccount;

        return new InvestmentMovementSnapshot(
            movement.PublicId,
            investment.PublicId,
            movement.MovementType,
            movement.Amount,
            investment.Currency.Code,
            movement.OccurredOn,
            position,
            account?.PublicId,
            outbound?.Amount,
            account?.Currency.Code,
            funding?.PublicId,
            outbound?.PublicId,
            funding?.AppliedRate,
            funding?.RateDate,
            movement.CreatedAt,
            movement.UpdatedAt);
    }

    private static InvestmentMovementRecordResult Result(
        InvestmentMovementRecordOutcome outcome,
        InvestmentMovementSnapshot? movement = null) => new(movement, outcome);
}
