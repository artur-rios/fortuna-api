using ArturRios.Fortuna.Domain.Billing;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     What follows a committed subscription change: removing the Pluggy connections when Open Finance is lost, the
///     end's email, cancelling a pending deletion (FR-BL-15 … FR-BL-17).
/// </summary>
public interface ISubscriptionEffects
{
    Task AfterChangeAsync(long userId, SubscriptionChange change, CancellationToken cancellationToken);

    /// <summary>
    ///     Asks Pluggy once for each of these items' queued deletions, after an erasure committed. What fails stays
    ///     queued for the daily run.
    /// </summary>
    Task DeleteQueuedItemsAsync(IReadOnlyCollection<string> externalReferences, CancellationToken cancellationToken);
}
