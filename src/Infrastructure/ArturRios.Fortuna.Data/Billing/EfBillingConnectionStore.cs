using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Billing;

public sealed class EfBillingConnectionStore(AppDbContext context) : IBillingConnectionStore
{
    public async Task<IReadOnlyList<PluggyItemDeletion>> RevokeAllAsync(
        long userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var deletions = await RevokeLiveConnectionsAsync(context, userId, now, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);

        return deletions;
    }

    public async Task<IReadOnlyList<long>> UsersBeyondPlanAsync(CancellationToken cancellationToken) =>
        await context.Subscriptions
            .AsNoTracking()
            .Where(subscription => subscription.Source != null &&
                                   (subscription.State == SubscriptionState.Ended ||
                                    subscription.Plan == Plan.Sync) &&
                                   context.Connections.Any(connection =>
                                       connection.UserId == subscription.UserId &&
                                       connection.Status != ConnectionStatus.Revoked))
            .Select(subscription => subscription.UserId)
            .OrderBy(userId => userId)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<PluggyItemDeletion>> PendingDeletionsAsync(CancellationToken cancellationToken) =>
        await context.PluggyItemDeletions
            .Where(item => item.CompletedAt == null)
            .OrderBy(item => item.Id)
            .ToListAsync(cancellationToken);

    public Task SaveAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);

    /// <summary>
    ///     Revokes the user's live connections as a user's own revocation does (the token wiped, the synchronizations
    ///     under way failed) and adds a deletion for each Pluggy item, without saving: the caller saves it with the rest
    ///     of its unit of work.
    /// </summary>
    internal static async Task<IReadOnlyList<PluggyItemDeletion>> RevokeLiveConnectionsAsync(
        AppDbContext context,
        long userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var connections = await context.Connections
            .Where(item => item.UserId == userId && item.Status != ConnectionStatus.Revoked)
            .ToListAsync(cancellationToken);
        if (connections.Count == 0)
        {
            return [];
        }

        var connectionIds = connections.Select(item => item.Id).ToArray();
        var jobs = await context.ImportJobs
            .Where(job => job.ConnectionId != null && connectionIds.Contains(job.ConnectionId.Value) &&
                          (job.Status == ImportJobStatus.Pending || job.Status == ImportJobStatus.Running))
            .ToListAsync(cancellationToken);
        foreach (var job in jobs)
        {
            job.Fail(ConnectionMessages.SynchronizationStoppedByRevocation, now);
        }

        List<PluggyItemDeletion> deletions = [];
        foreach (var connection in connections)
        {
            connection.Revoke(now);
            if (connection.DataSourceType == TransactionSourceType.Pluggy)
            {
                var deletion = new PluggyItemDeletion(connection.ExternalReference, now);
                context.PluggyItemDeletions.Add(deletion);
                deletions.Add(deletion);
            }
        }

        return deletions;
    }
}
