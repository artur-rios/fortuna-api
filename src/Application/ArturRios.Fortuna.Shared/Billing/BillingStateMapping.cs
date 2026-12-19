using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>Moneta's view of a subscription, in Fortuna's terms (§4.13.2).</summary>
public static class BillingStateMapping
{
    /// <summary>
    ///     The snapshot <see cref="Subscription.Apply" /> takes. The plan comes from the price's code, which the
    ///     package already resolved through <c>FORTUNA_MONETA_PRICE_IDS</c>; a price that is no plan of Fortuna's, or a
    ///     state Fortuna does not act on (<c>Incomplete</c>, <c>Unknown</c>), gives no state, so nothing is applied.
    ///     Moneta reports no scheduled change in an event, so none is carried.
    /// </summary>
    public static SubscriptionSnapshot ToSnapshot(ProviderSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        Plan? plan = PlanCatalog.TryParseCode(subscription.PlanCode, out var known) ? known : null;
        var state = plan is null ? null : ToState(subscription.State);

        return new SubscriptionSnapshot(
            subscription.Id,
            subscription.CustomerId,
            state,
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
