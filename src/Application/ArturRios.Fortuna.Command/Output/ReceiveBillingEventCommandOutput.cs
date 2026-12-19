using ArturRios.Mediator.Command;

namespace ArturRios.Fortuna.Command.Output;

public sealed class ReceiveBillingEventCommandOutput : CommandOutput
{
    /// <summary>Whether the event changed a profile's subscription.</summary>
    public bool Applied { get; init; }
}
