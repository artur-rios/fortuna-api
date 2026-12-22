using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Fortuna.WebApi.Sync;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Fortuna.WebApi.Filters;

/// <summary>
///     Refuses, before its action runs, a write whose assigned ids (<c>Fortuna-Assigned-Ids</c>) another record holds:
///     another account's, or a record of the actor's account other than the route's own id
///     (<see cref="IAssignedIdChecker" />), with 409 <c>id-taken</c> through the one refusal body, which names no record.
///     The route's own id held by the account is a repeat of the create: its store answers it. Works whatever the sync
///     setting (FR-SY-10). Registered globally by <c>AddSyncProtocol</c>, ordered after the filters the actions carry
///     and before <see cref="SyncPreconditionFilter" /> (<see cref="FilterOrder" />); it runs after every middleware,
///     so a repeat answered by a replay receipt never reaches it.
/// </summary>
public sealed class SyncAssignedIdsFilter(
    ISyncRequestAccessor requests,
    ICurrentProfileResolver profiles,
    IAssignedIdChecker checker) : IAsyncActionFilter
{
    /// <summary>
    ///     The filter's order: after every filter an action carries (all at the default order, 0), so the billing gate's
    ///     402, 409 and 413 answer first; before <see cref="SyncPreconditionFilter.FilterOrder" />, since a taken id
    ///     refuses the write whatever its target's version, while a 412 would only send the device to rebase it and
    ///     meet this 409 then.
    /// </summary>
    public const int FilterOrder = 900;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!SyncRequestMiddleware.IsWrite(http.Request.Method) ||
            requests.Current is not { AssignedIds: { All.Count: > 0 } ids } request ||
            (request.AccountId ?? (await profiles.ResolveAsync())?.Id) is not { } account)
        {
            await next();

            return;
        }

        if (await checker.IsTakenAsync(account, ids, http.RequestAborted))
        {
            context.Result = SyncRefusalExceptionFilter.IdTaken();

            return;
        }

        await next();
    }
}
