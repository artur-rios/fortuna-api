namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>What a replay's receipt claim found: the replay is this request's to run, already answered, or running.</summary>
public enum ReplayClaimOutcome
{
    Claimed,
    Answered,
    InProgress
}

/// <summary>The answer of a replay, kept so a second delivery gets it again: status, the headers kept and the body.</summary>
public sealed record StoredReplay(int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body);

/// <summary>The outcome of a claim, with the stored answer when it is <see cref="ReplayClaimOutcome.Answered" />.</summary>
public sealed record ReplayClaim(ReplayClaimOutcome Outcome, StoredReplay? Answer)
{
    /// <summary>
    ///     When a <see cref="ReplayClaimOutcome.Claimed" /> claim was made, as stored: it names this delivery's claim, so
    ///     renewing or releasing it never touches a claim another delivery took over.
    /// </summary>
    public DateTimeOffset ClaimedAt { get; init; }
}

/// <summary>
///     What a replay applied, read from the account's journal and stored mappings under its replay id: the versions of
///     the records it changed (and of the server records it superseded to), the records it removed, and its superseded
///     mappings (device id → server id).
/// </summary>
public sealed record SyncVersions(
    IReadOnlyDictionary<Guid, long> Versions,
    IReadOnlyCollection<Guid> Purged,
    IReadOnlyDictionary<Guid, Guid> Superseded)
{
    /// <summary>
    ///     The account sequences its journal rows hold, when they are one unbroken run that names every record of the
    ///     answer; null otherwise. An answer too long to list names it.
    /// </summary>
    public SyncRange? Range { get; init; }

    /// <summary>
    ///     The ids of <see cref="Versions" /> the replay did not write (R35): a record a later write took the row of, and
    ///     a superseding record the replay did not change. Their versions come without bodies.
    /// </summary>
    public IReadOnlyCollection<Guid> Observed { get; init; } = [];

    /// <summary>Whether a journal row or a stored mapping carries the replay id: the replay applied something.</summary>
    public bool Applied => Versions.Count > 0 || Purged.Count > 0 || Superseded.Count > 0;
}

/// <summary>The replay receipts' constants: how long a claim holds and which answers are kept.</summary>
public static class ReplayReceipts
{
    /// <summary>How long a claim without an answer holds; an older one was left by a delivery that died, and is taken over.</summary>
    public static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How often a running delivery renews its claim.</summary>
    public static readonly TimeSpan ClaimRenewal = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Whether an answer with <paramref name="status" /> is kept as the replay's receipt: a success, or a refusal the
    ///     device would get again (400, 403, 404, 409, 412, 413, 422). Never one it retries (401, 402, 408, 429, 5xx):
    ///     those release the claim, so a later delivery runs the write.
    /// </summary>
    public static bool IsKept(int status) =>
        status is (>= 200 and < 300) or 400 or 403 or 404 or 409 or 412 or 413 or 422;
}

/// <summary>
///     The receipts of replayed writes (<c>replay_receipt</c>), per account: a replay is claimed before it runs and
///     completed with its answer, so a second delivery of it is answered, not applied again. Each call works on an
///     isolated context of its own, outside the request's transactions.
/// </summary>
public interface IReplayReceiptStore
{
    /// <summary>
    ///     Claims the replay <paramref name="replayId" /> of the account whose profile has the public id
    ///     <paramref name="accountId" />: a new claim, or one older than <see cref="ReplayReceipts.ClaimTimeout" />
    ///     taken over, is <see cref="ReplayClaimOutcome.Claimed" />; a completed one is
    ///     <see cref="ReplayClaimOutcome.Answered" /> with its answer; a younger claim is
    ///     <see cref="ReplayClaimOutcome.InProgress" />. Another account's receipt of the same replay id is never seen.
    /// </summary>
    Task<ReplayClaim> ClaimAsync(Guid accountId, string replayId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    ///     What the replay applied in the account (the crash rule): the journal rows carrying its replay id, its stored
    ///     superseded mappings, and the current version of every mapping's server record the rows do not name. When it
    ///     applied anything, each of <paramref name="assignedIds" /> named by none of those is added as its record is now
    ///     (a later write moved its journal row to itself): at its current version, or removed; an id with no row stays
    ///     out (the replay never made it).
    /// </summary>
    Task<SyncVersions> AppliedAsync(
        Guid accountId,
        string replayId,
        IReadOnlyCollection<Guid> assignedIds,
        CancellationToken cancellationToken);

    /// <summary>
    ///     Renews this delivery's claim made (or last renewed) at <paramref name="claimedAt" />: the new claim time, or
    ///     null when the claim is no longer this delivery's (completed, released or taken over).
    /// </summary>
    Task<DateTimeOffset?> RenewAsync(
        Guid accountId,
        string replayId,
        DateTimeOffset claimedAt,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>Keeps <paramref name="answer" /> as the replay's receipt; a receipt already completed keeps its answer.</summary>
    Task CompleteAsync(
        Guid accountId,
        string replayId,
        StoredReplay answer,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    ///     Removes this delivery's claim, made (or last renewed) at <paramref name="claimedAt" />, unless it was completed
    ///     or another delivery took it over: a later delivery runs the write.
    /// </summary>
    Task ReleaseAsync(Guid accountId, string replayId, DateTimeOffset claimedAt, CancellationToken cancellationToken);
}
