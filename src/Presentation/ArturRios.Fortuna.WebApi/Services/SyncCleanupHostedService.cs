using ArturRios.Fortuna.Shared.Sync;

namespace ArturRios.Fortuna.WebApi.Services;

/// <summary>
///     Runs <see cref="SyncCleanup" /> once a day at 03:30 UTC, on <see cref="BillingRunHostedService" />'s schedule
///     loop: every matching minute since the last one considered runs, so a scheduler held up catches up. With sync
///     off it stops at once and touches nothing; payments are no concern of it. A run that fails is logged and the
///     next day's run does what is due then.
/// </summary>
public sealed class SyncCleanupHostedService(
    SyncOptions options,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<SyncCleanupHostedService> logger) : BackgroundService
{
    public const string Cron = "30 3 * * *";

    public static CronSchedule Schedule { get; } = CronSchedule.TryParse(Cron, out var schedule, out var error)
        ? schedule
        : throw new InvalidOperationException(error);

    /// <summary>Runs the clean-up once, now, in a scope of its own; never throws but for cancellation.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SyncCleanup>()
                .ExecuteAsync(timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The type alone: a message may quote what the database was given.
            logger.LogError("The daily sync clean-up failed ({Failure}); the next run does what is due",
                exception.GetType().Name);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        await ScheduledRunLoop.RunAsync(Schedule, timeProvider, RunOnceAsync, stoppingToken);
    }
}
