using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Shared.Sync;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>Stores through the journal's writer, which knows which mappings a committed write already stored.</summary>
public sealed class EfSyncSupersededStore(AppDbContext context, SyncJournalWriter journal) : ISyncSupersededStore
{
    public Task StoreUnstoredAsync(CancellationToken cancellationToken) =>
        journal.StoreUnstoredSupersededAsync(context, cancellationToken);
}
