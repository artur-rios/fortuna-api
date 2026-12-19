using System.Text.Json.Serialization;

namespace ArturRios.Fortuna.Domain.Billing;

[JsonConverter(typeof(JsonStringEnumConverter<BillingPeriod>))]
public enum BillingPeriod : short
{
    Monthly = 1,
    Yearly = 2
}
