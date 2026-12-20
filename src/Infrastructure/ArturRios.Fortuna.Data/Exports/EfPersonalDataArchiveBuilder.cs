using System.IO.Compression;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Auditing;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Planning;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     Builds the complete, versioned portability archive from owner-scoped projections. With local copies on
///     (<c>sync</c>), the manifest also carries the account's feed cursor and account sequence, read before
///     anything is loaded, so a copy started from the archive takes in through the feed every change made after them.
/// </summary>
public sealed class EfPersonalDataArchiveBuilder(
    AppDbContext context,
    IAttachmentStore objects,
    SyncOptions? sync = null) : IPersonalDataArchiveBuilder
{
    private const int SchemaVersion = 1;

    private readonly ArchiveRecordWriter writer = new(context.Model);

    public async Task<PersonalDataArchiveResult> BuildAsync(
        Guid userId,
        DateTimeOffset generatedAt,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        var internalUserId = await context.UserProfiles
            .Where(item => item.PublicId == userId)
            .Select(item => (long?)item.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (internalUserId is null)
        {
            return PersonalDataArchiveResult.Failed(PersonalDataArchiveOutcome.UserNotFound);
        }

        var current = sync is { Enabled: true }
            ? await EfSyncFeedReader.ReadCurrentAsync(context, internalUserId.Value, userId, cancellationToken)
            : ((SyncCursor Cursor, long Sequence)?)null;
        var subjectReference = await context.AuditSubjects
            .Where(item => item.UserId == internalUserId.Value)
            .Select(item => (Guid?)item.SubjectReference)
            .SingleOrDefaultAsync(cancellationToken);
        var parts = await LoadPartsAsync(internalUserId.Value, subjectReference, cancellationToken);
        var currencies = await context.Currencies.AsNoTracking()
            .ToDictionaryAsync(item => item.Id, item => item.Code, cancellationToken);
        var publicIds = PublicIdLookup(parts);
        var attachmentPaths = parts
            .Single(part => part.Descriptor.EntityType == typeof(Attachment))
            .Records
            .Cast<Attachment>()
            .ToDictionary(
                item => item.Id,
                item => $"attachments/{item.PublicId:N}/{SafeFileName(item.FileName)}");

        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var missingAttachments = new List<Guid>();
            foreach (var attachment in parts
                         .Single(part => part.Descriptor.EntityType == typeof(Attachment))
                         .Records
                         .Cast<Attachment>())
            {
                var written = await TryWriteAttachmentAsync(
                    archive,
                    attachment,
                    attachmentPaths[attachment.Id],
                    cancellationToken);
                if (written == AttachmentReadStatus.Unavailable)
                {
                    return PersonalDataArchiveResult.Failed(PersonalDataArchiveOutcome.StorageUnavailable);
                }

                if (written == AttachmentReadStatus.NotFound)
                {
                    missingAttachments.Add(attachment.PublicId);
                    attachmentPaths.Remove(attachment.Id);
                }
            }

            var manifestParts = new List<object>();
            var recordCount = 0;
            foreach (var part in parts)
            {
                var records = part.Records
                    .Select(item => writer.Write(
                        part.Descriptor.EntityType,
                        item,
                        (type, id) => publicIds.TryGetValue((type, id), out var publicId) ? publicId : null,
                        currencies,
                        item is Attachment attachment ? attachmentPaths.GetValueOrDefault(attachment.Id) : null))
                    .ToArray();
                recordCount += records.Length;
                var dataPath = $"data/{part.Descriptor.Name}.json";
                var schemaPath = $"schemas/{part.Descriptor.Name}.schema.json";
                await WriteJsonAsync(
                    archive,
                    dataPath,
                    new { schemaVersion = SchemaVersion, records },
                    cancellationToken);
                await WriteJsonAsync(
                    archive,
                    schemaPath,
                    Schema(part.Descriptor.EntityType),
                    cancellationToken);
                manifestParts.Add(new
                {
                    name = part.Descriptor.Name,
                    path = dataPath,
                    schema = schemaPath,
                    count = records.Length
                });
            }

            var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["schemaVersion"] = SchemaVersion,
                ["archiveType"] = "fortuna-personal-data",
                ["generatedAt"] = generatedAt,
                ["expiresAt"] = expiresAt,
                ["parts"] = manifestParts,
                ["attachments"] = attachmentPaths.Values.Order(StringComparer.Ordinal).ToArray(),
                ["missingAttachments"] = missingAttachments.Order().ToArray()
            };
            if (current is { } feed)
            {
                manifest["syncCursor"] = feed.Cursor.Encode();
                manifest["syncSequence"] = feed.Sequence;
            }

            await WriteJsonAsync(archive, "manifest.json", manifest, cancellationToken);
        }

        return PersonalDataArchiveResult.Built(new PersonalDataArchive(
            output.ToArray(),
            parts.Sum(part => part.Records.Count),
            parts.Select(part => part.Descriptor.Name).ToArray()));
    }

    // An attachment whose stored object is gone is recorded as missing instead of failing the
    // whole archive; its metadata is still exported.
    private async Task<AttachmentReadStatus> TryWriteAttachmentAsync(
        ZipArchive archive,
        Attachment attachment,
        string path,
        CancellationToken cancellationToken)
    {
        var read = await objects.OpenReadAsync(attachment.StorageKey, cancellationToken);
        if (!read.IsFound)
        {
            return read.Status;
        }

        await using (var source = read.Content)
        {
            var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            await using var target = entry.Open();
            await source.CopyToAsync(target, cancellationToken);
        }

        return AttachmentReadStatus.Found;
    }

    private async Task<IReadOnlyList<LoadedPart>> LoadPartsAsync(
        long userId,
        Guid? subjectReference,
        CancellationToken cancellationToken) =>
    [
        new(PersonalDataArchiveCoverage.Profile,
            await BoxAsync(context.UserProfiles.AsNoTracking()
                .Where(item => item.Id == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.LocalAccounts,
            await BoxAsync(context.LocalAccounts.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.FinancialAccounts,
            await BoxAsync(context.FinancialAccounts.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.CreditCards,
            await BoxAsync(context.CreditCards.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.CreditCardStatements,
            await BoxAsync(context.CreditCardStatements.AsNoTracking()
                .Where(item => item.CreditCard.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Investments,
            await BoxAsync(context.Investments.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.InvestmentMovements,
            await BoxAsync(context.InvestmentMovements.AsNoTracking()
                .Where(item => item.Investment.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.InvestmentValuations,
            await BoxAsync(context.InvestmentValuations.AsNoTracking()
                .Where(item => item.Investment.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Transactions,
            await BoxAsync(context.FinancialTransactions.AsNoTracking()
                .Include(item => item.Tags)
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Transfers,
            await BoxAsync(context.Transfers.AsNoTracking()
                .Where(item => item.OutboundTransaction.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.InstallmentPlans,
            await BoxAsync(context.InstallmentPlans.AsNoTracking()
                .Where(item => item.CreditCard.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.RecurringTransactions,
            await BoxAsync(context.RecurringTransactions.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Categories,
            await BoxAsync(context.Categories.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Tags,
            await BoxAsync(context.Tags.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Counterparties,
            await BoxAsync(context.Counterparties.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Budgets,
            await BoxAsync(context.Budgets.AsNoTracking()
                .Include(item => item.Categories)
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Goals,
            await BoxAsync(context.Goals.AsNoTracking()
                .Include(item => item.Accounts)
                .Include(item => item.Investments)
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Connections,
            await BoxAsync(context.Connections.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.ProcessingConsents,
            await BoxAsync(context.ProcessingConsents.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.ConnectionResources,
            await BoxAsync(context.ConnectionResources.AsNoTracking()
                .Where(item => item.Connection.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.ImportJobs,
            await BoxAsync(context.ImportJobs.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.ImportedRecords,
            await BoxAsync(context.ImportedRecords.AsNoTracking()
                .Where(item => item.ImportJob.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.Attachments,
            await BoxAsync(context.Attachments.AsNoTracking()
                .Where(item => item.Transaction.UserId == userId), cancellationToken)),
        new(PersonalDataArchiveCoverage.AuditEntries,
            subjectReference.HasValue
                ? await BoxAsync(context.AuditEntries.AsNoTracking()
                    .Where(item => item.SubjectReference == subjectReference), cancellationToken)
                : []),
        new(PersonalDataArchiveCoverage.ExportHistory,
            await BoxAsync(context.DataExports.AsNoTracking()
                .Where(item => item.UserId == userId), cancellationToken))
    ];

    private object Schema(Type type)
    {
        var entityType = context.Model.FindEntityType(type) ??
            throw new InvalidOperationException($"{type.Name} is not mapped.");
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in entityType.GetProperties().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            if (property.PropertyInfo is null || property.Name == "Id" ||
                ArchiveRecordWriter.OmittedFields.Contains((type, property.Name)))
            {
                continue;
            }

            if (type == typeof(ImportedRecord) &&
                property.Name == nameof(ImportedRecord.RawPayload))
            {
                properties[ArchiveRecordWriter.JsonName(property.Name)] = new Dictionary<string, object?>();
                continue;
            }

            var foreignKey = property.GetContainingForeignKeys()
                .SingleOrDefault(key => key.Properties.Count == 1 && key.Properties[0] == property);
            if (foreignKey is not null && ArchiveRecordWriter.IsLong(property.ClrType))
            {
                var name = ArchiveRecordWriter.JsonName(property.Name);
                if (foreignKey.PrincipalEntityType.ClrType == typeof(Currency))
                {
                    name = name.EndsWith("Id", StringComparison.Ordinal)
                        ? $"{name[..^2]}Code"
                        : $"{name}Code";
                }
                properties[name] = ArchiveRecordWriter.NumericallyIdentified.Contains(foreignKey.PrincipalEntityType.ClrType)
                    ? ValueSchema(property.ClrType, property.IsNullable)
                    : StringSchema(
                        foreignKey.PrincipalEntityType.ClrType == typeof(Currency) ? null : "uuid",
                        property.IsNullable);
                continue;
            }

            if (ArchiveRecordWriter.IsLong(property.ClrType) && property.Name != nameof(Attachment.SizeInBytes))
            {
                continue;
            }

            properties[ArchiveRecordWriter.JsonName(property.Name)] = ValueSchema(property.ClrType, property.IsNullable);
        }

        foreach (var navigation in entityType.GetSkipNavigations()
                     .OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            properties[$"{ArchiveRecordWriter.JsonName(navigation.Name)}Ids"] = new
            {
                type = "array",
                items = StringSchema("uuid", false)
            };
        }
        if (type == typeof(Attachment))
        {
            properties["archivePath"] = StringSchema(null, true);
        }

        if (ArchiveRecordWriter.NumericallyIdentified.Contains(type))
        {
            properties["id"] = ValueSchema(typeof(long), false);
        }

        return new Dictionary<string, object?>
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = $"Fortuna {type.Name} portability records",
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new[] { "schemaVersion", "records" },
            ["properties"] = new Dictionary<string, object?>
            {
                ["schemaVersion"] = new { type = "integer", @const = SchemaVersion },
                ["records"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["items"] = new Dictionary<string, object?>
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["properties"] = properties
                    }
                }
            }
        };
    }

    private static object ValueSchema(Type type, bool nullable)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(decimal))
        {
            return new Dictionary<string, object?>
            {
                ["type"] = nullable ? new[] { "string", "null" } : "string",
                ["pattern"] = "^-?[0-9]+(?:\\.[0-9]+)?$"
            };
        }
        if (underlying == typeof(Guid))
        {
            return StringSchema("uuid", nullable);
        }
        if (underlying == typeof(DateOnly))
        {
            return StringSchema("date", nullable);
        }
        if (underlying == typeof(DateTimeOffset))
        {
            return StringSchema("date-time", nullable);
        }
        if (underlying.IsEnum)
        {
            return new Dictionary<string, object?>
            {
                ["type"] = nullable ? new[] { "string", "null" } : "string",
                ["enum"] = Enum.GetNames(underlying)
            };
        }

        var jsonType = underlying == typeof(bool)
            ? "boolean"
            : underlying == typeof(string) || underlying == typeof(char)
                ? "string"
                : "integer";

        return new Dictionary<string, object?>
        {
            ["type"] = nullable ? new[] { jsonType, "null" } : jsonType
        };
    }

    private static object StringSchema(string? format, bool nullable)
    {
        var schema = new Dictionary<string, object?>
        {
            ["type"] = nullable ? new[] { "string", "null" } : "string"
        };
        if (format is not null)
        {
            schema["format"] = format;
        }

        return schema;
    }

    private static Dictionary<(Type Type, long Id), Guid> PublicIdLookup(
        IEnumerable<LoadedPart> parts)
    {
        var lookup = new Dictionary<(Type Type, long Id), Guid>();
        foreach (var (descriptor, records) in parts)
        {
            var id = descriptor.EntityType.GetProperty("Id");
            var publicId = descriptor.EntityType.GetProperty("PublicId");
            if (id?.PropertyType != typeof(long) || publicId?.PropertyType != typeof(Guid))
            {
                continue;
            }
            foreach (var record in records)
            {
                lookup[(descriptor.EntityType, (long)id.GetValue(record)!)] =
                    (Guid)publicId.GetValue(record)!;
            }
        }

        return lookup;
    }

    private static async Task<IReadOnlyList<object>> BoxAsync<TEntity>(
        IQueryable<TEntity> query,
        CancellationToken cancellationToken) where TEntity : class =>
        (await query.ToListAsync(cancellationToken)).Cast<object>().ToArray();

    private static async Task WriteJsonAsync(
        ZipArchive archive,
        string path,
        object value,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        await using var target = entry.Open();
        await JsonSerializer.SerializeAsync(target, value, ArchiveRecordWriter.JsonOptions, cancellationToken);
    }

    // The archive is extracted on any platform, so a backslash is a directory separator too:
    // on Linux Path.GetFileName keeps "..\..\evil.bat" whole, and a Windows extractor would
    // write it outside the archive's folder. "." and ".." are never a file name.
    internal static string SafeFileName(string value)
    {
        var name = Path.GetFileName(value.Replace('\\', '/'));
        foreach (var character in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(character, '_');
        }

        return string.IsNullOrWhiteSpace(name) || name is "." or ".." ? "attachment" : name;
    }

    private sealed record LoadedPart(
        PersonalDataArchivePart Descriptor,
        IReadOnlyList<object> Records);
}

public sealed record PersonalDataArchivePart(string Name, Type EntityType);

/// <summary>The model-level completeness contract; tests compare this registry to EF ownership.</summary>
public static class PersonalDataArchiveCoverage
{
    public static readonly PersonalDataArchivePart Profile = new("profile", typeof(UserProfile));
    public static readonly PersonalDataArchivePart LocalAccounts = new("local-account", typeof(LocalAccount));
    public static readonly PersonalDataArchivePart FinancialAccounts = new("financial-accounts", typeof(FinancialAccount));
    public static readonly PersonalDataArchivePart CreditCards = new("credit-cards", typeof(CreditCard));
    public static readonly PersonalDataArchivePart CreditCardStatements = new("credit-card-statements", typeof(CreditCardStatement));
    public static readonly PersonalDataArchivePart Investments = new("investments", typeof(Investment));
    public static readonly PersonalDataArchivePart InvestmentMovements = new("investment-movements", typeof(InvestmentMovement));
    public static readonly PersonalDataArchivePart InvestmentValuations = new("investment-valuations", typeof(InvestmentValuation));
    public static readonly PersonalDataArchivePart Transactions = new("transactions", typeof(FinancialTransaction));
    public static readonly PersonalDataArchivePart Transfers = new("transfers", typeof(Transfer));
    public static readonly PersonalDataArchivePart InstallmentPlans = new("installment-plans", typeof(InstallmentPlan));
    public static readonly PersonalDataArchivePart RecurringTransactions = new("recurring-transactions", typeof(RecurringTransaction));
    public static readonly PersonalDataArchivePart Categories = new("categories", typeof(Category));
    public static readonly PersonalDataArchivePart Tags = new("tags", typeof(Tag));
    public static readonly PersonalDataArchivePart Counterparties = new("counterparties", typeof(Counterparty));
    public static readonly PersonalDataArchivePart Budgets = new("budgets", typeof(Budget));
    public static readonly PersonalDataArchivePart Goals = new("goals", typeof(Goal));
    public static readonly PersonalDataArchivePart Connections = new("connections", typeof(Connection));
    public static readonly PersonalDataArchivePart ProcessingConsents = new("processing-consents", typeof(ProcessingConsent));
    public static readonly PersonalDataArchivePart ConnectionResources = new("connection-resources", typeof(ConnectionResource));
    public static readonly PersonalDataArchivePart ImportJobs = new("import-jobs", typeof(ImportJob));
    public static readonly PersonalDataArchivePart ImportedRecords = new("imported-records", typeof(ImportedRecord));
    public static readonly PersonalDataArchivePart Attachments = new("attachments", typeof(Attachment));
    public static readonly PersonalDataArchivePart AuditEntries = new("audit-entries", typeof(AuditEntry));
    public static readonly PersonalDataArchivePart ExportHistory = new("export-history", typeof(DataExport));

    public static IReadOnlyCollection<PersonalDataArchivePart> Included { get; } =
    [
        Profile, LocalAccounts, FinancialAccounts, CreditCards, CreditCardStatements, Investments,
        InvestmentMovements, InvestmentValuations, Transactions, Transfers, InstallmentPlans,
        RecurringTransactions, Categories, Tags, Counterparties, Budgets, Goals, Connections,
        ProcessingConsents, ConnectionResources, ImportJobs, ImportedRecords, Attachments,
        AuditEntries, ExportHistory
    ];

    public static IReadOnlySet<Type> SecretOrOperationalExclusions { get; } = new HashSet<Type>
    {
        typeof(RecoveryCode),
        typeof(AuditSubject),
        typeof(Domain.Jobs.BackgroundJob),
        typeof(Domain.Billing.Subscription),
        typeof(Domain.Billing.BillingEvent),
        typeof(DataImport),
        typeof(Domain.Sync.SyncChange),
        typeof(Domain.Sync.SyncAccount),
        typeof(Domain.Sync.ReplayReceipt),
        typeof(Domain.Sync.SyncSuperseded)
    };

    /// <summary>Why the billing entities are not archive parts.</summary>
    public const string BillingExclusionReason = "billing state, not the user's records";

    /// <summary>Why an archive import's job record is not an archive part: it is the state of a restore, not a record.</summary>
    public const string DataImportExclusionReason = "import job state";

    /// <summary>Why the sync journal entities are not archive parts.</summary>
    public const string SyncExclusionReason = "sync journal, not the user's records";
}
