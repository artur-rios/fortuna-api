using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     A replayed write (<c>Fortuna-Replay-Id</c>, sync on) is applied once: a repeat gets the first answer from its
///     receipt, a repeat of one still running is told to retry, and a repeat whose receipt was lost after the write
///     committed (a crash) is answered as applied from what the journal and the stored mappings say it did.
/// </summary>
[Collection("Billing")]
public sealed class ReplayReceiptTests : IAsyncLifetime
{
    private static readonly DateOnly OnTheTenth = new(2026, 1, 10);
    private static readonly DateOnly Closing = new(2026, 1, 20);
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenReplayedCreate_WhenRepeated_ThenSameStatusHeadersAndBodyAndAppliedOnce()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = Guid.NewGuid();
        var replay = Guid.NewGuid();

        using var first = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });
        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.False(first.Headers.Contains(SyncHeaders.Replayed));
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        await AssertSameAnswerAsync(first, repeat);
        Assert.Equal(first.Headers.Location, repeat.Headers.Location);
        await using var context = CreateContext();
        Assert.Equal(id, (await context.FinancialAccounts.SingleAsync()).PublicId);
        var receipt = await context.ReplayReceipts.SingleAsync();
        Assert.Equal(replay.ToString("D"), receipt.ReplayId);
        Assert.Equal(201, receipt.Status);
    }

    [FunctionalFact]
    public async Task GivenReplayedUpdateWithIfMatch_WhenRepeatedAfterALostResponse_ThenNot412()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreatedIdAsync(client, "/api/accounts", NewAccount("Checking"));
        var version = await VersionAsync(id);
        var replay = Guid.NewGuid();

        using var first = await SendAsync(client, HttpMethod.Put, $"/api/accounts/{id}", Rename("Renamed"),
            replay, ifMatch: version);
        var renamed = await VersionAsync(id);
        // The answer was lost: the device sends the same replay again, still based on the version it knew.
        using var repeat = await SendAsync(client, HttpMethod.Put, $"/api/accounts/{id}", Rename("Renamed"),
            replay, ifMatch: version);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(renamed > version);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        await AssertSameAnswerAsync(first, repeat);
        Assert.Equal(renamed, await VersionAsync(id));
    }

    [FunctionalFact]
    public async Task GivenRefusedReplay_WhenRepeated_ThenTheSameRefusal()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var missing = Guid.NewGuid();
        var replay = Guid.NewGuid();

        using var first = await SendAsync(client, HttpMethod.Put, $"/api/accounts/{missing}", Rename("Renamed"), replay);
        // The record exists by the time the repeat arrives: the answer still is the first one, 404.
        await CreatedIdAsync(client, "/api/accounts", NewAccount("Checking"), new() { [SyncRoles.Id] = missing });
        using var repeat = await SendAsync(client, HttpMethod.Put, $"/api/accounts/{missing}", Rename("Renamed"), replay);

        Assert.Equal(HttpStatusCode.NotFound, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, repeat.StatusCode);
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        await AssertSameAnswerAsync(first, repeat);
        await using var context = CreateContext();
        Assert.Equal("Checking", (await context.FinancialAccounts.SingleAsync()).Name);
    }

    [FunctionalFact]
    public async Task GivenPaymentRequired_WhenReplayed_ThenNoReceiptAndApplyLater()
    {
        var subject = Guid.NewGuid();
        await using var factory = GateSupport.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = "true" });
        using var client = GateSupport.Signed(factory, subject);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var id = Guid.NewGuid();
        var replay = Guid.NewGuid();

        using var refused = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });
        await using (var context = CreateContext())
        {
            Assert.False(await context.ReplayReceipts.AnyAsync());
        }

        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync);
        using var applied = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });

        Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Created, applied.StatusCode);
        Assert.False(applied.Headers.Contains(SyncHeaders.Replayed));
        await using var after = CreateContext();
        Assert.Equal(id, (await after.FinancialAccounts.SingleAsync()).PublicId);
        Assert.Equal(201, (await after.ReplayReceipts.SingleAsync()).Status);
    }

    [FunctionalTheory]
    [InlineData(StatusCodes.Status402PaymentRequired, false)]
    [InlineData(StatusCodes.Status429TooManyRequests, false)]
    [InlineData(StatusCodes.Status413PayloadTooLarge, true)]
    [InlineData(StatusCodes.Status422UnprocessableEntity, true)]
    public async Task GivenRouteRefusesInsideTheClaim_WhenRepeated_ThenKeptOnlyForAKeptStatus(int status, bool kept)
    {
        // A filter of the route refuses the first delivery (as the billing gate's 402 or 413 would): a refusal the
        // device retries releases the claim, so the repeat applies; any other is the replay's answer.
        var refusals = new SyncJobLockTests.CallCount();
        await using var factory = Start(services => services.Configure<MvcOptions>(mvc =>
            mvc.Filters.Add(new RefuseOnceFilter(status, refusals))));
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = Guid.NewGuid();
        var replay = Guid.NewGuid();

        using var refused = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });
        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });

        Assert.Equal(status, (int)refused.StatusCode);
        Assert.Equal(1, refusals.Value);
        await using var context = CreateContext();
        if (kept)
        {
            Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
            await AssertSameAnswerAsync(refused, repeat);
            Assert.False(await context.FinancialAccounts.AnyAsync());
        }
        else
        {
            Assert.Equal(HttpStatusCode.Created, repeat.StatusCode);
            Assert.False(repeat.Headers.Contains(SyncHeaders.Replayed));
            Assert.Equal(id, (await context.FinancialAccounts.SingleAsync()).PublicId);
        }
    }

    [FunctionalFact]
    public async Task GivenReceiptLostButJournalCarriesTheReplayId_WhenRepeated_ThenAnsweredAppliedWithVersions()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = Guid.NewGuid();
        var replay = Guid.NewGuid();
        using var first = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        await LoseReceiptsAsync();

        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });
        using var again = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });

        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        Assert.Equal(SyncMessages.ReplayApplied, await FirstMessageAsync(repeat));
        Assert.Equal(new Dictionary<Guid, long> { [id] = await VersionAsync(id) },
            SyncHeadersTests.Versions(repeat).Versions);
        Assert.Empty(SyncHeadersTests.Versions(repeat).Purged);
        Assert.False(repeat.Headers.Contains(SyncHeaders.Superseded));
        // The crash rule's answer is kept as the receipt.
        Assert.Equal("true", Header(again, SyncHeaders.Replayed));
        await AssertSameAnswerAsync(repeat, again);
        await using var context = CreateContext();
        Assert.Equal(1, await context.FinancialAccounts.CountAsync());
        Assert.Equal(200, (await context.ReplayReceipts.SingleAsync()).Status);
    }

    [FunctionalFact]
    public async Task GivenHardDeleteReceiptLost_WhenRepeated_ThenTheCrashRuleListsThePurge()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = await CreatedIdAsync(client, "/api/accounts", NewAccount("Checking"));
        (await client.DeleteAsync($"/api/accounts/{id}")).EnsureSuccessStatusCode();
        var replay = Guid.NewGuid();
        using var first = await SendAsync(client, HttpMethod.Delete, $"/api/accounts/{id}/hard", null, replay);
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        await LoseReceiptsAsync();

        using var repeat = await SendAsync(client, HttpMethod.Delete, $"/api/accounts/{id}/hard", null, replay);

        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        Assert.Equal([id], SyncHeadersTests.Versions(repeat).Purged);
        Assert.Empty(SyncHeadersTests.Versions(repeat).Versions);
    }

    [FunctionalTheory]
    [InlineData("changed")]
    [InlineData("removed")]
    public async Task GivenRecordTheReplayMadeWrittenSince_WhenItsReceiptIsLost_ThenTheCrashRuleStillNamesIt(string since)
    {
        // R30: the replay made a transaction and a counterparty; a later write without a replay id moved the
        // transaction's journal row to itself. The crash rule's answer still names the transaction, as it is now, so
        // the device's settle keeps (or removes) it rather than dropping an assigned id it never heard about.
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await AccountSetupAsync(client);
        var transaction = Guid.NewGuid();
        var counterparty = Guid.NewGuid();
        var ids = new Dictionary<string, Guid>
        {
            [SyncRoles.Id] = transaction,
            [SyncRoles.Counterparty("ACME")] = counterparty
        };
        var replay = Guid.NewGuid();
        using (var first = await SendAsync(client, HttpMethod.Post, "/api/transactions",
                   Expense(setup, counterparty: "Acme"), replay, ids))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        if (since == "changed")
        {
            using var changed = await client.PutAsJsonAsync($"/api/transactions/{transaction}", new
            {
                OccurredOn = OnTheTenth,
                Amount = 75m,
                Direction = TransactionDirection.Expense,
                CategoryId = setup.Category,
                Description = "Changed elsewhere",
                Counterparty = "Acme"
            });
            Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        }
        else
        {
            (await client.DeleteAsync($"/api/transactions/{transaction}")).EnsureSuccessStatusCode();
            (await client.DeleteAsync($"/api/transactions/{transaction}/hard")).EnsureSuccessStatusCode();
        }

        await LoseReceiptsAsync();

        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/transactions",
            Expense(setup, counterparty: "Acme"), replay, ids);

        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        var (versions, purged) = SyncHeadersTests.Versions(repeat);
        Assert.Equal(await VersionAsync(counterparty), versions[counterparty]);
        if (since == "changed")
        {
            Assert.Equal(await VersionAsync(transaction), versions[transaction]);
            Assert.DoesNotContain(transaction, purged);
            // R35: its version is a later write's, so the device reads its body; the counterparty is the replay's own.
            Assert.Equal([transaction], SyncHeadersTests.Observed(repeat));
        }
        else
        {
            Assert.Contains(transaction, purged);
            Assert.False(versions.ContainsKey(transaction));
        }
    }

    [FunctionalFact]
    public async Task GivenDeliveryStillRunning_WhenItsClaimAges_ThenItIsRenewed()
    {
        // Only a dead delivery's claim goes stale: a running one renews its claim while it works.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var factory = Start(services =>
        {
            Renewing(services, TimeSpan.FromMilliseconds(100));
            SyncHeadersTests.CounterpartyStoreProxy.Decorate(services, async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            });
        });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var replay = Guid.NewGuid();

        var running = SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var claimed = await ClaimedAtAsync(replay);
        var renewed = claimed;
        for (var wait = 0; wait < 100 && renewed == claimed; wait++)
        {
            await Task.Delay(50);
            renewed = await ClaimedAtAsync(replay);
        }

        release.SetResult();
        using var first = await running;

        Assert.True(renewed > claimed, $"The claim made at {claimed:O} was never renewed.");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenClaimTakenOver_WhenTheFirstDeliveryFails_ThenItsReleaseLeavesTheNewerClaim()
    {
        // A delivery whose claim another took over (it ran past the timeout) must not release the newer claim.
        var takenOver = DateTimeOffset.UtcNow.AddMinutes(1);
        string? replayId = null;
        await using var factory = Start(services => SyncHeadersTests.CounterpartyStoreProxy.Decorate(services,
            async (_, _) =>
            {
                await using var context = CreateContext();
                await context.Database.ExecuteSqlRawAsync(
                    "UPDATE fortuna.replay_receipt SET created_at = {0} WHERE replay_id = {1}", takenOver, replayId!);

                throw new InvalidOperationException("The store failed.");
            }));
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var replay = Guid.NewGuid();
        replayId = replay.ToString("D");

        using var failed = await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        await using var after = CreateContext();
        var claim = await after.ReplayReceipts.SingleAsync();
        Assert.Null(claim.Status);
        Assert.Equal(takenOver.UtcTicks / 10, claim.CreatedAt.UtcTicks / 10);
    }

    [FunctionalFact]
    public async Task GivenSupersedingWriteCrashedBetweenCommitAndReceipt_WhenRepeated_ThenCrashRuleAnswersTheMapping()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await AccountSetupAsync(client);
        var existing = await CreatedIdAsync(client, "/api/counterparties", new { Name = "Acme" });
        var device = Guid.NewGuid();
        var ids = new Dictionary<string, Guid> { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.Counterparty("ACME")] = device };
        var replay = Guid.NewGuid();
        using var first = await SendAsync(client, HttpMethod.Post, "/api/transactions",
            Expense(setup, counterparty: "Acme"), replay, ids);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        await LoseReceiptsAsync();

        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/transactions",
            Expense(setup, counterparty: "Acme"), replay, ids);

        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        Assert.Equal(new Dictionary<Guid, Guid> { [device] = existing }, Superseded(repeat));
        var versions = SyncHeadersTests.Versions(repeat).Versions;
        Assert.Equal(await VersionAsync(existing), versions[existing]);
        Assert.Equal(await VersionAsync(ids[SyncRoles.Id]), versions[ids[SyncRoles.Id]]);
        Assert.Equal([existing], SyncHeadersTests.Observed(repeat));
        await using var context = CreateContext();
        Assert.Equal(1, await context.FinancialTransactions.CountAsync());
        Assert.Equal(1, await context.Counterparties.CountAsync());
    }

    [FunctionalFact]
    public async Task GivenRequestThatOnlySuperseded_WhenItsReceiptIsLost_ThenTheCrashRuleAnswersItsMappings()
    {
        // A resend whose records all exist changed nothing: its mapping, stored on its own (Task 8's fallback), is
        // what the crash rule finds under the replay id.
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var rule = await CreatedIdAsync(client, "/api/recurring-transactions", Rule(await AccountSetupAsync(client)));
        (await client.PostAsJsonAsync("/api/recurring-transactions/materialize", new { })).EnsureSuccessStatusCode();
        await using var read = CreateContext();
        var occurrence = await read.FinancialTransactions
            .Where(item => item.RecurringTransaction != null && item.RecurringTransaction.PublicId == rule)
            .OrderBy(item => item.OccurredOn).Select(item => item.PublicId).FirstAsync();
        var device = Guid.NewGuid();
        var ids = new Dictionary<string, Guid> { [SyncRoles.Occurrence(rule, new DateOnly(2026, 1, 5))] = device };
        var replay = Guid.NewGuid();
        using var first = await SendAsync(client, HttpMethod.Post, "/api/recurring-transactions/materialize", new { },
            replay, ids);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await LoseReceiptsAsync();

        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/recurring-transactions/materialize", new { },
            replay, ids);

        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        Assert.Equal(new Dictionary<Guid, Guid> { [device] = occurrence }, Superseded(repeat));
        Assert.Equal(await VersionAsync(occurrence), SyncHeadersTests.Versions(repeat).Versions[occurrence]);
    }

    [FunctionalFact]
    public async Task GivenClaimInProgress_WhenRepeated_Then503RetryAfter()
    {
        // Review Focus 3: the device timed out and sent the replay again while the first delivery still runs.
        var calls = new SyncJobLockTests.CallCount();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var factory = Start(services => SyncHeadersTests.CounterpartyStoreProxy.Decorate(services,
            async (_, _) =>
            {
                if (calls.Increment() == 1)
                {
                    entered.SetResult();
                    await release.Task;
                }
            }));
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = Guid.NewGuid();
        var replay = Guid.NewGuid();

        var running = SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay,
            new() { [SyncRoles.Id] = id });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay,
            new() { [SyncRoles.Id] = id });
        release.SetResult();
        using var first = await running;
        using var later = await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay,
            new() { [SyncRoles.Id] = id });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, repeat.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), repeat.Headers.RetryAfter?.Delta);
        Assert.Equal(SyncMessages.ReplayInProgress, await FirstErrorAsync(repeat));
        Assert.False(repeat.Headers.Contains(SyncHeaders.Versions));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal("true", Header(later, SyncHeaders.Replayed));
        await AssertSameAnswerAsync(first, later);
        Assert.Equal(1, calls.Value);
        await using var context = CreateContext();
        Assert.Equal(id, (await context.Counterparties.SingleAsync()).PublicId);
    }

    [FunctionalFact]
    public async Task GivenStaleClaim_WhenRepeated_ThenApplied()
    {
        // A claim older than the timeout was left by a delivery that died before it answered and applied nothing.
        await using var factory = Start();
        var subject = Guid.NewGuid();
        using var client = await SignedAsync(factory, subject);
        var replay = Guid.NewGuid();
        await ClaimAsync(subject, replay, DateTimeOffset.UtcNow - ReplayReceipts.ClaimTimeout - TimeSpan.FromSeconds(30));
        var id = Guid.NewGuid();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.False(response.Headers.Contains(SyncHeaders.Replayed));
        await using var context = CreateContext();
        Assert.Equal(id, (await context.FinancialAccounts.SingleAsync()).PublicId);
        Assert.Equal(201, (await context.ReplayReceipts.SingleAsync()).Status);
    }

    [FunctionalFact]
    public async Task GivenFreshClaim_WhenRepeated_Then503AndNothingApplied()
    {
        await using var factory = Start();
        var subject = Guid.NewGuid();
        using var client = await SignedAsync(factory, subject);
        var replay = Guid.NewGuid();
        await ClaimAsync(subject, replay, DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30));

        using var response = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
        await using var context = CreateContext();
        Assert.False(await context.FinancialAccounts.AnyAsync());
        Assert.Null((await context.ReplayReceipts.SingleAsync()).Status);
    }

    [FunctionalFact]
    public async Task GivenServerError_WhenReplayed_ThenClaimReleased()
    {
        var calls = new SyncJobLockTests.CallCount();
        await using var factory = Start(services => SyncHeadersTests.CounterpartyStoreProxy.Decorate(services,
            (_, _) => calls.Increment() == 1
                ? throw new InvalidOperationException("The store failed.")
                : Task.CompletedTask));
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var replay = Guid.NewGuid();

        using var failed = await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay);
        await using (var context = CreateContext())
        {
            Assert.False(await context.ReplayReceipts.AnyAsync());
        }

        using var retried = await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        Assert.False(retried.Headers.Contains(SyncHeaders.Replayed));
        await using var after = CreateContext();
        Assert.Equal(1, await after.Counterparties.CountAsync());
    }

    [FunctionalFact]
    public async Task GivenDeadlockRetried_WhenReplayed_ThenTheReceiptHoldsTheSuccessfulAttempt()
    {
        // FortunaController retries a 40P01 inside the one request: the receipt is the second attempt's answer.
        var attempts = new SyncJobLockTests.CallCount();
        await using var factory = Start(services => SyncHeadersTests.CounterpartyStoreProxy.Decorate(services,
            async (provider, invokeAsync) =>
            {
                if (attempts.Increment() > 1)
                {
                    return;
                }

                var context = provider.GetRequiredService<AppDbContext>();
                await using var transaction = await context.Database.BeginTransactionAsync();
                await invokeAsync();

                throw new DbUpdateException("deadlock", new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01"));
            }));
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var replay = Guid.NewGuid();

        using var first = await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay);
        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" }, replay);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(2, attempts.Value);
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        await AssertSameAnswerAsync(first, repeat);
        await using var context = CreateContext();
        var counterparty = await context.Counterparties.SingleAsync();
        Assert.Equal(counterparty.PublicId, await DataIdAsync(repeat));
        Assert.Equal([counterparty.PublicId], SyncHeadersTests.Versions(repeat).Versions.Keys);
    }

    [FunctionalFact]
    public async Task GivenTwoAccountsWithOneReplayId_WhenEachSends_ThenIndependent()
    {
        await using var factory = Start();
        using var first = await SignedAsync(factory, Guid.NewGuid());
        using var second = await SignedAsync(factory, Guid.NewGuid());
        var replay = Guid.NewGuid();

        using var mine = await SendAsync(first, HttpMethod.Post, "/api/accounts", NewAccount("Mine"), replay);
        using var theirs = await SendAsync(second, HttpMethod.Post, "/api/accounts", NewAccount("Theirs"), replay);
        using var mineAgain = await SendAsync(first, HttpMethod.Post, "/api/accounts", NewAccount("Mine"), replay);
        using var theirsAgain = await SendAsync(second, HttpMethod.Post, "/api/accounts", NewAccount("Theirs"), replay);

        Assert.Equal(HttpStatusCode.Created, mine.StatusCode);
        Assert.Equal(HttpStatusCode.Created, theirs.StatusCode);
        Assert.False(theirs.Headers.Contains(SyncHeaders.Replayed));
        Assert.Equal("Theirs", (await DataAsync(theirs)).GetProperty("name").GetString());
        await AssertSameAnswerAsync(mine, mineAgain);
        await AssertSameAnswerAsync(theirs, theirsAgain);
        Assert.Equal("true", Header(mineAgain, SyncHeaders.Replayed));
        Assert.Equal("true", Header(theirsAgain, SyncHeaders.Replayed));
        await using var context = CreateContext();
        Assert.Equal(["Mine", "Theirs"], await context.FinancialAccounts.Select(item => item.Name).OrderBy(name => name)
            .ToListAsync());
        Assert.Equal(2, await context.ReplayReceipts.CountAsync());
    }

    [FunctionalFact]
    public async Task GivenAnotherAccountsJournalCarriesTheReplayId_WhenThisAccountSendsIt_ThenNotAnsweredFromIt()
    {
        // The crash rule reads this account's journal only: another account's write under the same replay id applied
        // nothing here.
        await using var factory = Start();
        using var other = await SignedAsync(factory, Guid.NewGuid());
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var replay = Guid.NewGuid();
        (await SendAsync(other, HttpMethod.Post, "/api/accounts", NewAccount("Theirs"), replay)).EnsureSuccessStatusCode();
        await LoseReceiptsAsync();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Mine"), replay);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.False(response.Headers.Contains(SyncHeaders.Replayed));
        Assert.Equal("Mine", (await DataAsync(response)).GetProperty("name").GetString());
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenReplayIdSent_ThenIgnored()
    {
        await using var factory = SyncTestHost.Start(database,
            settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = "false" });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var replay = Guid.NewGuid();

        using var first = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("First"), replay);
        using var second = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Second"), replay);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(second.Headers.Contains(SyncHeaders.Replayed));
        await using var context = CreateContext();
        Assert.Equal(2, await context.FinancialAccounts.CountAsync());
        Assert.False(await context.ReplayReceipts.AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenSettleRepeated_WhenItsIdsExist_ThenAnsweredFromTheReceiptNotIdTaken()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var (card, statement, account) = await ClosedStatementAsync(client);
        var ids = new Dictionary<string, Guid> { [SyncRoles.Statement(card, Closing.AddMonths(1))] = Guid.NewGuid() };
        var settle = new { FinancialAccountId = account, Amount = 100m, PaymentDate = new DateOnly(2026, 1, 25) };
        var replay = Guid.NewGuid();

        using var first = await SendAsync(client, HttpMethod.Post, $"/api/statements/{statement}/settle", settle,
            replay, ids);
        using var repeat = await SendAsync(client, HttpMethod.Post, $"/api/statements/{statement}/settle", settle,
            replay, ids);

        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        await AssertSameAnswerAsync(first, repeat);
        await using var context = CreateContext();
        Assert.Equal(2, await context.CreditCardStatements.CountAsync());
        Assert.Equal(1, await context.Transfers.CountAsync());
    }

    [FunctionalFact]
    public async Task GivenAttachmentUploadReplayed_WhenRepeated_ThenTheStoredAnswerAndOneObject()
    {
        var storage = new AssignedIdTests.MemoryStorage();
        await using var factory = Start(services =>
        {
            services.RemoveAll<IAttachmentStore>();
            services.AddSingleton<IAttachmentStore>(storage);
        });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var transaction = await CreatedIdAsync(client, "/api/transactions", Expense(await AccountSetupAsync(client)));
        var replay = Guid.NewGuid();

        using var first = await UploadAsync(client, transaction, replay);
        using var repeat = await UploadAsync(client, transaction, replay);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal("receipt.pdf", (await DataAsync(first)).GetProperty("fileName").GetString());
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        await AssertSameAnswerAsync(first, repeat);
        Assert.Single(storage.Keys);
    }

    [FunctionalFact]
    public async Task GivenAnswerLargerThanTheReceiptKeeps_WhenReplayed_ThenSentWholeAndTheCrashRuleAnswersItsRepeat()
    {
        await using var factory = Start(services =>
        {
            services.RemoveAll<SyncOptions>();
            services.AddSingleton(new SyncOptions(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays)
            {
                ReceiptBodyLimit = 16
            });
        });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = Guid.NewGuid();
        var replay = Guid.NewGuid();

        using var first = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });
        await using (var context = CreateContext())
        {
            Assert.False(await context.ReplayReceipts.AnyAsync());
        }

        using var repeat = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            replay, new() { [SyncRoles.Id] = id });

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(id, await DataIdAsync(first));
        Assert.Equal(new Dictionary<Guid, long> { [id] = await VersionAsync(id) },
            SyncHeadersTests.Versions(first).Versions);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(SyncMessages.ReplayApplied, await FirstMessageAsync(repeat));
    }

    [FunctionalFact]
    public async Task GivenBulkWriteNamingItsRange_WhenRepeated_ThenTheRangeAsSentAndTheCrashRuleNamesItsRows()
    {
        await using var factory = Start(services =>
        {
            services.RemoveAll<SyncOptions>();
            services.AddSingleton(new SyncOptions(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays)
            {
                VersionsHeaderLimit = 2
            });
        });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await AccountSetupAsync(client);
        var target = await CreatedIdAsync(client, "/api/categories", new { Name = "Target" });
        var moved = new List<Guid>();
        for (var index = 0; index < 3; index++)
        {
            moved.Add(await CreatedIdAsync(client, "/api/transactions", Expense(setup)));
        }

        var replay = Guid.NewGuid();
        var reassign = new { TargetCategoryId = target };
        using var first = await SendAsync(client, HttpMethod.Post, $"/api/categories/{setup.Category}/reassign",
            reassign, replay);
        using var repeat = await SendAsync(client, HttpMethod.Post, $"/api/categories/{setup.Category}/reassign",
            reassign, replay);
        await LoseReceiptsAsync();
        using var crashed = await SendAsync(client, HttpMethod.Post, $"/api/categories/{setup.Category}/reassign",
            reassign, replay);

        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var sent = Header(first, SyncHeaders.Versions);
        Assert.Contains("\"range\"", sent, StringComparison.Ordinal);
        Assert.Equal(sent, Header(repeat, SyncHeaders.Versions));
        Assert.Equal("true", Header(repeat, SyncHeaders.Replayed));
        Assert.Equal("true", Header(crashed, SyncHeaders.Replayed));
        var range = JsonDocument.Parse(Header(crashed, SyncHeaders.Versions)).RootElement.GetProperty("range");
        Assert.True(SyncCursor.TryDecode(range.GetProperty("after").GetString(), out var cursor));
        var through = range.GetProperty("through").GetInt64();
        await using var context = CreateContext();
        var rows = await context.SyncChanges
            .Where(item => item.Sequence > cursor.AccountSequence && item.Sequence <= through &&
                           item.UserId == context.UserProfiles.Single(profile => profile.PublicId == cursor.AccountId).Id)
            .Select(item => item.PublicId).ToListAsync();
        Assert.Equal(moved.Order(), rows.Order());
    }

    [FunctionalFact]
    public async Task GivenBulkWriteWithARowMovedSince_WhenTheCrashRuleAnswers_ThenVersionsListsTheRowsItStillCarries()
    {
        // R36: a later write took the journal row in the middle of the replay's rows, so the rows carrying the replay id
        // have a gap; a range over them would name that later write's version.
        await using var factory = Start(services =>
        {
            services.RemoveAll<SyncOptions>();
            services.AddSingleton(new SyncOptions(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays)
            {
                VersionsHeaderLimit = 2
            });
        });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await AccountSetupAsync(client);
        var target = await CreatedIdAsync(client, "/api/categories", new { Name = "Target" });
        for (var index = 0; index < 4; index++)
        {
            await CreatedIdAsync(client, "/api/transactions", Expense(setup));
        }

        var replay = Guid.NewGuid();
        var reassign = new { TargetCategoryId = target };
        using (var first = await SendAsync(client, HttpMethod.Post, $"/api/categories/{setup.Category}/reassign",
                   reassign, replay))
        {
            Assert.Contains("\"range\"", Header(first, SyncHeaders.Versions), StringComparison.Ordinal);
        }

        await LoseReceiptsAsync();
        List<Guid> carried;
        await using (var read = CreateContext())
        {
            carried = await read.SyncChanges.Where(item => item.ReplayId == replay.ToString("D"))
                .OrderBy(item => item.Sequence).Select(item => item.PublicId).ToListAsync();
        }

        using (var changed = await client.PutAsJsonAsync($"/api/transactions/{carried[1]}", new
        {
            OccurredOn = OnTheTenth,
            Amount = 75m,
            Direction = TransactionDirection.Expense,
            CategoryId = target,
            Description = "Changed elsewhere"
        }))
        {
            Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        }

        using var crashed = await SendAsync(client, HttpMethod.Post, $"/api/categories/{setup.Category}/reassign",
            reassign, replay);

        Assert.Equal("true", Header(crashed, SyncHeaders.Replayed));
        Assert.False(JsonDocument.Parse(Header(crashed, SyncHeaders.Versions)).RootElement.TryGetProperty("range", out _));
        var versions = SyncHeadersTests.Versions(crashed).Versions;
        Assert.Equal(carried.Where((_, index) => index != 1).Order(), versions.Keys.Order());
    }

    private WebApplicationFactory<Program> Start(Action<IServiceCollection>? configure = null) =>
        SyncTestHost.Start(database, configure: configure);

    private static async Task<HttpClient> SignedAsync(WebApplicationFactory<Program> factory, Guid subject)
    {
        var client = GateSupport.Signed(factory, subject);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();

        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        object? body,
        Guid replayId,
        Dictionary<string, Guid>? assigned = null,
        long? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        request.Headers.TryAddWithoutValidation(SyncHeaders.ReplayId, replayId.ToString("D"));
        request.Headers.TryAddWithoutValidation(SyncHeaders.CopyCursor, await SyncTestHost.CopyCursorAsync(client));
        if (assigned is not null)
        {
            request.Headers.TryAddWithoutValidation(SyncHeaders.AssignedIds,
                JsonSerializer.Serialize(assigned.ToDictionary(item => item.Key, item => item.Value.ToString("D"))));
        }

        if (ifMatch is { } version)
        {
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        }

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid transactionId, Guid replayId)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent([.. "%PDF-"u8, 1, 2, 3]);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "receipt.pdf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/transactions/{transactionId}/attachments")
        {
            Content = form
        };
        request.Headers.TryAddWithoutValidation(SyncHeaders.ReplayId, replayId.ToString("D"));
        request.Headers.TryAddWithoutValidation(SyncHeaders.CopyCursor, await SyncTestHost.CopyCursorAsync(client));

        return await client.SendAsync(request);
    }

    /// <summary>The same answer, byte for byte: status, content type, the sync headers and the body.</summary>
    private static async Task AssertSameAnswerAsync(HttpResponseMessage expected, HttpResponseMessage actual)
    {
        Assert.Equal(expected.StatusCode, actual.StatusCode);
        Assert.Equal(expected.Content.Headers.ContentType?.ToString(), actual.Content.Headers.ContentType?.ToString());
        Assert.Equal(expected.Headers.Location, actual.Headers.Location);
        Assert.Equal(Values(expected, SyncHeaders.Versions), Values(actual, SyncHeaders.Versions));
        Assert.Equal(Values(expected, SyncHeaders.Superseded), Values(actual, SyncHeaders.Superseded));
        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), await actual.Content.ReadAsByteArrayAsync());
    }

    private static string[] Values(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.ToArray() : [];

    private static string Header(HttpResponseMessage response, string name)
    {
        Assert.True(response.Headers.TryGetValues(name, out var values), $"No {name} header.");

        return Assert.Single(values);
    }

    private static Dictionary<Guid, Guid> Superseded(HttpResponseMessage response) =>
        JsonDocument.Parse(Header(response, SyncHeaders.Superseded)).RootElement.EnumerateObject()
            .ToDictionary(item => Guid.Parse(item.Name), item => item.Value.GetGuid());

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data").Clone();

    private static async Task<Guid> DataIdAsync(HttpResponseMessage response) =>
        (await DataAsync(response)).GetProperty("id").GetGuid();

    private static async Task<string?> FirstErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("errors").EnumerateArray().First().GetString();

    private static async Task<string?> FirstMessageAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("messages").EnumerateArray().First().GetString();

    private static async Task<Guid> CreatedIdAsync(
        HttpClient client,
        string path,
        object body,
        Dictionary<string, Guid>? assigned = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (assigned is not null)
        {
            request.Headers.TryAddWithoutValidation(SyncHeaders.AssignedIds,
                JsonSerializer.Serialize(assigned.ToDictionary(item => item.Key, item => item.Value.ToString("D"))));
        }

        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        return await DataIdAsync(response);
    }

    private sealed record AccountSetup(Guid Account, Guid Category);

    private static async Task<AccountSetup> AccountSetupAsync(HttpClient client) => new(
        await CreatedIdAsync(client, "/api/accounts", NewAccount("Checking")),
        await CreatedIdAsync(client, "/api/categories", new { Name = "Groceries" }));

    /// <summary>A card whose first cycle (closing 2026-01-20) holds a 300 charge and is closed, and an account.</summary>
    private static async Task<(Guid Card, Guid Statement, Guid Account)> ClosedStatementAsync(HttpClient client)
    {
        var card = await CreatedIdAsync(client, "/api/credit-cards", new
        {
            Name = "Card",
            Issuer = "Example Bank",
            CurrencyCode = "BRL",
            CreditLimit = 5000m,
            ClosingDay = 20,
            DueDay = 5,
            LastFourDigits = "1234"
        });
        var category = await CreatedIdAsync(client, "/api/categories", new { Name = "Groceries" });
        using var charge = await client.PostAsJsonAsync("/api/transactions", new
        {
            OccurredOn = OnTheTenth,
            Amount = 300m,
            Direction = TransactionDirection.Expense,
            CreditCardId = card,
            CategoryId = category,
            Description = "Store"
        });
        Assert.True(charge.IsSuccessStatusCode, await charge.Content.ReadAsStringAsync());
        var statement = (await DataAsync(charge)).GetProperty("statementId").GetGuid();
        using (var closed = await client.PostAsync($"/api/statements/{statement}/close", null))
        {
            Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync());
        }

        return (card, statement, await CreatedIdAsync(client, "/api/accounts", NewAccount("Paying")));
    }

    private static object NewAccount(string name) => new
    {
        Name = name,
        AccountType = FinancialAccountType.Checking,
        CurrencyCode = "BRL",
        OpeningBalance = 1000m
    };

    private static object Rename(string name) => new { Name = name, AccountType = FinancialAccountType.Checking };

    private static object Expense(AccountSetup setup, string? counterparty = null) => new
    {
        OccurredOn = OnTheTenth,
        Amount = 50m,
        Direction = TransactionDirection.Expense,
        FinancialAccountId = setup.Account,
        CategoryId = setup.Category,
        Description = "Groceries",
        Counterparty = counterparty
    };

    private static object Rule(AccountSetup setup) => new
    {
        FinancialAccountId = setup.Account,
        CategoryId = setup.Category,
        Direction = TransactionDirection.Expense,
        Amount = 100m,
        Frequency = 1,
        StartsOn = new DateOnly(2026, 1, 5),
        EndsOn = new DateOnly(2026, 1, 12),
        Description = "Gym"
    };

    /// <summary>Has a running delivery renew its claim every <paramref name="interval" />.</summary>
    private static void Renewing(IServiceCollection services, TimeSpan interval)
    {
        services.RemoveAll<SyncOptions>();
        services.AddSingleton(new SyncOptions(true, SyncOptions.DefaultTombstoneDays, SyncOptions.DefaultReceiptDays)
        {
            ReceiptClaimRenewal = interval
        });
    }

    /// <summary>When the replay's claim was last made or renewed.</summary>
    private async Task<DateTimeOffset> ClaimedAtAsync(Guid replayId)
    {
        await using var context = CreateContext();

        return await context.ReplayReceipts.Where(item => item.ReplayId == replayId.ToString("D"))
            .Select(item => item.CreatedAt).SingleAsync();
    }

    /// <summary>Removes every receipt, as a crash between the write's commit and its receipt leaves none answered.</summary>
    private async Task LoseReceiptsAsync()
    {
        await using var context = CreateContext();
        await context.ReplayReceipts.ExecuteDeleteAsync();
    }

    /// <summary>A claim of <paramref name="replayId" /> by <paramref name="subject" />'s account, made at <paramref name="at" />.</summary>
    private async Task ClaimAsync(Guid subject, Guid replayId, DateTimeOffset at)
    {
        await using var context = CreateContext();
        var user = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        context.ReplayReceipts.Add(new ReplayReceipt(user.Id, replayId.ToString("D"), at));
        await context.SaveChangesAsync();
    }

    /// <summary>The record's journal sequence, 0 without a row.</summary>
    private async Task<long> VersionAsync(Guid id)
    {
        await using var context = CreateContext();

        return await context.SyncChanges.Where(item => item.PublicId == id)
            .Select(item => (long?)item.Sequence).SingleOrDefaultAsync() ?? 0;
    }

    private AppDbContext CreateContext() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.GetConnectionString()).Options,
        NullLoggerFactory.Instance,
        DatabaseDiagnosticsOptions.Disabled);

    /// <summary>Answers the first write it sees with <paramref name="status" />, before the action runs.</summary>
    private sealed class RefuseOnceFilter(int status, SyncJobLockTests.CallCount refusals) : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (HttpMethods.IsPost(context.HttpContext.Request.Method) && refusals.Value == 0 &&
                context.HttpContext.Request.Path.StartsWithSegments("/api/accounts"))
            {
                refusals.Increment();
                context.Result = new ObjectResult(new { success = false, errors = new[] { "Refused." } })
                {
                    StatusCode = status
                };

                return;
            }

            await next();
        }
    }
}
