using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Data.Tests.Exports;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Jobs;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArturRios.Fortuna.WebApi.Tests.Archives;

/// <summary>
///     <c>POST /api/me/data-import</c> and <c>GET /api/me/data-import/{jobId}</c> (UC-92), restoring the committed API
///     fixture (native/fortuna-core/tests/fixtures/archives/api-v1.zip) into a user of a database of each test's own:
///     its public identifiers are unique on an instance, so it is restored once per database. Some tests turn payments
///     on, so the whole class joins the <c>Billing</c> collection.
/// </summary>
[Collection("Billing")]
public sealed class DataImportEndpointsTests : IAsyncLifetime
{
    private const long Gibibyte = 1_073_741_824;
    private const string AuditOperation = "ImportPersonalDataArchive";

    private readonly FreshDatabase database = new();
    private readonly MemoryStorage storage = new();

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenArchive_WhenImported_Then202ThenCompletedWithCounts()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);

        var response = await ImportAsync(client, Fixture(), "empty");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await DataAsync(response);
        var jobId = accepted.GetProperty("jobId").GetGuid();
        Assert.Equal((int)DataImportStatus.Pending, accepted.GetProperty("status").GetInt32());
        Assert.Equal("empty", accepted.GetProperty("mode").GetString());
        var user = await UserAsync(factory, subject);
        var archiveKey = $"imports/archives/{user.PublicId:N}/{jobId:N}.zip";
        Assert.True(storage.Contains(archiveKey));

        await ProcessNextAsync(factory);

        var handle = await client.GetAsync($"/api/me/data-import/{jobId}");
        Assert.Equal(HttpStatusCode.OK, handle.StatusCode);
        var data = await DataAsync(handle);
        Assert.Equal((int)DataImportStatus.Completed, data.GetProperty("status").GetInt32());
        Assert.Equal(18, data.GetProperty("counts").GetProperty("transactions").GetInt32());
        Assert.Equal(3, data.GetProperty("counts").GetProperty("attachments").GetInt32());
        Assert.Equal(1, data.GetProperty("counts").GetProperty("profile").GetInt32());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("reason").ValueKind);
        Assert.False(storage.Contains(archiveKey));
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(18, await context.FinancialTransactions.IgnoreQueryFilters()
            .CountAsync(item => item.UserId == user.Id));
        Assert.Equal(1, await context.AuditEntries.CountAsync(item =>
            item.Operation == AuditOperation && item.EntityPublicId == jobId));
    }

    [FunctionalFact]
    public async Task GivenEmptyModeAndRecords_WhenImported_Then409AccountNotEmpty()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await SeedTagAsync(factory, client, subject);

        var response = await ImportAsync(client, Fixture(), "empty");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(ArchiveImportMessages.AccountNotEmpty, await ErrorsAsync(response));
        await AssertNothingStoredAsync(factory);
    }

    [FunctionalFact]
    public async Task GivenTooLarge_WhenImported_Then413()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(settings: new Dictionary<string, string?>
        {
            ["FORTUNA_ARCHIVE_IMPORT_MAX_BYTES"] = "1024"
        });
        using var client = GateSupport.Signed(factory, subject);

        var response = await ImportAsync(client, new byte[UploadOverhead + 4096], "empty");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains(ArchiveImportMessages.FileTooLarge, await ErrorsAsync(response));
        await AssertNothingStoredAsync(factory);
    }

    [FunctionalFact]
    public async Task GivenInvalidMode_WhenImported_Then400()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);

        var response = await ImportAsync(client, Fixture(), "merge");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(ArchiveImportMessages.ModeInvalid, await ErrorsAsync(response));
        await AssertNothingStoredAsync(factory);
    }

    [FunctionalFact]
    public async Task GivenRefusedArchive_WhenJobRuns_ThenFailedWithReason()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Encoding.UTF8.GetBytes("this is not a zip archive"), "replace");

        await ProcessNextAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Failed, data.GetProperty("status").GetInt32());
        Assert.Equal(ArchiveImportMessages.NotAZip, data.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("counts").ValueKind);
        Assert.Empty(storage.Keys("imports/"));
    }

    [FunctionalFact]
    public async Task GivenRecordLimitSetBelowTheArchive_WhenJobRuns_ThenFailedNamingTheLimit()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(settings: new Dictionary<string, string?>
        {
            ["FORTUNA_ARCHIVE_IMPORT_MAX_RECORDS"] = "5"
        });
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");

        await ProcessNextAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Failed, data.GetProperty("status").GetInt32());
        Assert.Equal(string.Format(ArchiveImportMessages.RecordsExceeded, 5), data.GetProperty("reason").GetString());
    }

    [FunctionalFact]
    public async Task GivenOverQuotaWithPaymentsOn_WhenImported_Then413AttachmentQuotaAndNothingStored()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(paymentsOn: true);
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync);
        var archive = DeclareAttachmentSize(Fixture(), 0x7FFF_FFFF);

        var response = await ImportAsync(client, archive, "empty");

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.RequestEntityTooLarge, "attachment-quota");
        var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data");
        Assert.Equal(0, data.GetProperty("storedBytes").GetInt64());
        Assert.Equal(Gibibyte, data.GetProperty("allowedBytes").GetInt64());
        await AssertNothingStoredAsync(factory);
    }

    [FunctionalFact]
    public async Task GivenEntrySizesUnderstated_WhenJobRuns_ThenFailedAttachmentQuota()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(paymentsOn: true);
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync);
        var archive = RewriteEntry(Fixture(), "data/attachments.json", document =>
            document["records"]![0]!["sizeInBytes"] = Gibibyte);
        var jobId = await ImportedAsync(client, archive, "empty");

        await ProcessNextAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Failed, data.GetProperty("status").GetInt32());
        Assert.Equal(ArchiveImportMessages.AttachmentQuota, data.GetProperty("reason").GetString());
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await context.FinancialTransactions.IgnoreQueryFilters().AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenOtherUsersHandle_WhenRead_Then404()
    {
        await using var factory = Start();
        using var owner = GateSupport.Signed(factory, Guid.NewGuid());
        using var stranger = GateSupport.Signed(factory, Guid.NewGuid());
        var jobId = await ImportedAsync(owner, Fixture(), "empty");

        var response = await stranger.GetAsync($"/api/me/data-import/{jobId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(ArchiveImportMessages.NotFound, await ErrorsAsync(response));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/me/data-import/{Guid.NewGuid()}")).StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoSubscriptionWithPaymentsOn_WhenImported_Then402()
    {
        await using var factory = Start(paymentsOn: true);
        using var client = GateSupport.Signed(factory, Guid.NewGuid());

        var response = await ImportAsync(client, Fixture(), "empty");

        await GateSupport.AssertRefusalAsync(response, HttpStatusCode.PaymentRequired, "subscription-required");
        Assert.Empty(storage.Keys("imports/"));
    }

    [FunctionalFact]
    public async Task GivenRestart_WhenJobPending_ThenRunsAgain()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        // The process stops before the queued job runs: only the store remembers it.
        await factory.Services.GetRequiredService<IBackgroundJobQueue>().DequeueAsync(CancellationToken.None);

        await RecoverAndProcessAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Completed, data.GetProperty("status").GetInt32());
        Assert.Equal(18, data.GetProperty("counts").GetProperty("transactions").GetInt32());
    }

    [FunctionalFact]
    public async Task GivenRunStoppedMidway_WhenRecovered_ThenClaimedAgainAndCompleted()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        await factory.Services.GetRequiredService<IBackgroundJobQueue>().DequeueAsync(CancellationToken.None);
        // A run claimed the import and the process stopped: the import and its job are left running.
        await LeaveRunningAsync(factory, jobId);

        await RecoverAndProcessAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Completed, data.GetProperty("status").GetInt32());
        Assert.Equal(18, data.GetProperty("counts").GetProperty("transactions").GetInt32());
    }

    [FunctionalFact]
    public async Task GivenTwoConcurrentRuns_WhenSameImportRuns_ThenOnlyOneRestores()
    {
        var subject = Guid.NewGuid();
        var gate = new RestoreGate();
        await using var factory = Start(configure: services =>
        {
            services.AddScoped<EfPersonalDataArchiveRestorer>();
            services.RemoveAll<IPersonalDataArchiveRestorer>();
            services.AddScoped<IPersonalDataArchiveRestorer>(provider =>
                new GatedRestorer(provider.GetRequiredService<EfPersonalDataArchiveRestorer>(), gate));
        });
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");

        var first = Task.Run(() => RunJobAsync(factory, jobId));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = await RunJobAsync(factory, jobId);

        Assert.Equal([ArchiveImportMessages.ImportBusy], second.Errors);
        Assert.Equal(1, gate.Calls);
        Assert.Equal(DataImportStatus.Running, await StatusAsync(factory, jobId));
        gate.Release.SetResult();
        var firstOutput = await first.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(firstOutput.Success, string.Join(" ", firstOutput.Errors));
        Assert.Equal(1, gate.Calls);
        Assert.Equal(DataImportStatus.Completed, await StatusAsync(factory, jobId));
    }

    [FunctionalFact]
    public async Task GivenRestoreCommittedButNotRecorded_WhenRunAgain_ThenCompletedWithCountsUnknown()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        await factory.Services.GetRequiredService<IBackgroundJobQueue>().DequeueAsync(CancellationToken.None);
        var user = await UserAsync(factory, subject);
        await LeaveRunningAsync(factory, jobId);
        // The stopped run committed the restore before it could record the import completed.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var restored = await scope.ServiceProvider.GetRequiredService<IPersonalDataArchiveRestorer>()
                .RestoreAsync(user.Id, jobId, new MemoryStream(Fixture()), ArchiveImportMode.Empty, CancellationToken.None);
            Assert.True(restored.Succeeded, restored.Reason);
        }

        await RecoverAndProcessAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Completed, data.GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("counts").ValueKind);
        await using var check = factory.Services.CreateAsyncScope();
        var context = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(18, await context.FinancialTransactions.IgnoreQueryFilters()
            .CountAsync(item => item.UserId == user.Id));
        Assert.Equal(1, await context.AuditEntries.CountAsync(item =>
            item.Operation == AuditOperation && item.EntityPublicId == jobId));
    }

    [FunctionalFact]
    public async Task GivenReplaceMode_WhenImported_ThenTheRecordsGoAndEveryImportsJobStateStays()
    {
        // Imports are job state, not records: a replace removes neither its own nor another queued one.
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await SeedTagAsync(factory, client, subject);
        var running = await ImportedAsync(client, Fixture(), "replace");
        var other = await ImportedAsync(client, Fixture(), "replace");
        var user = await UserAsync(factory, subject);
        var otherJob = await BackgroundJobOfAsync(factory, other);

        await ProcessNextAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{running}"));
        Assert.Equal((int)DataImportStatus.Completed, data.GetProperty("status").GetInt32());
        var queued = await DataAsync(await client.GetAsync($"/api/me/data-import/{other}"));
        Assert.Equal((int)DataImportStatus.Pending, queued.GetProperty("status").GetInt32());
        Assert.Equal([$"imports/archives/{user.PublicId:N}/{other:N}.zip"], storage.Keys("imports/"));
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await context.Tags.IgnoreQueryFilters().AnyAsync(item => item.UserId == user.Id && item.Name == "Existing"));
        Assert.True(await context.BackgroundJobs.AnyAsync(item => item.Id == otherJob));
        Assert.NotNull(await BackgroundJobOfAsync(factory, running));
    }

    [FunctionalFact]
    public async Task GivenQueuedImport_WhenAccountErased_ThenImportAndArchiveDeleted()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        var job = await BackgroundJobOfAsync(factory, jobId);

        var erasure = await client.PostAsJsonAsync("/api/me/erasure", new { Confirmation = "ERASE" });

        Assert.Equal(HttpStatusCode.OK, erasure.StatusCode);
        await AssertNothingStoredAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await context.BackgroundJobs.AnyAsync(item => item.Id == job));
    }

    [FunctionalFact]
    public async Task GivenQueuedImport_WhenServerDataPurged_ThenImportAndArchiveDeleted()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        var job = await BackgroundJobOfAsync(factory, jobId);
        var user = await UserAsync(factory, subject);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IUserDataPurge>()
                .PurgeAsync(user.Id, DateTimeOffset.UtcNow, CancellationToken.None);
        }

        await AssertNothingStoredAsync(factory);
        await using var check = factory.Services.CreateAsyncScope();
        var context = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await context.BackgroundJobs.AnyAsync(item => item.Id == job));
    }

    [FunctionalFact]
    public async Task GivenBusyRunAndItsHolderStopped_WhenRecoveredAndReconciled_ThenTheImportCompletes()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        var job = await factory.Services.GetRequiredService<IBackgroundJobQueue>().DequeueAsync(CancellationToken.None);

        // Another instance holds the import; this one's run of the shared job finds it busy.
        await using (var holderScope = factory.Services.CreateAsyncScope())
        {
            await using var claim = await holderScope.ServiceProvider.GetRequiredService<IDataImportStore>()
                .ClaimAsync(jobId, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(DataImportClaimOutcome.Claimed, claim.Outcome);
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BackgroundJobProcessor>()
                .ProcessAsync(job, CancellationToken.None);

            // The holder stops: its lock goes with its session, the import is left running.
        }

        Assert.Equal(DataImportStatus.Running, await StatusAsync(factory, jobId));

        await RecoverAndProcessAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Completed, data.GetProperty("status").GetInt32());
        Assert.Equal(18, data.GetProperty("counts").GetProperty("transactions").GetInt32());
        await using var check = factory.Services.CreateAsyncScope();
        var context = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(BackgroundJobState.Succeeded, (await context.BackgroundJobs.SingleAsync(item => item.Id == job)).State);
    }

    [FunctionalFact]
    public async Task GivenRunStoppedOnAnInstanceThatKeepsServing_WhenTheSweepRuns_ThenTheImportIsQueuedAndCompletes()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        var job = await factory.Services.GetRequiredService<IBackgroundJobQueue>().DequeueAsync(CancellationToken.None);
        // The run's connection died with its lock, the instance went on serving: no start-up recovery comes.
        await LeaveRunningAsync(factory, jobId);

        var swept = await SweepAsync(factory, DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Equal([job], swept);
        await ProcessNextAsync(factory);
        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Completed, data.GetProperty("status").GetInt32());
        Assert.Equal(18, data.GetProperty("counts").GetProperty("transactions").GetInt32());
    }

    [FunctionalFact]
    public async Task GivenBusyRunWhoseHolderStopped_WhenTheSweepRuns_ThenItsFinishedJobIsReopenedAndTheImportCompletes()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        var job = await factory.Services.GetRequiredService<IBackgroundJobQueue>().DequeueAsync(CancellationToken.None);
        await using (var holderScope = factory.Services.CreateAsyncScope())
        {
            await using var claim = await holderScope.ServiceProvider.GetRequiredService<IDataImportStore>()
                .ClaimAsync(jobId, DateTimeOffset.UtcNow, CancellationToken.None);
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BackgroundJobProcessor>()
                .ProcessAsync(job, CancellationToken.None);
        }

        Assert.Equal([job], await SweepAsync(factory, DateTimeOffset.UtcNow.AddMinutes(1)));

        await ProcessNextAsync(factory);
        Assert.Equal(DataImportStatus.Completed, await StatusAsync(factory, jobId));
    }

    [FunctionalFact]
    public async Task GivenImportARunHolds_WhenTheSweepRuns_ThenItIsLeftAlone()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        await factory.Services.GetRequiredService<IBackgroundJobQueue>().DequeueAsync(CancellationToken.None);
        await using var holderScope = factory.Services.CreateAsyncScope();
        await using var claim = await holderScope.ServiceProvider.GetRequiredService<IDataImportStore>()
            .ClaimAsync(jobId, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(DataImportClaimOutcome.Claimed, claim.Outcome);

        Assert.Empty(await SweepAsync(factory, DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    [FunctionalFact]
    public async Task GivenImportQueuedMomentsAgo_WhenTheSweepRuns_ThenItIsLeftToItsInstance()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await ImportedAsync(client, Fixture(), "empty");

        Assert.Empty(await SweepAsync(factory, DateTimeOffset.UtcNow.AddMinutes(-5)));
    }

    [FunctionalFact]
    public async Task GivenTwoImportsWhoseKeysDifferOnlyAbove32Bits_WhenBothAreClaimed_ThenNeitherIsBusy()
    {
        await using var factory = Start();
        using var first = GateSupport.Signed(factory, Guid.NewGuid());
        using var second = GateSupport.Signed(factory, Guid.NewGuid());
        var firstId = await ImportedAsync(first, Fixture(), "empty");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var key = await context.DataImports.Where(item => item.PublicId == firstId).Select(item => item.Id)
                .SingleAsync();
            var table = context.Model.FindEntityType(typeof(DataImport))!.GetSchemaQualifiedTableName();
            var next = key + (1L << 32) - 1;
            await context.Database.ExecuteSqlAsync($"SELECT setval(pg_get_serial_sequence({table}, 'id'), {next})");
        }

        var secondId = await ImportedAsync(second, Fixture(), "empty");

        await using var firstScope = factory.Services.CreateAsyncScope();
        await using var secondScope = factory.Services.CreateAsyncScope();
        await using var firstClaim = await firstScope.ServiceProvider.GetRequiredService<IDataImportStore>()
            .ClaimAsync(firstId, DateTimeOffset.UtcNow, CancellationToken.None);
        await using var secondClaim = await secondScope.ServiceProvider.GetRequiredService<IDataImportStore>()
            .ClaimAsync(secondId, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(DataImportClaimOutcome.Claimed, firstClaim.Outcome);
        Assert.Equal(DataImportClaimOutcome.Claimed, secondClaim.Outcome);
    }

    [FunctionalFact]
    public async Task GivenRoomLeftWithPaymentsOn_WhenImported_ThenTheQuotaPassesAndTheArchiveIsRestored()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start(paymentsOn: true);
        using var client = GateSupport.Signed(factory, subject);
        await GateSupport.SeedAsync(factory, client, subject, SubscriptionState.Active, Plan.Sync);
        var jobId = await ImportedAsync(client, Fixture(), "empty");

        await ProcessNextAsync(factory);

        var data = await DataAsync(await client.GetAsync($"/api/me/data-import/{jobId}"));
        Assert.Equal((int)DataImportStatus.Completed, data.GetProperty("status").GetInt32());
        Assert.Equal(3, data.GetProperty("counts").GetProperty("attachments").GetInt32());
    }

    [FunctionalFact]
    public async Task GivenImportRunning_WhenAccountErased_ThenNothingIsRestoredAndTheImportIsGone()
    {
        var subject = Guid.NewGuid();
        var gate = new RestoreGate();
        await using var factory = Start(configure: services =>
        {
            services.AddScoped<EfPersonalDataArchiveRestorer>();
            services.RemoveAll<IPersonalDataArchiveRestorer>();
            services.AddScoped<IPersonalDataArchiveRestorer>(provider =>
                new GatedRestorer(provider.GetRequiredService<EfPersonalDataArchiveRestorer>(), gate));
        });
        using var client = GateSupport.Signed(factory, subject);
        var jobId = await ImportedAsync(client, Fixture(), "empty");
        var run = Task.Run(() => RunJobAsync(factory, jobId));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var erasure = await client.PostAsJsonAsync("/api/me/erasure", new { Confirmation = "ERASE" });
        gate.Release.SetResult();
        var output = await run.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(HttpStatusCode.OK, erasure.StatusCode);
        Assert.Contains(ArchiveImportMessages.NotFound, output.Errors);
        await AssertNothingStoredAsync(factory);
        Assert.Empty(storage.Keys("attachments/"));
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await context.UserProfiles.AnyAsync(item => item.ExternalSubject == subject.ToString("D")));
        Assert.False(await context.FinancialTransactions.IgnoreQueryFilters().AnyAsync());
        Assert.False(await context.Attachments.IgnoreQueryFilters().AnyAsync());
    }

    [FunctionalFact]
    public async Task GivenLiveTransactionOnDeletedCategory_WhenImported_ThenBothRestored()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await ImportedAsync(client, Fixture(), "empty");

        await ProcessNextAsync(factory);

        var user = await UserAsync(factory, subject);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var category = await context.Categories.IgnoreQueryFilters().SingleAsync(item => item.PublicId == FixtureId(2, 4));
        var transaction = await context.FinancialTransactions.IgnoreQueryFilters()
            .SingleAsync(item => item.PublicId == FixtureId(11, 4));
        Assert.True(category.IsDeleted);
        Assert.False(transaction.IsDeleted);
        Assert.Equal(category.Id, transaction.CategoryId);
        Assert.Equal(user.Id, category.UserId);
        Assert.Equal(user.Id, transaction.UserId);
    }

    [FunctionalFact]
    public async Task GivenTwoReceiptsOfTheSameName_WhenImported_ThenBothFilesAreStored()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await ImportedAsync(client, Fixture(), "empty");

        await ProcessNextAsync(factory);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipts = await context.Attachments.IgnoreQueryFilters()
            .Where(item => item.FileName == "receipt.pdf")
            .OrderBy(item => item.PublicId)
            .ToListAsync();
        Assert.Equal([FixtureId(19, 1), FixtureId(19, 2)], receipts.Select(item => item.PublicId));
        Assert.NotEqual(receipts[0].StorageKey, receipts[1].StorageKey);
        Assert.Equal("receipt one", storage.Text(receipts[0].StorageKey));
        Assert.Equal("receipt two!", storage.Text(receipts[1].StorageKey));
    }

    [FunctionalFact]
    public async Task GivenReplaceTwice_WhenImported_ThenTheAccountIsTheSameAndMatchesTheArchive()
    {
        var subject = Guid.NewGuid();
        await using var factory = Start();
        using var client = GateSupport.Signed(factory, subject);
        await SeedTagAsync(factory, client, subject);
        var fixture = Fixture();
        var user = await UserAsync(factory, subject);

        await ImportedAsync(client, fixture, "replace");
        await ProcessNextAsync(factory);
        var first = await ArchiveAsync(factory, user.PublicId);
        await ImportedAsync(client, fixture, "replace");
        await ProcessNextAsync(factory);
        var second = await ArchiveAsync(factory, user.PublicId);

        Assert.Empty(ArchiveComparer.Compare(first, second));
        var differences = ArchiveComparer.Compare(fixture, second);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
        Assert.Equal(3, storage.Keys("attachments/").Length);
    }

    // Room for the multipart framing, so a body of this many extra bytes is over the limit however it is framed.
    private const int UploadOverhead = 64 * 1024;

    private WebApplicationFactory<Program> Start(
        bool paymentsOn = false,
        IDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configure = null) =>
        GateSupport.Start(
            database,
            paymentsOn,
            configure: services =>
            {
                services.RemoveAll<IAttachmentStore>();
                services.AddSingleton<IAttachmentStore>(storage);
                configure?.Invoke(services);
            },
            settings: settings);

    private static byte[] Fixture() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Archives", "api-v1.zip"));

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient client, byte[] archive, string mode)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(archive);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "archive", "fortuna-personal-data.zip");
        form.Add(new StringContent(mode), "mode");

        return await client.PostAsync("/api/me/data-import", form);
    }

    private static async Task<Guid> ImportedAsync(HttpClient client, byte[] archive, string mode)
    {
        var response = await ImportAsync(client, archive, mode);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());

        return (await DataAsync(response)).GetProperty("jobId").GetGuid();
    }

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data");

    private static async Task<string[]> ErrorsAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("errors")
            .EnumerateArray().Select(item => item.GetString()!).ToArray();

    private static async Task ProcessNextAsync(WebApplicationFactory<Program> factory)
    {
        var id = await factory.Services.GetRequiredService<IBackgroundJobQueue>().DequeueAsync(CancellationToken.None);
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BackgroundJobProcessor>().ProcessAsync(id, CancellationToken.None);
    }

    /// <summary>What an instance starting does: requeue every job left pending or running, then run them.</summary>
    private static async Task RecoverAndProcessAsync(WebApplicationFactory<Program> factory)
    {
        IReadOnlyList<Guid> jobs;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            jobs = await new BackgroundJobRecovery(
                    scope.ServiceProvider.GetRequiredService<IBackgroundJobStore>(),
                    scope.ServiceProvider.GetServices<IBackgroundJobReconciliation>())
                .RecoverAsync(CancellationToken.None);
        }

        Assert.NotEmpty(jobs);
        foreach (var job in jobs)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BackgroundJobProcessor>()
                .ProcessAsync(job, CancellationToken.None);
        }
    }

    private static async Task<IReadOnlyList<Guid>> SweepAsync(WebApplicationFactory<Program> factory, DateTimeOffset idleSince)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var swept = new List<Guid>();
        foreach (var reconciliation in scope.ServiceProvider.GetServices<IPeriodicJobReconciliation>())
        {
            swept.AddRange(await reconciliation.ReconcileIdleAsync(idleSince, CancellationToken.None));
        }

        // What PeriodicJobReconciliationService does with them.
        var queue = factory.Services.GetRequiredService<IBackgroundJobQueue>();
        foreach (var job in swept)
        {
            await queue.EnqueueAsync(job, CancellationToken.None);
        }

        return swept;
    }

    private async Task<byte[]> ArchiveAsync(WebApplicationFactory<Program> factory, Guid userPublicId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var now = DateTimeOffset.UtcNow;
        var result = await scope.ServiceProvider.GetRequiredService<IPersonalDataArchiveBuilder>()
            .BuildAsync(userPublicId, now, now.AddHours(24), CancellationToken.None);
        Assert.Equal(PersonalDataArchiveOutcome.Built, result.Outcome);

        return result.Archive!.Content;
    }

    // The fixture's identifiers (ArchiveFixtureSeed.Id in Data.Tests): kind and position, zero-padded.
    private static Guid FixtureId(int kind, int position) =>
        new($"{kind:00000000}-0000-4000-8000-{position:000000000000}");

    private static async Task<ProcessOutput> RunJobAsync(WebApplicationFactory<Program> factory, Guid importId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetServices<IBackgroundJobHandler>()
            .Single(item => item.JobType == PersonalDataImportJob.Type);

        return await handler.ExecuteAsync(
            JsonSerializer.Serialize(new PersonalDataImportJobPayload(importId), JsonSerializerOptions.Web),
            CancellationToken.None);
    }

    private static async Task LeaveRunningAsync(WebApplicationFactory<Program> factory, Guid importId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var import = await context.DataImports.Include(item => item.BackgroundJob)
            .SingleAsync(item => item.PublicId == importId);
        import.Start(DateTimeOffset.UtcNow);
        import.BackgroundJob!.Start(DateTimeOffset.UtcNow);
        await context.SaveChangesAsync();
    }

    private static async Task<DataImportStatus> StatusAsync(WebApplicationFactory<Program> factory, Guid importId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        return await context.DataImports.Where(item => item.PublicId == importId)
            .Select(item => item.Status)
            .SingleAsync();
    }

    private static async Task<Guid?> BackgroundJobOfAsync(WebApplicationFactory<Program> factory, Guid importId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        return await context.DataImports.Where(item => item.PublicId == importId)
            .Select(item => item.BackgroundJobId)
            .SingleOrDefaultAsync();
    }

    private static async Task<(long Id, Guid PublicId)> UserAsync(WebApplicationFactory<Program> factory, Guid subject)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await context.UserProfiles.AsNoTracking()
            .SingleAsync(item => item.ExternalSubject == subject.ToString("D"));

        return (user.Id, user.PublicId);
    }

    private static async Task SeedTagAsync(WebApplicationFactory<Program> factory, HttpClient client, Guid subject)
    {
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await context.UserProfiles.SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        context.Tags.Add(new Tag(user, "Existing", DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    private async Task AssertNothingStoredAsync(WebApplicationFactory<Program> factory)
    {
        Assert.Empty(storage.Keys("imports/"));
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await context.DataImports.AnyAsync());
    }

    /// <summary>
    ///     The archive with the uncompressed size its central directory declares for its first <c>attachments/</c>
    ///     entry replaced: the declared sizes may lie.
    /// </summary>
    private static byte[] DeclareAttachmentSize(byte[] archive, uint size)
    {
        var bytes = archive.ToArray();
        var end = bytes.Length - 22;
        while (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(end)) != 0x06054b50)
        {
            end--;
        }

        var entries = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(end + 10));
        var position = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(end + 16));
        for (var index = 0; index < entries; index++)
        {
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(position + 28));
            var name = Encoding.UTF8.GetString(bytes, position + 46, nameLength);
            if (name.StartsWith("attachments/", StringComparison.Ordinal))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(position + 24), size);

                return bytes;
            }

            position += 46 + nameLength +
                BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(position + 30)) +
                BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(position + 32));
        }

        throw new InvalidOperationException("The archive has no attachment entry.");
    }

    private static byte[] RewriteEntry(byte[] archive, string path, Action<JsonNode> change)
    {
        using var source = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        using var output = new MemoryStream();
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                using var reader = entry.Open();
                using var buffer = new MemoryStream();
                reader.CopyTo(buffer);
                var content = buffer.ToArray();
                if (entry.FullName == path)
                {
                    var document = JsonNode.Parse(content)!;
                    change(document);
                    content = Encoding.UTF8.GetBytes(document.ToJsonString());
                }

                using var writer = target.CreateEntry(entry.FullName).Open();
                writer.Write(content);
            }
        }

        return output.ToArray();
    }

    private sealed class RestoreGate
    {
        private int calls;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref calls);

        public void Enter()
        {
            Interlocked.Increment(ref calls);
            Entered.TrySetResult();
        }
    }

    /// <summary>Holds the first restore until the test lets it go, so a second run meets it in flight.</summary>
    private sealed class GatedRestorer(IPersonalDataArchiveRestorer inner, RestoreGate gate) : IPersonalDataArchiveRestorer
    {
        public async Task<ArchiveRestoreResult> RestoreAsync(
            long userId,
            Guid importId,
            Stream archive,
            ArchiveImportMode mode,
            CancellationToken cancellationToken)
        {
            gate.Enter();
            await gate.Release.Task;

            return await inner.RestoreAsync(userId, importId, archive, mode, cancellationToken);
        }
    }

    private sealed class MemoryStorage : IAttachmentStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new(StringComparer.Ordinal);

        public bool Contains(string key) => values.ContainsKey(key);

        public string Text(string key) => Encoding.UTF8.GetString(values[key]);

        public string[] Keys(string prefix) =>
            values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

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
            foreach (var key in Keys(prefix))
            {
                values.TryRemove(key, out _);
            }

            return Task.CompletedTask;
        }

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
