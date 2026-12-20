using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Shared.Messages;

namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     How much of an archive a restore reads. The limits are checked on the sizes the ZIP declares, for an early
///     refusal, and on the bytes actually inflated, since the declared sizes may lie.
/// </summary>
public sealed record ArchiveReadLimits(
    int MaximumEntries = 100_000,
    long MaximumDataBytes = 512L * 1024 * 1024,
    long MaximumTotalBytes = 4L * 1024 * 1024 * 1024)
{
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

            try
            {
                archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
            {
                await DisposeAsync(copy);

                return ArchiveReadResult.Refused(ArchiveImportMessages.NotAZip);
            }

            var reader = new ArchiveReader(archive, copy, limits ?? ArchiveReadLimits.Default);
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
    ///     holds another number of records than the manifest counts is refused, naming it.
    /// </summary>
    public JsonArray ReadRecords(string part)
    {
        if (!parts.TryGetValue(part, out var listed))
        {
            return [];
        }

        var path = listed.Path;
        JsonNode? document;
        try
        {
            using var stream = OpenEntry(path, isData: true);
            document = JsonNode.Parse(stream);
        }
        catch (JsonException exception)
        {
            throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, exception.Message);
        }

        if (document is not JsonObject root)
        {
            throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, "not a JSON object");
        }

        var version = SchemaVersionOf(root);
        if (version != SchemaVersion.ToString(CultureInfo.InvariantCulture))
        {
            throw Refusal(ArchiveImportMessages.SchemaVersionUnsupported, path, version);
        }

        if (root["records"] is not JsonArray records)
        {
            throw Refusal(ArchiveImportMessages.PartUnreadable, part, path, "no records list");
        }

        if (records.Count != listed.Count)
        {
            throw Refusal(ArchiveImportMessages.PartCountMismatch, part, listed.Count, path, records.Count);
        }

        root.Remove("records");

        return records;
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
        long declaredTotal = 0;
        foreach (var entry in archive.Entries)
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

        if (manifest["parts"] is not JsonArray listed)
        {
            throw Refusal(ArchiveImportMessages.ManifestUnreadable, "no parts list");
        }

        var declaredData = entries[ManifestPath].Length;
        foreach (var part in listed)
        {
            if (part is not JsonObject item ||
                !TryString(item["name"], out var name) ||
                !TryString(item["path"], out var path))
            {
                throw Refusal(ArchiveImportMessages.ManifestUnreadable, "a part without a name or path");
            }

            // Parts a restore never reads may be present or absent.
            if (!ArchiveRestoreOrder.RestoredNames.Contains(name))
            {
                continue;
            }

            if (item["count"] is not JsonValue countValue || !countValue.TryGetValue<int>(out var count) || count < 0)
            {
                throw Refusal(ArchiveImportMessages.ManifestUnreadable, $"the part {name} has no record count");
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
        new(string.Format(CultureInfo.InvariantCulture, template, values));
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
