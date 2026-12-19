namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>The profile fields billing needs: its row, its public id (Moneta's reference) and its email.</summary>
public sealed record BillingProfile(long UserId, Guid PublicId, string? Email);

public interface IBillingProfiles
{
    /// <summary>The profile of a Heimdall identity, or null when it has none.</summary>
    Task<BillingProfile?> FindByExternalSubjectAsync(Guid externalSubject, CancellationToken cancellationToken);
}
