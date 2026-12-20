using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Shared.Messages;

namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     How much of an archive a restore reads. The limits are checked on the sizes the ZIP declares, for an early
///     refusal, and on the bytes actually inflated, since the declared sizes may lie. The records the manifest counts
///     are bounded too: a few kilobytes of deflated <c>{}</c> would otherwise count millions of them.
/// </summary>
public sealed record ArchiveReadLimits(
    int MaximumEntries = 100_000,
    long MaximumDataBytes = ArchiveReadLimits.DefaultMaximumDataBytes,
    long MaximumTotalBytes = 4L * 1024 * 1024 * 1024,
    int MaximumRecords = ArchiveReadLimits.DefaultMaximumRecords,
    long MaximumManifestBytes = ArchiveReadLimits.DefaultMaximumManifestBytes,
    int MaximumRecordBytes = ArchiveReadLimits.DefaultMaximumRecordBytes)
{
    /// <summary>The default of <c>FORTUNA_ARCHIVE_IMPORT_MAX_DATA_BYTES</c>: 128 MiB.</summary>
    public const long DefaultMaximumDataBytes = 128L * 1024 * 1024;

    /// <summary>The default of <c>FORTUNA_ARCHIVE_IMPORT_MAX_RECORDS</c>.</summary>
    public const int DefaultMaximumRecords = 500_000;

    /// <summary>
    ///     The largest manifest, checked before it is parsed. One listing 100 000 attachments (the most entries an
    ///     archive holds) with 40-character file names is about 9 MiB written indented, 93 bytes a path: this leaves
    ///     room for names near three times as long.
    /// </summary>
    public const long DefaultMaximumManifestBytes = 16L * 1024 * 1024;

    /// <summary>
    ///     The largest record (or other field) of a part document. The largest the API writes, a transaction naming
    ///     many tags or a long note, is a few kilobytes; a record that is not is refused before it is parsed.
    /// </summary>
    public const int DefaultMaximumRecordBytes = 1024 * 1024;

    public static ArchiveReadLimits Default { get; } = new();
}

/// <summary>
///     Opens a personal-data archive and checks what can be checked before any record is read: that it is a ZIP
///     within the read limits, with no entry twice, that its manifest is one of ours at schema version 1 and lists
///     every restored part, and that every restored part and attachment file it lists is there
///     (docs/archive-format.md, "Rules a restore applies"). Every entry is read through a stream that enforces the
///     limits and the entry's declared length and checksum.
/// </summary>
public sealed class ArchiveReader : IDisposable
{
    private const string ManifestPath = "manifest.json";
    private const string ArchiveType = "fortuna-personal-data";
    private const int SchemaVersion = 1;

