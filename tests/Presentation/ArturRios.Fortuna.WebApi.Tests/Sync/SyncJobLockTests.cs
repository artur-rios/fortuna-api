using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Classification;
using ArturRios.Fortuna.Shared.Ingestion;
using ArturRios.Fortuna.Shared.Jobs;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Transactions;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using ArturRios.Mediator.Command;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     Background jobs write outside any request: each takes its account's counter lock first (no late lock), and a
///     deadlock is retried once, for a job as for a request.
/// </summary>
[Collection("Billing")]
public sealed class SyncJobLockTests : IAsyncLifetime
{
    private static readonly DateTimeOffset InvoiceNow = new(2027, 2, 2, 14, 0, 0, TimeSpan.Zero);
    private readonly FreshDatabase database = new();
    private readonly MemoryStorage storage = new();
    private readonly CallCount calls = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalTheory]
    [InlineData("excel")]
    [InlineData("pdf")]
    [InlineData("pluggy")]
    [InlineData("materialization")]
    [InlineData("restore")]
    public async Task GivenEachJob_WhenItWritesRecords_ThenNoLateLock(string job)
    {
        await using var factory = Start(job);

        var userId = await RunJobAsync(factory, job);

        Assert.Equal(0, factory.Services.GetRequiredService<SyncJournalWriter>().LateLocks);
        await using var context = CreateContext();
        Assert.True(await context.SyncChanges.AnyAsync(item => item.UserId == userId && item.Resource == "transactions"));
    }

    [FunctionalTheory]
    [InlineData("excel")]
    [InlineData("pdf")]
    [InlineData("pluggy")]
    public async Task GivenImportDeadlocksOnce_WhenProcessed_ThenRetriedAndCompleted(string job)
    {
        await using var factory = Start(job, services =>
        {
            switch (job)
            {
                case "excel":
                    DeadlockOnce<IExcelImportStore>.Decorate(services, nameof(IExcelImportStore.CompleteAsync), calls);

                    break;
                case "pdf":
                    DeadlockOnce<IPdfInvoiceImportStore>.Decorate(
                        services, nameof(IPdfInvoiceImportStore.CompleteAsync), calls);

                    break;
                default:
                    DeadlockOnce<IPluggySynchronizationStore>.Decorate(
                        services, nameof(IPluggySynchronizationStore.CompleteAsync), calls);

                    break;
            }
        });

        await RunJobAsync(factory, job);

        Assert.Equal(2, calls.Value);
        await using var context = CreateContext();
        Assert.Equal(ImportJobStatus.Completed, (await context.ImportJobs.SingleAsync()).Status);
        Assert.Equal(BackgroundJobState.Succeeded, (await context.BackgroundJobs.SingleAsync()).State);
    }

    [FunctionalFact]
    public async Task GivenMaterializationDeadlocksOnce_WhenProcessed_ThenRetriedAndSucceeded()
    {
        await using var factory = Start("materialization", services =>
            DeadlockOnce<IRecurringTransactionMaterializer>.Decorate(
                services, nameof(IRecurringTransactionMaterializer.MaterializeAsync), calls));

        var userId = await RunJobAsync(factory, "materialization");

        Assert.Equal(2, calls.Value);
        await using var context = CreateContext();
        Assert.Equal(BackgroundJobState.Succeeded, (await context.BackgroundJobs.SingleAsync()).State);
        Assert.True(await context.FinancialTransactions.AnyAsync(item => item.UserId == userId));
    }

    [FunctionalFact]
    public async Task GivenCommandDeadlocksOnce_WhenSent_ThenAnsweredOnceWithOneJournalRowAndItsVersion()
    {
        await using var factory = Start("command", services =>
            DeadlockOnce<ICounterpartyStore>.Decorate(services, nameof(ICounterpartyStore.CreateAsync), calls));
        var subject = Guid.NewGuid();
        using var client = GateSupport.Signed(factory, subject);

        var response = await client.PostAsJsonAsync("/api/counterparties", new { name = "Acme" });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(2, calls.Value);
        await using var context = CreateContext();
        var counterparty = await context.Counterparties.SingleAsync();
        var change = await context.SyncChanges.SingleAsync(item => item.Resource == "counterparties");
        Assert.Equal(counterparty.PublicId, change.PublicId);
        Assert.Equal(change.Sequence, SyncHeadersTests.Versions(response).Versions[counterparty.PublicId]);
    }

    [FunctionalTheory]
    [InlineData("connection")]
    [InlineData("cancellation")]
    public async Task GivenServerOnlyCommandDeadlocks_WhenSent_ThenItRunsExactlyOnce(string command)
    {
        // A server-only command can call an outside service before it writes (a Pluggy item, the billing
        // provider): a second run would repeat that call, so a deadlock there answers the failure instead.
        await using var factory = SyncTestHost.Start(database, payments: command == "cancellation", configure: services =>
        {
            services.AddSingleton<IHeimdallPersonGateway>(new NoEmailGateway());
            if (command == "connection")
            {
                DeadlockingHandler<CreateConnectionCommand, CreateConnectionCommandOutput>.Replace(services, calls);
            }
            else
            {
                DeadlockingHandler<CancelSubscriptionCommand, CancelSubscriptionCommandOutput>.Replace(services, calls);
            }
        });
        using var client = GateSupport.Signed(factory, Guid.NewGuid());

        try
        {
            using var response = command == "connection"
                ? await client.PostAsJsonAsync("/api/connections",
                    new { dataSource = "pluggy", externalReference = Guid.NewGuid().ToString() })
                : await client.PostAsync("/api/subscription/cancellation", null);
            Assert.False(response.IsSuccessStatusCode);
        }
        catch (DbUpdateException)
        {
            // The test server may hand the handler's exception to the client.
        }

        Assert.Equal(1, calls.Value);
    }

    private WebApplicationFactory<Program> Start(string job, Action<IServiceCollection>? configure = null) =>
        SyncTestHost.Start(database, configure: services =>
        {
            services.AddSingleton<IHeimdallPersonGateway>(new NoEmailGateway());
            services.RemoveAll<IAttachmentStore>();
            services.AddSingleton<IAttachmentStore>(storage);
            services.RemoveAll<IPluggySynchronizationGateway>();
            services.AddSingleton<IPluggySynchronizationGateway>(new FakeSynchronizationGateway());
            if (job == "pdf")
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTime(InvoiceNow));
            }

            configure?.Invoke(services);
        });

    /// <summary>Seeds what the job needs, runs it through the processor, and returns the account's user id.</summary>
    private async Task<long> RunJobAsync(WebApplicationFactory<Program> factory, string job)
    {
        if (job == "restore")
        {
            var subject = Guid.NewGuid();
            using var client = GateSupport.Signed(factory, subject);
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(File.ReadAllBytes(
                Path.Combine(AppContext.BaseDirectory, "Archives", "api-v1.zip")));
            file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            form.Add(file, "archive", "fortuna-personal-data.zip");
            form.Add(new StringContent("replace"), "mode");
            var response = await client.PostAsync("/api/me/data-import", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var queued = await factory.Services.GetRequiredService<IBackgroundJobQueue>()
                .DequeueAsync(CancellationToken.None);
            await ProcessAsync(factory, queued);
            await using var context = CreateContext();

            return (await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"))).Id;
        }

        var (userId, backgroundJobId) = job switch
        {
            "excel" => await SeedExcelAsync(),
            "pdf" => await SeedPdfAsync(),
            "pluggy" => await SeedPluggyAsync(),
            _ => await SeedMaterializationAsync()
        };
        await ProcessAsync(factory, backgroundJobId);

        return userId;
    }

    private static async Task ProcessAsync(WebApplicationFactory<Program> factory, Guid backgroundJobId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BackgroundJobProcessor>()
            .ProcessAsync(backgroundJobId, CancellationToken.None);
    }

    private async Task<(long, Guid)> SeedExcelAsync()
    {
        await using var context = CreateContext();
        var (user, currency) = await UserAsync(context);
        var account = new FinancialAccount(user, "Checking", "Bank", FinancialAccountType.Checking, currency, 0m,
            DateTimeOffset.UtcNow);
        var importJob = new ImportJob(user, TransactionSourceType.Excel, DateTimeOffset.UtcNow);
        var payload = new ExcelImportJobPayload(importJob.PublicId, user.PublicId, account.PublicId,
            ImportTargetType.Account, Workbook(),
            new ExcelColumnMapping("Date", "Amount", "Direction", "Memo", "Category", "Id"), true);
        var backgroundJob = Job(ExcelImportJob.Type, payload, importJob.PublicId);
        context.AddRange(user, account, importJob, backgroundJob);
        await context.SaveChangesAsync();

        return (user.Id, backgroundJob.Id);
    }

    private async Task<(long, Guid)> SeedPdfAsync()
    {
        await using var context = CreateContext();
        var (user, currency) = await UserAsync(context);
        var card = new CreditCard(user, "Card", "Nubank", currency, 5000m, 12, 10, "1234", InvoiceNow);
        var category = new Category(user, "General", InvoiceNow);
        var statement = new CreditCardStatement(card, new BillingCycle(
            new DateOnly(2026, 11, 14), new DateOnly(2026, 12, 13), new DateOnly(2026, 12, 13),
            new DateOnly(2027, 1, 10)), InvoiceNow);
        statement.ApplyImportedSummary(0m, 0m, 100m, 0m, 0m, 100m, InvoiceNow);
        statement.Close(InvoiceNow);
        var plan = new InstallmentPlan(card, 300m, 6, new DateOnly(2026, 11, 28), InvoiceNow);
        var firstInstallment = new FinancialTransaction(user, card, category, TransactionDirection.Expense, 50m,
            new DateOnly(2026, 11, 28), InvoiceNow, "Curso exemplo");
        plan.AddInstallment(firstInstallment, 1, InvoiceNow);
        var importJob = new ImportJob(user, TransactionSourceType.Pdf, InvoiceNow);
        var backgroundJob = Job(PdfInvoiceImportJob.Type,
            new PdfInvoiceImportJobPayload(importJob.PublicId, user.PublicId, card.PublicId,
                PdfInvoiceImportTests.InvoicePdf()),
            importJob.PublicId);
        context.AddRange(user, card, category, statement, plan, firstInstallment, importJob, backgroundJob);
        await context.SaveChangesAsync();

        return (user.Id, backgroundJob.Id);
    }

    private async Task<(long, Guid)> SeedPluggyAsync()
    {
        await using var context = CreateContext();
        var (user, _) = await UserAsync(context);
        var connection = new Connection(user, TransactionSourceType.Pluggy, $"item-{user.PublicId:N}", [1, 2, 3],
            DateTimeOffset.UtcNow);
        var importJob = new ImportJob(user, connection, null, null, DateTimeOffset.UtcNow);
        var backgroundJob = Job(PluggySynchronizationJob.Type,
            new PluggySynchronizationJobPayload(importJob.PublicId), importJob.PublicId);
        context.AddRange(user, connection, importJob, backgroundJob);
        await context.SaveChangesAsync();

        return (user.Id, backgroundJob.Id);
    }

    private async Task<(long, Guid)> SeedMaterializationAsync()
    {
        await using var context = CreateContext();
        var (user, currency) = await UserAsync(context);
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var account = new FinancialAccount(user, "Checking", "Bank", FinancialAccountType.Checking, currency, 0m, now);
        var category = new Category(user, "Rent", now);
        var rule = new RecurringTransaction(user, account, null, category, TransactionDirection.Expense, 100m,
            RecurrenceFrequency.Monthly, today.AddMonths(-1), null, now);
        var backgroundJob = Job(RecurringMaterializationJob.Type,
            new RecurringMaterializationJobPayload(user.PublicId, today, now), Guid.NewGuid());
        context.AddRange(user, account, category, rule, backgroundJob);
        await context.SaveChangesAsync();

        return (user.Id, backgroundJob.Id);
    }

    private static async Task<(UserProfile, Domain.Currencies.Currency)> UserAsync(AppDbContext context)
    {
        var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");

        return (new UserProfile(Guid.NewGuid(), "Job owner", currency, DateTimeOffset.UtcNow), currency);
    }

    private static BackgroundJob Job<T>(string type, T payload, Guid key) =>
        BackgroundJob.Create(type, JsonSerializer.Serialize(payload), $"{type}:{key:N}", null, DateTimeOffset.UtcNow);

    private static byte[] Workbook()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Transactions");
        string[] headers = ["Date", "Amount", "Direction", "Memo", "Category", "Id"];
        for (var column = 0; column < headers.Length; column++)
        {
            sheet.Cell(1, column + 1).Value = headers[column];
        }

        sheet.Cell(2, 1).Value = new DateTime(2026, 9, 1);
        sheet.Cell(2, 2).Value = 25.5m;
        sheet.Cell(2, 3).Value = "expense";
        sheet.Cell(2, 4).Value = "Lunch";
        sheet.Cell(2, 5).Value = "Food";
        sheet.Cell(2, 6).Value = "row-1";
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        return stream.ToArray();
    }

    private AppDbContext CreateContext() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.GetConnectionString()).Options,
        NullLoggerFactory.Instance,
        DatabaseDiagnosticsOptions.Disabled);

    /// <summary>How many times a decorated method was called, across the scopes of a host.</summary>
    public sealed class CallCount
    {
        private int value;

        public int Value => value;

        public int Increment() => Interlocked.Increment(ref value);
    }

    /// <summary>Decorates a registered service so its first call of one method fails with a PostgreSQL deadlock.</summary>
    public class DeadlockOnce<T> : DispatchProxy where T : class
    {
        private T inner = null!;
        private string method = string.Empty;
        private CallCount count = null!;

        public static void Decorate(IServiceCollection services, string method, CallCount count)
        {
            var registered = services.Last(descriptor => descriptor.ServiceType == typeof(T));
            services.Remove(registered);
            services.AddScoped<T>(provider =>
            {
                var proxy = Create<T, DeadlockOnce<T>>();
                var decorator = (DeadlockOnce<T>)(object)proxy;
                decorator.inner = registered.ImplementationFactory is { } factory
                    ? (T)factory(provider)
                    : (T)ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!);
                decorator.method = method;
                decorator.count = count;

                return proxy;
            });
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == method && count.Increment() == 1)
            {
                throw new DbUpdateException(
                    "deadlock",
                    new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01"));
            }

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

    /// <summary>A command's handler that counts its runs and deadlocks on every one.</summary>
    private sealed class DeadlockingHandler<TCommand, TOutput>(CallCount count) : ICommandHandlerAsync<TCommand, TOutput>
        where TCommand : BaseCommand
        where TOutput : CommandOutput
    {
        public static void Replace(IServiceCollection services, CallCount count)
        {
            services.RemoveAll<ICommandHandlerAsync<TCommand, TOutput>>();
            services.AddScoped<ICommandHandlerAsync<TCommand, TOutput>>(_ => new DeadlockingHandler<TCommand, TOutput>(count));
        }

        public Task<DataOutput<TOutput?>> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
        {
            count.Increment();

            throw new DbUpdateException("deadlock", new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01"));
        }
    }

    private sealed class FakeSynchronizationGateway : IPluggySynchronizationGateway
    {
        public Task<PluggySynchronizationFetchResult> FetchAsync(
            string externalReference,
            DateOnly? periodStart,
            DateOnly? periodEnd,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PluggySynchronizationFetchResult(
                PluggySynchronizationFetchOutcome.Succeeded,
                new PluggySynchronizationBatch(
                    [new PluggyResourceRecord("acc-1", PluggyResourceKind.Account, "Checking", "Bank", "BRL", 100m,
                        null, null, null, null)],
                    [new PluggyTransactionRecord("{}", "acc-1", "tx-1", TransactionDirection.Expense, 10m,
                        new DateOnly(2026, 12, 1), "Coffee", null)])));
    }

    private sealed class NoEmailGateway : IHeimdallPersonGateway
    {
        public Task<string?> GetEmailAsync(string bearerToken, Guid subjectId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MemoryStorage : IAttachmentStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new(StringComparer.Ordinal);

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
