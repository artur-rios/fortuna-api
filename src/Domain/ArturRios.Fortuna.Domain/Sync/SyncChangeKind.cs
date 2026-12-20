namespace ArturRios.Fortuna.Domain.Sync;

/// <summary>What a journal row says happened to a record.</summary>
public enum SyncChangeKind : short
{
    Upsert = 1,
    Purge = 2
}
