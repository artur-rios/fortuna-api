using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Classification;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     The request headers of the local copy protocol are read on every write, and a write's answer names what it
///     changed (<c>Fortuna-Versions</c>) and the natural keys it superseded (<c>Fortuna-Superseded</c>).
/// </summary>
[Collection("Billing")]
public sealed class SyncHeadersTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenMalformedAssignedIds_WhenWrite_Then400InvalidAssignedIds(bool syncOn)
    {
        await using var factory = Start(syncOn);
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.AssignedIds, "[\"0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60\"]");

        using var response = await client.SendAsync(request);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.BadRequest, SyncRefusal.InvalidAssignedIds);
        Assert.Equal(SyncMessages.InvalidAssignedIds, await FirstErrorAsync(response));
        Assert.False(response.Headers.Contains(SyncHeaders.Versions));
        await using var context = CreateContext();
        Assert.False(await context.Counterparties.AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenSyncOn_WhenAccountCreated_ThenVersionsHeaderNamesItWithItsJournalSequence()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);

        using var response = await client.PostAsJsonAsync("/api/accounts", Account("Checking"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = await DataIdAsync(response);
        await using var context = CreateContext();
        var change = await context.SyncChanges.SingleAsync(item => item.Resource == "financial-accounts");
        Assert.Equal(id, change.PublicId);
        var versions = Versions(response);
        Assert.Equal(new Dictionary<Guid, long> { [id] = change.Sequence }, versions.Versions);
        Assert.Empty(versions.Purged);
        Assert.Contains($"\"{id:D}\":{change.Sequence}", Header(response, SyncHeaders.Versions), StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenHardDelete_WhenAnswered_ThenPurgedListsTheId()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        using var created = await client.PostAsJsonAsync("/api/accounts", Account("Checking"));
        var id = await DataIdAsync(created);
        (await client.DeleteAsync($"/api/accounts/{id}")).EnsureSuccessStatusCode();

        using var response = await client.DeleteAsync($"/api/accounts/{id}/hard");

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var versions = Versions(response);
        Assert.Equal([id], versions.Purged);
        Assert.DoesNotContain(id, versions.Versions.Keys);
        await using var context = CreateContext();
        Assert.Equal(SyncChangeKind.Purge, (await context.SyncChanges.SingleAsync(item => item.PublicId == id)).Kind);
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenAccountCreated_ThenNoVersionsHeader()
    {
        await using var factory = Start(syncOn: false);
        using var client = await SignedAsync(factory);

        using var response = await client.PostAsJsonAsync("/api/accounts", Account("Checking"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.False(response.Headers.Contains(SyncHeaders.Versions));
        Assert.False(response.Headers.Contains(SyncHeaders.Superseded));
    }

    [FunctionalFact]
    public async Task GivenRefusedWrite_WhenAnswered_ThenNoVersionsHeader()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        using var first = await client.PostAsJsonAsync("/api/accounts", Account("Household"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        using var duplicate = await client.PostAsJsonAsync("/api/accounts", Account("  household  "));

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.False(duplicate.Headers.Contains(SyncHeaders.Versions));
    }

    [FunctionalFact]
    public async Task GivenRead_WhenAnswered_ThenNoVersionsHeader()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);

        using var response = await client.GetAsync("/api/accounts");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains(SyncHeaders.Versions));
    }

    [FunctionalFact]
    public async Task GivenMalformedReplayId_WhenWrite_Then400()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, "nope");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("data").ValueKind);
        Assert.Equal(SyncMessages.ReplayIdMalformed, await FirstErrorAsync(response));
        await using var context = CreateContext();
        Assert.False(await context.Counterparties.AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenMalformedReplayId_ThenIgnored()
    {
        await using var factory = Start(syncOn: false);
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, "nope");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenReplayId_WhenWrite_ThenTheJournalRowCarriesIt()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        var replay = Guid.NewGuid();
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, replay.ToString("D").ToUpperInvariant());

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var context = CreateContext();
        var change = await context.SyncChanges.SingleAsync(item => item.Resource == "counterparties");
        Assert.Equal(replay.ToString("D"), change.ReplayId);
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenAssignedIdsSent_ThenTheRequestCarriesThem()
    {
        var seen = new SeenIds();
        await using var factory = Start(syncOn: false, services =>
            CounterpartyStoreProxy.Decorate(services, (provider, _) =>
            {
                seen.Ids = AssignedIds.Of(provider.GetRequiredService<ISyncRequestAccessor>()).All
                    .ToDictionary(pair => pair.Key, pair => pair.Value);

                return Task.CompletedTask;
            }));
        using var client = await SignedAsync(factory);
        var assigned = Guid.NewGuid();
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.AssignedIds, $$"""{"id":"{{assigned:D}}","counterparty:ACME":"{{assigned:D}}"}""");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(
            new Dictionary<string, Guid> { [SyncRoles.Id] = assigned, ["counterparty:ACME"] = assigned },
            seen.Ids);
    }

    [FunctionalFact]
    public async Task GivenCommandDeadlocksAfterRecording_WhenRetried_ThenHeadersCarryTheSuccessfulAttemptOnly()
    {
        // The first attempt really creates and journals a counterparty in its own transaction, supersedes an assigned
        // role, then deadlocks: its transaction rolls back, and the answer must name the second attempt's record only.
        const string role = "counterparty:ACME";
        var attempts = new SyncJobLockTests.CallCount();
        await using var factory = Start(syncOn: true, services =>
            CounterpartyStoreProxy.Decorate(services, async (provider, invokeAsync) =>
            {
                if (attempts.Increment() > 1)
                {
                    return;
                }

                var context = provider.GetRequiredService<AppDbContext>();
                await using var transaction = await context.Database.BeginTransactionAsync();
                await invokeAsync();
                AssignedIds.Of(provider.GetRequiredService<ISyncRequestAccessor>()).Supersede(role, Guid.NewGuid());

                throw new DbUpdateException("deadlock", new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01"));
            }));
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.AssignedIds, $$"""{"{{role}}":"{{Guid.NewGuid():D}}"}""");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, attempts.Value);
        var id = await DataIdAsync(response);
        await using var context = CreateContext();
        var change = await context.SyncChanges.SingleAsync(item => item.Resource == "counterparties");
        Assert.Equal(id, change.PublicId);
        Assert.Equal(new Dictionary<Guid, long> { [id] = change.Sequence }, Versions(response).Versions);
        Assert.False(response.Headers.Contains(SyncHeaders.Superseded));
    }

    [FunctionalTheory]
    [InlineData("changed-since")]
    [InlineData("id-taken")]
    public async Task GivenStoreRefuses_WhenAnswered_ThenRefusalCodeAndNoRecordNamed(string code)
    {
        var held = Guid.NewGuid();
        await using var factory = Start(syncOn: true, services =>
            CounterpartyStoreProxy.Decorate(services, (_, _) => throw (code == SyncRefusal.ChangedSince
                ? new SyncVersionMismatchException(held, 7)
                : new AssignedIdTakenException(held))));
        using var client = await SignedAsync(factory);

        using var response = await client.SendAsync(Counterparty("Acme"));

        var status = code == SyncRefusal.ChangedSince ? HttpStatusCode.PreconditionFailed : HttpStatusCode.Conflict;
        await GateSupport.AssertRefusalAsync(response, status, code);
        Assert.Equal(
            code == SyncRefusal.ChangedSince ? SyncMessages.ChangedSince : SyncMessages.IdTaken,
            await FirstErrorAsync(response));
        Assert.DoesNotContain(held.ToString("D"), await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
        Assert.False(response.Headers.Contains(SyncHeaders.Versions));
    }

    private WebApplicationFactory<Program> Start(bool syncOn, Action<IServiceCollection>? configure = null) =>
        SyncTestHost.Start(
            database,
            configure: configure,
            settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = syncOn ? "true" : "false" });

    /// <summary>A signed-in client whose profile is already provisioned, so a write's answer names its own records only.</summary>
    private static async Task<HttpClient> SignedAsync(WebApplicationFactory<Program> factory)
    {
        var client = GateSupport.Signed(factory, Guid.NewGuid());
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();

        return client;
    }

    private static HttpRequestMessage Counterparty(string name) =>
        new(HttpMethod.Post, "/api/counterparties") { Content = JsonContent.Create(new { Name = name }) };

    private static object Account(string name) => new
    {
        Name = name,
        AccountType = FinancialAccountType.Checking,
        CurrencyCode = "BRL",
        OpeningBalance = 0m
    };

    private static async Task<Guid> DataIdAsync(HttpResponseMessage response)
    {
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        return root.GetProperty("data").GetProperty("id").GetGuid();
    }

    private static async Task<string?> FirstErrorAsync(HttpResponseMessage response)
    {
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        return root.GetProperty("errors").EnumerateArray().First().GetString();
    }

    private static string Header(HttpResponseMessage response, string name)
    {
        Assert.True(response.Headers.TryGetValues(name, out var values), $"No {name} header.");

        return Assert.Single(values);
    }

    internal static (Dictionary<Guid, long> Versions, Guid[] Purged) Versions(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues(SyncHeaders.Versions, out var values), "No Fortuna-Versions header.");
        var root = JsonDocument.Parse(Assert.Single(values)).RootElement;
        var versions = root.GetProperty("versions").EnumerateObject()
            .ToDictionary(item => Guid.Parse(item.Name), item => item.Value.GetInt64());
        var purged = root.GetProperty("purged").EnumerateArray().Select(item => item.GetGuid()).ToArray();

        return (versions, purged);
    }

    private AppDbContext CreateContext() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.GetConnectionString()).Options,
        NullLoggerFactory.Instance,
        DatabaseDiagnosticsOptions.Disabled);

    private sealed class SeenIds
    {
        public Dictionary<string, Guid>? Ids { get; set; }
    }

    /// <summary>
    ///     Decorates the registered <see cref="ICounterpartyStore" />: <c>CreateAsync</c> first runs the hook (with the
    ///     request scope's services and a call of the real method), then the real method unless the hook already did.
    /// </summary>
    private class CounterpartyStoreProxy : DispatchProxy
    {
        private ICounterpartyStore inner = null!;
        private IServiceProvider provider = null!;
        private Func<IServiceProvider, Func<Task>, Task> hook = null!;

        public static void Decorate(IServiceCollection services, Func<IServiceProvider, Func<Task>, Task> hook)
        {
            var registered = services.Last(descriptor => descriptor.ServiceType == typeof(ICounterpartyStore));
            services.Remove(registered);
            services.AddScoped(provider =>
            {
                var proxy = Create<ICounterpartyStore, CounterpartyStoreProxy>();
                var decorator = (CounterpartyStoreProxy)(object)proxy;
                decorator.inner = registered.ImplementationFactory is { } factory
                    ? (ICounterpartyStore)factory(provider)
                    : (ICounterpartyStore)ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!);
                decorator.provider = provider;
                decorator.hook = hook;

                return proxy;
            });
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != nameof(ICounterpartyStore.CreateAsync))
            {
                return Call(targetMethod, args);
            }

            return CreateAsync(targetMethod, args);
        }

        private async Task<CounterpartyCreationResult> CreateAsync(MethodInfo method, object?[]? args)
        {
            CounterpartyCreationResult? result = null;
            await hook(provider, async () => result = await (Task<CounterpartyCreationResult>)Call(method, args)!);

            return result ?? await (Task<CounterpartyCreationResult>)Call(method, args)!;
        }

        private object? Call(MethodInfo method, object?[]? args)
        {
            try
            {
                return method.Invoke(inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Throw(exception.InnerException);

                throw;
            }
        }
    }
}
