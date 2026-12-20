using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Planning;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Attachments;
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
///     A create carrying <c>Fortuna-Assigned-Ids</c> makes its record under the device's id (contract §2, FR-SY-10),
///     whatever the sync setting; a repeat of it answers the record as it is (FR-SY-12); an id another record holds is
///     refused with 409 <c>id-taken</c>, naming nothing.
/// </summary>
[Collection("Billing")]
public sealed partial class AssignedIdTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public static TheoryData<string> Routes =>
    [
        "/api/accounts", "/api/credit-cards", "/api/investments", "/api/categories", "/api/tags",
        "/api/counterparties", "/api/budgets", "/api/goals"
    ];

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalTheory]
    [MemberData(nameof(Routes))]
    public async Task GivenAssignedId_WhenCreated_ThenTheRecordHasIt(string route)
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var body = await BodyAsync(client, route);
        var assigned = Guid.NewGuid();

        using var response = await PostAsync(client, route, body(1), Header(SyncRoles.Id, assigned));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(assigned, Data(await response.Content.ReadAsStringAsync()).GetProperty("id").GetGuid());
        Assert.NotNull(await ReadAsync(client, route, assigned));
    }

    [FunctionalTheory]
    [MemberData(nameof(Routes))]
    public async Task GivenSameIdAgain_WhenCreatedWithAnotherName_ThenTheFirstIsAnsweredUnchanged(string route)
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var body = await BodyAsync(client, route);
        var assigned = Guid.NewGuid();
        using var first = await PostAsync(client, route, body(1), Header(SyncRoles.Id, assigned));
        var created = Data(await first.Content.ReadAsStringAsync());
        var rows = await CountAsync(route);

        using var repeat = await PostAsync(client, route, body(2), Header(SyncRoles.Id, assigned));

        Assert.Equal(first.StatusCode, repeat.StatusCode);
        var answered = Data(await repeat.Content.ReadAsStringAsync());
        Assert.Equal(assigned, answered.GetProperty("id").GetGuid());
        AssertSameValue(created.GetProperty(Field(route)), answered.GetProperty(Field(route)));
        // The repeat is read back from the database, which keeps microseconds.
        Assert.Equal(
            created.GetProperty("createdAt").GetDateTimeOffset().UtcTicks / 10,
            answered.GetProperty("createdAt").GetDateTimeOffset().UtcTicks / 10);
        Assert.Equal(rows, await CountAsync(route));
        var stored = await ReadAsync(client, route, assigned);
        AssertSameValue(created.GetProperty(Field(route)), stored!.Value.GetProperty(Field(route)));
    }

    /// <summary>A name, or an amount compared as a number (the database answers it at its own scale).</summary>
    private static void AssertSameValue(JsonElement expected, JsonElement actual)
    {
        if (decimal.TryParse(expected.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
        {
            Assert.Equal(amount, decimal.Parse(actual.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture));

            return;
        }

        Assert.Equal(expected.GetString(), actual.GetString());
    }

    [FunctionalTheory]
    [MemberData(nameof(Routes))]
    public async Task GivenIdOfAnotherAccount_WhenCreated_Then409IdTakenNamingNothing(string route)
    {
        await using var factory = Start(syncOn: true);
        using var owner = await SignedAsync(factory, Guid.NewGuid());
        var ownerBody = await BodyAsync(owner, route);
        using var owned = await PostAsync(owner, route, ownerBody(1), null);
        var held = Data(await owned.Content.ReadAsStringAsync()).GetProperty("id").GetGuid();
        using var stranger = await SignedAsync(factory, Guid.NewGuid());
        var body = await BodyAsync(stranger, route);
        var rows = await CountAsync(route);

        using var response = await PostAsync(stranger, route, body(2), Header(SyncRoles.Id, held));

        await AssertIdTakenAsync(response, held);
        Assert.Equal(rows, await CountAsync(route));
        Assert.Null(await ReadAsync(stranger, route, held));
        Assert.NotNull(await ReadAsync(owner, route, held));
    }

    [FunctionalTheory]
    [MemberData(nameof(Routes))]
    public async Task GivenIdOfAnotherResourceOfTheAccount_WhenCreated_Then409(string route)
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var body = await BodyAsync(client, route);
        var other = route == "/api/tags" ? "/api/counterparties" : "/api/tags";
        var held = await CreatedIdAsync(client, other, new { Name = "Held" });
        var rows = await CountAsync(route);

        using var response = await PostAsync(client, route, body(1), Header(SyncRoles.Id, held));

        await AssertIdTakenAsync(response, held);
        Assert.Equal(rows, await CountAsync(route));
    }

    [FunctionalTheory]
    [MemberData(nameof(Routes))]
    public async Task GivenNoHeader_WhenCreated_ThenARandomId(string route)
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var body = await BodyAsync(client, route);

        using var first = await PostAsync(client, route, body(1), null);
        using var second = await PostAsync(client, route, body(2), null);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var firstId = Data(await first.Content.ReadAsStringAsync()).GetProperty("id").GetGuid();
        var secondId = Data(await second.Content.ReadAsStringAsync()).GetProperty("id").GetGuid();
        Assert.NotEqual(Guid.Empty, firstId);
        Assert.NotEqual(firstId, secondId);
        Assert.NotNull(await ReadAsync(client, route, firstId));
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenAssignedId_ThenStillHonoured()
    {
        await using var factory = Start(syncOn: false);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var assigned = Guid.NewGuid();
        var body = await BodyAsync(client, "/api/accounts");

        using var response = await PostAsync(client, "/api/accounts", body(1), Header(SyncRoles.Id, assigned));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(assigned, Data(await response.Content.ReadAsStringAsync()).GetProperty("id").GetGuid());
        Assert.NotNull(await ReadAsync(client, "/api/accounts", assigned));
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenIdOfAnotherAccount_Then409IdTaken()
    {
        await using var factory = Start(syncOn: false);
        using var owner = await SignedAsync(factory, Guid.NewGuid());
        var held = await CreatedIdAsync(owner, "/api/categories", new { Name = "Theirs" });
        using var stranger = await SignedAsync(factory, Guid.NewGuid());
        var rows = await CountAsync("/api/categories");

        using var response = await PostAsync(
            stranger, "/api/categories", new { Name = "Mine" }, Header(SyncRoles.Id, held));

        await AssertIdTakenAsync(response, held);
        Assert.Equal(rows, await CountAsync("/api/categories"));
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenSameIdAgain_ThenTheFirstIsAnswered()
    {
        await using var factory = Start(syncOn: false);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var assigned = Guid.NewGuid();
        var body = await BodyAsync(client, "/api/accounts");
        using var first = await PostAsync(client, "/api/accounts", body(1), Header(SyncRoles.Id, assigned));
        var rows = await CountAsync("/api/accounts");

        using var repeat = await PostAsync(client, "/api/accounts", body(2), Header(SyncRoles.Id, assigned));

        Assert.Equal(HttpStatusCode.Created, repeat.StatusCode);
        var answered = Data(await repeat.Content.ReadAsStringAsync());
        Assert.Equal(assigned, answered.GetProperty("id").GetGuid());
        Assert.Equal("Account 1", answered.GetProperty("name").GetString());
        Assert.Equal(rows, await CountAsync("/api/accounts"));
        Assert.False(repeat.Headers.Contains(SyncHeaders.Versions));
    }

    [FunctionalFact]
    public async Task GivenSyncOff_WhenDerivedRoleOfAnotherAccount_Then409IdTaken()
    {
        // Only the filter reads a role the route does not use: it finds the actor's account with sync off too.
        await using var factory = Start(syncOn: false);
        using var owner = await SignedAsync(factory, Guid.NewGuid());
        var held = await CreatedIdAsync(owner, "/api/categories", new { Name = "Theirs" });
        using var stranger = await SignedAsync(factory, Guid.NewGuid());
        var body = await BodyAsync(stranger, "/api/accounts");
        var rows = await CountAsync("/api/accounts");

        using var response = await PostAsync(stranger, "/api/accounts", body(1), Header(SyncRoles.Outbound, held));

        await AssertIdTakenAsync(response, held);
        Assert.Equal(rows, await CountAsync("/api/accounts"));
    }

    [FunctionalFact]
    public async Task GivenRepeatReachingTheStore_WhenAnswered_ThenVersionsNamesTheRecord()
    {
        // No replay id, so no receipt answers the repeat: the store does, and the answer names the record's version
        // so the device settles its create instead of dropping it (FR-SY-14).
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var assigned = Guid.NewGuid();
        var body = await BodyAsync(client, "/api/accounts");
        using var first = await PostAsync(client, "/api/accounts", body(1), Header(SyncRoles.Id, assigned));
        var version = await VersionAsync(assigned);
        Assert.True(version > 0);

        using var repeat = await PostAsync(client, "/api/accounts", body(2), Header(SyncRoles.Id, assigned));

        Assert.Equal(HttpStatusCode.Created, repeat.StatusCode);
        Assert.Equal(version, Versions(repeat)[assigned]);
        Assert.Equal([assigned], SyncHeadersTests.Observed(repeat));
        Assert.Empty(SyncHeadersTests.Observed(first));
        Assert.False(repeat.Headers.Contains(SyncHeaders.Superseded));
        Assert.Equal(version, await VersionAsync(assigned));
    }

    [FunctionalFact]
    public async Task GivenCounterpartyNameExists_WhenCreatedWithAssignedId_ThenSupersededToIt()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var existing = await CreatedIdAsync(client, "/api/counterparties", new { Name = "Acme" });
        var version = await VersionAsync(existing);
        var assigned = Guid.NewGuid();

        using var response = await PostAsync(
            client, "/api/counterparties", new { Name = " acme " }, Header(SyncRoles.Id, assigned));

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(existing, Data(await response.Content.ReadAsStringAsync()).GetProperty("id").GetGuid());
        Assert.True(response.Headers.TryGetValues(SyncHeaders.Superseded, out var superseded));
        var mapping = JsonDocument.Parse(superseded.Single()).RootElement;
        Assert.Equal(existing, mapping.GetProperty(assigned.ToString("D")).GetGuid());
        Assert.Single(mapping.EnumerateObject());
        Assert.Equal(version, Versions(response)[existing]);
        Assert.Equal(1, await CountAsync("/api/counterparties"));
    }

    [FunctionalFact]
    public async Task GivenIdOfAValuationOfAnotherInvestment_WhenRecorded_Then409()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var first = await CreateInvestmentAsync(client);
        var second = await CreatedIdAsync(client, "/api/investments", new
        {
            Instrument = "Bonds",
            InvestmentType = InvestmentType.FixedIncome,
            CurrencyCode = "BRL"
        });
        var assigned = Guid.NewGuid();
        using var held = await PostAsync(client, $"/api/investments/{first}/valuations",
            new { Value = 100m, ValuedOn = new DateOnly(2026, 9, 4) }, Header(SyncRoles.Id, assigned));
        Assert.True(held.IsSuccessStatusCode, await held.Content.ReadAsStringAsync());

        using var response = await PostAsync(client, $"/api/investments/{second}/valuations",
            new { Value = 200m, ValuedOn = new DateOnly(2026, 9, 5) }, Header(SyncRoles.Id, assigned));

        await AssertIdTakenAsync(response, assigned);
        await using var context = CreateContext();
        var valuation = await context.InvestmentValuations.SingleAsync();
        Assert.Equal(assigned, valuation.PublicId);
        Assert.Equal(100m, valuation.Value);
    }

    [FunctionalFact]
    public async Task GivenIdOfAnAttachmentOfAnotherTransaction_WhenUploaded_Then409AndObjectDeleted()
    {
        var storage = new MemoryStorage();
        await using var factory = Start(syncOn: true, services =>
        {
            services.RemoveAll<IAttachmentStore>();
            services.AddSingleton<IAttachmentStore>(storage);
        });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var firstTransaction = await CreateExpenseAsync(client);
        using var read = await client.GetAsync($"/api/transactions/{firstTransaction}");
        var first = Data(await read.Content.ReadAsStringAsync());
        var secondTransaction = await CreatedIdAsync(client, "/api/transactions", new
        {
            OccurredOn = new DateOnly(2026, 9, 5),
            Amount = 20m,
            Direction = TransactionDirection.Expense,
            FinancialAccountId = first.GetProperty("financialAccountId").GetGuid(),
            CategoryId = first.GetProperty("categoryId").GetGuid(),
            Description = "Fuel"
        });
        var assigned = Guid.NewGuid();
        using var held = await UploadAsync(client, firstTransaction, "first.pdf", Header(SyncRoles.Id, assigned));
        Assert.Equal(HttpStatusCode.Created, held.StatusCode);
        var kept = storage.Keys.Single();

        using var response = await UploadAsync(client, secondTransaction, "second.pdf", Header(SyncRoles.Id, assigned));

        await AssertIdTakenAsync(response, assigned);
        await using var context = CreateContext();
        Assert.Equal(assigned, (await context.Attachments.SingleAsync()).PublicId);
        Assert.Equal([kept], storage.Keys);
    }

    [FunctionalFact]
    public async Task GivenAssignedId_WhenValuationRecorded_ThenTheValuationHasIt()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var investmentId = await CreateInvestmentAsync(client);
        var assigned = Guid.NewGuid();

        using var response = await PostAsync(client, $"/api/investments/{investmentId}/valuations",
            new { Value = 100m, ValuedOn = new DateOnly(2026, 9, 4) }, Header(SyncRoles.Id, assigned));

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(assigned, Data(await response.Content.ReadAsStringAsync()).GetProperty("id").GetGuid());
        await using var context = CreateContext();
        Assert.True(await context.InvestmentValuations.AnyAsync(item => item.PublicId == assigned));
    }

    [FunctionalFact]
    public async Task GivenValuationDateAlreadyValued_WhenRecordedWithAssignedId_ThenExistingUpdatedAndIdDropped()
    {
        await using var factory = Start(syncOn: true);
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var investmentId = await CreateInvestmentAsync(client);
        var valuedOn = new DateOnly(2026, 9, 4);
        var existing = await CreatedIdAsync(client, $"/api/investments/{investmentId}/valuations",
            new { Value = 100m, ValuedOn = valuedOn });
        var assigned = Guid.NewGuid();

        using var response = await PostAsync(client, $"/api/investments/{investmentId}/valuations",
            new { Value = 250m, ValuedOn = valuedOn }, Header(SyncRoles.Id, assigned));

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var answered = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal(existing, answered.GetProperty("id").GetGuid());
        Assert.True(answered.GetProperty("replacedExisting").GetBoolean());
        await using var context = CreateContext();
        var valuation = await context.InvestmentValuations.SingleAsync();
        Assert.Equal(existing, valuation.PublicId);
        Assert.Equal(250m, valuation.Value);
        Assert.False(await context.InvestmentValuations.AnyAsync(item => item.PublicId == assigned));
    }

    [FunctionalFact]
    public async Task GivenAttachmentRepeated_WhenUploaded_ThenOneAttachmentAndOneStoredObject()
    {
        var storage = new MemoryStorage();
        await using var factory = Start(syncOn: true, services =>
        {
            services.RemoveAll<IAttachmentStore>();
            services.AddSingleton<IAttachmentStore>(storage);
        });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var transactionId = await CreateExpenseAsync(client);
        var assigned = Guid.NewGuid();

        using var first = await UploadAsync(client, transactionId, "first.pdf", Header(SyncRoles.Id, assigned));
        using var repeat = await UploadAsync(client, transactionId, "second.pdf", Header(SyncRoles.Id, assigned));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(first.StatusCode, repeat.StatusCode);
        var answered = Data(await repeat.Content.ReadAsStringAsync());
        Assert.Equal(assigned, answered.GetProperty("id").GetGuid());
        Assert.Equal("first.pdf", answered.GetProperty("fileName").GetString());
        await using var context = CreateContext();
        var attachment = await context.Attachments.SingleAsync();
        Assert.Equal(assigned, attachment.PublicId);
        Assert.Equal([attachment.StorageKey], storage.Keys);
    }

    [FunctionalFact]
    public async Task GivenIdOfAnotherAccount_WhenAttachmentUploaded_Then409AndNothingStored()
    {
        var storage = new MemoryStorage();
        await using var factory = Start(syncOn: true, services =>
        {
            services.RemoveAll<IAttachmentStore>();
            services.AddSingleton<IAttachmentStore>(storage);
        });
        using var owner = await SignedAsync(factory, Guid.NewGuid());
        var held = await CreatedIdAsync(owner, "/api/tags", new { Name = "Theirs" });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var transactionId = await CreateExpenseAsync(client);

        using var response = await UploadAsync(client, transactionId, "receipt.pdf", Header(SyncRoles.Id, held));

        await AssertIdTakenAsync(response, held);
        await using var context = CreateContext();
        Assert.False(await context.Attachments.AnyAsync());
        Assert.Empty(storage.Keys);
    }

    [FunctionalFact]
    public async Task GivenStaleIfMatchAndTakenId_WhenValuationRecorded_Then409BeforeThe412()
    {
        // The taken id refuses the write whatever its target's version: it answers before the precondition.
        await using var factory = Start(syncOn: true);
        using var owner = await SignedAsync(factory, Guid.NewGuid());
        var held = await CreatedIdAsync(owner, "/api/tags", new { Name = "Theirs" });
        using var client = await SignedAsync(factory, Guid.NewGuid());
        var investmentId = await CreateInvestmentAsync(client);
        (await client.PutAsJsonAsync($"/api/investments/{investmentId}",
            new { Instrument = "Renamed", InvestmentType = InvestmentType.FixedIncome })).EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/investments/{investmentId}/valuations")
        {
            Content = JsonContent.Create(new { Value = 100m, ValuedOn = new DateOnly(2026, 9, 4) })
        };
        request.Headers.TryAddWithoutValidation(SyncHeaders.AssignedIds, Header(SyncRoles.Id, held));
        request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");

        using var response = await client.SendAsync(request);

        await AssertIdTakenAsync(response, held);
    }

    [FunctionalFact]
    public async Task GivenSuspendedSubscriptionAndTakenId_WhenSynchronized_Then402BeforeThe409()
    {
        // The billing gate on the route answers before the assigned ids are checked.
        var subject = Guid.NewGuid();
        await using var factory = GateSupport.Start(
            database, settings: new Dictionary<string, string?> { ["FORTUNA_SYNC_ENABLED"] = "true" });
        var ownerSubject = Guid.NewGuid();
        using var owner = GateSupport.Signed(factory, ownerSubject);
        await GateSupport.SeedAsync(factory, owner, ownerSubject, SubscriptionState.Active, Plan.SyncOpenFinance);
        var held = await CreatedIdAsync(owner, "/api/tags", new { Name = "Theirs" });
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Suspended, Plan.SyncOpenFinance);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/connections/{Guid.NewGuid()}/sync")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.TryAddWithoutValidation(SyncHeaders.AssignedIds, Header(SyncRoles.Id, held));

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

    private static string Header(string role, Guid id) => $$"""{"{{role}}":"{{id:D}}"}""";

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body, string? header)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (header is not null)
        {
            request.Headers.TryAddWithoutValidation(SyncHeaders.AssignedIds, header);
        }

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> UploadAsync(
        HttpClient client, Guid transactionId, string fileName, string header)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent([.. "%PDF-"u8, 1, 2, 3]);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/transactions/{transactionId}/attachments")
        {
            Content = form
        };
        request.Headers.TryAddWithoutValidation(SyncHeaders.AssignedIds, header);

        return await client.SendAsync(request);
    }

    /// <summary>
    ///     The route's create body, its <c>n</c>th variant differing in <see cref="Field" />; what it needs (a category,
    ///     an account) is created first, without assigned ids.
    /// </summary>
    private static async Task<Func<int, object>> BodyAsync(HttpClient client, string route)
    {
        switch (route)
        {
            case "/api/accounts":
                return n => new
                {
                    Name = $"Account {n}",
                    AccountType = FinancialAccountType.Checking,
                    CurrencyCode = "BRL",
                    OpeningBalance = 0m
                };
            case "/api/credit-cards":
                return n => new
                {
                    Name = $"Card {n}",
                    Issuer = "Example Bank",
                    CurrencyCode = "BRL",
                    CreditLimit = 1000m,
                    ClosingDay = 20,
                    DueDay = 5,
                    LastFourDigits = "1234"
                };
            case "/api/investments":
                return n => new
                {
                    Instrument = $"Treasury {n}",
                    InvestmentType = InvestmentType.FixedIncome,
                    CurrencyCode = "BRL"
                };
            case "/api/categories":
            case "/api/tags":
            case "/api/counterparties":
                return n => new { Name = $"Name {n}" };
            case "/api/budgets":
                {
                    var categoryId = await CreatedIdAsync(client, "/api/categories", new { Name = $"Budgeted {Guid.NewGuid():N}" });

                    return n => new
                    {
                        Amount = 100m * n,
                        CurrencyCode = "BRL",
                        PeriodType = BudgetPeriodType.Monthly,
                        PeriodStart = new DateOnly(2026, 9, 1),
                        CategoryIds = new[] { categoryId },
                        IncludeDescendants = false
                    };
                }
            case "/api/goals":
                {
                    var accountId = await CreatedIdAsync(client, "/api/accounts", new
                    {
                        Name = $"Saving {Guid.NewGuid():N}",
                        AccountType = FinancialAccountType.Checking,
                        CurrencyCode = "BRL",
                        OpeningBalance = 0m
                    });

                    return n => new
                    {
                        Name = $"Goal {n}",
                        TargetAmount = 1000m * n,
                        CurrencyCode = "BRL",
                        TargetDate = new DateOnly(2030, 1, 1),
                        AccountIds = new[] { accountId },
                        InvestmentIds = Array.Empty<Guid>()
                    };
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(route), route, null);
        }
    }

    /// <summary>The answer's field a body's variants differ in.</summary>
    private static string Field(string route) => route switch
    {
        "/api/investments" => "instrument",
        "/api/budgets" => "amount",
        _ => "name"
    };

    /// <summary>The record as the account reads it, null when it cannot (absent, or another account's).</summary>
    private static async Task<JsonElement?> ReadAsync(HttpClient client, string route, Guid id)
    {
        if (route is "/api/tags" or "/api/counterparties")
        {
            using var list = await client.GetAsync($"{route}?pageSize=100");
            list.EnsureSuccessStatusCode();
            var items = Data(await list.Content.ReadAsStringAsync()).GetProperty(route["/api/".Length..]);

            return items.EnumerateArray().Where(item => item.GetProperty("id").GetGuid() == id)
                .Select(item => (JsonElement?)item).SingleOrDefault();
        }

        using var response = await client.GetAsync($"{route}/{id}");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var record = Data(await response.Content.ReadAsStringAsync());
        Assert.Equal(id, record.GetProperty("id").GetGuid());

        return record;
    }

    /// <summary>The answer's <c>Fortuna-Versions</c> list: id → version.</summary>
    private static Dictionary<Guid, long> Versions(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues(SyncHeaders.Versions, out var values));

        return JsonDocument.Parse(values.Single()).RootElement.GetProperty("versions").EnumerateObject()
            .ToDictionary(item => Guid.Parse(item.Name), item => item.Value.GetInt64());
    }

    /// <summary>The record's journal sequence, 0 without a row (read here, not through the server's reader).</summary>
    private async Task<long> VersionAsync(Guid id)
    {
        await using var context = CreateContext();

        return await context.SyncChanges.Where(item => item.PublicId == id)
            .Select(item => (long?)item.Sequence).SingleOrDefaultAsync() ?? 0;
    }

    /// <summary>The route's records in the database, every account's.</summary>
    private async Task<int> CountAsync(string route)
    {
        await using var context = CreateContext();

        return route switch
        {
            "/api/accounts" => await context.FinancialAccounts.CountAsync(),
            "/api/credit-cards" => await context.CreditCards.CountAsync(),
            "/api/investments" => await context.Investments.CountAsync(),
            "/api/categories" => await context.Categories.CountAsync(),
            "/api/tags" => await context.Tags.CountAsync(),
            "/api/counterparties" => await context.Counterparties.CountAsync(),
            "/api/budgets" => await context.Budgets.CountAsync(),
            "/api/goals" => await context.Goals.CountAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(route), route, null)
        };
    }

    /// <summary>
    ///     409 <c>id-taken</c> through the one refusal body, naming no id but the request's own (contract §2, R21): an id
    ///     another account holds is never confirmed, and nothing of the holder leaks.
    /// </summary>
    private static async Task AssertIdTakenAsync(HttpResponseMessage response, params Guid[] requestIds)
    {
        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, SyncRefusal.IdTaken);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(SyncMessages.IdTaken,
            JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateArray().First().GetString());
        var named = GuidPattern().Matches(body).Select(match => Guid.Parse(match.Value)).ToArray();
        Assert.All(named, id => Assert.Contains(id, requestIds));
        Assert.False(response.Headers.Contains(SyncHeaders.Versions));
    }

    private static JsonElement Data(string body) => JsonDocument.Parse(body).RootElement.GetProperty("data");

    private static async Task<Guid> CreatedIdAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());

        return Data(await response.Content.ReadAsStringAsync()).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateInvestmentAsync(HttpClient client) =>
        await CreatedIdAsync(client, "/api/investments", new
        {
            Instrument = "Treasury",
            InvestmentType = InvestmentType.FixedIncome,
            CurrencyCode = "BRL"
        });

    private static async Task<Guid> CreateExpenseAsync(HttpClient client)
    {
        var accountId = await CreatedIdAsync(client, "/api/accounts", new
        {
            Name = "Checking",
            AccountType = FinancialAccountType.Checking,
            CurrencyCode = "BRL",
            OpeningBalance = 0m
        });
        var categoryId = await CreatedIdAsync(client, "/api/categories", new { Name = "Shopping" });

        return await CreatedIdAsync(client, "/api/transactions", new
        {
            OccurredOn = new DateOnly(2026, 9, 4),
            Amount = 10m,
            Direction = TransactionDirection.Expense,
            FinancialAccountId = accountId,
            CategoryId = categoryId,
            Description = "Groceries"
        });
    }

    private AppDbContext CreateContext() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.GetConnectionString()).Options,
        NullLoggerFactory.Instance,
        DatabaseDiagnosticsOptions.Disabled);

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    internal sealed class MemoryStorage : IAttachmentStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new(StringComparer.Ordinal);

        public IReadOnlyCollection<string> Keys => values.Keys.ToArray();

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
