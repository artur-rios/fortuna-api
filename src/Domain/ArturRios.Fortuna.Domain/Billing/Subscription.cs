using ArturRios.Fortuna.Domain.Guards;

namespace ArturRios.Fortuna.Domain.Billing;

/// <summary>
/// A profile's paid or granted plan (§4.13). At most one per profile and never soft-deleted;
/// <see cref="UpdatedAt" /> is its concurrency token. Times are parameters, never read here.
/// </summary>
public sealed class Subscription
{
    private Subscription()
    {
    }

    private Subscription(long userId)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        UserId = userId;
    }

    public long Id { get; private set; }
    public long UserId { get; private set; }

    /// <summary>None until a snapshot is applied or a grant is made.</summary>
    public SubscriptionSource? Source { get; private set; }

    public Plan Plan { get; private set; } = Plan.Sync;
    public BillingPeriod? Period { get; private set; }
    public SubscriptionState State { get; private set; } = SubscriptionState.Ended;
    public DateTimeOffset? CurrentPeriodEndsAt { get; private set; }
    public bool CancelsAtPeriodEnd { get; private set; }
    public Plan? ScheduledPlan { get; private set; }
    public BillingPeriod? ScheduledPeriod { get; private set; }
    public DateTimeOffset? ScheduledAt { get; private set; }
    public string? ProviderSubscriptionId { get; private set; }
    public string? ProviderCustomerId { get; private set; }
    public DateTimeOffset? EndedAt { get; private set; }
    public DateTimeOffset? DataDeletesAt { get; private set; }
    public DateTimeOffset? DataDeletedAt { get; private set; }
    public DateTimeOffset? EndEmailSentAt { get; private set; }
    public DateTimeOffset? WarningEmailSentAt { get; private set; }
    public DateTimeOffset? LastEventAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static Subscription ForUser(long userId) => new(userId);

    /// <summary>Whether the state lets the user use the server: every state but Ended.</summary>
    public bool AdmitsServer => IsLive;

    public bool IsLive => Source is not null && State != SubscriptionState.Ended;

    public bool IsLivePaid => IsLive && Source == SubscriptionSource.Paid;

    public bool IncludesOpenFinance => IsLive && PlanCatalog.IncludesOpenFinance(Plan);

    public bool PausesSynchronization => IsLive && State == SubscriptionState.Suspended;

    /// <summary>
    /// Applies Moneta's view of the subscription. A snapshot with no state, or one older than the last
    /// applied event, changes nothing; one with an equal time applies (the ledger deduplicates). A live
    /// snapshot of another subscription while a paid one is live (<see cref="IsRivalOf" />) changes nothing
    /// either, unless <paramref name="heldEndedAtProvider" /> says Moneta already ended the one held.
    /// </summary>
    /// <param name="snapshot">Moneta's view of one subscription.</param>
    /// <param name="occurredAt">When Moneta's event occurred.</param>
    /// <param name="now">The time of the change.</param>
    /// <param name="retentionDays">How long the server data is kept after an end.</param>
    /// <param name="heldEndedAtProvider">
    /// Moneta answered that the paid subscription held is cancelled (its end event was missed), so a rival
    /// may replace it.
    /// </param>
    public SubscriptionChange Apply(
        SubscriptionSnapshot snapshot,
        DateTimeOffset occurredAt,
        DateTimeOffset now,
        int retentionDays,
        bool heldEndedAtProvider = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.State is not { } state || !Enum.IsDefined(state))
        {
            return SubscriptionChange.None;
        }

        if (LastEventAt is { } last && occurredAt < last)
        {
            return SubscriptionChange.None;
        }

        if (!heldEndedAtProvider && IsRivalOf(snapshot))
        {
            // A second paid subscription (two checkouts paid before the first event landed): the one held
            // stays, and the caller reports the newcomer so it can be refunded or cancelled at Moneta.
            return SubscriptionChange.None;
        }

        var sameSubscription = Source == SubscriptionSource.Paid &&
                               ProviderSubscriptionId == snapshot.SubscriptionId?.Trim();
        if (!sameSubscription && state == SubscriptionState.Ended)
        {
            // An end only concerns the paid subscription held; never a grant, none, or another one.
            return SubscriptionChange.None;
        }

        var plan = snapshot.Plan ?? (sameSubscription ? Plan : null);
        if (plan is not { } newPlan || !Enum.IsDefined(newPlan))
        {
            return SubscriptionChange.None;
        }

        var before = Fingerprint();
        var hadOpenFinance = IncludesOpenFinance;
        var wasEnded = Source is not null && State == SubscriptionState.Ended;

        Source = SubscriptionSource.Paid;
        Plan = newPlan;
        // The period follows the plan: a price no longer in the settings names neither, and the held ones stay.
        Period = snapshot.Period ?? (sameSubscription ? Period : null);
        State = state;
        CurrentPeriodEndsAt = snapshot.PeriodEndsAt;
        CancelsAtPeriodEnd = snapshot.CancelsAtPeriodEnd;
        ScheduledPlan = snapshot.ScheduledPlan;
        ScheduledPeriod = snapshot.ScheduledPeriod;
        ScheduledAt = snapshot.ScheduledAt;
        ProviderSubscriptionId = BoundedText.Required(snapshot.SubscriptionId, 200, nameof(snapshot));
        ProviderCustomerId = BoundedText.Optional(snapshot.CustomerId, 200, nameof(snapshot))
                             ?? ProviderCustomerId;
        var eventMoved = LastEventAt != occurredAt;
        LastEventAt = occurredAt;

        var ended = false;
        var resumed = false;
        if (state == SubscriptionState.Ended)
        {
            if (!wasEnded)
            {
                MarkEnded(now, retentionDays);
                ended = true;
            }
        }
        else if (wasEnded)
        {
            ClearEnd();
            resumed = true;
        }

        var changed = before != Fingerprint();
        if (changed || eventMoved)
        {
            UpdatedAt = now;
        }

        return new SubscriptionChange(changed, hadOpenFinance && !IncludesOpenFinance, ended, resumed);
    }

    /// <summary>
    /// Whether the snapshot is another paid subscription, in a live state, while the paid one held is live:
    /// Fortuna holds one subscription per profile, so it is never replaced by a second one Moneta bills too.
    /// </summary>
    public bool IsRivalOf(SubscriptionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return IsLivePaid &&
               snapshot.State is { } state && Enum.IsDefined(state) && state != SubscriptionState.Ended &&
               ProviderSubscriptionId != snapshot.SubscriptionId?.Trim();
    }

    /// <summary>
    /// Grants a plan until a date (or without end). Refused while a paid subscription is live. Moneta's customer
    /// id is kept, so a past payer still opens the customer area.
    /// </summary>
    public SubscriptionChange Grant(Plan plan, DateTimeOffset? until, DateTimeOffset now)
    {
        if (!Enum.IsDefined(plan))
        {
            throw new ArgumentOutOfRangeException(nameof(plan));
        }

        if (IsLivePaid)
        {
            throw new InvalidOperationException("A live paid subscription cannot be replaced by a grant.");
        }

        var hadOpenFinance = IncludesOpenFinance;
        var wasEnded = Source is not null && State == SubscriptionState.Ended;

        Source = SubscriptionSource.Grant;
        Plan = plan;
        Period = null;
        State = SubscriptionState.Active;
        CurrentPeriodEndsAt = until;
        CancelsAtPeriodEnd = false;
        ScheduledPlan = null;
        ScheduledPeriod = null;
        ScheduledAt = null;
        ProviderSubscriptionId = null;
        // The customer stays: a person who paid before still reaches Moneta's customer area (FR-BL-09).
        if (wasEnded)
        {
            ClearEnd();
        }

        UpdatedAt = now;

        return new SubscriptionChange(true, hadOpenFinance && !IncludesOpenFinance, false, wasEnded);
    }

    /// <summary>Ends the subscription and schedules the deletion of the server data; ending twice is harmless.</summary>
    /// <param name="now">The time of the end.</param>
    /// <param name="retentionDays">How long the server data is kept after the end.</param>
    /// <param name="providerConfirmed">
    /// Moneta said the paid subscription is cancelled: every event about it that occurred before now is older
    /// news, so <see cref="LastEventAt" /> moves to now and such a late event cannot resume it.
    /// </param>
    public SubscriptionChange End(DateTimeOffset now, int retentionDays, bool providerConfirmed = false)
    {
        if (Source is null || State == SubscriptionState.Ended)
        {
            return SubscriptionChange.None;
        }

        var hadOpenFinance = IncludesOpenFinance;
        State = SubscriptionState.Ended;
        MarkEnded(now, retentionDays);
        if (providerConfirmed && (LastEventAt is not { } last || last < now))
        {
            LastEventAt = now;
        }
        UpdatedAt = now;

        return new SubscriptionChange(true, hadOpenFinance, true, false);
    }

    public void MarkDataDeleted(DateTimeOffset now)
    {
        DataDeletedAt = now;
        UpdatedAt = now;
    }

    public void MarkEndEmailSent(DateTimeOffset now)
    {
        EndEmailSentAt = now;
        UpdatedAt = now;
    }

    public void MarkWarningEmailSent(DateTimeOffset now)
    {
        WarningEmailSentAt = now;
        UpdatedAt = now;
    }

    private void MarkEnded(DateTimeOffset now, int retentionDays)
    {
        if (retentionDays < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionDays));
        }

        EndedAt = now;
        DataDeletesAt = now.AddDays(retentionDays);
        EndEmailSentAt = null;
        WarningEmailSentAt = null;
    }

    private void ClearEnd()
    {
        EndedAt = null;
        DataDeletesAt = null;
        DataDeletedAt = null;
        EndEmailSentAt = null;
        WarningEmailSentAt = null;
    }

    private (SubscriptionSource?, Plan, BillingPeriod?, SubscriptionState, DateTimeOffset?, bool, Plan?,
        BillingPeriod?, DateTimeOffset?, string?, string?) Fingerprint() =>
        (Source, Plan, Period, State, CurrentPeriodEndsAt, CancelsAtPeriodEnd, ScheduledPlan,
            ScheduledPeriod, ScheduledAt, ProviderSubscriptionId, ProviderCustomerId);
}
