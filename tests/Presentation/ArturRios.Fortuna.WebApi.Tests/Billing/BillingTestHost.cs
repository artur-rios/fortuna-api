using System.Net.Http.Headers;
using ArturRios.Billing;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.WebApi.Security;
using ArturRios.Fortuna.WebApi.Tests.Billing.Moneta;
using ArturRios.Jwt;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>
///     Starts the API with payments on and Moneta replaced by a <see cref="FakeBillingProvider" />, Hermes by a
///     <see cref="FakeBillingEmailSender" /> and Pluggy's item deletion by a <see cref="FakePluggyItemGateway" />, for
///     every billing functional test. The settings are environment variables, which are process-wide: classes that
///     use this join the <c>Billing</c> collection and call <see cref="Restore" /> when they are disposed.
/// </summary>
public static class BillingTestHost
{
    public const string Issuer = "heimdall-tests";
    public const string Audience = "fortuna-tests";

    private static readonly object Gate = new();
    private static readonly Dictionary<string, string?> Prior = [];

    /// <summary>
    ///     Starts the API on <paramref name="database" />. <paramref name="configure" /> runs after the defaults, so a
    ///     provider it registers replaces the fake. A <paramref name="settings" /> value overrides the default of its
    ///     name; a null one unsets the variable. With <paramref name="moneta" />, the provider
    ///     <c>ArturRios.Billing.Moneta</c> registers from the test settings is kept instead of the fake, for tests
    ///     that post signed webhooks (reading one calls nothing at Moneta).
    /// </summary>
    public static WebApplicationFactory<Program> Start(
        FreshDatabase database,
        Action<IServiceCollection>? configure = null,
        IDictionary<string, string?>? settings = null,
        bool moneta = false)
    {
        var all = DefaultSettings();

        if (settings is not null)
        {
            foreach (var setting in settings)
            {
                all[setting.Key] = setting.Value;
            }
        }

        Apply(all);

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Development);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<AppDbContext>();
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseNpgsql(database.GetConnectionString()));
                if (!moneta)
                {
                    services.RemoveAll<IBillingProvider>();
                    services.AddSingleton<IBillingProvider>(new FakeBillingProvider());
                }

                // Nothing reaches Hermes or Pluggy from a test.
                services.RemoveAll<IBillingEmailSender>();
                services.AddSingleton<IBillingEmailSender>(new FakeBillingEmailSender());
                services.RemoveAll<IPluggyItemGateway>();
                services.AddSingleton<IPluggyItemGateway>(new FakePluggyItemGateway());

                configure?.Invoke(services);
            });
        });
    }

    /// <summary>
    ///     Sets the variables, remembering what each held before its first change since the last
    ///     <see cref="Restore" /> (null when it was unset).
    /// </summary>
    internal static void Apply(IDictionary<string, string?> settings)
    {
        lock (Gate)
        {
            foreach (var setting in settings)
            {
                Prior.TryAdd(setting.Key, Environment.GetEnvironmentVariable(setting.Key));
                Environment.SetEnvironmentVariable(setting.Key, setting.Value);
            }
        }
    }

    /// <summary>Puts back the value every variable <see cref="Start" /> set held before (unset if it was unset).</summary>
    public static void Restore()
    {
        lock (Gate)
        {
            foreach (var (name, value) in Prior)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            Prior.Clear();
        }
    }

    /// <summary>Signs <paramref name="client" /> in as <paramref name="subject" /> with a Heimdall token of <paramref name="role" />.</summary>
    public static void Authorize(HttpClient client, Guid subject, HeimdallRoles role)
    {
        var identity = new FortunaIdentity(subject, (int)role, TestHeimdallKeySet.ScopeId, [])
        {
            DisplayName = "Billing User"
        };
        var configuration = new JwtConfiguration(
            3600, Issuer, Audience, string.Empty,
            new FortunaIdentityMapper().ToClaims(identity));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", TestHeimdallKeySet.Sign(configuration));
    }

    private static Dictionary<string, string?> DefaultSettings() => new()
    {
        ["FORTUNA_DATA_CONNECTIONSTRING"] = TestDatabase.Unreachable,
        ["FORTUNA_DATA_DATABASETYPE"] = "PostgreSql",
        ["FORTUNA_STORAGE_PROVIDER"] = "Filesystem",
        ["FORTUNA_STORAGE_PATH"] = Path.Combine(Path.GetTempPath(), "fortuna-api-tests"),
        ["FORTUNA_LOG_DIRECTORY"] = Path.Combine(Path.GetTempPath(), "fortuna-api-test-logs"),
        ["FORTUNA_JOB_QUEUE_CAPACITY"] = "32",
        ["FORTUNA_AUTH_TOKEN_ISSUER"] = Issuer,
        ["FORTUNA_AUTH_TOKEN_AUDIENCE"] = Audience,
        ["FORTUNA_AUTH_TOKEN_EXPIRATION_IN_SECONDS"] = "3600",
        ["FORTUNA_DEFAULT_DISPLAY_CURRENCY"] = "BRL",
        ["FORTUNA_LOCALE"] = "pt-BR",
        ["FORTUNA_LOCAL_AUTH_ENABLED"] = "false",
        ["FORTUNA_LOCAL_AUTH_RECOVERY_CODE_COUNT"] = "10",
        ["FORTUNA_PAYMENTS_ENABLED"] = "true",
        ["FORTUNA_HERMES_BASE_URL"] = "https://hermes.test",
        ["FORTUNA_HERMES_API_KEY"] = "hermes-test-key",
        ["FORTUNA_MONETA_BASE_URL"] = "https://moneta.test",
        ["FORTUNA_MONETA_API_KEY"] = "mk_test",
        ["FORTUNA_MONETA_WEBHOOK_SECRET"] = MonetaPayloads.Secret,
        ["FORTUNA_MONETA_PRICE_IDS"] = MonetaPayloads.PriceIds,
        ["FORTUNA_MONETA_SUCCESS_URL"] = "https://fortuna.test/billing?checkout=completed",
        ["FORTUNA_MONETA_CANCEL_URL"] = "https://fortuna.test/billing",
        ["FORTUNA_MONETA_RETURN_URL"] = "https://fortuna.test/billing"
    };
}
