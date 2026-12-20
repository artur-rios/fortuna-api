//! Reading a personal-data archive for a restore (UC-92, FR-EX-16…22): the ZIP and its manifest
//! are checked as the API's `ArchiveReader` checks them, then every restored part's records are
//! mapped by [`archive_format`] into the core's records and checked against each other, nothing
//! written yet. A refusal's reason names the part, record, field or file at fault, never a value
//! the archive holds (`docs/archive-format.md`, "Rules a restore applies").

use std::collections::{BTreeMap, HashMap, HashSet};
use std::io::{Cursor, Read};

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use rust_decimal::Decimal;
use serde_json::{Map, Value};
use uuid::Uuid;
use zip::ZipArchive;
use zip::result::ZipError;

use crate::archive_format::{
    self, AMOUNT_DUE_OFFSET, PURCHASE_TOTAL_OFFSET, RESTORED_PARTS, archive_label, canonical_uuid,
};
use crate::operation::{currency_supported, decimal_number, value_decimal};

/// The largest archive a native host imports (`docs/archive-format.md`, "Size"): the archive is
/// held whole in memory while it is read.
pub(crate) const MAX_IMPORT_ARCHIVE_BYTES: usize = 512 * 1024 * 1024;

/// The largest archive the web core imports. wasm32's linear memory is 4 GiB at most and never
/// shrinks, and while an import is queued it holds the request text, its C copy, the decoded
/// archive and the plan's attachment bytes at once: past this a large archive could trap the
/// worker, which then stays crashed until the page reloads.
pub(crate) const MAX_WEB_IMPORT_ARCHIVE_BYTES: usize = 128 * 1024 * 1024;

/// The limit of this build's target.
pub(crate) const IMPORT_ARCHIVE_LIMIT: usize = import_limit_for(cfg!(target_arch = "wasm32"));

/// The archive size limit of the web core (`web`) or of a native host.
pub(crate) const fn import_limit_for(web: bool) -> usize {
    if web {
        MAX_WEB_IMPORT_ARCHIVE_BYTES
    } else {
        MAX_IMPORT_ARCHIVE_BYTES
    }
}

#[cfg(test)]
thread_local! {
    static ARCHIVE_LIMIT: std::cell::Cell<usize> =
        const { std::cell::Cell::new(IMPORT_ARCHIVE_LIMIT) };
}

/// The archive size limit: [`IMPORT_ARCHIVE_LIMIT`], or in a test the limit it set.
pub(crate) fn archive_limit() -> usize {
    #[cfg(test)]
    return ARCHIVE_LIMIT.with(std::cell::Cell::get);
    #[cfg(not(test))]
    IMPORT_ARCHIVE_LIMIT
}

/// Lowers the size limit on the calling thread, so a test need not build a 512 MiB archive.
#[cfg(test)]
pub(crate) fn set_import_archive_limit_for_test(limit: usize) {
    ARCHIVE_LIMIT.with(|cell| cell.set(limit));
}

/// How much of an archive a restore reads, checked on the sizes the ZIP declares, for an early
/// refusal, and on the bytes actually inflated, since the declared sizes may lie. The API's
/// `ArchiveReadLimits`, with a lower total: the core's archive is at most
/// [`IMPORT_ARCHIVE_LIMIT`] and its attachments barely compress.
#[derive(Clone, Copy, Debug)]
pub(crate) struct ReadLimits {
    pub(crate) entries: u64,
    pub(crate) data_bytes: u64,
    pub(crate) total_bytes: u64,
}

impl ReadLimits {
    /// The limits of this build's target.
    pub(crate) const DEFAULT: Self = Self::for_target(cfg!(target_arch = "wasm32"));

    /// The limits of the web core (`web`) or of a native host. What is inflated is held parsed,
    /// about twice over, while the plan is built: the web core, whose archive is at most
    /// [`MAX_WEB_IMPORT_ARCHIVE_BYTES`], reads a quarter of a native host's, so a small archive
    /// that inflates far cannot trap its worker.
    pub(crate) const fn for_target(web: bool) -> Self {
        if web {
            Self {
                entries: 100_000,
                data_bytes: 128 * 1024 * 1024,
                total_bytes: 256 * 1024 * 1024,
            }
        } else {
            Self {
                entries: 100_000,
                data_bytes: 512 * 1024 * 1024,
                total_bytes: 1024 * 1024 * 1024,
            }
        }
    }
}

/// One record a restore writes: the core's resource, its body and the archive fields it keeps
/// aside.
#[derive(Debug, Clone)]
pub(crate) struct PlannedRecord {
    pub(crate) resource: String,
    pub(crate) body: Value,
    pub(crate) extra: Option<Value>,
    /// An attachment's file. It is kept as bytes until the record is written, where it becomes
    /// the body's base64 `content` one record at a time: the plan never holds every file twice.
    pub(crate) file: Option<Vec<u8>>,
}

impl PlannedRecord {
    /// The body as it is stored: with the file, if any, as its base64 `content`.
    pub(crate) fn stored_body(&self) -> Result<String, serde_json::Error> {
        match (&self.file, self.body.as_object()) {
            (Some(file), Some(body)) => {
                let mut body = body.clone();
                body.insert("content".to_owned(), Value::String(STANDARD.encode(file)));
                serde_json::to_string(&body)
            }
            _ => serde_json::to_string(&self.body),
        }
    }
}

/// What the profile takes from the archive: its display name and currency only.
#[derive(Debug, Clone)]
pub(crate) struct PlannedProfile {
    pub(crate) display_name: String,
    pub(crate) display_currency: String,
}

/// Everything a restore writes: the profile, the records in the order they are written
/// (dependencies first), the import jobs, and the records restored per part.
#[derive(Debug, Default)]
pub(crate) struct RestorePlan {
    pub(crate) profile: Option<PlannedProfile>,
    pub(crate) records: Vec<PlannedRecord>,
    pub(crate) jobs: Vec<PlannedRecord>,
    pub(crate) counts: BTreeMap<String, i64>,
}

const MANIFEST: &str = "manifest.json";
const ARCHIVE_TYPE: &str = "fortuna-personal-data";
const MANIFEST_FIELDS: [&str; 7] = [
    "schemaVersion",
    "archiveType",
    "generatedAt",
    "expiresAt",
    "parts",
    "attachments",
    "missingAttachments",
];
const PART_ITEM_FIELDS: [&str; 4] = ["name", "path", "schema", "count"];
const PART_FIELDS: [&str; 2] = ["schemaVersion", "records"];
/// The parts a restore never reads, which a manifest may list or leave out.
const NEVER_RESTORED: [&str; 6] = [
    "local-account",
    "connections",
    "connection-resources",
    "processing-consents",
    "audit-entries",
    "export-history",
];

const NOT_A_ZIP: &str = "The archive is not a ZIP file.";
const MANIFEST_MISSING: &str = "The archive has no manifest.json.";
const ARCHIVE_TYPE_UNSUPPORTED: &str = "manifest.json declares another archive type; only fortuna-personal-data archives are restored.";
const MISSING_ATTACHMENT_UNKNOWN: &str =
    "manifest.json lists a missing attachment that no attachment record names.";
const ENTRY_DUPLICATED_UNNAMED: &str = "The archive holds an entry more than once.";

