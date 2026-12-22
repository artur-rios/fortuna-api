using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>Moneta's view of a subscription, in Fortuna's terms (§4.13.2).</summary>
public static class BillingStateMapping
{
    /// <summary>
    ///     The snapshot <see cref="Subscription.Apply" /> takes. The state is Moneta's, whatever the price; a state
    ///     Fortuna does not act on (<c>Incomplete</c>, <c>Unknown</c>) gives none, so nothing is applied. The plan and
    ///     period come from the price's code, which the package already resolved through
    ///     <c>FORTUNA_MONETA_PRICE_IDS</c>; a price that is no plan of Fortuna's (another app's, or one removed from
    ///     the settings after the profile subscribed) gives neither, and <see cref="Subscription.Apply" /> then keeps
    ///     the plan and period of the subscription it already holds, so its cancellation still ends it. Moneta
    ///     reports no scheduled change in an event, so none is carried.
    /// </summary>
    public static SubscriptionSnapshot ToSnapshot(ProviderSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        Plan? plan = PlanCatalog.TryParseCode(subscription.PlanCode, out var known) ? known : null;

        return new SubscriptionSnapshot(
            subscription.Id,
            subscription.CustomerId,
            ToState(subscription.State),
            plan,
            plan is null ? null : ToPeriod(subscription.Cycle),
            subscription.PeriodEndsAt,
            subscription.CancelsAtPeriodEnd,
            null,
            null,
            null);
    }

    /// <summary>Fortuna's state for Moneta's; null for one Fortuna records without applying.</summary>
    public static SubscriptionState? ToState(SubscriptionStates state) => state switch
    {
        SubscriptionStates.Active or SubscriptionStates.Trialing => SubscriptionState.Active,
        SubscriptionStates.PastDue => SubscriptionState.PastDue,
        SubscriptionStates.Unpaid => SubscriptionState.Suspended,
        SubscriptionStates.Canceled or SubscriptionStates.IncompleteExpired or SubscriptionStates.TrialEnded
            or SubscriptionStates.Paused => SubscriptionState.Ended,
        _ => null
    };

    private static BillingPeriod? ToPeriod(BillingCycles? cycle) => cycle switch
    {
        BillingCycles.Monthly => BillingPeriod.Monthly,
        BillingCycles.Yearly => BillingPeriod.Yearly,
        _ => null
    };
}
