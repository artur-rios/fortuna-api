namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>What the daily clean-up removes: expired deletion markers, and receipts with their id mappings.</summary>
public interface ISyncCleanupStore
{
    /// <summary>
    ///     Removes every account's purge rows changed before <paramref name="changedBefore" />, each account in a
    ///     transaction of its own that holds its counter lock and raises its <c>removed_through</c> to the largest
    ///     sequence removed (the exchange rates' counter, with no user, included). One account failing is logged and
    ///     does not stop the others. Returns the rows removed.
    /// </summary>
    Task<int> RemoveTombstonesAsync(DateTimeOffset changedBefore, CancellationToken cancellationToken);

    /// <summary>
    ///     Removes the replay receipts (answered or abandoned claims alike) and the superseded mappings created before
    ///     <paramref name="createdBefore" />: a mapping lives as long as its receipt. Returns the rows removed.
    /// </summary>
    Task<int> RemoveReceiptsAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken);
}
