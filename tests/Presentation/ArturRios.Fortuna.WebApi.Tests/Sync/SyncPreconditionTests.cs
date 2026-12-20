using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Accounts;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Classification;
using ArturRios.Fortuna.Shared.Investments;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     A write that names its record's base version (<c>If-Match</c>) is refused with 412 <c>changed-since</c> when the
///     record's current version is greater than the base (contract §2): before the action runs, and again under the
///     account's counter lock when the record moves in between.
/// </summary>
[Collection("Billing")]
public sealed class SyncPreconditionTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenCurrentVersion_WhenUpdatedWithIfMatch_ThenApplied()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreateAccountAsync(client, "Checking");
        var version = await VersionAsync(id);

        using var response = await client.SendAsync(Rename(id, "Renamed", Quoted(version)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Renamed", await NameAsync(client, id));
        Assert.True(await VersionAsync(id) > version);
    }

    [FunctionalFact]
    public async Task GivenNewerServerVersion_WhenUpdated_Then412ChangedSinceAndNothingChanged()
    {
        var updates = new CallCount();
        await using var factory = Start(syncOn: true, services => StoreHook<IFinancialAccountUpdater>.Decorate(
            services,
            nameof(IFinancialAccountUpdater.UpdateAsync),
            () =>
            {
                updates.Increment();

                return Task.CompletedTask;
            }));
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreateAccountAsync(client, "Checking");
        var created = await VersionAsync(id);
        (await client.SendAsync(Rename(id, "Second", null))).EnsureSuccessStatusCode();
        var current = await VersionAsync(id);
        var counter = await CounterAsync();
        var before = updates.Value;

        using var response = await client.SendAsync(Rename(id, "Stale", Quoted(created)));

        await AssertChangedSinceAsync(response, id);
        Assert.Equal(before, updates.Value);
        Assert.Equal("Second", await NameAsync(client, id));
        Assert.Equal(current, await VersionAsync(id));
        Assert.Equal(counter, await CounterAsync());
    }

    [FunctionalTheory]
    [InlineData("delete")]
    [InlineData("restore")]
    [InlineData("hard")]
    public async Task GivenNewerServerVersion_WhenSoftDeletedRestoredOrHardDeleted_Then412(string operation)
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreateAccountAsync(client, "Checking");
        var created = await VersionAsync(id);
        var moved = operation == "delete"
            ? await client.SendAsync(Rename(id, "Second", null))
            : await client.DeleteAsync($"/api/accounts/{id}");
        moved.EnsureSuccessStatusCode();
        var current = await VersionAsync(id);
        var kind = await KindAsync(id);
        var deleted = await DeletedAsync(id);
        using var request = operation switch
        {
            "delete" => new HttpRequestMessage(HttpMethod.Delete, $"/api/accounts/{id}"),
            "restore" => new HttpRequestMessage(HttpMethod.Post, $"/api/accounts/{id}/restore"),
            _ => new HttpRequestMessage(HttpMethod.Delete, $"/api/accounts/{id}/hard")
        };
        request.Headers.TryAddWithoutValidation("If-Match", Quoted(created));

        using var response = await client.SendAsync(request);

        await AssertChangedSinceAsync(response, id);
        Assert.Equal(current, await VersionAsync(id));
        Assert.Equal(kind, await KindAsync(id));
        Assert.Equal(deleted, await DeletedAsync(id));
    }

    [FunctionalFact]
    public async Task GivenBaseAboveCurrent_WhenUpdated_ThenApplied()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreateAccountAsync(client, "Checking");
        var version = await VersionAsync(id);

        using var response = await client.SendAsync(Rename(id, "Renamed", Quoted(version + 5)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Renamed", await NameAsync(client, id));
    }

    [FunctionalFact]
    public async Task GivenNoIfMatch_WhenUpdated_ThenLastWriterWins()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreateAccountAsync(client, "Checking");

        using var first = await client.SendAsync(Rename(id, "First", null));
        using var second = await client.SendAsync(Rename(id, "Second", null));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("Second", await NameAsync(client, id));
    }

    [FunctionalFact]
    public async Task GivenRecordPredatingTheJournal_WhenUpdatedWithTheArchivesSyncSequence_ThenApplied()
    {
        var subject = Guid.NewGuid();
        Guid id;
        await using (var before = Start(syncOn: false))
        {
            using var client = await SignedAsync(before, subject);
            id = await CreateAccountAsync(client, "Checking");
        }

        BillingTestHost.Restore();
        await using var factory = Start(syncOn: true);
        using var signed = await SignedAsync(factory, subject);
        await CreateAccountAsync(signed, "Savings");
        Assert.Equal(0, await VersionAsync(id));
        // The account's current sequence, which an archive built now carries as its syncSequence.
        var syncSequence = await CounterAsync();
        Assert.True(syncSequence > 0);

        using var response = await signed.SendAsync(Rename(id, "Renamed", Quoted(syncSequence)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Renamed", await NameAsync(signed, id));
    }

    [FunctionalTheory]
    [InlineData("42")]
    [InlineData("\"-1\"")]
    [InlineData("W/\"1\"")]
    [InlineData("\"abc\"")]
    [InlineData("\"1.5\"")]
    [InlineData("\"\"")]
    [InlineData("*")]
    [InlineData("\"1\", \"2\"")]
    [InlineData("\"99999999999999999999\"")]
    public async Task GivenMalformedIfMatch_WhenUpdated_Then400(string ifMatch)
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreateAccountAsync(client, "Checking");
        var version = await VersionAsync(id);

        using var response = await client.SendAsync(Rename(id, "Renamed", ifMatch));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(SyncMessages.IfMatchMalformed, root.GetProperty("errors").EnumerateArray().First().GetString());
        Assert.Equal("Checking", await NameAsync(client, id));
        Assert.Equal(version, await VersionAsync(id));
    }

    [FunctionalTheory]
    [InlineData("\"1\"")]
    [InlineData("nope")]
    public async Task GivenSyncOff_WhenStaleIfMatch_ThenApplied(string ifMatch)
    {
        await using var factory = Start(syncOn: false);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreateAccountAsync(client, "Checking");
        // A journal row left from a time sync was on, at a version above the base.
        await using (var context = CreateContext())
        {
            var userId = await context.FinancialAccounts.Where(item => item.PublicId == id)
                .Select(item => item.UserId).SingleAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO fortuna.sync_change (user_id, resource, public_id, sequence, kind, changed_at) VALUES ({userId}, 'financial-accounts', {id}, 5, 1, now())");
        }

        using var response = await client.SendAsync(Rename(id, "Renamed", ifMatch));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Renamed", await NameAsync(client, id));
    }

    [FunctionalFact]
    public async Task GivenTagAddedWithStaleTransactionVersion_WhenSent_Then412()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var accountId = await CreateAccountAsync(client, "Checking");
        var categoryId = await CreatedIdAsync(client, "/api/categories", new { Name = "Shopping" });
        var transactionId = await CreatedIdAsync(client, "/api/transactions", new
        {
            OccurredOn = new DateOnly(2026, 9, 4),
            Amount = 10m,
            Direction = TransactionDirection.Expense,
            FinancialAccountId = accountId,
            CategoryId = categoryId,
            Description = "Groceries"
        });
        var first = await CreatedIdAsync(client, "/api/tags", new { Name = "First" });
        var second = await CreatedIdAsync(client, "/api/tags", new { Name = "Second" });
        var created = await VersionAsync(transactionId);
        (await client.PostAsync($"/api/transactions/{transactionId}/tags/{first}", null)).EnsureSuccessStatusCode();
        var current = await VersionAsync(transactionId);
        Assert.True(current > created);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/transactions/{transactionId}/tags/{second}");
        request.Headers.TryAddWithoutValidation("If-Match", Quoted(created));

        using var response = await client.SendAsync(request);

        await AssertChangedSinceAsync(response, transactionId);
        Assert.Equal(current, await VersionAsync(transactionId));
        using var read = await client.GetAsync($"/api/transactions/{transactionId}");
        read.EnsureSuccessStatusCode();
        var tags = JsonDocument.Parse(await read.Content.ReadAsStringAsync()).RootElement
            .GetProperty("data").GetProperty("tags");
        Assert.Equal(first, Assert.Single(tags.EnumerateArray()).GetProperty("id").GetGuid());
    }

    [FunctionalFact]
    public async Task GivenVersionMovesAfterTheFilter_WhenSaved_Then412AndNothingChanged()
    {
        // Another device renames the account after the filter let the write through, before the write saves: the
        // journal's check under the account's counter lock refuses it.
        var subject = Guid.NewGuid();
        using var other = new OtherDevice();
        await using var factory = Start(syncOn: true, services => StoreHook<IFinancialAccountUpdater>.Decorate(
            services, nameof(IFinancialAccountUpdater.UpdateAsync), other.WriteOnceAsync));
        using var client = await SignedAsync(factory, subject);
        other.Client = GateSupport.Signed(factory, subject);
        var target = await CreateAccountAsync(client, "Checking");
        var created = await VersionAsync(target);
        other.Write = device => device.SendAsync(Rename(target, "Other device", null));

        using var response = await client.SendAsync(Rename(target, "Stale", Quoted(created)));

        await AssertChangedSinceAsync(response, target);
        Assert.True(other.Wrote);
        Assert.Equal("Other device", await NameAsync(client, target));
        Assert.Equal(await CounterAsync(), await VersionAsync(target));
    }

    [FunctionalFact]
    public async Task GivenCategoryChangedAfterTheFilter_WhenReassigned_Then412AndNothingMoved()
    {
        // The reassignment journals only the transactions it moves, never the category its route names.
        var subject = Guid.NewGuid();
        using var other = new OtherDevice();
        await using var factory = Start(syncOn: true, services => StoreHook<ICategoryTransactionReassigner>.Decorate(
            services, nameof(ICategoryTransactionReassigner.ReassignAsync), other.WriteOnceAsync));
        using var client = await SignedAsync(factory, subject);
        other.Client = GateSupport.Signed(factory, subject);
        var accountId = await CreateAccountAsync(client, "Checking");
        var source = await CreatedIdAsync(client, "/api/categories", new { Name = "Source" });
        var target = await CreatedIdAsync(client, "/api/categories", new { Name = "Target" });
        var transactionId = await CreateExpenseAsync(client, accountId, source);
        var created = await VersionAsync(source);
        var moved = await VersionAsync(transactionId);
        other.Write = device => device.PutAsJsonAsync($"/api/categories/{source}", new { Name = "Renamed" });
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/categories/{source}/reassign")
        {
            Content = JsonContent.Create(new { TargetCategoryId = target })
        };
        request.Headers.TryAddWithoutValidation("If-Match", Quoted(created));

        using var response = await client.SendAsync(request);

        await AssertChangedSinceAsync(response, source);
        Assert.True(other.Wrote);
        Assert.Equal(source, await TransactionCategoryAsync(client, transactionId));
        Assert.Equal(moved, await VersionAsync(transactionId));
        Assert.Equal(await CounterAsync(), await VersionAsync(source));
    }

    [FunctionalFact]
    public async Task GivenTransactionChangedAfterTheFilter_WhenDocumentAttached_Then412AndNothingKept()
    {
        // The upload journals only the attachment, never the transaction its route names.
        var subject = Guid.NewGuid();
        var storage = new MemoryStorage();
        using var other = new OtherDevice();
        await using var factory = Start(syncOn: true, services =>
        {
            services.RemoveAll<IAttachmentStore>();
            services.AddSingleton<IAttachmentStore>(storage);
            StoreHook<IAttachmentMetadataStore>.Decorate(
                services, nameof(IAttachmentMetadataStore.CreateAsync), other.WriteOnceAsync);
        });
        using var client = await SignedAsync(factory, subject);
        other.Client = GateSupport.Signed(factory, subject);
        var accountId = await CreateAccountAsync(client, "Checking");
        var categoryId = await CreatedIdAsync(client, "/api/categories", new { Name = "Shopping" });
        var transactionId = await CreateExpenseAsync(client, accountId, categoryId);
        var tagId = await CreatedIdAsync(client, "/api/tags", new { Name = "Receipt" });
        var created = await VersionAsync(transactionId);
        other.Write = device => device.PostAsync($"/api/transactions/{transactionId}/tags/{tagId}", null);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent([.. "%PDF-"u8, 1, 2, 3]);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "receipt.pdf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/transactions/{transactionId}/attachments")
        {
            Content = form
        };
        request.Headers.TryAddWithoutValidation("If-Match", Quoted(created));

        using var response = await client.SendAsync(request);

        await AssertChangedSinceAsync(response, transactionId);
        Assert.True(other.Wrote);
        await using var context = CreateContext();
        Assert.False(await context.Attachments.IgnoreQueryFilters().AnyAsync());
        Assert.Equal(0, storage.Count);
        Assert.Equal(await CounterAsync(), await VersionAsync(transactionId));
    }

    [FunctionalTheory]
    [InlineData("movements")]
    [InlineData("valuations")]
    public async Task GivenInvestmentChangedAfterTheFilter_WhenMovementOrValuationRecorded_Then412AndNothingKept(
        string route)
    {
        // A movement or a valuation journals only itself, never the investment its route names.
        var subject = Guid.NewGuid();
        using var other = new OtherDevice();
        await using var factory = Start(syncOn: true, services =>
        {
            if (route == "movements")
            {
                StoreHook<IInvestmentMovementStore>.Decorate(
                    services, nameof(IInvestmentMovementStore.RecordAsync), other.WriteOnceAsync);
            }
            else
            {
                StoreHook<IInvestmentValuationStore>.Decorate(
                    services, nameof(IInvestmentValuationStore.RecordAsync), other.WriteOnceAsync);
            }
        });
        using var client = await SignedAsync(factory, subject);
        other.Client = GateSupport.Signed(factory, subject);
        var investmentId = await CreatedIdAsync(client, "/api/investments", new
        {
            Instrument = "Treasury",
            InvestmentType = InvestmentType.FixedIncome,
            CurrencyCode = "BRL"
        });
        var created = await VersionAsync(investmentId);
        other.Write = device => device.PutAsJsonAsync($"/api/investments/{investmentId}", new
        {
            Instrument = "Renamed",
            InvestmentType = InvestmentType.FixedIncome
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/investments/{investmentId}/{route}")
        {
            Content = route == "movements"
                ? JsonContent.Create(new
                {
                    MovementType = InvestmentMovementType.Contribution,
                    Amount = 100m,
                    OccurredOn = new DateOnly(2026, 9, 4)
                })
                : JsonContent.Create(new { Value = 100m, ValuedOn = new DateOnly(2026, 9, 4) })
        };
        request.Headers.TryAddWithoutValidation("If-Match", Quoted(created));

        using var response = await client.SendAsync(request);

        await AssertChangedSinceAsync(response, investmentId);
        Assert.True(other.Wrote);
        await using var context = CreateContext();
        Assert.False(await context.InvestmentMovements.AnyAsync());
        Assert.False(await context.InvestmentValuations.AnyAsync());
        Assert.Equal(await CounterAsync(), await VersionAsync(investmentId));
    }

    [FunctionalFact]
    public async Task GivenAnotherAccountsRecord_WhenUpdatedWithIfMatch_Then404()
    {
        await using var factory = Start(syncOn: true);
        using var owner = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreateAccountAsync(owner, "Checking");
        (await owner.SendAsync(Rename(id, "Second", null))).EnsureSuccessStatusCode();
        var version = await VersionAsync(id);
        Assert.True(version > 1);
        using var stranger = await SignedAsync(factory, Guid.NewGuid());

        using var response = await stranger.SendAsync(Rename(id, "Taken", Quoted(1)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Second", await NameAsync(owner, id));
        Assert.Equal(version, await VersionAsync(id));
    }

    [FunctionalFact]
    public async Task GivenSuspendedSubscriptionAndStaleIfMatch_WhenSynchronized_Then402BeforeThe412()
    {
        // The billing gate on the route answers before the precondition.
        var subject = Guid.NewGuid();
        await using var factory = GateSupport.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = "true" });
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Suspended, Plan.SyncOpenFinance);
        var connectionId = Guid.NewGuid();
        await using (var context = CreateContext())
        {
            var userId = await context.UserProfiles.Where(item => item.ExternalSubject == subject.ToString("D"))
                .Select(item => item.Id).SingleAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO fortuna.sync_change (user_id, resource, public_id, sequence, kind, changed_at) VALUES ({userId}, 'connections', {connectionId}, 5, 1, now())");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/connections/{connectionId}/sync")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.TryAddWithoutValidation("If-Match", Quoted(1));

        using var response = await client.SendAsync(request);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, "payment-overdue");
    }

    private WebApplicationFactory<Program> Start(bool syncOn, Action<IServiceCollection>? configure = null) =>
        SyncTestHost.Start(
            database,
            configure: configure,
            settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = syncOn ? "true" : "false" });

    private static async Task<HttpClient> SignedAsync(WebApplicationFactory<Program> factory, Guid subject)
    {
        var client = GateSupport.Signed(factory, subject);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();

        return client;
    }

    private static string Quoted(long version) => $"\"{version}\"";

    private static HttpRequestMessage Rename(Guid id, string name, string? ifMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/accounts/{id}")
        {
            Content = JsonContent.Create(new { Name = name, AccountType = FinancialAccountType.Checking })
        };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return request;
    }

    private static async Task AssertChangedSinceAsync(HttpResponseMessage response, Guid id)
    {
        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PreconditionFailed, SyncRefusal.ChangedSince);
        var body = await response.Content.ReadAsStringAsync();
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(SyncMessages.ChangedSince, root.GetProperty("errors").EnumerateArray().First().GetString());
        Assert.DoesNotContain(id.ToString("D"), body, StringComparison.OrdinalIgnoreCase);
        Assert.False(response.Headers.Contains(SyncHeaders.Versions));
    }

    private static async Task<Guid> CreateAccountAsync(HttpClient client, string name) =>
        await CreatedIdAsync(client, "/api/accounts", new
        {
            Name = name,
            AccountType = FinancialAccountType.Checking,
            CurrencyCode = "BRL",
            OpeningBalance = 0m
        });

    private static async Task<Guid> CreatedIdAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        return root.GetProperty("data").GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateExpenseAsync(HttpClient client, Guid accountId, Guid categoryId) =>
        await CreatedIdAsync(client, "/api/transactions", new
        {
            OccurredOn = new DateOnly(2026, 9, 4),
            Amount = 10m,
            Direction = TransactionDirection.Expense,
            FinancialAccountId = accountId,
            CategoryId = categoryId,
            Description = "Groceries"
        });

    private static async Task<Guid> TransactionCategoryAsync(HttpClient client, Guid transactionId)
    {
        using var response = await client.GetAsync($"/api/transactions/{transactionId}");
        response.EnsureSuccessStatusCode();
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        return root.GetProperty("data").GetProperty("categoryId").GetGuid();
    }

    private static async Task<string?> NameAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync($"/api/accounts/{id}?includeDeleted=true");
        response.EnsureSuccessStatusCode();
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        return root.GetProperty("data").GetProperty("name").GetString();
    }

    /// <summary>The record's journal sequence, 0 without a row (read here, not through the server's reader).</summary>
    private async Task<long> VersionAsync(Guid id)
    {
        await using var context = CreateContext();

        return await context.SyncChanges.Where(item => item.PublicId == id)
            .Select(item => (long?)item.Sequence).SingleOrDefaultAsync() ?? 0;
    }

    private async Task<SyncChangeKind?> KindAsync(Guid id)
    {
        await using var context = CreateContext();

        return await context.SyncChanges.Where(item => item.PublicId == id)
            .Select(item => (SyncChangeKind?)item.Kind).SingleOrDefaultAsync();
    }

    /// <summary>Whether the account is soft-deleted; null once it is gone.</summary>
    private async Task<bool?> DeletedAsync(Guid id)
    {
        await using var context = CreateContext();

        return await context.FinancialAccounts.IgnoreQueryFilters().Where(item => item.PublicId == id)
            .Select(item => (bool?)item.IsDeleted).SingleOrDefaultAsync();
    }

    /// <summary>The only account's counter (its last sequence), 0 before it has one.</summary>
    private async Task<long> CounterAsync()
    {
        await using var context = CreateContext();

        return await context.SyncAccounts.Where(item => item.UserId != null)
            .Select(item => (long?)item.LastSequence).SingleOrDefaultAsync() ?? 0;
    }

    private AppDbContext CreateContext() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.GetConnectionString()).Options,
        NullLoggerFactory.Instance,
        DatabaseDiagnosticsOptions.Disabled);

    private sealed class CallCount
    {
        private int value;

        public int Value => Volatile.Read(ref value);

        public int Increment() => Interlocked.Increment(ref value);
    }

    /// <summary>
    ///     Another device of the same account: its write runs once, from inside the first request a hooked store
    ///     sees, after the precondition filter let that request through and before the store writes.
    /// </summary>
    private sealed class OtherDevice : IDisposable
    {
        private int calls;

        public HttpClient? Client { get; set; }
        public Func<HttpClient, Task<HttpResponseMessage>>? Write { get; set; }
        public bool Wrote { get; private set; }

        public async Task WriteOnceAsync()
        {
            if (Interlocked.Increment(ref calls) != 1 || Write is null)
            {
                return;
            }

            using var response = await Write(Client!);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Wrote = true;
        }

        public void Dispose() => Client?.Dispose();
    }

    /// <summary>Decorates the registered <typeparamref name="TService" />: the named method first runs the hook.</summary>
    private class StoreHook<TService> : DispatchProxy where TService : class
    {
        private TService inner = null!;
        private string method = null!;
        private Func<Task> hook = null!;

        public static void Decorate(IServiceCollection services, string method, Func<Task> hook)
        {
            var registered = services.Last(descriptor => descriptor.ServiceType == typeof(TService));
            services.Remove(registered);
            services.AddScoped(provider =>
            {
                var proxy = Create<TService, StoreHook<TService>>();
                var decorator = (StoreHook<TService>)(object)proxy;
                decorator.inner = registered.ImplementationFactory is { } factory
                    ? (TService)factory(provider)
                    : (TService)ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!);
                decorator.method = method;
                decorator.hook = hook;

                return proxy;
            });
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != method)
            {
                return Call(targetMethod, args);
            }

            return typeof(StoreHook<TService>)
                .GetMethod(nameof(HookedAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0])
                .Invoke(this, [targetMethod, args]);
        }

        private async Task<TResult> HookedAsync<TResult>(MethodInfo targetMethod, object?[]? args)
        {
            await hook();

            return await (Task<TResult>)Call(targetMethod, args)!;
        }

        private object? Call(MethodInfo targetMethod, object?[]? args)
        {
            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Throw(exception.InnerException);

                throw;
            }
        }
    }

    private sealed class MemoryStorage : IAttachmentStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new(StringComparer.Ordinal);

        public int Count => values.Count;

        public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            values[key] = copy.ToArray();
        }

        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(values.TryGetValue(key, out var content)
                ? AttachmentReadResult.Found(new MemoryStream(content, writable: false))
                : AttachmentReadResult.NotFound);

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            values.TryRemove(key, out _);

            return Task.CompletedTask;
        }

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken)
        {
            foreach (var key in values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
            {
                values.TryRemove(key, out _);
            }

            return Task.CompletedTask;
        }

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
