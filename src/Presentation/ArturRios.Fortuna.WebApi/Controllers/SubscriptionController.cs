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

/// <summary>
///     The signed-in Heimdall user's subscription (UC-84 to UC-88). With payments off every route answers 404; the
///     local account and the administrators answer 403. A refusal that has a code carries it in <c>data.code</c>.
/// </summary>
[ApiController]
[Route("api/subscription")]
[RoleRequirement((int)HeimdallRoles.User)]
public sealed class SubscriptionController : FortunaController
{
    private static readonly IReadOnlyDictionary<string, int> Statuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [BillingMessages.PaymentsDisabled] = StatusCodes.Status404NotFound,
            [BillingMessages.HeimdallUserRequired] = StatusCodes.Status403Forbidden,
            [BillingMessages.PlanUnknown] = StatusCodes.Status400BadRequest,
            [BillingMessages.PeriodUnknown] = StatusCodes.Status400BadRequest,
            [BillingMessages.PlanUnchanged] = StatusCodes.Status400BadRequest,
            [BillingMessages.SubscriptionExists] = StatusCodes.Status409Conflict,
            [BillingMessages.NoPaidSubscription] = StatusCodes.Status409Conflict,
            [BillingMessages.PaymentOverdue] = StatusCodes.Status409Conflict,
            [BillingMessages.BillingUnavailable] = StatusCodes.Status503ServiceUnavailable,
            [BillingMessages.ChangeAccepted] = StatusCodes.Status202Accepted,
            [BillingMessages.CancellationAccepted] = StatusCodes.Status202Accepted
        });

    protected override IReadOnlyDictionary<string, int> StatusMap => Statuses;

    /// <summary>What the subscription allows and what is used of it; none of it when the profile never subscribed.</summary>
    [HttpGet]
    [ProducesResponseType<DataOutput<SubscriptionQueryOutput>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<DataOutput<SubscriptionQueryOutput?>>> Get() =>
        await QueryAsync<GetSubscriptionQuery, SubscriptionQueryOutput>(new GetSubscriptionQuery());

    /// <summary>Starts a Moneta hosted checkout; the subscription begins when Moneta reports it paid.</summary>
    [HttpPost("checkout")]
    [ProducesResponseType<DataOutput<StartCheckoutCommandOutput>>(StatusCodes.Status200OK)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DataOutput<StartCheckoutCommandOutput?>>> Checkout(
        [FromBody] StartCheckoutCommand command)
    {
        command.BearerToken = BearerToken();

        return await SendAsync<StartCheckoutCommand, StartCheckoutCommandOutput>(command);
    }

    /// <summary>Moves a paid subscription to another plan or period, on Moneta's timing.</summary>
    [HttpPost("change")]
    [ProducesResponseType<DataOutput<ChangePlanCommandOutput>>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DataOutput<ChangePlanCommandOutput?>>> Change(
        [FromBody] ChangePlanCommand command) =>
        await SendAsync<ChangePlanCommand, ChangePlanCommandOutput>(command);

    /// <summary>Cancels the paid subscription at the end of the period already paid.</summary>
    [HttpPost("cancellation")]
    [ProducesResponseType<DataOutput<CancelSubscriptionCommandOutput>>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DataOutput<CancelSubscriptionCommandOutput?>>> Cancel() =>
        await SendAsync<CancelSubscriptionCommand, CancelSubscriptionCommandOutput>(new CancelSubscriptionCommand());

    /// <summary>A session link to Moneta's customer area, for a profile that has paid through Moneta.</summary>
    [HttpPost("portal")]
    [ProducesResponseType<DataOutput<OpenCustomerAreaCommandOutput>>(StatusCodes.Status200OK)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DataOutput<OpenCustomerAreaCommandOutput?>>> Portal() =>
        await SendAsync<OpenCustomerAreaCommand, OpenCustomerAreaCommandOutput>(new OpenCustomerAreaCommand());

    private string? BearerToken()
    {
        const string scheme = "Bearer ";
        var header = Request.Headers.Authorization.ToString();

        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) && header.Length > scheme.Length
            ? header[scheme.Length..].Trim()
            : null;
    }
}
