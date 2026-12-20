namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>Stores a request's superseded mappings under its replay id (contract §2, <c>sync_superseded</c>).</summary>
public interface ISyncSupersededStore
{
    /// <summary>
    ///     Stores, in a transaction of their own, the current request's mappings no write of it stored (a request that
    ///     supersedes without writing); nothing without a replay id or when every mapping is stored.
    /// </summary>
    Task StoreUnstoredAsync(CancellationToken cancellationToken);
}
