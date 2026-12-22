using System.Text.Json.Serialization;

namespace ArturRios.Fortuna.Domain.Billing;

[JsonConverter(typeof(JsonStringEnumConverter<SubscriptionState>))]
public enum SubscriptionState : short
{
    Active = 1,
    PastDue = 2,
    Suspended = 3,
    Ended = 4
}
