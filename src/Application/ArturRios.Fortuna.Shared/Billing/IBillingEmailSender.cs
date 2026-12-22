namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     The emails of FR-BL-17, sent through Hermes (IR-30). Each answers whether Hermes accepted the message; one it
///     did not is sent again by the next daily run, and never holds up the deletion.
/// </summary>
public interface IBillingEmailSender
{
    /// <summary>The email sent when a subscription ends.</summary>
    Task<bool> SendEndedAsync(
        string to,
        string displayName,
        DateTimeOffset deletesAt,
        CancellationToken cancellationToken);

    /// <summary>The warning sent the configured days before the deletion.</summary>
    Task<bool> SendWarningAsync(
        string to,
        string displayName,
        DateTimeOffset deletesAt,
        CancellationToken cancellationToken);
}
