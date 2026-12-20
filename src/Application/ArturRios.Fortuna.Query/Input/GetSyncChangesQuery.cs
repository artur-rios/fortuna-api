using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Input;

/// <summary>The account's change feed after a cursor (UC-93).</summary>
public sealed class GetSyncChangesQuery : BaseQuery
{
    /// <summary>The cursor a previous page or the archive gave; none reads from the start.</summary>
    public string? After { get; set; }

    /// <summary>The most journal rows the page holds, 1 to 1,000; 500 when not given.</summary>
    public int? Limit { get; set; }
}
