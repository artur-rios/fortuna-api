using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Data.Tests.Exports;

/// <summary>
///     Restores the committed API fixture (written from <see cref="ArchiveFixtureSeed" />) into another user, on a
///     PostgreSQL database of its own. The fixture's owner is not on that database: public identifiers are unique
///     across every account of an instance (see the task report).
/// </summary>
public sealed class PersonalDataArchiveRestorerTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = ArchiveFixtureSeed.FixedNow.AddDays(30);

    private readonly PostgresTestDatabase database = new();
    private readonly RecordingAttachmentStore objects = new();
    private Guid userPublicId;
    private long userId;

    public async ValueTask InitializeAsync()
    {
        await database.StartAsync();
        await using var context = CreateContext();
        var brl = new Currency("BRL", "Brazilian Real", 2);
        var usd = new Currency("USD", "US Dollar", 2);
        var user = new UserProfile(Guid.NewGuid(), "Restoring Owner", usd, Now.AddDays(-1));
        context.AddRange(brl, usd, user);
        await context.SaveChangesAsync();
        userPublicId = user.PublicId;
        userId = user.Id;
    }

    public async ValueTask DisposeAsync() => await database.DisposeAsync();

    [FunctionalFact]
    public async Task GivenApiFixture_WhenRestoredIntoEmptyAccount_ThenArchivingAgainMatches()
    {
        var fixture = await FixtureAsync();

        var result = await RestoreAsync(fixture, ArchiveImportMode.Empty);

        Assert.True(result.Succeeded, result.Reason);
        Assert.Equal(18, result.Counts["transactions"]);
        Assert.Equal(3, result.Counts["attachments"]);
        Assert.Equal(4, result.Counts["imported-records"]);
        Assert.Equal(1, result.Counts["profile"]);
        var differences = ArchiveComparer.Compare(fixture, await ArchiveAsync());
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    [FunctionalFact]
    public async Task GivenLiveTransactionOnDeletedCategory_WhenRestored_ThenBothRestored()
    {
        var result = await RestoreAsync(await FixtureAsync(), ArchiveImportMode.Empty);

        Assert.True(result.Succeeded, result.Reason);
        await using var context = CreateContext();
        var category = await context.Categories.SingleAsync(item => item.PublicId == ArchiveFixtureSeed.Id(2, 4));
        var transaction = await context.FinancialTransactions
            .SingleAsync(item => item.PublicId == ArchiveFixtureSeed.Id(11, 4));
        Assert.True(category.IsDeleted);
        Assert.Equal(ArchiveFixtureSeed.Id(90, 2), category.DeletionCascadeId);
        Assert.False(transaction.IsDeleted);
        Assert.Equal(category.Id, transaction.CategoryId);
        Assert.Equal(userId, transaction.UserId);
        Assert.Equal(userId, category.UserId);
    }

    [FunctionalFact]
    public async Task GivenTwoReceiptsSameName_WhenRestored_ThenBothFilesStored()
    {
        var result = await RestoreAsync(await FixtureAsync(), ArchiveImportMode.Empty);

        Assert.True(result.Succeeded, result.Reason);
        await using var context = CreateContext();
        var receipts = await context.Attachments
            .Where(item => item.FileName == ArchiveFixtureSeed.ReceiptName)
            .OrderBy(item => item.PublicId)
            .ToListAsync();
        Assert.Equal([ArchiveFixtureSeed.Id(19, 1), ArchiveFixtureSeed.Id(19, 2)], receipts.Select(item => item.PublicId));
        Assert.NotEqual(receipts[0].StorageKey, receipts[1].StorageKey);
        Assert.Equal("receipt one", await ReadObjectAsync(receipts[0].StorageKey));
        Assert.Equal("receipt two!", await ReadObjectAsync(receipts[1].StorageKey));
        Assert.Equal(3, objects.Keys.Count);
    }

    [FunctionalFact]
    public async Task GivenDanglingReference_WhenRestored_ThenRefusedAndNothingWritten()
    {
        var unknown = Guid.Parse("0000000b-dead-4000-8000-000000000001");
        var archive = Mutate(await FixtureAsync(), "data/transactions.json",
            records => Record(records, ArchiveFixtureSeed.Id(11, 1))["categoryId"] = unknown.ToString());

        var result = await RestoreAsync(archive, ArchiveImportMode.Empty);

        Assert.False(result.Succeeded);
        Assert.Equal(
            string.Format(ArchiveImportMessages.ReferenceUnknown, "transactions", ArchiveFixtureSeed.Id(11, 1),
                "categories", unknown, "categoryId"),
            result.Reason);
        await AssertNothingWrittenAsync();
    }

    [FunctionalFact]
    public async Task GivenUnknownCurrency_WhenRestored_ThenRefused()
    {
        var archive = Mutate(await FixtureAsync(), "data/financial-accounts.json",
            records => Record(records, ArchiveFixtureSeed.Id(5, 2))["currencyCode"] = "XYZ");

        var result = await RestoreAsync(archive, ArchiveImportMode.Empty);

        Assert.False(result.Succeeded);
        Assert.Equal(
            string.Format(ArchiveImportMessages.CurrencyUnknown, "financial-accounts", ArchiveFixtureSeed.Id(5, 2),
                "XYZ", "currencyCode"),
            result.Reason);
        await AssertNothingWrittenAsync();
    }

    [FunctionalFact]
    public async Task GivenFailureMidway_WhenRestored_ThenNoRowsAndNoFilesRemain()
    {
        var store = new FailingOnSecondWriteStore(objects);

        var result = await RestoreAsync(await FixtureAsync(), ArchiveImportMode.Empty, store);

        Assert.False(result.Succeeded);
        Assert.StartsWith("attachments: ", result.Reason, StringComparison.Ordinal);
        Assert.Equal(2, store.Writes);
        Assert.NotEmpty(objects.Deleted);
        Assert.Empty(objects.Keys);
        await AssertNothingWrittenAsync();
    }

    [FunctionalFact]
    public async Task GivenEmptyModeAndExistingRecord_WhenRestored_ThenRefusedAccountNotEmpty()
    {
        await AddTagAsync("kept");

        var result = await RestoreAsync(await FixtureAsync(), ArchiveImportMode.Empty);

        Assert.False(result.Succeeded);
        Assert.Equal(ArchiveImportMessages.AccountNotEmpty, result.Reason);
        await using var context = CreateContext();
        Assert.Equal("kept", (await context.Tags.SingleAsync()).Name);
        Assert.False(await context.FinancialTransactions.AnyAsync());
        Assert.Empty(objects.Keys);
    }

    [FunctionalFact]
    public async Task GivenReplaceTwice_WhenRestored_ThenSameAccount()
    {
        var fixture = await FixtureAsync();
        await AddTagAsync("replaced");

        var first = await RestoreAsync(fixture, ArchiveImportMode.Replace);
        var firstKeys = objects.Keys.ToArray();
        var firstArchive = await ArchiveAsync();
        var second = await RestoreAsync(fixture, ArchiveImportMode.Replace);
        var secondArchive = await ArchiveAsync();

        Assert.True(first.Succeeded, first.Reason);
        Assert.True(second.Succeeded, second.Reason);
        Assert.Empty(ArchiveComparer.Compare(firstArchive, secondArchive));
        var differences = ArchiveComparer.Compare(fixture, secondArchive);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
        await using var context = CreateContext();
        Assert.False(await context.Tags.AnyAsync(item => item.Name == "replaced"));
        Assert.Equal(3, objects.Keys.Count);
        Assert.All(firstKeys, key => Assert.Contains(key, objects.Deleted));
    }

    [FunctionalFact]
    public async Task GivenArchiveWithConnectionsAndAudit_WhenRestored_ThenNeitherRestored()
    {
        var fixture = await FixtureAsync();
        Assert.NotEmpty(Part(fixture, "data/connections.json"));
        Assert.NotEmpty(Part(fixture, "data/audit-entries.json"));
        Assert.Contains(Part(fixture, "data/import-jobs.json"), job => job!["connectionId"] is not null);

        var result = await RestoreAsync(fixture, ArchiveImportMode.Empty);

        Assert.True(result.Succeeded, result.Reason);
        Assert.False(result.Counts.ContainsKey("connections"));
        Assert.False(result.Counts.ContainsKey("audit-entries"));
        await using var context = CreateContext();
        Assert.False(await context.Connections.AnyAsync());
        Assert.False(await context.ConnectionResources.AnyAsync());
        Assert.False(await context.AuditEntries.AnyAsync());
        Assert.False(await context.AuditSubjects.AnyAsync());
        Assert.Equal(2, await context.ImportJobs.CountAsync());
        Assert.All(await context.ImportJobs.ToListAsync(), job => Assert.Null(job.ConnectionId));
    }

    [FunctionalFact]
    public async Task GivenFieldTheApiDoesNotHave_WhenRestored_ThenRefusedAndNothingWritten()
    {
        var archive = Mutate(await FixtureAsync(), "data/tags.json",
            records => Record(records, ArchiveFixtureSeed.Id(3, 1))["colour"] = "teal");

        var result = await RestoreAsync(archive, ArchiveImportMode.Empty);

        Assert.False(result.Succeeded);
        Assert.Equal(
            string.Format(ArchiveImportMessages.FieldUnknown, "tags", ArchiveFixtureSeed.Id(3, 1), "colour"),
            result.Reason);
        await AssertNothingWrittenAsync();
    }

    [FunctionalFact]
    public async Task GivenLinkToImportedRecordTheArchiveDoesNotHold_WhenRestored_ThenRefused()
    {
        var archive = Mutate(await FixtureAsync(), "data/transactions.json",
            records => Record(records, ArchiveFixtureSeed.Id(11, 2))["importedRecordId"] = 999);

        var result = await RestoreAsync(archive, ArchiveImportMode.Empty);

        Assert.False(result.Succeeded);
        Assert.Equal(
            string.Format(ArchiveImportMessages.ReferenceUnknown, "transactions", ArchiveFixtureSeed.Id(11, 2),
                "imported-records", 999, "importedRecordId"),
            result.Reason);
        await AssertNothingWrittenAsync();
    }

    [FunctionalFact]
    public async Task GivenImportedRecordIds_WhenRestored_ThenNewKeysAndTheLinksFollow()
    {
        var archive = Mutate(await FixtureAsync(), "data/imported-records.json", records =>
        {
            foreach (var record in records.OfType<JsonObject>())
            {
                record["id"] = record["id"]!.GetValue<long>() + 1000;
            }
        });
        archive = Mutate(archive, "data/transactions.json", records =>
        {
            foreach (var record in records.OfType<JsonObject>().Where(item => item["importedRecordId"] is not null))
            {
                record["importedRecordId"] = record["importedRecordId"]!.GetValue<long>() + 1000;
            }
        });

        var result = await RestoreAsync(archive, ArchiveImportMode.Empty);

        Assert.True(result.Succeeded, result.Reason);
        await using var context = CreateContext();
        var market = await context.FinancialTransactions
            .Include(item => item.ImportedRecord)
            .SingleAsync(item => item.PublicId == ArchiveFixtureSeed.Id(11, 1));
        Assert.Equal("excel-row-1", market.ImportedRecord!.ExternalId);
        Assert.True(await context.ImportedRecords.AllAsync(item => item.Id < 1000));
        Assert.Empty(ArchiveComparer.Compare(await FixtureAsync(), await ArchiveAsync()));
    }

    [FunctionalFact]
    public async Task GivenAttachmentListedMissing_WhenRestored_ThenRestoredWithoutFile()
    {
        var lease = ArchiveFixtureSeed.Id(19, 3);
        var path = $"attachments/{lease:N}/lease.txt";
        var archive = Rewrite(await FixtureAsync(), files =>
        {
            files.Remove(path);
            var manifest = JsonNode.Parse(files["manifest.json"])!.AsObject();
            manifest["attachments"] = new JsonArray(manifest["attachments"]!.AsArray()
                .Where(item => item!.GetValue<string>() != path)
                .Select(item => item!.DeepClone())
                .ToArray());
            manifest["missingAttachments"] = new JsonArray(lease.ToString());
            files["manifest.json"] = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        });
        archive = Mutate(archive, "data/attachments.json", records => Record(records, lease)["archivePath"] = null);

        var result = await RestoreAsync(archive, ArchiveImportMode.Empty);

        Assert.True(result.Succeeded, result.Reason);
        Assert.Equal(3, result.Counts["attachments"]);
        Assert.Equal(2, objects.Keys.Count);
        var differences = ArchiveComparer.Compare(archive, await ArchiveAsync());
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    [FunctionalFact]
    public async Task GivenAttachmentSizeThatDisagreesWithItsFile_WhenRestored_ThenRefused()
    {
        var archive = Mutate(await FixtureAsync(), "data/attachments.json",
            records => Record(records, ArchiveFixtureSeed.Id(19, 2))["sizeInBytes"] = 13);

        var result = await RestoreAsync(archive, ArchiveImportMode.Empty);

        Assert.False(result.Succeeded);
        Assert.Equal(
            string.Format(ArchiveImportMessages.AttachmentSizeMismatch,
                $"attachments/{ArchiveFixtureSeed.Id(19, 2):N}/receipt.pdf", 12, 13),
            result.Reason);
        await AssertNothingWrittenAsync();
    }

    [FunctionalFact]
    public async Task GivenChildCategoryBeforeItsParentAndARootOfTheSameName_WhenRestored_ThenTheTreeIsKept()
    {
        var root = Guid.Parse("00000002-0000-4000-8000-000000000099");
        var archive = Mutate(await FixtureAsync(), "data/categories.json", records =>
        {
            var reversed = records.Reverse().Select(item => item!.DeepClone()).ToArray();
            records.Clear();
            foreach (var record in reversed)
            {
                records.Add(record);
            }

            var sibling = Record(records, ArchiveFixtureSeed.Id(2, 1)).DeepClone().AsObject();
            sibling["publicId"] = root.ToString();
            sibling["name"] = "Rent";
            sibling["normalizedName"] = "RENT";
            records.Insert(0, sibling);
        });

        var result = await RestoreAsync(archive, ArchiveImportMode.Empty);

        Assert.True(result.Succeeded, result.Reason);
        await using var context = CreateContext();
        var rent = await context.Categories.Include(item => item.Parent)
            .SingleAsync(item => item.PublicId == ArchiveFixtureSeed.Id(2, 5));
        Assert.Equal(ArchiveFixtureSeed.Id(2, 1), rent.Parent!.PublicId);
        Assert.Null((await context.Categories.SingleAsync(item => item.PublicId == root)).ParentId);
    }

    private async Task<ArchiveRestoreResult> RestoreAsync(
        byte[] archive,
        ArchiveImportMode mode,
        IAttachmentStore? store = null)
    {
        await using var context = CreateContext();
        var restorer = new EfPersonalDataArchiveRestorer(
            context,
            store ?? objects,
            new FixedTimeProvider(Now),
            NullLogger<EfPersonalDataArchiveRestorer>.Instance);

        return await restorer.RestoreAsync(userId, new MemoryStream(archive), mode, CancellationToken.None);
    }

    private async Task<byte[]> ArchiveAsync()
    {
        await using var context = CreateContext();
        var result = await new EfPersonalDataArchiveBuilder(context, objects).BuildAsync(
            userPublicId,
            ArchiveFixtureSeed.FixedNow,
            ArchiveFixtureSeed.FixedNow.AddHours(24),
            CancellationToken.None);
        Assert.Equal(PersonalDataArchiveOutcome.Built, result.Outcome);

        return result.Archive!.Content;
    }

    private async Task AddTagAsync(string name)
    {
        await using var context = CreateContext();
        var user = await context.UserProfiles.SingleAsync(item => item.Id == userId);
        context.Add(new Tag(user, name, Now.AddDays(-1)));
        await context.SaveChangesAsync();
    }

    private async Task AssertNothingWrittenAsync()
    {
        await using var context = CreateContext();
        Assert.False(await context.Categories.AnyAsync());
        Assert.False(await context.Tags.AnyAsync());
        Assert.False(await context.Counterparties.AnyAsync());
        Assert.False(await context.FinancialAccounts.AnyAsync());
        Assert.False(await context.CreditCards.AnyAsync());
        Assert.False(await context.CreditCardStatements.AnyAsync());
        Assert.False(await context.Investments.AnyAsync());
        Assert.False(await context.InvestmentMovements.AnyAsync());
        Assert.False(await context.InvestmentValuations.AnyAsync());
        Assert.False(await context.ImportJobs.AnyAsync());
        Assert.False(await context.ImportedRecords.AnyAsync());
        Assert.False(await context.InstallmentPlans.AnyAsync());
        Assert.False(await context.RecurringTransactions.AnyAsync());
        Assert.False(await context.FinancialTransactions.AnyAsync());
        Assert.False(await context.Transfers.AnyAsync());
        Assert.False(await context.Budgets.AnyAsync());
        Assert.False(await context.Goals.AnyAsync());
        Assert.False(await context.Attachments.AnyAsync());
        var profile = await context.UserProfiles.Include(item => item.DisplayCurrency).SingleAsync();
        Assert.Equal("Restoring Owner", profile.DisplayName);
        Assert.Equal("USD", profile.DisplayCurrency.Code);
        Assert.Empty(objects.Keys);
    }

    private async Task<string> ReadObjectAsync(string key)
    {
        var read = await objects.OpenReadAsync(key, CancellationToken.None);
        Assert.True(read.IsFound);
        using var reader = new StreamReader(read.Content);

        return await reader.ReadToEndAsync();
    }

    private static Task<byte[]> FixtureAsync() => File.ReadAllBytesAsync(ApiArchiveFixtureTests.FixturePath());

    private static JsonArray Part(byte[] archive, string path)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        using var stream = zip.GetEntry(path)!.Open();

        return JsonNode.Parse(stream)!["records"]!.AsArray();
    }

    private static JsonObject Record(JsonArray records, Guid publicId) =>
        records.OfType<JsonObject>().Single(item => item["publicId"]?.GetValue<string>() == publicId.ToString());

    private static byte[] Mutate(byte[] archive, string path, Action<JsonArray> change) =>
        Rewrite(archive, files =>
        {
            var document = JsonNode.Parse(files[path])!.AsObject();
            change(document["records"]!.AsArray());
            files[path] = Encoding.UTF8.GetBytes(document.ToJsonString());
        });

    private static byte[] Rewrite(byte[] archive, Action<Dictionary<string, byte[]>> change)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using (var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                files[entry.FullName] = buffer.ToArray();
            }
        }

        change(files);
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(content);
            }
        }

        return output.ToArray();
    }

    private AppDbContext CreateContext()
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseProvider.Configure(builder, DatabaseProvider.PostgreSql, database.GetConnectionString());

        return new AppDbContext(builder.Options, NullLoggerFactory.Instance, DatabaseDiagnosticsOptions.Disabled);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>A store that accepts the first file and fails on the second, as a full volume would.</summary>
    private sealed class FailingOnSecondWriteStore(RecordingAttachmentStore inner) : IAttachmentStore
    {
        public int Writes { get; private set; }

        public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
        {
            if (++Writes == 2)
            {
                throw new IOException("Injected storage failure.");
            }

            await inner.WriteAsync(key, content, cancellationToken);
        }

        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            inner.OpenReadAsync(key, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
            inner.DeleteAsync(key, cancellationToken);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }
}

