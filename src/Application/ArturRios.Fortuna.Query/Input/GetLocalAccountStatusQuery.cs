using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Input;

/// <summary>
///     Asks whether this installation has a local account (UC-07 AF-04), before anyone signs in.
/// </summary>
public sealed class GetLocalAccountStatusQuery : BaseQuery;
