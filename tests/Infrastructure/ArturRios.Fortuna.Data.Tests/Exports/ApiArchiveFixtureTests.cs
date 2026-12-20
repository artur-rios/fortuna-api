using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Tests.Exports;

public sealed class ApiArchiveFixtureTests
{
    private const string WriteVariable = "FORTUNA_WRITE_ARCHIVE_FIXTURES";

    [FunctionalFact]
    public async Task GivenSeededAccount_WhenArchived_ThenMatchesCommittedApiFixture()
    {
        var built = await BuildArchiveAsync();
        var fixture = FixturePath();
        if (Environment.GetEnvironmentVariable(WriteVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixture)!);
            await File.WriteAllBytesAsync(fixture, built);
        }

        Assert.True(File.Exists(fixture), $"The committed fixture {fixture} is missing; set {WriteVariable}=1 to write it.");
        var differences = ArchiveComparer.Compare(await File.ReadAllBytesAsync(fixture), built);

        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    [FunctionalFact]
    public async Task GivenSeededAccount_WhenArchivedTwice_ThenTheComparerFindsNoDifference()
    {
        var first = await BuildArchiveAsync();
        var second = await BuildArchiveAsync();

        Assert.Empty(ArchiveComparer.Compare(first, second));
    }

    [FunctionalFact]
    public async Task GivenSeededAccount_WhenARecordChanges_ThenTheComparerReportsIt()
    {
        var first = await BuildArchiveAsync();
        var second = await BuildArchiveAsync(mutate: async context =>
        {
            var tag = await context.Tags.FirstAsync();
            context.Entry(tag).Property(nameof(tag.Name)).CurrentValue = "renamed";
        });

        Assert.Contains(ArchiveComparer.Compare(first, second), item => item.StartsWith("data/tags.json", StringComparison.Ordinal));
    }

    [FunctionalFact]
    public async Task GivenSeededAccount_WhenArchived_ThenItCoversTheCasesARestoreMustKeep()
    {
        var built = await BuildArchiveAsync();

        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(built), System.IO.Compression.ZipArchiveMode.Read);
        string Read(string path)
        {
            using var reader = new StreamReader(archive.GetEntry(path)!.Open());

            return reader.ReadToEnd();
        }

        var transactions = System.Text.Json.JsonDocument.Parse(Read("data/transactions.json")).RootElement.GetProperty("records");
        Assert.Contains(transactions.EnumerateArray(), item => item.GetProperty("isDeleted").GetBoolean());
        var cascades = new[] { "transactions", "transfers", "categories", "financial-accounts" }
            .SelectMany(part => System.Text.Json.JsonDocument.Parse(Read($"data/{part}.json")).RootElement.GetProperty("records").EnumerateArray())
            .Where(item => item.GetProperty("deletionCascadeId").ValueKind != System.Text.Json.JsonValueKind.Null)
            .GroupBy(item => item.GetProperty("deletionCascadeId").GetString());
        Assert.Contains(cascades, group => group.Count() >= 2);
        var categories = System.Text.Json.JsonDocument.Parse(Read("data/categories.json")).RootElement.GetProperty("records");
        var deletedCategory = categories.EnumerateArray().Single(item => item.GetProperty("isDeleted").GetBoolean());
        Assert.Contains(transactions.EnumerateArray(), item =>
            !item.GetProperty("isDeleted").GetBoolean() &&
            item.GetProperty("categoryId").GetString() == deletedCategory.GetProperty("publicId").GetString());
        var receipts = archive.Entries.Where(entry => entry.FullName.EndsWith("/receipt.pdf", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, receipts.Length);
        Assert.Equal(2, receipts.Select(entry => entry.FullName).Distinct().Count());
        foreach (var part in PersonalDataArchiveCoverage.Included)
        {
            var records = System.Text.Json.JsonDocument.Parse(Read($"data/{part.Name}.json")).RootElement.GetProperty("records");
            var required = part.Name == "profile" ? 1
                : ArchiveComparer.NeverRestored.Contains(part.Name) ? 0
                : 2;
            Assert.True(records.GetArrayLength() >= required, $"{part.Name} has fewer than {required} records.");
        }
    }

