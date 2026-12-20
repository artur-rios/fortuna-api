namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     The daily clean-up of the local copy server: deletion markers older than <see cref="SyncOptions.TombstoneDays" />
///     and receipts (with their id mappings) older than <see cref="SyncOptions.ReceiptDays" />. With sync off it does
///     nothing.
/// </summary>
public sealed class SyncCleanup(SyncOptions options, ISyncCleanupStore store)
{
    public async Task ExecuteAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        await store.RemoveTombstonesAsync(now.AddDays(-options.TombstoneDays), cancellationToken);
        await store.RemoveReceiptsAsync(now.AddDays(-options.ReceiptDays), cancellationToken);
    }
}
