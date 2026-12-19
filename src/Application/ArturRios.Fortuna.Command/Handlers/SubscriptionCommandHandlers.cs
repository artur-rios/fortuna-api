using System.Globalization;
using ArturRios.Billing;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Handlers;

/// <summary>What the subscription handlers share: the cycle Moneta names a period by and its idempotency keys.</summary>
internal static class SubscriptionBilling
{
    public static BillingCycles Cycle(BillingPeriod period) =>
        period == BillingPeriod.Yearly ? BillingCycles.Yearly : BillingCycles.Monthly;

    public static string Minute(TimeProvider time) =>
        time.GetUtcNow().ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);

    /// <summary>
    ///     A refused call is a configuration problem and an unreachable provider a transient one; the client is told
    ///     only that billing is unavailable. Only the provider's error code is logged, never its body.
    /// </summary>
    public static void LogFailure<T>(ILogger logger, string operation, BillingResult<T> result)
    {
        if (result.Outcome == BillingOutcomes.Rejected)
        {
            logger.LogError("The payment provider refused {Operation}: {ErrorCode}.", operation, result.ErrorCode);
        }
        else
        {
            logger.LogWarning("The payment provider could not be reached for {Operation}.", operation);
        }
    }
}

/// <summary>Handles <see cref="StartCheckoutCommand" /> (UC-84, FR-BL-05, FR-BL-21).</summary>
public sealed class StartCheckoutCommandHandler(
    BillingOptions billing,
    IRequestActorAccessor actors,
    IBillingProfiles profiles,
    ISubscriptionStore subscriptions,
    IUserProfileProvisioner provisioner,
    IHeimdallPersonGateway heimdallPersons,
    IBillingProvider provider,
    TimeProvider time,
    ILogger<StartCheckoutCommandHandler> logger)
    : ICommandHandlerAsync<StartCheckoutCommand, StartCheckoutCommandOutput>
{
    public async Task<DataOutput<StartCheckoutCommandOutput?>> HandleAsync(
        StartCheckoutCommand command,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<StartCheckoutCommandOutput?>.New;
        if (!billing.PaymentsEnabled)
        {
            return output.WithError(BillingMessages.PaymentsDisabled);
        }

        var (profile, refusal) = await BillingCaller.ResolveAsync(actors, profiles, cancellationToken);
        if (profile is null)
        {
            return output.WithError(refusal!);
        }

        // AF-01: a live paid subscription is changed, never started again. A grant or an ended one may subscribe.
        var current = await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);
        if (current is { IsLivePaid: true })
        {
            return output.WithError(BillingMessages.SubscriptionExists);
        }

        var email = profile.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            // AF-05: the person's own token asks Heimdall once more; nothing to send Moneta without it.
            email = command.BearerToken is null
                ? null
                : await heimdallPersons.GetEmailAsync(command.BearerToken, actors.Actor!.SubjectId, cancellationToken);
            if (string.IsNullOrWhiteSpace(email))
            {
                return output.WithError(BillingMessages.BillingUnavailable);
            }

            await provisioner.RecordEmailAsync(actors.Actor!.SubjectId, email, cancellationToken);
        }

        var request = CheckoutRequest.ForSubscription(
            PlanCatalog.Code(command.Plan),
            SubscriptionBilling.Cycle(command.Period),
            profile.PublicId.ToString(),
            CheckoutStyles.Hosted,
            customerEmail: email);
        var key = $"checkout:{profile.PublicId}:{command.Plan}:{command.Period}:{SubscriptionBilling.Minute(time)}";
        var result = await provider.CreateCheckoutAsync(request, key, cancellationToken);
        if (result.Outcome != BillingOutcomes.Ok || result.Value?.Url is null)
        {
            SubscriptionBilling.LogFailure(logger, "a checkout", result);

            return output.WithError(BillingMessages.BillingUnavailable);
        }

        return output
            .WithData(new StartCheckoutCommandOutput { CheckoutUrl = result.Value.Url })
            .WithMessage(BillingMessages.CheckoutStarted);
    }
}

