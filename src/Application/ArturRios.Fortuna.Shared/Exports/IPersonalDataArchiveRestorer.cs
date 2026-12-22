namespace ArturRios.Fortuna.Shared.Exports;

/// <summary>How an archive meets the account it is restored into (FR-EX-17).</summary>
public enum ArchiveImportMode
{
    /// <summary>Refused while the account holds any record but its profile.</summary>
    Empty = 1,

    /// <summary>Every record the account holds is removed first, as the deletion of an ended subscription's data does.</summary>
    Replace = 2
}

/// <summary>
///     The outcome of a restore: the records restored per part, or the reason it was refused or failed, which names
///     the part or file at fault. A restore that did not succeed left the account as it was. One that failed because
///     the attachment store refused a file (<see cref="StorageFailed" />) says nothing about the archive: it may be
///     run again once the store is back.
/// </summary>
public sealed record ArchiveRestoreResult(
    bool Succeeded,
    string? Reason,
    IReadOnlyDictionary<string, int> Counts,
    bool StorageFailed = false)
{
    public static ArchiveRestoreResult Restored(IReadOnlyDictionary<string, int> counts) => new(true, null, counts);

    public static ArchiveRestoreResult Refused(string reason) =>
        new(false, reason, new Dictionary<string, int>(StringComparer.Ordinal));

    public static ArchiveRestoreResult StorageFailure(string reason) =>
        new(false, reason, new Dictionary<string, int>(StringComparer.Ordinal), StorageFailed: true);
}

/// <summary>Restores a personal-data archive (docs/archive-format.md) into a user's account, all or nothing.</summary>
public interface IPersonalDataArchiveRestorer
{
    /// <summary>
    ///     Restores <paramref name="archive" />. The attachment files are stored under keys derived from
    ///     <paramref name="importId" />, so running the same import again (after the process stopped halfway) first
    ///     clears whatever the stopped run had stored.
    ///     <para>
    ///         Precondition: never two concurrent calls with the same <paramref name="importId" />. The caller claims
    ///         the import exclusively first. A second run's serializable snapshot predates the first run's commit, so
    ///         neither its already-restored check nor its collision check would see the first run's rows; it would
    ///         delete the first run's committed files before writing, and again when it rolls back.
    ///     </para>
    ///     <para>
    ///         A serialization failure or deadlock is rethrown after the restore is abandoned (nothing is left); the
    ///         caller may run the import again.
    ///     </para>
    /// </summary>
    Task<ArchiveRestoreResult> RestoreAsync(
        long userId,
        Guid importId,
        Stream archive,
        ArchiveImportMode mode,
        CancellationToken cancellationToken);
}
