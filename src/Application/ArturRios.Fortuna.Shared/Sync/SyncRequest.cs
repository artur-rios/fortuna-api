using ArturRios.Fortuna.Domain.Sync;

namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>The version a write expects its record to be at (<c>If-Match</c>).</summary>
public sealed record SyncExpectation(Guid PublicId, long BaseVersion);

/// <summary>
///     The account sequences a request's journal rows took: every row after <see cref="After" />, up to and including
///     <see cref="Through" />.
/// </summary>
public sealed record SyncRange(long After, long Through);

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
    private readonly HashSet<Guid> storedSuperseded = [];
    private long removals;

    /// <summary>The acting profile's public id.</summary>
    public Guid? AccountId { get; set; }

    /// <summary>The account's user id, set instead of <see cref="AccountId" /> by a job that knows only that.</summary>
    public long? UserId { get; set; }

    public string? ReplayId { get; set; }

    /// <summary>
    ///     Whether the answer is a replay's stored one (its receipt, or the crash rule's): its sync headers stand as
    ///     written, not as this request's own state would write them.
    /// </summary>
    public bool Replayed { get; set; }

    /// <summary>The ids the request assigned (<c>Fortuna-Assigned-Ids</c>), whatever the sync setting.</summary>
    public AssignedIds AssignedIds { get; set; } = AssignedIds.None;

    public SyncExpectation? Expected { get; set; }

    /// <summary>Whether <see cref="Expected" /> was checked under the account's counter lock and held.</summary>
    public bool ExpectationVerified { get; set; }

    /// <summary>The journal sequence each record written got; the latest wins.</summary>
    public IReadOnlyDictionary<Guid, long> Versions => versions;

    /// <summary>The records the writes removed, in the order they were removed.</summary>
    public IReadOnlyCollection<Guid> Purged =>
        purged.OrderBy(removal => removal.Value).Select(removal => removal.Key).ToArray();

    /// <summary>How many records the writes changed: versions plus purged, counted without ordering them.</summary>
    public int ChangeCount => versions.Count + purged.Count;

    /// <summary>
    ///     The device ids of <see cref="AssignedIds" />' superseded mappings already stored with the replay id
    ///     (<c>sync_superseded</c>) by a transaction that committed: each is stored once.
    /// </summary>
    public IReadOnlyCollection<Guid> StoredSuperseded => storedSuperseded;

    /// <summary>The account sequences the writes took, null when they journaled nothing on the account.</summary>
    public SyncRange? Range { get; private set; }

    /// <summary>Whether a batch did not follow the one before it (another writer's rows may lie between them).</summary>
    public bool RangeBroken { get; private set; }

    /// <summary>
    ///     The exchange rates' sequence when the answer was written, read only for an answer that names its range: the
    ///     range's feed cursor carries it.
    /// </summary>
    public long? RangeRateSequence { get; set; }

    /// <summary>
    ///     Notes that a batch of the account's journal rows took the sequences <paramref name="first" /> to
    ///     <paramref name="last" />. A batch that does not start right after the one before it breaks the range: the
    ///     request committed more than once and released the account's counter in between (materialization commits
    ///     each occurrence), so another writer's rows may lie inside it, and the answer lists its records instead (R36).
    /// </summary>
    public void Sequenced(long first, long last)
    {
        if (Range is { } range && first != range.Through + 1)
        {
            RangeBroken = true;
        }

        Range = new SyncRange(Range?.After ?? first - 1, last);
    }

    /// <summary>
    ///     Starts another attempt of the work (a deadlock retry): the aborted attempt's writes were rolled back, so
    ///     what they recorded is forgotten, the natural keys it superseded and the mappings it stored included.
    /// </summary>
    public void BeginAttempt()
    {
        versions.Clear();
        purged.Clear();
        storedSuperseded.Clear();
        ExpectationVerified = false;
        AssignedIds.ForgetSuperseded();
        Range = null;
        RangeBroken = false;
    }

    /// <summary>Whether the request's writes journaled <paramref name="publicId" /> (changed or removed it).</summary>
    public bool Wrote(Guid publicId) => versions.ContainsKey(publicId) || purged.ContainsKey(publicId);

    /// <summary>
    ///     Names a record the answer reports without the request having changed it (a create answered as already
    ///     applied, a natural key's server record) at its current <paramref name="version" />; the larger of it and a
    ///     version the request recorded is kept.
    /// </summary>
    public void Observed(Guid publicId, long version) =>
        versions[publicId] = versions.TryGetValue(publicId, out var recorded) ? Math.Max(recorded, version) : version;

    /// <summary>Notes that the mappings of <paramref name="deviceIds" /> were stored by a transaction that committed.</summary>
    public void SupersededStored(IEnumerable<Guid> deviceIds) => storedSuperseded.UnionWith(deviceIds);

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
