using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

[Collection("Billing")]
public sealed class BillingRegistrationTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync(seeded: false);

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public void GivenPaymentsOnWithoutMonetaKey_WhenStarted_ThenStartupNamesTheSetting()
    {
        using var factory = BillingTestHost.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_MONETA_API_KEY"] = null });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("FORTUNA_MONETA_API_KEY", error.ToString(), StringComparison.Ordinal);
    }

    [FunctionalTheory]
    [InlineData("FORTUNA_MONETA_SUCCESS_URL")]
    [InlineData("FORTUNA_MONETA_CANCEL_URL")]
    public void GivenPaymentsOnWithoutACheckoutAddress_WhenStarted_ThenStartupNamesTheSetting(string setting)
    {
        using var factory = BillingTestHost.Start(
            database, settings: new Dictionary<string, string?> { [setting] = null });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(setting, error.ToString(), StringComparison.Ordinal);
    }

    [FunctionalFact]
    public void GivenPaymentsOff_WhenStartedWithoutAnyMonetaSetting_ThenStarts()
    {
        using var factory = BillingTestHost.Start(
            database,
            settings: new Dictionary<string, string?>
            {
                ["FORTUNA_PAYMENTS_ENABLED"] = "false",
                ["FORTUNA_MONETA_BASE_URL"] = null,
                ["FORTUNA_MONETA_API_KEY"] = null,
                ["FORTUNA_MONETA_WEBHOOK_SECRET"] = null,
                ["FORTUNA_MONETA_PRICE_IDS"] = null,
                ["FORTUNA_MONETA_SUCCESS_URL"] = null,
                ["FORTUNA_MONETA_CANCEL_URL"] = null,
                ["FORTUNA_HERMES_BASE_URL"] = null,
                ["FORTUNA_HERMES_API_KEY"] = null
            });

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }
}
