using ArturRios.Billing;
using ArturRios.Billing.Moneta.Registration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Integration.Billing;
using ArturRios.Fortuna.Integration.Email;
using ArturRios.Fortuna.Integration.Ingestion;
using ArturRios.Fortuna.Integration.Rates;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.WebApi.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArturRios.Fortuna.WebApi.Extensions;

public static class FortunaBillingServiceCollectionExtensions
{
    /// <summary>
    ///     Registers billing. With payments on, Moneta through <c>ArturRios.Billing.Moneta</c> from the
    ///     <c>FORTUNA_MONETA_*</c> settings, which must name a price for every plan; with payments off, no provider
    ///     and no price, and no Moneta setting is read (FR-BL-01).
    /// </summary>
    public static IServiceCollection AddFortunaBilling(
        this IServiceCollection services,
        FortunaOptions options,
        Func<string, string?> read)
    {
        // Asked by the routes and jobs a filter cannot see; with payments off it lets everything through.
        services.AddScoped<SynchronizationGate>();
        if (!options.Billing.PaymentsEnabled)
        {
            services.TryAddScoped<ISubscriptionEffects, NoSubscriptionEffects>();
            services.AddSingleton<IBillingProvider, NullBillingProvider>();
            services.AddSingleton<IPlanPrices, NoPlanPrices>();

            return services;
        }

        RequireCheckoutAddresses(read);
        services.AddSingleton<IPlanPrices, CachedPlanPrices>();
        services.TryAddSingleton(TimeProvider.System);
        AddEndOfSubscription(services, options);
        services.AddMonetaBilling(
            read,
            "FORTUNA",
            new MonetaRegistrationOptions { PlanCodes = [.. PlanCatalog.Codes] });

        return services;
    }

    /// <summary>
    ///     What follows a subscription's change and the daily run (FR-BL-15 … FR-BL-18): the effects, the run, Pluggy's
    ///     item deletion and Hermes, whose address and key are read only with payments on and are required then.
    /// </summary>
    private static void AddEndOfSubscription(IServiceCollection services, FortunaOptions options)
    {
        services.AddScoped<SubscriptionEffects>();
        services.AddScoped<ISubscriptionEffects>(provider => provider.GetRequiredService<SubscriptionEffects>());
        services.AddScoped<BillingRun>();
        services.AddHttpClient<IPluggyItemGateway, PluggyItemGateway>(client =>
        {
            client.BaseAddress = options.PluggyBaseUri ?? new Uri("http://localhost/");
            client.Timeout = HttpRetryPolicy.RequestTimeout;
        });
        services.AddHttpClient<IHermesClient, HermesClient>(client =>
        {
            client.BaseAddress = options.Billing.HermesBaseUri;
            client.Timeout = TimeSpan.FromSeconds(10);
        });
        services.AddScoped<IBillingEmailSender, HermesBillingEmailSender>();
    }

    /// <summary>
    ///     The package takes the checkout's success and cancel addresses as optional, since an embedded checkout needs
    ///     neither; Fortuna opens only the hosted one, which Moneta refuses without both. So a start-up without one
    ///     fails naming it, rather than starting with every checkout refused.
    /// </summary>
    private static void RequireCheckoutAddresses(Func<string, string?> read)
    {
        string[] missing =
        [
            .. new[] { "FORTUNA_MONETA_SUCCESS_URL", "FORTUNA_MONETA_CANCEL_URL" }
                .Where(name => string.IsNullOrWhiteSpace(read(name)))
        ];

        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"Payments through Moneta need {string.Join(" and ", missing)}: its hosted checkout sends the customer there.");
        }
    }

    private sealed class NoSubscriptionEffects : ISubscriptionEffects
    {
        public Task AfterChangeAsync(long userId, SubscriptionChange change, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteQueuedItemsAsync(
            IReadOnlyCollection<string> externalReferences,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoPlanPrices : IPlanPrices
    {
        public Task<IReadOnlyList<Price>> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Price>>([]);
    }
}
