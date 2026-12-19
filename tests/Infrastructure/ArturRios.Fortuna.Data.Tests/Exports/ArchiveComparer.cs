using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArturRios.Fortuna.Data.Tests.Exports;

/// <summary>
/// Compares two personal-data archives part by part. Generation and expiry times are ignored,
/// the parts a restore never reads are left out, and records are sorted by identifier, so two
/// archives of the same account compare equal however they were written.
/// </summary>
internal static class ArchiveComparer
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
    // "5000"); instants are compared as instants, whatever offset or fraction writes them.
    private static readonly HashSet<string> DecimalFields = new(StringComparer.Ordinal)
    {
        "amount", "openingBalance", "creditLimit", "previousBalance", "paymentsReceived", "purchaseTotal",
        "foreignTaxTotal", "otherEntries", "amountDue", "value", "totalAmount", "targetAmount",
        "originalAmount", "appliedRate"
    };

    private static readonly Regex InstantPattern = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$",
        RegexOptions.CultureInvariant);

    // Fields that name the owner or that only the API can carry: restoring into another account
    // changes them, and the core keeps no value for them (docs/archive-format.md, "kept aside").
    private static readonly string[] OwnerAndKeptAsideFields = ["userId", "deletionCascadeId", "storageKey"];

    // A profile is restored for its display name and display currency only.
    private static readonly string[] RestoredProfileFields = ["displayName", "displayCurrencyCode"];

    private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };

    /// <summary>The differences between the archives; empty when they are equivalent.</summary>
    public static IReadOnlyList<string> Compare(byte[] expected, byte[] actual)
    {
        var left = Normalize(expected);
        var right = Normalize(actual);
        var differences = new List<string>();
        foreach (var key in left.Keys.Union(right.Keys).Order(StringComparer.Ordinal))
        {
            if (!left.TryGetValue(key, out var leftValue))
            {
                differences.Add($"{key}: only in the actual archive");
            }
            else if (!right.TryGetValue(key, out var rightValue))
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

    // One canonical string per file, keyed by its path in the archive.
    private static Dictionary<string, string> Normalize(byte[] content)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        using var archive = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            if (name == "manifest.json")
            {
                output[name] = NormalizeManifest(bytes);
            }
            else if (name.StartsWith("data/", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
            {
                if (!NeverRestored.Contains(PartName(name)))
                {
                    output[name] = NormalizeRecords(bytes, PartName(name));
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
        var parts = manifest["parts"]!.AsArray()
            .Where(part => !NeverRestored.Contains(part!["name"]!.GetValue<string>()))
            .OrderBy(part => part!["name"]!.GetValue<string>(), StringComparer.Ordinal)
            .Select(part => part!.DeepClone())
            .ToArray();
        manifest["parts"] = new JsonArray(parts);
        manifest["attachments"] = new JsonArray(manifest["attachments"]!.AsArray()
            .OrderBy(item => item!.GetValue<string>(), StringComparer.Ordinal)
            .Select(item => item!.DeepClone())
            .ToArray());
        manifest["missingAttachments"] = new JsonArray(manifest["missingAttachments"]!.AsArray()
            .OrderBy(item => item!.GetValue<string>(), StringComparer.Ordinal)
            .Select(item => item!.DeepClone())
            .ToArray());

        return Canonical(manifest);
    }

    private static string NormalizeRecords(byte[] bytes, string part)
    {
        var document = JsonNode.Parse(bytes)!.AsObject();
        var records = document["records"]!.AsArray()
            .Select(record => Reduce(record!.AsObject(), part))
            .OrderBy(SortKey, StringComparer.Ordinal)
            .Select(record => Sorted(record))
            .ToArray();
        document["records"] = new JsonArray(records);

        return Canonical(document);
    }

    private static JsonObject Reduce(JsonObject record, string part)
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

        foreach (var key in OwnerAndKeptAsideFields)
        {
            reduced.Remove(key);
        }

        if (part == "import-jobs")
        {
            reduced.Remove("connectionId");
        }

        return reduced;
    }

    // The profile and most parts carry publicId; imported records are numbered instead.
    private static string SortKey(JsonNode? record)
    {
        var node = record!.AsObject();
        if (node.TryGetPropertyValue("publicId", out var publicId) && publicId is not null)
        {
            return publicId.GetValue<string>();
        }

        return node.TryGetPropertyValue("id", out var id) && id is not null
            ? id.ToJsonString().PadLeft(20, '0')
            : node.ToJsonString();
    }

    // Property order carries no meaning in JSON, nor does the order of a list of references.
    private static JsonNode Sorted(JsonNode node, string? key = null)
    {
        switch (node)
        {
            case JsonObject value:
                {
                    var result = new JsonObject();
                    foreach (var property in value.OrderBy(item => item.Key, StringComparer.Ordinal))
                    {
                        result[property.Key] = property.Value is null ? null : Sorted(property.Value, property.Key);
                    }

                    return result;
                }
            case JsonArray array:
                {
                    var items = array.Select(item => item is null ? null : Sorted(item, key));
                    if (key is not null && key.EndsWith("Ids", StringComparison.Ordinal))
                    {
                        items = items.OrderBy(item => item?.ToJsonString(), StringComparer.Ordinal);
                    }

                    return new JsonArray(items.ToArray());
                }
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                return JsonValue.Create(NormalizeText(text, key))!;
            default:
                return node.DeepClone();
        }
    }

    private static string NormalizeText(string text, string? key)
    {
        if (key is not null && DecimalFields.Contains(key) &&
            decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
        {
            return number.ToString("0.#############################", CultureInfo.InvariantCulture);
        }

        return InstantPattern.IsMatch(text) &&
               DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)
            ? instant.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)
            : text;
    }

    private static string Canonical(JsonNode? node) =>
        node is null ? "null" : Sorted(node).ToJsonString(Compact);
}