/// <summary>Handles <see cref="ChangePlanCommand" /> (UC-86, FR-BL-07). The subscription changes on Moneta's event.</summary>
public sealed class ChangePlanCommandHandler(
    BillingOptions billing,
    IRequestActorAccessor actors,
    IBillingProfiles profiles,
    ISubscriptionStore subscriptions,
    IBillingProvider provider,
    TimeProvider time,
    ILogger<ChangePlanCommandHandler> logger)
    : ICommandHandlerAsync<ChangePlanCommand, ChangePlanCommandOutput>
{
    public async Task<DataOutput<ChangePlanCommandOutput?>> HandleAsync(
        ChangePlanCommand command,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<ChangePlanCommandOutput?>.New;
        if (!billing.PaymentsEnabled)
        {
            return output.WithError(BillingMessages.PaymentsDisabled);
        }

        var (profile, refusal) = await BillingCaller.ResolveAsync(actors, profiles, cancellationToken);
        if (profile is null)
        {
            return output.WithError(refusal!);
        }

        // AF-02: only a live paid subscription changes; a suspended one pays its bill first.
        var current = await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);
        if (current is not { IsLivePaid: true, ProviderSubscriptionId: { } subscriptionId })
        {
            return output.WithError(BillingMessages.NoPaidSubscription);
        }

        if (current.State == SubscriptionState.Suspended)
        {
            return output.WithError(BillingMessages.PaymentOverdue);
        }

        // AF-01
        var currentPeriod = current.Period ?? BillingPeriod.Monthly;
        if (command.Plan == current.Plan && command.Period == currentPeriod)
        {
            return output.WithError(BillingMessages.PlanUnchanged);
        }

        // FR-BL-07: a longer period, or a bigger plan on the same period, applies at once; the rest (a shorter
        // period, a smaller plan) at the end of the period paid.
        var now = command.Period > currentPeriod ||
                  (command.Period == currentPeriod && command.Plan > current.Plan);
        var key = $"change:{profile.PublicId}:{command.Plan}:{command.Period}:{SubscriptionBilling.Minute(time)}";
        var result = await provider.ChangePlanAsync(
            subscriptionId,
            PlanCatalog.Code(command.Plan),
            SubscriptionBilling.Cycle(command.Period),
            key,
            cancellationToken);
        if (result.Outcome != BillingOutcomes.Ok)
        {
            SubscriptionBilling.LogFailure(logger, "a plan change", result);

            return output.WithError(BillingMessages.BillingUnavailable);
        }

        return output
            .WithData(new ChangePlanCommandOutput
            {
                Applies = now ? ChangePlanCommandOutput.Now : ChangePlanCommandOutput.PeriodEnd,
                At = now ? null : current.CurrentPeriodEndsAt
            })
            .WithMessage(BillingMessages.ChangeAccepted);
    }
}

/// <summary>Handles <see cref="CancelSubscriptionCommand" /> (UC-87, FR-BL-08).</summary>
public sealed class CancelSubscriptionCommandHandler(
    BillingOptions billing,
    IRequestActorAccessor actors,
    IBillingProfiles profiles,
    ISubscriptionStore subscriptions,
    IBillingProvider provider,
    TimeProvider time,
    ILogger<CancelSubscriptionCommandHandler> logger)
    : ICommandHandlerAsync<CancelSubscriptionCommand, CancelSubscriptionCommandOutput>
{
    public async Task<DataOutput<CancelSubscriptionCommandOutput?>> HandleAsync(
        CancelSubscriptionCommand command,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CancelSubscriptionCommandOutput?>.New;
        if (!billing.PaymentsEnabled)
        {
            return output.WithError(BillingMessages.PaymentsDisabled);
        }

        var (profile, refusal) = await BillingCaller.ResolveAsync(actors, profiles, cancellationToken);
        if (profile is null)
        {
            return output.WithError(refusal!);
        }

        // AF-02
        var current = await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);
        if (current is not { IsLivePaid: true, ProviderSubscriptionId: { } subscriptionId })
        {
            return output.WithError(BillingMessages.NoPaidSubscription);
        }

        if (current.State == SubscriptionState.Suspended)
        {
            return output.WithError(BillingMessages.PaymentOverdue);
        }

        var endsAt = current.CurrentPeriodEndsAt ?? time.GetUtcNow();

        // AF-01: already cancelled, so Moneta is not asked again.
        if (!current.CancelsAtPeriodEnd)
        {
            var result = await provider.CancelSubscriptionAsync(
                subscriptionId,
                SubscriptionCancellationTimings.AtPeriodEnd,
                $"cancel:{subscriptionId}:{SubscriptionBilling.Minute(time)}",
                cancellationToken);
            if (result.Outcome != BillingOutcomes.Ok)
            {
                SubscriptionBilling.LogFailure(logger, "a cancellation", result);

                return output.WithError(BillingMessages.BillingUnavailable);
            }
        }

        return output
            .WithData(new CancelSubscriptionCommandOutput { EndsAt = endsAt })
            .WithMessage(BillingMessages.CancellationAccepted);
    }
}

