using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Output;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Controllers;

[ApiController]
[Route("api/users")]
public sealed class UsersController : FortunaController
{
    private static readonly IReadOnlyDictionary<string, int> Statuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [UserErasureMessages.ConfirmationInvalid] = StatusCodes.Status400BadRequest,
            [UserErasureMessages.UserNotFound] = StatusCodes.Status404NotFound,
            [BillingMessages.PaymentsDisabled] = StatusCodes.Status404NotFound,
            [BillingMessages.GrantUserNotFound] = StatusCodes.Status404NotFound,
            [BillingMessages.NoGrant] = StatusCodes.Status404NotFound,
            [BillingMessages.GrantUntilNotInFuture] = StatusCodes.Status400BadRequest,
            [BillingMessages.PlanUnknown] = StatusCodes.Status400BadRequest,
            [BillingMessages.PaidSubscriptionLive] = StatusCodes.Status409Conflict,
            [BillingMessages.BillingUnavailable] = StatusCodes.Status503ServiceUnavailable
        });

    protected override IReadOnlyDictionary<string, int> StatusMap => Statuses;

    /// <summary>A page of users with their plan: name, email, creation date and subscription, nothing financial.</summary>
    [HttpGet]
    [RoleRequirement((int)HeimdallRoles.SystemAdmin)]
    public async Task<ActionResult<PaginatedOutput<UserSummaryOutput>>> List([FromQuery] ListUsersQuery query) =>
        await QueryPageAsync<ListUsersQuery, UserSummaryOutput>(query);

    /// <summary>Grants a plan to a user, with no end or until a date in the future; refused while a paid one is live.</summary>
    [HttpPut("{id:guid}/grant")]
    [RoleRequirement((int)HeimdallRoles.SystemAdmin)]
    [ProducesResponseType<DataOutput<GrantPlanCommandOutput>>(StatusCodes.Status200OK)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DataOutput<GrantPlanCommandOutput?>>> Grant(
        Guid id,
        [FromBody] GrantPlanCommand command)
    {
        command.UserId = id;

        return await SendAsync<GrantPlanCommand, GrantPlanCommandOutput>(command);
    }

    /// <summary>Removes a user's grant: it ends and the retention of the user's data starts.</summary>
    [HttpDelete("{id:guid}/grant")]
    [RoleRequirement((int)HeimdallRoles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<RemoveGrantCommandOutput?>>> RemoveGrant(Guid id) =>
        await SendAsync<RemoveGrantCommand, RemoveGrantCommandOutput>(new RemoveGrantCommand { UserId = id });

    [HttpDelete("{id:guid}")]
    [RoleRequirement((int)HeimdallRoles.SystemAdmin)]
    [ProducesResponseType<DataOutput<EraseUserCommandOutput>>(StatusCodes.Status200OK)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DataOutput<EraseUserCommandOutput?>>> Erase(
        Guid id,
        [FromBody] EraseUserCommand command)
    {
        command.UserId = id;
        command.IsSelfService = false;

        return await SendAsync<
            EraseUserCommand,
            EraseUserCommandOutput>(command);
    }
}
