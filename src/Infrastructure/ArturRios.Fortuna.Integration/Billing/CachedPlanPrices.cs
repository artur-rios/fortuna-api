using ArturRios.Billing;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Integration.Billing;

/// <summary>
///     <see cref="IPlanPrices" /> over the payment provider, kept in memory: a read that succeeded is served for an
///     hour, one that failed for a minute, and only one fetch runs at a time (FR-BL-03). A failure serves the last
///     good prices, or none when there never were any. Nothing is fetched until the first call.
/// </summary>
/// <remarks>
///     A singleton, while the provider is transient (its client is typed), so the provider is resolved from a scope
///     of its own for each fetch.
/// </remarks>
public sealed class CachedPlanPrices(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<CachedPlanPrices> logger) : IPlanPrices
{
    public static readonly TimeSpan SuccessLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan FailureLifetime = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile Snapshot? snapshot;

    public async Task<IReadOnlyList<Price>> GetAsync(CancellationToken cancellationToken)
    {
        if (Fresh() is { } cached)
        {
            return cached;
        }

        await gate.WaitAsync(cancellationToken);

        try
        {
            // Another caller may have fetched while this one waited.
            return Fresh() ?? await FetchAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private IReadOnlyList<Price>? Fresh() =>
        snapshot is { } current && clock.GetUtcNow() < current.ValidUntil ? current.Prices : null;

    private async Task<IReadOnlyList<Price>> FetchAsync(CancellationToken cancellationToken)
    {
        BillingResult<IReadOnlyList<Price>> result;

        try
        {
            using var scope = scopes.CreateScope();
            result = await scope.ServiceProvider.GetRequiredService<IBillingProvider>()
                .GetPricesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
                                          || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Reading the plan prices failed.");
            result = BillingResult<IReadOnlyList<Price>>.Unavailable();
        }

        var now = clock.GetUtcNow();

        if (result is { Outcome: BillingOutcomes.Ok, Value: { } prices })
        {
            snapshot = new Snapshot(prices, now + SuccessLifetime);

            return prices;
        }

        logger.LogWarning("The payment provider did not answer the plan prices ({Outcome}).", result.Outcome);
        var lastGood = snapshot?.Prices ?? [];
        snapshot = new Snapshot(lastGood, now + FailureLifetime);

        return lastGood;
    }

    private sealed record Snapshot(IReadOnlyList<Price> Prices, DateTimeOffset ValidUntil);
}
