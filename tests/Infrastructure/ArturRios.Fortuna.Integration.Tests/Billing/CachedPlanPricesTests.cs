using ArturRios.Billing;
using ArturRios.Fortuna.Integration.Billing;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Integration.Tests.Billing;

public sealed class CachedPlanPricesTests
{
    private static readonly IReadOnlyList<Price> Prices =
        [new("sync", BillingCycles.Monthly, [new PriceAmount(1990, "BRL")])];

    [UnitFact]
    public async Task GivenFreshPrices_WhenReadWithinAnHour_ThenProviderCalledOnce()
    {
        var (cache, provider, clock) = Build();
        await cache.GetAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(59));
        var prices = await cache.GetAsync(CancellationToken.None);

        Assert.Equal(1, provider.Reads);
        Assert.Equal(Prices, prices);
    }

    [UnitFact]
    public async Task GivenAnHourPassed_WhenRead_ThenProviderCalledAgain()
    {
        var (cache, provider, clock) = Build();
        await cache.GetAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromHours(1));
        await cache.GetAsync(CancellationToken.None);

        Assert.Equal(2, provider.Reads);
    }

    [UnitFact]
    public async Task GivenFailure_WhenReadWithinAMinute_ThenNotRetried()
    {
        var (cache, provider, clock) = Build();
        provider.Result = BillingResult<IReadOnlyList<Price>>.Unavailable();
        var first = await cache.GetAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(59));
        var second = await cache.GetAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.GetAsync(CancellationToken.None);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(2, provider.Reads);
    }

    [UnitFact]
    public async Task GivenFailureAfterSuccess_WhenRead_ThenLastPricesServed()
    {
        var (cache, provider, clock) = Build();
        await cache.GetAsync(CancellationToken.None);
        provider.Result = BillingResult<IReadOnlyList<Price>>.Unavailable();

        clock.Advance(TimeSpan.FromHours(1));
        var prices = await cache.GetAsync(CancellationToken.None);

        Assert.Equal(2, provider.Reads);
        Assert.Equal(Prices, prices);
    }

    [UnitFact]
    public async Task GivenConcurrentReads_WhenCacheEmpty_ThenProviderCalledOnce()
    {
        var (cache, provider, _) = Build();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => cache.GetAsync(CancellationToken.None))));

        Assert.Equal(1, provider.Reads);
    }

    private static (CachedPlanPrices Cache, PricesProvider Provider, ManualClock Clock) Build()
    {
        var provider = new PricesProvider();
        var services = new ServiceCollection();
        services.AddTransient<IBillingProvider>(_ => provider);
        var clock = new ManualClock();
        var cache = new CachedPlanPrices(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<CachedPlanPrices>.Instance);

        return (cache, provider, clock);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
