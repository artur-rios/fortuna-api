using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     A derived role whose record the server already has under its own id, found by its natural key (FR-SY-13), is
///     answered with that record: <c>Fortuna-Superseded</c> maps the device's id to it, <c>Fortuna-Versions</c> names
///     it at its current version, and with a replay id the mapping is stored in the write's own transaction. A role
///     whose record the request does not make is dropped; a create sent again finds the records its first application
///     made and is answered, not refused.
/// </summary>
[Collection("Billing")]
public sealed class NaturalKeyTests : IAsyncLifetime
{
    private static readonly DateOnly OnTheTenth = new(2026, 1, 10);
    private static readonly DateOnly Closing = new(2026, 1, 20);
    private readonly FreshDatabase database = new();

    public static TheoryData<string> NaturalKeyCases =>
        ["counterparty", "tag", "statement", "transfers category", "occurrence"];

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenCounterpartyExists_WhenTransactionNamesItUnderAnAssignedRole_ThenSupersededToIt(
        bool journaled)
    {
        await using var factory = Start();
        var subject = Guid.NewGuid();
        using var client = await SignedAsync(factory, subject);
        var setup = await AccountSetupAsync(client);
        var existing = journaled
            ? await CreatedIdAsync(client, "/api/counterparties", new { Name = "Acme" })
            : await UnjournaledCounterpartyAsync(subject, "Acme");
        var device = Guid.NewGuid();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/transactions",
            Expense(setup, counterparty: " acme "),
            new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.Counterparty("ACME")] = device });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(new Dictionary<Guid, Guid> { [device] = existing }, Superseded(response));
        Assert.Equal(await VersionAsync(existing), Versions(response)[existing]);
        Assert.Equal(journaled ? await VersionAsync(existing) : 0, Versions(response)[existing]);
        // R35: the server's counterparty is reported without the request having written it; the transaction was.
        Assert.Equal([existing], SyncHeadersTests.Observed(response));
        await using var context = CreateContext();
        Assert.Equal(existing, (await context.Counterparties.SingleAsync()).PublicId);
        Assert.False(await context.SyncChanges.AnyAsync(item => item.PublicId == device));
    }

    [FunctionalFact]
    public async Task GivenTagExists_WhenTransactionNamesItUnderAnAssignedRole_ThenSupersededToIt()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await AccountSetupAsync(client);
        var existing = await CreatedIdAsync(client, "/api/tags", new { Name = "Food" });
        var device = Guid.NewGuid();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/transactions",
            Expense(setup, tags: ["food"]),
            new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.Tag("FOOD")] = device });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(new Dictionary<Guid, Guid> { [device] = existing }, Superseded(response));
        Assert.Equal(await VersionAsync(existing), Versions(response)[existing]);
        await using var context = CreateContext();
        Assert.Equal(existing, (await context.Tags.SingleAsync()).PublicId);
    }

    [FunctionalFact]
    public async Task GivenCycleHasAStatement_WhenChargeAssignsTheStatementRole_ThenSuperseded()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await CardSetupAsync(client);
        var statement = await StatementOfAsync(await CreatedAsync(client, "/api/transactions", Charge(setup, 100m)));
        var device = Guid.NewGuid();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/transactions", Charge(setup, 50m),
            new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.Statement(setup.Card, Closing)] = device });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(new Dictionary<Guid, Guid> { [device] = statement }, Superseded(response));
        Assert.Equal(await VersionAsync(statement), Versions(response)[statement]);
        await using var context = CreateContext();
        Assert.Equal(statement, (await context.CreditCardStatements.SingleAsync()).PublicId);
    }

    [FunctionalFact]
    public async Task GivenTransfersCategoryExists_WhenTransferRecorded_ThenSuperseded()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var (origin, destination) = await TwoAccountsAsync(client);
        (await client.PostAsJsonAsync("/api/transfers", Transfer(origin, destination))).EnsureSuccessStatusCode();
        var transfers = await TransfersCategoryAsync();
        var device = Guid.NewGuid();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/transfers", Transfer(origin, destination),
            new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.TransfersCategory] = device });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(new Dictionary<Guid, Guid> { [device] = transfers }, Superseded(response));
        Assert.Equal(await VersionAsync(transfers), Versions(response)[transfers]);
    }

    [FunctionalFact]
    public async Task GivenOccurrenceAlreadyMaterialized_WhenMaterializeReplayedWithItsRole_ThenSuperseded()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var rule = await RuleAsync(client);
        (await client.PostAsJsonAsync("/api/recurring-transactions/materialize", new { })).EnsureSuccessStatusCode();
        var occurrences = await OccurrencesAsync(rule);
        var devices = occurrences.Keys.ToDictionary(date => SyncRoles.Occurrence(rule, date), _ => Guid.NewGuid());

        using var response = await SendAsync(
            client, HttpMethod.Post, "/api/recurring-transactions/materialize", new { }, devices);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var expected = occurrences.ToDictionary(
            occurrence => devices[SyncRoles.Occurrence(rule, occurrence.Key)], occurrence => occurrence.Value);
        Assert.Equal(expected, Superseded(response));
        var versions = Versions(response);
        foreach (var id in occurrences.Values)
        {
            Assert.Equal(await VersionAsync(id), versions[id]);
        }

        Assert.Equal(occurrences.Count, (await OccurrencesAsync(rule)).Count);
    }

    [FunctionalFact]
    public async Task GivenRoleForARecordNotMade_WhenReplayed_ThenNeitherVersionedNorSuperseded()
    {
        // An account makes nothing but itself: the other roles, a legacy one included, are dropped.
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var id = Guid.NewGuid();
        var dropped = new Dictionary<string, Guid>
        {
            ["movement"] = Guid.NewGuid(),
            ["transaction"] = Guid.NewGuid(),
            [SyncRoles.Outbound] = Guid.NewGuid(),
            [SyncRoles.Statement(Guid.NewGuid(), Closing)] = Guid.NewGuid()
        };

        using var response = await SendAsync(client, HttpMethod.Post, "/api/accounts", NewAccount("Checking"),
            new Dictionary<string, Guid>(dropped) { [SyncRoles.Id] = id }, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var versions = Versions(response);
        Assert.Equal([id], versions.Keys);
        Assert.False(response.Headers.Contains(SyncHeaders.Superseded));
        await using var context = CreateContext();
        Assert.False(await context.SyncChanges.AnyAsync(item => dropped.Values.Contains(item.PublicId)));
        Assert.False(await context.SyncSuperseded.AnyAsync());
    }

    [FunctionalTheory]
    [MemberData(nameof(NaturalKeyCases))]
    public async Task GivenEachNaturalKeyCase_WhenReplayed_ThenStoredMappingsEqualTheHeader(string naturalKey)
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var replayId = Guid.NewGuid();

        using var response = await SupersedingAsync(client, naturalKey, replayId);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var header = Superseded(response);
        Assert.NotEmpty(header);
        await using var context = CreateContext();
        var stored = await context.SyncSuperseded.AsNoTracking()
            .Where(item => item.ReplayId == replayId.ToString("D"))
            .ToDictionaryAsync(item => item.DeviceId, item => item.ServerId);
        Assert.Equal(header, stored);
    }

    [FunctionalFact]
    public async Task GivenSupersedeWithoutReplayId_WhenAnswered_ThenNothingStored()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());

        using var response = await SupersedingAsync(client, "counterparty", replayId: null);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotEmpty(Superseded(response));
        await using var context = CreateContext();
        Assert.False(await context.SyncSuperseded.AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenCreateSentAgainUnderANewReplayId_WhenItsDerivedIdsExist_ThenAnsweredAndEveryIdVersioned()
    {
        // The derived-role decision: the counterparty and the statement the first application made under the device's
        // ids are the records the resend names again, so it is answered as applied, not refused as id-taken.
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await CardSetupAsync(client);
        var ids = new Dictionary<string, Guid>
        {
            [SyncRoles.Id] = Guid.NewGuid(),
            [SyncRoles.Counterparty("CORNER SHOP")] = Guid.NewGuid(),
            [SyncRoles.Statement(setup.Card, Closing)] = Guid.NewGuid()
        };
        using var first = await SendAsync(client, HttpMethod.Post, "/api/transactions",
            Charge(setup, 40m, "Corner Shop"), ids, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        using var again = await SendAsync(client, HttpMethod.Post, "/api/transactions",
            Charge(setup, 40m, "Corner Shop"), ids, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.Equal(ids[SyncRoles.Id], Data(await again.Content.ReadAsStringAsync()).GetProperty("id").GetGuid());
        Assert.False(again.Headers.Contains(SyncHeaders.Superseded));
        var versions = Versions(again);
        foreach (var id in ids.Values)
        {
            Assert.Equal(await VersionAsync(id), versions[id]);
        }

        // R35: the resend wrote none of them, so each comes without a body and the device reads it.
        Assert.Equal(ids.Values.Order(), SyncHeadersTests.Observed(again).Order());

        await using var context = CreateContext();
        Assert.Equal(1, await context.FinancialTransactions.CountAsync());
        Assert.Equal(1, await context.Counterparties.CountAsync());
        Assert.Equal(1, await context.CreditCardStatements.CountAsync());
    }

    [FunctionalFact]
    public async Task GivenMaterializeSentAgain_WhenItsOccurrencesExist_ThenAnsweredAndVersioned()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var rule = await RuleAsync(client);
        var ids = new Dictionary<string, Guid>
        {
            [SyncRoles.Occurrence(rule, new DateOnly(2026, 1, 5))] = Guid.NewGuid(),
            [SyncRoles.Occurrence(rule, new DateOnly(2026, 1, 12))] = Guid.NewGuid()
        };
        using var first = await SendAsync(client, HttpMethod.Post, "/api/recurring-transactions/materialize", new { }, ids);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var again = await SendAsync(client, HttpMethod.Post, "/api/recurring-transactions/materialize", new { }, ids);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.False(again.Headers.Contains(SyncHeaders.Superseded));
        var versions = Versions(again);
        foreach (var id in ids.Values)
        {
            Assert.Equal(await VersionAsync(id), versions[id]);
        }

        Assert.Equal(ids.Values.Order(), (await OccurrencesAsync(rule)).Values.Order());
    }

    [FunctionalTheory]
    [InlineData("transaction")]
    [InlineData("transfer")]
    [InlineData("installment plan")]
    [InlineData("recurring transaction")]
    [InlineData("investment movement")]
    public async Task GivenSameIdAgain_WhenCreated_ThenTheFirstIsAnsweredAndNothingIsAdded(string route)
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var (path, body, roles) = await CreateAsync(client, route);
        var ids = roles.ToDictionary(role => role, _ => Guid.NewGuid());
        using var first = await SendAsync(client, HttpMethod.Post, path, body, ids);
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var rows = await RowsAsync();

        using var again = await SendAsync(client, HttpMethod.Post, path, body, ids);

        Assert.Equal(first.StatusCode, again.StatusCode);
        Assert.Equal(ids[SyncRoles.Id], Data(await again.Content.ReadAsStringAsync()).GetProperty("id").GetGuid());
        Assert.Equal(rows, await RowsAsync());
        var versions = Versions(again);
        foreach (var id in ids.Values)
        {
            Assert.Equal(await VersionAsync(id), versions[id]);
        }
    }

    [FunctionalFact]
    public async Task GivenStatementPaymentSentAgain_WhenItsIdsExist_ThenTheFirstPaymentIsAnswered()
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var closed = await ClosedStatementAsync(client);
        var ids = new Dictionary<string, Guid>
        {
            [SyncRoles.Id] = Guid.NewGuid(),
            [SyncRoles.Outbound] = Guid.NewGuid(),
            [SyncRoles.Inbound] = Guid.NewGuid()
        };
        using var first = await SendAsync(client, HttpMethod.Post, "/api/transfers", Payment(closed, 300m), ids);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var rows = await RowsAsync();

        using var again = await SendAsync(client, HttpMethod.Post, "/api/transfers", Payment(closed, 300m), ids);

        var body = await again.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        AssertSameAnswer(Data(await first.Content.ReadAsStringAsync()), Data(body));
        Assert.Equal(rows, await RowsAsync());
        var versions = Versions(again);
        foreach (var id in ids.Values)
        {
            Assert.Equal(await VersionAsync(id), versions[id]);
        }
    }

    [FunctionalTheory]
    [InlineData("counterparty")]
    [InlineData("transfer")]
    public async Task GivenIdHeldByAnotherRecord_WhenAStatementIsPaidUnderIt_ThenIdTakenAndNothingWritten(string holder)
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var closed = await ClosedStatementAsync(client);
        var held = Guid.NewGuid();
        using (var made = holder == "counterparty"
                   ? await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" },
                       new() { [SyncRoles.Id] = held })
                   : await SendAsync(client, HttpMethod.Post, "/api/transfers",
                       Transfer(closed.Account, await CreatedIdAsync(client, "/api/accounts", NewAccount("Savings"))),
                       new() { [SyncRoles.Id] = held }))
        {
            Assert.True(made.IsSuccessStatusCode, await made.Content.ReadAsStringAsync());
        }

        var rows = await RowsAsync();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/transfers", Payment(closed, 300m),
            new() { [SyncRoles.Id] = held });

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, SyncRefusal.IdTaken);
        Assert.Equal(rows, await RowsAsync());
    }

    [FunctionalTheory]
    [InlineData("renamed")]
    [InlineData("deleted")]
    public async Task GivenNaturalKeyRoleWhoseRecordLostTheKey_WhenCreatedAgain_ThenIdTaken(string change)
    {
        // The account's counterparty holds the id but no longer answers to the name: another device renamed it, or it
        // was deleted. The resolver would create a new one under a held id; the write is refused instead.
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await AccountSetupAsync(client);
        var held = Guid.NewGuid();
        using (var made = await SendAsync(client, HttpMethod.Post, "/api/counterparties", new { Name = "Acme" },
                   new() { [SyncRoles.Id] = held }))
        {
            Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        }

        using (var changed = change == "renamed"
                   ? await client.PutAsJsonAsync($"/api/counterparties/{held}", new { Name = "Bolt" })
                   : await client.DeleteAsync($"/api/counterparties/{held}"))
        {
            Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        }

        var rows = await RowsAsync();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/transactions",
            Expense(setup, counterparty: "Acme"),
            new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.Counterparty("ACME")] = held });

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, SyncRefusal.IdTaken);
        Assert.Equal(rows, await RowsAsync());
    }

    [FunctionalTheory]
    [InlineData("transfer leg")]
    [InlineData("installment charge")]
    [InlineData("recurring occurrence")]
    public async Task GivenIdOfATransactionAnotherRouteMade_WhenRecordedAsATransaction_ThenIdTaken(string made)
    {
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var setup = await AccountSetupAsync(client);
        var held = await ForeignTransactionAsync(client, made, setup);
        var rows = await RowsAsync();

        using var response = await SendAsync(client, HttpMethod.Post, "/api/transactions", Expense(setup),
            new() { [SyncRoles.Id] = held });

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, SyncRefusal.IdTaken);
        Assert.Equal(rows, await RowsAsync());
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenCarryCycleRole_WhenSettleLeavesACarry_ThenTheCarryIsTheDevicesStatementOrSupersedes(
        bool cycleHasAStatement)
    {
        // R28: the device opened its own statement for the next cycle when the last one closed; the carry is that one.
        await using var factory = Start();
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var closed = await ClosedStatementAsync(client);
        Guid? existing = cycleHasAStatement
            ? (await CreatedAsync(client, "/api/transactions", Charge(closed.Card, new DateOnly(2026, 1, 25), 20m)))
            .GetProperty("statementId").GetGuid()
            : null;
        var device = Guid.NewGuid();
        var role = SyncRoles.Statement(closed.Card.Card, Closing.AddMonths(1));

        using var response = await SendAsync(client, HttpMethod.Post, $"/api/statements/{closed.Statement}/settle",
            new { FinancialAccountId = closed.Account, Amount = 100m, PaymentDate = new DateOnly(2026, 1, 25) },
            new() { [role] = device });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        var carry = existing ?? device;
        Assert.Equal(carry, Data(body).GetProperty("carryStatementId").GetGuid());
        Assert.Equal(await VersionAsync(carry), Versions(response)[carry]);
        if (existing is { } server)
        {
            Assert.Equal(new Dictionary<Guid, Guid> { [device] = server }, Superseded(response));
        }
        else
        {
            Assert.False(response.Headers.Contains(SyncHeaders.Superseded));
        }

        await using var context = CreateContext();
        Assert.Equal(2, await context.CreditCardStatements.CountAsync());
    }

    /// <summary>
    ///     The same answer: every property equal, decimals by value ("300" and "300.0000" are one amount) and times to the
    ///     microsecond the database keeps.
    /// </summary>
    private static void AssertSameAnswer(JsonElement expected, JsonElement actual)
    {
        var properties = expected.EnumerateObject().ToArray();
        Assert.Equal(properties.Select(item => item.Name), actual.EnumerateObject().Select(item => item.Name));
        foreach (var property in properties)
        {
            var other = actual.GetProperty(property.Name);
            if (property.Value.ValueKind == JsonValueKind.String &&
                decimal.TryParse(property.Value.GetString(), CultureInfo.InvariantCulture, out var amount) &&
                other.ValueKind == JsonValueKind.String &&
                decimal.TryParse(other.GetString(), CultureInfo.InvariantCulture, out var otherAmount))
            {
                Assert.Equal(amount, otherAmount);
            }
            else if (property.Value.ValueKind == JsonValueKind.String &&
                     property.Value.GetString()!.Contains('T') &&
                     DateTimeOffset.TryParse(property.Value.GetString(), CultureInfo.InvariantCulture, out var time) &&
                     other.TryGetDateTimeOffset(out var otherTime))
            {
                // PostgreSQL keeps microseconds: the first answer's time, read back, lost its last tick digit.
                Assert.Equal(time.Ticks / 10, otherTime.Ticks / 10);
            }
            else
            {
                Assert.Equal(property.Value.ToString(), other.ToString());
            }
        }
    }

    private sealed record ClosedStatement(CardSetup Card, Guid Statement, Guid Account);

    /// <summary>A card whose first cycle (closing 2026-01-20) holds a 300 charge and is closed, and an account.</summary>
    private static async Task<ClosedStatement> ClosedStatementAsync(HttpClient client)
    {
        var card = await CardSetupAsync(client);
        var statement = (await CreatedAsync(client, "/api/transactions", Charge(card, 300m)))
            .GetProperty("statementId").GetGuid();
        using (var closed = await client.PostAsync($"/api/statements/{statement}/close", null))
        {
            Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync());
        }

        return new ClosedStatement(card, statement, await CreatedIdAsync(client, "/api/accounts", NewAccount("Checking")));
    }

    private static object Payment(ClosedStatement closed, decimal amount) => new
    {
        OriginFinancialAccountId = closed.Account,
        DestinationStatementId = closed.Statement,
        Amount = amount,
        OccurredOn = new DateOnly(2026, 1, 25)
    };

    /// <summary>The id of a transaction <paramref name="made" /> by a route other than <c>POST /api/transactions</c>.</summary>
    private async Task<Guid> ForeignTransactionAsync(HttpClient client, string made, AccountSetup setup)
    {
        switch (made)
        {
            case "transfer leg":
                {
                    var savings = await CreatedIdAsync(client, "/api/accounts", NewAccount("Savings"));

                    return (await CreatedAsync(client, "/api/transfers", Transfer(setup.Account, savings)))
                        .GetProperty("outboundTransactionId").GetGuid();
                }
            case "installment charge":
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
                    var plan = await CreatedIdAsync(client, "/api/installment-plans", new
                    {
                        CreditCardId = card,
                        CategoryId = setup.Category,
                        TotalAmount = 300m,
                        InstallmentCount = 2,
                        PurchasedOn = OnTheTenth
                    });
                    await using var context = CreateContext();

                    return await context.FinancialTransactions
                        .Where(item => item.InstallmentPlan != null && item.InstallmentPlan.PublicId == plan)
                        .Select(item => item.PublicId).FirstAsync();
                }
            case "recurring occurrence":
                {
                    var rule = await CreatedIdAsync(client, "/api/recurring-transactions", Rule(setup, null));
                    (await client.PostAsJsonAsync("/api/recurring-transactions/materialize", new { }))
                        .EnsureSuccessStatusCode();

                    return (await OccurrencesAsync(rule)).Values.First();
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(made), made, null);
        }
    }

    /// <summary>A write whose derived role names a record that exists under the server's id, for each natural key.</summary>
    private async Task<HttpResponseMessage> SupersedingAsync(HttpClient client, string naturalKey, Guid? replayId)
    {
        switch (naturalKey)
        {
            case "counterparty":
                {
                    var setup = await AccountSetupAsync(client);
                    await CreatedIdAsync(client, "/api/counterparties", new { Name = "Acme" });

                    return await SendAsync(client, HttpMethod.Post, "/api/transactions", Expense(setup, counterparty: "Acme"),
                        new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.Counterparty("ACME")] = Guid.NewGuid() },
                        replayId);
                }
            case "tag":
                {
                    var setup = await AccountSetupAsync(client);
                    await CreatedIdAsync(client, "/api/tags", new { Name = "Food" });

                    return await SendAsync(client, HttpMethod.Post, "/api/transactions", Expense(setup, tags: ["Food"]),
                        new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.Tag("FOOD")] = Guid.NewGuid() }, replayId);
                }
            case "statement":
                {
                    var setup = await CardSetupAsync(client);
                    await CreatedAsync(client, "/api/transactions", Charge(setup, 100m));

                    return await SendAsync(client, HttpMethod.Post, "/api/transactions", Charge(setup, 50m),
                        new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.Statement(setup.Card, Closing)] = Guid.NewGuid() },
                        replayId);
                }
            case "transfers category":
                {
                    var (origin, destination) = await TwoAccountsAsync(client);
                    (await client.PostAsJsonAsync("/api/transfers", Transfer(origin, destination))).EnsureSuccessStatusCode();

                    return await SendAsync(client, HttpMethod.Post, "/api/transfers", Transfer(origin, destination),
                        new() { [SyncRoles.Id] = Guid.NewGuid(), [SyncRoles.TransfersCategory] = Guid.NewGuid() }, replayId);
                }
            case "occurrence":
                {
                    var rule = await RuleAsync(client);
                    (await client.PostAsJsonAsync("/api/recurring-transactions/materialize", new { }))
                        .EnsureSuccessStatusCode();

                    return await SendAsync(client, HttpMethod.Post, "/api/recurring-transactions/materialize", new { },
                        new() { [SyncRoles.Occurrence(rule, new DateOnly(2026, 1, 5))] = Guid.NewGuid() }, replayId);
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(naturalKey), naturalKey, null);
        }
    }

    /// <summary>A create of <paramref name="route" />, with what it needs made first, and the roles it makes.</summary>
    private static async Task<(string Path, object Body, string[] Roles)> CreateAsync(HttpClient client, string route)
    {
        switch (route)
        {
            case "transaction":
                {
                    var setup = await CardSetupAsync(client);

                    return ("/api/transactions", Charge(setup, 40m, "Corner Shop"),
                        [SyncRoles.Id, SyncRoles.Counterparty("CORNER SHOP"), SyncRoles.Statement(setup.Card, Closing)]);
                }
            case "transfer":
                {
                    var (origin, destination) = await TwoAccountsAsync(client);

                    return ("/api/transfers", Transfer(origin, destination),
                        [SyncRoles.Id, SyncRoles.Outbound, SyncRoles.Inbound, SyncRoles.TransfersCategory]);
                }
            case "installment plan":
                {
                    var setup = await CardSetupAsync(client);

                    return ("/api/installment-plans", new
                    {
                        CreditCardId = setup.Card,
                        CategoryId = setup.Category,
                        TotalAmount = 300m,
                        InstallmentCount = 2,
                        PurchasedOn = OnTheTenth
                    },
                        [SyncRoles.Id, SyncRoles.Charge(1), SyncRoles.Charge(2), SyncRoles.Statement(setup.Card, Closing),
                            SyncRoles.Statement(setup.Card, Closing.AddMonths(1))]);
                }
            case "recurring transaction":
                {
                    var setup = await AccountSetupAsync(client);

                    return ("/api/recurring-transactions", Rule(setup, "Gym Co"),
                        [SyncRoles.Id, SyncRoles.Counterparty("GYM CO")]);
                }
            case "investment movement":
                {
                    var investment = await CreatedIdAsync(client, "/api/investments",
                        new { Instrument = "Treasury", InvestmentType = 1, CurrencyCode = "BRL" });
                    var account = await CreatedIdAsync(client, "/api/accounts", NewAccount("Checking"));

                    return ($"/api/investments/{investment}/movements",
                        new { MovementType = 1, Amount = 200m, OccurredOn = OnTheTenth, FinancialAccountId = account },
                        [SyncRoles.Id, SyncRoles.Outbound, SyncRoles.Transfer, SyncRoles.TransfersCategory]);
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(route), route, null);
        }
    }

    private WebApplicationFactory<Program> Start() => SyncTestHost.Start(database);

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
        object body,
        Dictionary<string, Guid> assigned,
        Guid? replayId = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation(SyncHeaders.AssignedIds,
            JsonSerializer.Serialize(assigned.ToDictionary(item => item.Key, item => item.Value.ToString("D"))));
        if (replayId is { } replay)
        {
            request.Headers.TryAddWithoutValidation(SyncHeaders.ReplayId, replay.ToString("D"));
            request.Headers.TryAddWithoutValidation(SyncHeaders.CopyCursor, await SyncTestHost.CopyCursorAsync(client));
        }

        return await client.SendAsync(request);
    }

    private sealed record AccountSetup(Guid Account, Guid Category);

    private sealed record CardSetup(Guid Card, Guid Category);

    private static async Task<AccountSetup> AccountSetupAsync(HttpClient client) => new(
        await CreatedIdAsync(client, "/api/accounts", NewAccount("Checking")),
        await CreatedIdAsync(client, "/api/categories", new { Name = "Groceries" }));

    private static async Task<CardSetup> CardSetupAsync(HttpClient client) => new(
        await CreatedIdAsync(client, "/api/credit-cards", new
        {
            Name = "Card",
            Issuer = "Example Bank",
            CurrencyCode = "BRL",
            CreditLimit = 5000m,
            ClosingDay = 20,
            DueDay = 5,
            LastFourDigits = "1234"
        }),
        await CreatedIdAsync(client, "/api/categories", new { Name = "Groceries" }));

    private static async Task<(Guid Origin, Guid Destination)> TwoAccountsAsync(HttpClient client) => (
        await CreatedIdAsync(client, "/api/accounts", NewAccount("Checking")),
        await CreatedIdAsync(client, "/api/accounts", NewAccount("Savings")));

    private static async Task<Guid> RuleAsync(HttpClient client)
    {
        var setup = await AccountSetupAsync(client);

        return await CreatedIdAsync(client, "/api/recurring-transactions", Rule(setup, null));
    }

    private static object NewAccount(string name) => new
    {
        Name = name,
        AccountType = FinancialAccountType.Checking,
        CurrencyCode = "BRL",
        OpeningBalance = 1000m
    };

    private static object Expense(AccountSetup setup, string? counterparty = null, string[]? tags = null) => new
    {
        OccurredOn = OnTheTenth,
        Amount = 50m,
        Direction = TransactionDirection.Expense,
        FinancialAccountId = setup.Account,
        CategoryId = setup.Category,
        Description = "Groceries",
        Counterparty = counterparty,
        Tags = tags ?? []
    };

    private static object Charge(CardSetup setup, decimal amount, string? counterparty = null) =>
        Charge(setup, OnTheTenth, amount, counterparty);

    private static object Charge(CardSetup setup, DateOnly occurredOn, decimal amount, string? counterparty = null) => new
    {
        OccurredOn = occurredOn,
        Amount = amount,
        Direction = TransactionDirection.Expense,
        CreditCardId = setup.Card,
        CategoryId = setup.Category,
        Description = "Store",
        Counterparty = counterparty
    };

    private static object Transfer(Guid origin, Guid destination) => new
    {
        OriginFinancialAccountId = origin,
        DestinationFinancialAccountId = destination,
        Amount = 100m,
        OccurredOn = OnTheTenth
    };

    private static object Rule(AccountSetup setup, string? counterparty) => new
    {
        FinancialAccountId = setup.Account,
        CategoryId = setup.Category,
        Direction = TransactionDirection.Expense,
        Amount = 100m,
        Frequency = 1,
        StartsOn = new DateOnly(2026, 1, 5),
        EndsOn = new DateOnly(2026, 1, 12),
        Description = "Gym",
        Counterparty = counterparty
    };

    private static JsonElement Data(string body) => JsonDocument.Parse(body).RootElement.GetProperty("data");

    private static async Task<JsonElement> CreatedAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, content);

        return Data(content).Clone();
    }

    private static async Task<Guid> CreatedIdAsync(HttpClient client, string path, object body) =>
        (await CreatedAsync(client, path, body)).GetProperty("id").GetGuid();

    private static Task<Guid> StatementOfAsync(JsonElement transaction) =>
        Task.FromResult(transaction.GetProperty("statementId").GetGuid());

    private static Dictionary<Guid, long> Versions(HttpResponseMessage response) =>
        SyncHeadersTests.Versions(response).Versions;

    private static Dictionary<Guid, Guid> Superseded(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues(SyncHeaders.Superseded, out var values), "No Fortuna-Superseded.");

        return JsonDocument.Parse(values.Single()).RootElement.EnumerateObject()
            .ToDictionary(item => Guid.Parse(item.Name), item => item.Value.GetGuid());
    }

    /// <summary>The record's journal sequence, 0 without a row (read here, not through the server's reader).</summary>
    private async Task<long> VersionAsync(Guid id)
    {
        await using var context = CreateContext();

        return await context.SyncChanges.Where(item => item.PublicId == id)
            .Select(item => (long?)item.Sequence).SingleOrDefaultAsync() ?? 0;
    }

    private async Task<Guid> TransfersCategoryAsync()
    {
        await using var context = CreateContext();

        return await context.Categories.Where(item => item.NormalizedName == "TRANSFERS" && item.ParentId == null)
            .Select(item => item.PublicId).SingleAsync();
    }

    /// <summary>The rule's materialized occurrences by date.</summary>
    private async Task<Dictionary<DateOnly, Guid>> OccurrencesAsync(Guid rule)
    {
        await using var context = CreateContext();

        return await context.FinancialTransactions
            .Where(item => item.RecurringTransaction != null && item.RecurringTransaction.PublicId == rule)
            .ToDictionaryAsync(item => item.OccurredOn, item => item.PublicId);
    }

    /// <summary>A counterparty written straight to the database, as one made before the journal was: no journal row.</summary>
    private async Task<Guid> UnjournaledCounterpartyAsync(Guid subject, string name)
    {
        await using var context = CreateContext();
        var user = await context.UserProfiles.Include(item => item.DisplayCurrency)
            .SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        var counterparty = new Counterparty(user, name, DateTimeOffset.UtcNow.AddDays(-1));
        context.Counterparties.Add(counterparty);
        await context.SaveChangesAsync();

        return counterparty.PublicId;
    }

    /// <summary>Every synced record the database holds, by table, to see that a repeat added none.</summary>
    private async Task<(int, int, int, int, int, int, int, int)> RowsAsync()
    {
        await using var context = CreateContext();

        return (await context.FinancialTransactions.CountAsync(), await context.Transfers.CountAsync(),
            await context.InstallmentPlans.CountAsync(), await context.RecurringTransactions.CountAsync(),
            await context.InvestmentMovements.CountAsync(), await context.Counterparties.CountAsync(),
            await context.CreditCardStatements.CountAsync(), await context.Categories.CountAsync());
    }

    private AppDbContext CreateContext() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.GetConnectionString()).Options,
        NullLoggerFactory.Instance,
        DatabaseDiagnosticsOptions.Disabled);
}
