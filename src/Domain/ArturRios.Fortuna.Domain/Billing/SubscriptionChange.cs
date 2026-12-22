namespace ArturRios.Fortuna.Domain.Billing;

/// <summary>What a subscription change asks of the caller next.</summary>
public sealed record SubscriptionChange(bool Changed, bool LostOpenFinance, bool Ended, bool Resumed)
{
    public static SubscriptionChange None { get; } = new(false, false, false, false);
}
