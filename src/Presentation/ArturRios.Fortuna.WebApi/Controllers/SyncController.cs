using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Filters;
using ArturRios.Output;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Controllers;

/// <summary>
///     What the apps' local copies read from the server (contract §3): the account's change feed and the current state
///     of chosen records. Server-only, and only while the server offers local copies (404 otherwise). A refusal carries
///     its code in <c>data.code</c>: <c>invalid-cursor</c> (400) or <c>cursor-expired</c> (410).
/// </summary>
[ApiController]
[Route("api/sync")]
[SyncEnabled]
public sealed class SyncController : FortunaController
{
    private static readonly IReadOnlyDictionary<string, int> Statuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [SyncMessages.InvalidCursor] = StatusCodes.Status400BadRequest,
            [SyncMessages.CursorExpired] = StatusCodes.Status410Gone
        });

    protected override IReadOnlyDictionary<string, int> StatusMap => Statuses;

    /// <summary>
    ///     The account's changes after <paramref name="after" /> (UC-93): up to <paramref name="limit" /> of its records'
    ///     latest changes in sequence order, each an upsert with the record in the personal-data archive's record format
    ///     or a purge with none, then the exchange rates changed after the cursor's rate part, with the cursor to read
    ///     the next page after and whether more remain. Without <paramref name="after" />, from the start.
    /// </summary>
    /// <param name="after">The cursor a previous page, a write's range or the archive gave; opaque.</param>
    /// <param name="limit">The most changes the page holds, 1 to 1,000; 500 by default.</param>
    [HttpGet("changes")]
    [AllowedQuery("after", "limit")]
    [RoleRequirement((int)HeimdallRoles.User)]
    [ProducesResponseType(typeof(DataOutput<SyncChangesQueryOutput?>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DataOutput<SyncRefusal>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(DataOutput<SyncRefusal>), StatusCodes.Status410Gone)]
    public async Task<ActionResult<DataOutput<SyncChangesQueryOutput?>>> Changes(
        [FromQuery] string? after,
        [FromQuery] int? limit) =>
        await QueryAsync<GetSyncChangesQuery, SyncChangesQueryOutput>(
            new GetSyncChangesQuery { After = after, Limit = limit });

    /// <summary>
    ///     The current state of each record of <paramref name="ids" /> (UC-94), in the order asked, a repeated id answered
    ///     again: an upsert at its version (0 for a record never journaled) for a record the account holds, a purge with
    ///     version 0 and no resource for any other id, another user's included.
    /// </summary>
    /// <param name="ids">The records' ids, separated by commas: 1 to 200 GUIDs, repeats counted.</param>
    [HttpGet("records")]
    [AllowedQuery("ids")]
    [RoleRequirement((int)HeimdallRoles.User)]
    [ProducesResponseType(typeof(DataOutput<SyncRecordsQueryOutput?>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DataOutput<SyncRefusal>), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<DataOutput<SyncRecordsQueryOutput?>>> Records([FromQuery] string? ids) =>
        await QueryAsync<GetSyncRecordsQuery, SyncRecordsQueryOutput>(new GetSyncRecordsQuery { Ids = ids });
}
