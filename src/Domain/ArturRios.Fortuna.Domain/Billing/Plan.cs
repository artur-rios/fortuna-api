using System.Text.Json.Serialization;

namespace ArturRios.Fortuna.Domain.Billing;

[JsonConverter(typeof(JsonStringEnumConverter<Plan>))]
public enum Plan : short
{
    Sync = 1,
    SyncOpenFinance = 2
}
