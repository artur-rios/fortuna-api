using ArturRios.Fortuna.Shared.Billing;

namespace ArturRios.Fortuna.WebApi.Services;

/// <summary>
///     Runs <see cref="BillingRun" /> once a day at 03:00 UTC (UC-91), as <see cref="ExchangeRateSyncHostedService" />
///     schedules its job: every matching minute since the last one considered runs, so a scheduler held up catches up.
///     With payments off it stops at once and touches nothing. A run that fails is logged and the next day's run does
///     what is due then.
/// </summary>
public sealed class BillingRunHostedService(
    BillingOptions options,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<BillingRunHostedService> logger) : BackgroundService
{
    public const string Cron = "0 3 * * *";

    public static CronSchedule Schedule { get; } = CronSchedule.TryParse(Cron, out var schedule, out var error)
        ? schedule
        : throw new InvalidOperationException(error);

    /// <summary>Runs the billing run once, now, in a scope of its own; never throws but for cancellation.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BillingRun>()
                .ExecuteAsync(timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The type alone: a message may quote what the database was given.
            logger.LogError("The daily billing run failed ({Failure}); the next run does what is due",
                exception.GetType().Name);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.PaymentsEnabled)
        {
            return;
        }

        await ScheduledRunLoop.RunAsync(Schedule, timeProvider, RunOnceAsync, stoppingToken);
    }
}