/// The references between restored parts: the part, its field and the part it names. Each is a
/// uuid or a list of them; a reference to a never-restored part (`import-jobs.connectionId`) is
/// not checked.
const REFERENCES: [(&str, &str, &str); 26] = [
    ("categories", "parentId", "categories"),
    ("credit-card-statements", "creditCardId", "credit-cards"),
    (
        "credit-card-statements",
        "settlementTransactionId",
        "transactions",
    ),
    ("investment-movements", "investmentId", "investments"),
    ("investment-valuations", "investmentId", "investments"),
    ("transactions", "categoryId", "categories"),
    ("transactions", "counterpartyId", "counterparties"),
    ("transactions", "creditCardId", "credit-cards"),
    ("transactions", "financialAccountId", "financial-accounts"),
    ("transactions", "installmentPlanId", "installment-plans"),
    (
        "transactions",
        "recurringTransactionId",
        "recurring-transactions",
    ),
    ("transactions", "statementId", "credit-card-statements"),
    ("transactions", "tagsIds", "tags"),
    ("transfers", "outboundTransactionId", "transactions"),
    ("transfers", "inboundTransactionId", "transactions"),
    (
        "transfers",
        "inboundInvestmentMovementId",
        "investment-movements",
    ),
    ("installment-plans", "creditCardId", "credit-cards"),
    ("recurring-transactions", "categoryId", "categories"),
    ("recurring-transactions", "counterpartyId", "counterparties"),
    ("recurring-transactions", "creditCardId", "credit-cards"),
    (
        "recurring-transactions",
        "financialAccountId",
        "financial-accounts",
    ),
    ("budgets", "categoriesIds", "categories"),
    ("goals", "accountsIds", "financial-accounts"),
    ("goals", "investmentsIds", "investments"),
    ("attachments", "transactionId", "transactions"),
    ("imported-records", "importJobId", "import-jobs"),
];

/// Reads and checks the archive `content`: the plan of its restore, or the reason it is refused.
pub(crate) fn read(content: &[u8], limits: &ReadLimits) -> Result<RestorePlan, String> {
    let mut archive = Archive::open(content, *limits)?;
    let manifest = archive.manifest()?;

    // Every restored part, read and mapped: the archive's record beside the core's.
    let mut parts: BTreeMap<&'static str, Vec<(Value, PlannedRecord)>> = BTreeMap::new();
    for part in RESTORED_PARTS {
        let (path, count) = manifest.parts[part].clone();
        let records = archive.records(part, &path, count)?;
        let mut mapped = Vec::with_capacity(records.len());
        for (index, record) in records.into_iter().enumerate() {
            let (resource, body, extra) =
                archive_format::from_archive_record_at(part, &record, Some(index + 1))
                    .map_err(|error| format!("{error}."))?;
            mapped.push((
                record,
                PlannedRecord {
                    resource,
                    body,
                    extra,
                    file: None,
                },
            ));
        }
        parts.insert(part, mapped);
    }

    let ids = identities(&parts)?;
    check_references(&parts, &ids)?;
    check_currencies(&parts)?;
    attach_files(&mut archive, &manifest, &mut parts)?;
    derive(&mut parts);

    let mut plan = RestorePlan::default();
    for part in RESTORED_PARTS {
        let records = parts.remove(part).unwrap_or_default();
        plan.counts.insert(part.to_owned(), records.len() as i64);
        match part {
            "profile" => {
                if records.len() > 1 {
                    return Err("profile: the part holds more than one record.".to_owned());
                }
                plan.profile = records
                    .into_iter()
                    .next()
                    .map(|(_, profile)| profile_of(profile.body));
            }
            "import-jobs" => plan.jobs = records.into_iter().map(|(_, job)| job).collect(),
            _ => plan
                .records
                .extend(records.into_iter().map(|(_, record)| record)),
        }
    }
    if let Some(profile) = &plan.profile
        && profile.display_name.chars().count() > 200
    {
        return Err("profile: displayName is longer than 200 characters.".to_owned());
    }
    Ok(plan)
}

fn profile_of(body: Value) -> PlannedProfile {
    let text = |name: &str| body[name].as_str().unwrap_or_default().to_owned();
    PlannedProfile {
        display_name: text("displayName"),
        display_currency: text("displayCurrencyCode"),
    }
}

/// What the manifest says: each restored part's path and record count, the attachment files it
/// lists and the attachments whose file was missing.
struct Manifest {
    parts: HashMap<&'static str, (String, u64)>,
    attachments: HashSet<String>,
    missing: HashSet<String>,
}

/// An open archive: every entry is read through [`Archive::entry`], which counts what it
/// inflates against the limits.
struct Archive<'a> {
    zip: ZipArchive<Cursor<&'a [u8]>>,
    limits: ReadLimits,
    data_read: u64,
    total_read: u64,
}

impl<'a> Archive<'a> {
    /// Opens the ZIP once its directory has passed the entry limit and holds no name twice. The
    /// count its end record declares is checked first: the directory of a million empty entries
    /// would be held in memory before any limit applied.
    fn open(content: &'a [u8], limits: ReadLimits) -> Result<Self, String> {
        let directory = Directory::read(content, limits.entries).ok_or(NOT_A_ZIP)?;
        if directory.declared > limits.entries || directory.names.len() as u64 > limits.entries {
            return Err(entries_exceeded(limits.entries));
        }
        let mut seen = HashSet::new();
        for name in &directory.names {
            if !seen.insert(name.as_slice()) {
                return Err(format!(
                    "The archive holds {} more than once.",
                    String::from_utf8_lossy(name)
                ));
            }
        }
        if directory.declared_bytes > limits.total_bytes {
            return Err(format!(
                "The archive's content exceeds the limit of {} bytes.",
                limits.total_bytes
            ));
        }
        let zip = ZipArchive::new(Cursor::new(content)).map_err(|_| NOT_A_ZIP.to_owned())?;
        if zip.has_duplicate_names() {
            return Err(ENTRY_DUPLICATED_UNNAMED.to_owned());
        }
        if zip.len() as u64 > limits.entries {
            return Err(entries_exceeded(limits.entries));
        }
        Ok(Self {
            zip,
            limits,
            data_read: 0,
            total_read: 0,
        })
    }

    fn contains(&self, path: &str) -> bool {
        self.zip.index_for_name(path).is_some()
    }

    /// The size the archive declares for the entry at `path`.
    fn declared_size(&mut self, path: &str) -> Option<u64> {
        self.zip.by_name(path).ok().map(|entry| entry.size())
    }

