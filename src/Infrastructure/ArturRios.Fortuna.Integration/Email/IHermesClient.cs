namespace ArturRios.Fortuna.Integration.Email;

/// <summary>One message to Hermes: a recipient, a single-line subject and a plain-text body.</summary>
public sealed record EmailMessage(string To, string Subject, string Body);

public enum EmailDeliveryOutcome
{
    /// <summary>Hermes accepted the message for delivery.</summary>
    Accepted = 1,

    /// <summary>Hermes was unreachable, failed, or a sending limit was reached: send it again later.</summary>
    RetryLater = 2,

    /// <summary>Hermes refused the message itself or Fortuna's key: sending it again as it is will not help.</summary>
    Refused = 3
}

/// <summary>Hermes, the mail service, as its client <c>fortuna</c> (IR-30).</summary>
public interface IHermesClient
{
    /// <summary>Hands one message to Hermes. Never throws for Hermes' own failures: they come back as the outcome.</summary>
    Task<EmailDeliveryOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}
