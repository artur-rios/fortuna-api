using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Query.Handlers;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Jobs;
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

/// <summary>The change feed (UC-93) and the records by id (UC-94): <c>GET /api/sync/changes</c> and <c>/records</c>.</summary>
[Collection("Billing")]
public sealed class SyncFeedEndpointsTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenEitherRouteCalled_Then404()
    {
        await using var factory = SyncTestHost.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = "false" });
        using var client = await SignedAsync(factory);

        using var changes = await client.GetAsync("/api/sync/changes");
        using var records = await client.GetAsync($"/api/sync/records?ids={Guid.NewGuid()}");

        foreach (var response in new[] { changes, records })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(SyncMessages.LocalCopiesDisabled, await FirstErrorAsync(response));
        }
    }

    [FunctionalFact]
    public async Task GivenPaymentsOnWithoutSubscription_WhenFeedRead_Then402SubscriptionRequired()
    {
        await using var factory = StartWithPayments();
        using var client = await SignedAsync(factory);

        using var changes = await client.GetAsync("/api/sync/changes");
        using var records = await client.GetAsync($"/api/sync/records?ids={Guid.NewGuid()}");

        await GateSupport.AssertRefusalAsync(changes, HttpStatusCode.PaymentRequired, BillingRefusal.SubscriptionRequired);
        await GateSupport.AssertRefusalAsync(records, HttpStatusCode.PaymentRequired, BillingRefusal.SubscriptionRequired);
    }

    [FunctionalFact]
    public async Task GivenGrant_WhenFeedRead_Then200()
    {
        await using var factory = StartWithPayments();
        var subject = Guid.NewGuid();
        using var client = await SignedAsync(factory, subject);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profile = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
            var subscription = Subscription.ForUser(profile.Id);
            subscription.Grant(Plan.Sync, null, DateTimeOffset.UtcNow);
            context.Subscriptions.Add(subscription);
            await context.SaveChangesAsync();
        }

        using var changes = await client.GetAsync("/api/sync/changes");
        using var records = await client.GetAsync($"/api/sync/records?ids={Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.OK, changes.StatusCode);
        Assert.Equal(HttpStatusCode.OK, records.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAnotherAccountsCursor_WhenRead_Then400InvalidCursor()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        var other = new SyncCursor(Guid.NewGuid(), 0, 0).Encode();

        using var response = await client.GetAsync($"/api/sync/changes?after={other}");

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.BadRequest, SyncRefusal.InvalidCursor);
        Assert.Equal(SyncMessages.InvalidCursor, await FirstErrorAsync(response));
    }

    [FunctionalTheory]
    [InlineData("garbage")]
    [InlineData("MTpub3BlOjE6Mg")]
    public async Task GivenMalformedCursor_WhenRead_Then400InvalidCursor(string after)
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);

        using var response = await client.GetAsync($"/api/sync/changes?after={after}");

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.BadRequest, SyncRefusal.InvalidCursor);
    }

    [FunctionalTheory]
    [InlineData(0)]
    [InlineData(1001)]
    [InlineData(-1)]
    public async Task GivenLimitZeroOr1001_WhenRead_Then400InvalidCursor(int limit)
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);

        using var response = await client.GetAsync($"/api/sync/changes?limit={limit}");

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.BadRequest, SyncRefusal.InvalidCursor);
    }

    [FunctionalFact]
    public async Task GivenCursorBeforeARemovedTombstone_WhenRead_Then410CursorExpired()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        await CreatedIdAsync(client, "/api/accounts", Account("Checking"));
        var (userId, accountId) = await AccountAsync(client);
        await RemoveTombstonesThroughAsync(userId, 5);

        using var expired = await client.GetAsync($"/api/sync/changes?after={new SyncCursor(accountId, 4, 0).Encode()}");
        using var kept = await client.GetAsync($"/api/sync/changes?after={new SyncCursor(accountId, 5, 0).Encode()}");

        await GateSupport.AssertRefusalAsync(expired, HttpStatusCode.Gone, SyncRefusal.CursorExpired);
        Assert.Equal(SyncMessages.CursorExpired, await FirstErrorAsync(expired));
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoAfter_WhenRead_ThenFromTheStart()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        var first = await CreatedIdAsync(client, "/api/accounts", Account("Checking"));
        var second = await CreatedIdAsync(client, "/api/accounts", Account("Savings"));
        var (userId, accountId) = await AccountAsync(client);
        // Removed tombstones never refuse a read from the start (R18): it takes the account's current state whole.
        await RemoveTombstonesThroughAsync(userId, 2);

        using var response = await client.GetAsync("/api/sync/changes");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = await DataAsync(response);
        var changes = data.GetProperty("changes").EnumerateArray().ToArray();
        var sequences = changes.Select(change => change.GetProperty("sequence").GetInt64()).ToArray();
        Assert.Equal(sequences.Order(), sequences);
        Assert.Contains(changes, change => change.GetProperty("resource").GetString() == "profile");
        foreach (var (id, name) in new[] { (first, "Checking"), (second, "Savings") })
        {
            var change = Assert.Single(changes, item => item.GetProperty("id").GetGuid() == id);
            Assert.Equal("financial-accounts", change.GetProperty("resource").GetString());
            Assert.Equal("upsert", change.GetProperty("kind").GetString());
            Assert.Equal(change.GetProperty("sequence").GetInt64(), change.GetProperty("version").GetInt64());
            Assert.Equal(name, change.GetProperty("record").GetProperty("name").GetString());
            Assert.Equal("BRL", change.GetProperty("record").GetProperty("currencyCode").GetString());
        }

        Assert.Empty(data.GetProperty("rates").EnumerateArray());
        Assert.False(data.GetProperty("hasMore").GetBoolean());
        Assert.True(SyncCursor.TryDecode(data.GetProperty("cursor").GetString(), out var cursor));
        Assert.Equal(new SyncCursor(accountId, sequences[^1], 0), cursor);
    }

    [FunctionalFact]
    public async Task GivenOwnUnknownAndOtherAccountsIds_WhenRecordsRead_ThenUpsertsAndPurgesAtVersionZeroWithNullResource()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        using var otherClient = await SignedAsync(factory);
        var own = await CreatedIdAsync(client, "/api/accounts", Account("Checking"));
        var theirs = await CreatedIdAsync(otherClient, "/api/accounts", Account("Theirs"));
        var unknown = Guid.NewGuid();
        long version;
        await using (var context = CreateContext())
        {
            version = (await context.SyncChanges.SingleAsync(item => item.PublicId == own)).Sequence;
        }

        using var response = await client.GetAsync($"/api/sync/records?ids={own},{unknown},{theirs}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var records = (await DataAsync(response)).GetProperty("records").EnumerateArray().ToArray();
        Assert.Equal([own, unknown, theirs], records.Select(record => record.GetProperty("id").GetGuid()));
        Assert.Equal("upsert", records[0].GetProperty("kind").GetString());
        Assert.Equal("financial-accounts", records[0].GetProperty("resource").GetString());
        Assert.Equal(version, records[0].GetProperty("version").GetInt64());
        Assert.Equal("Checking", records[0].GetProperty("record").GetProperty("name").GetString());
        foreach (var purged in records[1..])
        {
            Assert.Equal("purge", purged.GetProperty("kind").GetString());
            Assert.Equal(0, purged.GetProperty("version").GetInt64());
            Assert.Equal(JsonValueKind.Null, purged.GetProperty("resource").ValueKind);
            Assert.Equal(JsonValueKind.Null, purged.GetProperty("record").ValueKind);
        }

        Assert.DoesNotContain("Theirs", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [FunctionalTheory]
    [InlineData(201)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Given201Ids_WhenRecordsRead_Then400(int count)
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        var ids = count switch
        {
            0 => "",
            -1 => $"{Guid.NewGuid()},not-a-guid",
            _ => string.Join(',', Enumerable.Range(0, count).Select(_ => Guid.NewGuid()))
        };

        using var response = await client.GetAsync($"/api/sync/records?ids={ids}");

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.BadRequest, SyncRefusal.InvalidCursor);
    }

    [FunctionalFact]
    public async Task Given200Ids_WhenRecordsRead_ThenEachAnswered()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        var ids = Enumerable.Range(0, GetSyncRecordsQueryHandler.MaximumIds).Select(_ => Guid.NewGuid()).ToArray();

        using var response = await client.GetAsync($"/api/sync/records?ids={string.Join(',', ids)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ids, (await DataAsync(response)).GetProperty("records").EnumerateArray()
            .Select(record => record.GetProperty("id").GetGuid()));
    }

    [FunctionalFact]
    public async Task GivenRepeatedIds_WhenRecordsRead_ThenEachAnsweredAsAsked()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        var own = await CreatedIdAsync(client, "/api/accounts", Account("Checking"));
        var unknown = Guid.NewGuid();

        using var response = await client.GetAsync($"/api/sync/records?ids={own},{unknown},{own},{unknown}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var records = (await DataAsync(response)).GetProperty("records").EnumerateArray().ToArray();
        Assert.Equal(
            [(own, "upsert"), (unknown, "purge"), (own, "upsert"), (unknown, "purge")],
            records.Select(record => (record.GetProperty("id").GetGuid(), record.GetProperty("kind").GetString())));
    }

    [FunctionalFact]
    public async Task GivenSyncOn_WhenArchiveExported_ThenManifestCarriesTheCursorAndSequence()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        var (_, accountId) = await AccountAsync(client);
        await CreatedIdAsync(client, "/api/accounts", Account("Checking"));
        long sequence;
        await using (var context = CreateContext())
        {
            sequence = await context.SyncChanges.Where(row => row.UserId != null).MaxAsync(row => row.Sequence);
        }

        using var requested = await client.PostAsync("/api/me/data-export", null);
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var jobId = (await DataAsync(requested)).GetProperty("jobId").GetGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var job = scope.ServiceProvider.GetServices<IBackgroundJobHandler>()
                .Single(handler => handler.JobType == PersonalDataExportJob.Type);
            await job.ExecuteAsync(
                JsonSerializer.Serialize(new PersonalDataExportJobPayload(jobId), JsonSerializerOptions.Web),
                CancellationToken.None);
        }

        using var download = await client.GetAsync($"/api/me/data-export/{jobId}");

        Assert.Equal("application/zip", download.Content.Headers.ContentType?.MediaType);
        using var zip = new ZipArchive(await download.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        await using var entry = zip.GetEntry("manifest.json")!.Open();
        var manifest = (await JsonDocument.ParseAsync(entry)).RootElement;
        Assert.Equal(sequence, manifest.GetProperty("syncSequence").GetInt64());
        Assert.True(SyncCursor.TryDecode(manifest.GetProperty("syncCursor").GetString(), out var cursor));
        Assert.Equal(accountId, cursor.AccountId);
        Assert.Equal(sequence, cursor.AccountSequence);
    }

    [FunctionalTheory]
    [InlineData("/api/sync/changes?limit=many&unknown=1")]
    [InlineData("/api/sync/records?unknown=1")]
    public async Task GivenSyncOff_WhenRouteCalledWithAnUnreadableQuery_Then404BeforeBinding(string path)
    {
        await using var factory = SyncTestHost.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = "false" });
        using var client = await SignedAsync(factory);

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(SyncMessages.LocalCopiesDisabled, await FirstErrorAsync(response));
    }

    [FunctionalFact]
    public async Task GivenRecordPredatingTheJournal_WhenRecordsRead_ThenVersionZero()
    {
        await using var factory = SyncTestHost.Start(database);
        using var client = await SignedAsync(factory);
        var (userId, _) = await AccountAsync(client);
        Guid predating;
        await using (var context = CreateContext())
        {
            // Written straight to the table, as a record made before local copies were turned on: no journal row.
            var user = await context.UserProfiles.Include(item => item.DisplayCurrency)
                .SingleAsync(item => item.Id == userId);
            var account = new FinancialAccount(
                user, "Before", null, FinancialAccountType.Checking, user.DisplayCurrency, 0m, DateTimeOffset.UtcNow);
            context.FinancialAccounts.Add(account);
            await context.SaveChangesAsync();
            predating = account.PublicId;
        }

        using var response = await client.GetAsync($"/api/sync/records?ids={predating}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var record = Assert.Single((await DataAsync(response)).GetProperty("records").EnumerateArray());
        Assert.Equal("upsert", record.GetProperty("kind").GetString());
        Assert.Equal(0, record.GetProperty("version").GetInt64());
        Assert.Equal("Before", record.GetProperty("record").GetProperty("name").GetString());
    }

    [FunctionalFact]
    public async Task GivenBulkReassignOverTheCap_WhenFeedPagedFromTheRange_ThenExactlyTheRequestsRecords()
    {
        await using var factory = SyncTestHost.Start(database, configure: services =>
        {
            services.RemoveAll<SyncOptions>();
            services.AddSingleton(new SyncOptions(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays)
            {
                VersionsHeaderLimit = 3
            });
        });
        using var client = await SignedAsync(factory);
        var accountId = await CreatedIdAsync(client, "/api/accounts", Account("Checking"));
        var sourceId = await CreatedIdAsync(client, "/api/categories", new { Name = "Source" });
        var targetId = await CreatedIdAsync(client, "/api/categories", new { Name = "Target" });
        var moved = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            moved.Add(await CreatedIdAsync(client, "/api/transactions", new
            {
                OccurredOn = new DateOnly(2026, 9, 4),
                Amount = 10m,
                Direction = TransactionDirection.Expense,
                FinancialAccountId = accountId,
                CategoryId = sourceId,
                Description = $"Expense {index}"
            }));
        }

        using var reassigned = await client.PostAsJsonAsync(
            $"/api/categories/{sourceId}/reassign", new { TargetCategoryId = targetId });
        // A change after the request, which the range must not take in.
        await CreatedIdAsync(client, "/api/accounts", Account("After"));

        Assert.True(reassigned.IsSuccessStatusCode, await reassigned.Content.ReadAsStringAsync());
        var range = JsonDocument.Parse(Assert.Single(reassigned.Headers.GetValues(SyncHeaders.Versions)))
            .RootElement.GetProperty("range");
        var through = range.GetProperty("through").GetInt64();
        var after = range.GetProperty("after").GetString();
        var versions = new Dictionary<Guid, long>();
        var purged = new List<Guid>();
        var done = false;
        for (var page = 0; !done && page < 20; page++)
        {
            using var response = await client.GetAsync($"/api/sync/changes?after={after}&limit=2");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var data = await DataAsync(response);
            foreach (var change in data.GetProperty("changes").EnumerateArray())
            {
                var sequence = change.GetProperty("sequence").GetInt64();
                if (sequence > through)
                {
                    done = true;

                    break;
                }

                var id = change.GetProperty("id").GetGuid();
                if (change.GetProperty("kind").GetString() == "upsert")
                {
                    versions[id] = change.GetProperty("version").GetInt64();
                }
                else
                {
                    purged.Add(id);
                }
            }

            after = data.GetProperty("cursor").GetString();
            done |= !data.GetProperty("hasMore").GetBoolean();
        }

        Assert.Equal(moved.Order(), versions.Keys.Order());
        Assert.Empty(purged);
        await using var context = CreateContext();
        foreach (var (id, version) in versions)
        {
            Assert.Equal((await context.SyncChanges.SingleAsync(item => item.PublicId == id)).Sequence, version);
        }
    }

    private WebApplicationFactory<Program> StartWithPayments() =>
        GateSupport.Start(database, settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = "true" });

    /// <summary>A signed-in client whose profile is already provisioned.</summary>
    private static async Task<HttpClient> SignedAsync(WebApplicationFactory<Program> factory, Guid? subject = null)
    {
        var client = GateSupport.Signed(factory, subject ?? Guid.NewGuid());
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();

        return client;
    }

    /// <summary>The signed-in user's internal id and public account id.</summary>
    private async Task<(long UserId, Guid AccountId)> AccountAsync(HttpClient client)
    {
        using var me = await client.GetAsync("/api/me");
        var accountId = (await DataAsync(me)).GetProperty("id").GetGuid();
        await using var context = CreateContext();
        var userId = await context.UserProfiles.Where(item => item.PublicId == accountId).Select(item => item.Id)
            .SingleAsync();

        return (userId, accountId);
    }

    /// <summary>What the daily clean-up leaves once it removed the account's tombstones through a sequence.</summary>
    private async Task RemoveTombstonesThroughAsync(long userId, long sequence)
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "UPDATE fortuna.sync_account SET removed_through = {0} WHERE user_id = {1}", sequence, userId);
    }

    private static async Task<Guid> CreatedIdAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());

        return (await DataAsync(response)).GetProperty("id").GetGuid();
    }

    private static object Account(string name) => new
    {
        Name = name,
        AccountType = FinancialAccountType.Checking,
        CurrencyCode = "BRL",
        OpeningBalance = 0m
    };

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data").Clone();

    private static async Task<string?> FirstErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("errors").EnumerateArray().First().GetString();

    private AppDbContext CreateContext() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.GetConnectionString()).Options,
        NullLoggerFactory.Instance,
        DatabaseDiagnosticsOptions.Disabled);
}
