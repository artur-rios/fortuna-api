namespace ArturRios.Fortuna.Shared.Jobs;

/// <summary>
///     A start-up step beside <see cref="IBackgroundJobStore.RecoverAsync" />: it puts back the background jobs whose
///     work is still unfinished although the job itself finished, and answers their ids for the queue.
/// </summary>
public interface IBackgroundJobReconciliation
{
    Task<IReadOnlyList<Guid>> ReconcileAsync(CancellationToken cancellationToken);
}

/// <summary>
///     What an instance does when it starts: requeues every job left pending or running, then lets each
///     reconciliation reopen the jobs it finds unfinished. Answers the ids to put on the in-memory queue.
/// </summary>
public sealed class BackgroundJobRecovery(
    IBackgroundJobStore store,
    IEnumerable<IBackgroundJobReconciliation> reconciliations)
{
    public async Task<IReadOnlyList<Guid>> RecoverAsync(CancellationToken cancellationToken)
    {
        var jobIds = (await store.RecoverAsync(cancellationToken)).Select(job => job.Id).ToList();
        foreach (var reconciliation in reconciliations)
        {
            jobIds.AddRange(await reconciliation.ReconcileAsync(cancellationToken));
        }

        return jobIds.Distinct().ToArray();
    }
}
