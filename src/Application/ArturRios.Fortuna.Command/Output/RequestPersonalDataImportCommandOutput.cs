using System.Text.Json.Serialization;
using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Mediator.Command;

namespace ArturRios.Fortuna.Command.Output;

public sealed class RequestPersonalDataImportCommandOutput : CommandOutput, IBillingRefusalCarrier
{
    public Guid JobId { get; init; }

    /// <summary><c>empty</c> or <c>replace</c>.</summary>
    public string Mode { get; init; } = string.Empty;

    public DataImportStatus Status { get; init; }

    [JsonIgnore]
    public BillingRefusal? Refusal { get; init; }
}
