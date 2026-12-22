using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Output;

/// <summary>The acting user's subscription, what it allows and what is used of it (UC-85, FR-BL-10).</summary>
public sealed class SubscriptionQueryOutput : QueryOutput
{
    /// <summary>Paid or Grant; none when the profile never subscribed.</summary>
    public SubscriptionSource? Source { get; set; }

    public Plan? Plan { get; set; }

    /// <summary>None for a grant.</summary>
    public BillingPeriod? Period { get; set; }

    public SubscriptionState? State { get; set; }

    /// <summary>Whether the state lets the user use the server: every state but Ended.</summary>
    public bool AdmitsServer { get; set; }

    /// <summary>The end of the paid period, or of a grant; none for a grant with no end.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public bool CancelsAtPeriodEnd { get; set; }

    public ScheduledSubscriptionChange? ScheduledChange { get; set; }

    /// <summary>When the server data of an ended subscription is deleted.</summary>
    public DateTimeOffset? DataDeletesAt { get; set; }

    /// <summary>Attachment bytes stored, soft-deleted ones included.</summary>
    public long AttachmentBytes { get; set; }

    /// <summary>The plan's attachment allowance; none without a subscription.</summary>
    public long? AttachmentBytesAllowed { get; set; }

    /// <summary>Connections that are not revoked.</summary>
    public int Connections { get; set; }

    public int? ConnectionsAllowed { get; set; }

    /// <summary>Whether the account holds any record but its profile.</summary>
    public bool HoldsData { get; set; }
}

/// <summary>A plan change Moneta has scheduled.</summary>
public sealed class ScheduledSubscriptionChange
{
    public Plan? Plan { get; set; }

    public BillingPeriod? Period { get; set; }

    public DateTimeOffset? At { get; set; }
}
