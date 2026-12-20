using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Fortuna.WebApi.Filters;
using ArturRios.Output;

namespace ArturRios.Fortuna.WebApi.Sync;

/// <summary>
///     Reads a write's sync headers into the request's <see cref="SyncRequest" /> before anything writes, and has the
///     answer name what the write changed (<see cref="SyncHeaders.Apply" />, as the response starts).
///     <list type="bullet">
///         <item>
///             <c>Fortuna-Assigned-Ids</c>, whatever the setting (FR-SY-10): kept for the stores, or 400
///             <c>invalid-assigned-ids</c> when it is not a JSON object of role → GUID.
///         </item>
///         <item>
///             With sync on, <c>Fortuna-Replay-Id</c> (400 when not a GUID) and the request's account, so every
///             transaction the request opens takes its account's counter lock first (the lock order). With sync off
///             both are ignored.
///         </item>
///     </list>
///     Runs after <c>SubscriptionGateMiddleware</c>, so the actor's profile exists.
/// </summary>
public sealed class SyncRequestMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        IRequestActorAccessor actors,
        ISyncRequestAccessor requests,
        ICurrentProfileResolver profiles,
        SyncOptions sync)
    {
        if (!IsWrite(context.Request.Method) || actors.Actor is null || requests.Current is not { } request)
        {
            await next(context);

            return;
        }

        var headers = context.Request.Headers;
        var assigned = AssignedIds.CreateEmpty();
        if (headers.TryGetValue(SyncHeaders.AssignedIds, out var assignedHeader) &&
            !AssignedIds.TryParse(assignedHeader.ToString(), out assigned))
        {
            await RefuseAsync(
                context,
                SyncRefusalExceptionFilter.Body(SyncRefusal.InvalidAssignedIds, SyncMessages.InvalidAssignedIds));

            return;
        }

        string? replayId = null;
        if (sync.Enabled && headers.TryGetValue(SyncHeaders.ReplayId, out var replayHeader))
        {
            if (!Guid.TryParse(replayHeader.ToString(), out var replay))
            {
                await RefuseAsync(context, DataOutput<object?>.New.WithError(SyncMessages.ReplayIdMalformed));

                return;
            }

            replayId = replay.ToString("D");
        }

        request.AssignedIds = assigned;
        if (sync.Enabled)
        {
            request.ReplayId = replayId;
            request.AccountId = (await profiles.ResolveAsync())?.Id;
        }

        var response = context.Response;
        response.OnStarting(async () =>
        {
            await SyncHeaders.PrepareAsync(context, request, sync);
            SyncHeaders.Apply(response, request, sync);
        });

        await next(context);
    }

    /// <summary>Whether <paramref name="method" /> writes: POST, PUT, PATCH or DELETE.</summary>
    internal static bool IsWrite(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) ||
        HttpMethods.IsDelete(method);

    private static async Task RefuseAsync<T>(HttpContext context, DataOutput<T> body)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(body, context.RequestAborted);
    }
}
