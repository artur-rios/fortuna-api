using ArturRios.Fortuna.Shared.Jobs;
using ArturRios.Fortuna.WebApi.Services;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.WebApi.Tests;

public sealed class PeriodicJobReconciliationServiceTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    [UnitFact]
    public void GivenTheDefaultService_WhenItsIntervalIsRead_ThenItIsFiveMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), PeriodicJobReconciliationService.DefaultInterval);
    }

    [UnitFact]
    public async Task GivenIdleWork_WhenAnIntervalPasses_ThenItsJobsAreQueuedAndOnlyIdleWorkIsAskedFor()
    {
        var job = Guid.NewGuid();
        var reconciliation = new RecordingReconciliation([job]);
        var queue = new BackgroundJobQueue(4);
        using var service = Service(queue, reconciliation);
        var started = DateTimeOffset.UtcNow;

        await service.StartAsync(CancellationToken.None);
        var queued = await queue.DequeueAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(job, queued);
        Assert.True(reconciliation.IdleSince[0] <= DateTimeOffset.UtcNow - Interval);
        Assert.True(reconciliation.IdleSince[0] >= started - Interval);
    }

    [UnitFact]
    public async Task GivenASweepThatFails_WhenTheNextIntervalPasses_ThenTheServiceSweepsAgain()
    {
        var job = Guid.NewGuid();
        var reconciliation = new RecordingReconciliation([job], failures: 1);
        var queue = new BackgroundJobQueue(4);
        using var service = Service(queue, reconciliation);

        await service.StartAsync(CancellationToken.None);
        var queued = await queue.DequeueAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(job, queued);
        Assert.True(reconciliation.IdleSince.Count >= 2);
    }

    private static PeriodicJobReconciliationService Service(
        IBackgroundJobQueue queue,
        IPeriodicJobReconciliation reconciliation)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => reconciliation);
        var provider = services.BuildServiceProvider();

        return new PeriodicJobReconciliationService(
            queue,
            provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<PeriodicJobReconciliationService>.Instance,
            Interval);
    }

    private sealed class RecordingReconciliation(IReadOnlyList<Guid> jobs, int failures = 0) : IPeriodicJobReconciliation
    {
        private int remainingFailures = failures;

        public List<DateTimeOffset> IdleSince { get; } = [];

        public Task<IReadOnlyList<Guid>> ReconcileIdleAsync(DateTimeOffset idleSince, CancellationToken cancellationToken)
        {
            lock (IdleSince)
            {
                IdleSince.Add(idleSince);
            }

            return remainingFailures-- > 0
                ? Task.FromException<IReadOnlyList<Guid>>(new IOException("database unavailable"))
                : Task.FromResult(jobs);
        }
    }
}
