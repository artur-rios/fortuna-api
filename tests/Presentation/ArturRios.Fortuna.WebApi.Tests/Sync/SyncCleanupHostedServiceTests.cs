using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Services;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

public sealed class SyncCleanupHostedServiceTests
{
    [UnitFact]
    public async Task GivenSyncOff_WhenStarted_ThenStopsAtOnceAndResolvesNothing()
    {
        var scopes = new CountingScopeFactory();
        using var service = new SyncCleanupHostedService(
            SyncOptions.Disabled, scopes, TimeProvider.System, NullLogger<SyncCleanupHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, scopes.Created);
    }

    [UnitFact]
    public void GivenSchedule_WhenRead_ThenDailyAt0330Utc()
    {
        Assert.True(SyncCleanupHostedService.Schedule.Matches(DateTimeOffset.Parse("2026-12-19T03:30:00Z")));
        Assert.False(SyncCleanupHostedService.Schedule.Matches(DateTimeOffset.Parse("2026-12-19T03:31:00Z")));
        Assert.False(SyncCleanupHostedService.Schedule.Matches(DateTimeOffset.Parse("2026-12-19T03:30:00-03:00")));
    }

    [UnitFact]
    public async Task GivenPaymentsOffAndSyncOn_WhenStarted_ThenItRuns()
    {
        // Payments are not this service's business: with sync on it stays in its loop, waiting for 03:30.
        var scopes = new CountingScopeFactory();
        using var service = new SyncCleanupHostedService(
            new SyncOptions(true, 180, 90), scopes, TimeProvider.System, NullLogger<SyncCleanupHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(200);

        Assert.False(service.ExecuteTask!.IsCompleted);
        await service.StopAsync(CancellationToken.None);
    }

    [UnitFact]
    public async Task GivenRunFails_WhenRunOnce_ThenTheServiceKeepsGoing()
    {
        var scopes = new CountingScopeFactory();
        using var service = new SyncCleanupHostedService(
            new SyncOptions(true, 180, 90), scopes, TimeProvider.System, NullLogger<SyncCleanupHostedService>.Instance);

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, scopes.Created);
    }

    /// <summary>Counts the scopes asked for; each provides nothing, so resolving the run fails.</summary>
    private sealed class CountingScopeFactory : IServiceScopeFactory
    {
        public int Created { get; private set; }

        public IServiceScope CreateScope()
        {
            Created++;

            return new ServiceCollection().BuildServiceProvider().CreateScope();
        }
    }
}
