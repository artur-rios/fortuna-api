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
///         <item>
///             With sync on and a replay id, <c>Fortuna-Copy-Cursor</c>: 400 <c>invalid-cursor</c> when missing or not a
///             cursor, 409 <c>copy-account-erased</c> when it names another account than the caller's current one (the
///             copy's account was erased), before anything runs and before any receipt answers (FR-SY-35).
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

        Guid? account = null;
        if (sync.Enabled)
        {
            account = (await profiles.ResolveAsync())?.Id;
        }

        if (replayId is not null)
        {
            if (!headers.TryGetValue(SyncHeaders.CopyCursor, out var cursorHeader) ||
                !SyncCursor.TryDecode(cursorHeader.ToString(), out var cursor))
            {
                await RefuseAsync(
                    context,
                    SyncRefusalExceptionFilter.Body(SyncRefusal.InvalidCursor, SyncMessages.CopyCursorInvalid));

                return;
            }

            // Provisioning runs first, so a missing profile here only follows an erasure: the copy's account is gone.
            if (cursor.AccountId != account)
            {
                await RefuseAsync(
                    context,
                    SyncRefusalExceptionFilter.Body(SyncRefusal.CopyAccountErased, SyncMessages.CopyAccountErased),
                    StatusCodes.Status409Conflict);

                return;
            }
        }

        request.AssignedIds = assigned;
        if (sync.Enabled)
        {
            request.ReplayId = replayId;
            request.AccountId = account;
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

    private static async Task RefuseAsync<T>(
        HttpContext context,
        DataOutput<T> body,
        int status = StatusCodes.Status400BadRequest)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(body, context.RequestAborted);
    }
}
