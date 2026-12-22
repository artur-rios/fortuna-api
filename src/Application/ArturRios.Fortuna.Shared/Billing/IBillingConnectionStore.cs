using ArturRios.Fortuna.Domain.Billing;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>The connections a plan without Open Finance removes, and the Pluggy deletions that follow (FR-BL-15).</summary>
public interface IBillingConnectionStore
{
    /// <summary>
    ///     Revokes every connection of the user not yet revoked, wiping its token and stopping its synchronizations,
    ///     and queues a deletion for each Pluggy item, all saved at once. Returns the deletions queued, still pending.
    /// </summary>
    Task<IReadOnlyList<PluggyItemDeletion>> RevokeAllAsync(
        long userId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    ///     The users whose subscription no longer includes Open Finance (it has ended, or it is on Sync) and who still
    ///     hold a connection not revoked. A user with no subscription is never listed.
    /// </summary>
    Task<IReadOnlyList<long>> UsersBeyondPlanAsync(CancellationToken cancellationToken);

    /// <summary>The Pluggy deletions not yet completed, tracked so their attempts are saved.</summary>
    Task<IReadOnlyList<PluggyItemDeletion>> PendingDeletionsAsync(CancellationToken cancellationToken);

    Task SaveAsync(CancellationToken cancellationToken);
}
