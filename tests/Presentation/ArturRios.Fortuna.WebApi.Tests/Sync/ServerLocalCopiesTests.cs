using System.Net;
using System.Text.Json;
using ArturRios.Util.Test.Attributes;
using ArturRios.Fortuna.WebApi.Tests.Billing;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

[Collection("Billing")]
public sealed class ServerLocalCopiesTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync(seeded: false);

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenServerRead_ThenLocalCopiesFalse()
    {
        await using var factory = SyncTestHost.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = "false" });
        using var client = factory.CreateClient();

        var data = await ReadServerAsync(client);

        Assert.False(data.GetProperty("localCopies").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenSyncOnAndPaymentsOff_WhenServerRead_ThenLocalCopiesTrue()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = factory.CreateClient();

        var data = await ReadServerAsync(client);

        Assert.True(data.GetProperty("localCopies").GetBoolean());
        Assert.False(data.GetProperty("paymentsEnabled").GetBoolean());
    }

    [FunctionalFact]
    public async Task GivenSyncOnAndPaymentsOn_WhenServerRead_ThenLocalCopiesTrueWithPlans()
    {
        await using var factory = SyncTestHost.Start(database, payments: true);
        using var client = factory.CreateClient();

        var data = await ReadServerAsync(client);

        Assert.True(data.GetProperty("localCopies").GetBoolean());
        Assert.True(data.GetProperty("paymentsEnabled").GetBoolean());
        Assert.Equal(2, data.GetProperty("plans").GetArrayLength());
    }

    private static async Task<JsonElement> ReadServerAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/server");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data");
    }
}
