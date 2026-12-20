using ArturRios.Fortuna.Domain.Guards;

namespace ArturRios.Fortuna.Domain.Billing;

/// <summary>A provider event, recorded once (FR-BL-06).</summary>
public sealed class BillingEvent
{
    private BillingEvent()
    {
    }

    public BillingEvent(
        string provider,
        string providerEventId,
        string eventType,
        DateTimeOffset occurredAt,
        DateTimeOffset receivedAt)
    {
        Provider = BoundedText.Required(provider, 50, nameof(provider));
        ProviderEventId = BoundedText.Required(providerEventId, 200, nameof(providerEventId));
        EventType = BoundedText.Required(eventType, 100, nameof(eventType));
        OccurredAt = occurredAt;
        ReceivedAt = receivedAt;
    }

    public long Id { get; private set; }
    public string Provider { get; private set; } = string.Empty;
    public string ProviderEventId { get; private set; } = string.Empty;
    public string EventType { get; private set; } = string.Empty;
    public DateTimeOffset OccurredAt { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    public long? UserId { get; private set; }
    public bool Applied { get; private set; }

    /// <summary>The event changed this user's subscription.</summary>
    public void AppliedTo(long userId)
    {
        RecordedFor(userId);
        Applied = true;
    }

    /// <summary>The event belongs to this user but did not change the subscription.</summary>
    public void RecordedFor(long userId)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        UserId = userId;
    }
}
