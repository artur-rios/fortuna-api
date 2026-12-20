using ArturRios.Fortuna.Data.Cards;
using ArturRios.Fortuna.Data.Classification;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Data.Transactions;

public sealed class EfRecurringTransactionStore(
    AppDbContext context,
    TimeProvider timeProvider,
    ILogger<EfRecurringTransactionStore> logger,
    ISyncRequestAccessor? syncRequests = null)
    : IRecurringTransactionStore, IRecurringTransactionReader, IRecurringTransactionUpdater,
        IRecurringTransactionLifecycleStore, IRecurringTransactionMaterializer
{
    public async Task<RecurringTransactionRecordResult> RecordAsync(
        RecurringTransactionRecord record,
        CancellationToken cancellationToken)
    {
        await using var databaseTransaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var account = record.FinancialAccountId.HasValue
            ? await context.FinancialAccounts.Include(item => item.User).Include(item => item.Currency)
                .SingleOrDefaultAsync(item => item.PublicId == record.FinancialAccountId &&
                    item.User.PublicId == record.UserId && !item.IsDeleted, cancellationToken)
            : null;
        if (record.FinancialAccountId.HasValue && account is null)
        {
            return Result(RecurringTransactionRecordOutcome.FinancialAccountNotFound);
        }

        var card = record.CreditCardId.HasValue
            ? await context.CreditCards.Include(item => item.User).Include(item => item.Currency)
                .SingleOrDefaultAsync(item => item.PublicId == record.CreditCardId &&
                    item.User.PublicId == record.UserId && !item.IsDeleted, cancellationToken)
            : null;
        if (record.CreditCardId.HasValue && card is null)
        {
            return Result(RecurringTransactionRecordOutcome.CreditCardNotFound);
        }

        var user = account?.User ?? card!.User;
        var ids = AssignedIds.Of(syncRequests);
        if (await AssignedIdentifiers.FindExistingAsync<RecurringTransaction>(context, ids, user.Id, cancellationToken)
            is { } existing)
        {
            return Result(RecurringTransactionRecordOutcome.Succeeded, Snapshot(existing, record.PreviewFrom));
        }

        var category = await context.Categories.SingleOrDefaultAsync(item =>
            item.PublicId == record.CategoryId && item.UserId == user.Id && !item.IsDeleted,
            cancellationToken);
        if (category is null)
        {
            return Result(RecurringTransactionRecordOutcome.CategoryNotFound);
        }

        var counterparty = await ClassificationResolver.GetOrCreateCounterpartyAsync(
            context, user, record.Counterparty, record.CreatedAt, ids, cancellationToken);
        var rule = new RecurringTransaction(
            user, account, card, category, record.Direction, record.Amount, record.Frequency,
            record.StartsOn, record.EndsOn, record.CreatedAt, record.Description, counterparty);
        AssignedIdentifiers.Apply(rule, ids, SyncRoles.Id);
        context.RecurringTransactions.Add(rule);
        await context.SaveChangesAsync(cancellationToken);
        await databaseTransaction.CommitAsync(cancellationToken);

        return Result(RecurringTransactionRecordOutcome.Succeeded, Snapshot(rule, record.PreviewFrom));
    }

    public async Task<RecurringTransactionSnapshot?> FindByIdAsync(
        Guid userId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var rule = await context.RecurringTransactions.AsNoTracking()
            .Include(item => item.FinancialAccount).Include(item => item.CreditCard)
            .Include(item => item.Category).Include(item => item.Counterparty).Include(item => item.Currency)
            .SingleOrDefaultAsync(item => item.PublicId == id && item.User.PublicId == userId && !item.IsDeleted,
                cancellationToken);

        return rule is null
            ? null
            : Snapshot(rule, DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime));
    }

    public async Task<RecurringTransactionListPage> ListAsync(
        RecurringTransactionListCriteria criteria,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var filtered = context.RecurringTransactions.AsNoTracking()
            .Where(rule => rule.User.PublicId == criteria.UserId);
        if (!criteria.IncludeDeleted)
        {
            filtered = filtered.Where(rule => !rule.IsDeleted);
        }

        if (criteria.Active == true)
        {
            filtered = filtered.Where(rule => rule.EndsOn == null || rule.EndsOn >= today);
        }
        else if (criteria.Active == false)
        {
            filtered = filtered.Where(rule => rule.EndsOn != null && rule.EndsOn < today);
        }

        var totalItems = await filtered.CountAsync(cancellationToken);
        var rules = await Order(filtered, criteria.SortBy.Trim(), criteria.Descending)
            .Skip((criteria.PageNumber - 1) * criteria.PageSize)
            .Take(criteria.PageSize)
            .Include(rule => rule.FinancialAccount)
            .Include(rule => rule.CreditCard)
            .Include(rule => rule.Category)
            .Include(rule => rule.Counterparty)
            .Include(rule => rule.Currency)
            .ToArrayAsync(cancellationToken);

        return new RecurringTransactionListPage(
            rules.Select(rule => Snapshot(rule, today)).ToArray(),
            totalItems);
    }

    public async Task<RecurringTransactionUpdateResult> UpdateAsync(
        RecurringTransactionUpdate update,
        CancellationToken cancellationToken)
    {
        await using var databaseTransaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var rule = await FindRuleAsync(update.UserId, update.Id, cancellationToken);
        if (rule is null)
        {
            return UpdateResult(RecurringTransactionUpdateOutcome.NotFound);
        }

        var account = update.FinancialAccountId.HasValue
            ? await context.FinancialAccounts.Include(item => item.User).Include(item => item.Currency)
                .SingleOrDefaultAsync(item =>
                    item.PublicId == update.FinancialAccountId &&
                    item.User.PublicId == update.UserId &&
                    !item.IsDeleted,
                    cancellationToken)
            : null;
        if (update.FinancialAccountId.HasValue && account is null)
        {
            return UpdateResult(RecurringTransactionUpdateOutcome.FinancialAccountNotFound);
        }

        var card = update.CreditCardId.HasValue
            ? await context.CreditCards.Include(item => item.User).Include(item => item.Currency)
                .SingleOrDefaultAsync(item =>
                    item.PublicId == update.CreditCardId &&
                    item.User.PublicId == update.UserId &&
                    !item.IsDeleted,
                    cancellationToken)
            : null;
        if (update.CreditCardId.HasValue && card is null)
        {
            return UpdateResult(RecurringTransactionUpdateOutcome.CreditCardNotFound);
        }

        var category = await context.Categories.SingleOrDefaultAsync(item =>
            item.PublicId == update.CategoryId && item.UserId == rule.UserId && !item.IsDeleted,
            cancellationToken);
        if (category is null)
        {
            return UpdateResult(RecurringTransactionUpdateOutcome.CategoryNotFound);
        }

        var counterparty = await ClassificationResolver.GetOrCreateCounterpartyAsync(
            context, rule.User, update.Counterparty, update.UpdatedAt, AssignedIds.Of(syncRequests), cancellationToken);
        rule.UpdateTemplate(
            account, card, category, update.Direction, update.Amount, update.Frequency,
            update.StartsOn, update.EndsOn, update.Description, counterparty, update.UpdatedAt);
        await context.SaveChangesAsync(cancellationToken);
        await databaseTransaction.CommitAsync(cancellationToken);

        return UpdateResult(
            RecurringTransactionUpdateOutcome.Succeeded,
            Snapshot(rule, update.PreviewFrom));
    }

    public async Task<RecurringTransactionLifecycleResult> SoftDeleteAsync(
        Guid userId,
        Guid id,
        DateTimeOffset changedAt,
        CancellationToken cancellationToken)
    {
        var rule = await context.RecurringTransactions.SingleOrDefaultAsync(item =>
            item.PublicId == id && item.User.PublicId == userId && !item.IsDeleted,
            cancellationToken);
        if (rule is null)
        {
            return new RecurringTransactionLifecycleResult(
                null, RecurringTransactionLifecycleOutcome.NotFound);
        }

        rule.SoftDelete(changedAt);
        await context.SaveChangesAsync(cancellationToken);

        return new RecurringTransactionLifecycleResult(
            rule.PublicId, RecurringTransactionLifecycleOutcome.Succeeded);
    }

    public async Task<RecurringMaterializationResult> MaterializeAsync(
        RecurringMaterializationRun run,
        CancellationToken cancellationToken)
    {
        var ruleIds = await context.RecurringTransactions.AsNoTracking()
            .Where(rule => rule.User.PublicId == run.UserId && !rule.IsDeleted && rule.StartsOn <= run.Through)
            .OrderBy(rule => rule.CreatedAt)
            .ThenBy(rule => rule.PublicId)
            .Select(rule => rule.PublicId)
            .ToArrayAsync(cancellationToken);
        var results = new List<RecurringRuleMaterializationResult>(ruleIds.Length);
        foreach (var ruleId in ruleIds)
        {
            results.Add(await MaterializeRuleAsync(run, ruleId, cancellationToken));
        }

        return new RecurringMaterializationResult(results);
    }

    private async Task<RecurringRuleMaterializationResult> MaterializeRuleAsync(
        RecurringMaterializationRun run,
        Guid ruleId,
        CancellationToken cancellationToken)
    {
        var rule = await FindRuleAsync(run.UserId, ruleId, cancellationToken);
        if (rule is null)
        {
            return RuleDeleted(ruleId, []);
        }

        var skipReason = DeletedReference(rule);
        if (skipReason.HasValue)
        {
            return new RecurringRuleMaterializationResult(
                rule.PublicId, [], rule.IsCompleteOn(run.Through), skipReason);
        }

        var firstDueDate = rule.LastMaterializedOn?.AddDays(1) ?? rule.StartsOn;
        var dueDates = rule.OccurrencesBetween(firstDueDate, run.Through);
        var ids = AssignedIds.Of(syncRequests);
        await SupersedeMaterializedAsync(rule, dueDates, run.Through, ids, cancellationToken);
        var occurrenceResults = new List<RecurringOccurrenceMaterializationResult>(dueDates.Count);
        var markerCanAdvance = true;
        foreach (var dueDate in dueDates)
        {
            context.ChangeTracker.Clear();
            rule = await FindRuleAsync(run.UserId, ruleId, cancellationToken);
            if (rule is null)
            {
                return RuleDeleted(ruleId, occurrenceResults);
            }

            var existing = await context.FinancialTransactions.AsNoTracking().SingleOrDefaultAsync(transaction =>
                transaction.RecurringTransactionId == rule.Id && transaction.OccurredOn == dueDate,
                cancellationToken);
            if (existing is not null)
            {
                // The occurrence's natural key (rule and date): an assigned id for it is answered with this one. If no
                // later write of the run carries the mapping, SyncJournalWriter.StoreUnstoredSupersededAsync stores it
                // after the last commit; a crash between those two commits loses it (see there).
                ids.Supersede(SyncRoles.Occurrence(rule.PublicId, dueDate), existing.PublicId);
                if (markerCanAdvance)
                {
                    rule.MarkMaterializedThrough(dueDate, run.MaterializedAt);
                    await context.SaveChangesAsync(cancellationToken);
                }

                continue;
            }

            try
            {
                // A deadlock aborts only this occurrence's transaction: it runs once more before it counts as failed.
                var materializedRule = rule;
                var advanceMarker = markerCanAdvance;
                occurrenceResults.Add(await SyncDeadlock.RetryOnceAsync(
                    async attempt =>
                    {
                        if (attempt > 1)
                        {
                            context.ChangeTracker.Clear();
                            materializedRule = await FindRuleAsync(run.UserId, ruleId, cancellationToken) ??
                                               throw new InvalidOperationException(
                                                   "The recurring transaction was deleted before its retry.");
                        }

                        return await MaterializeOccurrenceAsync(
                            run, materializedRule, dueDate, advanceMarker, ids, cancellationToken);
                    },
                    logger));
            }
            catch (Exception exception) when (exception is not OperationCanceledException &&
                                              !AssignedIdTakenException.IsIn(exception))
            {
                // A held occurrence id refuses the whole request (409 id-taken): no record under it is made, and a
                // failed occurrence would hold the marker back and fail again on every run.
                logger.LogError(
                    exception,
                    "Failed to materialize recurring transaction {RecurringTransactionId} on {OccurredOn}",
                    ruleId,
                    dueDate);
                occurrenceResults.Add(new RecurringOccurrenceMaterializationResult(
                    dueDate, null, false, RecurringTransactionMessages.OccurrenceFailed));
                markerCanAdvance = false;
            }
        }

        context.ChangeTracker.Clear();
        rule = await FindRuleAsync(run.UserId, ruleId, cancellationToken);
        if (rule is null)
        {
            return RuleDeleted(ruleId, occurrenceResults);
        }

        return new RecurringRuleMaterializationResult(
            rule.PublicId,
            occurrenceResults,
            rule.IsCompleteOn(run.Through) && occurrenceResults.All(occurrence => occurrence.Error is null));
    }

    private async Task<RecurringOccurrenceMaterializationResult> MaterializeOccurrenceAsync(
        RecurringMaterializationRun run,
        RecurringTransaction rule,
        DateOnly dueDate,
        bool markerCanAdvance,
        AssignedIds ids,
        CancellationToken cancellationToken)
    {
        await using var databaseTransaction = await context.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var possibleDuplicate = await IsPossibleImportedDuplicateAsync(rule, dueDate, cancellationToken);
            var counterparty = rule.Counterparty is { IsDeleted: false } ? rule.Counterparty : null;
            var transaction = rule.FinancialAccount is not null
                ? new FinancialTransaction(
                    rule.User, rule.FinancialAccount, rule.Category, rule.Direction, rule.Amount,
                    dueDate, run.MaterializedAt, rule.Description, counterparty)
                : new FinancialTransaction(
                    rule.User, rule.CreditCard!, rule.Category, rule.Direction, rule.Amount,
                    dueDate, run.MaterializedAt, rule.Description, counterparty);
            transaction.MarkAsRecurringOccurrence(rule, possibleDuplicate, run.MaterializedAt);
            AssignedIdentifiers.ApplyNaturalKey(transaction, ids, SyncRoles.Occurrence(rule.PublicId, dueDate));
            context.FinancialTransactions.Add(transaction);
            if (rule.CreditCard is not null)
            {
                await CreditCardStatementResolver.AssignAsync(
                    context, transaction, rule.CreditCard, run.MaterializedAt, ids, cancellationToken);
                await CreditCardStatementResolver.RefreshTotalsAsync(
                    context, [transaction.Statement], run.MaterializedAt, cancellationToken);
            }

            if (markerCanAdvance)
            {
                rule.MarkMaterializedThrough(dueDate, run.MaterializedAt);
            }

            await context.SaveChangesAsync(cancellationToken);
            await databaseTransaction.CommitAsync(cancellationToken);

            return new RecurringOccurrenceMaterializationResult(dueDate, transaction.PublicId, possibleDuplicate);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await databaseTransaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    /// <summary>
    ///     An occurrence role of <paramref name="rule" /> for a date this run does not visit, up to
    ///     <paramref name="through" />, names an occurrence materialized before (by the server, or by an earlier
    ///     application of the same request): its natural key, rule and date, answers the assigned id with it. Read
    ///     before the run's first write, so the mapping rides in that write's transaction.
    /// </summary>
    private async Task SupersedeMaterializedAsync(
        RecurringTransaction rule,
        IReadOnlyCollection<DateOnly> dueDates,
        DateOnly through,
        AssignedIds ids,
        CancellationToken cancellationToken)
    {
        var dates = ids.All.Keys
            .Select(role => SyncRoles.TryParseOccurrence(role, out var ruleId, out var date) && ruleId == rule.PublicId
                ? date
                : (DateOnly?)null)
            .OfType<DateOnly>()
            .Where(date => date <= through && !dueDates.Contains(date))
            .ToArray();
        if (dates.Length == 0)
        {
            return;
        }

        var materialized = await context.FinancialTransactions.AsNoTracking()
            .Where(transaction => transaction.RecurringTransactionId == rule.Id && dates.Contains(transaction.OccurredOn))
            .Select(transaction => new { transaction.OccurredOn, transaction.PublicId })
            .ToListAsync(cancellationToken);
        foreach (var occurrence in materialized)
        {
            ids.Supersede(SyncRoles.Occurrence(rule.PublicId, occurrence.OccurredOn), occurrence.PublicId);
        }
    }

    // A rule soft-deleted while its job runs is skipped instead of failing the whole run; the
    // occurrences already materialized are still reported.
    private static RecurringRuleMaterializationResult RuleDeleted(
        Guid ruleId,
        IReadOnlyCollection<RecurringOccurrenceMaterializationResult> occurrences) => new(
        ruleId,
        occurrences,
        true,
        RecurringMaterializationSkipReason.RuleDeleted);

    private Task<RecurringTransaction?> FindRuleAsync(
        Guid userId,
        Guid ruleId,
        CancellationToken cancellationToken) => context.RecurringTransactions
        .Include(rule => rule.User)
        .Include(rule => rule.FinancialAccount).ThenInclude(account => account!.Currency)
        .Include(rule => rule.CreditCard).ThenInclude(card => card!.Currency)
        .Include(rule => rule.Category)
        .Include(rule => rule.Counterparty)
        .SingleOrDefaultAsync(rule =>
            rule.PublicId == ruleId && rule.User.PublicId == userId && !rule.IsDeleted,
            cancellationToken);

    private static RecurringMaterializationSkipReason? DeletedReference(RecurringTransaction rule)
    {
        if (rule.FinancialAccount?.IsDeleted == true)
        {
            return RecurringMaterializationSkipReason.FinancialAccountDeleted;
        }

        if (rule.CreditCard?.IsDeleted == true)
        {
            return RecurringMaterializationSkipReason.CreditCardDeleted;
        }

        return rule.Category.IsDeleted
            ? RecurringMaterializationSkipReason.CategoryDeleted
            : null;
    }

    private Task<bool> IsPossibleImportedDuplicateAsync(
        RecurringTransaction rule,
        DateOnly occurredOn,
        CancellationToken cancellationToken) => context.FinancialTransactions.AnyAsync(transaction =>
        transaction.UserId == rule.UserId &&
        transaction.FinancialAccountId == rule.FinancialAccountId &&
        transaction.CreditCardId == rule.CreditCardId &&
        transaction.Direction == rule.Direction &&
        transaction.Amount == rule.Amount &&
        transaction.OccurredOn == occurredOn &&
        transaction.SourceType != TransactionSourceType.Manual &&
        !transaction.IsDeleted,
        cancellationToken);

    private static RecurringTransactionSnapshot Snapshot(RecurringTransaction rule, DateOnly previewFrom)
    {
        var occurrenceFrom = rule.LastMaterializedOn.HasValue &&
            rule.LastMaterializedOn.Value >= previewFrom
                ? rule.LastMaterializedOn.Value.AddDays(1)
                : previewFrom;

        return new RecurringTransactionSnapshot
        {
            Id = rule.PublicId,
            FinancialAccountId = rule.FinancialAccount?.PublicId,
            CreditCardId = rule.CreditCard?.PublicId,
            CategoryId = rule.Category.PublicId,
            Direction = rule.Direction,
            Amount = rule.Amount,
            CurrencyCode = rule.Currency.Code,
            Frequency = rule.Frequency,
            StartsOn = rule.StartsOn,
            EndsOn = rule.EndsOn,
            LastMaterializedOn = rule.LastMaterializedOn,
            Description = rule.Description,
            CounterpartyId = rule.Counterparty?.PublicId,
            CounterpartyName = rule.Counterparty?.Name,
            NextOccurrences = rule.NextOccurrences(occurrenceFrom),
            IsDeleted = rule.IsDeleted,
            CreatedAt = rule.CreatedAt,
            UpdatedAt = rule.UpdatedAt
        };
    }

    private static IOrderedQueryable<RecurringTransaction> Order(
        IQueryable<RecurringTransaction> rules,
        string sortBy,
        bool descending) => (sortBy.ToLowerInvariant(), descending) switch
        {
            ("endson", false) => rules.OrderBy(rule => rule.EndsOn)
                .ThenBy(rule => rule.PublicId),
            ("endson", true) => rules.OrderByDescending(rule => rule.EndsOn)
                .ThenByDescending(rule => rule.PublicId),
            ("amount", false) => rules.OrderBy(rule => rule.Amount)
                .ThenBy(rule => rule.PublicId),
            ("amount", true) => rules.OrderByDescending(rule => rule.Amount)
                .ThenByDescending(rule => rule.PublicId),
            ("frequency", false) => rules.OrderBy(rule => rule.Frequency)
                .ThenBy(rule => rule.PublicId),
            ("frequency", true) => rules.OrderByDescending(rule => rule.Frequency)
                .ThenByDescending(rule => rule.PublicId),
            ("createdat", false) => rules.OrderBy(rule => rule.CreatedAt)
                .ThenBy(rule => rule.PublicId),
            ("createdat", true) => rules.OrderByDescending(rule => rule.CreatedAt)
                .ThenByDescending(rule => rule.PublicId),
            ("updatedat", false) => rules.OrderBy(rule => rule.UpdatedAt)
                .ThenBy(rule => rule.PublicId),
            ("updatedat", true) => rules.OrderByDescending(rule => rule.UpdatedAt)
                .ThenByDescending(rule => rule.PublicId),
            (_, false) => rules.OrderBy(rule => rule.StartsOn)
                .ThenBy(rule => rule.PublicId),
            _ => rules.OrderByDescending(rule => rule.StartsOn)
                .ThenByDescending(rule => rule.PublicId)
        };

    private static RecurringTransactionRecordResult Result(
        RecurringTransactionRecordOutcome outcome,
        RecurringTransactionSnapshot? rule = null) => new(rule, outcome);

    private static RecurringTransactionUpdateResult UpdateResult(
        RecurringTransactionUpdateOutcome outcome,
        RecurringTransactionSnapshot? rule = null) => new(rule, outcome);
}
