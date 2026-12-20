using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Data.Tests.Exports;

public sealed class ArchiveReaderTests
{
    private const string TagsPath = "data/tags.json";

    // Filler after the records, so a test can change a byte of a stored entry and keep the JSON valid.
    private const string TagsContent = "{\"schemaVersion\":1,\"records\":[],\"filler\":\"AAAAAAAA\"}";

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
        var files = ValidFiles();
        files.Remove("manifest.json");

        var result = await OpenAsync(Zip(files));

        Assert.Null(result.Reader);
        Assert.Equal(ArchiveImportMessages.ManifestMissing, result.Reason);
    }

    [UnitFact]
    public async Task GivenOtherArchiveType_WhenRead_ThenRefused()
    {
        var result = await OpenAsync(Zip(ValidFiles(manifest => manifest["archiveType"] = "someone-elses-backup")));

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.ArchiveTypeUnsupported, "someone-elses-backup"),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenSchemaVersion2_WhenRead_ThenRefused()
    {
        var result = await OpenAsync(Zip(ValidFiles(manifest => manifest["schemaVersion"] = 2)));

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.SchemaVersionUnsupported, "manifest.json", 2),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenPartSchemaVersion2_WhenRecordsRead_ThenRefusedNamingThePart()
    {
        var files = ValidFiles();
        files[TagsPath] = "{\"schemaVersion\":2,\"records\":[]}";

        using var reader = await OpenValidAsync(Zip(files));

        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.Equal(string.Format(ArchiveImportMessages.SchemaVersionUnsupported, TagsPath, 2), refusal.Reason);
    }

    [UnitFact]
    public async Task GivenListedPartMissing_WhenRead_ThenRefusedNamingIt()
    {
        var files = ValidFiles();
        files.Remove(TagsPath);

        var result = await OpenAsync(Zip(files));

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.PartMissing, "tags", TagsPath), result.Reason);
    }

    [UnitFact]
    public async Task GivenRestoredPartTheManifestDoesNotList_WhenRead_ThenRefusedNamingIt()
    {
        var result = await OpenAsync(Zip(ValidFiles(manifest =>
        {
            var parts = manifest["parts"]!.AsArray();
            parts.Remove(parts.Single(part => part!["name"]!.GetValue<string>() == "goals"));
        })));

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.PartUnlisted, "goals"), result.Reason);
    }

    [UnitFact]
    public async Task GivenListedPartThatIsNeverRestoredMissing_WhenRead_ThenAccepted()
    {
        var files = ValidFiles(manifest => manifest["parts"]!.AsArray().Add(new JsonObject
        {
            ["name"] = "audit-entries",
            ["path"] = "data/audit-entries.json",
            ["schema"] = "s",
            ["count"] = 0
        }));

        using var reader = await OpenValidAsync(Zip(files));

        Assert.Empty(reader.ReadRecords("tags"));
    }

    [UnitFact]
    public async Task GivenPartCountThatDisagrees_WhenRecordsRead_ThenRefusedNamingThePart()
    {
        var files = ValidFiles();
        files[TagsPath] = "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"00000003-0000-4000-8000-000000000001\"}]}";

        using var reader = await OpenValidAsync(Zip(files));

        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.Equal(string.Format(ArchiveImportMessages.PartCountMismatch, "tags", 0, TagsPath, 1), refusal.Reason);
    }

    [UnitFact]
    public async Task GivenListedAttachmentMissing_WhenRead_ThenRefusedNamingIt()
    {
        const string path = "attachments/00000019000040008000000000000001/receipt.pdf";

        var result = await OpenAsync(Zip(ValidFiles(manifest => manifest["attachments"] = new JsonArray(path))));

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.AttachmentFileMissing, path), result.Reason);
    }

    [UnitFact]
    public async Task GivenTheSameEntryNameTwice_WhenRead_ThenRefusedNamingIt()
    {
        var entries = ValidFiles().Select(item => (item.Key, item.Value)).Append((TagsPath, TagsContent));

        var result = await OpenAsync(Zip(entries));

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.EntryDuplicated, TagsPath), result.Reason);
    }

    [UnitFact]
    public async Task GivenMoreEntriesThanTheLimit_WhenRead_ThenRefused()
    {
        var result = await OpenAsync(Zip(ValidFiles()), new ArchiveReadLimits(MaximumEntries: 5));

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.EntriesExceeded, 5), result.Reason);
    }

    [UnitFact]
    public async Task GivenDataPartsOverTheLimit_WhenRead_ThenRefusedNamingThePart()
    {
        var files = ValidFiles();
        var limit = files.Where(item => item.Key.StartsWith("data/", StringComparison.Ordinal) || item.Key == "manifest.json")
            .Sum(item => (long)Encoding.UTF8.GetByteCount(item.Value)) - 1;

        var result = await OpenAsync(Zip(files), new ArchiveReadLimits(MaximumDataBytes: limit));

        Assert.Null(result.Reader);
        Assert.Matches(
            "^data/[a-z-]+\\.json: the archive's data parts exceed the limit of " + limit + " bytes\\.$",
            result.Reason);
    }

    [UnitFact]
    public async Task GivenContentOverTheTotalLimit_WhenRead_ThenRefusedNamingTheFile()
    {
        const string path = "attachments/00000019000040008000000000000001/big.bin";
        var files = ValidFiles(manifest => manifest["attachments"] = new JsonArray(path));
        files[path] = new string('x', 4096);
        var limit = files.Sum(item => (long)Encoding.UTF8.GetByteCount(item.Value)) - 1;

        var result = await OpenAsync(Zip(files), new ArchiveReadLimits(MaximumTotalBytes: limit));

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.ArchiveSizeExceeded, path, limit), result.Reason);
    }

    [UnitFact]
    public async Task GivenEntryThatUnderstatesItsSize_WhenRead_ThenRefusedNamingIt()
    {
        var archive = Patch(Zip(ValidFiles()), TagsPath, (bytes, local, central) =>
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(local + 22), 10);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24), 10);
        });

        var refusal = await ReadTagsAsync(archive);

        Assert.Equal(string.Format(ArchiveImportMessages.EntryCorrupt, TagsPath), refusal);
    }

    [UnitFact]
    public async Task GivenEntryWhoseBytesFailTheirChecksum_WhenRead_ThenRefusedNamingIt()
    {
        var archive = Zip(ValidFiles());
        var at = IndexOf(archive, Encoding.ASCII.GetBytes("AAAAAAAA"));
        archive[at] = (byte)'B';

        var refusal = await ReadTagsAsync(archive);

        Assert.Equal(string.Format(ArchiveImportMessages.EntryCorrupt, TagsPath), refusal);
    }

    [UnitFact]
    public async Task GivenEntryWithAnUnsupportedCompression_WhenRead_ThenRefusedNamingIt()
    {
        var archive = Patch(Zip(ValidFiles()), TagsPath, (bytes, local, central) =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(local + 8), 99);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(central + 10), 99);
        });

        var refusal = await ReadTagsAsync(archive);

        Assert.Equal(string.Format(ArchiveImportMessages.EntryCorrupt, TagsPath), refusal);
    }

    [UnitFact]
    public async Task GivenEncryptedEntry_WhenRead_ThenRefusedNamingIt()
    {
        var archive = Patch(Zip(ValidFiles()), TagsPath, (bytes, local, central) =>
        {
            bytes[local + 6] |= 1;
            bytes[central + 8] |= 1;
        });

        var refusal = await ReadTagsAsync(archive);

        Assert.Equal(string.Format(ArchiveImportMessages.EntryCorrupt, TagsPath), refusal);
    }

    [UnitFact]
    public async Task GivenValidArchiveOnAStreamThatCannotSeek_WhenRead_ThenItsRecordsAndMissingAttachmentsAreRead()
    {
        var missing = Guid.Parse("00000019-0000-4000-8000-000000000009");
        var files = ValidFiles(manifest =>
        {
            manifest["missingAttachments"] = new JsonArray(missing.ToString());
            Part(manifest, "tags")["count"] = 1;
        });
        files[TagsPath] = "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"00000003-0000-4000-8000-000000000001\"}]}";

        var result = await ArchiveReader.OpenAsync(new ForwardOnlyStream(Zip(files)), null, CancellationToken.None);

        using var reader = Assert.IsType<ArchiveReader>(result.Reader);
        Assert.Single(reader.ReadRecords("tags"));
        Assert.Empty(reader.ReadRecords("goals"));
        Assert.Equal([missing], reader.MissingAttachments);
    }

    private static Task<ArchiveReadResult> OpenAsync(byte[] content, ArchiveReadLimits? limits = null) =>
        ArchiveReader.OpenAsync(new MemoryStream(content), limits, CancellationToken.None);

    private static async Task<ArchiveReader> OpenValidAsync(byte[] content)
    {
        var result = await OpenAsync(content);

        return Assert.IsType<ArchiveReader>(result.Reader);
    }

    // A refusal at opening or at reading the records, whichever comes first: either names the file.
    private static async Task<string?> ReadTagsAsync(byte[] archive)
    {
        var result = await OpenAsync(archive);
        if (result.Reader is null)
        {
            return result.Reason;
        }

        using var reader = result.Reader;

        return Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags")).Reason;
    }

    /// <summary>A manifest listing every restored part, each with an empty document.</summary>
    private static Dictionary<string, string> ValidFiles(Action<JsonObject>? change = null)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = new JsonArray();
        foreach (var name in ArchiveRestoreOrder.RestoredNames.Order(StringComparer.Ordinal))
        {
            var path = $"data/{name}.json";
            parts.Add(new JsonObject
            {
                ["name"] = name,
                ["path"] = path,
                ["schema"] = $"schemas/{name}.schema.json",
                ["count"] = 0
            });
            files[path] = name == "tags" ? TagsContent : "{\"schemaVersion\":1,\"records\":[]}";
        }

        var manifest = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["archiveType"] = "fortuna-personal-data",
            ["generatedAt"] = "2026-09-10T12:00:00+00:00",
            ["expiresAt"] = "2026-09-11T12:00:00+00:00",
            ["parts"] = parts,
            ["attachments"] = new JsonArray(),
            ["missingAttachments"] = new JsonArray()
        };
        change?.Invoke(manifest);
        files["manifest.json"] = manifest.ToJsonString();

        return files;
    }

    private static JsonObject Part(JsonObject manifest, string name) =>
        manifest["parts"]!.AsArray().OfType<JsonObject>().Single(part => part["name"]!.GetValue<string>() == name);

    private static byte[] Zip(Dictionary<string, string> files) => Zip(files.Select(item => (item.Key, item.Value)));

    // Stored, not deflated, so a test can find and change an entry's bytes.
    private static byte[] Zip(IEnumerable<(string Path, string Content)> entries)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                using var stream = archive.CreateEntry(path, CompressionLevel.NoCompression).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return output.ToArray();
    }

    // Finds an entry's local header and central directory record and lets the test change their fields.
    private static byte[] Patch(byte[] archive, string name, Action<byte[], int, int> change)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        int Find(uint signature, int nameOffset)
        {
            for (var at = 0; at <= archive.Length - nameOffset - nameBytes.Length; at++)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(at)) == signature &&
                    archive.AsSpan(at + nameOffset, nameBytes.Length).SequenceEqual(nameBytes))
                {
                    return at;
                }
            }

            throw new InvalidOperationException($"{name} was not found.");
        }

        var copy = archive.ToArray();
        change(copy, Find(0x04034b50, 30), Find(0x02014b50, 46));

        return copy;
    }

    private static int IndexOf(byte[] content, byte[] value)
    {
        for (var at = 0; at <= content.Length - value.Length; at++)
        {
            if (content.AsSpan(at, value.Length).SequenceEqual(value))
            {
                return at;
            }
        }

        throw new InvalidOperationException("The bytes were not found.");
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
