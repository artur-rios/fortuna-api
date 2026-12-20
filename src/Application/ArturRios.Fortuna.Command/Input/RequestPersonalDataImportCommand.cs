using System.Text.Json.Serialization;
using ArturRios.Mediator.Command;

namespace ArturRios.Fortuna.Command.Input;

/// <summary>Restore a personal-data archive into the acting user's account (UC-92).</summary>
public sealed class RequestPersonalDataImportCommand : BaseCommand
{
    public const string EmptyMode = "empty";
    public const string ReplaceMode = "replace";

    /// <summary><c>empty</c> (refused while the account holds records) or <c>replace</c>.</summary>
    public string? Mode { get; set; }

    /// <summary>The uploaded archive: seekable, read from its start; the caller disposes it.</summary>
    [JsonIgnore]
    public Stream? Archive { get; set; }

    [JsonIgnore]
    public string? CorrelationId { get; set; }
}
