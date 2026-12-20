using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Shared.Jobs;

namespace ArturRios.Fortuna.Shared.Exports;

/// <summary>The largest archive <c>POST /api/me/data-import</c> accepts (<c>FORTUNA_ARCHIVE_IMPORT_MAX_BYTES</c>).</summary>
public sealed record ArchiveImportOptions(long MaximumBytes)
{
    public const long DefaultMaximumBytes = 2_147_483_648;
}

public static class PersonalDataImportJob
{
    public const string Type = "personal-data-import";

    /// <summary>Where an uploaded archive waits for its job.</summary>
    public static string StorageKey(Guid userPublicId, Guid importId) =>
        $"imports/archives/{userPublicId:N}/{importId:N}.zip";
}

public sealed record PersonalDataImportJobPayload(Guid ImportId);

/// <summary>
///     Where a restore stores an attachment's file: one key per import and attachment, so a later run of the same
///     import, or an erasure, can find what a run the process stopped left behind.
/// </summary>
public static class ArchiveImportFiles
{
    /// <summary>The prefix of every file an archive import stored for the user.</summary>
    public static string UserPrefix(Guid userPublicId) => $"attachments/{userPublicId:N}/import-";

    /// <summary>The prefix of every file one archive import stored.</summary>
    public static string ImportPrefix(Guid userPublicId, Guid importId) => $"{UserPrefix(userPublicId)}{importId:N}-";

    public static string Key(Guid userPublicId, Guid importId, Guid attachmentPublicId) =>
        $"{ImportPrefix(userPublicId, importId)}{attachmentPublicId:N}";
}

/// <summary>The importing account: its key, and whether it holds any record but its profile (FR-EX-17).</summary>
public sealed record DataImportOwner(long UserId, Guid UserPublicId, bool HoldsRecords);

public sealed record QueueDataImportRequest(
    Guid ImportId,
    long UserId,
    DataImportMode Mode,
    string StorageKey,
    bool Billed,
    string? CorrelationId,
    DateTimeOffset RequestedAt);

public sealed record QueueDataImportResult(Guid ImportId, Guid BackgroundJobId);

/// <summary>
///     A claimed import: what the job restores, into whom, from where, and which claim of the import this is (a run
///     the process stopped counts as one).
/// </summary>
public sealed record DataImportWorkItem(
    Guid ImportId,
    long UserId,
    Guid UserPublicId,
    ArchiveImportMode Mode,
    string StorageKey,
    int Attempt,
    bool Billed);

public enum DataImportClaimOutcome
{
    /// <summary>This run holds the import exclusively until the claim is disposed.</summary>
    Claimed = 1,

    /// <summary>No such import: erased, purged, or never queued.</summary>
    NotFound = 2,

    /// <summary>The import has finished (it may have just been stopped for too many interruptions).</summary>
    Finished = 3,

    /// <summary>Another run, in this process or another instance, is restoring the import now.</summary>
    Busy = 4
}

/// <summary>
///     The outcome of claiming an import. A claimed import stays exclusively this run's until the claim is disposed,
///     which must happen once its outcome is recorded.
/// </summary>
public sealed class DataImportClaim(
    DataImportClaimOutcome outcome,
    DataImportWorkItem? work = null,
    string? storageKey = null,
    IAsyncDisposable? hold = null) : IAsyncDisposable
{
    public DataImportClaimOutcome Outcome { get; } = outcome;

    /// <summary>The work, when <see cref="Outcome" /> is <see cref="DataImportClaimOutcome.Claimed" />.</summary>
    public DataImportWorkItem? Work { get; } = work;

    /// <summary>The stored archive of an import found finished, for the job to make sure it is gone.</summary>
    public string? StorageKey { get; } = storageKey;

    public ValueTask DisposeAsync() => hold?.DisposeAsync() ?? ValueTask.CompletedTask;
}

public sealed record DataImportSnapshot(
    Guid Id,
    DataImportMode Mode,
    DataImportStatus Status,
    IReadOnlyDictionary<string, int>? Counts,
    string? Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ExpiresAt);

public interface IDataImportStore
{
    /// <summary>The acting user's account, or null when the profile is gone.</summary>
    Task<DataImportOwner?> FindOwnerAsync(Guid userPublicId, CancellationToken cancellationToken);

    /// <summary>Records the import and its background job, pending.</summary>
    Task<QueueDataImportResult> QueueAsync(QueueDataImportRequest request, CancellationToken cancellationToken);

    /// <summary>
    ///     Claims the import for one run: exclusively, so no two runs ever restore it at once (the restorer's
    ///     precondition), and with a committed, guarded Pending → Running transition. An import found running whose run
    ///     is gone (the process stopped) is claimed again; one interrupted too often is failed instead.
    /// </summary>
    Task<DataImportClaim> ClaimAsync(Guid importId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    ///     Whether the import's restore committed: the restore writes the import's audit entry in its own transaction,
    ///     so a run that stopped after the commit and before recording the outcome left that marker.
    /// </summary>
    Task<bool> IsRestoredAsync(Guid importId, CancellationToken cancellationToken);

    /// <summary>Completes a running import; <paramref name="counts" /> null records them as unknown.</summary>
    Task<JobTransitionOutcome> CompleteAsync(
        Guid importId,
        IReadOnlyDictionary<string, int>? counts,
        DateTimeOffset completedAt,
        TimeSpan retention,
        CancellationToken cancellationToken);

    Task<JobTransitionOutcome> FailAsync(
        Guid importId,
        string reason,
        DateTimeOffset failedAt,
        TimeSpan retention,
        CancellationToken cancellationToken);

    Task<DataImportSnapshot?> FindOwnedAsync(
        Guid userPublicId,
        Guid importId,
        CancellationToken cancellationToken);
}

/// <summary>Reads what an archive says about its attachments' size, for the quota (FR-BL-14).</summary>
public interface IPersonalDataArchiveInspector
{
    /// <summary>
    ///     The uncompressed sizes the ZIP's central directory declares for its <c>attachments/</c> entries, read without
    ///     inflating anything; null when the stream is not a ZIP this server reads (the job refuses it with its reason).
    ///     The stream must be seekable; it is left open, at its start.
    /// </summary>
    long? DeclaredAttachmentBytes(Stream archive);

    /// <summary>
    ///     The bytes the archive's attachment records declare (<c>sizeInBytes</c>), the ones listed in
    ///     <c>missingAttachments</c> excepted; null when the archive cannot be read that far (the restore refuses it
    ///     with its reason). The stream is left open.
    /// </summary>
    Task<long?> RecordedAttachmentBytesAsync(Stream archive, CancellationToken cancellationToken);
}
