using ArturRios.Fortuna.Shared.Billing;

namespace ArturRios.Fortuna.Integration.Email;

/// <summary>Sends FR-BL-17's emails, composed by <see cref="BillingEmails" />, through Hermes.</summary>
public sealed class HermesBillingEmailSender(IHermesClient hermes) : IBillingEmailSender
{
    public Task<bool> SendEndedAsync(
        string to,
        string displayName,
        DateTimeOffset deletesAt,
        CancellationToken cancellationToken) =>
        SendAsync(to, BillingEmails.Ended(displayName, deletesAt), cancellationToken);

    public Task<bool> SendWarningAsync(
        string to,
        string displayName,
        DateTimeOffset deletesAt,
        CancellationToken cancellationToken) =>
        SendAsync(to, BillingEmails.Warning(displayName, deletesAt), cancellationToken);

    private async Task<bool> SendAsync(string to, BillingEmail email, CancellationToken cancellationToken) =>
        await hermes.SendAsync(new EmailMessage(to, email.Subject, email.Body), cancellationToken)
        == EmailDeliveryOutcome.Accepted;
}
