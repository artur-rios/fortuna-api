using System.Text.Json.Serialization;

namespace ArturRios.Fortuna.Shared.Security;

/// <summary>
///     A Heimdall scope's registration mode (UC-82 AF-03), written by its name as Heimdall spells it. Fortuna's
///     clients are promised one of these four: a mode Heimdall names otherwise is no answer (the gateway reports it
///     unavailable), so a new one has to be learnt here deliberately.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RegistrationMode>))]
public enum RegistrationMode
{
    Closed = 1,
    InviteOnly = 2,
    OpenWithInvites = 3,
    OpenWithoutInvites = 4
}
