using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.WebApi.Security;
using ArturRios.Jwt;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ArturRios.Fortuna.WebApi.Tests;

public sealed class AttachmentApiTests : IAsyncLifetime
{
    private const string Issuer = "heimdall-tests";
    private const string Audience = "fortuna-tests";
    private readonly FreshDatabase database = new();
    private readonly string storageRoot = Path.Combine(
        Path.GetTempPath(),
        $"fortuna-attachment-tests-{Guid.NewGuid():N}");

    [FunctionalFact]
    public async Task GivenOwnedLiveTransaction_WhenDocumentAttached_ThenFileAndMetadataAreStored()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        byte[] document = [37, 80, 68, 70, 45, 49, 46, 55];

        var response = await AttachAsync(
            client,
            transactionId,
            document,
            "invoice.pdf",
            "application/pdf");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var envelope = await response.Content.ReadFromJsonAsync<AttachmentEnvelope>();
        Assert.Equal(transactionId, envelope!.Data!.TransactionId);
        Assert.Equal("invoice.pdf", envelope.Data.FileName);
        Assert.Equal("application/pdf", envelope.Data.ContentType);
        Assert.Equal(document.Length, envelope.Data.SizeInBytes);
        await using var context = CreateContext();
        var attachment = await context.Attachments.SingleAsync(item =>
            item.PublicId == envelope.Data.Id);
        Assert.Equal(document, await File.ReadAllBytesAsync(Path.Combine(
            storageRoot,
            attachment.StorageKey.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Contains(await context.AuditEntries.ToArrayAsync(), item =>
            item.Operation == "AttachDocumentCommand" &&
            item.EntityPublicId == attachment.PublicId);
    }

    [FunctionalFact]
    public async Task GivenDisallowedOrOversizedDocument_WhenAttached_ThenBadRequestLeavesNoArtifacts()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory(maximumBytes: 3);
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);

        var oversized = await AttachAsync(
            client, transactionId, [1, 2, 3, 4], "large.pdf", "application/pdf");
        var disallowed = await AttachAsync(
            client, transactionId, [1], "notes.txt", "text/plain");

        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
        Assert.Contains("maximum of 3 bytes", await oversized.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, disallowed.StatusCode);
        Assert.Contains("application/pdf, image/png", await disallowed.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        await using var context = CreateContext();
        Assert.Empty(await context.Attachments.Where(item =>
            item.Transaction.PublicId == transactionId).ToArrayAsync());
        Assert.Empty(Directory.EnumerateFiles(storageRoot, "*", SearchOption.AllDirectories));
    }

    [FunctionalFact]
    public async Task GivenForeignDeletedOrMissingTransaction_WhenDocumentAttached_ThenNotFoundIsIndistinguishable()
    {
        var ownerSubject = Guid.NewGuid();
        var otherSubject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        Authorize(owner, ownerSubject, HeimdallRoles.User);
        Authorize(other, otherSubject, HeimdallRoles.User);
        (await owner.GetAsync("/api/me")).EnsureSuccessStatusCode();
        (await other.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(ownerSubject);
        var deletedId = await SeedTransactionAsync(ownerSubject, deleted: true);

        var foreign = await AttachAsync(
            other, transactionId, Pdf(1), "file.pdf", "application/pdf");
        var deleted = await AttachAsync(
            owner, deletedId, Pdf(1), "file.pdf", "application/pdf");
        var missing = await AttachAsync(
            owner, Guid.NewGuid(), Pdf(1), "file.pdf", "application/pdf");

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains(AttachmentMessages.TransactionNotFound,
            await foreign.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains(AttachmentMessages.TransactionNotFound,
            await deleted.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains(AttachmentMessages.TransactionNotFound,
            await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenStorageUnavailable_WhenDocumentAttached_ThenServiceUnavailableLeavesNoRow()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory(unavailableStorage: true);
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);

        var response = await AttachAsync(
            client, transactionId, Pdf(1), "file.pdf", "application/pdf");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await using var context = CreateContext();
        Assert.Empty(await context.Attachments.Where(item =>
            item.Transaction.PublicId == transactionId).ToArrayAsync());
    }

    [FunctionalFact]
    public async Task GivenAnonymousOrAdministrator_WhenDocumentAttached_ThenAccessIsRefused()
    {
        await using var factory = CreateFactory();
        using var anonymous = factory.CreateClient();
        using var administrator = factory.CreateClient();
        Authorize(administrator, Guid.NewGuid(), HeimdallRoles.SystemAdmin);

        var anonymousResponse = await AttachAsync(
            anonymous, Guid.NewGuid(), Pdf(1), "file.pdf", "application/pdf");
        var administratorResponse = await AttachAsync(
            administrator, Guid.NewGuid(), Pdf(1), "file.pdf", "application/pdf");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, administratorResponse.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenOwnedLiveAttachment_WhenDownloaded_ThenOriginalFileResponseIsReturned()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        byte[] document = [37, 80, 68, 70, 45, 49, 46, 55];
        var attached = await AttachAsync(
            client, transactionId, document, "statement.pdf", "application/pdf");
        var attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;

        var response = await client.GetAsync($"/api/attachments/{attachmentId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.True(CommittedOpenApiDocument.DocumentsFile(
            "GET /api/attachments/{id}", 200, response.Content.Headers.ContentType!.MediaType!));
        Assert.Equal("statement.pdf", response.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(document, await response.Content.ReadAsByteArrayAsync());
    }

    [FunctionalFact]
    public async Task GivenRangeRequests_WhenAttachmentDownloaded_ThenPartialAndUnsatisfiableAnswersAreDocumented()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        byte[] document = [37, 80, 68, 70, 45, 49, 46, 55];
        var attached = await AttachAsync(
            client, transactionId, document, "statement.pdf", "application/pdf");
        var attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;
        const string operation = "GET /api/attachments/{id}";

        using var partialRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/attachments/{attachmentId}");
        partialRequest.Headers.Range = new RangeHeaderValue(0, 3);
        var partial = await client.SendAsync(partialRequest);
        using var outsideRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/attachments/{attachmentId}");
        outsideRequest.Headers.Range = new RangeHeaderValue(100, 200);
        var outside = await client.SendAsync(outsideRequest);

        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("bytes 0-3/8", partial.Content.Headers.ContentRange!.ToString());
        Assert.Equal(document[..4], await partial.Content.ReadAsByteArrayAsync());
        Assert.True(CommittedOpenApiDocument.DocumentsFile(
            operation, 206, partial.Content.Headers.ContentType!.MediaType!));
        Assert.Contains("Content-Range", CommittedOpenApiDocument.Headers(operation, 206));
        Assert.Contains("Content-Disposition", CommittedOpenApiDocument.Headers(operation, 206));
        Assert.NotNull(partial.Content.Headers.ContentDisposition);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, outside.StatusCode);
        Assert.Equal("bytes */8", outside.Content.Headers.ContentRange!.ToString());
        Assert.Empty(await outside.Content.ReadAsByteArrayAsync());
        Assert.Empty(CommittedOpenApiDocument.Content(operation, 416));
        Assert.Equal(["Content-Range"], CommittedOpenApiDocument.Headers(operation, 416));
    }

    [FunctionalFact]
    public async Task GivenForeignDeletedOrMissingAttachment_WhenDownloaded_ThenNotFoundIsReturned()
    {
        var ownerSubject = Guid.NewGuid();
        var otherSubject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        Authorize(owner, ownerSubject, HeimdallRoles.User);
        Authorize(other, otherSubject, HeimdallRoles.User);
        (await owner.GetAsync("/api/me")).EnsureSuccessStatusCode();
        (await other.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(ownerSubject);
        var attached = await AttachAsync(
            owner, transactionId, Pdf(1), "file.pdf", "application/pdf");
        var attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;

        var foreign = await other.GetAsync($"/api/attachments/{attachmentId}");
        await SetAttachmentDeletedAsync(attachmentId, deleted: true);
        var deleted = await owner.GetAsync($"/api/attachments/{attachmentId}");
        var missing = await owner.GetAsync($"/api/attachments/{Guid.NewGuid()}");
        await SetAttachmentDeletedAsync(attachmentId, deleted: false);
        var restored = await owner.GetAsync($"/api/attachments/{attachmentId}");

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains(AttachmentMessages.AttachmentNotFound,
            await foreign.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenMissingStoredObject_WhenDownloaded_ThenNotFoundIsAudited()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        var attached = await AttachAsync(
            client, transactionId, Pdf(1), "file.pdf", "application/pdf");
        var attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;
        await using (var context = CreateContext())
        {
            var attachment = await context.Attachments.SingleAsync(item =>
                item.PublicId == attachmentId);
            File.Delete(Path.Combine(
                storageRoot,
                attachment.StorageKey.Replace('/', Path.DirectorySeparatorChar)));
        }

        var response = await client.GetAsync($"/api/attachments/{attachmentId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(AttachmentMessages.StoredObjectNotFound,
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await using var verification = CreateContext();
        Assert.Contains(await verification.AuditEntries.ToArrayAsync(), entry =>
            entry.Operation == nameof(DownloadAttachmentQuery) &&
            entry.EntityPublicId == attachmentId &&
            entry.Reason == AttachmentMessages.StoredObjectNotFound);
    }

    [FunctionalFact]
    public async Task GivenUnreachableBacking_WhenDownloaded_ThenServiceUnavailableIsIsolated()
    {
        var subject = Guid.NewGuid();
        Guid attachmentId;
        await using (var healthyFactory = CreateFactory())
        {
            using var client = healthyFactory.CreateClient();
            Authorize(client, subject, HeimdallRoles.User);
            (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
            var transactionId = await SeedTransactionAsync(subject);
            var attached = await AttachAsync(
                client, transactionId, Pdf(1), "file.pdf", "application/pdf");
            attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;
        }

        await using var unavailableFactory = CreateFactory(unavailableStorage: true);
        using var unavailable = unavailableFactory.CreateClient();
        Authorize(unavailable, subject, HeimdallRoles.User);
        var response = await unavailable.GetAsync($"/api/attachments/{attachmentId}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await unavailable.GetAsync("/api/me")).StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAnonymousOrAdministrator_WhenAttachmentDownloaded_ThenAccessIsRefused()
    {
        await using var factory = CreateFactory();
        using var anonymous = factory.CreateClient();
        using var administrator = factory.CreateClient();
        Authorize(administrator, Guid.NewGuid(), HeimdallRoles.SystemAdmin);

        var anonymousResponse = await anonymous.GetAsync($"/api/attachments/{Guid.NewGuid()}");
        var administratorResponse = await administrator.GetAsync(
            $"/api/attachments/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, administratorResponse.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenOwnedAttachment_WhenSoftThenHardDeleted_ThenObjectSurvivesOnlySoftDelete()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        var attached = await AttachAsync(
            client, transactionId, Pdf(1, 2, 3), "file.pdf", "application/pdf");
        var attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;
        var objectPath = await AttachmentObjectPathAsync(attachmentId);

        var softDelete = await client.DeleteAsync($"/api/attachments/{attachmentId}");

        Assert.Equal(HttpStatusCode.OK, softDelete.StatusCode);
        Assert.True(File.Exists(objectPath));
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/attachments/{attachmentId}")).StatusCode);
        await using (var context = CreateContext())
        {
            Assert.True((await context.Attachments.SingleAsync(item =>
                item.PublicId == attachmentId)).IsDeleted);
        }

        var hardDelete = await client.DeleteAsync($"/api/attachments/{attachmentId}/hard");

        Assert.Equal(HttpStatusCode.OK, hardDelete.StatusCode);
        Assert.False(File.Exists(objectPath));
        await using var verification = CreateContext();
        Assert.False(await verification.Attachments.AnyAsync(item =>
            item.PublicId == attachmentId));
        Assert.Contains(await verification.AuditEntries.ToArrayAsync(), entry =>
            entry.Operation == "DeleteAttachmentCommand" &&
            entry.EntityPublicId == attachmentId);
        Assert.Contains(await verification.AuditEntries.ToArrayAsync(), entry =>
            entry.Operation == "HardDeleteAttachmentCommand" &&
            entry.EntityPublicId == attachmentId);
    }

    [FunctionalFact]
    public async Task GivenLiveAttachment_WhenHardDeleted_ThenConflictLeavesRowAndObject()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        var attached = await AttachAsync(
            client, transactionId, Pdf(1), "file.pdf", "application/pdf");
        var attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;
        var objectPath = await AttachmentObjectPathAsync(attachmentId);

        var response = await client.DeleteAsync($"/api/attachments/{attachmentId}/hard");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(AttachmentMessages.HardDeleteRequiresSoftDeletion,
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True(File.Exists(objectPath));
        await using var context = CreateContext();
        Assert.True(await context.Attachments.AnyAsync(item => item.PublicId == attachmentId));
        Assert.Contains(await context.AuditEntries.ToArrayAsync(), entry =>
            entry.Operation == "HardDeleteAttachmentCommand" &&
            entry.EntityPublicId == attachmentId &&
            entry.Reason == AttachmentMessages.HardDeleteRequiresSoftDeletion);
    }

    [FunctionalFact]
    public async Task GivenObjectDeleteFailure_WhenHardDeleted_ThenRowIsRemovedAndObjectIsOrphaned()
    {
        var subject = Guid.NewGuid();
        Guid attachmentId;
        string objectPath;
        await using (var healthyFactory = CreateFactory())
        {
            using var client = healthyFactory.CreateClient();
            Authorize(client, subject, HeimdallRoles.User);
            (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
            var transactionId = await SeedTransactionAsync(subject);
            var attached = await AttachAsync(
                client, transactionId, Pdf(1), "file.pdf", "application/pdf");
            attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;
            objectPath = await AttachmentObjectPathAsync(attachmentId);
            (await client.DeleteAsync($"/api/attachments/{attachmentId}"))
                .EnsureSuccessStatusCode();
        }

        await using var failingFactory = CreateFactory(deleteFailure: true);
        using var failing = failingFactory.CreateClient();
        Authorize(failing, subject, HeimdallRoles.User);
        var response = await failing.DeleteAsync($"/api/attachments/{attachmentId}/hard");

        // Objects are deleted only after the database commit, so a storage failure leaves an
        // orphaned object behind instead of a record pointing at a deleted file.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(File.Exists(objectPath));
        await using var context = CreateContext();
        Assert.False(await context.Attachments.AnyAsync(item => item.PublicId == attachmentId));
    }

    [FunctionalFact]
    public async Task GivenTransactionLifecycle_WhenChanged_ThenAttachmentCascadesWithItsObject()
    {
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        var attached = await AttachAsync(
            client, transactionId, Pdf(1), "file.pdf", "application/pdf");
        var attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;
        var objectPath = await AttachmentObjectPathAsync(attachmentId);

        (await client.DeleteAsync($"/api/transactions/{transactionId}"))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/attachments/{attachmentId}")).StatusCode);
        Assert.True(File.Exists(objectPath));
        (await client.PostAsync($"/api/transactions/{transactionId}/restore", null))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK,
            (await client.GetAsync($"/api/attachments/{attachmentId}")).StatusCode);
        (await client.DeleteAsync($"/api/transactions/{transactionId}"))
            .EnsureSuccessStatusCode();

        (await client.DeleteAsync($"/api/transactions/{transactionId}/hard"))
            .EnsureSuccessStatusCode();

        Assert.False(File.Exists(objectPath));
        await using var context = CreateContext();
        Assert.False(await context.Attachments.AnyAsync(item => item.PublicId == attachmentId));
    }

    [FunctionalFact]
    public async Task GivenAttachmentObjectDeleteFailure_WhenTransactionHardDeleted_ThenRowsAreRemovedAndObjectIsOrphaned()
    {
        var subject = Guid.NewGuid();
        Guid transactionId;
        Guid attachmentId;
        string objectPath;
        await using (var healthyFactory = CreateFactory())
        {
            using var client = healthyFactory.CreateClient();
            Authorize(client, subject, HeimdallRoles.User);
            (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
            transactionId = await SeedTransactionAsync(subject);
            var attached = await AttachAsync(
                client, transactionId, Pdf(1), "file.pdf", "application/pdf");
            attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;
            objectPath = await AttachmentObjectPathAsync(attachmentId);
            (await client.DeleteAsync($"/api/transactions/{transactionId}"))
                .EnsureSuccessStatusCode();
        }

        await using var failingFactory = CreateFactory(deleteFailure: true);
        using var failing = failingFactory.CreateClient();
        Authorize(failing, subject, HeimdallRoles.User);
        var response = await failing.DeleteAsync($"/api/transactions/{transactionId}/hard");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(File.Exists(objectPath));
        await using var context = CreateContext();
        Assert.False(await context.FinancialTransactions.AnyAsync(item =>
            item.PublicId == transactionId));
        Assert.False(await context.Attachments.AnyAsync(item => item.PublicId == attachmentId));
    }

    [FunctionalFact]
    public async Task GivenForeignOrUnauthenticatedActor_WhenAttachmentDeleted_ThenAccessIsRefused()
    {
        var ownerSubject = Guid.NewGuid();
        var otherSubject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        using var administrator = factory.CreateClient();
        Authorize(owner, ownerSubject, HeimdallRoles.User);
        Authorize(other, otherSubject, HeimdallRoles.User);
        Authorize(administrator, Guid.NewGuid(), HeimdallRoles.SystemAdmin);
        (await owner.GetAsync("/api/me")).EnsureSuccessStatusCode();
        (await other.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(ownerSubject);
        var attached = await AttachAsync(
            owner, transactionId, Pdf(1), "file.pdf", "application/pdf");
        var attachmentId = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!.Id;

        var foreign = await other.DeleteAsync($"/api/attachments/{attachmentId}");
        var unauthenticated = await anonymous.DeleteAsync($"/api/attachments/{attachmentId}");
        var forbidden = await administrator.DeleteAsync($"/api/attachments/{attachmentId}");

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        await using var context = CreateContext();
        Assert.False((await context.Attachments.SingleAsync(item =>
            item.PublicId == attachmentId)).IsDeleted);
    }

    public async ValueTask InitializeAsync() => await database.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await database.DisposeAsync();
        if (Directory.Exists(storageRoot))
        {
            Directory.Delete(storageRoot, recursive: true);
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        int maximumBytes = 10 * 1024 * 1024,
        bool unavailableStorage = false,
        bool deleteFailure = false)
    {
        foreach (var setting in ValidSettings(maximumBytes))
        {
            Environment.SetEnvironmentVariable(setting.Key, setting.Value);
        }

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Development);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<AppDbContext>();
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options =>
                    options.UseNpgsql(database.GetConnectionString()));
                if (unavailableStorage)
                {
                    services.RemoveAll<IAttachmentStore>();
                    services.AddSingleton<IAttachmentStore>(new UnavailableAttachmentStore());
                }
                else if (deleteFailure)
                {
                    services.RemoveAll<IAttachmentStore>();
                    services.AddSingleton<IAttachmentStore>(
                        new FailingDeleteAttachmentStore(storageRoot));
                }
            });
        });
    }

    private async Task<Guid> SeedTransactionAsync(Guid subject, bool deleted = false)
    {
        await using var context = CreateContext();
        var user = await context.UserProfiles.SingleAsync(item =>
            item.ExternalSubject == subject.ToString("D"));
        var currency = await context.Currencies.SingleAsync(item => item.Code == "BRL");
        var account = new FinancialAccount(
            user, $"Account {Guid.NewGuid():N}", null, FinancialAccountType.Checking,
            currency, 0m, DateTimeOffset.UtcNow);
        var category = new Category(user, $"Category {Guid.NewGuid():N}", DateTimeOffset.UtcNow);
        var transaction = new FinancialTransaction(
            user, account, category, TransactionDirection.Expense, 10m,
            DateOnly.FromDateTime(DateTime.UtcNow), DateTimeOffset.UtcNow);
        if (deleted)
        {
            transaction.SoftDelete(DateTimeOffset.UtcNow);
        }

        context.AddRange(account, category, transaction);
        await context.SaveChangesAsync();

        return transaction.PublicId;
    }

    private async Task SetAttachmentDeletedAsync(Guid attachmentId, bool deleted)
    {
        await using var context = CreateContext();
        var attachment = await context.Attachments.SingleAsync(item => item.PublicId == attachmentId);
        if (deleted)
        {
            attachment.SoftDelete(DateTimeOffset.UtcNow);
        }
        else
        {
            attachment.Restore(DateTimeOffset.UtcNow);
        }

        await context.SaveChangesAsync();
    }

    private AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.GetConnectionString())
            .Options;

        return new AppDbContext(
            options,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            DatabaseDiagnosticsOptions.Disabled);
    }

    private async Task<string> AttachmentObjectPathAsync(Guid attachmentId)
    {
        await using var context = CreateContext();
        var attachment = await context.Attachments.SingleAsync(item =>
            item.PublicId == attachmentId);

        return Path.Combine(
            storageRoot,
            attachment.StorageKey.Replace('/', Path.DirectorySeparatorChar));
    }

    [FunctionalFact]
    public async Task GivenAttachmentUploadedEarlier_WhenListed_ThenItIsFoundAndItsIdStillServesDownloadAndDelete()
    {
        // Given
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        byte[] document = [37, 80, 68, 70, 45, 49, 46, 55];
        var attached = await AttachAsync(
            client,
            transactionId,
            document,
            "receipt.pdf",
            "application/pdf");
        attached.EnsureSuccessStatusCode();
        var uploaded = (await attached.Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!;

        // When — a later request, holding nothing but the transaction id
        var page = await client.GetFromJsonAsync<AttachmentPage>(
            $"/api/transactions/{transactionId}/attachments");
        var listed = Assert.Single(page!.Data);
        var download = await client.GetAsync($"/api/attachments/{listed.Id}");
        var delete = await client.DeleteAsync($"/api/attachments/{listed.Id}");

        // Then
        Assert.Equal(uploaded.Id, listed.Id);
        Assert.Equal(transactionId, listed.TransactionId);
        Assert.Equal("receipt.pdf", listed.FileName);
        Assert.Equal("application/pdf", listed.ContentType);
        Assert.Equal(document.Length, listed.SizeInBytes);
        Assert.False(listed.IsDeleted);
        Assert.Equal(1, page.TotalItems);
        Assert.Contains(AttachmentMessages.ListedSuccessfully, page.Messages);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(document, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);

        await using var context = CreateContext();
        Assert.True((await context.Attachments.SingleAsync(item => item.PublicId == listed.Id))
            .IsDeleted);
    }

    [FunctionalFact]
    public async Task GivenSoftDeletedAttachment_WhenListed_ThenExplicitInclusionControlsVisibility()
    {
        // Given
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        var live = (await (await AttachAsync(
            client, transactionId, Pdf(1, 2), "live.pdf", "application/pdf"))
            .Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!;
        var archived = (await (await AttachAsync(
            client, transactionId, Pdf(3, 4), "archived.pdf", "application/pdf"))
            .Content.ReadFromJsonAsync<AttachmentEnvelope>())!.Data!;
        (await client.DeleteAsync($"/api/attachments/{archived.Id}")).EnsureSuccessStatusCode();

        // When
        var hidden = await client.GetFromJsonAsync<AttachmentPage>(
            $"/api/transactions/{transactionId}/attachments");
        var included = await client.GetFromJsonAsync<AttachmentPage>(
            $"/api/transactions/{transactionId}/attachments?IncludeDeleted=true");

        // Then
        Assert.Equal(live.Id, Assert.Single(hidden!.Data).Id);
        Assert.Equal(2, included!.TotalItems);
        Assert.True(included.Data.Single(item => item.Id == archived.Id).IsDeleted);
        Assert.False(included.Data.Single(item => item.Id == live.Id).IsDeleted);

        // The stored object survives a soft delete (FR-AT-09), so the row is still usable.
        await using var context = CreateContext();
        var stored = await context.Attachments.SingleAsync(item => item.PublicId == archived.Id);
        Assert.True(stored.IsDeleted);
        Assert.True(File.Exists(Path.Combine(
            storageRoot,
            stored.StorageKey.Replace('/', Path.DirectorySeparatorChar))));
    }

    [FunctionalFact]
    public async Task GivenForeignOrMissingTransaction_WhenAttachmentsListed_ThenNotFoundIsIndistinguishable()
    {
        // Given
        var ownerSubject = Guid.NewGuid();
        var otherSubject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        Authorize(owner, ownerSubject, HeimdallRoles.User);
        Authorize(other, otherSubject, HeimdallRoles.User);
        (await owner.GetAsync("/api/me")).EnsureSuccessStatusCode();
        (await other.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(ownerSubject);
        (await AttachAsync(owner, transactionId, Pdf(1), "private.pdf", "application/pdf"))
            .EnsureSuccessStatusCode();

        // When
        var foreign = await other.GetAsync($"/api/transactions/{transactionId}/attachments");
        var missing = await other.GetAsync($"/api/transactions/{Guid.NewGuid()}/attachments");
        var foreignBody = await foreign.Content.ReadAsStringAsync();
        var missingBody = await missing.Content.ReadAsStringAsync();

        // Then — the two answers differ in nothing but the envelope's own timestamp,
        // which every response carries, so a caller cannot tell a transaction that is
        // not theirs from one that does not exist.
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(WithoutTimestamp(foreignBody), WithoutTimestamp(missingBody));
        Assert.Contains(
            AttachmentMessages.TransactionNotFound,
            foreignBody,
            StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenTransactionWithNoAttachments_WhenListed_ThenAnEmptyPageIsReturned()
    {
        // Given
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);

        // When
        var response = await client.GetAsync($"/api/transactions/{transactionId}/attachments");
        var page = await response.Content.ReadFromJsonAsync<AttachmentPage>();

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(page!.Data);
        Assert.Equal(0, page.TotalItems);
    }

    [FunctionalFact]
    public async Task GivenAnonymousOrAdministrator_WhenAttachmentsListed_ThenAccessIsRefused()
    {
        // Given
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var owner = factory.CreateClient();
        Authorize(owner, subject, HeimdallRoles.User);
        (await owner.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);
        using var anonymous = factory.CreateClient();
        using var administrator = factory.CreateClient();
        Authorize(administrator, Guid.NewGuid(), HeimdallRoles.SystemAdmin);

        // When
        var anonymousResponse = await anonymous.GetAsync(
            $"/api/transactions/{transactionId}/attachments");
        var administratorResponse = await administrator.GetAsync(
            $"/api/transactions/{transactionId}/attachments");

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, administratorResponse.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenUnsupportedFilter_WhenAttachmentsListed_ThenBadRequestNamesTheField()
    {
        // Given
        var subject = Guid.NewGuid();
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        var transactionId = await SeedTransactionAsync(subject);

        // When
        var response = await client.GetAsync(
            $"/api/transactions/{transactionId}/attachments?FileName=receipt.pdf");
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(
            QueryParameterMessages.Unsupported("FileName"),
            body,
            StringComparison.Ordinal);
    }

    private static string WithoutTimestamp(string body) =>
        Regex.Replace(body, "\"timestamp\":\"[^\"]*\"", "\"timestamp\":\"\"");

    // Uploads are sniffed against their declared type, so fixtures carry the PDF signature.
    private static byte[] Pdf(params byte[] tail) => [.. "%PDF-"u8, .. tail];

    private static async Task<HttpResponseMessage> AttachAsync(
        HttpClient client,
        Guid transactionId,
        byte[] document,
        string fileName,
        string contentType)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(document);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "File", fileName);

        return await client.PostAsync($"/api/transactions/{transactionId}/attachments", form);
    }

    private static void Authorize(HttpClient client, Guid subject, HeimdallRoles role)
    {
        var identity = new FortunaIdentity(subject, (int)role, TestHeimdallKeySet.ScopeId, [])
        {
            DisplayName = "Attachment Owner"
        };
        var configuration = new JwtConfiguration(
            3600,
            Issuer,
            Audience,
            string.Empty,
            new FortunaIdentityMapper().ToClaims(identity));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TestHeimdallKeySet.Sign(configuration));
    }

    private Dictionary<string, string?> ValidSettings(int maximumBytes) => new()
    {
        ["FORTUNA_DATA_CONNECTIONSTRING"] = TestDatabase.Unreachable,
        ["FORTUNA_DATA_DATABASETYPE"] = "PostgreSql",
        ["FORTUNA_STORAGE_PROVIDER"] = "Filesystem",
        ["FORTUNA_STORAGE_PATH"] = storageRoot,
        ["FORTUNA_UPLOAD_MAX_BYTES"] = maximumBytes.ToString(),
        ["FORTUNA_UPLOAD_ALLOWED_CONTENT_TYPES"] = "application/pdf,image/png",
        ["FORTUNA_LOG_DIRECTORY"] = Path.Combine(Path.GetTempPath(), "fortuna-api-test-logs"),
        ["FORTUNA_JOB_QUEUE_CAPACITY"] = "32",
        ["FORTUNA_AUTH_TOKEN_ISSUER"] = Issuer,
        ["FORTUNA_AUTH_TOKEN_AUDIENCE"] = Audience,
        ["FORTUNA_AUTH_TOKEN_EXPIRATION_IN_SECONDS"] = "3600",
        ["FORTUNA_DEFAULT_DISPLAY_CURRENCY"] = "BRL",
        ["FORTUNA_LOCALE"] = "pt-BR",
        ["FORTUNA_LOCAL_AUTH_ENABLED"] = "false",
        ["FORTUNA_LOCAL_AUTH_RECOVERY_CODE_COUNT"] = "10"
    };

    private sealed class UnavailableAttachmentStore : IAttachmentStore
    {
        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task WriteAsync(string key, Stream content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FailingDeleteAttachmentStore(string root) : IAttachmentStore
    {
        private readonly ArturRios.Fortuna.Integration.Storage.FilesystemAttachmentStore inner =
            new(root);

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) =>
            inner.IsHealthyAsync(cancellationToken);
        public Task WriteAsync(string key, Stream content, CancellationToken cancellationToken) =>
            inner.WriteAsync(key, content, cancellationToken);
        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            inner.OpenReadAsync(key, cancellationToken);
        public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
            throw new IOException("delete unavailable");

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken) =>
            throw new IOException("delete unavailable");
    }

    private sealed record AttachmentEnvelope(AttachmentData? Data);
    private sealed record AttachmentData(
        Guid Id,
        Guid TransactionId,
        string FileName,
        string ContentType,
        long SizeInBytes);
    private sealed record AttachmentPage(
        IReadOnlyList<AttachmentListData> Data,
        IReadOnlyCollection<string> Messages,
        int PageNumber,
        int PageSize,
        int TotalItems,
        int TotalPages);
    private sealed record AttachmentListData(
        Guid Id,
        Guid TransactionId,
        string FileName,
        string ContentType,
        long SizeInBytes,
        bool IsDeleted,
        DateTimeOffset CreatedAt);
}
