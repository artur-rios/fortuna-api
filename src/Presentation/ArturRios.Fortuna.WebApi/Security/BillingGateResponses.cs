using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Output;

namespace ArturRios.Fortuna.WebApi.Security;

/// <summary>
///     The failure envelope the gates answer with: the same <see cref="DataOutput{T}" /> every failure uses, with the
///     <see cref="BillingRefusal" /> in <c>data</c> and the API's own message in <c>errors</c>.
/// </summary>
public static class BillingGateResponses
{
    public static DataOutput<BillingRefusal?> Body(
        string code,
        string message,
        long? storedBytes = null,
        long? allowedBytes = null) =>
        DataOutput<BillingRefusal?>.New
            .WithData(new BillingRefusal { Code = code, StoredBytes = storedBytes, AllowedBytes = allowedBytes })
            .WithError(message);
}
