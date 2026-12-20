using ArturRios.Fortuna.Shared.Messages;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     What a billing refusal carries in the failure envelope's <c>data</c>: a stable code a client reads instead of
///     the message, and, for the attachment quota, the bytes stored against the bytes allowed.
/// </summary>
public sealed class BillingRefusal
{
    public const string SubscriptionRequired = "subscription-required";
    public const string OpenFinanceRequired = "open-finance-required";
    public const string PaymentOverdue = "payment-overdue";
    public const string ConnectionLimit = "connection-limit";
    public const string AttachmentQuota = "attachment-quota";
    public const string BillingUnavailable = "billing-unavailable";
    public const string SubscriptionExists = "subscription-exists";
    public const string NoPaidSubscription = "no-paid-subscription";
    public const string PaidSubscriptionLive = "paid-subscription-live";

    private static readonly IReadOnlyDictionary<string, string> CodesByMessage = new Dictionary<string, string>
    {
        [BillingMessages.SubscriptionRequired] = SubscriptionRequired,
        [BillingMessages.OpenFinanceRequired] = OpenFinanceRequired,
        [BillingMessages.SubscriptionExists] = SubscriptionExists,
        [BillingMessages.PaidSubscriptionLive] = PaidSubscriptionLive,
        [BillingMessages.NoPaidSubscription] = NoPaidSubscription,
        [BillingMessages.PaymentOverdue] = PaymentOverdue,
        [BillingMessages.BillingUnavailable] = BillingUnavailable
    };

    /// <summary>The refusal's code, e.g. <c>subscription-exists</c>.</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>Attachment bytes stored, for <see cref="AttachmentQuota" /> only.</summary>
    public long? StoredBytes { get; init; }

    /// <summary>Attachment bytes the plan allows, for <see cref="AttachmentQuota" /> only.</summary>
    public long? AllowedBytes { get; init; }

    /// <summary>The refusal a handler's error message stands for, or null when the message carries no code.</summary>
    public static BillingRefusal? ForMessage(string? message) =>
        message is not null && CodesByMessage.TryGetValue(message, out var code)
            ? new BillingRefusal { Code = code }
            : null;
}
