using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Output;

/// <summary>A user as the administrator sees them: who they are and their plan, never their finances.</summary>
public sealed class UserSummaryOutput : QueryOutput
{
    public Guid Id { get; set; }

    public string DisplayName { get; set; } = string.Empty;

    public string? Email { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>None when payments are off or the user never held a plan.</summary>
    public SubscriptionSummary? Subscription { get; set; }
}

/// <summary>The plan a user holds, for the administrator's list.</summary>
public sealed class SubscriptionSummary
{
    public SubscriptionSource Source { get; set; }

    public Plan Plan { get; set; }

    public SubscriptionState State { get; set; }

    /// <summary>The end of the paid period, or of a grant; none for a grant with no end.</summary>
    public DateTimeOffset? EndsAt { get; set; }

    /// <summary>When the data of an ended subscription is deleted.</summary>
    public DateTimeOffset? DataDeletesAt { get; set; }
}
