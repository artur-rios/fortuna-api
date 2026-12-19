using System.Text.Json.Serialization;

namespace ArturRios.Fortuna.Domain.Billing;

[JsonConverter(typeof(JsonStringEnumConverter<SubscriptionSource>))]
public enum SubscriptionSource : short
{
    Paid = 1,
    Grant = 2
}
