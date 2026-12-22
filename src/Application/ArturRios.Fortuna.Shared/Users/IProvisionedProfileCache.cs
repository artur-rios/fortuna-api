namespace ArturRios.Fortuna.Shared.Users;

/// <summary>
///     Remembers, for a short while, which external subjects already have a Fortuna profile, so
///     profile provisioning does not reach the database on every authenticated request.
/// </summary>
public interface IProvisionedProfileCache
{
    bool IsProvisioned(Guid externalSubject);

    void MarkProvisioned(Guid externalSubject);

    /// <summary>
    ///     Forgets a subject whose profile was erased. For the cache lifetime the subject is not
    ///     marked provisioned again, so a request racing the erasure cannot leave a stale entry.
    /// </summary>
    void Forget(Guid externalSubject);

    /// <summary>
    ///     Whether the subject's email need not be asked of Heimdall now: it is already on the profile, or an
    ///     attempt failed less than <see cref="EmailRetry" /> ago.
    /// </summary>
    bool IsEmailSettled(Guid externalSubject);

    void MarkEmailKnown(Guid externalSubject);

    /// <summary>Remembers a failed lookup, so Heimdall is not asked again for <see cref="EmailRetry" />.</summary>
    void MarkEmailFailed(Guid externalSubject);

    public static readonly TimeSpan EmailRetry = TimeSpan.FromMinutes(5);
}