    /// The bytes of the entry at `path`, inflated within the limits (a data part counts
    /// against both, an attachment against the total), and checked against its declared length
    /// and checksum.
    fn entry(&mut self, path: &str, data: bool) -> Result<Vec<u8>, String> {
        let corrupt = || entry_corrupt(path);
        let mut entry = match self.zip.by_name(path) {
            Ok(entry) => entry,
            Err(ZipError::FileNotFound) => {
                return Err(format!(
                    "The manifest lists the attachment file {path}, which the archive does not contain."
                ));
            }
            Err(_) => return Err(corrupt()),
        };
        let declared = entry.size();
        let total_left = self.limits.total_bytes.saturating_sub(self.total_read);
        let data_left = self.limits.data_bytes.saturating_sub(self.data_read);
        let budget = if data {
            total_left.min(data_left)
        } else {
            total_left
        };
        let mut bytes = Vec::with_capacity(declared.min(budget).min(64 * 1024 * 1024) as usize);
        let read = (&mut entry)
            .take(budget.saturating_add(1))
            .read_to_end(&mut bytes)
            .map_err(|_| corrupt())? as u64;
        if read > budget {
            return Err(if data && read > data_left {
                format!(
                    "{path}: the archive's data parts exceed the limit of {} bytes.",
                    self.limits.data_bytes
                )
            } else {
                format!(
                    "{path}: the archive's content exceeds the limit of {} bytes.",
                    self.limits.total_bytes
                )
            });
        }
        if read != declared {
            return Err(corrupt());
        }
        self.total_read += read;
        if data {
            self.data_read += read;
        }
        Ok(bytes)
    }

    /// The JSON object the entry at `path` holds.
    fn document(
        &mut self,
        path: &str,
        unreadable: impl Fn(&str) -> String,
    ) -> Result<Map<String, Value>, String> {
        let bytes = self.entry(path, true)?;
        match serde_json::from_slice::<Value>(&bytes) {
            Ok(Value::Object(document)) => Ok(document),
            Ok(_) => Err(unreadable("not a JSON object")),
            Err(_) => Err(unreadable("it is not valid JSON")),
        }
    }

    /// Checks the manifest: one of ours at schema version 1, listing every restored part, each
    /// of which is in the archive, and attachment files that are all there.
    fn manifest(&mut self) -> Result<Manifest, String> {
        if !self.contains(MANIFEST) {
            return Err(MANIFEST_MISSING.to_owned());
        }
        let unreadable = |why: &str| format!("manifest.json cannot be read: {why}.");
        if self
            .declared_size(MANIFEST)
            .is_some_and(|size| size > self.limits.data_bytes)
        {
            return Err(data_exceeded(MANIFEST, self.limits.data_bytes));
        }
        let manifest = self.document(MANIFEST, unreadable)?;
        if manifest.get("archiveType").and_then(Value::as_str) != Some(ARCHIVE_TYPE) {
            return Err(ARCHIVE_TYPE_UNSUPPORTED.to_owned());
        }
        if manifest.get("schemaVersion").and_then(Value::as_i64) != Some(1) {
            return Err(version_unsupported(MANIFEST));
        }
        refuse_unknown_fields(&manifest, MANIFEST, &MANIFEST_FIELDS)?;
        let listed = manifest
            .get("parts")
            .and_then(Value::as_array)
            .ok_or_else(|| unreadable("it has no parts list"))?;

        let mut parts = HashMap::new();
        let mut declared_data = self.declared_size(MANIFEST).unwrap_or_default();
        for item in listed {
            let text = |name: &str| {
                item.get(name)
                    .and_then(Value::as_str)
                    .filter(|text| !text.is_empty())
            };
            let (Some(item_object), Some(name), Some(path)) =
                (item.as_object(), text("name"), text("path"))
            else {
                return Err(unreadable("a part has no name or path"));
            };
            let known = RESTORED_PARTS
                .iter()
                .chain(NEVER_RESTORED.iter())
                .find(|known| **known == name);
            let label = known.map_or_else(
                || "manifest.json (a part)".to_owned(),
                |known| format!("manifest.json (part {known})"),
            );
            refuse_unknown_fields(item_object, &label, &PART_ITEM_FIELDS)?;
            // Parts a restore never reads may be present or absent.
            let Some(part) = RESTORED_PARTS.iter().find(|part| **part == name) else {
                continue;
            };
            let count = item
                .get("count")
                .and_then(Value::as_u64)
                .ok_or_else(|| unreadable(&format!("the part {part} has no record count")))?;
            if !self.contains(path) {
                return Err(format!(
                    "The manifest lists the part {part} at {path}, which the archive does not contain."
                ));
            }
            if parts.insert(*part, (path.to_owned(), count)).is_some() {
                return Err(unreadable(&format!("the part {part} is listed twice")));
            }
            declared_data += self.declared_size(path).unwrap_or_default();
            if declared_data > self.limits.data_bytes {
                return Err(data_exceeded(path, self.limits.data_bytes));
            }
        }
        // Both sides write every part: a manifest that leaves one out is truncated, and in
        // replace mode the records it left out would be lost without a word.
        if let Some(part) = RESTORED_PARTS
            .iter()
            .find(|part| !parts.contains_key(*part))
        {
            return Err(format!("manifest.json does not list the part {part}."));
        }

        let mut attachments = HashSet::new();
        for path in manifest
            .get("attachments")
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
        {
            let path = path
                .as_str()
                .filter(|path| !path.is_empty())
                .ok_or_else(|| unreadable("an attachment path is not a string"))?;
            if !self.contains(path) {
                return Err(format!(
                    "The manifest lists the attachment file {path}, which the archive does not contain."
                ));
            }
            attachments.insert(path.to_owned());
        }
        let mut missing = HashSet::new();
        for id in manifest
            .get("missingAttachments")
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
        {
            let id = id
                .as_str()
                .and_then(canonical_uuid)
                .ok_or_else(|| unreadable("a missing attachment is not an identifier"))?;
            missing.insert(id);
        }
        Ok(Manifest {
            parts,
            attachments,
            missing,
        })
    }

    /// The records of the restored `part` at `path`: a document at schema version 1 holding
    /// the number of records the manifest counts.
    fn records(&mut self, part: &str, path: &str, count: u64) -> Result<Vec<Value>, String> {
        let unreadable = |why: &str| format!("The part {part} ({path}) cannot be read: {why}.");
        let mut document = self.document(path, unreadable)?;
        if document.get("schemaVersion").and_then(Value::as_i64) != Some(1) {
            return Err(version_unsupported(path));
        }
        refuse_unknown_fields(&document, path, &PART_FIELDS)?;
        let Some(Value::Array(records)) = document.remove("records") else {
            return Err(unreadable("it has no records list"));
        };
        if records.len() as u64 != count {
            return Err(format!(
                "{part}: the manifest counts {count} records, but {path} holds {}.",
                records.len()
            ));
        }
        Ok(records)
    }
}

/// What a ZIP's directory declares, read from its records alone, without the zip crate: the
/// entry count its end record states, the names a walk of the directory finds (stopping past
/// `limit`) and the uncompressed sizes they declare. The API's `ZipCentralDirectory`.
struct Directory {
    declared: u64,
    names: Vec<Vec<u8>>,
    declared_bytes: u64,
}

impl Directory {
    const END_SIGNATURE: u32 = 0x0605_4b50;
    const ZIP64_LOCATOR_SIGNATURE: u32 = 0x0706_4b50;
    const ZIP64_END_SIGNATURE: u32 = 0x0606_4b50;
    const RECORD_SIGNATURE: u32 = 0x0201_4b50;
    const END_SIZE: usize = 22;
    const LOCATOR_SIZE: usize = 20;
    const ZIP64_END_SIZE: usize = 56;
    const RECORD_SIZE: usize = 46;

