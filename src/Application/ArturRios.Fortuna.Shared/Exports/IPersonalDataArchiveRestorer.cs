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
///     the part or file at fault. A restore that did not succeed left the account as it was.
/// </summary>
public sealed record ArchiveRestoreResult(
    bool Succeeded,
    string? Reason,
    IReadOnlyDictionary<string, int> Counts)
{
    public static ArchiveRestoreResult Restored(IReadOnlyDictionary<string, int> counts) => new(true, null, counts);

    public static ArchiveRestoreResult Refused(string reason) =>
        new(false, reason, new Dictionary<string, int>(StringComparer.Ordinal));
}

/// <summary>Restores a personal-data archive (docs/archive-format.md) into a user's account, all or nothing.</summary>
public interface IPersonalDataArchiveRestorer
{
    /// <summary>
    ///     Restores <paramref name="archive" />. The attachment files are stored under keys derived from
    ///     <paramref name="importId" />, so running the same import again (after the process stopped halfway) first
    ///     clears whatever the stopped run had stored.
    /// </summary>
    Task<ArchiveRestoreResult> RestoreAsync(
        long userId,
        Guid importId,
        Stream archive,
        ArchiveImportMode mode,
        CancellationToken cancellationToken);
}
