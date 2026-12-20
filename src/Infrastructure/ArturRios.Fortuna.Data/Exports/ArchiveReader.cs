using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Shared.Messages;

namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     Opens a personal-data archive and checks what can be checked before any record is read: that it is a ZIP,
///     that its manifest is one of ours at schema version 1, and that every restored part and every attachment file
///     the manifest lists is there (docs/archive-format.md, "Rules a restore applies").
/// </summary>
public sealed class ArchiveReader : IDisposable
{
    private const string ManifestPath = "manifest.json";
    private const string ArchiveType = "fortuna-personal-data";
    private const int SchemaVersion = 1;

    private readonly ZipArchive archive;
    private readonly Stream? ownedCopy;
    private readonly Dictionary<string, string> partPaths;

    private ArchiveReader(
        ZipArchive archive,
        Stream? ownedCopy,
        Dictionary<string, string> partPaths,
        IReadOnlySet<Guid> missingAttachments)
    {
        this.archive = archive;
        this.ownedCopy = ownedCopy;
        this.partPaths = partPaths;
        MissingAttachments = missingAttachments;
    }

    /// <summary>The attachments whose file was gone when the archive was built: they restore without one.</summary>
    public IReadOnlySet<Guid> MissingAttachments { get; }

    /// <summary>
    ///     Opens the archive. A stream that cannot seek (an upload, an object-store read) is copied to a temporary
    ///     file first, since a ZIP is read from its end. The caller keeps ownership of <paramref name="content" />.
    /// </summary>
    public static async Task<ArchiveReadResult> OpenAsync(Stream content, CancellationToken cancellationToken)
    {
        Stream? copy = null;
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

        ZipArchive archive;
        try
        {
            archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: copy is null);
        }
        catch (InvalidDataException)
        {
            await DisposeAsync(copy);

            return ArchiveReadResult.Refused(ArchiveImportMessages.NotAZip);
        }

        var refusal = Validate(archive, out var partPaths, out var missingAttachments);
        if (refusal is not null)
        {
            archive.Dispose();
            await DisposeAsync(copy);

            return ArchiveReadResult.Refused(refusal);
        }

        return new ArchiveReadResult(new ArchiveReader(archive, copy, partPaths, missingAttachments), null);
    }

    /// <summary>
    ///     The records of a part, empty when the manifest does not list it. A part whose document cannot be read or
    ///     declares another schema version is refused, naming it.
    /// </summary>
    public JsonArray ReadRecords(string part)
    {
        if (!partPaths.TryGetValue(part, out var path))
        {
            return [];
        }

        JsonNode? document;
        try
        {
            using var stream = archive.GetEntry(path)!.Open();
            document = JsonNode.Parse(stream);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            throw new ArchiveRefusalException(Format(ArchiveImportMessages.PartUnreadable, part, path, exception.Message));
        }

        if (document is not JsonObject root)
        {
            throw new ArchiveRefusalException(Format(ArchiveImportMessages.PartUnreadable, part, path, "not a JSON object"));
        }

        var version = SchemaVersionOf(root);
        if (version != SchemaVersion.ToString(CultureInfo.InvariantCulture))
        {
            throw new ArchiveRefusalException(Format(ArchiveImportMessages.SchemaVersionUnsupported, path, version));
        }

        if (root["records"] is not JsonArray records)
        {
            throw new ArchiveRefusalException(Format(ArchiveImportMessages.PartUnreadable, part, path, "no records list"));
        }

        root.Remove("records");

        return records;
    }

    /// <summary>The entry at an archive path, or <see langword="null" /> when the archive has none.</summary>
    public ZipArchiveEntry? FindEntry(string path) => archive.GetEntry(path);

    public void Dispose()
    {
        archive.Dispose();
        ownedCopy?.Dispose();
    }

    private static string? Validate(
        ZipArchive archive,
        out Dictionary<string, string> partPaths,
        out IReadOnlySet<Guid> missingAttachments)
    {
        partPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        missingAttachments = new HashSet<Guid>();
        var entry = archive.GetEntry(ManifestPath);
        if (entry is null)
        {
            return ArchiveImportMessages.ManifestMissing;
        }

        JsonObject manifest;
        try
        {
            using var stream = entry.Open();
            if (JsonNode.Parse(stream) is not JsonObject parsed)
            {
                return Format(ArchiveImportMessages.ManifestUnreadable, "not a JSON object");
            }

            manifest = parsed;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return Format(ArchiveImportMessages.ManifestUnreadable, exception.Message);
        }

        var archiveType = manifest["archiveType"] is JsonValue type && type.TryGetValue<string>(out var text)
            ? text
            : manifest["archiveType"]?.ToJsonString() ?? "(none)";
        if (archiveType != ArchiveType)
        {
            return Format(ArchiveImportMessages.ArchiveTypeUnsupported, archiveType);
        }

        var version = SchemaVersionOf(manifest);
        if (version != SchemaVersion.ToString(CultureInfo.InvariantCulture))
        {
            return Format(ArchiveImportMessages.SchemaVersionUnsupported, ManifestPath, version);
        }

        if (manifest["parts"] is not JsonArray parts)
        {
            return Format(ArchiveImportMessages.ManifestUnreadable, "no parts list");
        }

        foreach (var part in parts)
        {
            if (part is not JsonObject item ||
                !TryString(item["name"], out var name) ||
                !TryString(item["path"], out var path))
            {
                return Format(ArchiveImportMessages.ManifestUnreadable, "a part without a name or path");
            }

            // Parts a restore never reads may be present or absent.
            if (!ArchiveRestoreOrder.RestoredNames.Contains(name))
            {
                continue;
            }

            if (archive.GetEntry(path) is null)
            {
                return Format(ArchiveImportMessages.PartMissing, name, path);
            }

            if (!partPaths.TryAdd(name, path))
            {
                return Format(ArchiveImportMessages.ManifestUnreadable, $"the part {name} is listed twice");
            }
        }

        foreach (var attachment in manifest["attachments"] as JsonArray ?? [])
        {
            if (!TryString(attachment, out var path))
            {
                return Format(ArchiveImportMessages.ManifestUnreadable, "an attachment path that is not a string");
            }

            if (archive.GetEntry(path) is null)
            {
                return Format(ArchiveImportMessages.AttachmentFileMissing, path);
            }
        }

        var missing = new HashSet<Guid>();
        foreach (var item in manifest["missingAttachments"] as JsonArray ?? [])
        {
            if (!TryString(item, out var identifier) || !Guid.TryParse(identifier, out var id))
            {
                return Format(ArchiveImportMessages.ManifestUnreadable, "a missing attachment that is not an identifier");
            }

            missing.Add(id);
        }

        missingAttachments = missing;

        return null;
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

    private static string Format(string template, params object?[] values) =>
        string.Format(CultureInfo.InvariantCulture, template, values);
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
