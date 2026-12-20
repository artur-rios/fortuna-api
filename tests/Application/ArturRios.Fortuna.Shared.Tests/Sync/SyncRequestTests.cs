using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Shared.Tests.Sync;

public sealed class SyncRequestTests
{
    [UnitFact]
    public void GivenRecordWrittenTwice_WhenRecorded_ThenLatestSequenceWins()
    {
        var request = new SyncRequest();
        var id = Guid.NewGuid();

        request.Recorded(id, 3, SyncChangeKind.Upsert);
        request.Recorded(id, 5, SyncChangeKind.Upsert);

        Assert.Equal(5, request.Versions[id]);
        Assert.Empty(request.Purged);
    }

    [UnitFact]
    public void GivenRecordPurged_WhenRecorded_ThenRemovedFromVersionsAndListedOnce()
    {
        var request = new SyncRequest();
        var id = Guid.NewGuid();

        request.Recorded(id, 3, SyncChangeKind.Upsert);
        request.Recorded(id, 4, SyncChangeKind.Purge);
        request.Recorded(id, 4, SyncChangeKind.Purge);

        Assert.False(request.Versions.ContainsKey(id));
        Assert.Equal([id], request.Purged);
    }

    [UnitFact]
    public void GivenAttemptRecorded_WhenNextAttemptBegins_ThenVersionsPurgedAndVerificationCleared()
    {
        var request = new SyncRequest
        {
            Expected = new SyncExpectation(Guid.NewGuid(), 2),
            ExpectationVerified = true
        };
        request.Recorded(Guid.NewGuid(), 1, SyncChangeKind.Upsert);
        request.Recorded(Guid.NewGuid(), 2, SyncChangeKind.Purge);

        request.BeginAttempt();

        Assert.Empty(request.Versions);
        Assert.Empty(request.Purged);
        Assert.False(request.ExpectationVerified);
        Assert.NotNull(request.Expected);
    }

    [UnitFact]
    public async Task GivenNestedScopes_WhenLeft_ThenOuterAccountRestoredAndFlowsAcrossAwaits()
    {
        Assert.Null(SyncAccountScope.Current);
        var account = Guid.NewGuid();

        using (SyncAccountScope.Enter(account))
        {
            await Task.Yield();
            Assert.Equal(account, SyncAccountScope.Current?.AccountId);
            using (SyncAccountScope.Enter(42L))
            {
                Assert.Equal(42L, SyncAccountScope.Current?.UserId);
                Assert.Null(SyncAccountScope.Current?.AccountId);
            }

            Assert.Equal(account, SyncAccountScope.Current?.AccountId);
        }

        Assert.Null(SyncAccountScope.Current);
    }
}
