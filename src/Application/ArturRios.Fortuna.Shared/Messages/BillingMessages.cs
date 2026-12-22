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
    public const string SubscriptionRequired = "A subscription is required to use this server.";
    public const string OpenFinanceRequired = "Open Finance connections need the plan with Open Finance.";
    public const string ConnectionLimit = "The plan's connection limit is reached; revoke a connection first.";
    public const string AttachmentQuota = "The plan's attachment storage is full; delete an attachment first.";
    public const string CheckoutStarted = "The checkout was started.";
    public const string ChangeAccepted = "The change was sent to the payment provider.";
    public const string CancellationAccepted = "The cancellation was sent to the payment provider.";
    public const string PortalOpened = "The customer area session was opened.";
    public const string SubscriptionRetrieved = "The subscription was retrieved.";

    public const string PaidSubscriptionLive = "A paid subscription is live; it must end before a plan is granted.";
    public const string GrantUntilNotInFuture = "A grant's end must be in the future.";
    public const string NoGrant = "The user has no grant to remove.";
    public const string GrantUserNotFound = "The user was not found.";
    public const string GrantMade = "The plan was granted.";
    public const string GrantRemoved = "The grant was removed.";
    public const string UsersListed = "The users were retrieved.";
    public const string UsersInvalidPageNumber = "Page number must be at least 1.";
    public const string UsersInvalidPageSize = "Page size must be at least 1.";
}
