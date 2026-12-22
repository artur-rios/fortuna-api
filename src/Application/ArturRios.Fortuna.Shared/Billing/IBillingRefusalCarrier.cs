namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     An output that carries its own billing refusal, with what a message alone cannot say (the attachment quota's
///     stored and allowed bytes): the API answers it in the failure envelope's <c>data</c>.
/// </summary>
public interface IBillingRefusalCarrier
{
    BillingRefusal? Refusal { get; }
}
