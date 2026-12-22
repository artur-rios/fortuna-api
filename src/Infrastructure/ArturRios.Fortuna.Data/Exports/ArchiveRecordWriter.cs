using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore.Metadata;

namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     Writes one record in the personal-data archive's record format: every mapped field but the numeric key, by its
///     camel-case name; a foreign key as the public id of the record it names (a currency as its code); a many-to-many
///     link as the sorted public ids of the records it holds; exact decimals as strings and enums by name. Secrets never
///     leave (<see cref="OmittedFields" />). The archive builder and the sync feed both write records through it, so a
///     record reads the same in either.
/// </summary>
public sealed class ArchiveRecordWriter(IModel model)
{
    /// <summary>How archive records are serialized.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    // Secrets that never leave the system, even in the owner's own archive.
    internal static readonly HashSet<(Type Type, string Property)> OmittedFields =
    [
        (typeof(Connection), nameof(Connection.AccessTokenCipher)),
        (typeof(LocalAccount), nameof(LocalAccount.SecretHash)),
        (typeof(LocalAccount), nameof(LocalAccount.Salt))
    ];

    // Records identified by their numeric key in the API rather than by a public identifier.
    internal static readonly HashSet<Type> NumericallyIdentified = [typeof(ImportedRecord)];

    /// <summary>
    ///     The record of <paramref name="type" />: <paramref name="publicIdOf" /> gives the public id of the record a
    ///     foreign key names (null when it is not known), <paramref name="currencyCodes" /> a currency's code, and an
    ///     attachment's <c>archivePath</c> is <paramref name="attachmentPath" />.
    /// </summary>
    public Dictionary<string, object?> Write(
        Type type,
        object record,
        Func<Type, long, Guid?> publicIdOf,
        IReadOnlyDictionary<long, string> currencyCodes,
        string? attachmentPath)
    {
        var entityType = model.FindEntityType(type) ??
                         throw new InvalidOperationException($"{type.Name} is not mapped.");
        var output = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in entityType.GetProperties().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            if (property.PropertyInfo is null || property.Name == "Id")
            {
                continue;
            }

            var value = property.PropertyInfo.GetValue(record);
            if (type == typeof(ImportedRecord) &&
                property.Name == nameof(ImportedRecord.RawPayload))
            {
                output[JsonName(property.Name)] = SanitizeImportedPayload((string)value!);
                continue;
            }
            if (OmittedFields.Contains((type, property.Name)))
            {
                continue;
            }

            if (property.ClrType == typeof(byte[]))
            {
                throw new InvalidOperationException(
                    $"Binary field {type.Name}.{property.Name} requires an explicit portability policy.");
            }

            var foreignKey = property.GetContainingForeignKeys()
                .SingleOrDefault(key => key.Properties.Count == 1 && key.Properties[0] == property);
            if (foreignKey is not null && IsLong(property.ClrType))
            {
                AddPortableReference(output, property, foreignKey, value, publicIdOf, currencyCodes);
                continue;
            }

            if (IsLong(property.ClrType) && property.Name != nameof(Attachment.SizeInBytes))
            {
                continue;
            }

            output[JsonName(property.Name)] = PortableValue(value, property.ClrType);
        }

        foreach (var navigation in entityType.GetSkipNavigations()
                     .Where(item => item.PropertyInfo is not null)
                     .OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            var identifiers = ((IEnumerable?)navigation.PropertyInfo!.GetValue(record))?
                .Cast<object>()
                .Select(item => PublicId(item))
                .Where(item => item.HasValue)
                .Select(item => item!.Value)
                .Order()
                .ToArray() ?? [];
            output[$"{JsonName(navigation.Name)}Ids"] = identifiers;
        }

        if (record is Attachment)
        {
            output["archivePath"] = attachmentPath;
        }

        if (NumericallyIdentified.Contains(type))
        {
            output["id"] = entityType.FindProperty("Id")!.PropertyInfo!.GetValue(record);
        }

        return output;
    }

    internal static bool IsLong(Type type) =>
        (Nullable.GetUnderlyingType(type) ?? type) == typeof(long);

    internal static string JsonName(string value) =>
        JsonNamingPolicy.CamelCase.ConvertName(value);

    private static void AddPortableReference(
        IDictionary<string, object?> output,
        IProperty property,
        IForeignKey foreignKey,
        object? value,
        Func<Type, long, Guid?> publicIdOf,
        IReadOnlyDictionary<long, string> currencies)
    {
        var name = JsonName(property.Name);
        var id = value is null ? (long?)null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        if (foreignKey.PrincipalEntityType.ClrType == typeof(Currency))
        {
            var currencyName = name.EndsWith("Id", StringComparison.Ordinal)
                ? $"{name[..^2]}Code"
                : $"{name}Code";
            output[currencyName] = id.HasValue && currencies.TryGetValue(id.Value, out var code)
                ? code
                : null;

            return;
        }

        if (NumericallyIdentified.Contains(foreignKey.PrincipalEntityType.ClrType))
        {
            output[name] = id;

            return;
        }

        output[name] = id.HasValue ? publicIdOf(foreignKey.PrincipalEntityType.ClrType, id.Value) : null;
    }

    private static object? PortableValue(object? value, Type declaredType)
    {
        if (value is null)
        {
            return null;
        }
        var type = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        if (type == typeof(decimal))
        {
            return ((decimal)value).ToString(CultureInfo.InvariantCulture);
        }
        if (type.IsEnum)
        {
            return Enum.GetName(type, value);
        }

        return value;
    }

    private static JsonNode SanitizeImportedPayload(string payload)
    {
        var root = JsonNode.Parse(payload) ?? JsonValue.Create((string?)null)!;
        RedactSensitiveValues(root);

        return root;
    }

    private static void RedactSensitiveValues(JsonNode node)
    {
        if (node is JsonObject value)
        {
            foreach (var property in value.ToArray())
            {
                if (IsSensitiveName(property.Key))
                {
                    value[property.Key] = "[redacted]";
                }
                else if (property.Value is not null)
                {
                    RedactSensitiveValues(property.Value);
                }
            }

            return;
        }

        if (node is JsonArray array)
        {
            foreach (var item in array.Where(item => item is not null))
            {
                RedactSensitiveValues(item!);
            }
        }
    }

    private static bool IsSensitiveName(string name)
    {
        var normalized = new string(name
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());

        return normalized.Contains("password", StringComparison.Ordinal) ||
               normalized.Contains("secret", StringComparison.Ordinal) ||
               normalized.Contains("token", StringComparison.Ordinal) ||
               normalized.Contains("credential", StringComparison.Ordinal) ||
               normalized.Contains("recoverycode", StringComparison.Ordinal);
    }

    private static Guid? PublicId(object entity) =>
        entity.GetType().GetProperty("PublicId")?.GetValue(entity) as Guid?;
}
