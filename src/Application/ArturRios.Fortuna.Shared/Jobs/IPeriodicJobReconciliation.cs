namespace ArturRios.Fortuna.Shared.Jobs;

/// <summary>
///     A reconciliation run while the instance serves, not only when it starts: it finds work that no run holds and no
///     queue of this instance will reach (left by an instance that stopped during a deploy), puts its background jobs
///     back and answers their ids for the queue.
/// </summary>
public interface IPeriodicJobReconciliation
{
    /// <summary>
    ///     Puts back the work no run holds whose last change is no later than <paramref name="idleSince" />, so work
    ///     an instance queued a moment ago is left to it, and answers the background jobs to queue.
    /// </summary>
    Task<IReadOnlyList<Guid>> ReconcileIdleAsync(DateTimeOffset idleSince, CancellationToken cancellationToken);
}
