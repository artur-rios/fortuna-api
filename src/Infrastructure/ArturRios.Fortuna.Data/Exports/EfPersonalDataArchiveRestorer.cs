using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ArturRios.Fortuna.Data.Billing;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Users;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Auditing;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Messages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     Restores a personal-data archive by reversing <see cref="EfPersonalDataArchiveBuilder" /> over the EF model
///     (docs/archive-format.md). The whole archive is read and checked before anything is written; the records are
///     then written in <see cref="ArchiveRestoreOrder" /> in one transaction, a replace-mode purge included, so a
///     refused or failed restore leaves the account as it was. Attachment files are stored under keys derived from
///     the import: written before a rollback, they are deleted again, and a run of the same import after the process
///     stopped clears them before it writes.
/// </summary>
public sealed partial class EfPersonalDataArchiveRestorer(
    AppDbContext context,
    IAttachmentStore objects,
    TimeProvider time,
    ILogger<EfPersonalDataArchiveRestorer> logger,
    ArchiveReadLimits? limits = null) : IPersonalDataArchiveRestorer
{
    private const int IdChunk = 1000;

    private const string NormalizedName = "NormalizedName";
    private const string NormalizedInstrument = "NormalizedInstrument";

    // Each normalized field is recomputed from its source, as the entity computes it (archive-format.md).
    private static readonly Dictionary<string, string> NormalizedSources = new(StringComparer.Ordinal)
    {
        [NormalizedName] = "Name",
        [NormalizedInstrument] = "Instrument"
    };

    private static readonly IReadOnlySet<Type> RestoredTypes =
        ArchiveRestoreOrder.Parts.Select(part => part.EntityType).ToHashSet();

    public async Task<ArchiveRestoreResult> RestoreAsync(
        long userId,
        Guid importId,
        Stream archive,
        ArchiveImportMode mode,
        CancellationToken cancellationToken)
    {
        var opened = await ArchiveReader.OpenAsync(archive, limits, cancellationToken);
        if (opened.Reader is null)
        {
            return ArchiveRestoreResult.Refused(opened.Reason!);
        }

        using var reader = opened.Reader;
        ArchivePlan plan;
        try
        {
            plan = await PlanAsync(reader, cancellationToken);
        }
        catch (ArchiveRefusalException refusal)
        {
            return ArchiveRestoreResult.Refused(refusal.Reason);
        }

        return await WriteAsync(userId, importId, reader, plan, mode, cancellationToken);
    }

    /// <summary>The audit operation of a restored import, whose entity is the import (FR-EX-19).</summary>
    public const string AuditOperation = "ImportPersonalDataArchive";

    public const string AuditEntityType = "DataImport";

    /// <summary>The key a restored attachment's file is stored under: one per import and attachment.</summary>
    internal static string StorageKey(Guid userPublicId, Guid importId, Guid attachmentPublicId) =>
        ArchiveImportFiles.Key(userPublicId, importId, attachmentPublicId);

    // ----- Reading and checking: nothing is written until the whole archive has passed. -----

    private async Task<ArchivePlan> PlanAsync(ArchiveReader reader, CancellationToken cancellationToken)
    {
        var currencies = await context.Currencies.AsNoTracking()
            .ToDictionaryAsync(item => item.Code.Trim(), item => item.Id, StringComparer.Ordinal, cancellationToken);
        var profile = PlanProfile(context.Model, reader, currencies);
        var parts = new List<PartPlan>();
        var keys = new Dictionary<(Type Type, object Key), PlannedRecord>();
        foreach (var part in ArchiveRestoreOrder.Parts)
        {
            var fields = FieldsOf(context.Model, part.EntityType);
            var records = new List<PlannedRecord>();
            foreach (var node in reader.ReadRecords(part.Name))
            {
                if (node is not JsonObject source)
                {
                    throw Refusal(ArchiveImportMessages.FieldInvalid, part.Name, $"#{records.Count + 1}", "record",
                        "not a JSON object");
                }

                var record = PlanRecord(part, fields, source, records.Count + 1, currencies);
                if (!keys.TryAdd((part.EntityType, record.Key!), record))
                {
                    throw Refusal(ArchiveImportMessages.RecordDuplicated, part.Name, record.Label);
                }

                records.Add(record);
            }

            parts.Add(new PartPlan(part, records));
        }

        foreach (var record in parts.SelectMany(part => part.Records))
        {
            foreach (var reference in record.References)
            {
                if (!keys.ContainsKey((reference.Principal, reference.Key)))
                {
                    throw Refusal(ArchiveImportMessages.ReferenceUnknown, record.Part.Name, record.Label,
                        PartName(reference.Principal), reference.Key, reference.Field);
                }
            }

            foreach (var links in record.Links)
            {
                foreach (var key in links.Keys.Where(key => !keys.ContainsKey((links.Target, key))))
                {
                    throw Refusal(ArchiveImportMessages.ReferenceUnknown, record.Part.Name, record.Label,
                        PartName(links.Target), key, links.Field);
                }
            }
        }

        var attachments = parts.Single(part => part.Part.EntityType == typeof(Attachment)).Records;
        foreach (var attachment in attachments)
        {
            CheckAttachmentFile(reader, attachment);
        }

        var attachmentIds = attachments.Select(item => (Guid)item.Key!).ToHashSet();
        foreach (var missing in reader.MissingAttachments.Where(id => !attachmentIds.Contains(id)).Order())
        {
            throw Refusal(ArchiveImportMessages.MissingAttachmentUnknown, missing);
        }

        return new ArchivePlan(profile, parts);
    }

    private static ProfilePlan? PlanProfile(
        IModel model,
        ArchiveReader reader,
        IReadOnlyDictionary<string, long> currencies)
    {
        var part = PersonalDataArchiveCoverage.Profile.Name;
        var records = reader.ReadRecords(part);
        if (records.Count == 0)
        {
            return null;
        }

        if (records.Count > 1 || records[0] is not JsonObject source)
        {
            throw Refusal(ArchiveImportMessages.FieldInvalid, part, "#1", "record", "a profile holds one record");
        }

        var known = FieldsOf(model, typeof(UserProfile)).Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, _) in source.Where(item => !known.Contains(item.Key)))
        {
            throw Refusal(ArchiveImportMessages.FieldUnknown, part, "#1", name);
        }

        if (source["displayName"] is not JsonValue nameValue ||
            !nameValue.TryGetValue<string>(out var displayName) ||
            string.IsNullOrWhiteSpace(displayName) || displayName.Length > 200)
        {
            throw Refusal(ArchiveImportMessages.FieldInvalid, part, "#1", "displayName",
                "between 1 and 200 characters are required");
        }

        if (source["displayCurrencyCode"] is not JsonValue codeValue || !codeValue.TryGetValue<string>(out var code))
        {
            throw Refusal(ArchiveImportMessages.FieldMissing, part, "#1", "displayCurrencyCode");
        }

        if (!currencies.TryGetValue(code, out var currencyId))
        {
            throw Refusal(ArchiveImportMessages.CurrencyUnknown, part, "#1", code, "displayCurrencyCode");
        }

        return new ProfilePlan(displayName, currencyId);
    }

    private static PlannedRecord PlanRecord(
        PersonalDataArchivePart part,
        IReadOnlyList<FieldSpec> fields,
        JsonObject source,
        int position,
        IReadOnlyDictionary<string, long> currencies)
    {
        var label = Label(source, position);
        var byName = fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        foreach (var (name, _) in source.Where(item => !byName.ContainsKey(item.Key)))
        {
            throw Refusal(ArchiveImportMessages.FieldUnknown, part.Name, label, name);
        }

        var record = new PlannedRecord(part, label, source);
        foreach (var field in fields)
        {
            var present = source.TryGetPropertyValue(field.Name, out var node);
            switch (field.Kind)
            {
                case FieldKind.Scalar:
                    record.Values.Add((field.Property!, ScalarValue(part, label, field, present, node)));

                    break;
                case FieldKind.RawPayload:
                    if (!present)
                    {
                        throw Refusal(ArchiveImportMessages.FieldMissing, part.Name, label, field.Name);
                    }

                    record.Values.Add((field.Property!, node?.ToJsonString() ?? "null"));

                    break;
                case FieldKind.Currency:
                    record.Values.Add((field.Property!, CurrencyValue(part, label, field, node, currencies)));

                    break;
                case FieldKind.Reference:
                case FieldKind.ImportedRecordReference:
                    var key = ReferenceKey(part, label, field, node);
                    if (key is not null)
                    {
                        record.References.Add(new PlannedReference(field.Name, field.Property!, field.Principal!, key));
                    }
                    else if (!field.Property!.IsNullable)
                    {
                        throw Refusal(ArchiveImportMessages.FieldMissing, part.Name, label, field.Name);
                    }

                    break;
                case FieldKind.Links:
                    record.Links.Add(new PlannedLinks(field.Name, field.Navigation!, field.Principal!,
                        LinkKeys(part, label, field, node)));

                    break;
                case FieldKind.LocalId:
                    record.Key = ReferenceKey(part, label, field, node) ??
                        throw Refusal(ArchiveImportMessages.FieldMissing, part.Name, label, field.Name);

                    break;
                case FieldKind.ArchivePath:
                    record.ArchivePath = node is null
                        ? null
                        : node is JsonValue value && value.TryGetValue<string>(out var path)
                            ? path
                            : throw Refusal(ArchiveImportMessages.FieldInvalid, part.Name, label, field.Name,
                                "a path or null is required");

                    break;
                case FieldKind.Owner:
                case FieldKind.DroppedReference:
                case FieldKind.Recomputed:
                case FieldKind.Ignored:
                case FieldKind.SchemaOnly:
                    break;
                default:
                    throw new InvalidOperationException($"Unhandled field kind {field.Kind}.");
            }
        }

        if (record.Key is null)
        {
            record.Key = record.Values.SingleOrDefault(item => item.Property.Name == "PublicId").Value ??
                throw Refusal(ArchiveImportMessages.FieldMissing, part.Name, label, "publicId");
        }

        return record;
    }

    private static object? ScalarValue(
        PersonalDataArchivePart part,
        string label,
        FieldSpec field,
        bool present,
        JsonNode? node)
    {
        var property = field.Property!;
        if (node is null)
        {
            return property.IsNullable
                ? null
                : throw Refusal(ArchiveImportMessages.FieldMissing, part.Name, label, field.Name);
        }

        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        var invalid = (string why) => Refusal(ArchiveImportMessages.FieldInvalid, part.Name, label, field.Name, why);
        if (node is not JsonValue value)
        {
            throw invalid("a single value is required");
        }

        if (type == typeof(string))
        {
            if (!value.TryGetValue<string>(out var text))
            {
                throw invalid("a string is required");
            }

            if (!property.IsNullable && string.IsNullOrWhiteSpace(text))
            {
                throw invalid("a value is required");
            }

            if (property.GetMaxLength() is { } maximum && text.Length > maximum)
            {
                throw invalid($"at most {maximum} characters are allowed");
            }

            return text;
        }

        if (type == typeof(bool))
        {
            return value.TryGetValue<bool>(out var flag) ? flag : throw invalid("true or false is required");
        }

        if (type == typeof(decimal))
        {
            return DecimalValue(property, value, invalid);
        }

        if (type == typeof(Guid))
        {
            return value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id)
                ? id
                : throw invalid("an identifier is required");
        }

        if (type == typeof(DateOnly))
        {
            return value.TryGetValue<string>(out var text) &&
                   DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                       out var date)
                ? date
                : throw invalid("a yyyy-MM-dd date is required");
        }

        if (type == typeof(DateTimeOffset))
        {
            // PostgreSQL stores instants in UTC and refuses any other offset.
            return value.TryGetValue<string>(out var text) && InstantPattern().IsMatch(text) &&
                   DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)
                ? instant.ToUniversalTime()
                : throw invalid("an ISO 8601 instant with an offset is required");
        }

        if (type.IsEnum)
        {
            return value.TryGetValue<string>(out var text) && Enum.GetNames(type).Contains(text, StringComparer.Ordinal)
                ? Enum.Parse(type, text, ignoreCase: false)
                : throw invalid($"one of {string.Join(", ", Enum.GetNames(type))} is required");
        }

        if (type == typeof(int) || type == typeof(short) || type == typeof(long))
        {
            if (!value.TryGetValue<long>(out var number))
            {
                throw invalid("an integer is required");
            }

            try
            {
                return Convert.ChangeType(number, type, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                throw invalid("the integer is out of range");
            }
        }

        throw new InvalidOperationException(
            $"{part.EntityType.Name}.{property.Name} ({type.Name}) has no restore policy; present: {present}.");
    }

    private static decimal DecimalValue(IProperty property, JsonValue value, Func<string, Exception> invalid)
    {
        if (!value.TryGetValue<string>(out var text) || !DecimalPattern().IsMatch(text) ||
            !decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number))
        {
            throw invalid("an invariant decimal string is required");
        }

        // The stored precision is the limit: a value it cannot hold exactly is refused, never rounded.
        var scale = property.GetScale() ?? 4;
        var precision = property.GetPrecision() ?? 19;
        var normalized = number / 1.0000000000000000000000000000m;
        var integerDigits = decimal.Truncate(decimal.Abs(normalized)).ToString(CultureInfo.InvariantCulture)
            .TrimStart('0').Length;
        if (normalized.Scale > scale || integerDigits > precision - scale)
        {
            throw invalid($"at most {precision - scale} integer and {scale} decimal digits are stored");
        }

        return number;
    }

    private static long? CurrencyValue(
        PersonalDataArchivePart part,
        string label,
        FieldSpec field,
        JsonNode? node,
        IReadOnlyDictionary<string, long> currencies)
    {
        if (node is null)
        {
            return field.Property!.IsNullable
                ? null
                : throw Refusal(ArchiveImportMessages.FieldMissing, part.Name, label, field.Name);
        }

        if (node is not JsonValue value || !value.TryGetValue<string>(out var code))
        {
            throw Refusal(ArchiveImportMessages.FieldInvalid, part.Name, label, field.Name, "a currency code is required");
        }

        return currencies.TryGetValue(code, out var id)
            ? id
            : throw Refusal(ArchiveImportMessages.CurrencyUnknown, part.Name, label, code, field.Name);
    }

    // A public identifier, or the archive-local integer key of an imported record.
    private static object? ReferenceKey(PersonalDataArchivePart part, string label, FieldSpec field, JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (field.Kind is FieldKind.ImportedRecordReference or FieldKind.LocalId)
        {
            return node is JsonValue number && number.TryGetValue<long>(out var key)
                ? key
                : throw Refusal(ArchiveImportMessages.FieldInvalid, part.Name, label, field.Name, "an integer is required");
        }

        return node is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id)
            ? id
            : throw Refusal(ArchiveImportMessages.FieldInvalid, part.Name, label, field.Name, "an identifier is required");
    }

    private static Guid[] LinkKeys(PersonalDataArchivePart part, string label, FieldSpec field, JsonNode? node)
    {
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray items)
        {
            throw Refusal(ArchiveImportMessages.FieldInvalid, part.Name, label, field.Name, "a list is required");
        }

        var keys = items
            .Select(item => (Guid)ReferenceKey(part, label, field, item)!)
            .ToArray();

        return keys.Distinct().Count() == keys.Length
            ? keys
            : throw Refusal(ArchiveImportMessages.FieldInvalid, part.Name, label, field.Name, "an identifier is listed twice");
    }

    private static void CheckAttachmentFile(ArchiveReader reader, PlannedRecord attachment)
    {
        var size = (long)attachment.Values.Single(item => item.Property.Name == nameof(Attachment.SizeInBytes)).Value!;
        if (size <= 0)
        {
            throw Refusal(ArchiveImportMessages.FieldInvalid, attachment.Part.Name, attachment.Label, "sizeInBytes",
                "a positive size is required");
        }

        var publicId = (Guid)attachment.Key!;
        if (reader.MissingAttachments.Contains(publicId))
        {
            if (attachment.ArchivePath is not null)
            {
                throw Refusal(ArchiveImportMessages.FieldInvalid, attachment.Part.Name, attachment.Label, "archivePath",
                    "an attachment listed in missingAttachments has no file");
            }

            return;
        }

        if (attachment.ArchivePath is null)
        {
            throw Refusal(ArchiveImportMessages.AttachmentFileUnlisted, attachment.Label);
        }

        // The file sits at attachments/{publicId:N}/{safeFileName} and is one the manifest lists.
        var folder = $"attachments/{publicId:N}/";
        if (!attachment.ArchivePath.StartsWith(folder, StringComparison.Ordinal) ||
            attachment.ArchivePath.Length == folder.Length ||
            attachment.ArchivePath.IndexOf('/', folder.Length) >= 0 ||
            !reader.Attachments.Contains(attachment.ArchivePath))
        {
            throw Refusal(ArchiveImportMessages.AttachmentPathInvalid, attachment.Label, attachment.ArchivePath,
                publicId.ToString("N"));
        }

        var entry = reader.FindEntry(attachment.ArchivePath) ??
            throw Refusal(ArchiveImportMessages.AttachmentFileMissing, attachment.ArchivePath);
        if (entry.Length != size)
        {
            throw Refusal(ArchiveImportMessages.AttachmentSizeMismatch, attachment.ArchivePath, entry.Length, size);
        }
    }

    // ----- Writing: one transaction; stored files are compensated if it does not commit. -----

    private async Task<ArchiveRestoreResult> WriteAsync(
        long userId,
        Guid importId,
        ArchiveReader reader,
        ArchivePlan plan,
        ArchiveImportMode mode,
        CancellationToken cancellationToken)
    {
        var written = new List<string>();
        var replacedObjects = Array.Empty<string>();
        string? currentPart = null;
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        try
        {
            var user = await context.UserProfiles.SingleOrDefaultAsync(item => item.Id == userId, cancellationToken);
            if (user is null)
            {
                return await AbandonAsync(ArchiveImportMessages.UserNotFound, written);
            }

            var attachmentKeys = plan.Parts.Single(part => part.Part.EntityType == typeof(Attachment)).Records
                .ToDictionary(record => record, record => StorageKey(user.PublicId, importId, (Guid)record.Key!));

            // A key a committed record holds, or the import's audit entry, means this import was restored already: a
            // run committed and stopped before its outcome was recorded. Its files are not this run's to clear or
            // overwrite.
            var keys = attachmentKeys.Values.ToArray();
            if (await context.AuditEntries.AnyAsync(
                    item => item.Operation == AuditOperation && item.EntityPublicId == importId,
                    cancellationToken) ||
                await AnyChunkAsync(keys, chunk => context.Attachments.AnyAsync(
                    item => chunk.Contains(item.StorageKey), cancellationToken)))
            {
                return await AbandonAsync(ArchiveImportMessages.ImportAlreadyRestored, written);
            }

            // A run of this import that the process stopped may have stored files. They go now, before any refusal
            // below, so a rerun that is refused (the account filled meanwhile) does not leave them for good.
            await DeleteObjectsAsync(keys, "stopped-import");

            if (mode == ArchiveImportMode.Empty && await HoldsRecordsAsync(context, userId, cancellationToken))
            {
                return await AbandonAsync(ArchiveImportMessages.AccountNotEmpty, written);
            }

            if (mode == ArchiveImportMode.Replace)
            {
                replacedObjects = await PurgeAsync(user, cancellationToken);
                user = await context.UserProfiles.SingleAsync(item => item.Id == userId, cancellationToken);
            }

            // Public identifiers are kept, and they are unique on the whole server: records another account holds
            // under them refuse the restore before anything is written.
            if (await CollidesAsync(plan, cancellationToken))
            {
                return await AbandonAsync(ArchiveImportMessages.ArchiveCollides, written);
            }

            var entities = new Dictionary<(Type Type, object Key), object>();
            var deferred = new List<(EntityEntry Entry, PlannedReference Reference)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var part in plan.Parts)
            {
                currentPart = part.Part.Name;

                // Records carry no order: every record of the part exists before any is filled in, so one can
                // name another of the same part (a category's parent) whatever their order in the archive.
                var created = part.Records
                    .Select(record => (Record: record, Entity: Activator.CreateInstance(part.Part.EntityType, nonPublic: true)!))
                    .ToArray();
                foreach (var (record, entity) in created)
                {
                    context.Add(entity);
                    entities[(part.Part.EntityType, record.Key!)] = entity;
                }

                foreach (var (record, entity) in created)
                {
                    var entry = context.Entry(entity);
                    Populate(entry, record, user, entities, deferred);
                    if (entity is Attachment)
                    {
                        await StoreAttachmentAsync(reader, entry, record, attachmentKeys[record], written,
                            cancellationToken);
                    }
                }

                await context.SaveChangesAsync(cancellationToken);
                counts[part.Part.Name] = part.Records.Count;
            }

            // References to records of a part written later (a statement's settlement transaction) are set once
            // every record has its key.
            if (deferred.Count > 0)
            {
                currentPart = string.Join(", ", deferred.Select(item => PartName(item.Entry.Metadata.ClrType)).Distinct());
            }

            foreach (var (entry, reference) in deferred)
            {
                entry.Property(reference.Property.Name).CurrentValue =
                    KeyOf(entities[(reference.Principal, reference.Key)]);
            }

            await context.SaveChangesAsync(cancellationToken);

            currentPart = PersonalDataArchiveCoverage.Profile.Name;
            counts[currentPart] = 0;
            if (plan.Profile is not null)
            {
                var profile = context.Entry(user);
                profile.Property(nameof(UserProfile.DisplayName)).CurrentValue = plan.Profile.DisplayName;
                profile.Property(nameof(UserProfile.DisplayCurrencyId)).CurrentValue = plan.Profile.DisplayCurrencyId;
                await context.SaveChangesAsync(cancellationToken);
                counts[currentPart] = 1;
            }

            // FR-EX-19: the import is audited as one operation, in its own transaction, as an erasure is.
            await AuditAsync(user, importId, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            context.ChangeTracker.Clear();
            await DeleteObjectsAsync(replacedObjects.Except(written, StringComparer.Ordinal).ToArray(), "replaced");

            return ArchiveRestoreResult.Restored(counts);
        }
        catch (ArchiveRefusalException refusal)
        {
            return await AbandonAsync(refusal.Reason, written);
        }
        catch (StoreFailedException failure)
        {
            // The store, not the archive, failed: the caller may run the import again once it is back.
            await AbandonAsync(failure.Message, written);

            return ArchiveRestoreResult.StorageFailure(failure.Message);
        }
        catch (DbUpdateException exception) when (!IsTransient(exception) && !IsConnectionFailure(exception))
        {
            logger.LogWarning(exception, "Restoring the archive part {Part} failed", currentPart);

            // The user is told the rule broken, never a constraint name or the provider's text.
            return await AbandonAsync(
                IsPublicIdConflict(exception)
                    ? ArchiveImportMessages.ArchiveCollides
                    : currentPart is null
                        ? ArchiveImportMessages.AccountNotCleared
                        : Format(ArchiveImportMessages.RecordsRefused, currentPart),
                written);
        }
        catch
        {
            await AbandonAsync(null, written);
            throw;
        }

        async Task<ArchiveRestoreResult> AbandonAsync(string? reason, List<string> files)
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception exception) when (exception is InvalidOperationException or DbException)
            {
                logger.LogWarning(exception, "Rolling back a refused archive restore failed");
            }

            context.ChangeTracker.Clear();
            await DeleteObjectsAsync(files, "restored");

            return reason is null ? ArchiveRestoreResult.Refused(string.Empty) : ArchiveRestoreResult.Refused(reason);
        }
    }

    private void Populate(
        EntityEntry entry,
        PlannedRecord record,
        UserProfile user,
        IReadOnlyDictionary<(Type Type, object Key), object> entities,
        List<(EntityEntry Entry, PlannedReference Reference)> deferred)
    {
        // Every field is set through EF property access, timestamps and soft deletion included, so no lifecycle
        // method stamps the record (archive-format.md, "written as given").
        foreach (var (property, value) in record.Values)
        {
            entry.Property(property.Name).CurrentValue = value;
        }

        foreach (var field in FieldsOf(context.Model, entry.Metadata.ClrType))
        {
            switch (field.Kind)
            {
                case FieldKind.Owner:
                    entry.Property(field.Property!.Name).CurrentValue = user.Id;

                    break;
                case FieldKind.DroppedReference:
                    entry.Property(field.Property!.Name).CurrentValue = null;

                    break;
                case FieldKind.Recomputed:
                    var source = (string)entry.Property(NormalizedSources[field.Property!.Name]).CurrentValue!;
                    entry.Property(field.Property.Name).CurrentValue = source.ToUpperInvariant();

                    break;
            }
        }

        foreach (var reference in record.References)
        {
            // A record of a part written later (a statement's settlement transaction) is referenced once every
            // record has its key.
            if (!entities.TryGetValue((reference.Principal, reference.Key), out var principal))
            {
                if (!reference.Property.IsNullable)
                {
                    throw new InvalidOperationException(
                        $"{reference.Field} of {record.Part.Name} must be written after {PartName(reference.Principal)}.");
                }

                deferred.Add((entry, reference));
                continue;
            }

            // A record of the same part (a category's parent) is not saved yet: the navigation lets EF insert the
            // parent first, so no row is ever written without its reference.
            if (context.Entry(principal).State == EntityState.Added)
            {
                var navigation = reference.Property.GetContainingForeignKeys().Single().DependentToPrincipal ??
                    throw new InvalidOperationException($"{reference.Field} of {record.Part.Name} has no navigation.");
                entry.Reference(navigation.Name).CurrentValue = principal;
                continue;
            }

            entry.Property(reference.Property.Name).CurrentValue = KeyOf(principal);
        }

        foreach (var links in record.Links)
        {
            var accessor = links.Navigation.GetCollectionAccessor()!;
            foreach (var key in links.Keys)
            {
                accessor.Add(entry.Entity, entities[(links.Target, key)], forMaterialization: false);
            }
        }
    }

    private async Task StoreAttachmentAsync(
        ArchiveReader reader,
        EntityEntry entry,
        PlannedRecord record,
        string key,
        List<string> written,
        CancellationToken cancellationToken)
    {
        // A key of the API's own: the archive's storageKey names another store's object (archive-format.md).
        entry.Property(nameof(Attachment.StorageKey)).CurrentValue = key;
        if (record.ArchivePath is null)
        {
            return;
        }

        var size = (long)entry.Property(nameof(Attachment.SizeInBytes)).CurrentValue!;
        written.Add(key);

        // Streamed to the store, never held whole; the stream counts the bytes against the read limits and checks
        // the entry's length and checksum.
        await using var content = reader.OpenEntry(record.ArchivePath, isData: false);
        try
        {
            await objects.WriteAsync(key, content, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (content.Refusal is not null)
            {
                throw content.Refusal;
            }

            logger.LogWarning(exception, "Storing the restored attachment {Path} failed", record.ArchivePath);
            throw new StoreFailedException(Format(ArchiveImportMessages.AttachmentNotStored, record.ArchivePath));
        }

        if (content.BytesRead != size)
        {
            throw Refusal(ArchiveImportMessages.AttachmentSizeMismatch, record.ArchivePath, content.BytesRead, size);
        }
    }

    private async Task<bool> CollidesAsync(ArchivePlan plan, CancellationToken cancellationToken)
    {
        var check = typeof(EfPersonalDataArchiveRestorer).GetMethod(
            nameof(AnyPublicIdAsync),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        foreach (var part in plan.Parts.Where(part =>
                     context.Model.FindEntityType(part.Part.EntityType)!.FindProperty("PublicId") is not null))
        {
            var ids = part.Records.Select(record => (Guid)record.Key!).ToArray();
            var any = check.MakeGenericMethod(part.Part.EntityType);
            if (await AnyChunkAsync(ids, chunk =>
                    (Task<bool>)any.Invoke(this, [chunk, cancellationToken])!))
            {
                return true;
            }
        }

        return false;
    }

    private Task<bool> AnyPublicIdAsync<TEntity>(Guid[] ids, CancellationToken cancellationToken)
        where TEntity : class =>
        context.Set<TEntity>().AnyAsync(item => ids.Contains(EF.Property<Guid>(item, "PublicId")), cancellationToken);

    private static async Task<bool> AnyChunkAsync<T>(T[] values, Func<T[], Task<bool>> any)
    {
        foreach (var chunk in values.Chunk(IdChunk))
        {
            if (await any(chunk))
            {
                return true;
            }
        }

        return false;
    }

    private async Task AuditAsync(UserProfile user, Guid importId, CancellationToken cancellationToken)
    {
        var subject = await context.AuditSubjects.SingleOrDefaultAsync(
            item => item.UserId == user.Id,
            cancellationToken);
        if (subject is null)
        {
            subject = new AuditSubject(user);
            context.AuditSubjects.Add(subject);
        }

        context.AuditEntries.Add(new AuditEntry(
            subject.SubjectReference,
            AuditOperation,
            AuditEntityType,
            importId,
            AuditOutcome.Succeeded,
            null,
            time.GetUtcNow()));
        await context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Whether the account holds any record but its profile: what <c>empty</c> mode refuses (FR-EX-17).</summary>
    internal static async Task<bool> HoldsRecordsAsync(
        AppDbContext context,
        long userId,
        CancellationToken cancellationToken) =>
        await context.Categories.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.Tags.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.Counterparties.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.FinancialAccounts.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.CreditCards.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.Investments.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.FinancialTransactions.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.RecurringTransactions.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.Budgets.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.Goals.AnyAsync(item => item.UserId == userId, cancellationToken) ||
        await context.ImportJobs.AnyAsync(item => item.UserId == userId, cancellationToken);

    // Replace mode removes what the deletion of an ended subscription's data removes, inside this transaction;
    // the removed records' stored objects are deleted once it commits. The user's archive imports stay, with their
    // background jobs and uploads: they are job state, not records, and one of them is running this restore.
    private async Task<string[]> PurgeAsync(UserProfile user, CancellationToken cancellationToken)
    {
        await EfBillingConnectionStore.RevokeLiveConnectionsAsync(context, user.Id, time.GetUtcNow(), cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        var records = await UserRecordsDeletion.CollectAsync(context, user, cancellationToken, keepImports: true);
        await UserRecordsDeletion.DeleteRecordsAsync(context, records, cancellationToken);

        // Bulk deletes bypassed the change tracker: what it still holds of the deleted rows is stale.
        context.ChangeTracker.Clear();

        return records.ObjectKeys;
    }

    private async Task DeleteObjectsAsync(IReadOnlyCollection<string> keys, string kind)
    {
        var orphaned = 0;
        foreach (var key in keys)
        {
            try
            {
                await objects.DeleteAsync(key, CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                orphaned++;
                logger.LogWarning(exception, "Deleting the {Kind} stored object {Key} failed", kind, key);
            }
        }

        if (orphaned > 0)
        {
            logger.LogWarning(
                "An archive restore left {Count} {Kind} stored objects that could not be deleted",
                orphaned,
                kind);
        }
    }

    private object KeyOf(object entity) => context.Entry(entity).Property("Id").CurrentValue!;

    // A serialization failure or a deadlock says nothing about the archive: the restore is abandoned and the error
    // rethrown, so the caller can run it again.
    internal static bool IsTransient(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected
        };

    // A lost connection says nothing about the archive either: the error is rethrown for the caller to run it again.
    internal static bool IsConnectionFailure(Exception exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is DbException { IsTransient: true } failure &&
                failure.SqlState is not (PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The attachment store refused a file: the store failed, not the archive.</summary>
    private sealed class StoreFailedException(string reason) : Exception(reason);

    // A unique public-id index refused the row: another account took the identifier meanwhile (a concurrent
    // restore of the same archive). PostgreSQL names the index; SQLite names the column.
    internal static bool IsPublicIdConflict(DbUpdateException exception) =>
        exception.InnerException switch
        {
            PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: { } constraint } =>
                constraint.EndsWith("_public_id", StringComparison.Ordinal),
            SqliteException { SqliteErrorCode: 19 } sqlite =>
                sqlite.Message.Contains(".public_id", StringComparison.Ordinal),
            _ => false
        };

    // ----- The field map: the builder's naming, read the other way (archive-format.md, "Mapping per part"). -----

    private static readonly Dictionary<(IModel Model, Type Type), IReadOnlyList<FieldSpec>> FieldCache = [];
    private static readonly Lock FieldCacheLock = new();

    private static IReadOnlyList<FieldSpec> FieldsOf(IModel model, Type type)
    {
        lock (FieldCacheLock)
        {
            if (FieldCache.TryGetValue((model, type), out var cached))
            {
                return cached;
            }
        }

        var entityType = model.FindEntityType(type) ??
            throw new InvalidOperationException($"{type.Name} is not mapped.");
        var fields = new List<FieldSpec>();
        foreach (var property in entityType.GetProperties())
        {
            if (property.PropertyInfo is null || property.Name == "Id")
            {
                continue;
            }

            var name = JsonName(property.Name);
            var foreignKey = property.GetContainingForeignKeys()
                .SingleOrDefault(key => key.Properties.Count == 1 && key.Properties[0] == property);
            if (foreignKey is not null && IsLong(property.ClrType))
            {
                var principal = foreignKey.PrincipalEntityType.ClrType;
                fields.Add(principal == typeof(Currency)
                    ? new FieldSpec(
                        name.EndsWith("Id", StringComparison.Ordinal) ? $"{name[..^2]}Code" : $"{name}Code",
                        FieldKind.Currency, property)
                    : principal == typeof(UserProfile)
                        ? new FieldSpec(name, FieldKind.Owner, property)
                        : principal == typeof(ImportedRecord)
                            ? new FieldSpec(name, FieldKind.ImportedRecordReference, property, Principal: principal)
                            : RestoredTypes.Contains(principal)
                                ? new FieldSpec(name, FieldKind.Reference, property, Principal: principal)
                                : new FieldSpec(name, FieldKind.DroppedReference, property));
                continue;
            }

            if (IsLong(property.ClrType) && property.Name != nameof(Attachment.SizeInBytes))
            {
                continue;
            }

            fields.Add(new FieldSpec(
                name,
                type == typeof(ImportedRecord) && property.Name == nameof(ImportedRecord.RawPayload)
                    ? FieldKind.RawPayload
                    : NormalizedSources.ContainsKey(property.Name)
                        ? FieldKind.Recomputed
                        : type == typeof(Attachment) && property.Name == nameof(Attachment.StorageKey)
                            ? FieldKind.Ignored
                            : FieldKind.Scalar,
                property));
        }

        foreach (var navigation in entityType.GetSkipNavigations())
        {
            fields.Add(navigation.PropertyInfo is null
                ? new FieldSpec($"{JsonName(navigation.Name)}Ids", FieldKind.SchemaOnly)
                : new FieldSpec($"{JsonName(navigation.Name)}Ids", FieldKind.Links, Navigation: navigation,
                    Principal: navigation.TargetEntityType.ClrType));
        }

        if (type == typeof(Attachment))
        {
            fields.Add(new FieldSpec("archivePath", FieldKind.ArchivePath));
        }

        if (type == typeof(ImportedRecord))
        {
            fields.Add(new FieldSpec("id", FieldKind.LocalId));
        }

        lock (FieldCacheLock)
        {
            FieldCache[(model, type)] = fields;
        }

        return fields;
    }

    private static string PartName(Type type) =>
        ArchiveRestoreOrder.Parts.SingleOrDefault(part => part.EntityType == type)?.Name ?? type.Name;

    private static string Label(JsonObject source, int position) =>
        source["publicId"] is JsonValue publicId && publicId.TryGetValue<string>(out var text)
            ? text
            : source["id"] is JsonValue id
                ? $"id {id.ToJsonString()}"
                : $"#{position}";

    private static bool IsLong(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(long);

    private static string JsonName(string value) => JsonNamingPolicy.CamelCase.ConvertName(value);

    private static ArchiveRefusalException Refusal(string template, params object?[] values) =>
        new(Format(template, values));

    private static string Format(string template, params object?[] values) =>
        string.Format(CultureInfo.InvariantCulture, template, values);

    [GeneratedRegex(@"^-?[0-9]+(?:\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex InstantPattern();

    private enum FieldKind
    {
        Scalar,
        RawPayload,
        Currency,
        Owner,
        Reference,
        ImportedRecordReference,
        DroppedReference,
        Links,
        SchemaOnly,
        Recomputed,
        Ignored,
        ArchivePath,
        LocalId
    }

    private sealed record FieldSpec(
        string Name,
        FieldKind Kind,
        IProperty? Property = null,
        ISkipNavigation? Navigation = null,
        Type? Principal = null);

    private sealed record PlannedReference(string Field, IProperty Property, Type Principal, object Key);

    private sealed record PlannedLinks(string Field, ISkipNavigation Navigation, Type Target, IReadOnlyList<Guid> Keys);

    private sealed class PlannedRecord(PersonalDataArchivePart part, string label, JsonObject source)
    {
        public PersonalDataArchivePart Part { get; } = part;
        public string Label { get; } = label;
        public JsonObject Source { get; } = source;
        public object? Key { get; set; }
        public string? ArchivePath { get; set; }
        public List<(IProperty Property, object? Value)> Values { get; } = [];
        public List<PlannedReference> References { get; } = [];
        public List<PlannedLinks> Links { get; } = [];
    }

    private sealed record PartPlan(PersonalDataArchivePart Part, IReadOnlyList<PlannedRecord> Records);

    private sealed record ProfilePlan(string DisplayName, long DisplayCurrencyId);

    private sealed record ArchivePlan(ProfilePlan? Profile, IReadOnlyList<PartPlan> Parts);
}
