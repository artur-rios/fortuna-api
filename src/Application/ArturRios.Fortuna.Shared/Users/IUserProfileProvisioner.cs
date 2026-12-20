namespace ArturRios.Fortuna.Shared.Users;

public interface IUserProfileProvisioner
{
    Task<UserProfileSnapshot> GetOrCreateAsync(
        Guid externalSubject,
        string displayName,
        CancellationToken cancellationToken);

    /// <summary>Records the address Heimdall holds for the subject, for billing emails.</summary>
    Task RecordEmailAsync(Guid subject, string email, CancellationToken cancellationToken);

    /// <summary>Whether the subject's profile already holds an email.</summary>
    Task<bool> HasEmailAsync(Guid subject, CancellationToken cancellationToken);
}
