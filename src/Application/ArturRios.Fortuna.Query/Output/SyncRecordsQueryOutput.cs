using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Output;

/// <summary>
///     The current state of the records asked for (UC-94), one entry per id asked, in the order asked: a repeated id is
///     answered each time.
/// </summary>
public sealed class SyncRecordsQueryOutput : QueryOutput
{
    public IReadOnlyList<SyncChangeOutput> Records { get; set; } = [];
}
