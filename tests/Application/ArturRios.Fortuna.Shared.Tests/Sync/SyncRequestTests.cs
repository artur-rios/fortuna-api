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
    public void GivenRecordNotWritten_WhenObserved_ThenItsVersionIsNamed()
    {
        var request = new SyncRequest();
        var id = Guid.NewGuid();

        request.Observed(id, 7);

        Assert.Equal(7, request.Versions[id]);
        Assert.Null(request.Range);
    }

    [UnitFact]
    public void GivenRecordedVersion_WhenObservedHigherOrLower_ThenTheLargerIsKept()
    {
        var request = new SyncRequest();
        var lower = Guid.NewGuid();
        var higher = Guid.NewGuid();
        request.Recorded(lower, 9, SyncChangeKind.Upsert);
        request.Recorded(higher, 3, SyncChangeKind.Upsert);

        request.Observed(lower, 4);
        request.Observed(higher, 8);

        Assert.Equal(9, request.Versions[lower]);
        Assert.Equal(8, request.Versions[higher]);
    }

    [UnitFact]
    public void GivenRecordsObservedOnly_WhenRead_ThenListedAsObservedInTheOrderObserved()
    {
        var request = new SyncRequest();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        request.Observed(first, 7);
        request.Observed(second, 2);
        request.Observed(first, 8);

        Assert.Equal([first, second], request.ObservedIds);
    }

    [UnitTheory]
    [InlineData(true, SyncChangeKind.Upsert)]
    [InlineData(false, SyncChangeKind.Upsert)]
    [InlineData(true, SyncChangeKind.Purge)]
    [InlineData(false, SyncChangeKind.Purge)]
    public void GivenRecordObservedAndWritten_WhenRead_ThenNotObserved(bool observedFirst, SyncChangeKind kind)
    {
        // R35: a record the request wrote comes with its body in the device's own outbox entry, in either order.
        var request = new SyncRequest();
        var id = Guid.NewGuid();

        if (observedFirst)
        {
            request.Observed(id, 3);
            request.Recorded(id, 5, kind);
        }
        else
        {
            request.Recorded(id, 5, kind);
            request.Observed(id, 3);
        }

        Assert.Empty(request.ObservedIds);
    }

    [UnitFact]
    public void GivenAttemptObserved_WhenNextAttemptBegins_ThenNothingObserved()
    {
        var request = new SyncRequest();
        request.Observed(Guid.NewGuid(), 4);

        request.BeginAttempt();

        Assert.Empty(request.ObservedIds);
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
    public void GivenBatchesSequenced_WhenRead_ThenRangeFromBeforeTheFirstThroughTheLast()
    {
        var request = new SyncRequest();
        Assert.Null(request.Range);

        request.Sequenced(8, 10);
        request.Sequenced(11, 11);

        Assert.Equal(new SyncRange(7, 11), request.Range);
    }

    [UnitFact]
    public void GivenContiguousBatches_WhenSequenced_ThenRangeUnbroken()
    {
        var request = new SyncRequest();

        request.Sequenced(8, 10);
        request.Sequenced(11, 11);

        Assert.False(request.RangeBroken);
    }

    [UnitFact]
    public void GivenBatchAfterAGap_WhenSequenced_ThenRangeBroken()
    {
        // A request that commits twice releases the account's counter between its commits: another writer's rows can
        // fall between its batches, and the range would name them.
        var request = new SyncRequest();

        request.Sequenced(8, 10);
        request.Sequenced(12, 12);

        Assert.True(request.RangeBroken);
        Assert.Equal(new SyncRange(7, 12), request.Range);
    }

    [UnitFact]
    public void GivenBrokenRange_WhenNextAttemptBegins_ThenUnbrokenAgain()
    {
        var request = new SyncRequest();
        request.Sequenced(3, 4);
        request.Sequenced(9, 9);

        request.BeginAttempt();
        request.Sequenced(10, 10);

        Assert.False(request.RangeBroken);
    }

    [UnitFact]
    public void GivenAttemptSequenced_WhenNextAttemptBegins_ThenRangeForgotten()
    {
        var request = new SyncRequest();
        request.Sequenced(3, 4);

        request.BeginAttempt();
        request.Sequenced(3, 3);

        Assert.Equal(new SyncRange(2, 3), request.Range);
    }

    [UnitFact]
    public void GivenAttemptSuperseded_WhenNextAttemptBegins_ThenMappingsForgottenAndAssignedIdsKept()
    {
        var device = Guid.NewGuid();
        Assert.True(AssignedIds.TryParse($$"""{"counterparty:ACME":"{{device:D}}"}""", out var ids));
        var request = new SyncRequest { AssignedIds = ids };
        ids.Supersede("counterparty:ACME", Guid.NewGuid());

        request.BeginAttempt();

        Assert.Empty(request.AssignedIds.Superseded);
        Assert.Equal(device, request.AssignedIds.For("counterparty:ACME"));
    }

    [UnitFact]
    public void GivenMappingsStored_WhenNextAttemptBegins_ThenNoneCountsAsStored()
    {
        var device = Guid.NewGuid();
        var request = new SyncRequest();
        request.SupersededStored([device]);
        Assert.Contains(device, request.StoredSuperseded);

        request.BeginAttempt();

        Assert.Empty(request.StoredSuperseded);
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