    /// `None` when `content` has no end record: it is not a ZIP.
    fn read(content: &[u8], limit: u64) -> Option<Self> {
        let (declared, offset, size) = Self::end(content)?;
        let mut names = Vec::new();
        let mut declared_bytes: u64 = 0;
        let end = offset.saturating_add(size).min(content.len() as u64) as usize;
        let mut at = usize::try_from(offset).ok()?;
        while at
            .checked_add(Self::RECORD_SIZE)
            .is_some_and(|record_end| record_end <= end)
            && names.len() as u64 <= limit
        {
            if u32_at(content, at)? != Self::RECORD_SIGNATURE {
                break;
            }
            let name_length = usize::from(u16_at(content, at + 28)?);
            let extra_length = usize::from(u16_at(content, at + 30)?);
            let comment_length = usize::from(u16_at(content, at + 32)?);
            let name = content.get(at + Self::RECORD_SIZE..at + Self::RECORD_SIZE + name_length)?;
            // A size of 0xFFFFFFFF is in the Zip64 extra field; the inflated bytes are counted
            // as they are read in any case.
            let uncompressed = u32_at(content, at + 24)?;
            if uncompressed != u32::MAX {
                declared_bytes = declared_bytes.saturating_add(u64::from(uncompressed));
            }
            names.push(name.to_vec());
            at += Self::RECORD_SIZE + name_length + extra_length + comment_length;
        }
        Some(Self {
            declared,
            names,
            declared_bytes,
        })
    }

    /// The end record's entry count, directory offset and directory size; the Zip64 end
    /// record's when the end record marks its fields as held there. As the zip readers do, the
    /// last end signature whose comment fits in the file is taken.
    fn end(content: &[u8]) -> Option<(u64, u64, u64)> {
        if content.len() < Self::END_SIZE {
            return None;
        }
        let tail_start = content
            .len()
            .saturating_sub(Self::END_SIZE + usize::from(u16::MAX));
        let mut at = content.len() - Self::END_SIZE;
        loop {
            if u32_at(content, at)? == Self::END_SIGNATURE
                && at + Self::END_SIZE + usize::from(u16_at(content, at + 20)?) <= content.len()
            {
                break;
            }
            if at == tail_start {
                return None;
            }
            at -= 1;
        }
        let count = u64::from(u16_at(content, at + 10)?);
        let size = u64::from(u32_at(content, at + 12)?);
        let offset = u64::from(u32_at(content, at + 16)?);
        let marked = count == u64::from(u16::MAX)
            || size == u64::from(u32::MAX)
            || offset == u64::from(u32::MAX);
        if !marked || at < Self::LOCATOR_SIZE {
            return Some((count, offset, size));
        }
        let locator = at - Self::LOCATOR_SIZE;
        if u32_at(content, locator)? != Self::ZIP64_LOCATOR_SIGNATURE {
            return Some((count, offset, size));
        }
        // The locator's offset is the archive's word: one past the content refuses it.
        let zip64 = usize::try_from(u64_at(content, locator + 8)?).ok()?;
        if zip64
            .checked_add(Self::ZIP64_END_SIZE)
            .is_none_or(|end| end > content.len())
            || u32_at(content, zip64)? != Self::ZIP64_END_SIGNATURE
        {
            return None;
        }
        Some((
            u64_at(content, zip64 + 32)?,
            u64_at(content, zip64 + 48)?,
            u64_at(content, zip64 + 40)?,
        ))
    }
}

fn u16_at(content: &[u8], at: usize) -> Option<u16> {
    Some(u16::from_le_bytes(
        content.get(at..at + 2)?.try_into().ok()?,
    ))
}

fn u32_at(content: &[u8], at: usize) -> Option<u32> {
    Some(u32::from_le_bytes(
        content.get(at..at + 4)?.try_into().ok()?,
    ))
}

fn u64_at(content: &[u8], at: usize) -> Option<u64> {
    Some(u64::from_le_bytes(
        content.get(at..at + 8)?.try_into().ok()?,
    ))
}

fn entries_exceeded(limit: u64) -> String {
    format!("The archive holds more than {limit} entries.")
}

fn entry_corrupt(path: &str) -> String {
    format!(
        "{path} cannot be read: the file is corrupt, encrypted or compressed in a way this core does not read."
    )
}

fn data_exceeded(path: &str, limit: u64) -> String {
    format!("{path}: the archive's data parts exceed the limit of {limit} bytes.")
}

fn version_unsupported(path: &str) -> String {
    format!("{path} declares a schema version other than 1; only version 1 is restored.")
}

/// A field this core does not know was written by a newer version, whose meaning a restore
/// cannot keep.
fn refuse_unknown_fields(
    document: &Map<String, Value>,
    path: &str,
    known: &[&str],
) -> Result<(), String> {
    match document.keys().find(|name| !known.contains(&name.as_str())) {
        Some(unknown) => Err(format!(
            "{path} has the field {unknown}, which this core does not know (the archive was written by a newer version)."
        )),
        None => Ok(()),
    }
}

/// The identifiers of each part's records, refusing a record that appears twice: the canonical
/// `publicId`s, and the imported records' archive-local numbers.
fn identities(
    parts: &BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>,
) -> Result<HashMap<&'static str, HashSet<String>>, String> {
    let mut ids = HashMap::new();
    for (part, records) in parts {
        if *part == "profile" {
            continue;
        }
        let mut seen = HashSet::new();
        for (index, (record, planned)) in records.iter().enumerate() {
            let id = if *part == "imported-records" {
                planned.body["number"].to_string()
            } else {
                planned.body["id"].as_str().unwrap_or_default().to_owned()
            };
            if !seen.insert(id) {
                return Err(format!(
                    "{part}: the record {} appears more than once.",
                    archive_label(record, Some(index + 1))
                ));
            }
        }
        ids.insert(*part, seen);
    }
    Ok(ids)
}

/// Every reference names a record of the archive (`docs/archive-format.md`, "References").
fn check_references(
    parts: &BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>,
    ids: &HashMap<&'static str, HashSet<String>>,
) -> Result<(), String> {
    let unknown = |part: &str, record: &Value, index: usize, field: &str| {
        format!(
            "{part}: the record {} names a record in {field} that the archive does not contain.",
            archive_label(record, Some(index + 1))
        )
    };
    for (part, field, target) in REFERENCES {
        let known = &ids[target];
        for (index, (record, _)) in parts[part].iter().enumerate() {
            let named: Vec<&Value> = match record.get(field) {
                Some(Value::Array(items)) => items.iter().collect(),
                Some(Value::Null) | None => Vec::new(),
                Some(value) => vec![value],
            };
            if named.into_iter().any(|id| {
                id.as_str()
                    .and_then(canonical_uuid)
                    .is_none_or(|id| !known.contains(&id))
            }) {
                return Err(unknown(part, record, index, field));
            }
        }
    }
    let numbers = &ids["imported-records"];
    for (index, (record, _)) in parts["transactions"].iter().enumerate() {
        let named = &record["importedRecordId"];
        if !named.is_null() && !numbers.contains(&named.to_string()) {
            return Err(unknown("transactions", record, index, "importedRecordId"));
        }
    }
    Ok(())
}

