using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.WebApi.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;

namespace ArturRios.Fortuna.WebApi.Filters;

/// <summary>What an action asks of the subscription (FR-BL-12 to FR-BL-15).</summary>
[Flags]
public enum BillingGates
{
    /// <summary>The plan includes Open Finance (402 <c>open-finance-required</c>).</summary>
    OpenFinance = 1,

    /// <summary>The plan's connection count is not yet reached (409 <c>connection-limit</c>).</summary>
    ConnectionSlot = 2,

    /// <summary>The subscription is not suspended (402 <c>payment-overdue</c>).</summary>
    SynchronizationAllowed = 4,

    /// <summary>The upload fits the plan's attachment storage (413 <c>attachment-quota</c>).</summary>
    AttachmentQuota = 8
}

/// <summary>
///     Applies the <see cref="BillingGates" /> to a Heimdall user's request when payments are on, answering the
///     failure envelope with <see cref="BillingRefusal" /> in <c>data</c>. It also documents the 402, 409 and 413
///     answers it can give in the OpenAPI file.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BillingGateAttribute : TypeFilterAttribute, IActionModelConvention
{
    public BillingGateAttribute(BillingGates gates)
        : base(typeof(BillingGateFilter))
    {
        Arguments = [gates];
        Gates = gates;
    }

    public BillingGates Gates { get; }

    public void Apply(ActionModel action)
    {
        if ((Gates & (BillingGates.OpenFinance | BillingGates.SynchronizationAllowed)) != 0)
        {
            action.Filters.Add(new BillingRefusalResponse(StatusCodes.Status402PaymentRequired));
        }

        if ((Gates & BillingGates.ConnectionSlot) != 0)
        {
            action.Filters.Add(new BillingRefusalResponse(StatusCodes.Status409Conflict));
        }

        if ((Gates & BillingGates.AttachmentQuota) != 0)
        {
            action.Filters.Add(new BillingRefusalResponse(StatusCodes.Status413PayloadTooLarge));
        }
    }
}

/// <summary>Declares a billing refusal answer for the API description.</summary>
public sealed class BillingRefusalResponse(int statusCode) : IApiResponseMetadataProvider
{
    public Type Type => typeof(ArturRios.Output.DataOutput<BillingRefusal>);

    public int StatusCode => statusCode;

    public void SetContentTypes(MediaTypeCollection contentTypes)
    {
    }
}

public sealed class BillingGateFilter(
    BillingGates gates,
    IRequestActorAccessor actors,
    BillingOptions billing,
    IBillingProfiles profiles,
    ISubscriptionStore subscriptions) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var actor = actors.Actor;
        if (!billing.PaymentsEnabled || actor is not { IsLocal: false } || actor.RoleId != (int)HeimdallRoles.User)
        {
            await next();

            return;
        }

        var cancellationToken = context.HttpContext.RequestAborted;
        var profile = await profiles.FindByExternalSubjectAsync(actor.SubjectId, cancellationToken);
        var subscription = profile is null ? null : await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);
        var refusal = subscription is not { AdmitsServer: true }
            ? Refuse(StatusCodes.Status402PaymentRequired, BillingRefusal.SubscriptionRequired, BillingMessages.SubscriptionRequired)
            : await CheckAsync(context, profile!.UserId, subscription, cancellationToken);

        if (refusal is not null)
        {
            context.Result = refusal;

            return;
        }

        await next();
    }

    private async Task<IActionResult?> CheckAsync(
        ActionExecutingContext context,
        long userId,
        Subscription subscription,
        CancellationToken cancellationToken)
    {
        if (gates.HasFlag(BillingGates.OpenFinance) && !subscription.IncludesOpenFinance)
        {
            return Refuse(StatusCodes.Status402PaymentRequired, BillingRefusal.OpenFinanceRequired, BillingMessages.OpenFinanceRequired);
        }

        if (gates.HasFlag(BillingGates.SynchronizationAllowed) && subscription.PausesSynchronization)
        {
            return Refuse(StatusCodes.Status402PaymentRequired, BillingRefusal.PaymentOverdue, BillingMessages.PaymentOverdue);
        }

        if (!gates.HasFlag(BillingGates.ConnectionSlot) && !gates.HasFlag(BillingGates.AttachmentQuota))
        {
            return null;
        }

        var usage = await subscriptions.UsageAsync(userId, cancellationToken);
        if (gates.HasFlag(BillingGates.ConnectionSlot) && usage.Connections >= PlanCatalog.Connections(subscription.Plan))
        {
            return Refuse(StatusCodes.Status409Conflict, BillingRefusal.ConnectionLimit, BillingMessages.ConnectionLimit);
        }

        if (gates.HasFlag(BillingGates.AttachmentQuota))
        {
            var allowed = PlanCatalog.AttachmentBytes(subscription.Plan);
            if (usage.AttachmentBytes + UploadSize(context) > allowed)
            {
                return Refuse(
                    StatusCodes.Status413PayloadTooLarge,
                    BillingRefusal.AttachmentQuota,
                    BillingMessages.AttachmentQuota,
                    usage.AttachmentBytes,
                    allowed);
            }
        }

        return null;
    }

    // The upload is the action's IFormFile, bound directly or as a property of its request model.
    private static long UploadSize(ActionExecutingContext context)
    {
        foreach (var argument in context.ActionArguments.Values)
        {
            if (argument is IFormFile direct)
            {
                return direct.Length;
            }

            var file = argument?.GetType().GetProperties()
                .Where(property => typeof(IFormFile).IsAssignableFrom(property.PropertyType))
                .Select(property => property.GetValue(argument) as IFormFile)
                .FirstOrDefault(value => value is not null);
            if (file is not null)
            {
                return file.Length;
            }
        }

        return 0;
    }

    private static ObjectResult Refuse(
        int status,
        string code,
        string message,
        long? storedBytes = null,
        long? allowedBytes = null) =>
        new(BillingGateResponses.Body(code, message, storedBytes, allowedBytes)) { StatusCode = status };
}