/// <summary>The same restore on SQLite, the provider a self-hosted instance may run.</summary>
public sealed class SqlitePersonalDataArchiveRestorerTests
{
    [FunctionalFact]
    public async Task GivenApiFixture_WhenRestoredIntoEmptyAccountOnSqlite_ThenArchivingAgainMatches()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var objects = new RecordingAttachmentStore();
        var fixture = await File.ReadAllBytesAsync(ApiArchiveFixtureTests.FixturePath());
        UserProfile user;
        await using (var context = database.CreateContext())
        {
            var brl = new Currency("BRL", "Brazilian Real", 2);
            var usd = new Currency("USD", "US Dollar", 2);
            user = new UserProfile(Guid.NewGuid(), "Restoring Owner", usd, ArchiveFixtureSeed.FixedNow);
            context.AddRange(brl, usd, user);
            await context.SaveChangesAsync();
        }

        ArchiveRestoreResult result;
        await using (var context = database.CreateContext())
        {
            result = await new EfPersonalDataArchiveRestorer(
                    context,
                    objects,
                    TimeProvider.System,
                    NullLogger<EfPersonalDataArchiveRestorer>.Instance)
                .RestoreAsync(user.Id, new MemoryStream(fixture), ArchiveImportMode.Empty, CancellationToken.None);
        }

        Assert.True(result.Succeeded, result.Reason);
        await using var reading = database.CreateContext();
        var built = await new EfPersonalDataArchiveBuilder(reading, objects).BuildAsync(
            user.PublicId,
            ArchiveFixtureSeed.FixedNow,
            ArchiveFixtureSeed.FixedNow.AddHours(24),
            CancellationToken.None);
        var differences = ArchiveComparer.Compare(fixture, built.Archive!.Content);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }
}
