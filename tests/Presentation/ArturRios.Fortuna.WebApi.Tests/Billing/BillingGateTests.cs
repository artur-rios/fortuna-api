using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Ingestion;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>The filter on the Open Finance, connection, synchronization and attachment routes (FR-BL-12 to FR-BL-15).</summary>
[Collection("Billing")]
public sealed class BillingGateTests : IAsyncLifetime
{
    private const long Gibibyte = 1_073_741_824;

    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenSyncPlan_WhenConnectionCreated_Then402OpenFinanceRequired()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync);

        var response = await CreateConnectionAsync(client);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, "open-finance-required");
    }

    [FunctionalFact]
    public async Task GivenSyncPlan_WhenConnectionReauthenticated_Then402OpenFinanceRequired()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync);

        var response = await client.PostAsJsonAsync($"/api/connections/{Guid.NewGuid()}/reauthenticate", new { });

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, "open-finance-required");
    }

    [FunctionalFact]
    public async Task GivenFiveConnections_WhenSixthCreated_Then409ConnectionLimit()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.SyncOpenFinance);
        await SeedConnectionsAsync(factory, subject, active: 5, revoked: 0);

        var response = await CreateConnectionAsync(client);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.Conflict, "connection-limit");
    }

    [FunctionalFact]
    public async Task GivenRevokedConnections_WhenCreated_ThenTheyDoNotCount()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.SyncOpenFinance);
        await SeedConnectionsAsync(factory, subject, active: 4, revoked: 3);
        (await client.PostAsJsonAsync(
            "/api/me/consents", new { Purpose = "external-data-processing", Version = "1.0" })).EnsureSuccessStatusCode();

        var response = await CreateConnectionAsync(client);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenSuspended_WhenSynchronized_Then402PaymentOverdue()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Suspended, Plan.SyncOpenFinance);

        var response = await client.PostAsJsonAsync($"/api/connections/{Guid.NewGuid()}/sync", new { });

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, "payment-overdue");
    }

    [FunctionalTheory]
    [InlineData(SubscriptionState.Suspended, Plan.SyncOpenFinance, "payment-overdue")]
    [InlineData(SubscriptionState.Active, Plan.Sync, "open-finance-required")]
    public async Task GivenSynchronizationRefused_WhenFailedPluggyJobRetried_Then402AndStillFailed(
        SubscriptionState state,
        Plan plan,
        string code)
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, state, plan);
        var jobId = await SeedFailedSynchronizationAsync(factory, subject);

        var response = await client.PostAsync($"/api/import-jobs/{jobId}/retry", null);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, code);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(ImportJobStatus.Failed, (await context.ImportJobs.SingleAsync(item => item.PublicId == jobId)).Status);
    }

    [FunctionalFact]
    public async Task GivenActiveOpenFinance_WhenFailedPluggyJobRetried_Then202()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.SyncOpenFinance);
        var jobId = await SeedFailedSynchronizationAsync(factory, subject);

        var response = await client.PostAsync($"/api/import-jobs/{jobId}/retry", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNearlyFullStorage_WhenAttachmentPushesPast_Then413WithBytes()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync);
        var transactionId = await SeedTransactionAsync(factory, subject, storedBytes: 1_073_741_000);

        var response = await AttachAsync(client, transactionId, new byte[1000]);

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.RequestEntityTooLarge, "attachment-quota");
        var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data");
        Assert.Equal(1_073_741_000, data.GetProperty("storedBytes").GetInt64());
        Assert.Equal(Gibibyte, data.GetProperty("allowedBytes").GetInt64());
    }

    [FunctionalFact]
    public async Task GivenRoomLeft_WhenAttachmentUploaded_ThenCreated()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync);
        var transactionId = await SeedTransactionAsync(factory, subject, storedBytes: 1_073_741_000);

        var response = await AttachAsync(client, transactionId, [37, 80, 68, 70, 45, 49, 46, 55]);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private WebApplicationFactory<Program> Start() =>
        GateSupport.Start(
            database,
            configure: services => services.AddSingleton<IPluggyConnectionGateway>(new SucceedingPluggy()));

    private static Task<HttpResponseMessage> CreateConnectionAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/connections", new { DataSource = "pluggy", ExternalReference = Guid.NewGuid() });

    private static async Task<HttpResponseMessage> AttachAsync(HttpClient client, Guid transactionId, byte[] document)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(document);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "receipt.pdf");

        return await client.PostAsync($"/api/transactions/{transactionId}/attachments", form);
    }

    private static async Task SeedConnectionsAsync(
        WebApplicationFactory<Program> factory, Guid subject, int active, int revoked)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        for (var index = 0; index < active + revoked; index++)
        {
            var connection = new Connection(
                user, TransactionSourceType.Pluggy, Guid.NewGuid().ToString("D"), [1, 2, 3], DateTimeOffset.UtcNow);
            if (index >= active)
            {
                connection.Revoke(DateTimeOffset.UtcNow);
            }

            context.Connections.Add(connection);
        }

        await context.SaveChangesAsync();
    }

    private static async Task<Guid> SeedFailedSynchronizationAsync(WebApplicationFactory<Program> factory, Guid subject)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        var now = DateTimeOffset.UtcNow.AddHours(-1);
        var connection = new Connection(user, TransactionSourceType.Pluggy, $"item-{subject:N}", [1, 2, 3], now);
        var failed = new ImportJob(user, connection, null, null, now);
        failed.Start(now.AddMinutes(1));
        failed.Fail(ConnectionMessages.SourceUnavailable, now.AddMinutes(2));
        var backgroundJob = BackgroundJob.Create(
            PluggySynchronizationJob.Type,
            JsonSerializer.Serialize(new PluggySynchronizationJobPayload(failed.PublicId)),
            $"{PluggySynchronizationJob.Type}:{failed.PublicId:N}",
            null,
            now);
        backgroundJob.Start(now.AddMinutes(1));
        backgroundJob.Fail(ConnectionMessages.SourceUnavailable, now.AddMinutes(2));
        context.AddRange(connection, failed, backgroundJob);
        await context.SaveChangesAsync();

        return failed.PublicId;
    }

    private static async Task<Guid> SeedTransactionAsync(
        WebApplicationFactory<Program> factory, Guid subject, long storedBytes)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");
        var account = new FinancialAccount(
            user, "Account", null, FinancialAccountType.Checking, currency, 0m, DateTimeOffset.UtcNow);
        var category = new Category(user, "Category", DateTimeOffset.UtcNow);
        var transaction = new FinancialTransaction(
            user, account, category, TransactionDirection.Expense, 10m,
            DateOnly.FromDateTime(DateTime.UtcNow), DateTimeOffset.UtcNow);
        context.AddRange(account, category, transaction);
        await context.SaveChangesAsync();
        context.Attachments.Add(new Attachment(
            transaction, "stored.pdf", "application/pdf", storedBytes, $"seed/{Guid.NewGuid():N}", DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();

        return transaction.PublicId;
    }

    private sealed class SucceedingPluggy : IPluggyConnectionGateway
    {
        public Task<PluggyConnectionValidation> ValidateAsync(string externalReference, CancellationToken cancellationToken) =>
            Task.FromResult(new PluggyConnectionValidation(
                PluggyConnectionValidationOutcome.Succeeded, "Nubank", "pluggy-access-token"));
    }
}
