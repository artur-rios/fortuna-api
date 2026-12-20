using ArturRios.Fortuna.Query.Handlers;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     <c>GET /api/sync/records?ids=</c> must fit Kestrel's default request line with its most ids, or the server refuses
///     the request before the API reads it (TestServer enforces no such limit, so the functional tests cannot tell).
/// </summary>
public sealed class SyncRecordsRequestLineTests
{
    // A GUID (36 characters) and its separating comma, percent-encoded at worst ("%2C"): 39 characters.
    private const int CharactersPerId = 39;

    [UnitFact]
    public void GivenTheMostIds_WhenRequestLineWritten_ThenItFitsKestrelsDefaultLimit()
    {
        const string overhead = "GET /api/sync/records?ids= HTTP/1.1";

        var length = GetSyncRecordsQueryHandler.MaximumIds * CharactersPerId + overhead.Length;

        Assert.True(
            length <= new KestrelServerLimits().MaxRequestLineSize,
            $"{GetSyncRecordsQueryHandler.MaximumIds} ids make a request line of {length} characters.");
    }
}
