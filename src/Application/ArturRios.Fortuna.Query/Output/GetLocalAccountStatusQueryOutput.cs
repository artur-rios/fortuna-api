using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Output;

/// <summary>
///     Whether a local account exists. One installation has at most one, so this is the only fact
///     the answer gives: no name, nothing a caller could probe accounts with.
/// </summary>
public sealed class GetLocalAccountStatusQueryOutput : QueryOutput
{
    public bool Exists { get; set; }
}