/// Currencies are reference data, resolved by code: a code this core does not know refuses the
/// restore.
fn check_currencies(
    parts: &BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>,
) -> Result<(), String> {
    for (part, records) in parts {
        for (index, (record, _)) in records.iter().enumerate() {
            let Some(object) = record.as_object() else {
                continue;
            };
            for (field, value) in object {
                let currency = field == "currencyCode" || field.ends_with("CurrencyCode");
                if let (true, Some(code)) = (currency, value.as_str())
                    && !currency_supported(code)
                {
                    return Err(format!(
                        "{part}: the record {} names a currency in {field} that this core does not know.",
                        archive_label(record, Some(index + 1))
                    ));
                }
            }
        }
    }
    Ok(())
}

/// Puts each attachment's file into its record as base64 `content`, checking the file is the
/// one the manifest lists under `attachments/{publicId:N}/` and holds the bytes the record
/// states; an attachment the manifest lists as missing restores without one.
fn attach_files(
    archive: &mut Archive<'_>,
    manifest: &Manifest,
    parts: &mut BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>,
) -> Result<(), String> {
    let attachments = parts
        .get_mut("attachments")
        .map_or(&mut [][..], Vec::as_mut_slice);
    let named: HashSet<String> = attachments
        .iter()
        .filter_map(|(_, planned)| planned.body["id"].as_str().map(str::to_owned))
        .collect();
    if manifest.missing.iter().any(|id| !named.contains(id)) {
        return Err(MISSING_ATTACHMENT_UNKNOWN.to_owned());
    }
    for (index, (record, planned)) in attachments.iter_mut().enumerate() {
        let id = planned.body["id"].as_str().unwrap_or_default().to_owned();
        let label = archive_label(record, Some(index + 1));
        let Some(path) = record["archivePath"].as_str() else {
            if manifest.missing.contains(&id) {
                continue;
            }
            return Err(format!(
                "attachments: the record {label} has no file and is not listed in missingAttachments."
            ));
        };
        let folder = Uuid::parse_str(&id)
            .map(|id| id.simple().to_string())
            .unwrap_or_default();
        let in_folder = path
            .split_once('/')
            .and_then(|(root, rest)| (root == "attachments").then_some(rest))
            .and_then(|rest| rest.split_once('/'))
            .is_some_and(|(owner, name)| {
                owner.eq_ignore_ascii_case(&folder) && !name.is_empty() && !name.contains('/')
            });
        if !in_folder || !manifest.attachments.contains(path) {
            return Err(format!(
                "attachments: the record {label} names a file that the manifest does not list under attachments/{folder}/."
            ));
        }
        let file = archive.entry(path, false)?;
        if planned.body["sizeInBytes"].as_u64() != Some(file.len() as u64) {
            return Err(format!(
                "attachments: the file {path} does not hold the number of bytes its record states."
            ));
        }
        planned.file = Some(file);
    }
    Ok(())
}

