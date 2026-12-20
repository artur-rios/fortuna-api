using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.WebApi.Services;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

public sealed class BillingRunHostedServiceTests
{
    [UnitFact]
    public async Task GivenPaymentsOff_WhenStarted_ThenItStopsAtOnceAndResolvesNothing()
    {
        var scopes = new CountingScopeFactory();
        using var service = new BillingRunHostedService(
            BillingOptions.Disabled, scopes, TimeProvider.System, NullLogger<BillingRunHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, scopes.Created);
    }

    [UnitFact]
    public void GivenSchedule_WhenRead_ThenDailyAtThreeUtc()
    {
        Assert.True(BillingRunHostedService.Schedule.Matches(DateTimeOffset.Parse("2026-12-19T03:00:00Z")));
        Assert.False(BillingRunHostedService.Schedule.Matches(DateTimeOffset.Parse("2026-12-19T03:01:00Z")));
        Assert.False(BillingRunHostedService.Schedule.Matches(DateTimeOffset.Parse("2026-12-19T03:00:00-03:00")));
    }

    [UnitFact]
    public async Task GivenRunFails_WhenRunOnce_ThenTheServiceKeepsGoing()
    {
        var scopes = new CountingScopeFactory();
        using var service = new BillingRunHostedService(
            new BillingOptions(true, 30, 7, new Uri("https://hermes.test/"), "key"),
            scopes,
            TimeProvider.System,
            NullLogger<BillingRunHostedService>.Instance);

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
