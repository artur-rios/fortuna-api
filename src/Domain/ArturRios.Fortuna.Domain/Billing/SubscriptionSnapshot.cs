namespace ArturRios.Fortuna.Domain.Billing;

/// <summary>A subscription as Moneta reports it. A null <paramref name="State" /> means "not applied".</summary>
public sealed record SubscriptionSnapshot(
    string SubscriptionId,
    string? CustomerId,
    SubscriptionState? State,
    Plan? Plan,
    BillingPeriod? Period,
    DateTimeOffset? PeriodEndsAt,
    bool CancelsAtPeriodEnd,
    Plan? ScheduledPlan,
    BillingPeriod? ScheduledPeriod,
    DateTimeOffset? ScheduledAt);
