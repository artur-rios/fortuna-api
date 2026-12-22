using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Shared.Tests.Sync;

public sealed class SyncCleanupTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-20T03:30:00Z");

    [UnitFact]
    public async Task GivenSyncOn_WhenRun_ThenCutoffsAre180And90DaysBack()
    {
        var store = new RecordingStore();
        var cleanup = new SyncCleanup(
            new SyncOptions(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays), store);

        await cleanup.ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal([Now.AddDays(-180)], store.TombstoneCutoffs);
        Assert.Equal([Now.AddDays(-90)], store.ReceiptCutoffs);
    }

    [UnitFact]
    public async Task GivenCustomDays_WhenRun_ThenCutoffsFollowThem()
    {
        var store = new RecordingStore();

        await new SyncCleanup(new SyncOptions(true, 7, 3), store).ExecuteAsync(Now, CancellationToken.None);

        Assert.Equal([Now.AddDays(-7)], store.TombstoneCutoffs);
        Assert.Equal([Now.AddDays(-3)], store.ReceiptCutoffs);
    }

    [UnitFact]
    public async Task GivenSyncOff_WhenRun_ThenStoreNotCalled()
    {
        var store = new RecordingStore();

        await new SyncCleanup(SyncOptions.Disabled, store).ExecuteAsync(Now, CancellationToken.None);

        Assert.Empty(store.TombstoneCutoffs);
        Assert.Empty(store.ReceiptCutoffs);
    }

    private sealed class RecordingStore : ISyncCleanupStore
    {
        public List<DateTimeOffset> TombstoneCutoffs { get; } = [];
        public List<DateTimeOffset> ReceiptCutoffs { get; } = [];

        public Task<int> RemoveTombstonesAsync(DateTimeOffset changedBefore, CancellationToken cancellationToken)
        {
            TombstoneCutoffs.Add(changedBefore);

            return Task.FromResult(0);
        }

        public Task<int> RemoveReceiptsAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken)
        {
            ReceiptCutoffs.Add(createdBefore);

            return Task.FromResult(0);
        }
    }
}