/// <summary>Handles <see cref="OpenCustomerAreaCommand" /> (UC-88, FR-BL-09).</summary>
public sealed class OpenCustomerAreaCommandHandler(
    BillingOptions billing,
    IRequestActorAccessor actors,
    IBillingProfiles profiles,
    ISubscriptionStore subscriptions,
    IBillingProvider provider,
    ILogger<OpenCustomerAreaCommandHandler> logger)
    : ICommandHandlerAsync<OpenCustomerAreaCommand, OpenCustomerAreaCommandOutput>
{
    public async Task<DataOutput<OpenCustomerAreaCommandOutput?>> HandleAsync(
        OpenCustomerAreaCommand command,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<OpenCustomerAreaCommandOutput?>.New;
        if (!billing.PaymentsEnabled)
        {
            return output.WithError(BillingMessages.PaymentsDisabled);
        }

        var (profile, refusal) = await BillingCaller.ResolveAsync(actors, profiles, cancellationToken);
        if (profile is null)
        {
            return output.WithError(refusal!);
        }

        // AF-01: Moneta knows a customer only after a payment; an overdue or ended one still reaches the area.
        var current = await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);
        if (current?.ProviderCustomerId is not { } customerId)
        {
            return output.WithError(BillingMessages.NoPaidSubscription);
        }

        var result = await provider.CreatePortalSessionAsync(
            customerId, current.ProviderSubscriptionId, cancellationToken);
        if (result.Outcome != BillingOutcomes.Ok || result.Value is null)
        {
            SubscriptionBilling.LogFailure(logger, "a customer area session", result);

            return output.WithError(BillingMessages.BillingUnavailable);
        }

        return output
            .WithData(new OpenCustomerAreaCommandOutput { Url = result.Value })
            .WithMessage(BillingMessages.PortalOpened);
    }
}

/// <summary>What the grant handlers share: the effects that follow a change, which never undo it.</summary>
internal static class GrantEffects
{
    public static async Task RunAsync(
        ISubscriptionEffects effects,
        ILogger logger,
        long userId,
        SubscriptionChange change,
        CancellationToken cancellationToken)
    {
        try
        {
            await effects.AfterChangeAsync(userId, change, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The change is saved; the daily run finds what the effects left (FR-BL-15).
            logger.LogError(exception, "The effects of a grant change failed after it was saved.");
        }
    }
}

/// <summary>Handles <see cref="GrantPlanCommand" /> (UC-90, FR-BL-19).</summary>
public sealed class GrantPlanCommandHandler(
    BillingOptions billing,
    IBillingUsers users,
    ISubscriptionStore subscriptions,
    ISubscriptionEffects effects,
    TimeProvider time,
    ILogger<GrantPlanCommandHandler> logger)
    : ICommandHandlerAsync<GrantPlanCommand, GrantPlanCommandOutput>
{
    public async Task<DataOutput<GrantPlanCommandOutput?>> HandleAsync(
        GrantPlanCommand command,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<GrantPlanCommandOutput?>.New;
        if (!billing.PaymentsEnabled)
        {
            return output.WithError(BillingMessages.PaymentsDisabled);
        }

        var now = time.GetUtcNow();
        if (command.Until is { } until && until <= now)
        {
            return output.WithError(BillingMessages.GrantUntilNotInFuture);
        }

        var user = await users.FindByPublicIdAsync(command.UserId, cancellationToken);
        if (user is null)
        {
            return output.WithError(BillingMessages.GrantUserNotFound);
        }

        var subscription = await subscriptions.GetOrCreateAsync(user.UserId, cancellationToken);
        if (subscription.IsLivePaid)
        {
            return output.WithError(BillingMessages.PaidSubscriptionLive);
        }

        var change = subscription.Grant(command.Plan, command.Until, now);
        await subscriptions.SaveAsync(cancellationToken);
        await GrantEffects.RunAsync(effects, logger, user.UserId, change, cancellationToken);

        return output
            .WithData(new GrantPlanCommandOutput { Plan = command.Plan, Until = command.Until })
            .WithMessage(BillingMessages.GrantMade);
    }
}

/// <summary>Handles <see cref="RemoveGrantCommand" /> (UC-90): the grant ends and its data's retention starts.</summary>
public sealed class RemoveGrantCommandHandler(
    BillingOptions billing,
    IBillingUsers users,
    ISubscriptionStore subscriptions,
    ISubscriptionEffects effects,
    TimeProvider time,
    ILogger<RemoveGrantCommandHandler> logger)
    : ICommandHandlerAsync<RemoveGrantCommand, RemoveGrantCommandOutput>
{
    public async Task<DataOutput<RemoveGrantCommandOutput?>> HandleAsync(
        RemoveGrantCommand command,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<RemoveGrantCommandOutput?>.New;
        if (!billing.PaymentsEnabled)
        {
            return output.WithError(BillingMessages.PaymentsDisabled);
        }

        var user = await users.FindByPublicIdAsync(command.UserId, cancellationToken);
        if (user is null)
        {
            return output.WithError(BillingMessages.NoGrant);
        }

        var subscription = await subscriptions.FindByUserAsync(user.UserId, cancellationToken);
        if (subscription is not { IsLive: true, Source: SubscriptionSource.Grant })
        {
            return output.WithError(BillingMessages.NoGrant);
        }

        var change = subscription.End(time.GetUtcNow(), billing.RetentionDays);
        await subscriptions.SaveAsync(cancellationToken);
        await GrantEffects.RunAsync(effects, logger, user.UserId, change, cancellationToken);

        return output
            .WithData(new RemoveGrantCommandOutput { DataDeletesAt = subscription.DataDeletesAt })
            .WithMessage(BillingMessages.GrantRemoved);
    }
}
