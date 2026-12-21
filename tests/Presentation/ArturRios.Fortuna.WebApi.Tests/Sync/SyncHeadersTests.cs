using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Transactions;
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
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    public async Task GivenReplayIdWithoutCopyCursor_WhenWrite_Then400InvalidCursor()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, Guid.NewGuid().ToString("D"));

        using var response = await client.SendAsync(request);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.BadRequest, SyncRefusal.InvalidCursor);
        Assert.Equal(SyncMessages.CopyCursorInvalid, await FirstErrorAsync(response));
        await using var context = CreateContext();
        Assert.False(await context.Counterparties.AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenMalformedCopyCursor_WhenWrite_Then400InvalidCursor()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, Guid.NewGuid().ToString("D"));
        request.Headers.Add(SyncHeaders.CopyCursor, "nope");

        using var response = await client.SendAsync(request);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.BadRequest, SyncRefusal.InvalidCursor);
        Assert.Equal(SyncMessages.CopyCursorInvalid, await FirstErrorAsync(response));
        await using var context = CreateContext();
        Assert.False(await context.Counterparties.AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenCopyCursorOfAnotherAccount_WhenWrite_Then409CopyAccountErased()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, Guid.NewGuid().ToString("D"));
        request.Headers.Add(SyncHeaders.CopyCursor, SyncCursor.Start(Guid.NewGuid()).Encode());

        using var response = await client.SendAsync(request);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, SyncRefusal.CopyAccountErased);
        Assert.Equal(SyncMessages.CopyAccountErased, await FirstErrorAsync(response));
        await using var context = CreateContext();
        Assert.False(await context.Counterparties.AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenCopyCursorOfTheAccount_WhenWrite_ThenWritten()
    {
        await using var factory = Start(syncOn: true);
        var (client, cursor) = await SignedWithCursorAsync(factory);
        using var _ = client;
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, Guid.NewGuid().ToString("D"));
        request.Headers.Add(SyncHeaders.CopyCursor, cursor);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.Contains(SyncHeaders.Versions));
    }

    [FunctionalFact]
    public async Task GivenErasedAccount_WhenTheOldCopyWrites_Then409AndNothingRecreated()
    {
        await using var factory = Start(syncOn: true);
        var subject = Guid.NewGuid();
        using var client = GateSupport.Signed(factory, subject);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var cursor = await CursorOfAsync(subject);
        using var first = Counterparty("Acme");
        first.Headers.Add(SyncHeaders.ReplayId, Guid.NewGuid().ToString("D"));
        first.Headers.Add(SyncHeaders.CopyCursor, cursor);
        (await client.SendAsync(first)).EnsureSuccessStatusCode();
        using var erased = await client.PostAsJsonAsync("/api/me/erasure", new { Confirmation = "ERASE" });
        Assert.True(erased.IsSuccessStatusCode, await erased.Content.ReadAsStringAsync());

        using var request = Counterparty("Beta");
        request.Headers.Add(SyncHeaders.ReplayId, Guid.NewGuid().ToString("D"));
        request.Headers.Add(SyncHeaders.CopyCursor, cursor);
        using var response = await client.SendAsync(request);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, SyncRefusal.CopyAccountErased);
        Assert.Equal(SyncMessages.CopyAccountErased, await FirstErrorAsync(response));
        await using var context = CreateContext();
        Assert.False(await context.Counterparties.AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenOldAccountsReplayId_WhenRefused_ThenNoReceiptAnswers()
    {
        await using var factory = Start(syncOn: true);
        var subject = Guid.NewGuid();
        using var client = GateSupport.Signed(factory, subject);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var cursor = await CursorOfAsync(subject);
        var replay = Guid.NewGuid();
        using var first = Counterparty("Acme");
        first.Headers.Add(SyncHeaders.ReplayId, replay.ToString("D"));
        first.Headers.Add(SyncHeaders.CopyCursor, cursor);
        (await client.SendAsync(first)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/me/erasure", new { Confirmation = "ERASE" })).EnsureSuccessStatusCode();

        using var again = Counterparty("Acme");
        again.Headers.Add(SyncHeaders.ReplayId, replay.ToString("D"));
        again.Headers.Add(SyncHeaders.CopyCursor, cursor);
        using var response = await client.SendAsync(again);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, SyncRefusal.CopyAccountErased);
        Assert.False(response.Headers.Contains(SyncHeaders.Replayed));
    }

    [FunctionalFact]
    public async Task GivenKeptReceipt_WhenRepeatedWithAnotherAccountsCursor_Then409NotTheReceipt()
    {
        await using var factory = Start(syncOn: true);
        var (client, cursor) = await SignedWithCursorAsync(factory);
        using var _ = client;
        var replay = Guid.NewGuid();
        using var first = Counterparty("Acme");
        first.Headers.Add(SyncHeaders.ReplayId, replay.ToString("D"));
        first.Headers.Add(SyncHeaders.CopyCursor, cursor);
        (await client.SendAsync(first)).EnsureSuccessStatusCode();

        using var again = Counterparty("Acme");
        again.Headers.Add(SyncHeaders.ReplayId, replay.ToString("D"));
        again.Headers.Add(SyncHeaders.CopyCursor, SyncCursor.Start(Guid.NewGuid()).Encode());
        using var response = await client.SendAsync(again);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, SyncRefusal.CopyAccountErased);
        Assert.False(response.Headers.Contains(SyncHeaders.Replayed));
    }

    [FunctionalTheory]
    [InlineData(null)]
    [InlineData("nope")]
    public async Task GivenSyncOff_WhenCopyCursorMissingOrMalformed_ThenWritten(string? cursor)
    {
        await using var factory = Start(syncOn: false);
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, Guid.NewGuid().ToString("D"));
        if (cursor is not null)
        {
            request.Headers.Add(SyncHeaders.CopyCursor, cursor);
        }

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoReplayId_WhenWriteWithoutCopyCursor_ThenWritten()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        using var request = Counterparty("Acme");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenReplayId_WhenWrite_ThenTheJournalRowCarriesIt()
    {
        await using var factory = Start(syncOn: true);
        var (client, cursor) = await SignedWithCursorAsync(factory);
        using var _ = client;
        var replay = Guid.NewGuid();
        using var request = Counterparty("Acme");
        request.Headers.Add(SyncHeaders.ReplayId, replay.ToString("D").ToUpperInvariant());
        request.Headers.Add(SyncHeaders.CopyCursor, cursor);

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

    [FunctionalFact]
    public async Task GivenReassignOverTheLimit_WhenAnswered_ThenVersionsNamesTheRangeOfExactlyItsJournalRows()
    {
        await using var factory = Start(syncOn: true, versionsLimit: 3);
        using var client = await SignedAsync(factory);
        var (sourceId, targetId, moved) = await SeedReassignmentAsync(client, 4);
        await using (var seed = CreateContext())
        {
            // The exchange rates' counter, which the range's cursor carries.
            await seed.Database.ExecuteSqlRawAsync(
                "INSERT INTO fortuna.sync_account (user_id, last_sequence, removed_through) VALUES (NULL, 37, 0) " +
                "ON CONFLICT (user_id) DO UPDATE SET last_sequence = 37");
        }

        using var response = await client.PostAsJsonAsync(
            $"/api/categories/{sourceId}/reassign", new { TargetCategoryId = targetId });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var root = JsonDocument.Parse(Header(response, SyncHeaders.Versions)).RootElement;
        Assert.False(root.TryGetProperty("versions", out _));
        Assert.True(SyncCursor.TryDecode(root.GetProperty("range").GetProperty("after").GetString(), out var cursor));
        var after = cursor.AccountSequence;
        var through = root.GetProperty("range").GetProperty("through").GetInt64();
        await using var context = CreateContext();
        var user = await context.SyncAccounts.SingleAsync(item => item.UserId != null);
        var profile = await context.UserProfiles.SingleAsync(item => item.Id == user.UserId);
        Assert.Equal(profile.PublicId, cursor.AccountId);
        Assert.Equal(37, cursor.RateSequence);
        Assert.Equal(user.LastSequence, through);
        var rows = await context.SyncChanges
            .Where(item => item.UserId == user.UserId && item.Sequence > after && item.Sequence <= through)
            .ToListAsync();
        Assert.Equal(moved.Order(), rows.Select(row => row.PublicId).Order());
        Assert.All(rows, row => Assert.Equal(SyncChangeKind.Upsert, row.Kind));
        Assert.Equal(4, through - after);
    }

    [FunctionalFact]
    public async Task GivenRequestCommittingTwiceAroundAnotherWrite_WhenOverTheLimit_ThenVersionsListsItsOwnRecords()
    {
        // R36: between a request's two commits the account's counter is free, and another write of the account takes
        // the sequence between them. A range over both commits would hand the device that write's version.
        HttpClient? other = null;
        Guid foreign = default;
        Guid second = default;
        await using var factory = Start(syncOn: true, versionsLimit: 1, configure: services =>
            CounterpartyStoreProxy.Decorate(services, async (provider, invokeAsync) =>
            {
                await invokeAsync();
                foreign = await CreatedIdAsync(other!, "/api/tags", new { Name = "Foreign" });
                var context = provider.GetRequiredService<AppDbContext>();
                var counterparty = new Counterparty(await context.UserProfiles.SingleAsync(), "Second",
                    DateTimeOffset.UtcNow);
                context.Counterparties.Add(counterparty);
                await context.SaveChangesAsync();
                second = counterparty.PublicId;
            }));
        using var client = await SignedAsync(factory);
        other = client;

        using var response = await client.SendAsync(Counterparty("Acme"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var root = JsonDocument.Parse(Header(response, SyncHeaders.Versions)).RootElement;
        Assert.False(root.TryGetProperty("range", out _));
        var versions = Versions(response).Versions;
        Assert.Equal(new[] { await DataIdAsync(response), second }.Order(), versions.Keys.Order());
        Assert.DoesNotContain(foreign, versions.Keys);
    }

    [FunctionalFact]
    public async Task GivenReassignAtTheLimit_WhenAnswered_ThenVersionsListsEveryRecord()
    {
        await using var factory = Start(syncOn: true, versionsLimit: 3);
        using var client = await SignedAsync(factory);
        var (sourceId, targetId, moved) = await SeedReassignmentAsync(client, 3);

        using var response = await client.PostAsJsonAsync(
            $"/api/categories/{sourceId}/reassign", new { TargetCategoryId = targetId });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(moved.Order(), Versions(response).Versions.Keys.Order());
    }

    [FunctionalFact]
    public async Task GivenNoAssignedIdsHeader_WhenWrite_ThenTheRequestHasItsOwnEmptyIds()
    {
        AssignedIds? seen = null;
        await using var factory = Start(syncOn: true, services =>
            CounterpartyStoreProxy.Decorate(services, (provider, _) =>
            {
                seen = AssignedIds.Of(provider.GetRequiredService<ISyncRequestAccessor>());

                return Task.CompletedTask;
            }));
        using var client = await SignedAsync(factory);

        using var response = await client.SendAsync(Counterparty("Acme"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(seen);
        Assert.NotSame(AssignedIds.None, seen);
        Assert.Empty(seen.All);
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

    [FunctionalTheory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task GivenHandlerRefusesACarriedWrite_WhenAnswered_ThenDataIsNull(HttpStatusCode status)
    {
        // OpenAPI documents a carried route's 400 and 409 as SyncRefusalDataOutput (data: {code}): a handler's own
        // failure fits that schema only because its data is null.
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory);
        await CreatedIdAsync(client, "/api/accounts", Account("Checking"));

        using var response = await client.PostAsJsonAsync("/api/accounts",
            Account(status == HttpStatusCode.Conflict ? "Checking" : ""));

        Assert.Equal(status, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("data").ValueKind);
        Assert.NotEmpty(root.GetProperty("errors").EnumerateArray());
    }

    private WebApplicationFactory<Program> Start(
        bool syncOn,
        Action<IServiceCollection>? configure = null,
        int? versionsLimit = null) =>
        SyncTestHost.Start(
            database,
            configure: services =>
            {
                if (versionsLimit is { } limit)
                {
                    services.RemoveAll<SyncOptions>();
                    services.AddSingleton(new SyncOptions(
                        true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays)
                    {
                        VersionsHeaderLimit = limit
                    });
                }

                configure?.Invoke(services);
            },
            settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = syncOn ? "true" : "false" });

    /// <summary>An account, two categories and <paramref name="count" /> expenses in the first; their ids.</summary>
    private static async Task<(Guid Source, Guid Target, Guid[] Moved)> SeedReassignmentAsync(
        HttpClient client,
        int count)
    {
        var accountId = await CreatedIdAsync(client, "/api/accounts", Account("Checking"));
        var sourceId = await CreatedIdAsync(client, "/api/categories", new { Name = "Source" });
        var targetId = await CreatedIdAsync(client, "/api/categories", new { Name = "Target" });
        var moved = new List<Guid>();
        for (var index = 0; index < count; index++)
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

        return (sourceId, targetId, moved.ToArray());
    }

    private static async Task<Guid> CreatedIdAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());

        return await DataIdAsync(response);
    }

    /// <summary>A signed-in client whose profile is already provisioned, so a write's answer names its own records only.</summary>
    private static async Task<HttpClient> SignedAsync(WebApplicationFactory<Program> factory)
    {
        var client = GateSupport.Signed(factory, Guid.NewGuid());
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();

        return client;
    }

    /// <summary>A provisioned client and the feed cursor of its account, as a copy of that account would send.</summary>
    private async Task<(HttpClient Client, string Cursor)> SignedWithCursorAsync(WebApplicationFactory<Program> factory)
    {
        var subject = Guid.NewGuid();
        var client = GateSupport.Signed(factory, subject);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();

        return (client, await CursorOfAsync(subject));
    }

    private async Task<string> CursorOfAsync(Guid subject)
    {
        await using var context = CreateContext();
        var profile = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));

        return SyncCursor.Start(profile.PublicId).Encode();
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

    /// <summary>The list form's <c>observed</c> ids: versions reported without the request having written them (R35).</summary>
    internal static Guid[] Observed(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues(SyncHeaders.Versions, out var values), "No Fortuna-Versions header.");

        return JsonDocument.Parse(Assert.Single(values)).RootElement.GetProperty("observed").EnumerateArray()
            .Select(item => item.GetGuid()).ToArray();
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
    internal class CounterpartyStoreProxy : DispatchProxy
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
