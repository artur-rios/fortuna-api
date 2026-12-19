using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Billing;

public sealed class EfSubscriptionStore(AppDbContext context) : ISubscriptionStore
{
    /// <summary>New subscriptions handed out and not yet attached, by user.</summary>
    private readonly Dictionary<long, Subscription> pending = [];

    public Task<Subscription?> FindByUserAsync(long userId, CancellationToken cancellationToken) =>
        context.Subscriptions.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);

    public async Task<Subscription> GetOrCreateAsync(long userId, CancellationToken cancellationToken)
    {
        if (pending.TryGetValue(userId, out var fresh))
        {
            return fresh;
        }

        var subscription = await FindByUserAsync(userId, cancellationToken);
        if (subscription is not null)
        {
            return subscription;
        }

        // Not attached: another save on the shared context must never try to insert a row with no source.
        subscription = Subscription.ForUser(userId);
        pending[userId] = subscription;

        return subscription;
    }

    public async Task<BillingUsage> UsageAsync(long userId, CancellationToken cancellationToken)
    {
        // Attachments have no soft-delete query filter, so deleted ones count.
        var bytes = await context.Attachments
            .Where(item => item.Transaction.UserId == userId)
            .SumAsync(item => (long?)item.SizeInBytes, cancellationToken) ?? 0;
        var connections = await context.Connections.CountAsync(
            item => item.UserId == userId && item.Status != ConnectionStatus.Revoked,
            cancellationToken);
        var holdsData =
            await context.FinancialAccounts.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.CreditCards.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.Investments.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.FinancialTransactions.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.Categories.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.Tags.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.Counterparties.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.Budgets.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.Goals.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.Connections.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            await context.ImportJobs.AnyAsync(item => item.UserId == userId, cancellationToken) ||
            bytes > 0;

        return new BillingUsage(bytes, connections, holdsData);
    }

    public async Task<IReadOnlyList<Subscription>> ListRunCandidatesAsync(CancellationToken cancellationToken) =>
        // Only enums, flags and nulls are compared here: nullable times are text on SQLite.
        await context.Subscriptions
            .AsNoTracking()
            .Where(item => item.Source != null &&
                           ((item.State == SubscriptionState.Ended && item.DataDeletedAt == null) ||
                            (item.State != SubscriptionState.Ended &&
                             ((item.Source == SubscriptionSource.Grant && item.CurrentPeriodEndsAt != null) ||
                              (item.Source == SubscriptionSource.Paid &&
                               (item.CancelsAtPeriodEnd ||
                                item.State == SubscriptionState.PastDue ||
                                item.State == SubscriptionState.Suspended))))))
            .OrderBy(item => item.UserId)
            .ToListAsync(cancellationToken);

    public void DiscardChanges()
    {
        pending.Clear();
        context.ChangeTracker.Clear();
    }

    public Task SaveAsync(CancellationToken cancellationToken)
    {
        // A subscription nothing was applied to is no subscription: only an applied one is attached and inserted.
        foreach (var (userId, subscription) in pending.ToArray())
        {
            if (subscription.Source is not null)
            {
                context.Subscriptions.Add(subscription);
                pending.Remove(userId);
            }
        }

        return context.SaveChangesAsync(cancellationToken);
    }
}
