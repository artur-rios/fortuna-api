using ArturRios.Fortuna.Shared.Jobs;

namespace ArturRios.Fortuna.WebApi.Services;

/// <summary>
///     Runs the periodic reconciliations (<see cref="IPeriodicJobReconciliation" />) every <see cref="DefaultInterval" />
///     while the instance serves, beside the start-up recovery: work left by a run whose connection or instance went
///     away is queued again without waiting for a restart. Only work unchanged for a whole interval is asked for, so
///     what an instance queued a moment ago stays its own.
/// </summary>
public sealed class PeriodicJobReconciliationService(
    IBackgroundJobQueue queue,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<PeriodicJobReconciliationService> logger,
    TimeSpan interval) : BackgroundService
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(5);

    public PeriodicJobReconciliationService(
        IBackgroundJobQueue queue,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<PeriodicJobReconciliationService> logger)
        : this(queue, scopeFactory, timeProvider, logger, DefaultInterval)
    {
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, timeProvider, stoppingToken);
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // A failed sweep is tried again at the next interval; the instance keeps serving.
                logger.LogError(exception, "Periodic background job reconciliation failed");
            }
        }
    }

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var idleSince = timeProvider.GetUtcNow() - interval;
        foreach (var reconciliation in scope.ServiceProvider.GetServices<IPeriodicJobReconciliation>())
        {
            var jobs = await reconciliation.ReconcileIdleAsync(idleSince, cancellationToken);
            foreach (var job in jobs)
            {
                await queue.EnqueueAsync(job, cancellationToken);
            }

            if (jobs.Count > 0)
            {
                logger.LogInformation("Periodic reconciliation queued {JobCount} background jobs again", jobs.Count);
            }
        }
    }
}
