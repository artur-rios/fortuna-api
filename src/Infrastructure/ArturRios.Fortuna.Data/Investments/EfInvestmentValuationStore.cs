using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Shared.Investments;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Investments;

public sealed class EfInvestmentValuationStore(AppDbContext context, ISyncRequestAccessor? syncRequests = null)
    : IInvestmentValuationStore
{
    private const long ValuationLockNamespace = 0x49564C0000000000;

    public async Task<InvestmentValuationRecordResult> RecordAsync(
        InvestmentValuationRecord record,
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
            return Result(InvestmentValuationRecordOutcome.InvestmentNotFound);
        }

        var ids = AssignedIds.Of(syncRequests);
        if (await AssignedIdentifiers.FindExistingAsync<InvestmentValuation>(
                context, ids, investment.UserId, cancellationToken) is { } repeated)
        {
            if (repeated.InvestmentId != investment.Id)
            {
                // The id names the account's valuation of another investment: another record, not this one.
                throw new AssignedIdTakenException(repeated.PublicId);
            }

            // A repeat of the create (FR-SY-12): the valuation as it is; nothing is written.
            return await AnswerAsync(investment, repeated, replacedExisting: false, cancellationToken);
        }

        var lockId = ValuationLockNamespace | (investment.Id & uint.MaxValue);
        await DatabaseLock.AcquireAsync(context, lockId, cancellationToken);
        var valuation = await context.InvestmentValuations.SingleOrDefaultAsync(item =>
            item.InvestmentId == investment.Id &&
            item.ValuedOn == record.ValuedOn &&
            !item.IsDeleted,
            cancellationToken);
        var replacedExisting = valuation is not null;
        if (valuation is null)
        {
            valuation = new InvestmentValuation(
                investment,
                record.Value,
                record.ValuedOn,
                record.RecordedAt);
            AssignedIdentifiers.Apply(valuation, ids, SyncRoles.Id);
            context.InvestmentValuations.Add(valuation);
        }
        else
        {
            // The date's valuation is updated in place under its own id: the assigned one is dropped.
            valuation.ReplaceValue(record.Value, record.RecordedAt);
        }

        await context.SaveChangesAsync(cancellationToken);
        var answer = await AnswerAsync(investment, valuation, replacedExisting, cancellationToken);
        await databaseTransaction.CommitAsync(cancellationToken);

        return answer;
    }

    /// <summary>The valuation's answer, with the investment's position as the valuations now give it.</summary>
    private async Task<InvestmentValuationRecordResult> AnswerAsync(
        Investment investment,
        InvestmentValuation valuation,
        bool replacedExisting,
        CancellationToken cancellationToken)
    {
        var movements = await context.InvestmentMovements
            .Where(item => item.InvestmentId == investment.Id)
            .ToArrayAsync(cancellationToken);
        var valuations = await context.InvestmentValuations
            .Where(item => item.InvestmentId == investment.Id)
            .ToArrayAsync(cancellationToken);
        var position = InvestmentPositionCalculator.Calculate(movements, valuations);

        return Result(
            InvestmentValuationRecordOutcome.Succeeded,
            new InvestmentValuationSnapshot(
                valuation.PublicId,
                investment.PublicId,
                valuation.Value,
                investment.Currency.Code,
                valuation.ValuedOn,
                replacedExisting,
                position.Value,
                position.IsIndependentlyValued,
                position.ValuationValue,
                position.ValuedOn,
                valuation.CreatedAt,
                valuation.UpdatedAt));
    }

    private static InvestmentValuationRecordResult Result(
        InvestmentValuationRecordOutcome outcome,
        InvestmentValuationSnapshot? valuation = null) => new(valuation, outcome);
}
