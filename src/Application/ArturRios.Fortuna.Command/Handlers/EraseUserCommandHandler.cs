using ArturRios.Billing;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Handlers;

public sealed class EraseUserCommandHandler(
    IRequestActorAccessor actorAccessor,
    IUserProfileReader profiles,
    ICurrentProfileResolver profileResolver,
    IUserErasureStore erasure,
    IProvisionedProfileCache provisionedProfiles,
    BillingOptions billing,
    IBillingUsers billingUsers,
    ISubscriptionStore subscriptions,
    IBillingProvider provider,
    ISubscriptionEffects effects,
    TimeProvider timeProvider,
    ILogger<EraseUserCommandHandler> logger)
    : ICommandHandlerAsync<EraseUserCommand, EraseUserCommandOutput>
{
    public async Task<DataOutput<EraseUserCommandOutput?>> HandleAsync(
        EraseUserCommand command,
        CancellationToken cancellationToken = default)
    {
        var actor = actorAccessor.Actor;
        UserProfileSnapshot? target = null;
        if (command.IsSelfService && actor?.RoleId == (int)HeimdallRoles.User)
        {
            target = await profileResolver.ResolveAsync();
        }
        else if (!command.IsSelfService &&
                 actor?.RoleId == (int)HeimdallRoles.SystemAdmin &&
                 command.UserId.HasValue)
        {
            target = await profiles.FindByPublicIdAsync(command.UserId.Value, cancellationToken);
        }

        if (target is null)
        {
            return DataOutput<EraseUserCommandOutput?>.New.WithError(
                UserErasureMessages.UserNotFound);
        }

        // FR-BL-20: with payments on, a live paid subscription is cancelled at Moneta now, before anything is erased,
        // so a person who is erased is never billed again; Moneta unavailable stops the erasure. The user's Pluggy
        // items are queued by the erasure itself, inside its transaction (the queue holds no reference to the user).
        string? leftBilling = null;
        if (billing.PaymentsEnabled)
        {
            var refusal = await CancelPaidSubscriptionAsync(target.Id, cancellationToken);
            if (refusal is not null)
            {
                return DataOutput<EraseUserCommandOutput?>.New.WithError(refusal);
            }
        }
        else
        {
            // Payments switched off after being on: Moneta may still bill a live paid subscription the erasure drops.
            leftBilling = (await LivePaidSubscriptionAsync(target.Id, cancellationToken))?.ProviderSubscriptionId;
        }

        var result = await erasure.EraseAsync(
            target.Id,
            timeProvider.GetUtcNow(),
            cancellationToken,
            billing.PaymentsEnabled);
        if (result is null)
        {
            return DataOutput<EraseUserCommandOutput?>.New.WithError(
                UserErasureMessages.UserNotFound);
        }

        if (leftBilling is not null)
        {
            logger.LogWarning(
                "An erased profile held the live paid subscription {SubscriptionId}, and payments are off: cancel it " +
                "at Moneta by hand, or it goes on billing.",
                leftBilling);
        }

        if (target.ExternalSubject is { } externalSubject)
        {
            provisionedProfiles.Forget(externalSubject);
        }

        await DeleteQueuedItemsAsync(result.QueuedItems ?? []);

        return DataOutput<EraseUserCommandOutput?>.New
            .WithData(new EraseUserCommandOutput
            {
                Erased = result.Erased,
                RevokedConnections = result.RevokedConnections
            })
            .WithMessage(UserErasureMessages.ErasedSuccessfully);
    }

    /// <summary>The refusal that stops the erasure, or null when no live paid subscription is left to cancel.</summary>
    private async Task<string?> CancelPaidSubscriptionAsync(Guid publicId, CancellationToken cancellationToken)
    {
        if (await LivePaidSubscriptionAsync(publicId, cancellationToken) is not { ProviderSubscriptionId: { } subscriptionId })
        {
            return null;
        }

        var cancelled = await provider.CancelSubscriptionAsync(
            subscriptionId,
            SubscriptionCancellationTimings.Immediately,
            $"erase:{subscriptionId}",
            cancellationToken);
        if (cancelled.Outcome == BillingOutcomes.Ok)
        {
            return null;
        }

        // UC-78 AF-06 refuses only while Moneta cannot be reached: one it refuses to cancel because it already did
        // (an end event Fortuna missed) is erased.
        if (cancelled.Outcome == BillingOutcomes.Rejected)
        {
            return await SubscriptionBilling.AfterRefusedCancellationAsync(
                provider, logger, "an erasure's cancellation", subscriptionId, cancelled, cancellationToken) ==
                RefusedCancellation.AlreadyCancelled
                ? null
                : BillingMessages.BillingUnavailable;
        }

        SubscriptionBilling.LogFailure(logger, "an erasure's cancellation", cancelled);

        return BillingMessages.BillingUnavailable;
    }

    /// <summary>The profile's live paid subscription, or null; only the database is read.</summary>
    private async Task<Subscription?> LivePaidSubscriptionAsync(
        Guid publicId,
        CancellationToken cancellationToken)
    {
        var profile = await billingUsers.FindByPublicIdAsync(publicId, cancellationToken);
        var subscription = profile is null
            ? null
            : await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);

        return subscription is { IsLivePaid: true, ProviderSubscriptionId: not null } ? subscription : null;
    }

    /// <summary>Tries each queued Pluggy deletion once; what fails stays queued for the daily run.</summary>
    private async Task DeleteQueuedItemsAsync(IReadOnlyCollection<string> queuedItems)
    {
        try
        {
            await effects.DeleteQueuedItemsAsync(queuedItems, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Deleting an erased user's Pluggy items failed; the daily run tries again.");
        }
    }
}
