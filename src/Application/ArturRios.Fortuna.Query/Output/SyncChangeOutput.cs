using System.Text.Json.Nodes;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Sync;

namespace ArturRios.Fortuna.Query.Output;

/// <summary>One record's entry in the change feed or among the records read by id (contract §3).</summary>
public sealed class SyncChangeOutput
{
    /// <summary>The entry's journal sequence (its version); 0 for a record read by id that has none.</summary>
    public long Sequence { get; set; }

    /// <summary>The record's resource, its personal-data archive part (or <c>profile</c>); null for an id the account does not hold.</summary>
    public string? Resource { get; set; }

    public Guid Id { get; set; }

    /// <summary><c>upsert</c> or <c>purge</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The record's version: its journal sequence, 0 when it was never journaled or is not the account's.</summary>
    public long Version { get; set; }

    /// <summary>The record in the personal-data archive's record format for its resource; null for a purge.</summary>
    public JsonObject? Record { get; set; }

    internal static SyncChangeOutput From(SyncRecordChange change) => new()
    {
        Sequence = change.Sequence,
        Resource = change.Resource,
        Id = change.Id,
        Kind = change.Kind == SyncChangeKind.Upsert ? "upsert" : "purge",
        Version = change.Version,
        Record = change.Record
    };
}
