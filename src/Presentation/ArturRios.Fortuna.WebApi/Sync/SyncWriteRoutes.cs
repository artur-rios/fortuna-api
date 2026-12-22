using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace ArturRios.Fortuna.WebApi.Sync;

/// <summary>
///     The write routes the local copy protocol's headers and refusals belong to (ruling R2): the ones a local copy's
///     outbox can hold. That is every write the core also answers (<see cref="RetriedOnDeadlockAttribute" />, which
///     <c>DeadlockRetryRouteTests</c> checks against the core's exclusions in native/fortuna-core/build.rs) but the ones
///     contract §4 leaves to the server (a core answers 409 <c>replica-server-only</c>) and the reads the core never captures.
///     <c>SyncOpenApiTests</c> derives the same set from build.rs and compares it with the OpenAPI document.
/// </summary>
public static class SyncWriteRoutes
{
    private static readonly string[] Methods = ["POST", "PUT", "PATCH", "DELETE"];

    // Contract §4's list of what a local copy leaves to the server: whole areas by prefix, and single routes.
    private static readonly string[] ServerOnlyPrefixes =
        ["/api/imports", "/api/import-jobs", "/api/local-accounts", "/api/me/erasure"];

    private static readonly string[] ServerOnlyRoutes =
        ["POST /api/exchange-rates", "POST /api/me/data-import"];

    // Core reads sent as POST: the core answers them but never captures them in the outbox (the core plan's
    // `captured()`), so they are never replayed and carry no sync headers (ruling R34).
    private static readonly string[] CoreReadsNeverReplayed =
    [
        "POST /api/exchange-rates/convert", "POST /api/exports", "POST /api/reports/table", "POST /api/me/data-export"
    ];

    public static bool Carries(ApiDescription api) =>
        api.HttpMethod is { } method &&
        Methods.Contains(method, StringComparer.OrdinalIgnoreCase) &&
        api.ActionDescriptor.EndpointMetadata.OfType<RetriedOnDeadlockAttribute>().Any() &&
        !ServerOnly(method.ToUpperInvariant(), "/" + (api.RelativePath ?? string.Empty).TrimStart('/'));

    /// <summary>Whether the route's path has the record's id in it, so a write can name the version it is based on.</summary>
    public static bool NamesRecord(ApiDescription api) =>
        (api.RelativePath ?? string.Empty).Contains("{id}", StringComparison.Ordinal);

    private static bool ServerOnly(string method, string path) =>
        ServerOnlyPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal)) ||
        ServerOnlyRoutes.Contains($"{method} {path}", StringComparer.Ordinal) ||
        CoreReadsNeverReplayed.Contains($"{method} {path}", StringComparer.Ordinal) ||
        path.EndsWith("/reconcile", StringComparison.Ordinal);
}
