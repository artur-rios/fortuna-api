namespace ArturRios.Fortuna.Domain.Billing;

public enum SubscriptionState : short
{
    Active = 1,
    PastDue = 2,
    Suspended = 3,
    Ended = 4
}
