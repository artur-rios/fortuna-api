namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>The profile fields billing needs: its row, its public id (Moneta's reference) and its email.</summary>
public sealed record BillingProfile(long UserId, Guid PublicId, string? Email);

/// <summary>Who a billing email goes to: the address, when the profile has one, and the name to greet.</summary>
public sealed record BillingRecipient(string? Email, string DisplayName);

public interface IBillingProfiles
{
    /// <summary>The recipient of the profile's billing emails, or null when the profile is gone.</summary>
    Task<BillingRecipient?> FindRecipientAsync(long userId, CancellationToken cancellationToken);

    /// <summary>The profile of a Heimdall identity, or null when it has none.</summary>
    Task<BillingProfile?> FindByExternalSubjectAsync(Guid externalSubject, CancellationToken cancellationToken);
}
