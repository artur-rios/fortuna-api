using ArturRios.Billing;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Handlers;

/// <summary>
///     Handles <see cref="ReceiveBillingEventCommand" /> (UC-89, FR-BL-06): the provider authenticates the request
///     and reads its event; the ledger records it once and applies the state it carries to the profile it names.
///     Every authentic event is answered 200, applied or not, so the provider stops resending it.
/// </summary>
/// <remarks>
///     Neither the body, the headers nor a signature is ever logged: only the provider, the event's id and type.
/// </remarks>
public sealed class ReceiveBillingEventCommandHandler(
    BillingOptions billing,
    IBillingProvider billingProvider,
    IBillingEventLedger ledger,
    ISubscriptionEffects effects,
    TimeProvider timeProvider,
    ILogger<ReceiveBillingEventCommandHandler> logger)
    : ICommandHandlerAsync<ReceiveBillingEventCommand, ReceiveBillingEventCommandOutput>
{
    public async Task<DataOutput<ReceiveBillingEventCommandOutput?>> HandleAsync(
        ReceiveBillingEventCommand command,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<ReceiveBillingEventCommandOutput?>.New;

        // AF-09: payments off read nothing and ask no provider.
        if (!billing.PaymentsEnabled)
        {
            return output.WithError(BillingMessages.PaymentsDisabled);
        }

        if (!string.Equals(command.Provider, billingProvider.Name, StringComparison.OrdinalIgnoreCase))
        {
            return output.WithError(BillingMessages.UnknownProvider);
        }

        var provider = billingProvider.Name;
        var now = timeProvider.GetUtcNow();
        BillingProviderEvent providerEvent;
        switch (billingProvider.ReadWebhook(command.Headers, command.Body, now))
        {
            case WebhookReading.Event reading:
                providerEvent = reading.BillingEvent;

                break;
            case WebhookReading.Unreadable:
                // AF-02: authentic, but not an event; nothing is recorded.
                logger.LogWarning("A {Provider} webhook was authentic but its event couldn't be read.", provider);

                return output.WithError(BillingMessages.EventUnreadable);
            default:
                // AF-01: forged, tampered, stale or unsigned; nothing is recorded.
                logger.LogWarning("A {Provider} webhook was refused: its signature is invalid.", provider);

                return output.WithError(BillingMessages.InvalidSignature);
        }

        var applied = await ApplyAsync(provider, providerEvent, now, cancellationToken);

        return output
            .WithData(new ReceiveBillingEventCommandOutput { Applied = applied })
            .WithMessage(BillingMessages.EventReceived);
    }

    private async Task<bool> ApplyAsync(
        string provider,
        BillingProviderEvent providerEvent,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (providerEvent.Subscription is not { } providerSubscription)
        {
            logger.LogInformation(
                "A {Provider} event {EventId} ({EventType}) names no subscription: nothing to apply.",
                provider, providerEvent.EventId, providerEvent.EventType);

            return false;
        }

        var snapshot = BillingStateMapping.ToSnapshot(providerSubscription);
        long userId = 0;
        var change = SubscriptionChange.None;
        var outcome = await ledger.RecordAsync(
            provider,
            providerEvent,
            subscription =>
            {
                // The ledger may run this twice, on a fresh read each time: the last run is what was saved.
                userId = subscription.UserId;
                change = subscription.Apply(snapshot, providerEvent.OccurredAt, now, billing.RetentionDays);

                return Task.FromResult(change);
            },
            cancellationToken);

        switch (outcome)
        {
            case LedgerOutcome.Duplicate:
                logger.LogInformation(
                    "A {Provider} event {EventId} ({EventType}) was already recorded: nothing was done.",
                    provider, providerEvent.EventId, providerEvent.EventType);

                return false;
            case LedgerOutcome.UnknownProfile when snapshot.Plan is null:
                // Moneta's seller is shared by several apps, and sends each every app's events (Review Focus 3).
                logger.LogDebug(
                    "A {Provider} event {EventId} ({EventType}) is about another app's price: not recorded.",
                    provider, providerEvent.EventId, providerEvent.EventType);

                return false;
            case LedgerOutcome.UnknownProfile:
                logger.LogWarning(
                    "A {Provider} event {EventId} ({EventType}) names a Fortuna plan but no Fortuna profile: not recorded.",
                    provider, providerEvent.EventId, providerEvent.EventType);

                return false;
            case LedgerOutcome.NotApplied:
                logger.LogInformation(
                    "A {Provider} event {EventId} ({EventType}) in state {State} was recorded, not applied.",
                    provider, providerEvent.EventId, providerEvent.EventType, providerSubscription.RawStatus);

                return false;
        }

        await RunEffectsAsync(userId, change, provider, providerEvent, cancellationToken);

        return true;
    }

    /// <summary>
    ///     The change is committed, and a redelivery would only be a duplicate that runs nothing: an effect that fails
    ///     is logged, never answered as a failure.
    /// </summary>
    private async Task RunEffectsAsync(
        long userId,
        SubscriptionChange change,
        string provider,
        BillingProviderEvent providerEvent,
        CancellationToken cancellationToken)
    {
        try
        {
            await effects.AfterChangeAsync(userId, change, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(
                exception,
                "The effects of {Provider} event {EventId} ({EventType}) failed after it was applied.",
                provider, providerEvent.EventId, providerEvent.EventType);
        }
    }
}
