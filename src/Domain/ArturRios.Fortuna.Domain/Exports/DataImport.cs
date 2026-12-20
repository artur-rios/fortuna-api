using ArturRios.Fortuna.Domain.Guards;
using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Fortuna.Domain.Users;

namespace ArturRios.Fortuna.Domain.Exports;

/// <summary>How an archive meets the account it is restored into (FR-EX-17).</summary>
public enum DataImportMode : short
{
    Empty = 1,
    Replace = 2
}

public enum DataImportStatus : short
{
    Pending = 1,
    Running = 2,
    Completed = 3,
    Failed = 4
}

/// <summary>
///     The job record of a personal-data archive import (FR-EX-16): the uploaded archive waiting under
///     <see cref="StorageKey" />, the job's status and its outcome, the records restored per part or the reason it
///     failed. Like an export, a finished import stays readable until <see cref="ExpiresAt" />.
/// </summary>
public sealed class DataImport
{
    private DataImport()
    {
    }

    public DataImport(
        UserProfile user,
        Guid publicId,
        DataImportMode mode,
        string storageKey,
        bool billed,
        DateTimeOffset createdAt)
    {
        User = user ?? throw new ArgumentNullException(nameof(user));
        if (publicId == Guid.Empty)
        {
            throw new ArgumentException("An import identifier is required.", nameof(publicId));
        }

        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        PublicId = publicId;
        UserId = user.Id;
        Mode = mode;
        StorageKey = BoundedText.Required(storageKey, 500, nameof(storageKey));
        Billed = billed;
        Status = DataImportStatus.Pending;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public long Id { get; private set; }
    public Guid PublicId { get; private set; }
    public long UserId { get; private set; }
    public UserProfile User { get; private set; } = null!;
    public Guid? BackgroundJobId { get; private set; }
    public BackgroundJob? BackgroundJob { get; private set; }
    public DataImportMode Mode { get; private set; }

    /// <summary>
    ///     Whether the request came from a user the billing gates apply to (a Heimdall user, not the local account or
    ///     an administrator): with payments on, the plan's attachment allowance then applies to the job as it did to
    ///     the request (FR-BL-14).
    /// </summary>
    public bool Billed { get; private set; }
    public DataImportStatus Status { get; private set; }

    /// <summary>Where the uploaded archive waits for the job; it is deleted once the job has finished.</summary>
    public string StorageKey { get; private set; } = string.Empty;

    /// <summary>The records restored per part, as a JSON object, or null when they are not known.</summary>
    public string? CountsJson { get; private set; }

    public string? Reason { get; private set; }

    /// <summary>How many times a job claimed the import: a run the process stopped counts as one.</summary>
    public int Attempts { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>When the finished import's handle stops answering; null until it finishes.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    private JobPhase Phase => Status switch
    {
        DataImportStatus.Pending => JobPhase.Pending,
        DataImportStatus.Running => JobPhase.Running,
        DataImportStatus.Completed => JobPhase.Finished,
        _ => JobPhase.Failed
    };

    public void AttachBackgroundJob(BackgroundJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (BackgroundJobId.HasValue)
        {
            throw new InvalidOperationException("The import already has a background job.");
        }

        BackgroundJob = job;
        BackgroundJobId = job.Id;
    }

    /// <summary>
    ///     A run claims the import: a pending one starts, and a running one whose run stopped (the process died) is
    ///     claimed again. Each claim is counted, so an import the process keeps stopping on can be failed.
    /// </summary>
    public void Start(DateTimeOffset startedAt)
    {
        if (Status is not (DataImportStatus.Pending or DataImportStatus.Running))
        {
            throw new InvalidOperationException("Only an unfinished import can be claimed.");
        }

        Status = DataImportStatus.Running;
        Attempts++;
        UpdatedAt = startedAt;
    }

    public void Complete(string? countsJson, DateTimeOffset completedAt, TimeSpan retention)
    {
        JobLifecycle.EnsureCanComplete(Phase, "import");
        EnsureRetention(retention);
        CountsJson = string.IsNullOrWhiteSpace(countsJson) ? null : countsJson;
        Reason = null;
        Status = DataImportStatus.Completed;
        UpdatedAt = completedAt;
        ExpiresAt = completedAt.Add(retention);
    }

    public void Fail(string? reason, DateTimeOffset failedAt, TimeSpan retention)
    {
        JobLifecycle.EnsureCanFail(Phase, "import");
        EnsureRetention(retention);
        Reason = JobLifecycle.FailureReason(reason);
        Status = DataImportStatus.Failed;
        UpdatedAt = failedAt;
        ExpiresAt = failedAt.Add(retention);
    }

    private static void EnsureRetention(TimeSpan retention)
    {
        if (retention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retention));
        }
    }
}
