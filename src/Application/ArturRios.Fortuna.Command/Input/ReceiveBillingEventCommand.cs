using ArturRios.Mediator.Command;

namespace ArturRios.Fortuna.Command.Input;

/// <summary>One webhook request of a payment provider, handed over unread (UC-89).</summary>
public sealed class ReceiveBillingEventCommand : BaseCommand
{
    /// <summary>The provider the route names.</summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>The request's headers, a repeated header's values joined by commas.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>The raw body, exactly as received: the provider's signature covers it.</summary>
    public string Body { get; init; } = string.Empty;
}
