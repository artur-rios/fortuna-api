using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Input;

/// <summary>The current state of chosen records (UC-94).</summary>
public sealed class GetSyncRecordsQuery : BaseQuery
{
    /// <summary>The records' public ids, separated by commas: 1 to 500 GUIDs.</summary>
    public string? Ids { get; set; }
}
