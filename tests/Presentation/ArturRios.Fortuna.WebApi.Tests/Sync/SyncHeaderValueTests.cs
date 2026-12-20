using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>What <see cref="SyncHeaders.Apply" /> writes on an answer, for each status and setting.</summary>
public sealed class SyncHeaderValueTests
{
    private static readonly SyncOptions On =
        new(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays);

    private static readonly Guid Written = Guid.Parse("0B7C5A2E-6F1D-4C3A-9E8B-1D2C3B4A5F60");
    private static readonly Guid Removed = Guid.Parse("7E9A1C3B-2D4F-4A6B-8C0D-E1F2A3B4C5D6");
    private static readonly Guid Device = Guid.Parse("11111111-2222-3333-4444-55555555AAAA");
    private static readonly Guid Server = Guid.Parse("66666666-7777-8888-9999-00000000BBBB");

    [UnitFact]
    public void GivenSuccessWithSyncOn_WhenApplied_ThenVersionsNamesEveryChangeInLowercase()
    {
        var response = Response(StatusCodes.Status201Created);

        SyncHeaders.Apply(response, Request(), On);

        Assert.Equal(
            "{\"versions\":{\"0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60\":5},\"purged\":[\"7e9a1c3b-2d4f-4a6b-8c0d-e1f2a3b4c5d6\"],\"observed\":[]}",
            response.Headers[SyncHeaders.Versions].ToString());
        Assert.False(response.Headers.ContainsKey(SyncHeaders.Superseded));
    }

    [UnitFact]
    public void GivenSuccessThatChangedNothing_WhenApplied_ThenEmptyVersions()
    {
        var response = Response(StatusCodes.Status200OK);

        SyncHeaders.Apply(response, new SyncRequest(), On);

        Assert.Equal("{\"versions\":{},\"purged\":[],\"observed\":[]}", response.Headers[SyncHeaders.Versions].ToString());
    }

    [UnitFact]
    public void GivenRecordObservedWithoutBeingWritten_WhenApplied_ThenVersionsNamesItAsObserved()
    {
        var response = Response(StatusCodes.Status201Created);
        var request = Request();
        request.Observed(Server, 3);
        request.Observed(Written, 4);

        SyncHeaders.Apply(response, request, On);

        Assert.Equal(
            "{\"versions\":{\"0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60\":5,\"66666666-7777-8888-9999-00000000bbbb\":3}," +
            "\"purged\":[\"7e9a1c3b-2d4f-4a6b-8c0d-e1f2a3b4c5d6\"],\"observed\":[\"66666666-7777-8888-9999-00000000bbbb\"]}",
            response.Headers[SyncHeaders.Versions].ToString());
    }

    [UnitFact]
    public void GivenSupersededRole_WhenApplied_ThenSupersededMapsDeviceIdToServerIdWhateverTheSetting()
    {
        foreach (var syncEnabled in new[] { true, false })
        {
            var response = Response(StatusCodes.Status201Created);
            var request = Request();
            Assert.True(AssignedIds.TryParse($$"""{"counterparty:ACME":"{{Device:D}}"}""", out var ids));
            ids.Supersede("counterparty:ACME", Server);
            request.AssignedIds = ids;

            SyncHeaders.Apply(response, request, syncEnabled ? On : SyncOptions.Disabled);

            Assert.Equal(
                "{\"11111111-2222-3333-4444-55555555aaaa\":\"66666666-7777-8888-9999-00000000bbbb\"}",
                response.Headers[SyncHeaders.Superseded].ToString());
            Assert.Equal(syncEnabled, response.Headers.ContainsKey(SyncHeaders.Versions));
        }
    }

