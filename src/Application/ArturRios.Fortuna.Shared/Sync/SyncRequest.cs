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

    // Each removed record with when it was removed: a save can record thousands (a cascade), so each check is O(1);
    // the order is rebuilt once, when the response reads it.
    private readonly Dictionary<Guid, long> purged = [];
    private long removals;

    /// <summary>The acting profile's public id.</summary>
    public Guid? AccountId { get; set; }

    /// <summary>The account's user id, set instead of <see cref="AccountId" /> by a job that knows only that.</summary>
    public long? UserId { get; set; }

    public string? ReplayId { get; set; }

    /// <summary>The ids the request assigned (<c>Fortuna-Assigned-Ids</c>), whatever the sync setting.</summary>
    public AssignedIds AssignedIds { get; set; } = AssignedIds.None;

    public SyncExpectation? Expected { get; set; }
    public bool ExpectationVerified { get; set; }

    /// <summary>The journal sequence each record written got; the latest wins.</summary>
    public IReadOnlyDictionary<Guid, long> Versions => versions;

    /// <summary>The records the writes removed, in the order they were removed.</summary>
    public IReadOnlyCollection<Guid> Purged =>
        purged.OrderBy(removal => removal.Value).Select(removal => removal.Key).ToArray();

    /// <summary>
    ///     Starts another attempt of the work (a deadlock retry): the aborted attempt's writes were rolled back, so
    ///     what they recorded is forgotten, the natural keys it superseded included.
    /// </summary>
    public void BeginAttempt()
    {
        versions.Clear();
        purged.Clear();
        ExpectationVerified = false;
        AssignedIds.ForgetSuperseded();
    }

    public void Recorded(Guid publicId, long sequence, SyncChangeKind kind)
    {
        if (kind == SyncChangeKind.Purge)
        {
            versions.Remove(publicId);
            purged.TryAdd(publicId, removals++);

            return;
        }

        purged.Remove(publicId);
        versions[publicId] = sequence;
    }
}
