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
            Assert.True(records.GetArrayLength() >= (part.Name is "profile" or "local-account" or "export-history" or "processing-consents" or "connection-resources" ? 0 : 1),
                $"{part.Name} is empty.");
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

    private static byte[] TinyArchive(string recordFields, string auditNote = "x")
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
                "\"attachments\":[],\"missingAttachments\":[]}");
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

    private static string FixturePath()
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
