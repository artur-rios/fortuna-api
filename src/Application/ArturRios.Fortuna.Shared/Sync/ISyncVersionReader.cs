namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>Reads a record's version: the sequence of its row in its account's sync journal.</summary>
public interface ISyncVersionReader
{
    /// <summary>
    ///     The current version of the record <paramref name="publicId" /> in the account whose profile has the public id
    ///     <paramref name="accountId" />; 0 when the record has no journal row (never journaled, or another account's).
    /// </summary>
    Task<long> CurrentAsync(Guid accountId, Guid publicId, CancellationToken cancellationToken);
}