    // syncCursor and syncSequence: the account's feed position, written by an instance with local copies on for a
    // copy started from the archive; a restore ignores them.
    private static readonly IReadOnlySet<string> ManifestFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "schemaVersion", "archiveType", "generatedAt", "expiresAt", "parts", "attachments", "missingAttachments",
        "syncCursor", "syncSequence"
    };

    private static readonly IReadOnlySet<string> PartItemFields =
        new HashSet<string>(StringComparer.Ordinal) { "name", "path", "schema", "count" };

    private static readonly IReadOnlySet<string> PartFields =
        new HashSet<string>(StringComparer.Ordinal) { "schemaVersion", "records" };

    private readonly ZipArchive archive;
    private readonly Stream? ownedCopy;
    private readonly ArchiveReadLimits limits;
    private readonly Dictionary<string, (string Path, int Count)> parts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ZipArchiveEntry> entries = new(StringComparer.Ordinal);
    private long dataRead;
    private long totalRead;

    private ArchiveReader(ZipArchive archive, Stream? ownedCopy, ArchiveReadLimits limits)
    {
        this.archive = archive;
        this.ownedCopy = ownedCopy;
        this.limits = limits;
    }

    /// <summary>The attachments whose file was gone when the archive was built: they restore without one.</summary>
    public IReadOnlySet<Guid> MissingAttachments { get; private set; } = new HashSet<Guid>();

    /// <summary>The attachment files the manifest lists.</summary>
    public IReadOnlySet<string> Attachments { get; private set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    ///     Opens the archive. A stream that cannot seek (an upload, an object-store read) is copied to a temporary
    ///     file first, since a ZIP is read from its end. The caller keeps ownership of <paramref name="content" />.
    /// </summary>
    public static async Task<ArchiveReadResult> OpenAsync(
        Stream content,
        ArchiveReadLimits? limits,
        CancellationToken cancellationToken)
    {
        Stream? copy = null;
        ZipArchive? archive = null;
        try
        {
            var source = content;
            if (!content.CanSeek)
            {
                copy = new FileStream(
                    Path.Combine(Path.GetTempPath(), $"fortuna-archive-{Guid.NewGuid():N}.zip"),
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    81920,
                    FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                await content.CopyToAsync(copy, cancellationToken);
                copy.Position = 0;
                source = copy;
            }

            // The count the end record declares is checked first: reading the directory of an archive of a million
            // empty entries would hold hundreds of megabytes before any limit applied.
            var readLimits = limits ?? ArchiveReadLimits.Default;
            var declaredEntries = ZipCentralDirectory.ReadEntryCount(source, readLimits.MaximumEntries);
            source.Position = 0;
            if (declaredEntries is null)
            {
                await DisposeAsync(copy);

                return ArchiveReadResult.Refused(ArchiveImportMessages.NotAZip);
            }

            if (declaredEntries > readLimits.MaximumEntries)
            {
                await DisposeAsync(copy);

                return ArchiveReadResult.Refused(
                    Format(ArchiveImportMessages.EntriesExceeded, readLimits.MaximumEntries));
            }

            try
            {
                archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
            {
                await DisposeAsync(copy);

                return ArchiveReadResult.Refused(ArchiveImportMessages.NotAZip);
            }

            var reader = new ArchiveReader(archive, copy, readLimits);
            try
            {
                reader.Validate();
            }
            catch (ArchiveRefusalException refusal)
            {
                reader.Dispose();

                return ArchiveReadResult.Refused(refusal.Reason);
            }

            return new ArchiveReadResult(reader, null);
        }
        catch
        {
            archive?.Dispose();
            await DisposeAsync(copy);
            throw;
        }
    }

    /// <summary>
    ///     The records of a restored part. A part whose document cannot be read, declares another schema version or
    ///     holds another number of records than the manifest counts is refused, naming it. The part is parsed as a
    ///     stream, one record at a time, and refused as soon as it holds one record more than counted: what a part
    ///     holds past its count is never parsed.
    /// </summary>
    public JsonArray ReadRecords(string part)
    {
        if (!parts.TryGetValue(part, out var listed))
        {
            return [];
        }

        var path = listed.Path;
        try
        {
            using var stream = OpenEntry(path, isData: true);

            return new PartParser(stream, part, path, listed.Count, limits.MaximumRecordBytes).Parse();
        }
        catch (JsonException exception)
        {
            throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, exception.Message);
        }
    }

    /// <summary>The entry at an archive path, or <see langword="null" /> when the archive has none.</summary>
    public ZipArchiveEntry? FindEntry(string path) => entries.GetValueOrDefault(path);

    /// <summary>
    ///     Opens an entry through a stream that counts what it inflates against the read limits and checks the
    ///     entry's length and checksum at its end; a breach or a corrupt entry is a refusal naming the file.
    /// </summary>
    public ArchiveEntryStream OpenEntry(string path, bool isData)
    {
        var entry = FindEntry(path) ?? throw Refusal(ArchiveImportMessages.AttachmentFileMissing, path);
        if (entry.IsEncrypted)
        {
            throw Refusal(ArchiveImportMessages.EntryCorrupt, path);
        }

        Stream inner;
        try
        {
            inner = entry.Open();
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            throw Refusal(ArchiveImportMessages.EntryCorrupt, path);
        }

        return new ArchiveEntryStream(inner, entry, path, count => Consume(path, count, isData));
    }

    public void Dispose()
    {
        archive.Dispose();
        ownedCopy?.Dispose();
    }

    private void Consume(string path, long count, bool isData)
    {
        totalRead += count;
        if (totalRead > limits.MaximumTotalBytes)
        {
            throw Refusal(ArchiveImportMessages.ArchiveSizeExceeded, path, limits.MaximumTotalBytes);
        }

        if (!isData)
        {
            return;
        }

        dataRead += count;
        if (dataRead > limits.MaximumDataBytes)
        {
            throw Refusal(ArchiveImportMessages.DataSizeExceeded, path, limits.MaximumDataBytes);
        }
    }

    private void Validate()
    {
        IReadOnlyCollection<ZipArchiveEntry> all;
        try
        {
            all = archive.Entries;
        }
        catch (InvalidDataException)
        {
            throw Refusal(ArchiveImportMessages.NotAZip);
        }

        long declaredTotal = 0;
        foreach (var entry in all)
        {
            if (entries.Count >= limits.MaximumEntries)
            {
                throw Refusal(ArchiveImportMessages.EntriesExceeded, limits.MaximumEntries);
            }

            if (!entries.TryAdd(entry.FullName, entry))
            {
                throw Refusal(ArchiveImportMessages.EntryDuplicated, entry.FullName);
            }

            declaredTotal += entry.Length;
            if (declaredTotal > limits.MaximumTotalBytes)
            {
                throw Refusal(ArchiveImportMessages.ArchiveSizeExceeded, entry.FullName, limits.MaximumTotalBytes);
            }
        }

        var manifest = ReadManifest();
        var archiveType = manifest["archiveType"] is JsonValue type && type.TryGetValue<string>(out var text)
            ? text
            : manifest["archiveType"]?.ToJsonString() ?? "(none)";
        if (archiveType != ArchiveType)
        {
            throw Refusal(ArchiveImportMessages.ArchiveTypeUnsupported, archiveType);
        }

        var version = SchemaVersionOf(manifest);
        if (version != SchemaVersion.ToString(CultureInfo.InvariantCulture))
        {
            throw Refusal(ArchiveImportMessages.SchemaVersionUnsupported, ManifestPath, version);
        }

        RefuseUnknownFields(manifest, ManifestPath, ManifestFields);
        if (manifest["parts"] is not JsonArray listed)
        {
            throw Refusal(ArchiveImportMessages.ManifestUnreadable, "no parts list");
        }

        var declaredData = entries[ManifestPath].Length;
        long counted = 0;
        foreach (var part in listed)
        {
            if (part is not JsonObject item ||
                !TryString(item["name"], out var name) ||
                !TryString(item["path"], out var path))
            {
                throw Refusal(ArchiveImportMessages.ManifestUnreadable, "a part without a name or path");
            }

            RefuseUnknownFields(item, $"{ManifestPath} (part {name})", PartItemFields);

            // Parts a restore never reads may be present or absent.
            if (!ArchiveRestoreOrder.RestoredNames.Contains(name))
            {
                continue;
            }

            if (item["count"] is not JsonValue countValue || !countValue.TryGetValue<int>(out var count) || count < 0)
            {
                throw Refusal(ArchiveImportMessages.ManifestUnreadable, $"the part {name} has no record count");
            }

            // Checked before any part is parsed, so an archive counting millions of records is refused unread.
            counted += count;
            if (counted > limits.MaximumRecords)
            {
                throw Refusal(ArchiveImportMessages.RecordsExceeded, limits.MaximumRecords);
            }

            var entry = FindEntry(path) ?? throw Refusal(ArchiveImportMessages.PartMissing, name, path);
            if (!parts.TryAdd(name, (path, count)))
            {
                throw Refusal(ArchiveImportMessages.ManifestUnreadable, $"the part {name} is listed twice");
            }

            declaredData += entry.Length;
            if (declaredData > limits.MaximumDataBytes)
            {
                throw Refusal(ArchiveImportMessages.DataSizeExceeded, path, limits.MaximumDataBytes);
            }
        }

        // Both sides write every part: a manifest that leaves one out is truncated, and in replace mode the
        // records it left out would be lost without a word.
        foreach (var name in ArchiveRestoreOrder.RestoredNames.Order(StringComparer.Ordinal))
        {
            if (!parts.ContainsKey(name))
            {
                throw Refusal(ArchiveImportMessages.PartUnlisted, name);
            }
        }

        var attachments = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attachment in manifest["attachments"] as JsonArray ?? [])
        {
            if (!TryString(attachment, out var path))
            {
                throw Refusal(ArchiveImportMessages.ManifestUnreadable, "an attachment path that is not a string");
            }

            if (FindEntry(path) is null)
            {
                throw Refusal(ArchiveImportMessages.AttachmentFileMissing, path);
            }

            attachments.Add(path);
        }

        var missing = new HashSet<Guid>();
        foreach (var item in manifest["missingAttachments"] as JsonArray ?? [])
        {
            if (!TryString(item, out var identifier) || !Guid.TryParse(identifier, out var id))
            {
                throw Refusal(ArchiveImportMessages.ManifestUnreadable, "a missing attachment that is not an identifier");
            }

            missing.Add(id);
        }

        Attachments = attachments;
        MissingAttachments = missing;
    }

    private JsonObject ReadManifest()
    {
        var entry = FindEntry(ManifestPath) ?? throw Refusal(ArchiveImportMessages.ManifestMissing);

        // The entry's stream holds it to its declared length, so the bytes parsed are within the limit too.
        if (entry.Length > limits.MaximumManifestBytes)
        {
            throw Refusal(ArchiveImportMessages.ManifestSizeExceeded, limits.MaximumManifestBytes);
        }

        if (entry.Length > limits.MaximumDataBytes)
        {
            throw Refusal(ArchiveImportMessages.DataSizeExceeded, ManifestPath, limits.MaximumDataBytes);
        }

        try
        {
            using var stream = OpenEntry(ManifestPath, isData: true);

            return JsonNode.Parse(stream) as JsonObject ??
                throw Refusal(ArchiveImportMessages.ManifestUnreadable, "not a JSON object");
        }
        catch (JsonException exception)
        {
            throw Refusal(ArchiveImportMessages.ManifestUnreadable, exception.Message);
        }
    }

    // A field this server does not know was written by a newer version, whose meaning a restore cannot keep.
    private static void RefuseUnknownFields(JsonObject document, string path, IReadOnlySet<string> known)
    {
        var unknown = document.Select(item => item.Key).FirstOrDefault(name => !known.Contains(name));
        if (unknown is not null)
        {
            throw Refusal(ArchiveImportMessages.DocumentFieldUnknown, path, unknown);
        }
    }

    private static string SchemaVersionOf(JsonObject document) =>
        document["schemaVersion"] is JsonValue value && value.TryGetValue<int>(out var version)
            ? version.ToString(CultureInfo.InvariantCulture)
            : document["schemaVersion"]?.ToJsonString() ?? "(none)";

    private static bool TryString(JsonNode? node, out string value)
    {
        value = string.Empty;
        if (node is not JsonValue scalar || !scalar.TryGetValue<string>(out var text) || string.IsNullOrEmpty(text))
        {
            return false;
        }

        value = text;

        return true;
    }

    private static async Task DisposeAsync(Stream? stream)
    {
        if (stream is not null)
        {
            await stream.DisposeAsync();
        }
    }

    private static ArchiveRefusalException Refusal(string template, params object?[] values) =>
        new(Format(template, values));

    private static string Format(string template, params object?[] values) =>
        string.Format(CultureInfo.InvariantCulture, template, values);

    /// <summary>
    ///     Reads a part document, <c>{"schemaVersion": 1, "records": [...]}</c>, from its entry a buffer at a time.
    ///     Each record is parsed alone once its bytes are all in the buffer, which grows only to hold the largest
    ///     record; the whole document is never held. Reading goes on to the entry's end, so its length and checksum
    ///     are checked, unless the part is refused first.
    /// </summary>
    private sealed class PartParser(Stream stream, string part, string path, int count, int maximumRecordBytes)
    {
        private const int InitialBuffer = 64 * 1024;

        // A record at the limit fits with the separators and white space around it; past this the buffer stops growing.
        private readonly int maximumBuffer = maximumRecordBytes + InitialBuffer;

        private readonly JsonArray records = [];
        private byte[] buffer = new byte[InitialBuffer];
        private int start;
        private int end;
        private bool final;
        private JsonReaderState state;
        private Position position = Position.Root;
        private bool sawVersion;
        private bool sawRecords;
        private string? property;

        private enum Position
        {
            Root,
            Fields,
            FieldValue,
            Records,
            Done
        }

        public JsonArray Parse()
        {
            Fill();
            while (true)
            {
                var reader = new Utf8JsonReader(buffer.AsSpan(start, end - start), final, state);
                var progressed = Step(ref reader);
                start += (int)reader.BytesConsumed;
                state = reader.CurrentState;
                if (progressed)
                {
                    continue;
                }

                if (final)
                {

                    break;
                }

                Fill();
            }

            if (!sawVersion)
            {
                throw Refusal(ArchiveImportMessages.SchemaVersionUnsupported, path, "(none)");
            }

            if (!sawRecords)
            {
                throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, "no records list");
            }

            if (records.Count != count)
            {
                throw Refusal(ArchiveImportMessages.PartCountMismatch, part, count, path, records.Count);
            }

            return records;
        }

        // Reads what the buffer holds; answers false when the next token or record needs more bytes, or none are
        // left. The reader is left after the last token taken, so its consumed bytes are dropped from the buffer.
        private bool Step(ref Utf8JsonReader reader)
        {
            var taken = false;
            while (true)
            {
                if (position is Position.FieldValue or Position.Records)
                {
                    var checkpoint = reader;
                    if (!reader.Read())
                    {
                        reader = checkpoint;

                        return taken;
                    }

                    if (position == Position.Records && reader.TokenType == JsonTokenType.EndArray)
                    {
                        position = Position.Fields;
                        taken = true;

                        continue;
                    }

                    // The records list is entered, not skipped whole: its records are read one at a time.
                    if (position == Position.FieldValue && property == "records" && !sawRecords &&
                        reader.TokenType == JsonTokenType.StartArray)
                    {
                        sawRecords = true;
                        position = Position.Records;
                        taken = true;

                        continue;
                    }

                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
                    {
                        reader = checkpoint;

                        return taken;
                    }

                    // Skipped, not parsed: a record of millions of list items is refused before it is materialized.
                    if (reader.BytesConsumed - checkpoint.BytesConsumed > maximumRecordBytes)
                    {
                        throw Refusal(ArchiveImportMessages.RecordSizeExceeded, part, path, maximumRecordBytes);
                    }

                    reader = checkpoint;
                    reader.Read();
                    if (position == Position.Records)
                    {
                        Record(ref reader);
                    }
                    else
                    {
                        Field(ref reader);
                    }

                    taken = true;

                    continue;
                }

                if (!reader.Read())
                {
                    return taken;
                }

                taken = true;
                switch (position)
                {
                    case Position.Root when reader.TokenType == JsonTokenType.StartObject:
                        position = Position.Fields;

                        break;
                    case Position.Root:
                        throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, "not a JSON object");
                    case Position.Fields when reader.TokenType == JsonTokenType.PropertyName:
                        property = reader.GetString();
                        position = Position.FieldValue;

                        break;
                    case Position.Fields:
                        // The document's closing brace: what may follow is white space, which the reader checks.
                        position = Position.Done;

                        break;
                    default:
                        throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, "content after the document");
                }
            }
        }

        private void Field(ref Utf8JsonReader reader)
        {
            position = Position.Fields;
            switch (property)
            {
                case "schemaVersion" when !sawVersion:
                    sawVersion = true;
                    var version = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number)
                        ? number.ToString(CultureInfo.InvariantCulture)
                        : JsonNode.Parse(ref reader)?.ToJsonString() ?? "null";
                    if (version != SchemaVersion.ToString(CultureInfo.InvariantCulture))
                    {
                        throw Refusal(ArchiveImportMessages.SchemaVersionUnsupported, path, version);
                    }

                    break;
                case "records" when !sawRecords:
                    throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, "no records list");
                case "schemaVersion" or "records":
                    throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, $"{property} given twice");
                default:
                    throw Refusal(ArchiveImportMessages.DocumentFieldUnknown, path, property);
            }
        }

        private void Record(ref Utf8JsonReader reader)
        {
            if (records.Count == count)
            {
                throw Refusal(ArchiveImportMessages.PartCountExceeded, part, count, path);
            }

            records.Add(JsonNode.Parse(ref reader));
        }

        // Moves what is left to the buffer's start, grows it when a record fills it, and reads more of the entry.
        private void Fill()
        {
            var left = end - start;
            if (left == buffer.Length)
            {
                if (buffer.Length >= maximumBuffer)
                {
                    throw Refusal(ArchiveImportMessages.RecordSizeExceeded, part, path, maximumRecordBytes);
                }

                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, maximumBuffer));
            }
            else if (start > 0)
            {
                Buffer.BlockCopy(buffer, start, buffer, 0, left);
            }

            start = 0;
            end = left;
            while (end < buffer.Length)
            {
                var read = stream.Read(buffer, end, buffer.Length - end);
                if (read == 0)
                {
                    final = true;

                    return;
                }

                end += read;
            }
        }
    }
}

