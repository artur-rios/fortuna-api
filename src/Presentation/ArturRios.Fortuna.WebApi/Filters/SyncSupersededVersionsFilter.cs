using ArturRios.Fortuna.Shared.Sync;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace ArturRios.Fortuna.WebApi.Filters;

/// <summary>
///     With sync on, before a write's 2xx answer starts:
///     <list type="bullet">
///         <item>
///             names in <c>Fortuna-Versions</c> (contract §2) the records the answer reports without the request having
///             changed them, at their current version: every server id of <c>Fortuna-Superseded</c> (a natural key's
///             record, FR-SY-13) and every assigned id the account already held, a create sent again
///             (<see cref="AssignedIds.Repeated" />). One read each, through <see cref="ISyncVersionReader" />, and none
///             for an id the request already wrote or observed (a store's <c>SupersedeAsync</c>, a create answered as
///             applied). Each is observed (<see cref="SyncRequest.ObservedIds" />, R35): the device reads its body;
///         </item>
///         <item>
///             stores, under the replay id, the mappings no write of the request stored, a request that superseded
///             without writing (<see cref="ISyncSupersededStore" />).
///         </item>
///     </list>
///     Answers nothing of its own; registered globally by <c>AddSyncProtocol</c>.
/// </summary>
public sealed class SyncSupersededVersionsFilter(
    SyncOptions sync,
    ISyncRequestAccessor requests,
    ISyncVersionReader versions,
    ISyncSupersededStore superseded) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (sync.Enabled &&
            requests.Current is { AccountId: { } account } request &&
            IsSuccess(context))
        {
            var aborted = context.HttpContext.RequestAborted;
            foreach (var id in Unversioned(request))
            {
                request.Observed(id, await versions.CurrentAsync(account, id, aborted));
            }

            await superseded.StoreUnstoredAsync(aborted);
        }

        await next();
    }

    /// <summary>The ids the answer names without a version yet: superseding records, then held ids of a repeat.</summary>
    internal static IEnumerable<Guid> Unversioned(SyncRequest request) =>
        request.AssignedIds.Superseded.Values
            .Concat(request.AssignedIds.Repeated)
            .Distinct()
            .Where(id => !request.Wrote(id))
            .ToArray();

    private static bool IsSuccess(ResultExecutingContext context)
    {
        var status = context.Result is IStatusCodeActionResult { StatusCode: { } code }
            ? code
            : StatusCodes.Status200OK;

        return status is >= 200 and < 300;
    }
}
