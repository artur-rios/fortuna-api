using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Billing;

public sealed class EfSubscriptionStore(AppDbContext context) : ISubscriptionStore
{
    public Task<Subscription?> FindByUserAsync(long userId, CancellationToken cancellationToken) =>
        context.Subscriptions.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);

    public async Task<Subscription> GetOrCreateAsync(long userId, CancellationToken cancellationToken)
    {
        var subscription = await FindByUserAsync(userId, cancellationToken);
        if (subscription is not null)
        {
            return subscription;
        }

        subscription = Subscription.ForUser(userId);
        context.Subscriptions.Add(subscription);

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

    public Task SaveAsync(CancellationToken cancellationToken)
    {
        // A subscription nothing was applied to is no subscription: never persist it.
        foreach (var entry in context.ChangeTracker.Entries<Subscription>()
                     .Where(entry => entry.State == EntityState.Added && entry.Entity.Source is null)
                     .ToArray())
        {
            entry.State = EntityState.Detached;
        }

        return context.SaveChangesAsync(cancellationToken);
    }
}
