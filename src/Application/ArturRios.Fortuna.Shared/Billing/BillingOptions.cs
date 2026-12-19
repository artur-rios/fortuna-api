namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
/// The payment settings: whether payments are on, how long an ended subscription's data is kept, how many days
/// before the deletion the warning is sent, and where Hermes (the mail service) is.
/// </summary>
public sealed record BillingOptions(
    bool PaymentsEnabled,
    int RetentionDays,
    int WarningDays,
    Uri? HermesBaseUri,
    string? HermesApiKey)
{
    public const int DefaultRetentionDays = 30;
    public const int DefaultWarningDays = 7;
    public const int MaximumRetentionDays = 365;

    public static BillingOptions Disabled { get; } =
        new(false, DefaultRetentionDays, DefaultWarningDays, null, null);
}
