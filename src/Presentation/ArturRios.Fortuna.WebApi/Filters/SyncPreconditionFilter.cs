using System.Globalization;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Output;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;

namespace ArturRios.Fortuna.WebApi.Filters;

/// <summary>
///     Checks a write's <c>If-Match</c> (contract §2) before its action runs: with sync on, on a write whose route names
///     a record (a GUID <c>id</c>; <c>/api/transactions/{id}/tags/{tagId}</c> targets the transaction) and carries the
///     header,
///     <list type="bullet">
///         <item>a value that is not a quoted non-negative whole number is refused with 400;</item>
///         <item>
///             a record whose current version is greater than the base is refused with 412 <c>changed-since</c>, and
///             the action never runs;
///         </item>
///         <item>
///             otherwise the base becomes the request's <see cref="SyncRequest.Expected" />, so the journal checks it
///             again under the account's counter lock, where a write that lands in between is seen.
///         </item>
///     </list>
///     With sync off the header is ignored. Registered globally by <c>AddSyncProtocol</c>, ordered after the filters
///     the actions carry (<see cref="FilterOrder" />).
/// </summary>
public sealed class SyncPreconditionFilter(
    SyncOptions sync,
    ISyncRequestAccessor requests,
    ISyncVersionReader versions) : IAsyncActionFilter
{
    /// <summary>
    ///     The filter's order: after every filter an action carries (all at the default order, 0), so the billing gate's
    ///     402, 409 and 413 answer before a 412.
    /// </summary>
    public const int FilterOrder = 1000;

    /// <summary>The route value that names the record a write targets.</summary>
    public const string TargetRouteValue = "id";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!sync.Enabled ||
            !SyncRequestMiddleware.IsWrite(http.Request.Method) ||
            !http.Request.Headers.TryGetValue(HeaderNames.IfMatch, out var header) ||
            !TryTarget(context, out var target) ||
            requests.Current is not { } request)
        {
            await next();

            return;
        }

        if (!TryParseVersion(header.Count == 1 ? header[0] : null, out var baseVersion))
        {
            context.Result = new BadRequestObjectResult(DataOutput<object?>.New.WithError(SyncMessages.IfMatchMalformed));

            return;
        }

        var current = request.AccountId is { } account
            ? await versions.CurrentAsync(account, target, http.RequestAborted)
            : 0;
        if (current > baseVersion)
        {
            context.Result = SyncRefusalExceptionFilter.Result(
                StatusCodes.Status412PreconditionFailed, SyncRefusal.ChangedSince, SyncMessages.ChangedSince);

            return;
        }

        request.Expected = new SyncExpectation(target, baseVersion);
        await next();
    }

    /// <summary>A version as <c>If-Match</c> carries it: a non-negative whole number in quotes, <c>"42"</c>.</summary>
    public static bool TryParseVersion(string? value, out long version)
    {
        version = 0;
        var text = value?.Trim();

        return text is { Length: >= 3 } &&
               text[0] == '"' &&
               text[^1] == '"' &&
               text[1..^1].All(char.IsAsciiDigit) &&
               long.TryParse(text[1..^1], NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    private static bool TryTarget(ActionExecutingContext context, out Guid target)
    {
        target = Guid.Empty;

        return context.RouteData.Values.TryGetValue(TargetRouteValue, out var value) &&
               Guid.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out target);
    }
}
