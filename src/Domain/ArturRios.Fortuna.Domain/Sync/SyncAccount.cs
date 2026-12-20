namespace ArturRios.Fortuna.Domain.Sync;

/// <summary>
///     An account's journal counter and the lock row of its writes. The row with no user is the exchange-rate
///     counter.
/// </summary>
public sealed class SyncAccount
{
    private SyncAccount()
    {
    }

    public SyncAccount(long userId)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        UserId = userId;
    }

    public long Id { get; private set; }
    public long? UserId { get; private set; }

    /// <summary>The last sequence handed out.</summary>
    public long LastSequence { get; private set; }

    /// <summary>The highest sequence of a tombstone already removed; a cursor below it has expired.</summary>
    public long RemovedThrough { get; private set; }
}
