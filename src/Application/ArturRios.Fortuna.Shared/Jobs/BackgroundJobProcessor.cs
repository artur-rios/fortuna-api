using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Output;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Shared.Jobs;

public sealed class BackgroundJobProcessor(
    IBackgroundJobStore store,
    IEnumerable<IBackgroundJobHandler> handlers,
    TimeProvider timeProvider,
    ILogger<BackgroundJobProcessor> logger,
    IServiceScopeFactory? scopes = null)
{
    private readonly IReadOnlyDictionary<string, IBackgroundJobHandler> handlers = handlers.ToDictionary(
        handler => handler.JobType,
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Runs the job. A deadlock aborts only its transaction: the job (left running) runs once more in a new scope, so
    ///     with a fresh context; a second deadlock propagates to the host, which counts it as a failed attempt.
    /// </summary>
    public async Task ProcessAsync(Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            await ProcessOnceAsync(jobId, cancellationToken);
        }
        catch (Exception exception) when (scopes is not null && SyncDeadlock.IsDeadlock(exception))
        {
            logger.LogWarning(exception, "A database deadlock aborted background job {JobId}; it runs once more", jobId);
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BackgroundJobProcessor>()
                .ProcessOnceAsync(jobId, cancellationToken);
        }
    }

    private async Task ProcessOnceAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var job = await store.FindAsync(jobId, cancellationToken);
        if (job is null || job.State is BackgroundJobState.Succeeded or BackgroundJobState.Failed)
        {
            return;
        }

        // A job found running was interrupted by an earlier attempt of this process; it resumes.
        if (job.State == BackgroundJobState.Pending)
        {
            job.Start(timeProvider.GetUtcNow());
            await store.SaveAsync(job, cancellationToken);
        }

        ProcessOutput output;
        try
        {
            output = handlers.TryGetValue(job.Type, out var handler)
                ? await handler.ExecuteAsync(job.Payload, cancellationToken)
                : ProcessOutput.New.WithError(BackgroundJobMessages.HandlerNotRegistered(job.Type));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            job.Requeue();
            await TrySaveRequeueAsync(job);
            throw;
        }
        catch (BackgroundJobRetryException exception)
        {
            // The handler's work could not go on for a reason that passes: the job waits on the queue again, which
            // the host backs off and bounds, and the handler bounds how often its work may be tried.
            logger.LogWarning(exception, "Background job {JobId} of type {JobType} will be retried", job.Id, job.Type);
            job = await TryFindAsync(jobId) ?? job;
            job.Requeue();
            await TrySaveRequeueAsync(job);
            throw;
        }
        catch (Exception exception) when (SyncDeadlock.IsDeadlock(exception))
        {
            // The job stays running, which the next attempt resumes.
            throw;
        }
        catch (Exception exception)
        {
            // Last resort: handlers report expected failures as errors, so this is a defect.
            logger.LogError(exception, "Background job {JobId} of type {JobType} threw", job.Id, job.Type);
            output = ProcessOutput.New.WithError(exception.Message);
        }

        // A handler's store may discard its pending work with ChangeTracker.Clear(), which also
        // detaches this job; recording the outcome on a detached entity would save nothing and
        // leave the job running. Reading it again returns the tracked instance when there is one.
        job = await store.FindAsync(jobId, CancellationToken.None) ?? job;
        if (output.Success)
        {
            job.Succeed(timeProvider.GetUtcNow());
        }
        else
        {
            job.Fail(string.Join(" ", output.Errors), timeProvider.GetUtcNow());
        }

        // The outcome is already decided; stopping the host must not leave it unrecorded.
        await store.SaveAsync(job, CancellationToken.None);
    }

    private async Task<BackgroundJob?> TryFindAsync(Guid jobId)
    {
        try
        {
            // A handler's store may have detached the job (see below): the tracked instance is the one to save.
            return await store.FindAsync(jobId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not read background job {JobId} again", jobId);

            return null;
        }
    }

    private async Task TrySaveRequeueAsync(BackgroundJob job)
    {
        try
        {
            await store.SaveAsync(job, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // Startup recovery requeues jobs left running, so the job is not lost.
            logger.LogWarning(exception, "Could not persist the requeue of background job {JobId}", job.Id);
        }
    }
}
