using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Output;

/// <summary>A page of the account's change feed (UC-93).</summary>
public sealed class SyncChangesQueryOutput : QueryOutput
{
    /// <summary>The account's changes after the cursor, in sequence order, each record once at its latest change.</summary>
    public IReadOnlyList<SyncChangeOutput> Changes { get; set; } = [];

    /// <summary>The exchange rates changed after the cursor's rate part.</summary>
    public IReadOnlyList<SyncRateOutput> Rates { get; set; } = [];

    /// <summary>The cursor to read the next page after: opaque, kept and sent back as it is.</summary>
    public string Cursor { get; set; } = string.Empty;

    /// <summary>Whether more changes or rates remain after the cursor.</summary>
    public bool HasMore { get; set; }
}
