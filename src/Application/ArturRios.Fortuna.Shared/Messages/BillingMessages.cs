namespace ArturRios.Fortuna.Shared.Messages;

public static class BillingMessages
{
    public const string PaymentsDisabled = "Payments are not enabled on this server.";
    public const string UnknownProvider = "The billing provider is not known.";
    public const string InvalidSignature = "The webhook signature is invalid.";
    public const string EventUnreadable = "The webhook body is not a billing event.";
    public const string EventReceived = "The billing event was received.";
}
