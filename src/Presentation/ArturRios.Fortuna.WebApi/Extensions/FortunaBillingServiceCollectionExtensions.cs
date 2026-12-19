using ArturRios.Billing;
using ArturRios.Billing.Moneta.Registration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Integration.Billing;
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
        // Task 9 replaces this with the effects of a change (Pluggy, emails, the deletion date).
        services.TryAddScoped<ISubscriptionEffects, NoSubscriptionEffects>();

        if (!options.Billing.PaymentsEnabled)
        {
            services.AddSingleton<IBillingProvider, NullBillingProvider>();
            services.AddSingleton<IPlanPrices, NoPlanPrices>();

            return services;
        }

        RequireCheckoutAddresses(read);
        services.AddSingleton<IPlanPrices, CachedPlanPrices>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddMonetaBilling(
            read,
            "FORTUNA",
            new MonetaRegistrationOptions { PlanCodes = [.. PlanCatalog.Codes] });

        return services;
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
    }

    private sealed class NoPlanPrices : IPlanPrices
    {
        public Task<IReadOnlyList<Price>> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Price>>([]);
    }
}
