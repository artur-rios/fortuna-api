namespace ArturRios.Fortuna.Shared.Messages;

public static class BillingMessages
{
    public const string PaymentsDisabled = "Payments are not enabled on this server.";
    public const string UnknownProvider = "The billing provider is not known.";
    public const string InvalidSignature = "The webhook signature is invalid.";
    public const string EventUnreadable = "The webhook body is not a billing event.";
    public const string EventReceived = "The billing event was received.";

    public const string HeimdallUserRequired = "Only a Heimdall user of Fortuna's scope can subscribe.";
    public const string PlanUnknown = "The plan is not one of the server's plans.";
    public const string PeriodUnknown = "The period must be Monthly or Yearly.";
    public const string PlanUnchanged = "The subscription already has this plan and period.";
    public const string SubscriptionExists = "A paid subscription is already live; change its plan instead.";
    public const string NoPaidSubscription = "The profile has no paid subscription to do this with.";
    public const string PaymentOverdue = "The subscription is suspended for an unpaid bill; pay it first.";
    public const string BillingUnavailable = "The payment provider is not available; try again later.";
    public const string CheckoutStarted = "The checkout was started.";
    public const string ChangeAccepted = "The change was sent to the payment provider.";
    public const string CancellationAccepted = "The cancellation was sent to the payment provider.";
    public const string PortalOpened = "The customer area session was opened.";
    public const string SubscriptionRetrieved = "The subscription was retrieved.";
}
