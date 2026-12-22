using ArturRios.Fortuna.Data.Accounts;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Currencies;
using ArturRios.Fortuna.Data.Investments;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Planning;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Pagination;
using ArturRios.Fortuna.Shared.Planning;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Planning;

public sealed class EfGoalStore(AppDbContext context, ISyncRequestAccessor? syncRequests = null)
    : IGoalStore, IGoalReader, IGoalUpdater, IGoalLifecycleStore, IGoalProgressReader
{
    public async Task<GoalMutationResult> CreateAsync(
        GoalCreation creation,
        CancellationToken cancellationToken)
    {
        var user = await context.UserProfiles.SingleAsync(
            item => item.PublicId == creation.UserId,
            cancellationToken);
        var ids = AssignedIds.Of(syncRequests);
        if (await AssignedIdentifiers.FindExistingAsync<Goal>(context, ids, user.Id, cancellationToken) is
            { } existing)
        {
            // A repeat of the create (FR-SY-12): the record as it is, read with what its answer shows.
            var repeated = await GoalQuery().SingleAsync(item => item.Id == existing.Id, cancellationToken);

            return new GoalMutationResult(
                await SnapshotAsync(
                    repeated,
                    DateOnly.FromDateTime(creation.CreatedAt.UtcDateTime),
                    cancellationToken),
                GoalMutationOutcome.Succeeded);
        }

        if (!Goal.IsFutureTargetDate(creation.TargetDate, creation.CreatedAt))
        {
            return Result(GoalMutationOutcome.TargetDateNotFuture);
        }

        var currency = await context.Currencies.SingleOrDefaultAsync(
            item => item.Code == creation.CurrencyCode,
            cancellationToken);
        if (currency is null)
        {
            return Result(GoalMutationOutcome.CurrencyNotFound);
        }

        var resources = await ResolveResourcesAsync(
            user.Id,
            creation.AccountIds,
            creation.InvestmentIds,
            cancellationToken);
        if (resources is null)
        {
            return Result(GoalMutationOutcome.ResourceNotFound);
        }

        var goal = new Goal(
            user,
            creation.Name,
            creation.TargetAmount,
            currency,
            creation.TargetDate,
            resources.Value.Accounts,
            resources.Value.Investments,
            creation.CreatedAt);
        AssignedIdentifiers.Apply(goal, ids, SyncRoles.Id);
        context.Goals.Add(goal);
        await context.SaveChangesAsync(cancellationToken);

        return new GoalMutationResult(
            await SnapshotAsync(
                goal,
                DateOnly.FromDateTime(creation.CreatedAt.UtcDateTime),
                cancellationToken),
            GoalMutationOutcome.Succeeded);
    }

    public async Task<ReadPage<GoalSnapshot>> ListAsync(
        Guid userId,
        bool includeDeleted,
        DateOnly asOf,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var owned = GoalQuery().Where(item =>
            item.User.PublicId == userId && (includeDeleted || !item.IsDeleted));
        var totalItems = await owned.CountAsync(cancellationToken);
        var goals = await owned
            .OrderBy(item => item.TargetDate)
            .ThenBy(item => item.PublicId)
            .Skip(page.Skip)
            .Take(page.PageSize)
            .ToArrayAsync(cancellationToken);
        var snapshots = new List<GoalSnapshot>(goals.Length);
        foreach (var goal in goals)
        {
            snapshots.Add(await SnapshotAsync(goal, asOf, cancellationToken));
        }

        return new ReadPage<GoalSnapshot>(snapshots, totalItems);
    }

    public async Task<GoalSnapshot?> FindByIdAsync(
        Guid userId,
        Guid id,
        bool includeDeleted,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        var goal = await GoalQuery().SingleOrDefaultAsync(item =>
            item.User.PublicId == userId &&
            item.PublicId == id &&
            (includeDeleted || !item.IsDeleted),
            cancellationToken);

        return goal is null ? null : await SnapshotAsync(goal, asOf, cancellationToken);
    }

    public async Task<GoalMutationResult> UpdateAsync(
        GoalUpdate update,
        CancellationToken cancellationToken)
    {
        var goal = await GoalQuery().SingleOrDefaultAsync(item =>
            item.User.PublicId == update.UserId &&
            item.PublicId == update.Id &&
            !item.IsDeleted,
            cancellationToken);
        if (goal is null)
        {
            return Result(GoalMutationOutcome.NotFound);
        }

        if (!goal.AcceptsTargetDate(update.TargetDate, update.UpdatedAt))
        {
            return Result(GoalMutationOutcome.TargetDateNotFuture);
        }

        var currency = await context.Currencies.SingleOrDefaultAsync(
            item => item.Code == update.CurrencyCode,
            cancellationToken);
        if (currency is null)
        {
            return Result(GoalMutationOutcome.CurrencyNotFound);
        }

        var resources = await ResolveResourcesAsync(
            goal.UserId,
            update.AccountIds,
            update.InvestmentIds,
            cancellationToken);
        if (resources is null)
        {
            return Result(GoalMutationOutcome.ResourceNotFound);
        }

        goal.UpdateDetails(
            update.Name,
            update.TargetAmount,
            currency,
            update.TargetDate,
            resources.Value.Accounts,
            resources.Value.Investments,
            update.UpdatedAt);
        await context.SaveChangesAsync(cancellationToken);

        return new GoalMutationResult(
            await SnapshotAsync(
                goal,
                DateOnly.FromDateTime(update.UpdatedAt.UtcDateTime),
                cancellationToken),
            GoalMutationOutcome.Succeeded);
    }

    public async Task<GoalProgressResult> GetProgressAsync(
        Guid userId,
        Guid id,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        var goal = await GoalQuery().SingleOrDefaultAsync(item =>
            item.User.PublicId == userId &&
            item.PublicId == id &&
            !item.IsDeleted,
            cancellationToken);

        return goal is null
            ? new GoalProgressResult(null, GoalProgressOutcome.NotFound)
            : new GoalProgressResult(
                await CalculateProgressAsync(goal, asOf, cancellationToken),
                GoalProgressOutcome.Succeeded);
    }

    public async Task<GoalMutationResult> SoftDeleteAsync(
        Guid userId,
        Guid id,
        DateTimeOffset changedAt,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        var goal = await GoalQuery().SingleOrDefaultAsync(item =>
            item.User.PublicId == userId && item.PublicId == id,
            cancellationToken);
        if (goal is null)
        {
            return Result(GoalMutationOutcome.NotFound);
        }

        goal.SoftDelete(changedAt);
        await context.SaveChangesAsync(cancellationToken);

        return new GoalMutationResult(
            await SnapshotAsync(goal, asOf, cancellationToken),
            GoalMutationOutcome.Succeeded);
    }

    private IQueryable<Goal> GoalQuery() => context.Goals
        .Include(item => item.User)
        .Include(item => item.Currency)
        .Include(item => item.Accounts).ThenInclude(item => item.Currency)
        .Include(item => item.Investments).ThenInclude(item => item.Currency);

    private async Task<(List<FinancialAccount> Accounts, List<Investment> Investments)?>
        ResolveResourcesAsync(
            long userId,
            IReadOnlyCollection<Guid> accountIds,
            IReadOnlyCollection<Guid> investmentIds,
            CancellationToken cancellationToken)
    {
        var requestedAccounts = accountIds.Distinct().ToArray();
        var accounts = await context.FinancialAccounts
            .Include(item => item.User)
            .Include(item => item.Currency)
            .Where(item =>
                item.UserId == userId &&
                requestedAccounts.Contains(item.PublicId) &&
                !item.IsDeleted)
            .ToListAsync(cancellationToken);
        var requestedInvestments = investmentIds.Distinct().ToArray();
        var investments = await context.Investments
            .Include(item => item.User)
            .Include(item => item.Currency)
            .Where(item =>
                item.UserId == userId &&
                requestedInvestments.Contains(item.PublicId) &&
                !item.IsDeleted)
            .ToListAsync(cancellationToken);

        return accounts.Count == requestedAccounts.Length &&
            investments.Count == requestedInvestments.Length
                ? (accounts, investments)
                : null;
    }

    private async Task<GoalSnapshot> SnapshotAsync(
        Goal goal,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        var detail = await CalculateProgressAsync(goal, asOf, cancellationToken);
        var progress = new GoalProgressSnapshot(
            detail.CurrentAmount,
            detail.Shortfall,
            detail.ProportionReached,
            detail.IsReached,
            detail.IsFullyConverted);

        return new GoalSnapshot(
            goal.PublicId,
            goal.Name,
            goal.TargetAmount,
            goal.Currency.Code,
            goal.TargetDate,
            goal.Accounts.OrderBy(item => item.Name)
                .Select(item => new GoalResourceSnapshot(item.PublicId, item.Name)).ToArray(),
            goal.Investments.OrderBy(item => item.Instrument)
                .Select(item => new GoalResourceSnapshot(item.PublicId, item.Instrument)).ToArray(),
            progress,
            goal.IsDeleted,
            goal.CreatedAt,
            goal.UpdatedAt);
    }

    private async Task<GoalProgressDetailSnapshot> CalculateProgressAsync(
        Goal goal,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        var resources = new List<GoalResourceProgressSnapshot>();
        var rates = new Dictionary<string, AppliedRate?>(StringComparer.Ordinal);
        var balances = await AccountBalanceCalculator.CalculateAsync(
            context,
            goal.Accounts
                .Where(account => !account.IsDeleted)
                .Select(account => new AccountOpening(
                    account.Id,
                    account.OpeningBalance,
                    account.CreatedAt))
                .ToArray(),
            asOf,
            cancellationToken);
        foreach (var account in goal.Accounts.OrderBy(item => item.Name))
        {
            if (account.IsDeleted)
            {
                resources.Add(ExcludedResource(
                    account.PublicId,
                    account.Name,
                    GoalResourceType.Account,
                    account.Currency.Code));
                continue;
            }

            resources.Add(await ConvertResourceAsync(
                account.PublicId,
                account.Name,
                GoalResourceType.Account,
                balances[account.Id],
                account.Currency.Code,
                goal,
                asOf,
                rates,
                cancellationToken));
        }

        var positions = await InvestmentPositionReader.CalculateAsync(
            context,
            goal.Investments
                .Where(investment => !investment.IsDeleted)
                .Select(investment => investment.Id)
                .ToArray(),
            asOf,
            cancellationToken);
        foreach (var investment in goal.Investments.OrderBy(item => item.Instrument))
        {
            if (investment.IsDeleted)
            {
                resources.Add(ExcludedResource(
                    investment.PublicId,
                    investment.Instrument,
                    GoalResourceType.Investment,
                    investment.Currency.Code));
                continue;
            }

            resources.Add(await ConvertResourceAsync(
                investment.PublicId,
                investment.Instrument,
                GoalResourceType.Investment,
                positions[investment.Id],
                investment.Currency.Code,
                goal,
                asOf,
                rates,
                cancellationToken));
        }

        var included = resources.Where(item => item.IsIncluded).ToArray();
        var fullyConverted = included.All(item => item.ConvertedAmount.HasValue);
        decimal? current = fullyConverted
            ? Round(included.Sum(item => item.ConvertedAmount!.Value), goal)
            : null;
        var daysRemaining = goal.TargetDate.DayNumber - asOf.DayNumber;

        return new GoalProgressDetailSnapshot(
            goal.PublicId,
            goal.TargetAmount,
            goal.Currency.Code,
            goal.TargetDate,
            asOf,
            current,
            current.HasValue ? decimal.Max(goal.TargetAmount - current.Value, 0m) : null,
            current.HasValue
                ? decimal.Round(decimal.Max(current.Value, 0m) / goal.TargetAmount, 4)
                : null,
            current.HasValue ? current.Value >= goal.TargetAmount : null,
            daysRemaining,
            current.HasValue ? daysRemaining < 0 && current.Value < goal.TargetAmount : null,
            fullyConverted,
            resources);
    }

    private async Task<GoalResourceProgressSnapshot> ConvertResourceAsync(
        Guid id,
        string name,
        GoalResourceType resourceType,
        decimal amount,
        string sourceCurrencyCode,
        Goal goal,
        DateOnly asOf,
        IDictionary<string, AppliedRate?> rates,
        CancellationToken cancellationToken)
    {
        if (sourceCurrencyCode == goal.Currency.Code)
        {
            return new GoalResourceProgressSnapshot(
                id,
                name,
                resourceType,
                sourceCurrencyCode,
                amount,
                Round(amount, goal),
                null,
                null,
                null,
                true,
                null,
                null);
        }

        if (!rates.TryGetValue(sourceCurrencyCode, out var rate))
        {
            rate = await ExchangeRateLookup.Applicable(
                    context,
                    sourceCurrencyCode,
                    goal.Currency.Code,
                    asOf)
                .Select(item => new AppliedRate(item.Rate, item.RateDate, item.Source))
                .FirstOrDefaultAsync(cancellationToken);
            rates[sourceCurrencyCode] = rate;
        }

        return new GoalResourceProgressSnapshot(
            id,
            name,
            resourceType,
            sourceCurrencyCode,
            amount,
            rate is null ? null : Round(amount * rate.Rate, goal),
            rate?.Rate,
            rate?.RateDate,
            rate?.Source,
            true,
            null,
            rate is null ? FigureConversionMessages.RateUnavailable : null);
    }

    private static GoalMutationResult Result(GoalMutationOutcome outcome) => new(null, outcome);

    private static GoalResourceProgressSnapshot ExcludedResource(
        Guid id,
        string name,
        GoalResourceType resourceType,
        string currencyCode) => new(
            id,
            name,
            resourceType,
            currencyCode,
            null,
            null,
            null,
            null,
            null,
            false,
            GoalMessages.ResourceDeleted,
            null);

    private static decimal Round(decimal amount, Goal goal) => decimal.Round(
        amount,
        goal.Currency.MinorUnitDigits,
        MidpointRounding.AwayFromZero);

    private sealed record AppliedRate(
        decimal Rate,
        DateOnly RateDate,
        ExchangeRateSource Source);
}
