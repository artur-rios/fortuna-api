using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Pagination;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Billing;

public sealed class EfBillingUsers(AppDbContext context) : IBillingUsers
{
    public Task<BillingProfile?> FindByPublicIdAsync(Guid publicId, CancellationToken cancellationToken) =>
        context.UserProfiles
            .AsNoTracking()
            .Where(item => item.PublicId == publicId)
            .Select(item => new BillingProfile(item.Id, item.PublicId, item.Email))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<ReadPage<UserListing>> ListAsync(PageRequest page, CancellationToken cancellationToken)
    {
        var total = await context.UserProfiles.CountAsync(cancellationToken);
        var rows = await (
                from user in context.UserProfiles.AsNoTracking()
                join held in context.Subscriptions.AsNoTracking() on user.Id equals held.UserId into held
                from subscription in held.DefaultIfEmpty()
                orderby user.Id
                select new
                {
                    user.PublicId,
                    user.DisplayName,
                    user.Email,
                    user.CreatedAt,
                    Source = subscription == null ? null : subscription.Source,
                    Plan = subscription == null ? (Plan?)null : subscription.Plan,
                    State = subscription == null ? (SubscriptionState?)null : subscription.State,
                    EndsAt = subscription == null ? null : subscription.CurrentPeriodEndsAt,
                    DeletesAt = subscription == null ? null : subscription.DataDeletesAt
                })
            .Skip(page.Skip)
            .Take(page.PageSize)
            .ToListAsync(cancellationToken);

        return new ReadPage<UserListing>(
            [.. rows.Select(row => new UserListing(
                row.PublicId, row.DisplayName, row.Email, row.CreatedAt,
                row.Source, row.Plan, row.State, row.EndsAt, row.DeletesAt))],
            total);
    }

    public async Task<IReadOnlyList<string>> QueueItemDeletionsAsync(
        Guid publicId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var references = await context.Connections
            .Where(item => item.User.PublicId == publicId &&
                           item.Status != ConnectionStatus.Revoked &&
                           item.DataSourceType == TransactionSourceType.Pluggy)
            .Select(item => item.ExternalReference)
            .ToListAsync(cancellationToken);
        foreach (var reference in references)
        {
            context.PluggyItemDeletions.Add(new PluggyItemDeletion(reference, now));
        }

        await context.SaveChangesAsync(cancellationToken);

        return references;
    }
}
