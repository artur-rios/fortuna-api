using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArturRios.Fortuna.Data.Tests.Exports;

/// <summary>
/// Compares two personal-data archives part by part. Generation and expiry times are ignored,
/// the parts a restore never reads are left out, and records are sorted by identifier, so two
/// archives of the same account compare equal however they were written. Imported records are
/// numbered per archive, so they are renumbered canonically on both sides before comparing.
/// </summary>
internal static partial class ArchiveComparer
{
    public static readonly IReadOnlySet<string> NeverRestored = new HashSet<string>(StringComparer.Ordinal)
    {
        "local-account",
        "connections",
        "connection-resources",
        "processing-consents",
        "audit-entries",
        "export-history"
    };

    // Money and rates are decimal strings whose trailing zeros carry no meaning ("5000.0" is
    // "5000"; the scale differs by provider); instants are compared as instants.
    private static readonly HashSet<string> DecimalFields = new(StringComparer.Ordinal)
    {
        "amount", "openingBalance", "creditLimit", "previousBalance", "paymentsReceived", "purchaseTotal",
        "foreignTaxTotal", "otherEntries", "amountDue", "value", "totalAmount", "targetAmount",
        "originalAmount", "appliedRate"
    };

    // Fields that name the owner or the API's object store: restoring into another account
    // changes them (docs/archive-format.md).
    private static readonly string[] OwnerFields = ["userId", "storageKey"];

    // A profile is restored for its display name and display currency only.
    private static readonly string[] RestoredProfileFields = ["displayName", "displayCurrencyCode"];