/// <summary>
///     One entry of an archive as it is inflated: every read is counted against the archive's limits and the entry's
///     declared length, and at its end the bytes must match the declared length and checksum. A breach, a corrupt
///     entry or an unsupported compression is a refusal naming the file, kept in <see cref="Refusal" /> in case the
///     consumer (an object store) wraps it.
/// </summary>
public sealed class ArchiveEntryStream : Stream
{
    private readonly Stream inner;
    private readonly ZipArchiveEntry entry;
    private readonly string path;
    private readonly Action<long> consume;
    private uint crc = 0xFFFFFFFFu;
    private bool verified;

    internal ArchiveEntryStream(Stream inner, ZipArchiveEntry entry, string path, Action<long> consume)
    {
        this.inner = inner;
        this.entry = entry;
        this.path = path;
        this.consume = consume;
    }

    public long BytesRead { get; private set; }

    public ArchiveRefusalException? Refusal { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;

    /// <summary>The declared length, so a consumer that wants a content length has one.</summary>
    public override long Length => entry.Length;

    public override long Position
    {
        get => BytesRead;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int read;
        try
        {
            read = inner.Read(buffer);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            throw Fail(ArchiveImportMessages.EntryCorrupt);
        }

        return Account(buffer[..read]);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read;
        try
        {
            read = await inner.ReadAsync(buffer, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            throw Fail(ArchiveImportMessages.EntryCorrupt);
        }

        return Account(buffer.Span[..read]);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private int Account(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
        {
            Verify();

            return 0;
        }

        BytesRead += bytes.Length;
        if (BytesRead > entry.Length)
        {
            throw Fail(ArchiveImportMessages.EntryCorrupt);
        }

        try
        {
            consume(bytes.Length);
        }
        catch (ArchiveRefusalException refusal)
        {
            Refusal = refusal;
            throw;
        }

        foreach (var value in bytes)
        {
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return bytes.Length;
    }

    private void Verify()
    {
        if (verified)
        {
            return;
        }

        verified = true;
        if (BytesRead != entry.Length || (crc ^ 0xFFFFFFFFu) != entry.Crc32)
        {
            throw Fail(ArchiveImportMessages.EntryCorrupt);
        }
    }

    private ArchiveRefusalException Fail(string template)
    {
        Refusal = new ArchiveRefusalException(string.Format(CultureInfo.InvariantCulture, template, path));

        return Refusal;
    }

    private static readonly uint[] Crc32Table = Enumerable.Range(0, 256)
        .Select(index =>
        {
            var value = (uint)index;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            return value;
        })
        .ToArray();
}

public sealed record ArchiveReadResult(ArchiveReader? Reader, string? Reason)
{
    public static ArchiveReadResult Refused(string reason) => new(null, reason);
}

/// <summary>A refusal of the archive (FR-EX-21): the reason names the part or file at fault.</summary>
public sealed class ArchiveRefusalException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>
///     Counts a ZIP's entries without reading its directory into memory: the count its end-of-central-directory record
///     (or the Zip64 one) declares, and the records a walk of the directory finds, stopping past a limit. The larger
///     wins, so an end record that understates the count does not let a huge directory through.
/// </summary>
internal static class ZipCentralDirectory
{
    private const uint EndSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EndSignature = 0x06064b50;
    private const int EndSize = 22;
    private const int LocatorSize = 20;
    private const int Zip64EndSize = 56;
    private const uint DirectorySignature = 0x02014b50;
    private const int DirectoryRecordSize = 46;

    /// <summary>
    ///     The entry count, or <see langword="null" /> when the stream has no end record. The directory walk stops once
    ///     it has counted more than <paramref name="stopAfter" /> records.
    /// </summary>
    public static long? ReadEntryCount(Stream archive, long stopAfter = long.MaxValue)
    {
        var end = ReadEnd(archive);
        if (end is null)
        {
            return null;
        }

        var (declared, directoryOffset, directorySize) = end.Value;

        return Math.Max(declared, WalkDirectory(archive, directoryOffset, directorySize, stopAfter));
    }

    // Counts the directory's records from their headers alone, up to one past the limit.
    private static long WalkDirectory(Stream archive, long offset, long size, long stopAfter)
    {
        if (offset < 0 || size <= 0 || offset > archive.Length || size > archive.Length - offset)
        {
            return 0;
        }

        long count = 0;
        var position = offset;
        var header = new byte[DirectoryRecordSize];
        while (position + DirectoryRecordSize <= offset + size && count <= stopAfter)
        {
            archive.Position = position;
            archive.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != DirectorySignature)
            {

                break;
            }

            count++;
            position += DirectoryRecordSize +
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28)) +
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30)) +
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32));
        }

        return count;
    }

    private static (long Count, long DirectoryOffset, long DirectorySize)? ReadEnd(Stream archive)
    {
        if (!archive.CanSeek || archive.Length < EndSize)
        {
            return null;
        }

        // The end record sits near the end, followed by a comment of at most 65 535 bytes. Like .NET's reader, the last
        // signature whose comment fits in the file is taken, so trailing bytes cannot hide the record from this check.
        var tailLength = (int)Math.Min(archive.Length, EndSize + ushort.MaxValue);
        var tailStart = archive.Length - tailLength;
        var tail = ReadAt(archive, tailStart, tailLength);
        for (var at = tailLength - EndSize; at >= 0; at--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at)) != EndSignature ||
                at + EndSize + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(at + 20)) > tailLength)
            {
                continue;
            }

            long count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(at + 10));
            long directorySize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 12));
            long directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 16));
            var locatorAt = tailStart + at - LocatorSize;
            var marked = count == ushort.MaxValue || directorySize == uint.MaxValue || directoryOffset == uint.MaxValue;
            if (!marked || locatorAt < 0)
            {
                return (count, directoryOffset, directorySize);
            }

            // A marked field may be the real value, or the mark that the Zip64 end record holds it.
            var locator = ReadAt(archive, locatorAt, LocatorSize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != Zip64LocatorSignature)
            {
                return (count, directoryOffset, directorySize);
            }

            var zip64At = BinaryPrimitives.ReadUInt64LittleEndian(locator.AsSpan(8));
            if (archive.Length < Zip64EndSize || zip64At > (ulong)(archive.Length - Zip64EndSize))
            {
                return null;
            }

            var zip64 = ReadAt(archive, (long)zip64At, Zip64EndSize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(zip64) != Zip64EndSignature)
            {
                return null;
            }

            return (
                Clamp(BinaryPrimitives.ReadUInt64LittleEndian(zip64.AsSpan(32))),
                Clamp(BinaryPrimitives.ReadUInt64LittleEndian(zip64.AsSpan(48))),
                Clamp(BinaryPrimitives.ReadUInt64LittleEndian(zip64.AsSpan(40))));
        }

        return null;
    }

    private static long Clamp(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

    private static byte[] ReadAt(Stream archive, long position, int length)
    {
        var buffer = new byte[length];
        archive.Position = position;
        archive.ReadExactly(buffer);

        return buffer;
    }
}