    [UnitTheory]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status409Conflict)]
    [InlineData(StatusCodes.Status412PreconditionFailed)]
    [InlineData(StatusCodes.Status500InternalServerError)]
    [InlineData(StatusCodes.Status304NotModified)]
    public void GivenAnswerOtherThanSuccess_WhenApplied_ThenNoHeader(int status)
    {
        var response = Response(status);
        var request = Request();
        Assert.True(AssignedIds.TryParse($$"""{"id":"{{Device:D}}"}""", out var ids));
        ids.Supersede(SyncRoles.Id, Server);
        request.AssignedIds = ids;

        SyncHeaders.Apply(response, request, On);

        Assert.False(response.Headers.ContainsKey(SyncHeaders.Versions));
        Assert.False(response.Headers.ContainsKey(SyncHeaders.Superseded));
    }

    [UnitFact]
    public void GivenAppliedTwice_WhenRead_ThenOneValueOfTheLatestState()
    {
        var response = Response(StatusCodes.Status200OK);
        var request = Request();

        SyncHeaders.Apply(response, request, On);
        request.Recorded(Written, 9, SyncChangeKind.Upsert);
        SyncHeaders.Apply(response, request, On);

        var value = Assert.Single(response.Headers[SyncHeaders.Versions].ToArray());
        Assert.Contains("\"0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60\":9", value, StringComparison.Ordinal);
    }

    [UnitFact]
    public void GivenMoreRecordsThanTheLimit_WhenApplied_ThenVersionsNamesTheRequestsJournalRange()
    {
        var response = Response(StatusCodes.Status200OK);
        var request = Request();
        request.Recorded(Guid.NewGuid(), 7, SyncChangeKind.Upsert);
        request.Sequenced(5, 7);
        request.AccountId = Device;
        request.RangeRateSequence = 9;
        Assert.True(AssignedIds.TryParse($$"""{"counterparty:ACME":"{{Device:D}}"}""", out var ids));
        ids.Supersede("counterparty:ACME", Server);
        request.AssignedIds = ids;

        SyncHeaders.Apply(response, request, On with { VersionsHeaderLimit = 2 });

        Assert.Equal(
            $"{{\"range\":{{\"after\":\"{new SyncCursor(Device, 4, 9).Encode()}\",\"through\":7}}}}",
            response.Headers[SyncHeaders.Versions].ToString());
        Assert.Equal(
            "{\"11111111-2222-3333-4444-55555555aaaa\":\"66666666-7777-8888-9999-00000000bbbb\"}",
            response.Headers[SyncHeaders.Superseded].ToString());
    }

    [UnitFact]
    public void GivenMoreRecordsThanTheLimitOverABrokenRange_WhenApplied_ThenVersionsListsThem()
    {
        // R36: batches with a gap between them (a request that committed twice) may span another writer's rows.
        var response = Response(StatusCodes.Status200OK);
        var request = Request();
        request.Sequenced(5, 6);
        request.Sequenced(9, 9);
        request.AccountId = Device;

        SyncHeaders.Apply(response, request, On with { VersionsHeaderLimit = 1 });

        Assert.StartsWith("{\"versions\":", response.Headers[SyncHeaders.Versions].ToString(), StringComparison.Ordinal);
    }

    [UnitFact]
    public void GivenRangeWithoutAPreparedRateSequence_WhenApplied_ThenRefusedRatherThanWritingRateZero()
    {
        // PrepareAsync reads the rate sequence the range's cursor carries; without it the cursor would say 0.
        var response = Response(StatusCodes.Status200OK);
        var request = Request();
        request.Recorded(Guid.NewGuid(), 7, SyncChangeKind.Upsert);
        request.Sequenced(5, 7);
        request.AccountId = Device;

        var refused = Assert.Throws<InvalidOperationException>(() =>
            SyncHeaders.Apply(response, request, On with { VersionsHeaderLimit = 2 }));

        Assert.Contains(nameof(SyncHeaders.PrepareAsync), refused.Message, StringComparison.Ordinal);
        Assert.False(response.Headers.ContainsKey(SyncHeaders.Versions));
    }

    [UnitFact]
    public void GivenReplayedAnswer_WhenApplied_ThenItsStoredHeadersStand()
    {
        // A receipt's or the crash rule's answer carries the headers it was given, not this request's (empty) state.
        var response = Response(StatusCodes.Status201Created);
        response.Headers[SyncHeaders.Versions] = "{\"range\":{\"after\":\"stored\",\"through\":9}}";
        response.Headers[SyncHeaders.Superseded] = "{\"stored\":\"mapping\"}";
        var request = new SyncRequest { Replayed = true };

        SyncHeaders.Apply(response, request, On);

        Assert.Equal("{\"range\":{\"after\":\"stored\",\"through\":9}}", response.Headers[SyncHeaders.Versions].ToString());
        Assert.Equal("{\"stored\":\"mapping\"}", response.Headers[SyncHeaders.Superseded].ToString());
    }

    [UnitFact]
    public void GivenMoreRecordsThanTheLimitButNoAccount_WhenApplied_ThenVersionsListsThem()
    {
        var response = Response(StatusCodes.Status200OK);
        var request = Request();
        request.Sequenced(5, 6);

        SyncHeaders.Apply(response, request, On with { VersionsHeaderLimit = 1 });

        Assert.StartsWith("{\"versions\":", response.Headers[SyncHeaders.Versions].ToString(), StringComparison.Ordinal);
    }

    [UnitFact]
    public void GivenAsManyRecordsAsTheLimit_WhenApplied_ThenVersionsListsThem()
    {
        var response = Response(StatusCodes.Status200OK);
        var request = Request();
        request.Sequenced(5, 6);

        SyncHeaders.Apply(response, request, On with { VersionsHeaderLimit = 2 });

        Assert.Equal(
            "{\"versions\":{\"0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60\":5},\"purged\":[\"7e9a1c3b-2d4f-4a6b-8c0d-e1f2a3b4c5d6\"],\"observed\":[]}",
            response.Headers[SyncHeaders.Versions].ToString());
    }

    [UnitFact]
    public void GivenTheDefaultLimit_WhenRead_ThenAThousandRecords()
    {
        Assert.Equal(1000, On.VersionsHeaderLimit);
        Assert.Equal(1000, SyncOptions.Disabled.VersionsHeaderLimit);
    }

    private static SyncRequest Request()
    {
        var request = new SyncRequest();
        request.Recorded(Written, 5, SyncChangeKind.Upsert);
        request.Recorded(Removed, 6, SyncChangeKind.Purge);

        return request;
    }

    private static HttpResponse Response(int status)
    {
        var context = new DefaultHttpContext();
        context.Response.StatusCode = status;

        return context.Response;
    }
}