    private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };

    /// <summary>The differences between the archives; empty when they are equivalent.</summary>
    public static IReadOnlyList<string> Compare(byte[] expected, byte[] actual)
    {
        var left = Read(expected);
        var right = Read(actual);
        var nullConnections = NullConnections(right);
        var leftFiles = Normalize(left, nullConnections);
        var rightFiles = Normalize(right, nullConnections);
        var differences = new List<string>();
        foreach (var key in leftFiles.Keys.Union(rightFiles.Keys).Order(StringComparer.Ordinal))
        {
            if (!leftFiles.TryGetValue(key, out var leftValue))
            {
                differences.Add($"{key}: only in the actual archive");
            }
            else if (!rightFiles.TryGetValue(key, out var rightValue))
            {
                differences.Add($"{key}: only in the expected archive");
            }
            else if (leftValue != rightValue)
            {
                differences.Add($"{key}: differs{Environment.NewLine}  expected: {Excerpt(leftValue)}{Environment.NewLine}  actual:   {Excerpt(rightValue)}");
            }
        }

        return differences;
    }

    private static string Excerpt(string value) => value.Length <= 600 ? value : value[..600] + "...";

    private static Dictionary<string, byte[]> Read(byte[] content)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var archive = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            files[entry.FullName] = buffer.ToArray();
        }

        return files;
    }

    // A restore never keeps a connection, so an actual job without one matches any expected one.
    private static HashSet<string> NullConnections(Dictionary<string, byte[]> files)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!files.TryGetValue("data/import-jobs.json", out var bytes) ||
            JsonNode.Parse(bytes)?["records"] is not JsonArray records)
        {
            return result;
        }

        foreach (var record in records.OfType<JsonObject>())
        {
            if (record["publicId"] is JsonValue id && record.ContainsKey("connectionId") && record["connectionId"] is null)
            {
                result.Add(id.ToString());
            }
        }

        return result;
    }

    // One canonical string per file, keyed by its path in the archive.
    private static Dictionary<string, string> Normalize(
        Dictionary<string, byte[]> files,
        HashSet<string> nullConnections)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        var importedIds = ImportedRecordNumbers(files);
        foreach (var (name, bytes) in files)
        {
            if (name == "manifest.json")
            {
                output[name] = NormalizeManifest(bytes);
            }
            else if (name.StartsWith("data/", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
            {
                if (!NeverRestored.Contains(PartName(name)))
                {
                    output[name] = NormalizeRecords(bytes, PartName(name), importedIds, nullConnections);
                }
            }
            else if (name.StartsWith("schemas/", StringComparison.Ordinal))
            {
                if (!NeverRestored.Contains(PartName(name)))
                {
                    output[name] = Canonical(JsonNode.Parse(bytes));
                }
            }
            else
            {
                output[name] = Convert.ToBase64String(bytes);
            }
        }

        return output;
    }

    // The integer key of an imported record is local to its archive: number the records in a
    // canonical order (job, external id, payload, then the rest) and use that number on both
    // the records and the transactions that name them.
    private static Dictionary<string, string> ImportedRecordNumbers(Dictionary<string, byte[]> files)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!files.TryGetValue("data/imported-records.json", out var bytes) ||
            JsonNode.Parse(bytes)?["records"] is not JsonArray records)
        {
            return map;
        }

        string Key(JsonObject record, string name) =>
            record[name] is null ? string.Empty : record[name]!.ToJsonString();

        var ordered = records.OfType<JsonObject>()
            .OrderBy(record => Key(record, "importJobId"), StringComparer.Ordinal)
            .ThenBy(record => Key(record, "externalId"), StringComparer.Ordinal)
            .ThenBy(record => record["rawPayload"] is null ? string.Empty : Canonical(record["rawPayload"], opaque: true), StringComparer.Ordinal)
            .ThenBy(record => Key(record, "outcome"), StringComparer.Ordinal)
            .ThenBy(record => Key(record, "amount"), StringComparer.Ordinal)
            .ThenBy(record => Key(record, "occurredOn"), StringComparer.Ordinal)
            .ThenBy(record => Key(record, "rejectionReason"), StringComparer.Ordinal);
        var number = 0;
        foreach (var record in ordered)
        {
            if (IsInteger(record["id"]))
            {
                map[record["id"]!.ToJsonString()] = (++number).ToString(CultureInfo.InvariantCulture);
            }
        }

        return map;
    }

    private static bool IsInteger(JsonNode? node) =>
        node is JsonValue value && (value.TryGetValue<long>(out _) || value.TryGetValue<int>(out _));

    private static string PartName(string path)
    {
        var file = path[(path.LastIndexOf('/') + 1)..];

        return file[..file.IndexOf('.')];
    }

    private static string NormalizeManifest(byte[] bytes)
    {
        var manifest = JsonNode.Parse(bytes)!.AsObject();
        manifest.Remove("generatedAt");
        manifest.Remove("expiresAt");
        if (manifest["parts"] is JsonArray parts)
        {
            manifest["parts"] = new JsonArray(parts
                .Where(part => !NeverRestored.Contains(part!["name"]!.GetValue<string>()))
                .OrderBy(part => part!["name"]!.GetValue<string>(), StringComparer.Ordinal)
                .Select(part => part!.DeepClone())
                .ToArray());
        }

        // A list the manifest lacks stays lacking, which is a difference when the other has it.
        foreach (var name in new[] { "attachments", "missingAttachments" })
        {
            if (manifest[name] is JsonArray list)
            {
                manifest[name] = new JsonArray(list
                    .OrderBy(item => item!.GetValue<string>(), StringComparer.Ordinal)
                    .Select(item => item!.DeepClone())
                    .ToArray());
            }
        }

        return Canonical(manifest);
    }

    private static string NormalizeRecords(
        byte[] bytes,
        string part,
        Dictionary<string, string> importedIds,
        HashSet<string> nullConnections)
    {
        var document = JsonNode.Parse(bytes)!.AsObject();
        var records = document["records"]!.AsArray()
            .Select(record => Reduce(record!.AsObject(), part, importedIds, nullConnections))
            .OrderBy(SortKey, StringComparer.Ordinal)
            .Select(record => Sorted(record))
            .ToArray();
        document["records"] = new JsonArray(records);

        return Canonical(document);
    }

    private static JsonObject Reduce(
        JsonObject record,
        string part,
        Dictionary<string, string> importedIds,
        HashSet<string> nullConnections)
    {
        var reduced = (JsonObject)record.DeepClone();
        if (part == "profile")
        {
            foreach (var key in reduced.Select(item => item.Key).Except(RestoredProfileFields).ToArray())
            {
                reduced.Remove(key);
            }

            return reduced;
        }

        foreach (var key in OwnerFields)
        {
            reduced.Remove(key);
        }

        if (part == "import-jobs" && reduced["publicId"] is JsonValue jobId && nullConnections.Contains(jobId.ToString()))
        {
            reduced.Remove("connectionId");
        }

        var idField = part switch
        {
            "imported-records" => "id",
            "transactions" => "importedRecordId",
            _ => null
        };

        // Only integer keys are renumbered. A key no record owns becomes a sentinel, so it can never
        // collide with a canonical number; any other JSON type stays as written and so differs.
        if (idField is not null && IsInteger(reduced[idField]))
        {
            var raw = reduced[idField]!.ToJsonString();
            reduced[idField] = importedIds.TryGetValue(raw, out var number)
                ? JsonValue.Create(long.Parse(number, CultureInfo.InvariantCulture))
                : JsonValue.Create("unknown-imported-record-" + raw);
        }

        return reduced;
    }

    // Most parts carry publicId; imported records are numbered instead.
    private static string SortKey(JsonNode? record)
    {
        var node = record!.AsObject();
        if (node.TryGetPropertyValue("publicId", out var publicId) && publicId is not null)
        {
            return publicId.ToString();
        }

        return node.TryGetPropertyValue("id", out var id) && id is not null
            ? id.ToJsonString().PadLeft(20, '0')
            : node.ToJsonString();
    }

    // Property order carries no meaning in JSON, nor does the order of a list of references.
    // Under an opaque member (rawPayload) values are never normalised.
    private static JsonNode Sorted(JsonNode node, string? key = null, bool opaque = false)
    {
        opaque |= key == "rawPayload";
        switch (node)
        {
            case JsonObject value:
                {
                    var result = new JsonObject();
                    foreach (var property in value.OrderBy(item => item.Key, StringComparer.Ordinal))
                    {
                        result[property.Key] = property.Value is null ? null : Sorted(property.Value, property.Key, opaque);
                    }

                    return result;
                }
            case JsonArray array:
                {
                    var items = array.Select(item => item is null ? null : Sorted(item, key, opaque));
                    if (!opaque && key is not null && key.EndsWith("Ids", StringComparison.Ordinal))
                    {
                        items = items.OrderBy(item => item?.ToJsonString(), StringComparer.Ordinal);
                    }

                    return new JsonArray(items.ToArray());
                }
            case JsonValue scalar when !opaque && scalar.TryGetValue<string>(out var text):
                return JsonValue.Create(NormalizeText(text, key))!;
            default:
                return node.DeepClone();
        }
    }

    private static string NormalizeText(string text, string? key)
    {
        if (key is not null && DecimalFields.Contains(key) && DecimalPattern().IsMatch(text) &&
            decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
        {
            return number.ToString("0.#############################", CultureInfo.InvariantCulture);
        }

        return InstantPattern().IsMatch(text) &&
               DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)
            ? instant.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)
            : text;
    }

    private static string Canonical(JsonNode? node, bool opaque = false) =>
        node is null ? "null" : Sorted(node, opaque ? "rawPayload" : null).ToJsonString(Compact);

    [GeneratedRegex(@"^-?[0-9]+(?:\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex InstantPattern();
}
