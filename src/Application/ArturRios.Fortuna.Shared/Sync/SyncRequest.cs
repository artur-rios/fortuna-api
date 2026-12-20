using ArturRios.Fortuna.Domain.Sync;

namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>The version a write expects its record to be at (<c>If-Match</c>).</summary>
public sealed record SyncExpectation(Guid PublicId, long BaseVersion);

/// <summary>
///     The sync state of one request or one background job's account: whose counter its writes lock, the replay it
///     carries, the version it expects, and the versions its writes got. A request keeps it in
///     <c>HttpContext.Items</c>, a job in <see cref="SyncAccountScope" />.
/// </summary>
public sealed class SyncRequest
{
    private readonly Dictionary<Guid, long> versions = [];
    private readonly List<Guid> purged = [];

    /// <summary>The acting profile's public id.</summary>
    public Guid? AccountId { get; set; }

    /// <summary>The account's user id, set instead of <see cref="AccountId" /> by a job that knows only that.</summary>
    public long? UserId { get; set; }

    public string? ReplayId { get; set; }
    public SyncExpectation? Expected { get; set; }
    public bool ExpectationVerified { get; set; }

    /// <summary>The journal sequence each record written got; the latest wins.</summary>
    public IReadOnlyDictionary<Guid, long> Versions => versions;

    /// <summary>The records the writes removed, in the order they were removed.</summary>
    public IReadOnlyCollection<Guid> Purged => purged;

    /// <summary>
    ///     Starts another attempt of the work (a deadlock retry): the aborted attempt's writes were rolled back, so
    ///     what they recorded is forgotten.
    /// </summary>
    public void BeginAttempt()
    {
        versions.Clear();
        purged.Clear();
        ExpectationVerified = false;
    }

    public void Recorded(Guid publicId, long sequence, SyncChangeKind kind)
    {
        if (kind == SyncChangeKind.Purge)
        {
            versions.Remove(publicId);
            if (!purged.Contains(publicId))
            {
                purged.Add(publicId);
            }

            return;
        }

        purged.Remove(publicId);
        versions[publicId] = sequence;
    }
}
