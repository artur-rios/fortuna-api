using System.Text.Json;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     Starts the API with local copies (sync) on, through <see cref="BillingTestHost" />, for every sync functional
///     test. The settings are environment variables, which are process-wide: sync classes join the <c>Billing</c>
///     collection and call <see cref="BillingTestHost.Restore" /> when they are disposed.
/// </summary>
public static class SyncTestHost
{
    /// <summary>
    ///     Starts the API on <paramref name="database" /> with sync on, local accounts off and payments as
    ///     <paramref name="payments" /> says. <paramref name="settings" /> is merged last, so it can override any of them.
    /// </summary>
    public static WebApplicationFactory<Program> Start(
        FreshDatabase database,
        bool payments = false,
        Action<IServiceCollection>? configure = null,
        IDictionary<string, string?>? settings = null)
    {
        var all = new Dictionary<string, string?>
        {
            ["FORTUNA_SYNC_ENABLED"] = "true",
            ["FORTUNA_LOCAL_AUTH_ENABLED"] = "false",
            ["FORTUNA_PAYMENTS_ENABLED"] = payments ? "true" : "false"
        };

        if (settings is not null)
        {
            foreach (var setting in settings)
            {
                all[setting.Key] = setting.Value;
            }
        }

        return BillingTestHost.Start(database, configure, all);
    }

    /// <summary>
    ///     The feed cursor of the signed-in client's current account, as a copy of that account sends it in
    ///     <c>Fortuna-Copy-Cursor</c> with a replay id (FR-SY-35).
    /// </summary>
    public static async Task<string> CopyCursorAsync(HttpClient client)
    {
        if (Cursors.TryGetValue(client, out var known))
        {
            return known;
        }

        using var response = await client.GetAsync("/api/me");
        response.EnsureSuccessStatusCode();
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        var cursor = SyncCursor.Start(root.GetProperty("data").GetProperty("id").GetGuid()).Encode();
        Cursors.AddOrUpdate(client, cursor);

        return cursor;
    }

    // One read per client: a test's client keeps its account unless the test erases it.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpClient, string> Cursors = new();

    public static void Authorize(HttpClient client, Guid subject, HeimdallRoles role) =>
        BillingTestHost.Authorize(client, subject, role);
}
