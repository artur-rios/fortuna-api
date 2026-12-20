using System.IO.Compression;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Data.Tests.Exports;

public sealed class ArchiveReaderTests
{
    private const string TagsPart =
        "{\"name\":\"tags\",\"path\":\"data/tags.json\",\"schema\":\"schemas/tags.schema.json\",\"count\":0}";

    [UnitFact]
    public async Task GivenNotZip_WhenRead_ThenRefusedNotAZip()
    {
        var result = await OpenAsync("not a zip at all"u8.ToArray());

        Assert.Null(result.Reader);
        Assert.Equal(ArchiveImportMessages.NotAZip, result.Reason);
    }

    [UnitFact]
    public async Task GivenNoManifest_WhenRead_ThenRefused()
    {
        var result = await OpenAsync(Zip(("data/tags.json", Records())));

        Assert.Null(result.Reader);
        Assert.Equal(ArchiveImportMessages.ManifestMissing, result.Reason);
    }

    [UnitFact]
    public async Task GivenOtherArchiveType_WhenRead_ThenRefused()
    {
        var result = await OpenAsync(Zip(
            ("manifest.json", Manifest(archiveType: "someone-elses-backup")),
            ("data/tags.json", Records())));

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.ArchiveTypeUnsupported, "someone-elses-backup"),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenSchemaVersion2_WhenRead_ThenRefused()
    {
        var result = await OpenAsync(Zip(
            ("manifest.json", Manifest(schemaVersion: 2)),
            ("data/tags.json", Records())));

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.SchemaVersionUnsupported, "manifest.json", 2),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenPartSchemaVersion2_WhenRecordsRead_ThenRefusedNamingThePart()
    {
        var result = await OpenAsync(Zip(
            ("manifest.json", Manifest()),
            ("data/tags.json", "{\"schemaVersion\":2,\"records\":[]}")));

        using var reader = Assert.IsType<ArchiveReader>(result.Reader);
        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.Equal(
            string.Format(ArchiveImportMessages.SchemaVersionUnsupported, "data/tags.json", 2),
            refusal.Reason);
    }

    [UnitFact]
    public async Task GivenListedPartMissing_WhenRead_ThenRefusedNamingIt()
    {
        var result = await OpenAsync(Zip(("manifest.json", Manifest())));

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.PartMissing, "tags", "data/tags.json"),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenListedPartThatIsNeverRestoredMissing_WhenRead_ThenAccepted()
    {
        var audit =
            "{\"name\":\"audit-entries\",\"path\":\"data/audit-entries.json\",\"schema\":\"s\",\"count\":0}";
        var result = await OpenAsync(Zip(
            ("manifest.json", Manifest(parts: TagsPart + "," + audit)),
            ("data/tags.json", Records())));

        using var reader = Assert.IsType<ArchiveReader>(result.Reader);
        Assert.Empty(reader.ReadRecords("tags"));
    }

    [UnitFact]
    public async Task GivenListedAttachmentMissing_WhenRead_ThenRefusedNamingIt()
    {
        const string path = "attachments/00000019000040008000000000000001/receipt.pdf";
        var result = await OpenAsync(Zip(
            ("manifest.json", Manifest(attachments: $"\"{path}\"")),
            ("data/tags.json", Records())));

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.AttachmentFileMissing, path), result.Reason);
    }

    [UnitFact]
    public async Task GivenValidArchiveOnAStreamThatCannotSeek_WhenRead_ThenItsRecordsAndMissingAttachmentsAreRead()
    {
        var missing = Guid.Parse("00000019-0000-4000-8000-000000000009");
        var content = Zip(
            ("manifest.json", Manifest(missing: $"\"{missing}\"")),
            ("data/tags.json", Records("{\"publicId\":\"00000003-0000-4000-8000-000000000001\"}")));

        var result = await ArchiveReader.OpenAsync(new ForwardOnlyStream(content), CancellationToken.None);

        using var reader = Assert.IsType<ArchiveReader>(result.Reader);
        Assert.Single(reader.ReadRecords("tags"));
        Assert.Empty(reader.ReadRecords("goals"));
        Assert.Equal([missing], reader.MissingAttachments);
    }

    private static Task<ArchiveReadResult> OpenAsync(byte[] content) =>
        ArchiveReader.OpenAsync(new MemoryStream(content), CancellationToken.None);

    private static string Manifest(
        int schemaVersion = 1,
        string archiveType = "fortuna-personal-data",
        string parts = TagsPart,
        string attachments = "",
        string missing = "") =>
        "{\"schemaVersion\":" + schemaVersion + ",\"archiveType\":\"" + archiveType + "\"," +
        "\"generatedAt\":\"2026-09-10T12:00:00+00:00\",\"expiresAt\":\"2026-09-11T12:00:00+00:00\"," +
        "\"parts\":[" + parts + "],\"attachments\":[" + attachments + "],\"missingAttachments\":[" + missing + "]}";

    private static string Records(string records = "") => "{\"schemaVersion\":1,\"records\":[" + records + "]}";

    private static byte[] Zip(params (string Path, string Content)[] entries)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(content);
            }
        }

        return output.ToArray();
    }

    /// <summary>An upload read straight from the network or an object store: it cannot seek.</summary>
    private sealed class ForwardOnlyStream(byte[] content) : Stream
    {
        private readonly MemoryStream inner = new(content);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
