using ArturRios.Fortuna.WebApi.Sync;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ArturRios.Fortuna.WebApi.OpenApi;

/// <summary>
///     Documents the local copy protocol's headers (contract §2) on the write routes that carry it
///     (<see cref="SyncWriteRoutes" />): the optional request headers and the headers a 2xx answer carries. The refusals
///     it can answer (400, 409, 412, 503) are listed by <see cref="ErrorResponseOperationFilter" /> with the rest.
/// </summary>
public sealed class SyncHeadersOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (!SyncWriteRoutes.Carries(context.ApiDescription))
        {
            return;
        }

        operation.Parameters ??= [];
        operation.Parameters.Add(Parameter(
            SyncHeaders.AssignedIds,
            new OpenApiSchema { Type = JsonSchemaType.String },
            "Ids the client gave the records this request creates, as a JSON object of role to GUID (for example " +
            "`{\"account\":\"<guid>\"}`); the server uses them instead of making its own. Honoured whatever " +
            "`FORTUNA_SYNC_ENABLED` says. A malformed value is refused as `invalid-assigned-ids` (400) and an id " +
            "already used as `id-taken` (409). An id a natural key answers with an existing server record comes back " +
            "in `Fortuna-Superseded`."));
        operation.Parameters.Add(Parameter(
            SyncHeaders.ReplayId,
            new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" },
            "Names this delivery of the request, so that sending it again after a lost answer applies it once: the " +
            "second delivery gets the first one's answer, with `Fortuna-Replayed: true`. Used only while " +
            "`FORTUNA_SYNC_ENABLED` is on, ignored otherwise; not a GUID is refused (400). While the first delivery " +
            "is still being applied the answer is 503 with `Retry-After`."));
        operation.Parameters.Add(Parameter(
            SyncHeaders.CopyCursor,
            new OpenApiSchema { Type = JsonSchemaType.String },
            "The copy's feed cursor. Required with `Fortuna-Replay-Id` while sync is on; a cursor of another " +
            "account is refused with 409 `copy-account-erased`."));
        if (SyncWriteRoutes.NamesRecord(context.ApiDescription))
        {
            operation.Parameters.Add(Parameter(
                "If-Match",
                new OpenApiSchema { Type = JsonSchemaType.String },
                "The record's version the client's change is based on, a non-negative whole number in quotes (for " +
                "example `\"42\"`; 0 for a record never journaled). The write is refused as `changed-since` (412) " +
                "when the record's current version is greater. Used only while `FORTUNA_SYNC_ENABLED` is on, " +
                "ignored otherwise; a malformed value is refused (400)."));
        }

        foreach (var (status, response) in operation.Responses ?? [])
        {
            if (!status.StartsWith('2') || response is not OpenApiResponse concrete)
            {
                continue;
            }

            var headers = concrete.Headers ?? new Dictionary<string, IOpenApiHeader>();
            headers[SyncHeaders.Versions] = Header(
                "Sent with `FORTUNA_SYNC_ENABLED` on: a JSON object `{\"versions\":{\"<id>\":<version>,...}," +
                "\"purged\":[\"<id>\",...],\"observed\":[\"<id>\",...]}` naming every synced record the request " +
                "changed with its new version, the ones it purged, and the current version of every server record " +
                "named in `Fortuna-Superseded` and of a create answered as already applied. `observed` lists the ids " +
                "whose version is reported although the request did not write them: read their bodies with " +
                "`GET /api/sync/records` and never take such a version without its body. " +
                "A write that changes more than 1,000 records names its range of the account's change feed instead, " +
                "`{\"range\":{\"after\":\"<cursor>\",\"through\":<sequence>}}`: read `GET /api/sync/changes` from " +
                "that cursor up to that sequence.");
            headers[SyncHeaders.Superseded] = Header(
                "A JSON object of the client's assigned id to the server's id, for each id a natural key (a " +
                "counterparty or tag name, a card's statement, the transfers category, a recurring occurrence) answered " +
                "with a record the server already had. Never capped.");
            headers[SyncHeaders.Replayed] = Header(
                "`true` when the answer is a stored one: the request carried a `Fortuna-Replay-Id` the server had " +
                "already applied, so nothing was done again.");
            concrete.Headers = headers;
        }
    }

    private static OpenApiParameter Parameter(string name, OpenApiSchema schema, string description) => new()
    {
        Name = name,
        In = ParameterLocation.Header,
        Required = false,
        Description = description,
        Schema = schema
    };

    private static OpenApiHeader Header(string description) => new()
    {
        Description = description,
        Schema = new OpenApiSchema { Type = JsonSchemaType.String }
    };
}
