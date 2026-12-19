using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Pagination;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     One row of the administrator's user list (FR-BL-22): who the user is and what plan they hold, and nothing
///     financial. A user who never held a plan has no <see cref="Source" />.
/// </summary>
public sealed record UserListing(
    Guid Id,
    string DisplayName,
    string? Email,
    DateTimeOffset CreatedAt,
    SubscriptionSource? Source,
    Plan? Plan,
    SubscriptionState? State,
    DateTimeOffset? EndsAt,
    DateTimeOffset? DataDeletesAt);

/// <summary>The users as the administrator sees them, and the Pluggy deletions an erasure owes.</summary>
public interface IBillingUsers
{
    /// <summary>The profile with this public id, or null.</summary>
    Task<BillingProfile?> FindByPublicIdAsync(Guid publicId, CancellationToken cancellationToken);

    /// <summary>A page of users, oldest first, each with their subscription if any.</summary>
    Task<ReadPage<UserListing>> ListAsync(PageRequest page, CancellationToken cancellationToken);

    /// <summary>
    ///     Queues a Pluggy deletion for each live Pluggy connection of the user, saved at once, before an erasure
    ///     removes the connections. Returns the item references queued.
    /// </summary>
    Task<IReadOnlyList<string>> QueueItemDeletionsAsync(
        Guid publicId,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
