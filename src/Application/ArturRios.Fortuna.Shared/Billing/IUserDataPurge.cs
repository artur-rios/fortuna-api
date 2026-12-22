namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     The deletion of a user's server data (FR-BL-16): every record the user owns goes, as account erasure removes
///     it, but the profile, its sign-in credentials, its subscription, its billing events and its audit subject stay,
///     so the user can still sign in and subscribe again. A connection still live is revoked and its Pluggy item
///     queued for deletion first. It runs in one transaction, and the stored files go only once it has committed.
/// </summary>
public interface IUserDataPurge
{
    /// <summary>Deletes the user's records, whatever their subscription.</summary>
    Task PurgeAsync(long userId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    ///     Deletes the records of a user whose subscription has ended and whose deletion date has passed, and records
    ///     the deletion on the subscription in the same transaction. False, deleting nothing, when the subscription is
    ///     live again, its deletion is not due, or it is already done.
    /// </summary>
    Task<bool> PurgeEndedAsync(long userId, DateTimeOffset now, CancellationToken cancellationToken);
}