    [UnitFact]
    public void GivenEquivalentMoneyInstantsAndReferenceOrder_WhenCompared_ThenThereIsNoDifference()
    {
        var left = TinyArchive(
            "\"amount\":\"5000.0\",\"updatedAt\":\"2026-09-10T12:00:00+00:00\",\"tagsIds\":[\"b\",\"a\"],\"note\":\"1.50\"");
        var right = TinyArchive(
            "\"amount\":\"5000\",\"updatedAt\":\"2026-09-10T09:00:00-03:00\",\"tagsIds\":[\"a\",\"b\"],\"note\":\"1.50\"");
        var different = TinyArchive(
            "\"amount\":\"5000\",\"updatedAt\":\"2026-09-10T12:00:00Z\",\"tagsIds\":[\"a\",\"b\"],\"note\":\"1.5\"");

        Assert.Empty(ArchiveComparer.Compare(left, right));
        Assert.NotEmpty(ArchiveComparer.Compare(left, different));
    }

    [UnitFact]
    public void GivenNeverRestoredPartsOnly_WhenCompared_ThenTheyAreIgnored()
    {
        var left = TinyArchive("\"amount\":\"1\"", auditNote: "one");
        var right = TinyArchive("\"amount\":\"1\"", auditNote: "two");

        Assert.Empty(ArchiveComparer.Compare(left, right));
    }

    [UnitFact]
    public void GivenImportedRecordIdsThatDiffer_WhenCompared_ThenTheyAreRemappedAndLinksFollow()
    {
        var left = ImportedArchive(10, 11, 10, 11);
        var right = ImportedArchive(7, 3, 7, 3);
        var wrongLink = ImportedArchive(7, 3, 3, 7);

        Assert.Empty(ArchiveComparer.Compare(left, right));
        Assert.NotEmpty(ArchiveComparer.Compare(left, wrongLink));
    }

    [UnitFact]
    public void GivenADifferentDeletionCascade_WhenCompared_ThenItIsReported()
    {
        var left = TinyArchive("\"deletionCascadeId\":\"c1\"");
        var right = TinyArchive("\"deletionCascadeId\":\"c2\"");

        Assert.NotEmpty(ArchiveComparer.Compare(left, right));
    }

    [UnitFact]
    public void GivenAManifestWithoutAttachmentLists_WhenCompared_ThenTheDifferenceIsReported()
    {
        var left = TinyArchive("\"amount\":\"1\"");
        var right = TinyArchive("\"amount\":\"1\"", withAttachmentLists: false);

        Assert.NotEmpty(ArchiveComparer.Compare(left, right));
    }

    [UnitFact]
    public void GivenARawPayloadThatLooksLikeMoney_WhenCompared_ThenItIsNotNormalised()
    {
        var left = TinyArchive("\"amount\":\"1\",\"rawPayload\":{\"amount\":\"1.50\",\"at\":\"2026-09-10T12:00:00Z\"}");
        var right = TinyArchive("\"amount\":\"1\",\"rawPayload\":{\"amount\":\"1.5\",\"at\":\"2026-09-10T12:00:00Z\"}");

        Assert.NotEmpty(ArchiveComparer.Compare(left, right));
    }

    [UnitFact]
    public void GivenAConnectionDroppedByTheRestore_WhenCompared_ThenANullActualIsAccepted()
    {
        var left = ImportJobArchive("\"connectionId\":\"k\"");
        var dropped = ImportJobArchive("\"connectionId\":null");
        var other = ImportJobArchive("\"connectionId\":\"z\"");

        Assert.Empty(ArchiveComparer.Compare(left, dropped));
        Assert.NotEmpty(ArchiveComparer.Compare(left, other));
        Assert.NotEmpty(ArchiveComparer.Compare(dropped, left));
    }

    [UnitFact]
    public void GivenAJobWithoutAConnectionKey_WhenCompared_ThenTheMissingFieldIsReported()
    {
        var left = ImportJobArchive("\"status\":\"Completed\",\"connectionId\":\"k\"");
        var missing = ImportJobArchive("\"status\":\"Completed\"");

        Assert.NotEmpty(ArchiveComparer.Compare(left, missing));
    }

    [UnitFact]
    public void GivenLinksToRecordsTheArchiveDoesNotHold_WhenCompared_ThenTheyAreReported()
    {
        var expected = ImportedArchive(1, 2, 1, 2);
        var staleLinks = ImportedArchive(5, 6, 1, 2);

        Assert.NotEmpty(ArchiveComparer.Compare(expected, staleLinks));
    }

    [UnitFact]
    public void GivenImportedRecordIdsOfAnotherJsonType_WhenCompared_ThenTheyAreReported()
    {
        var integers = ImportedArchive(1, 2, 1, 2);
        var strings = BuildZip(
            ("imported-records", "{\"schemaVersion\":1,\"records\":[" +
                "{\"id\":\"1\",\"importJobId\":\"j\",\"externalId\":\"a\",\"rawPayload\":{\"n\":1}}," +
                "{\"id\":\"2\",\"importJobId\":\"j\",\"externalId\":\"b\",\"rawPayload\":{\"n\":2}}]}"),
            ("transactions", "{\"schemaVersion\":1,\"records\":[" +
                "{\"publicId\":\"t1\",\"importedRecordId\":\"1\"}," +
                "{\"publicId\":\"t2\",\"importedRecordId\":\"2\"}]}"));

        Assert.NotEmpty(ArchiveComparer.Compare(integers, strings));
    }