/// What the core derives from other records when it serves them, set on the restored records
/// (`docs/archive-format.md`, *derived, not archived*): a transfer's legs, a reconciled
/// transaction's import, a transfer's figures from its legs, an imported record's own id, and a
/// statement's totals as offsets from its charges.
fn derive(parts: &mut BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>) {
    let body_by_id = |part: &str, parts: &BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>| {
        parts[part]
            .iter()
            .filter_map(|(_, planned)| {
                Some((
                    planned.body["id"].as_str()?.to_owned(),
                    planned.body.clone(),
                ))
            })
            .collect::<HashMap<String, Value>>()
    };

    // Imported records: a uuid of their own, and the time their job last changed.
    let jobs = body_by_id("import-jobs", parts);
    for (_, planned) in parts.get_mut("imported-records").into_iter().flatten() {
        let stamp = planned.body["importJobId"]
            .as_str()
            .and_then(|job| jobs.get(job))
            .map_or(Value::Null, |job| job["updatedAt"].clone());
        if let Some(body) = planned.body.as_object_mut() {
            body.insert("id".to_owned(), Value::String(Uuid::new_v4().to_string()));
            body.insert("isDeleted".to_owned(), Value::Bool(false));
            body.insert("createdAt".to_owned(), stamp.clone());
            body.insert("updatedAt".to_owned(), stamp);
        }
    }
    let imported: HashMap<String, Value> = parts["imported-records"]
        .iter()
        .map(|(_, planned)| (planned.body["number"].to_string(), planned.body.clone()))
        .collect();

    // Transactions: the transfer each leg belongs to, and the import a reconciled one names.
    let mut legs = HashMap::new();
    for (_, transfer) in &parts["transfers"] {
        for side in ["outboundTransactionId", "inboundTransactionId"] {
            if let Some(leg) = transfer.body[side].as_str() {
                legs.insert(leg.to_owned(), transfer.body["id"].clone());
            }
        }
    }
    for (_, planned) in parts.get_mut("transactions").into_iter().flatten() {
        let id = planned.body["id"].as_str().unwrap_or_default().to_owned();
        let record = imported.get(&planned.body["importedRecordId"].to_string());
        let Some(body) = planned.body.as_object_mut() else {
            continue;
        };
        if let Some(transfer) = legs.get(&id) {
            body.insert("isTransfer".to_owned(), Value::Bool(true));
            body.insert("transferId".to_owned(), transfer.clone());
        }
        if let Some(record) = record {
            body.insert("importJobId".to_owned(), record["importJobId"].clone());
            body.insert("importedAmount".to_owned(), record["amount"].clone());
            body.insert(
                "importedOccurredOn".to_owned(),
                record["occurredOn"].clone(),
            );
        }
    }

    // Transfers: their figures, copied from the legs (or the movement an account-to-investment
    // transfer funded).
    let transactions = body_by_id("transactions", parts);
    let movements = body_by_id("investment-movements", parts);
    let investments = body_by_id("investments", parts);
    let settled: HashMap<String, Value> = parts["credit-card-statements"]
        .iter()
        .filter_map(|(_, planned)| {
            Some((
                planned.body["settlementTransactionId"].as_str()?.to_owned(),
                planned.body["id"].clone(),
            ))
        })
        .collect();
    for (_, planned) in parts.get_mut("transfers").into_iter().flatten() {
        let leg = |side: &str| {
            planned.body[side]
                .as_str()
                .and_then(|id| transactions.get(id))
                .cloned()
        };
        let (outbound, inbound) = (leg("outboundTransactionId"), leg("inboundTransactionId"));
        let movement = planned
            .extra
            .as_ref()
            .and_then(|extra| extra["inboundInvestmentMovementId"].as_str())
            .and_then(|id| movements.get(id))
            .cloned();
        let statement = [&outbound, &inbound]
            .into_iter()
            .flatten()
            .find_map(|leg| leg["id"].as_str().and_then(|id| settled.get(id)))
            .cloned();
        let Some(body) = planned.body.as_object_mut() else {
            continue;
        };
        let mut set = |name: &str, value: &Value| {
            if !value.is_null() {
                body.insert(name.to_owned(), value.clone());
            }
        };
        if let Some(outbound) = &outbound {
            set("originFinancialAccountId", &outbound["financialAccountId"]);
            set("outboundAmount", &outbound["amount"]);
            set("outboundCurrencyCode", &outbound["currencyCode"]);
            set("occurredOn", &outbound["occurredOn"]);
        }
        if let Some(inbound) = &inbound {
            set(
                "destinationFinancialAccountId",
                &inbound["financialAccountId"],
            );
            set("destinationCreditCardId", &inbound["creditCardId"]);
            set("inboundAmount", &inbound["amount"]);
            set("inboundCurrencyCode", &inbound["currencyCode"]);
        }
        if let Some(movement) = &movement {
            set("destinationInvestmentId", &movement["investmentId"]);
            set("inboundAmount", &movement["amount"]);
            if let Some(investment) = movement["investmentId"]
                .as_str()
                .and_then(|id| investments.get(id))
            {
                set("inboundCurrencyCode", &investment["currencyCode"]);
            }
        }
        if let Some(statement) = &statement {
            set("destinationStatementId", statement);
        }
    }

    // Statements: the archive's totals as offsets from what the core derives from the charges.
    let mut charges: HashMap<String, Vec<Value>> = HashMap::new();
    for (_, planned) in &parts["transactions"] {
        let live = !planned.body["isDeleted"].as_bool().unwrap_or(false);
        if let (true, Some(statement)) = (live, planned.body["statementId"].as_str()) {
            charges
                .entry(statement.to_owned())
                .or_default()
                .push(planned.body.clone());
        }
    }
    for (record, planned) in parts
        .get_mut("credit-card-statements")
        .into_iter()
        .flatten()
    {
        let figure = |name: &str| value_decimal(&record[name]).unwrap_or(Decimal::ZERO);
        let id = planned.body["id"].as_str().unwrap_or_default();
        let derived =
            crate::statement::purchase_total(charges.get(id).map_or(&[][..], Vec::as_slice));
        let purchases = figure("purchaseTotal");
        let due = figure("previousBalance") - figure("paymentsReceived")
            + purchases
            + figure("foreignTaxTotal")
            + figure("otherEntries");
        for (name, offset) in [
            (PURCHASE_TOTAL_OFFSET, purchases - derived),
            (AMOUNT_DUE_OFFSET, figure("amountDue") - due),
        ] {
            if offset.is_zero() {
                continue;
            }
            let extra = planned
                .extra
                .get_or_insert_with(|| Value::Object(Map::new()));
            if let Some(extra) = extra.as_object_mut() {
                extra.insert(name.to_owned(), Value::Number(decimal_number(offset)));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use std::collections::BTreeMap;
    use std::io::{Cursor, Read, Write};

    use serde_json::{Value, json};
    use zip::write::SimpleFileOptions;
    use zip::{ZipArchive, ZipWriter};

    use super::{ReadLimits, read};

    const API_FIXTURE: &str = "tests/fixtures/archives/api-v1.zip";

    fn fixture() -> BTreeMap<String, Vec<u8>> {
        let content = std::fs::read(API_FIXTURE).unwrap();
        let mut zip = ZipArchive::new(Cursor::new(content)).unwrap();
        (0..zip.len())
            .map(|index| {
                let mut entry = zip.by_index(index).unwrap();
                let mut bytes = Vec::new();
                entry.read_to_end(&mut bytes).unwrap();
                (entry.name().unwrap().into_owned(), bytes)
            })
            .collect()
    }

    fn zip_of(entries: &BTreeMap<String, Vec<u8>>) -> Vec<u8> {
        let mut zip = ZipWriter::new(Cursor::new(Vec::new()));
        for (name, bytes) in entries {
            zip.start_file(name.as_str(), SimpleFileOptions::default())
                .unwrap();
            zip.write_all(bytes).unwrap();
        }
        zip.finish().unwrap().into_inner()
    }

    fn json_of(entries: &BTreeMap<String, Vec<u8>>, name: &str) -> Value {
        serde_json::from_slice(&entries[name]).unwrap()
    }

    /// The API's fixture with `change` applied to the JSON document `name`.
    fn changed(name: &str, change: impl FnOnce(&mut Value)) -> Vec<u8> {
        let mut entries = fixture();
        let mut document = json_of(&entries, name);
        change(&mut document);
        entries.insert(
            name.to_owned(),
            serde_json::to_vec_pretty(&document).unwrap(),
        );
        zip_of(&entries)
    }

    fn refusal(content: &[u8]) -> String {
        refusal_within(content, ReadLimits::DEFAULT)
    }

    fn refusal_within(content: &[u8], limits: ReadLimits) -> String {
        match read(content, &limits) {
            Ok(_) => panic!("the archive was not refused"),
            Err(reason) => reason,
        }
    }

    #[test]
    fn given_api_fixture_when_read_then_every_restored_part_is_planned() {
        let plan = read(&zip_of(&fixture()), &ReadLimits::DEFAULT).unwrap();

        assert_eq!(Some(&18), plan.counts.get("transactions"));
        assert_eq!(Some(&4), plan.counts.get("imported-records"));
        assert_eq!(Some(&1), plan.counts.get("profile"));
        assert_eq!(19, plan.counts.len());
        assert_eq!(2, plan.jobs.len());
        let profile = plan.profile.unwrap();
        assert_eq!("Fixture Owner", profile.display_name);
        assert_eq!("BRL", profile.display_currency);
        let attachment = plan
            .records
            .iter()
            .find(|record| record.body["id"] == "00000019-0000-4000-8000-000000000003")
            .unwrap();
        assert_eq!("attachments", attachment.resource);
        assert_eq!(Some(&b"lease"[..]), attachment.file.as_deref());
        assert_eq!(
            "bGVhc2U=",
            serde_json::from_str::<Value>(&attachment.stored_body().unwrap()).unwrap()["content"]
        );
    }

    #[test]
    fn given_bytes_that_are_not_a_zip_when_read_then_refused_as_not_a_zip() {
        assert_eq!("The archive is not a ZIP file.", refusal(b"plain text"));
    }

    #[test]
    fn given_each_target_when_the_import_limit_is_chosen_then_the_web_core_takes_128_mib() {
        // The web core holds the request, its decoded bytes and the plan in wasm32's 4 GiB
        // linear memory at once; a native host keeps the format's 512 MiB.
        assert_eq!(128 * 1024 * 1024, super::import_limit_for(true));
        assert_eq!(512 * 1024 * 1024, super::import_limit_for(false));
        assert_eq!(
            super::import_limit_for(cfg!(target_arch = "wasm32")),
            super::IMPORT_ARCHIVE_LIMIT
        );
        assert_eq!(super::IMPORT_ARCHIVE_LIMIT, super::archive_limit());
    }

    #[test]
    fn given_each_target_when_read_limits_are_chosen_then_the_web_core_inflates_a_quarter() {
        // What an archive may inflate to is held parsed, roughly twice: the web core's 128 MiB
        // archive may inflate to 128 MiB of data parts and 256 MiB in all.
        let web = ReadLimits::for_target(true);
        assert_eq!(
            (100_000, 128 * 1024 * 1024, 256 * 1024 * 1024),
            (web.entries, web.data_bytes, web.total_bytes)
        );
        let native = ReadLimits::for_target(false);
        assert_eq!(
            (100_000, 512 * 1024 * 1024, 1024 * 1024 * 1024),
            (native.entries, native.data_bytes, native.total_bytes)
        );
        let chosen = ReadLimits::for_target(cfg!(target_arch = "wasm32"));
        assert_eq!(
            (chosen.entries, chosen.data_bytes, chosen.total_bytes),
            (
                ReadLimits::DEFAULT.entries,
                ReadLimits::DEFAULT.data_bytes,
                ReadLimits::DEFAULT.total_bytes
            )
        );
    }

    #[test]
    fn given_a_zip64_locator_pointing_past_the_address_space_when_read_then_not_a_zip() {
        // An end record that defers to Zip64, and a locator whose offset cannot be added to.
        let mut content = Vec::new();
        content.extend_from_slice(&0x0706_4b50_u32.to_le_bytes());
        content.extend_from_slice(&0_u32.to_le_bytes());
        content.extend_from_slice(&(u64::MAX - 8).to_le_bytes());
        content.extend_from_slice(&1_u32.to_le_bytes());
        content.extend_from_slice(&0x0605_4b50_u32.to_le_bytes());
        content.extend_from_slice(&[0; 6]);
        content.extend_from_slice(&u16::MAX.to_le_bytes());
        content.extend_from_slice(&u32::MAX.to_le_bytes());
        content.extend_from_slice(&u32::MAX.to_le_bytes());
        content.extend_from_slice(&0_u16.to_le_bytes());

        assert_eq!("The archive is not a ZIP file.", refusal(&content));

        // A Zip64 end record that is there, naming a directory past the address space.
        let mut content = Vec::new();
        content.extend_from_slice(&0x0606_4b50_u32.to_le_bytes());
        content.extend_from_slice(&44_u64.to_le_bytes());
        content.extend_from_slice(&[0; 20]);
        content.extend_from_slice(&1_u64.to_le_bytes());
        content.extend_from_slice(&46_u64.to_le_bytes());
        content.extend_from_slice(&(u64::MAX - 8).to_le_bytes());
        content.extend_from_slice(&0x0706_4b50_u32.to_le_bytes());
        content.extend_from_slice(&0_u32.to_le_bytes());
        content.extend_from_slice(&0_u64.to_le_bytes());
        content.extend_from_slice(&1_u32.to_le_bytes());
        content.extend_from_slice(&0x0605_4b50_u32.to_le_bytes());
        content.extend_from_slice(&[0; 6]);
        content.extend_from_slice(&u16::MAX.to_le_bytes());
        content.extend_from_slice(&u32::MAX.to_le_bytes());
        content.extend_from_slice(&u32::MAX.to_le_bytes());
        content.extend_from_slice(&0_u16.to_le_bytes());

        assert_eq!("The archive is not a ZIP file.", refusal(&content));
    }

    #[test]
    fn given_no_manifest_when_read_then_refused() {
        let mut entries = fixture();
        entries.remove("manifest.json");

        assert_eq!(
            "The archive has no manifest.json.",
            refusal(&zip_of(&entries))
        );
    }

    #[test]
    fn given_another_archive_type_when_read_then_refused_without_echoing_it() {
        let content = changed("manifest.json", |manifest| {
            manifest["archiveType"] = json!("correct-horse-battery-staple");
        });

        let reason = refusal(&content);

        assert!(reason.contains("manifest.json"), "{reason}");
        assert!(reason.contains("fortuna-personal-data"), "{reason}");
        assert!(!reason.contains("correct-horse"), "{reason}");
    }

    #[test]
    fn given_another_schema_version_when_read_then_refused_naming_the_file() {
        let manifest = changed("manifest.json", |manifest| {
            manifest["schemaVersion"] = json!(2)
        });
        let part = changed("data/tags.json", |part| part["schemaVersion"] = json!(2));

        assert!(refusal(&manifest).contains("manifest.json"));
        let reason = refusal(&part);
        assert!(reason.contains("data/tags.json"), "{reason}");
        assert!(reason.contains("version 1"), "{reason}");
    }

    #[test]
    fn given_a_listed_part_missing_when_read_then_refused_naming_it() {
        let mut entries = fixture();
        entries.remove("data/goals.json");

        let reason = refusal(&zip_of(&entries));

        assert!(reason.contains("goals"), "{reason}");
        assert!(reason.contains("data/goals.json"), "{reason}");
    }

    #[test]
    fn given_a_restored_part_not_listed_when_read_then_refused_naming_it() {
        let content = changed("manifest.json", |manifest| {
            manifest["parts"]
                .as_array_mut()
                .unwrap()
                .retain(|part| part["name"] != "budgets");
        });

        assert_eq!(
            "manifest.json does not list the part budgets.",
            refusal(&content)
        );
    }

    #[test]
    fn given_a_listed_attachment_file_missing_when_read_then_refused_naming_it() {
        let mut entries = fixture();
        let file = "attachments/00000019000040008000000000000003/lease.txt";
        entries.remove(file);

        let reason = refusal(&zip_of(&entries));

        assert!(reason.contains(file), "{reason}");
    }

    #[test]
    fn given_unknown_fields_when_read_then_refused_naming_them() {
        let manifest = changed("manifest.json", |manifest| {
            manifest["signature"] = json!("x")
        });
        let part = changed("data/tags.json", |part| part["page"] = json!(1));
        let record = changed("data/tags.json", |part| {
            part["records"][0]["colour"] = json!("red")
        });

        assert!(refusal(&manifest).contains("signature"));
        assert!(refusal(&part).contains("page"));
        let reason = refusal(&record);
        assert!(reason.contains("tags"), "{reason}");
        assert!(reason.contains("colour"), "{reason}");
    }

    #[test]
    fn given_a_dangling_reference_when_read_then_refused_naming_part_record_and_field() {
        let content = changed("data/budgets.json", |part| {
            part["records"][0]["categoriesIds"] = json!(["0000000f-0000-4000-8000-00000000dead"]);
        });

        let reason = refusal(&content);

        assert!(reason.contains("budgets"), "{reason}");
        assert!(reason.contains("categoriesIds"), "{reason}");
        assert!(!reason.contains("dead"), "{reason}");
    }

    #[test]
    fn given_a_transaction_naming_an_unknown_imported_record_when_read_then_refused() {
        let content = changed("data/transactions.json", |part| {
            let record = part["records"]
                .as_array_mut()
                .unwrap()
                .iter_mut()
                .find(|record| !record["importedRecordId"].is_null())
                .unwrap();
            record["importedRecordId"] = json!(99);
        });

        let reason = refusal(&content);

        assert!(reason.contains("transactions"), "{reason}");
        assert!(reason.contains("importedRecordId"), "{reason}");
    }

    #[test]
    fn given_an_unknown_currency_when_read_then_refused_naming_the_field() {
        let content = changed("data/financial-accounts.json", |part| {
            part["records"][0]["currencyCode"] = json!("XQZ");
        });

        let reason = refusal(&content);

        assert!(reason.contains("financial-accounts"), "{reason}");
        assert!(reason.contains("currencyCode"), "{reason}");
        assert!(!reason.contains("XQZ"), "{reason}");
    }

    #[test]
    fn given_a_record_twice_when_read_then_refused() {
        let content = changed("data/tags.json", |part| {
            let first = part["records"][0].clone();
            part["records"].as_array_mut().unwrap().push(first);
        });
        let content = {
            let mut entries = BTreeMap::new();
            for (name, bytes) in super::tests::unzip(&content) {
                entries.insert(name, bytes);
            }
            let mut manifest = json_of(&entries, "manifest.json");
            for part in manifest["parts"].as_array_mut().unwrap() {
                if part["name"] == "tags" {
                    part["count"] = json!(3);
                }
            }
            entries.insert(
                "manifest.json".to_owned(),
                serde_json::to_vec(&manifest).unwrap(),
            );
            zip_of(&entries)
        };

        let reason = refusal(&content);

        assert!(reason.contains("tags"), "{reason}");
        assert!(reason.contains("more than once"), "{reason}");
    }

    #[test]
    fn given_a_part_count_that_disagrees_when_read_then_refused() {
        let content = changed("manifest.json", |manifest| {
            for part in manifest["parts"].as_array_mut().unwrap() {
                if part["name"] == "tags" {
                    part["count"] = json!(5);
                }
            }
        });

        let reason = refusal(&content);

        assert!(reason.contains("tags"), "{reason}");
        assert!(reason.contains("data/tags.json"), "{reason}");
    }

    #[test]
    fn given_an_attachment_whose_size_disagrees_when_read_then_refused() {
        let content = changed("data/attachments.json", |part| {
            part["records"][2]["sizeInBytes"] = json!(6);
        });

        let reason = refusal(&content);

        assert!(reason.contains("attachments"), "{reason}");
        assert!(reason.contains("lease.txt"), "{reason}");
    }

    #[test]
    fn given_an_attachment_without_a_file_or_listing_when_read_then_refused() {
        let content = changed("data/attachments.json", |part| {
            part["records"][2]["archivePath"] = Value::Null;
        });

        let reason = refusal(&content);

        assert!(reason.contains("attachments"), "{reason}");
        assert!(reason.contains("missingAttachments"), "{reason}");
    }

    #[test]
    fn given_an_attachment_listed_as_missing_when_read_then_restored_without_a_file() {
        let mut entries = fixture();
        let file = "attachments/00000019000040008000000000000003/lease.txt";
        entries.remove(file);
        let mut manifest = json_of(&entries, "manifest.json");
        manifest["attachments"]
            .as_array_mut()
            .unwrap()
            .retain(|path| path != file);
        manifest["missingAttachments"] = json!(["00000019-0000-4000-8000-000000000003"]);
        entries.insert(
            "manifest.json".to_owned(),
            serde_json::to_vec(&manifest).unwrap(),
        );
        let mut attachments = json_of(&entries, "data/attachments.json");
        attachments["records"][2]["archivePath"] = Value::Null;
        entries.insert(
            "data/attachments.json".to_owned(),
            serde_json::to_vec(&attachments).unwrap(),
        );

        let plan = read(&zip_of(&entries), &ReadLimits::DEFAULT).unwrap();

        let attachment = plan
            .records
            .iter()
            .find(|record| record.body["id"] == "00000019-0000-4000-8000-000000000003")
            .unwrap();
        assert!(attachment.file.is_none());
        assert!(
            attachment.body.get("content").is_none(),
            "{:?}",
            attachment.body
        );
    }

    #[test]
    fn given_duplicate_entry_names_when_read_then_refused_naming_the_entry() {
        let mut entries = fixture();
        entries.insert("data/tagz.json".to_owned(), b"{}".to_vec());
        let mut content = zip_of(&entries);
        // Rename the extra entry, in its local header and in the central directory, to a name
        // the archive already holds: a writer refuses to write one name twice.
        let (from, to) = (b"data/tagz.json".as_slice(), b"data/tags.json".as_slice());
        let mut at = 0;
        while let Some(found) = content[at..]
            .windows(from.len())
            .position(|window| window == from)
        {
            content[at + found..at + found + to.len()].copy_from_slice(to);
            at += found + to.len();
        }

        assert_eq!(
            "The archive holds data/tags.json more than once.",
            refusal(&content)
        );
    }

    #[test]
    fn given_more_entries_than_the_limit_when_read_then_refused_before_reading_them() {
        let limits = ReadLimits {
            entries: 10,
            ..ReadLimits::DEFAULT
        };

        assert_eq!(
            "The archive holds more than 10 entries.",
            refusal_within(&zip_of(&fixture()), limits)
        );
    }

    #[test]
    fn given_data_parts_that_inflate_past_the_limit_when_read_then_refused_naming_the_file() {
        let mut entries = fixture();
        let mut tags = json_of(&entries, "data/tags.json");
        tags["records"][0]["name"] = json!("x".repeat(200_000));
        entries.insert(
            "data/tags.json".to_owned(),
            serde_json::to_vec(&tags).unwrap(),
        );
        let content = zip_of(&entries);
        // Compressed, the archive is small; inflated, its parts pass the limit.
        assert!(content.len() < 100_000);
        let limits = ReadLimits {
            data_bytes: 150_000,
            ..ReadLimits::DEFAULT
        };

        let reason = refusal_within(&content, limits);

        assert!(reason.contains("data parts"), "{reason}");
        assert!(reason.contains("150000"), "{reason}");
    }

    #[test]
    fn given_declared_sizes_that_understate_when_read_then_refused_naming_the_file() {
        let mut entries = fixture();
        let mut tags = json_of(&entries, "data/tags.json");
        tags["records"][0]["name"] = json!("x".repeat(200_000));
        entries.insert(
            "data/tags.json".to_owned(),
            serde_json::to_vec(&tags).unwrap(),
        );
        let mut zip = ZipWriter::new(Cursor::new(Vec::new()));
        for (name, bytes) in &entries {
            let options =
                SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
            zip.start_file(name.as_str(), options).unwrap();
            zip.write_all(bytes).unwrap();
        }
        let mut content = zip.finish().unwrap().into_inner();
        // The part declares 10 bytes, in its local header and in the central directory.
        let name = b"data/tags.json";
        let mut at = 0;
        while let Some(found) = content[at..].windows(name.len()).position(|w| w == name) {
            let position = at + found;
            for (signature, start, size_at) in
                [(0x0403_4b50_u32, 30, 22), (0x0201_4b50_u32, 46, 24)]
            {
                if position >= start {
                    let header = position - start;
                    let read = u32::from_le_bytes(content[header..header + 4].try_into().unwrap());
                    if read == signature {
                        content[header + size_at..header + size_at + 4]
                            .copy_from_slice(&10u32.to_le_bytes());
                    }
                }
            }
            at = position + name.len();
        }
        let limits = ReadLimits {
            data_bytes: 150_000,
            ..ReadLimits::DEFAULT
        };

        let reason = refusal_within(&content, limits);

        // Never more than the declared size is inflated: the entry no longer matches it.
        assert!(reason.starts_with("data/tags.json"), "{reason}");
    }

    #[test]
    fn given_content_that_inflates_past_the_total_limit_when_read_then_refused() {
        let limits = ReadLimits {
            total_bytes: 20_000,
            ..ReadLimits::DEFAULT
        };

        let reason = refusal_within(&zip_of(&fixture()), limits);

        assert!(reason.contains("20000"), "{reason}");
    }

    pub(super) fn unzip(content: &[u8]) -> BTreeMap<String, Vec<u8>> {
        let mut zip = ZipArchive::new(Cursor::new(content)).unwrap();
        (0..zip.len())
            .map(|index| {
                let mut entry = zip.by_index(index).unwrap();
                let mut bytes = Vec::new();
                entry.read_to_end(&mut bytes).unwrap();
                (entry.name().unwrap().into_owned(), bytes)
            })
            .collect()
    }
}
