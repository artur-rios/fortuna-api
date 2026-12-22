using System.Net;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

[Collection("Billing")]
public sealed class ServerEndpointTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync(seeded: false);

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenPaymentsOff_WhenServerRead_ThenNoPlans()
    {
        await using var factory = BillingTestHost.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_PAYMENTS_ENABLED"] = "false" });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/server");
        var data = Data(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(data.GetProperty("paymentsEnabled").GetBoolean());
        Assert.Equal(0, data.GetProperty("plans").GetArrayLength());
    }

    [FunctionalFact]
    public async Task GivenCatalogue_WhenServerRead_ThenPlansCarryMonetaPricesSortedByCurrency()
    {
        var fake = new FakeBillingProvider
        {
            PricesResult = BillingResult<IReadOnlyList<Price>>.Ok(
            [
                new Price("sync", BillingCycles.Monthly, [new PriceAmount(400, "USD"), new PriceAmount(1990, "BRL")]),
                new Price("sync", BillingCycles.Yearly, [new PriceAmount(4000, "USD"), new PriceAmount(19900, "BRL")]),
                new Price("sync-open-finance", BillingCycles.Monthly, [new PriceAmount(900, "BRL")])
            ])
        };
        await using var factory = BillingTestHost.Start(database, s => s.AddSingleton<IBillingProvider>(fake));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/server");
        var body = await response.Content.ReadAsStringAsync();
        var data = Data(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(data.GetProperty("paymentsEnabled").GetBoolean());
        Assert.DoesNotContain("price_", body, StringComparison.Ordinal);
        var plans = data.GetProperty("plans").EnumerateArray().ToArray();
        Assert.Equal(["Sync", "SyncOpenFinance"], plans.Select(plan => plan.GetProperty("plan").GetString()));
        Assert.Equal(1073741824L, plans[0].GetProperty("attachmentBytes").GetInt64());
        Assert.Equal(1073741824L, plans[1].GetProperty("attachmentBytes").GetInt64());
        Assert.Equal(0, plans[0].GetProperty("connections").GetInt32());
        Assert.Equal(5, plans[1].GetProperty("connections").GetInt32());

        var sync = plans[0].GetProperty("prices").EnumerateArray().ToArray();
        Assert.Equal(["Monthly", "Yearly"], sync.Select(price => price.GetProperty("period").GetString()));
        var monthly = sync[0].GetProperty("amounts").EnumerateArray().ToArray();
        Assert.Equal(["BRL", "USD"], monthly.Select(amount => amount.GetProperty("currencyCode").GetString()));
        Assert.Equal([1990L, 400L], monthly.Select(amount => amount.GetProperty("amount").GetInt64()));
        Assert.Single(plans[1].GetProperty("prices").EnumerateArray());
    }

    [FunctionalFact]
    public async Task GivenPriceIdNotInSettings_WhenServerRead_ThenIgnored()
    {
        var fake = new FakeBillingProvider
        {
            PricesResult = BillingResult<IReadOnlyList<Price>>.Ok(
            [
                new Price("other-product", BillingCycles.Monthly, [new PriceAmount(100, "BRL")]),
                new Price("sync", BillingCycles.Monthly, [new PriceAmount(1990, "BRL")])
            ])
        };
        await using var factory = BillingTestHost.Start(database, s => s.AddSingleton<IBillingProvider>(fake));
        using var client = factory.CreateClient();

        var body = await client.GetStringAsync("/api/server");
        var plans = Data(body).GetProperty("plans").EnumerateArray().ToArray();

        Assert.Equal(2, plans.Length);
        Assert.DoesNotContain("other-product", body, StringComparison.Ordinal);
        Assert.Single(plans[0].GetProperty("prices").EnumerateArray());
        Assert.Empty(plans[1].GetProperty("prices").EnumerateArray());
    }

    [FunctionalFact]
    public async Task GivenMonetaDown_WhenServerRead_ThenPlansWithoutPrices()
    {
        var fake = new FakeBillingProvider { PricesResult = BillingResult<IReadOnlyList<Price>>.Unavailable() };
        await using var factory = BillingTestHost.Start(database, s => s.AddSingleton<IBillingProvider>(fake));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/server");
        var data = Data(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(data.GetProperty("paymentsEnabled").GetBoolean());
        var plans = data.GetProperty("plans").EnumerateArray().ToArray();
        Assert.Equal(2, plans.Length);
        Assert.All(plans, plan => Assert.Empty(plan.GetProperty("prices").EnumerateArray()));
    }

    [FunctionalFact]
    public async Task GivenCatalogue_WhenServerRead_ThenAnswerMayBeCachedForFiveMinutes()
    {
        await using var factory = BillingTestHost.Start(database);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/server");

        Assert.Equal(TimeSpan.FromMinutes(5), response.Headers.CacheControl?.MaxAge);
        Assert.True(response.Headers.CacheControl?.Public);
    }

    private static JsonElement Data(string body) => JsonDocument.Parse(body).RootElement.GetProperty("data");
}
