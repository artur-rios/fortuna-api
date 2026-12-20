using System.IO.Compression;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Shared.Exports;

namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     Reads the attachment sizes an archive declares, for the quota (FR-BL-14): at the request from the ZIP's central
///     directory alone, and in the job from the archive's attachment records, within the same read limits as a restore.
/// </summary>
public sealed class PersonalDataArchiveInspector(ArchiveReadLimits limits) : IPersonalDataArchiveInspector
{
    private const string AttachmentsFolder = "attachments/";

    public long? DeclaredAttachmentBytes(Stream archive)
    {
        if (!archive.CanSeek)
        {
            throw new ArgumentException("The archive must be seekable.", nameof(archive));
        }

        try
        {
            // An archive of more entries than a restore reads is refused by it; its directory is not read here.
            var entries = ZipCentralDirectory.ReadEntryCount(archive, limits.MaximumEntries);
            archive.Position = 0;
            if (entries is null || entries > limits.MaximumEntries)
            {
                return null;
            }

            using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.StartsWith(AttachmentsFolder, StringComparison.Ordinal))
                {
                    total = SaturatingAdd(total, entry.Length);
                }
            }

            return total;
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IOException)
        {
            return null;
        }
        finally
        {
            archive.Position = 0;
        }
    }

    public async Task<long?> RecordedAttachmentBytesAsync(Stream archive, CancellationToken cancellationToken)
    {
        var opened = await ArchiveReader.OpenAsync(archive, limits, cancellationToken);
        using var reader = opened.Reader;
        if (reader is null)
        {
            return null;
        }

        try
        {
            long total = 0;
            foreach (var record in reader.ReadRecords(PersonalDataArchiveCoverage.Attachments.Name))
            {
                if (record is not JsonObject attachment ||
                    !TryGuid(attachment["publicId"], out var publicId) ||
                    reader.MissingAttachments.Contains(publicId) ||
                    !TryLong(attachment["sizeInBytes"], out var size) ||
                    size <= 0)
                {
                    // A record the restore refuses, or one without a file, stores nothing.
                    continue;
                }

                total = SaturatingAdd(total, size);
            }

            return total;
        }
        catch (ArchiveRefusalException)
        {
            return null;
        }
    }

    private static long SaturatingAdd(long total, long value) =>
        value > long.MaxValue - total ? long.MaxValue : total + value;

    private static bool TryGuid(JsonNode? node, out Guid value)
    {
        value = Guid.Empty;

        return node is JsonValue json && json.TryGetValue<string>(out var text) && Guid.TryParse(text, out value);
    }

    private static bool TryLong(JsonNode? node, out long value)
    {
        value = 0;

        return node is JsonValue json && json.TryGetValue(out value);
    }
}