    private static byte[] ImportJobArchive(string jobFields) =>
        BuildZip(
            ("import-jobs", "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"j\"," + jobFields + "}]}"));

    private static byte[] ImportedArchive(int firstId, int secondId, int firstLink, int secondLink) =>
        BuildZip(
            ("imported-records", "{\"schemaVersion\":1,\"records\":[" +
                "{\"id\":" + firstId + ",\"importJobId\":\"j\",\"externalId\":\"a\",\"rawPayload\":{\"n\":1}}," +
                "{\"id\":" + secondId + ",\"importJobId\":\"j\",\"externalId\":\"b\",\"rawPayload\":{\"n\":2}}]}"),
            ("transactions", "{\"schemaVersion\":1,\"records\":[" +
                "{\"publicId\":\"t1\",\"importedRecordId\":" + firstLink + "}," +
                "{\"publicId\":\"t2\",\"importedRecordId\":" + secondLink + "}]}"));

    private static byte[] BuildZip(params (string Part, string Json)[] parts)
    {
        using var output = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            var listed = string.Join(",", parts.Select(item =>
                "{\"name\":\"" + item.Part + "\",\"path\":\"data/" + item.Part + ".json\",\"schema\":\"schemas/" + item.Part + ".schema.json\",\"count\":1}"));
            using (var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open()))
            {
                writer.Write("{\"schemaVersion\":1,\"parts\":[" + listed + "],\"attachments\":[],\"missingAttachments\":[]}");
            }

            foreach (var item in parts)
            {
                using var writer = new StreamWriter(archive.CreateEntry($"data/{item.Part}.json").Open());
                writer.Write(item.Json);
            }
        }

        return output.ToArray();
    }

    private static byte[] TinyArchive(string recordFields, string auditNote = "x", bool withAttachmentLists = true)
    {
        using var output = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            void Add(string path, string text)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }

            Add("manifest.json", "{\"schemaVersion\":1,\"generatedAt\":\"" + auditNote + "\",\"expiresAt\":\"x\",\"parts\":[" +
                "{\"name\":\"tags\",\"path\":\"data/tags.json\",\"schema\":\"schemas/tags.schema.json\",\"count\":1}," +
                "{\"name\":\"audit-entries\",\"path\":\"data/audit-entries.json\",\"schema\":\"schemas/audit-entries.schema.json\",\"count\":1}]," +
                (withAttachmentLists ? "\"attachments\":[],\"missingAttachments\":[]}" : "\"x\":1}"));
            Add("data/tags.json", "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"p\"," + recordFields + "}]}");
            Add("data/audit-entries.json", "{\"schemaVersion\":1,\"records\":[{\"operation\":\"" + auditNote + "\"}]}");
        }

        return output.ToArray();
    }

    private static async Task<byte[]> BuildArchiveAsync(Func<Data.Configuration.AppDbContext, Task>? mutate = null)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var clock = new FixedTimeProvider(ArchiveFixtureSeed.FixedNow);
        var brl = new Currency("BRL", "Brazilian Real", 2);
        var user = new UserProfile(
            ArchiveFixtureSeed.Id(1, 1),
            "Fixture Owner",
            brl,
            ArchiveFixtureSeed.FixedNow.AddDays(-90));
        context.AddRange(brl, user);
        await context.SaveChangesAsync();
        var objects = new RecordingAttachmentStore();
        var ids = await ArchiveFixtureSeed.SeedAsync(context, user.Id, clock, objects);
        if (mutate is not null)
        {
            await mutate(context);
            await context.SaveChangesAsync();
        }

        var result = await new EfPersonalDataArchiveBuilder(context, objects).BuildAsync(
            ids.User,
            ArchiveFixtureSeed.FixedNow,
            ArchiveFixtureSeed.FixedNow.AddHours(24),
            CancellationToken.None);

        Assert.Equal(PersonalDataArchiveOutcome.Built, result.Outcome);

        return result.Archive!.Content;
    }

    internal static string FixturePath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "ArturRios.Fortuna.sln")))
            {
                return Path.Combine(directory.FullName, "native", "fortuna-core", "tests", "fixtures", "archives", "api-v1.zip");
            }
        }

        throw new InvalidOperationException("The repository root (src/ArturRios.Fortuna.sln) was not found above the test output.");
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
