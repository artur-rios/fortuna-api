namespace ArturRios.Fortuna.Shared.Messages;

/// <summary>
///     Why a personal-data archive was not restored (FR-EX-21). Each reason names the part or file at fault; the
///     placeholders are filled with <see cref="string.Format(string, object?[])" />.
/// </summary>
public static class ArchiveImportMessages
{
    /// <summary>The code of an <c>empty</c>-mode import into an account that holds records (UC-92 AF-01).</summary>
    public const string AccountNotEmpty = "account-not-empty";

    public const string UserNotFound = UserProfileMessages.ProfileNotFound;
    public const string NotAZip = "The archive is not a ZIP file.";
    public const string ManifestMissing = "The archive has no manifest.json.";
    public const string ManifestUnreadable = "manifest.json cannot be read: {0}";

    public const string ArchiveTypeUnsupported =
        "manifest.json declares the archive type {0}; only fortuna-personal-data archives are restored.";

    public const string SchemaVersionUnsupported =
        "{0} declares schema version {1}; only version 1 is restored.";

    public const string PartMissing =
        "The manifest lists the part {0} at {1}, which the archive does not contain.";

    public const string PartUnreadable = "The part {0} ({1}) cannot be read: {2}";

    public const string AttachmentFileMissing =
        "The manifest lists the attachment file {0}, which the archive does not contain.";

    public const string FieldUnknown =
        "{0}: the record {1} has the field {2}, which this server does not know (the archive was written by a newer version).";

    public const string DocumentFieldUnknown =
        "{0} has the field {1}, which this server does not know (the archive was written by a newer version).";

    public const string FieldMissing = "{0}: the record {1} has no {2}.";
    public const string FieldInvalid = "{0}: the record {1} has an invalid {2}: {3}";
    public const string RecordDuplicated = "{0}: the record {1} appears more than once.";

    public const string ReferenceUnknown =
        "{0}: the record {1} names {2} {3} in {4}, which the archive does not contain.";

    public const string CurrencyUnknown =
        "{0}: the record {1} names the currency {2} in {3}, which this server does not know.";

    public const string AttachmentFileUnlisted =
        "attachments: the record {0} has no file and is not listed in missingAttachments.";

    public const string AttachmentSizeMismatch =
        "attachments: the file {0} holds {1} bytes, but its record says {2}.";

    public const string AttachmentNotStored = "attachments: the file {0} could not be stored.";

    public const string AttachmentPathInvalid =
        "attachments: the record {0} names the file {1}; a file listed in the manifest under attachments/{2}/ is required.";

    public const string MissingAttachmentUnknown =
        "manifest.json lists the missing attachment {0}, which no attachment record names.";

    public const string PartUnlisted = "manifest.json does not list the part {0}.";
    public const string PartCountMismatch = "{0}: the manifest counts {1} records, but {2} holds {3}.";
    public const string PartCountExceeded = "{0}: the manifest counts {1} records, but {2} holds more.";
    public const string RecordsExceeded = "The archive's parts count more than {0} records.";
    public const string ManifestSizeExceeded = "manifest.json is larger than {0} bytes.";
    public const string RecordSizeExceeded = "{0}: {1} holds a record or field larger than {2} bytes.";
    public const string EntryDuplicated = "The archive holds {0} more than once.";
    public const string EntriesExceeded = "The archive holds more than {0} entries.";

    public const string EntryCorrupt =
        "{0} cannot be read: the file is corrupt, encrypted or compressed in a way this server does not read.";

    public const string DataSizeExceeded = "{0}: the archive's data parts exceed the limit of {1} bytes.";
    public const string ArchiveSizeExceeded = "{0}: the archive's content exceeds the limit of {1} bytes.";

    public const string ArchiveCollides =
        "Records in this archive already belong to another account on this server.";

    public const string ImportAlreadyRestored = "This import has already been restored.";
    public const string RecordsRefused = "{0}: the records break a rule of this server.";
    public const string AccountNotCleared = "The account's current records could not be removed.";

    // ----- The import's routes and job (UC-92). -----

    /// <summary>
    ///     The reason of an import whose archive's attachments would pass the plan's allowance (FR-BL-14, UC-92
    ///     AF-03): the code of <c>BillingRefusal.AttachmentQuota</c>, used as the reason as <see cref="AccountNotEmpty" /> is.
    /// </summary>
    public const string AttachmentQuota = "attachment-quota";

    public const string Accepted = "The personal data archive import was queued successfully.";
    public const string RetrievedSuccessfully = "The personal data archive import was retrieved successfully.";
    public const string NotFound = "The personal data archive import was not found.";
    public const string Expired = "The personal data archive import has expired.";
    public const string ModeInvalid = "The mode must be empty or replace.";
    public const string ArchiveRequired = "An archive file is required.";
    public const string FileTooLarge = "The archive exceeds the configured size limit.";

    public const string AttachmentQuotaExceeded =
        "The archive's attachments would take the plan's attachment storage past its allowance.";

    public const string StorageUnavailable = "Personal data archive import storage is unavailable.";
    public const string ArchiveMissing = "The uploaded archive is no longer stored; upload it again.";

    public const string RestoreConflicted =
        "The account changed while the archive was being restored, for example by a bank synchronization; " +
        "try the import again in a few minutes.";

    public const string ImportInterrupted =
        "The import was interrupted too many times and was stopped; import the archive again.";

    public const string RestoreFailed = "The archive could not be restored.";
    public const string NoLongerRunning = "The personal data archive import is no longer running.";
    public const string ImportBusy = "Another run is restoring this personal data archive import.";
}
