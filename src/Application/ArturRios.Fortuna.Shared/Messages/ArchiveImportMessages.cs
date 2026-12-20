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
    public const string RecordsRefused = "{0}: the records could not be written ({1}).";
}
