using System.Text.Json;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     The sync protocol's part of docs/openapi/fortuna.json (contract §2 and §3): the headers and answers sit on the
///     write routes the core also answers and nowhere else, and the sync routes name their refusal codes.
/// </summary>
public sealed class SyncOpenApiTests
{
    private static readonly string[] SyncRequestHeaders =
        ["Fortuna-Assigned-Ids", "Fortuna-Replay-Id", "Fortuna-Copy-Cursor"];
    private static readonly string[] SyncResponseHeaders =
        ["Fortuna-Versions", "Fortuna-Superseded", "Fortuna-Replayed"];

    [UnitFact]
    public void GivenDocument_WhenRead_ThenEveryReplayableWriteDocumentsTheSyncHeaders()
    {
        var replayable = CoreWriteRoutes.Replayable();
        using var contract = CommittedOpenApiDocument.Load();
        var carrying = 0;

        foreach (var (key, operation) in Operations(contract))
        {
            var requestHeaders = RequestHeaders(operation);
            var responseHeaders = operation.GetProperty("responses").EnumerateObject()
                .Where(response => response.Name.StartsWith('2'))
                .SelectMany(response => HeaderNames(response.Value))
                .ToHashSet();
            var path = key[(key.IndexOf(' ') + 1)..];

            if (!replayable.Contains(key))
            {
                Assert.True(!requestHeaders.Overlaps(SyncRequestHeaders.Append("If-Match")) &&
                            !responseHeaders.Overlaps(SyncResponseHeaders),
                    $"{key} is not a write the core answers but documents sync headers.");

                continue;
            }

            carrying++;
            Assert.True(SyncRequestHeaders.All(requestHeaders.Contains), $"{key} lacks a sync request header.");
            Assert.Equal(path.Contains("{id}", StringComparison.Ordinal), requestHeaders.Contains("If-Match"));
            Assert.True(operation.GetProperty("responses").EnumerateObject().Where(r => r.Name.StartsWith('2'))
                .All(response => SyncResponseHeaders.All(HeaderNames(response.Value).Contains)),
                $"{key} lacks a sync header on a 2xx.");

            var responses = operation.GetProperty("responses");
            foreach (var status in new[] { "400", "409" })
            {
                Assert.EndsWith("/SyncRefusalDataOutput", Schema(responses, status), StringComparison.Ordinal);
            }

            Assert.Equal(
                path.Contains("{id}", StringComparison.Ordinal),
                responses.TryGetProperty("412", out var precondition));
            if (precondition.ValueKind != JsonValueKind.Undefined)
            {
                Assert.EndsWith("/SyncRefusalDataOutput", Schema(responses, "412"), StringComparison.Ordinal);
                Assert.Contains("changed-since", Description(responses, "412"), StringComparison.Ordinal);
            }

            Assert.Contains("invalid-assigned-ids", Description(responses, "400"), StringComparison.Ordinal);
            Assert.Contains("id-taken", Description(responses, "409"), StringComparison.Ordinal);
            Assert.Contains("ReplayInProgress", Description(responses, "503"), StringComparison.Ordinal);
            Assert.Contains("Retry-After", HeaderNames(responses.GetProperty("503")));
        }

        Assert.True(carrying > 30, $"Only {carrying} write routes carry the sync headers.");
    }

    [UnitFact]
    public void GivenCoreRoutes_WhenDerived_ThenTheServerOnlyWritesAreLeftOut()
    {
        var replayable = CoreWriteRoutes.Replayable();

        Assert.Contains("POST /api/transactions", replayable);
        Assert.Contains("PUT /api/accounts/{id}", replayable);
        Assert.DoesNotContain("POST /api/exchange-rates", replayable);
        Assert.DoesNotContain("POST /api/exports", replayable);
        Assert.DoesNotContain("POST /api/reports/table", replayable);
        Assert.DoesNotContain("POST /api/me/data-export", replayable);
        Assert.DoesNotContain("POST /api/me/data-import", replayable);
        Assert.DoesNotContain("POST /api/transactions/{id}/reconcile", replayable);
        Assert.DoesNotContain("POST /api/billing/{provider}/webhook", replayable);
    }

    [UnitFact]
    public void GivenDocument_WhenRead_ThenSyncRoutesDocument400And404And410()
    {
        using var contract = CommittedOpenApiDocument.Load();
        var changes = Operation(contract, "/api/sync/changes").GetProperty("responses");
        var records = Operation(contract, "/api/sync/records").GetProperty("responses");

        foreach (var responses in new[] { changes, records })
        {
            Assert.True(responses.TryGetProperty("402", out _));
            Assert.True(responses.TryGetProperty("404", out _));
            Assert.EndsWith("/SyncRefusalDataOutput", Schema(responses, "400"), StringComparison.Ordinal);
            Assert.Contains("invalid-cursor", Description(responses, "400"), StringComparison.Ordinal);
        }

        Assert.EndsWith("/SyncRefusalDataOutput", Schema(changes, "410"), StringComparison.Ordinal);
        Assert.Contains("cursor-expired", Description(changes, "410"), StringComparison.Ordinal);
        Assert.False(records.TryGetProperty("410", out _));
    }

    [UnitFact]
    public void GivenDocument_WhenRead_ThenTheSyncRoutesDescribeTheirLimitsAndTheVersionsRange()
    {
        using var contract = CommittedOpenApiDocument.Load();
        var description = contract.RootElement.GetProperty("info").GetProperty("description").GetString();

        Assert.Contains("up to 200 ids", description, StringComparison.Ordinal);
        Assert.Contains("\"range\"", description, StringComparison.Ordinal);
        Assert.Contains("1,000", description, StringComparison.Ordinal);
    }

    private static IEnumerable<KeyValuePair<string, JsonElement>> Operations(JsonDocument contract) =>
        contract.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject()
                .Where(operation => operation.Name is "post" or "put" or "patch" or "delete")
                .Select(operation =>
                    KeyValuePair.Create($"{operation.Name.ToUpperInvariant()} {path.Name}", operation.Value)));

    private static JsonElement Operation(JsonDocument contract, string path) =>
        contract.RootElement.GetProperty("paths").GetProperty(path).GetProperty("get");

    private static HashSet<string> RequestHeaders(JsonElement operation) =>
        operation.TryGetProperty("parameters", out var parameters)
            ? parameters.EnumerateArray().Where(parameter => parameter.GetProperty("in").GetString() == "header")
                .Select(parameter => parameter.GetProperty("name").GetString()!).ToHashSet()
            : [];

    private static IEnumerable<string> HeaderNames(JsonElement response) =>
        response.TryGetProperty("headers", out var headers) ? headers.EnumerateObject().Select(h => h.Name) : [];

    private static string Description(JsonElement responses, string status) =>
        responses.GetProperty(status).GetProperty("description").GetString()!;

    private static string Schema(JsonElement responses, string status) =>
        responses.GetProperty(status).GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("$ref").GetString()!;
}
