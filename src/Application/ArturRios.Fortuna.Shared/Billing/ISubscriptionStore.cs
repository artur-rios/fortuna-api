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

    /// <summary>The user's subscription, or a new tracked one with no source that is saved only once applied.</summary>
    Task<Subscription> GetOrCreateAsync(long userId, CancellationToken cancellationToken);

    Task<BillingUsage> UsageAsync(long userId, CancellationToken cancellationToken);

    Task SaveAsync(CancellationToken cancellationToken);
}
