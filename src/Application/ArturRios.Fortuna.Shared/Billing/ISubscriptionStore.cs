using ArturRios.Fortuna.Domain.Billing;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>What a user stores against the plan's allowance (FR-BL-10).</summary>
/// <param name="AttachmentBytes">Stored attachment bytes, soft-deleted ones included.</param>
/// <param name="Connections">Connections that are not revoked.</param>
/// <param name="HoldsData">Whether the user owns any record besides the profile.</param>
public sealed record BillingUsage(long AttachmentBytes, int Connections, bool HoldsData);

public interface ISubscriptionStore
{
    Task<Subscription?> FindByUserAsync(long userId, CancellationToken cancellationToken);

    /// <summary>
    ///     The user's subscription, or a new one with no source. The new one is not attached to the context: the
    ///     store's <see cref="SaveAsync" /> inserts it once a source is set, and never otherwise.
    /// </summary>
    Task<Subscription> GetOrCreateAsync(long userId, CancellationToken cancellationToken);

    Task<BillingUsage> UsageAsync(long userId, CancellationToken cancellationToken);

    /// <summary>
    ///     What the daily run may act on, not tracked: the grants with an end that have not ended, the paid
    ///     subscriptions cancelling, past due or suspended, and the ended ones whose data is not yet deleted. The
    ///     caller compares the dates (they are text on SQLite) on a fresh read of each.
    /// </summary>
    Task<IReadOnlyList<Subscription>> ListRunCandidatesAsync(CancellationToken cancellationToken);

    Task SaveAsync(CancellationToken cancellationToken);

    /// <summary>
    ///     Forgets every change not saved, in this store's unit of work, after a save failed: the next save must not
    ///     try it again.
    /// </summary>
    void DiscardChanges();
}
