namespace ArturRios.Fortuna.WebApi.Services;

/// <summary>
///     The loop of a job that runs on a cron schedule, as <see cref="ExchangeRateSyncHostedService" /> schedules its
///     job: every matching minute since the last one considered runs, so a scheduler held up catches up.
/// </summary>
internal static class ScheduledRunLoop
{
    // How far back a held-up scheduler catches up on minutes it slept through.
    public static readonly TimeSpan MaximumCatchUp = TimeSpan.FromHours(24);

    public static async Task RunAsync(
        CronSchedule schedule,
        TimeProvider timeProvider,
        Func<CancellationToken, Task> runOnce,
        CancellationToken stoppingToken)
    {
        var lastConsidered = CronSchedule.TruncateToMinute(timeProvider.GetUtcNow());
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = timeProvider.GetUtcNow();
            var nextMinute = lastConsidered.AddMinutes(1);
            if (nextMinute > now)
            {
                await Task.Delay(nextMinute - now, timeProvider, stoppingToken);
            }

            now = timeProvider.GetUtcNow();
            // One run covers every occurrence it caught up on: each run does everything due.
            if (schedule.OccurrencesBetween(lastConsidered, now, MaximumCatchUp).Any())
            {
                await runOnce(stoppingToken);
            }

            lastConsidered = CronSchedule.TruncateToMinute(now);
        }
    }
}
