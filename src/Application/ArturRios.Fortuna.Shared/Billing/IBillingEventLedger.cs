using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>What became of a provider's event in <see cref="IBillingEventLedger" />.</summary>
public enum LedgerOutcome
{
    /// <summary>The provider's event id was already recorded: nothing was done.</summary>
    Duplicate,

    /// <summary>The event names no Fortuna profile (another app's, or none): nothing was written.</summary>
    UnknownProfile,

    /// <summary>Recorded against its profile without changing the subscription.</summary>
    NotApplied,

    /// <summary>Recorded and applied: the subscription changed.</summary>
    Applied
}

/// <summary>Records a provider's subscription events once and applies them to the profile's subscription (UC-89).</summary>
public interface IBillingEventLedger
{
    /// <summary>
    ///     In one transaction: finds the profile by the event's verified reference (the profile's public id), else by
    ///     the provider subscription id it already holds, and answers <see cref="LedgerOutcome.UnknownProfile" />,
    ///     writing nothing, when neither matches; records the event, answering <see cref="LedgerOutcome.Duplicate" />
    ///     when its id was already recorded; hands the profile's subscription (a new one when it has none) to
    ///     <paramref name="apply" />; and saves. A concurrent change of the subscription between its read and its
    ///     save runs the whole unit once more from the stored state; a second conflict is thrown.
    /// </summary>
    /// <param name="provider">The provider's name, as the event is recorded under.</param>
    /// <param name="providerEvent">The authentic event the provider read.</param>
    /// <param name="apply">Applies the event to the subscription; may run twice, each time on a fresh read.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task<LedgerOutcome> RecordAsync(
        string provider,
        BillingProviderEvent providerEvent,
        Func<Subscription, Task<SubscriptionChange>> apply,
        CancellationToken cancellationToken);
}
