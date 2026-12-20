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

    // One tag whose name a test can change a byte of, in a stored entry, and keep the JSON valid.
    private const string TagsContent =
        "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"00000003-0000-4000-8000-000000000001\",\"name\":\"AAAAAAAA\"}]}";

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

        Assert.Single(reader.ReadRecords("tags"));
    }

    [UnitFact]
    public async Task GivenPartHoldingFewerRecordsThanCounted_WhenRecordsRead_ThenRefusedNamingThePart()
    {
        var files = ValidFiles(manifest => Part(manifest, "tags")["count"] = 2);

        using var reader = await OpenValidAsync(Zip(files));

        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.Equal(string.Format(ArchiveImportMessages.PartCountMismatch, "tags", 2, TagsPath, 1), refusal.Reason);
    }

    [UnitFact]
    public async Task GivenPartHoldingMoreRecordsThanCounted_WhenRecordsRead_ThenRefusedNamingThePart()
    {
        var files = ValidFiles();
        files[TagsPath] = "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"a\"},{\"publicId\":\"b\"}]}";

        using var reader = await OpenValidAsync(Zip(files));

        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.Equal(string.Format(ArchiveImportMessages.PartCountExceeded, "tags", 1, TagsPath), refusal.Reason);
    }

    [UnitFact]
    public async Task GivenTinyArchiveCountingMillionsOfEmptyRecords_WhenRead_ThenRefusedBeforeAnyPartIsParsed()
    {
        const int records = 3_000_000;
        var files = ValidFiles(manifest => Part(manifest, "tags")["count"] = records);
        var content = new StringBuilder("{\"schemaVersion\":1,\"records\":[", 3 * records + 64);
        for (var index = 0; index < records; index++)
        {
            content.Append(index == 0 ? "{}" : ",{}");
        }

        files[TagsPath] = content.Append("]}").ToString();
        var archive = Zip(files.Select(item => (item.Key, item.Value)), CompressionLevel.SmallestSize);
        Assert.True(archive.Length < 1024 * 1024, $"The archive is {archive.Length} bytes.");

        var result = await OpenAsync(archive);

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.RecordsExceeded, ArchiveReadLimits.DefaultMaximumRecords),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenTinyArchiveWhoseManifestInflatesPastItsLimit_WhenRead_ThenRefusedBeforeItIsParsed()
    {
        // A valid manifest padded with white space to just under the data limit: parsed, it would be accepted.
        var manifest = ValidFiles()["manifest.json"];
        var padding = (int)ArchiveReadLimits.DefaultMaximumDataBytes - manifest.Length - 1024;
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in ValidFiles())
            {
                using var stream = zip.CreateEntry(path, CompressionLevel.SmallestSize).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
                if (path == "manifest.json")
                {
                    var spaces = Encoding.UTF8.GetBytes(new string(' ', 1024 * 1024));
                    for (var written = 0; written < padding; written += spaces.Length)
                    {
                        stream.Write(spaces, 0, Math.Min(spaces.Length, padding - written));
                    }
                }
            }
        }

        var archive = output.ToArray();
        Assert.True(archive.Length < 200 * 1024, $"The archive is {archive.Length} bytes.");

        var result = await OpenAsync(archive);

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.ManifestSizeExceeded, ArchiveReadLimits.DefaultMaximumManifestBytes),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenManifestOverTheConfiguredLimit_WhenRead_ThenRefused()
    {
        var files = ValidFiles();
        var limits = new ArchiveReadLimits(MaximumManifestBytes: files["manifest.json"].Length - 1);

        var result = await OpenAsync(Zip(files), limits);

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.ManifestSizeExceeded, files["manifest.json"].Length - 1),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenRecordLargerThanTheRecordLimit_WhenRecordsRead_ThenRefusedBeforeItIsParsed()
    {
        // A record naming millions of tags from a few kilobytes would be materialized whole: it is refused first.
        var items = string.Join(",", Enumerable.Repeat("0", ArchiveReadLimits.DefaultMaximumRecordBytes / 2));
        var files = ValidFiles();
        files[TagsPath] = "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"a\",\"tagsIds\":[" + items + "]}]}";

        using var reader = await OpenValidAsync(Zip(files.Select(item => (item.Key, item.Value)),
            CompressionLevel.SmallestSize));

        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.Equal(
            string.Format(
                ArchiveImportMessages.RecordSizeExceeded,
                "tags",
                TagsPath,
                ArchiveReadLimits.DefaultMaximumRecordBytes),
            refusal.Reason);
    }

    [UnitFact]
    public async Task GivenRecordOrFieldLargerThanTheReadBufferCanHold_WhenRecordsRead_ThenRefused()
    {
        // Past the limit the buffer stops growing: a value that never fits is refused, whatever field holds it.
        var items = string.Join(",", Enumerable.Repeat("0", 200_000));
        var limits = new ArchiveReadLimits(MaximumRecordBytes: 1024);
        foreach (var document in new[]
                 {
                     "{\"schemaVersion\":[" + items + "],\"records\":[]}",
                     "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"a\",\"name\":[" + items + "]}]}"
                 })
        {
            var files = ValidFiles();
            files[TagsPath] = document;
            var result = await OpenAsync(Zip(files), limits);
            using var reader = Assert.IsType<ArchiveReader>(result.Reader);

            var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));

            Assert.Equal(string.Format(ArchiveImportMessages.RecordSizeExceeded, "tags", TagsPath, 1024), refusal.Reason);
        }
    }

    [UnitFact]
    public async Task GivenPartsCountingMoreRecordsThanTheConfiguredLimit_WhenRead_ThenRefused()
    {
        var files = ValidFiles(manifest => Part(manifest, "financial-accounts")["count"] = 2);

        var result = await OpenAsync(Zip(files), new ArchiveReadLimits(MaximumRecords: 2));

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.RecordsExceeded, 2), result.Reason);
    }

    [UnitFact]
    public async Task GivenPartHoldingMoreRecordsThanCounted_WhenRecordsRead_ThenRefusedBeforeTheRestIsParsed()
    {
        // What follows the second record is not JSON: a reader that parsed the whole part would call it unreadable.
        var files = ValidFiles();
        files[TagsPath] = "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"a\"},{},{}" + new string('!', 64);

        using var reader = await OpenValidAsync(Zip(files));

        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.Equal(string.Format(ArchiveImportMessages.PartCountExceeded, "tags", 1, TagsPath), refusal.Reason);
    }

    [UnitFact]
    public async Task GivenPartLargerThanTheReadBuffer_WhenRecordsRead_ThenEveryRecordIsRead()
    {
        const int count = 5_000;
        var tags = Enumerable.Range(1, count)
            .Select(index => new JsonObject { ["publicId"] = $"tag-{index}", ["name"] = new string('n', index % 300) })
            .ToArray<JsonNode?>();
        var files = ValidFiles(manifest => Part(manifest, "tags")["count"] = count);
        files[TagsPath] = new JsonObject { ["records"] = new JsonArray(tags), ["schemaVersion"] = 1 }.ToJsonString();

        using var reader = await OpenValidAsync(Zip(files));

        var records = reader.ReadRecords("tags");
        Assert.Equal(count, records.Count);
        Assert.Equal("tag-4999", records[4998]!["publicId"]!.GetValue<string>());
        Assert.Equal(new string('n', 4999 % 300), records[4998]!["name"]!.GetValue<string>());
    }

    [UnitFact]
    public async Task GivenRecordLargerThanTheReadBuffer_WhenRecordsRead_ThenItIsReadWhole()
    {
        var name = new string('n', 300_000);
        var files = ValidFiles();
        files[TagsPath] = "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"a\",\"name\":\"" + name + "\"}]}";

        using var reader = await OpenValidAsync(Zip(files));

        Assert.Equal(name, Assert.Single(reader.ReadRecords("tags"))!["name"]!.GetValue<string>());
    }

    [UnitFact]
    public async Task GivenPartWithTrailingContent_WhenRecordsRead_ThenRefusedAsUnreadable()
    {
        var files = ValidFiles();
        files[TagsPath] = TagsContent + "{}";

        using var reader = await OpenValidAsync(Zip(files));

        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.StartsWith($"The part tags ({TagsPath}) cannot be read: ", refusal.Reason);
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
    public async Task GivenManifestFieldThisServerDoesNotKnow_WhenRead_ThenRefusedNamingIt()
    {
        var result = await OpenAsync(Zip(ValidFiles(manifest => manifest["signature"] = "abc")));

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.DocumentFieldUnknown, "manifest.json", "signature"),
            result.Reason);
    }

    [UnitFact]
    public async Task GivenManifestOfAnInstanceWithLocalCopies_WhenRead_ThenAccepted()
    {
        // An archive built with local copies on names the account's feed cursor; restoring it ignores both.
        var result = await OpenAsync(Zip(ValidFiles(manifest =>
        {
            manifest["syncCursor"] = "MTowYjdjNWEyZTZmMWQ0YzNhOWU4YjFkMmMzYjRhNWY2MDo0Mjo3";
            manifest["syncSequence"] = 42;
        })));

        Assert.NotNull(result.Reader);
        Assert.Null(result.Reason);
    }

    [UnitFact]
    public async Task GivenPartFieldThisServerDoesNotKnow_WhenRecordsRead_ThenRefusedNamingIt()
    {
        var files = ValidFiles();
        files[TagsPath] = "{\"schemaVersion\":1,\"records\":[{\"publicId\":\"a\"}],\"nextPage\":2}";

        using var reader = await OpenValidAsync(Zip(files));

        var refusal = Assert.Throws<ArchiveRefusalException>(() => reader.ReadRecords("tags"));
        Assert.Equal(string.Format(ArchiveImportMessages.DocumentFieldUnknown, TagsPath, "nextPage"), refusal.Reason);
    }

    [UnitFact]
    public async Task GivenEndOfCentralDirectoryCountingMoreEntriesThanTheLimit_WhenRead_ThenRefusedBeforeTheDirectoryIsRead()
    {
        // The count claims a million entries; the directory holds twenty. Reading the directory would find the
        // archive corrupt, so only the end record's count can give this refusal.
        var archive = Zip(ValidFiles());
        var end = LastIndexOf(archive, [0x50, 0x4b, 0x05, 0x06]);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(end + 8), 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(end + 10), 0xFFFF);
        archive = InsertZip64End(archive, end, 1_000_000);

        var result = await OpenAsync(archive);

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.EntriesExceeded, 100_000), result.Reason);
    }

    [UnitFact]
    public async Task GivenEndRecordThatUnderstatesItsEntries_WhenRead_ThenRefusedNotAZip()
    {
        var archive = Zip(ValidFiles());
        var end = LastIndexOf(archive, [0x50, 0x4b, 0x05, 0x06]);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(end + 8), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(end + 10), 3);

        var result = await OpenAsync(archive);

        Assert.Null(result.Reader);
        Assert.Equal(ArchiveImportMessages.NotAZip, result.Reason);
    }

    [UnitFact]
    public async Task GivenEndRecordThatUnderstatesADirectoryOverTheLimit_WhenRead_ThenRefusedFromTheDirectoryWalk()
    {
        var archive = Zip(ValidFiles());
        var end = LastIndexOf(archive, [0x50, 0x4b, 0x05, 0x06]);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(end + 8), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(end + 10), 3);

        var result = await OpenAsync(archive, new ArchiveReadLimits(MaximumEntries: 5));

        Assert.Equal(string.Format(ArchiveImportMessages.EntriesExceeded, 5), result.Reason);
    }

    [UnitFact]
    public async Task GivenOverTheLimitArchiveWithATrailingByte_WhenRead_ThenRefusedBeforeTheDirectoryIsRead()
    {
        var archive = Zip(ValidFiles());
        var end = LastIndexOf(archive, [0x50, 0x4b, 0x05, 0x06]);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(end + 8), 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(end + 10), 0xFFFF);
        archive = [.. InsertZip64End(archive, end, 1_000_000), 0x00];

        var result = await OpenAsync(archive);

        Assert.Null(result.Reader);
        Assert.Equal(string.Format(ArchiveImportMessages.EntriesExceeded, 100_000), result.Reason);
    }

    [UnitFact]
    public async Task GivenArchiveWithNoEndRecord_WhenRead_ThenRefusedNotAZip()
    {
        var archive = Zip(ValidFiles());
        var end = LastIndexOf(archive, [0x50, 0x4b, 0x05, 0x06]);

        var result = await OpenAsync(archive[..end]);

        Assert.Null(result.Reader);
        Assert.Equal(ArchiveImportMessages.NotAZip, result.Reason);
    }

    [UnitFact]
    public async Task GivenTinyFileWhoseZip64LocatorPointsAtItsStart_WhenRead_ThenRefusedNotAZip()
    {
        // A 20-byte Zip64 locator pointing at 0, then an end record whose count marks a Zip64 count: 42 bytes.
        var file = new byte[42];
        BinaryPrimitives.WriteUInt32LittleEndian(file, 0x07064b50);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(20), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(28), 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(30), 0xFFFF);

        var result = await OpenAsync(file);

        Assert.Null(result.Reader);
        Assert.Equal(ArchiveImportMessages.NotAZip, result.Reason);
    }

    [UnitFact]
    public async Task GivenPartItemWithAFieldThisServerDoesNotKnow_WhenRead_ThenRefusedNamingIt()
    {
        var result = await OpenAsync(Zip(ValidFiles(manifest =>
            manifest["parts"]!.AsArray().OfType<JsonObject>().First(part => (string?)part["name"] == "tags")
                ["encoding"] = "gzip")));

        Assert.Null(result.Reader);
        Assert.Equal(
            string.Format(ArchiveImportMessages.DocumentFieldUnknown, "manifest.json (part tags)", "encoding"),
            result.Reason);
    }

    [UnitFact]
    public void GivenArchives_WhenTheirEntriesAreCountedFromTheEndRecord_ThenTheCountIsTheDeclaredOne()
    {
        var plain = Zip(ValidFiles());
        var end = LastIndexOf(plain, [0x50, 0x4b, 0x05, 0x06]);
        var zip64 = plain.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(zip64.AsSpan(end + 10), 0xFFFF);
        zip64 = InsertZip64End(zip64, end, 1_000_000);

        Assert.Equal(ValidFiles().Count, ZipCentralDirectory.ReadEntryCount(new MemoryStream(plain)));
        Assert.Equal(1_000_000, ZipCentralDirectory.ReadEntryCount(new MemoryStream(zip64)));
        Assert.Null(ZipCentralDirectory.ReadEntryCount(new MemoryStream("no end record here"u8.ToArray())));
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
                ["count"] = name == "tags" ? 1 : 0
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
    private static byte[] Zip(
        IEnumerable<(string Path, string Content)> entries,
        CompressionLevel compression = CompressionLevel.NoCompression)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                using var stream = archive.CreateEntry(path, compression).Open();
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

    private static int LastIndexOf(byte[] content, byte[] value)
    {
        for (var at = content.Length - value.Length; at >= 0; at--)
        {
            if (content.AsSpan(at, value.Length).SequenceEqual(value))
            {
                return at;
            }
        }

        throw new InvalidOperationException("The bytes were not found.");
    }

    // Puts a Zip64 end record and its locator before the end record, as a writer of a huge archive does.
    private static byte[] InsertZip64End(byte[] archive, int end, long entries)
    {
        var record = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(record, 0x06064b50);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(4), 44);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(24), (ulong)entries);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(32), (ulong)entries);
        var locator = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(locator, 0x07064b50);
        BinaryPrimitives.WriteUInt64LittleEndian(locator.AsSpan(8), (ulong)end);
        BinaryPrimitives.WriteUInt32LittleEndian(locator.AsSpan(16), 1);

        return [.. archive.AsSpan(0, end), .. record, .. locator, .. archive.AsSpan(end)];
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
