//! Reading a personal-data archive for a restore (UC-92, FR-EX-16…22): the ZIP and its manifest
//! are checked as the API's `ArchiveReader` checks them, then every restored part's records are
//! mapped by [`archive_format`] into the core's records and checked against each other, nothing
//! written yet. A refusal's reason names the part, record, field or file at fault, never a value
//! the archive holds (`docs/archive-format.md`, "Rules a restore applies").

use std::cell::Cell;
use std::collections::{BTreeMap, HashMap, HashSet};
use std::io::{Cursor, Read};

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use rust_decimal::Decimal;
use serde::de::{
    DeserializeSeed, Deserializer, Error as _, IgnoredAny, MapAccess, SeqAccess, Visitor,
};
use serde_json::value::RawValue;
use serde_json::{Map, Value};
use uuid::Uuid;
use zip::ZipArchive;
use zip::result::ZipError;

use crate::archive_format::{
    self, AMOUNT_DUE_OFFSET, PURCHASE_TOTAL_OFFSET, REFERENCES, RESTORED_PARTS, archive_label,
    canonical_uuid,
};
use crate::operation::{currency_supported, decimal_number, value_decimal};

/// The largest archive a desktop host imports (`docs/archive-format.md`, "Size"): the archive
/// is held whole in memory while it is read.
pub(crate) const MAX_IMPORT_ARCHIVE_BYTES: usize = 512 * 1024 * 1024;

/// The largest archive the web core and Android import. wasm32's linear memory is 4 GiB at most
/// and never shrinks, and while an import is queued it holds the request text, its C copy, the
/// decoded archive and the plan's attachment bytes at once: past this a large archive could
/// trap the worker, which then stays crashed until the page reloads. A phone's low-memory
/// killer stops an app long before that.
pub(crate) const MAX_WEB_IMPORT_ARCHIVE_BYTES: usize = 128 * 1024 * 1024;

/// The most records an archive's restored parts may count, on every target: the API's
/// `FORTUNA_ARCHIVE_IMPORT_MAX_RECORDS` default. A part of empty objects compresses to almost
/// nothing, so bytes alone do not bound what a restore holds.
pub(crate) const MAX_IMPORT_RECORDS: u64 = 500_000;

/// The largest manifest, on every target: the API's `DefaultMaximumManifestBytes`. One listing
/// 100 000 attachments (the most entries an archive holds) with 40-character file names is about
/// 9 MiB written indented, 93 bytes a path.
pub(crate) const MAX_MANIFEST_BYTES: u64 = 16 * 1024 * 1024;

/// The largest record, or other field, of a part document, on every target: the API's
/// `DefaultMaximumRecordBytes`. A record of millions of list items deflates to a few kilobytes;
/// it is refused before it is parsed.
pub(crate) const MAX_RECORD_BYTES: usize = 1024 * 1024;

/// The kind of host a build serves, which sets how much of an archive it reads.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Target {
    Web,
    Android,
    Desktop,
}

impl Target {
    /// This build's target.
    pub(crate) const CURRENT: Self = if cfg!(target_arch = "wasm32") {
        Self::Web
    } else if cfg!(target_os = "android") {
        Self::Android
    } else {
        Self::Desktop
    };

    /// Whether the target reads the smaller limits.
    const fn small(self) -> bool {
        matches!(self, Self::Web | Self::Android)
    }
}

/// The limit of this build's target.
pub(crate) const IMPORT_ARCHIVE_LIMIT: usize = import_limit_for(Target::CURRENT);

/// The archive size limit of `target`.
pub(crate) const fn import_limit_for(target: Target) -> usize {
    if target.small() {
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
    /// The most records the restored parts may count, checked on the manifest's counts before
    /// any part is parsed.
    pub(crate) records: u64,
    /// The most bytes the manifest may hold, checked before it is parsed.
    pub(crate) manifest_bytes: u64,
    /// The most bytes one record, or another field, of a part document may hold, checked
    /// before it is parsed.
    pub(crate) record_bytes: usize,
}

impl ReadLimits {
    /// The limits of this build's target.
    pub(crate) const DEFAULT: Self = Self::for_target(Target::CURRENT);

    /// The limits of `target`. What is inflated is held parsed, about twice over, while the
    /// plan is built: the web core and Android, whose archive is at most
    /// [`MAX_WEB_IMPORT_ARCHIVE_BYTES`], read a quarter of a desktop host's, so a small archive
    /// that inflates far cannot exhaust their memory.
    pub(crate) const fn for_target(target: Target) -> Self {
        if target.small() {
            Self {
                entries: 100_000,
                data_bytes: 128 * 1024 * 1024,
                total_bytes: 256 * 1024 * 1024,
                records: MAX_IMPORT_RECORDS,
                manifest_bytes: MAX_MANIFEST_BYTES,
                record_bytes: MAX_RECORD_BYTES,
            }
        } else {
            Self {
                entries: 100_000,
                data_bytes: 512 * 1024 * 1024,
                total_bytes: 1024 * 1024 * 1024,
                records: MAX_IMPORT_RECORDS,
                manifest_bytes: MAX_MANIFEST_BYTES,
                record_bytes: MAX_RECORD_BYTES,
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
/// (dependencies first), the import jobs, and the records restored per part. A local copy's
/// plan also carries the manifest's `syncCursor` and `syncSequence`, `None` for an account's.
#[derive(Debug, Default)]
pub(crate) struct RestorePlan {
    pub(crate) profile: Option<PlannedProfile>,
    pub(crate) records: Vec<PlannedRecord>,
    pub(crate) jobs: Vec<PlannedRecord>,
    pub(crate) counts: BTreeMap<String, i64>,
    pub(crate) sync_cursor: Option<String>,
    pub(crate) sync_sequence: Option<i64>,
}

/// What an archive is read for: an account's restore (UC-92), or the start of a local copy of
/// a server account (`POST /api/replica/start`), which skips the account's imports and needs
/// the manifest's sync position.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum ReadMode {
    Account,
    Replica,
}

/// The parts a local copy does not read: the server keeps the imports (spec §3.6). A
/// transaction's `importedRecordId` stays a plain number.
pub(crate) const NOT_REPLICATED: [&str; 2] = ["import-jobs", "imported-records"];

/// A local copy's statement's archived `purchaseTotal` and `amountDue`, kept aside.
pub(crate) const SYNCED_PURCHASE_TOTAL: &str = "syncedPurchaseTotal";
pub(crate) const SYNCED_AMOUNT_DUE: &str = "syncedAmountDue";

const MANIFEST: &str = "manifest.json";
const ARCHIVE_TYPE: &str = "fortuna-personal-data";
const MANIFEST_FIELDS: [&str; 9] = [
    "schemaVersion",
    "archiveType",
    "generatedAt",
    "expiresAt",
    "parts",
    "attachments",
    "missingAttachments",
    "syncCursor",
    "syncSequence",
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
const SYNC_POSITION_MISSING: &str =
    "manifest.json has no syncCursor or syncSequence: the archive was not made for a local copy.";

/// Checks, from the ZIP's directory and its manifest alone (no part is inflated), that
/// `content` was made for a local copy: what `read` would refuse in [`ReadMode::Replica`] before
/// it reads any part. A local copy's start answers this at the call, before it writes anything.
pub(crate) fn check_replica_manifest(content: &[u8], limits: &ReadLimits) -> Result<(), String> {
    let mut archive = Archive::open(content, *limits)?;
    let manifest = archive.manifest(ReadMode::Replica)?;
    sync_position(&manifest).map(|_| ())
}

/// The manifest's `syncCursor` and `syncSequence`, which a local copy's archive must carry.
fn sync_position(manifest: &Manifest) -> Result<(String, i64), String> {
    match (&manifest.sync_cursor, manifest.sync_sequence) {
        (Some(cursor), Some(sequence)) => Ok((cursor.clone(), sequence)),
        _ => Err(SYNC_POSITION_MISSING.to_owned()),
    }
}

/// Reads and checks the archive `content` for `mode`: the plan of its restore, or the reason it
/// is refused.
pub(crate) fn read(
    content: &[u8],
    limits: &ReadLimits,
    mode: ReadMode,
) -> Result<RestorePlan, String> {
    let mut archive = Archive::open(content, *limits)?;
    let manifest = archive.manifest(mode)?;
    let (sync_cursor, sync_sequence) = match mode {
        ReadMode::Account => (None, None),
        ReadMode::Replica => {
            let (cursor, sequence) = sync_position(&manifest)?;
            (Some(cursor), Some(sequence))
        }
    };

    // Every restored part, read and mapped: the archive's record beside the core's. A part a
    // local copy does not read enters as an empty one, so nothing below sees its records.
    let mut parts: BTreeMap<&'static str, Vec<(Value, PlannedRecord)>> = BTreeMap::new();
    for part in RESTORED_PARTS {
        if mode == ReadMode::Replica && NOT_REPLICATED.contains(&part) {
            parts.insert(part, Vec::new());
            continue;
        }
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
    check_references(&parts, &ids, mode)?;
    check_currencies(&parts)?;
    attach_files(&mut archive, &manifest, &mut parts)?;
    derive(&mut parts, mode);

    let mut plan = RestorePlan {
        sync_cursor,
        sync_sequence,
        ..RestorePlan::default()
    };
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
/// lists, the attachments whose file was missing, and the account's sync position when the
/// archive was made for a local copy (a non-empty cursor, a non-negative sequence).
struct Manifest {
    parts: HashMap<&'static str, (String, u64)>,
    attachments: HashSet<String>,
    missing: HashSet<String>,
    sync_cursor: Option<String>,
    sync_sequence: Option<i64>,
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
        self.entry_within(path, data, u64::MAX)
    }

    /// [`Self::entry`], inflating at most `most` bytes whatever the entry declares: past them it
    /// is refused as a manifest over its limit, the one entry read this way.
    fn entry_within(&mut self, path: &str, data: bool, most: u64) -> Result<Vec<u8>, String> {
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
        if declared > most {
            return Err(manifest_exceeded(most));
        }
        let mut bytes = Vec::with_capacity(declared.min(budget).min(64 * 1024 * 1024) as usize);
        let read = (&mut entry)
            .take(budget.min(most).saturating_add(1))
            .read_to_end(&mut bytes)
            .map_err(|_| corrupt())? as u64;
        if read > most {
            return Err(manifest_exceeded(most));
        }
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
        most: u64,
        unreadable: impl Fn(&str) -> String,
    ) -> Result<Map<String, Value>, String> {
        let bytes = self.entry_within(path, true, most)?;
        match serde_json::from_slice::<Value>(&bytes) {
            Ok(Value::Object(document)) => Ok(document),
            Ok(_) => Err(unreadable("not a JSON object")),
            Err(_) => Err(unreadable("it is not valid JSON")),
        }
    }

    /// Checks the manifest: one of ours at schema version 1, listing every restored part (but
    /// the ones a local copy does not read, when read for one), each of which is in the archive,
    /// and attachment files that are all there.
    fn manifest(&mut self, mode: ReadMode) -> Result<Manifest, String> {
        if !self.contains(MANIFEST) {
            return Err(MANIFEST_MISSING.to_owned());
        }
        let unreadable = |why: &str| format!("manifest.json cannot be read: {why}.");
        let declared = self.declared_size(MANIFEST);
        if declared.is_some_and(|size| size > self.limits.manifest_bytes) {
            return Err(manifest_exceeded(self.limits.manifest_bytes));
        }
        if declared.is_some_and(|size| size > self.limits.data_bytes) {
            return Err(data_exceeded(MANIFEST, self.limits.data_bytes));
        }
        // At most `manifest_bytes` are inflated, so what is parsed is within the limit even when
        // the declared size lies.
        let manifest = self.document(MANIFEST, self.limits.manifest_bytes, unreadable)?;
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
            if mode == ReadMode::Replica && NOT_REPLICATED.contains(part) {
                continue;
            }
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
        // Bytes alone do not bound what a restore holds: a part of empty objects compresses to
        // almost nothing. The counts are checked before any part is parsed.
        let records = parts
            .values()
            .fold(0_u64, |total, (_, count)| total.saturating_add(*count));
        if records > self.limits.records {
            return Err(format!(
                "The archive's parts count more than {} records.",
                self.limits.records
            ));
        }
        // Both sides write every part: a manifest that leaves one out is truncated, and in
        // replace mode the records it left out would be lost without a word.
        if let Some(part) = RESTORED_PARTS.iter().find(|part| {
            !parts.contains_key(*part)
                && !(mode == ReadMode::Replica && NOT_REPLICATED.contains(*part))
        }) {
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
            sync_cursor: manifest
                .get("syncCursor")
                .and_then(Value::as_str)
                .filter(|cursor| !cursor.is_empty())
                .map(str::to_owned),
            sync_sequence: manifest
                .get("syncSequence")
                .and_then(Value::as_i64)
                .filter(|sequence| *sequence >= 0),
        })
    }

    /// The records of the restored `part` at `path`: a document at schema version 1 holding
    /// the number of records the manifest counts. The records are counted as they are parsed,
    /// and the part is refused as soon as it holds one more than `count`.
    fn records(&mut self, part: &str, path: &str, count: u64) -> Result<Vec<Value>, String> {
        let unreadable = |why: &str| format!("The part {part} ({path}) cannot be read: {why}.");
        let bytes = self.entry(path, true)?;
        let exceeded = Cell::new(false);
        let oversized = Cell::new(false);
        let mut reader = serde_json::Deserializer::from_slice(&bytes);
        let parsed = PartSeed {
            count,
            record_bytes: self.limits.record_bytes,
            exceeded: &exceeded,
            oversized: &oversized,
        }
        .deserialize(&mut reader)
        .and_then(|document| reader.end().map(|()| document));
        let document = match parsed {
            Ok(document) => document,
            Err(_) if exceeded.get() => {
                return Err(format!(
                    "{part}: the manifest counts {count} records, but {path} holds more."
                ));
            }
            Err(_) if oversized.get() => {
                return Err(format!(
                    "{part}: {path} holds a record or field larger than {} bytes.",
                    self.limits.record_bytes
                ));
            }
            Err(error) if error.classify() == serde_json::error::Category::Data => {
                return Err(unreadable("not a JSON object"));
            }
            Err(_) => return Err(unreadable("it is not valid JSON")),
        };
        drop(bytes);
        if document.fields.get("schemaVersion").and_then(Value::as_i64) != Some(1) {
            return Err(version_unsupported(path));
        }
        refuse_unknown_fields(&document.fields, path, &PART_FIELDS)?;
        let Some(records) = document.records else {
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

/// A part's document as it is parsed: its fields but `records`, and the records, if `records`
/// is a list.
struct PartDocument {
    fields: Map<String, Value>,
    records: Option<Vec<Value>>,
}

/// Parses a part's document, stopping as soon as its `records` hold more than `count`: a part
/// of empty objects inflates to millions of records from a few kilobytes, and each one parsed
/// is held. Each record, and each other field, is taken as raw text first and refused unparsed
/// when it is over `record_bytes`: a record of millions of list items is as small deflated.
/// `exceeded` and `oversized` tell those stops from a malformed document.
struct PartSeed<'a> {
    count: u64,
    record_bytes: usize,
    exceeded: &'a Cell<bool>,
    oversized: &'a Cell<bool>,
}

/// The value `raw` holds, unless it is over `limit` bytes: then `oversized` is set and nothing
/// is parsed.
fn bounded<E: serde::de::Error>(
    raw: &RawValue,
    limit: usize,
    oversized: &Cell<bool>,
) -> Result<Value, E> {
    if raw.get().len() > limit {
        oversized.set(true);
        return Err(E::custom("a record or field is over the limit"));
    }
    serde_json::from_str(raw.get()).map_err(E::custom)
}

impl<'de> DeserializeSeed<'de> for PartSeed<'_> {
    type Value = PartDocument;

    fn deserialize<D: Deserializer<'de>>(self, deserializer: D) -> Result<Self::Value, D::Error> {
        deserializer.deserialize_map(self)
    }
}

impl<'de> Visitor<'de> for PartSeed<'_> {
    type Value = PartDocument;

    fn expecting(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str("a JSON object")
    }

    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Self::Value, A::Error> {
        let mut document = PartDocument {
            fields: Map::new(),
            records: None,
        };
        while let Some(name) = map.next_key::<String>()? {
            if name == "records" {
                document.records = map.next_value_seed(RecordsSeed {
                    count: self.count,
                    record_bytes: self.record_bytes,
                    exceeded: self.exceeded,
                    oversized: self.oversized,
                })?;
            } else {
                let raw = map.next_value::<&'de RawValue>()?;
                let value = bounded(raw, self.record_bytes, self.oversized)?;
                document.fields.insert(name, value);
            }
        }
        Ok(document)
    }
}

/// A part's `records`: the list, counted and bounded as it is parsed, or `None` when it is not a
/// list.
struct RecordsSeed<'a> {
    count: u64,
    record_bytes: usize,
    exceeded: &'a Cell<bool>,
    oversized: &'a Cell<bool>,
}

impl<'de> DeserializeSeed<'de> for RecordsSeed<'_> {
    type Value = Option<Vec<Value>>;

    fn deserialize<D: Deserializer<'de>>(self, deserializer: D) -> Result<Self::Value, D::Error> {
        deserializer.deserialize_any(self)
    }
}

impl<'de> Visitor<'de> for RecordsSeed<'_> {
    type Value = Option<Vec<Value>>;

    fn expecting(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str("a list of records")
    }

    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
        let mut records = Vec::new();
        while let Some(raw) = seq.next_element::<&'de RawValue>()? {
            if records.len() as u64 == self.count {
                self.exceeded.set(true);
                return Err(A::Error::custom("the part holds more records than counted"));
            }
            records.push(bounded(raw, self.record_bytes, self.oversized)?);
        }
        Ok(Some(records))
    }

    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Self::Value, A::Error> {
        while map.next_entry::<IgnoredAny, IgnoredAny>()?.is_some() {}
        Ok(None)
    }

    fn visit_bool<E: serde::de::Error>(self, _: bool) -> Result<Self::Value, E> {
        Ok(None)
    }

    fn visit_i64<E: serde::de::Error>(self, _: i64) -> Result<Self::Value, E> {
        Ok(None)
    }

    fn visit_u64<E: serde::de::Error>(self, _: u64) -> Result<Self::Value, E> {
        Ok(None)
    }

    fn visit_f64<E: serde::de::Error>(self, _: f64) -> Result<Self::Value, E> {
        Ok(None)
    }

    fn visit_str<E: serde::de::Error>(self, _: &str) -> Result<Self::Value, E> {
        Ok(None)
    }

    fn visit_unit<E: serde::de::Error>(self) -> Result<Self::Value, E> {
        Ok(None)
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

fn manifest_exceeded(limit: u64) -> String {
    format!("{MANIFEST} is larger than {limit} bytes.")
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

/// Every reference names a record of the archive (`docs/archive-format.md`, "References"). A
/// local copy has no imported records: a reconciled transaction's `importedRecordId` is the
/// server's, kept as a plain number and not checked.
fn check_references(
    parts: &BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>,
    ids: &HashMap<&'static str, HashSet<String>>,
    mode: ReadMode,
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
    if mode == ReadMode::Replica {
        return Ok(());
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
        // As the API: every attachment, a missing one too, has a positive size.
        if !planned.body["sizeInBytes"]
            .as_i64()
            .is_some_and(|size| size > 0)
        {
            return Err(format!(
                "attachments: the record {label} has an invalid sizeInBytes: a positive size is required."
            ));
        }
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
                owner == folder && !name.is_empty() && !name.contains('/')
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
/// statement's totals as offsets from its charges. A local copy also keeps each statement's
/// archived totals aside, as `syncedPurchaseTotal` and `syncedAmountDue`: they are derived
/// fields, dropped when the record is mapped, and the copy recomputes its offsets from them.
fn derive(parts: &mut BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>, mode: ReadMode) {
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
    // The transfers' figures read the records as the archive holds them, before anything below
    // changes them.
    let source = PlanSource::of(parts);
    for (_, planned) in parts.get_mut("transactions").into_iter().flatten() {
        let record = imported.get(&planned.body["importedRecordId"].to_string());
        let Some(body) = planned.body.as_object_mut() else {
            continue;
        };
        derive_leg(body, &source);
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
    for (_, planned) in parts.get_mut("transfers").into_iter().flatten() {
        if let Some(body) = planned.body.as_object_mut() {
            derive_transfer(body, planned.extra.as_ref(), &source);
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
        let id = planned.body["id"].as_str().unwrap_or_default();
        let mut kept =
            statement_offsets(record, charges.get(id).map_or(&[][..], Vec::as_slice)).to_vec();
        kept.retain(|(_, offset)| !offset.is_zero());
        if mode == ReadMode::Replica {
            let figure = |name: &str| value_decimal(&record[name]).unwrap_or(Decimal::ZERO);
            kept.push((SYNCED_PURCHASE_TOTAL, figure("purchaseTotal")));
            kept.push((SYNCED_AMOUNT_DUE, figure("amountDue")));
        }
        for (name, value) in kept {
            let extra = planned
                .extra
                .get_or_insert_with(|| Value::Object(Map::new()));
            if let Some(extra) = extra.as_object_mut() {
                extra.insert(name.to_owned(), Value::Number(decimal_number(value)));
            }
        }
    }
}

/// Where the records a derivation reads come from: an archive being read, or a local copy's
/// stored records. Records are the core's bodies, by the core's resource.
pub(crate) trait DeriveSource {
    /// The body of the record `id` of the core's `resource`, deleted or not.
    fn record(&self, resource: &str, id: &str) -> Option<Value>;
    /// The id of the transfer, deleted or not, whose outbound or inbound leg is `transaction`.
    fn transfer_of_leg(&self, transaction: &str) -> Option<Value>;
    /// The id of the statement, deleted or not, that `transaction` settled.
    fn statement_settled_by(&self, transaction: &str) -> Option<Value>;
}

/// Marks the transaction `body` as the leg of the transfer that names it (`isTransfer`,
/// `transferId`), or as no leg when no transfer does.
pub(crate) fn derive_leg(body: &mut Map<String, Value>, source: &impl DeriveSource) {
    let transfer = body
        .get("id")
        .and_then(Value::as_str)
        .and_then(|id| source.transfer_of_leg(id));
    match transfer {
        Some(transfer) => {
            body.insert("isTransfer".to_owned(), Value::Bool(true));
            body.insert("transferId".to_owned(), transfer);
        }
        None => {
            body.remove("isTransfer");
            body.remove("transferId");
        }
    }
}

/// A transfer's fields the core derives from its legs, its funding movement and the statement a
/// leg settled (`docs/archive-format.md`, `transfers`, *derived, not archived*).
const TRANSFER_DERIVED: [&str; 12] = [
    "originFinancialAccountId",
    "destinationFinancialAccountId",
    "outboundAmount",
    "outboundCurrencyCode",
    "inboundAmount",
    "inboundCurrencyCode",
    "occurredOn",
    "outboundIsDeleted",
    "inboundIsDeleted",
    "destinationStatementId",
    "destinationCreditCardId",
    "destinationInvestmentId",
];

/// Sets the transfer `body`'s figures from its legs, or from the investment movement its
/// kept-aside `extra` names, and the statement a leg settled. Its derived fields are dropped
/// first, so a figure nothing gives any more (a statement no longer settled by a leg) is gone; an
/// archive's transfer has none to drop.
pub(crate) fn derive_transfer(
    body: &mut Map<String, Value>,
    extra: Option<&Value>,
    source: &impl DeriveSource,
) {
    for field in TRANSFER_DERIVED {
        body.remove(field);
    }
    let leg = |side: &str| {
        body.get(side)
            .and_then(Value::as_str)
            .and_then(|id| source.record("transactions", id))
    };
    let (outbound, inbound) = (leg("outboundTransactionId"), leg("inboundTransactionId"));
    let movement = extra
        .and_then(|extra| extra["inboundInvestmentMovementId"].as_str())
        .and_then(|id| source.record("investment-movements", id));
    let statement = [&outbound, &inbound].into_iter().flatten().find_map(|leg| {
        leg["id"]
            .as_str()
            .and_then(|id| source.statement_settled_by(id))
    });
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
            .and_then(|id| source.record("investments", id))
        {
            set("inboundCurrencyCode", &investment["currencyCode"]);
        }
    }
    if let Some(statement) = &statement {
        set("destinationStatementId", statement);
    }
}

/// What a statement's `figures` (its `purchaseTotal`, `amountDue`, `previousBalance`,
/// `paymentsReceived`, `foreignTaxTotal` and `otherEntries`, by the archive's names) differ by
/// from the totals the core derives from its live `charges`: the purchase total's offset and the
/// amount due's, zero or not.
pub(crate) fn statement_offsets(
    figures: &Value,
    charges: &[Value],
) -> [(&'static str, Decimal); 2] {
    let figure = |name: &str| value_decimal(&figures[name]).unwrap_or(Decimal::ZERO);
    let derived = crate::statement::purchase_total(charges);
    let purchases = figure("purchaseTotal");
    let due = figure("previousBalance") - figure("paymentsReceived")
        + purchases
        + figure("foreignTaxTotal")
        + figure("otherEntries");
    [
        (PURCHASE_TOTAL_OFFSET, purchases - derived),
        (AMOUNT_DUE_OFFSET, figure("amountDue") - due),
    ]
}

/// The archive's records a restore derives from: the bodies of the transactions, investment
/// movements and investments, the transfer of each leg and the statement each settlement paid.
struct PlanSource {
    records: HashMap<&'static str, HashMap<String, Value>>,
    legs: HashMap<String, Value>,
    settled: HashMap<String, Value>,
}

impl PlanSource {
    fn of(parts: &BTreeMap<&'static str, Vec<(Value, PlannedRecord)>>) -> Self {
        let mut records = HashMap::new();
        for (part, resource) in [
            ("transactions", "transactions"),
            ("investment-movements", "investment-movements"),
            ("investments", "investments"),
        ] {
            let bodies = parts[part]
                .iter()
                .filter_map(|(_, planned)| {
                    Some((
                        planned.body["id"].as_str()?.to_owned(),
                        planned.body.clone(),
                    ))
                })
                .collect();
            records.insert(resource, bodies);
        }
        let mut legs = HashMap::new();
        for (_, transfer) in &parts["transfers"] {
            for side in ["outboundTransactionId", "inboundTransactionId"] {
                if let Some(leg) = transfer.body[side].as_str() {
                    legs.insert(leg.to_owned(), transfer.body["id"].clone());
                }
            }
        }
        let settled = parts["credit-card-statements"]
            .iter()
            .filter_map(|(_, planned)| {
                Some((
                    planned.body["settlementTransactionId"].as_str()?.to_owned(),
                    planned.body["id"].clone(),
                ))
            })
            .collect();
        Self {
            records,
            legs,
            settled,
        }
    }
}

impl DeriveSource for PlanSource {
    fn record(&self, resource: &str, id: &str) -> Option<Value> {
        self.records.get(resource)?.get(id).cloned()
    }

    fn transfer_of_leg(&self, transaction: &str) -> Option<Value> {
        self.legs.get(transaction).cloned()
    }

    fn statement_settled_by(&self, transaction: &str) -> Option<Value> {
        self.settled.get(transaction).cloned()
    }
}

#[cfg(test)]
mod tests {
    use std::collections::BTreeMap;
    use std::io::{Cursor, Read, Write};

    use serde_json::{Value, json};
    use zip::write::SimpleFileOptions;
    use zip::{ZipArchive, ZipWriter};

    use super::{ReadLimits, ReadMode, check_replica_manifest, read};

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
        match read(content, &limits, ReadMode::Account) {
            Ok(_) => panic!("the archive was not refused"),
            Err(reason) => reason,
        }
    }

    #[test]
    fn given_api_fixture_when_read_then_every_restored_part_is_planned() {
        let plan = read(&zip_of(&fixture()), &ReadLimits::DEFAULT, ReadMode::Account).unwrap();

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
    fn given_each_target_when_the_import_limit_is_chosen_then_the_web_core_and_android_take_128_mib()
     {
        use super::Target;
        // The web core holds the request, its decoded bytes and the plan in wasm32's 4 GiB
        // linear memory at once, and a phone's low-memory killer stops an app far sooner; a
        // desktop host keeps the format's 512 MiB.
        assert_eq!(128 * 1024 * 1024, super::import_limit_for(Target::Web));
        assert_eq!(128 * 1024 * 1024, super::import_limit_for(Target::Android));
        assert_eq!(512 * 1024 * 1024, super::import_limit_for(Target::Desktop));
        assert_eq!(
            super::import_limit_for(Target::CURRENT),
            super::IMPORT_ARCHIVE_LIMIT
        );
        assert_eq!(super::IMPORT_ARCHIVE_LIMIT, super::archive_limit());
    }

    #[test]
    fn given_each_target_when_read_limits_are_chosen_then_the_web_core_and_android_inflate_a_quarter()
     {
        use super::Target;
        // What an archive may inflate to is held parsed, roughly twice: a 128 MiB archive may
        // inflate to 128 MiB of data parts and 256 MiB in all.
        for small in [Target::Web, Target::Android] {
            let limits = ReadLimits::for_target(small);
            assert_eq!(
                (100_000, 128 * 1024 * 1024, 256 * 1024 * 1024),
                (limits.entries, limits.data_bytes, limits.total_bytes)
            );
        }
        let desktop = ReadLimits::for_target(Target::Desktop);
        assert_eq!(
            (100_000, 512 * 1024 * 1024, 1024 * 1024 * 1024),
            (desktop.entries, desktop.data_bytes, desktop.total_bytes)
        );
        let chosen = ReadLimits::for_target(Target::CURRENT);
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

    /// The fixture with the lease's file gone and its attachment listed as missing.
    fn lease_missing(change: impl FnOnce(&mut Value)) -> Vec<u8> {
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
        change(&mut attachments["records"][2]);
        entries.insert(
            "data/attachments.json".to_owned(),
            serde_json::to_vec(&attachments).unwrap(),
        );
        zip_of(&entries)
    }

    #[test]
    fn given_an_attachment_in_a_folder_of_another_case_when_read_then_refused() {
        // As the API compares `attachments/{publicId:N}/` ordinally: an id with letters, its
        // folder upper-cased.
        let mut entries = fixture();
        let file = "attachments/00000019000040008000000000000003/lease.txt";
        let renamed = "attachments/0000001900004000800000000000000C/lease.txt";
        let bytes = entries.remove(file).unwrap();
        entries.insert(renamed.to_owned(), bytes);
        let mut manifest = json_of(&entries, "manifest.json");
        for path in manifest["attachments"].as_array_mut().unwrap() {
            if path == file {
                *path = json!(renamed);
            }
        }
        entries.insert(
            "manifest.json".to_owned(),
            serde_json::to_vec(&manifest).unwrap(),
        );
        let mut attachments = json_of(&entries, "data/attachments.json");
        attachments["records"][2]["archivePath"] = json!(renamed);
        attachments["records"][2]["publicId"] = json!("00000019-0000-4000-8000-00000000000c");
        entries.insert(
            "data/attachments.json".to_owned(),
            serde_json::to_vec(&attachments).unwrap(),
        );

        let reason = refusal(&zip_of(&entries));

        assert!(
            reason.contains("attachments/0000001900004000800000000000000c/"),
            "{reason}"
        );
    }

    #[test]
    fn given_an_attachment_listed_as_missing_without_a_size_when_read_then_refused() {
        let content = lease_missing(|lease| lease["sizeInBytes"] = json!(0));

        assert_eq!(
            "attachments: the record 00000019-0000-4000-8000-000000000003 has an invalid sizeInBytes: a positive size is required.",
            refusal(&content)
        );
    }

    #[test]
    fn given_an_empty_attachment_file_when_read_then_refused() {
        let mut entries = fixture();
        let file = "attachments/00000019000040008000000000000003/lease.txt";
        entries.insert(file.to_owned(), Vec::new());
        let mut attachments = json_of(&entries, "data/attachments.json");
        attachments["records"][2]["sizeInBytes"] = json!(0);
        entries.insert(
            "data/attachments.json".to_owned(),
            serde_json::to_vec(&attachments).unwrap(),
        );

        assert_eq!(
            "attachments: the record 00000019-0000-4000-8000-000000000003 has an invalid sizeInBytes: a positive size is required.",
            refusal(&zip_of(&entries))
        );
    }

    /// The fixture whose tags part holds `records` and whose manifest counts `count` of them.
    fn tags_holding(records: &str, count: u64) -> Vec<u8> {
        let mut entries = fixture();
        entries.insert(
            "data/tags.json".to_owned(),
            format!(r#"{{"schemaVersion":1,"records":[{records}]}}"#).into_bytes(),
        );
        let mut manifest = json_of(&entries, "manifest.json");
        for part in manifest["parts"].as_array_mut().unwrap() {
            if part["name"] == "tags" {
                part["count"] = json!(count);
            }
        }
        entries.insert(
            "manifest.json".to_owned(),
            serde_json::to_vec(&manifest).unwrap(),
        );
        let mut zip = ZipWriter::new(Cursor::new(Vec::new()));
        let deflated =
            SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
        for (name, bytes) in &entries {
            zip.start_file(name.as_str(), deflated).unwrap();
            zip.write_all(bytes).unwrap();
        }
        zip.finish().unwrap().into_inner()
    }

    #[test]
    fn given_a_tiny_archive_counting_millions_of_empty_records_when_read_then_refused_before_parsing()
     {
        let millions = 3_000_000;
        let records = vec!["{}"; millions].join(",");
        let content = tags_holding(&records, millions as u64);
        assert!(content.len() < 1024 * 1024, "{}", content.len());

        // Parsed, the first record would be refused for its missing fields: the bound comes first.
        assert_eq!(
            "The archive's parts count more than 500000 records.",
            refusal(&content)
        );
    }

    #[test]
    fn given_a_part_holding_more_records_than_its_count_when_read_then_refused_while_streaming() {
        let tags = json_of(&fixture(), "data/tags.json")["records"].clone();
        let listed = tags.as_array().unwrap().len();
        let mut records: Vec<String> = tags
            .as_array()
            .unwrap()
            .iter()
            .map(Value::to_string)
            .collect();
        records.extend(std::iter::repeat_n("{}".to_owned(), 1_000));
        let content = tags_holding(&records.join(","), listed as u64);

        assert_eq!(
            format!("tags: the manifest counts {listed} records, but data/tags.json holds more."),
            refusal(&content)
        );
    }

    #[test]
    fn given_the_read_limits_of_any_target_when_built_then_their_bounds_are_the_apis_defaults() {
        for target in [
            super::Target::Web,
            super::Target::Android,
            super::Target::Desktop,
        ] {
            let limits = ReadLimits::for_target(target);
            assert_eq!(500_000, limits.records);
            assert_eq!(16 * 1024 * 1024, limits.manifest_bytes);
            assert_eq!(1024 * 1024, limits.record_bytes);
        }
    }

    #[test]
    fn given_a_tiny_archive_whose_manifest_inflates_past_its_limit_when_read_then_refused_before_parsing()
     {
        // A valid manifest padded with white space past the limit: parsed, it would be accepted.
        let mut entries = fixture();
        let manifest = entries.get_mut("manifest.json").unwrap();
        manifest.resize(super::MAX_MANIFEST_BYTES as usize + 1024, b' ');
        let mut zip = ZipWriter::new(Cursor::new(Vec::new()));
        let deflated =
            SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
        for (name, bytes) in &entries {
            zip.start_file(name.as_str(), deflated).unwrap();
            zip.write_all(bytes).unwrap();
        }
        let content = zip.finish().unwrap().into_inner();
        assert!(content.len() < 200 * 1024, "{}", content.len());

        assert_eq!(
            "manifest.json is larger than 16777216 bytes.",
            refusal(&content)
        );
    }

    #[test]
    fn given_a_manifest_over_the_configured_limit_when_read_then_refused() {
        let entries = fixture();
        let size = entries["manifest.json"].len() as u64;
        let limits = ReadLimits {
            manifest_bytes: size - 1,
            ..ReadLimits::DEFAULT
        };

        assert_eq!(
            format!("manifest.json is larger than {} bytes.", size - 1),
            refusal_within(&zip_of(&entries), limits)
        );
    }

    #[test]
    fn given_a_record_larger_than_the_record_limit_when_read_then_refused_before_it_is_parsed() {
        // A record naming millions of tags from a few kilobytes would be held whole: it is refused
        // first.
        let items = vec!["0"; super::MAX_RECORD_BYTES / 2].join(",");
        let content = tags_holding(&format!(r#"{{"publicId":"a","tagsIds":[{items}]}}"#), 1);
        assert!(content.len() < 200 * 1024, "{}", content.len());

        assert_eq!(
            "tags: data/tags.json holds a record or field larger than 1048576 bytes.",
            refusal(&content)
        );
    }

    #[test]
    fn given_a_part_field_larger_than_the_record_limit_when_read_then_refused() {
        let items = vec!["0"; 2_000].join(",");
        let mut entries = fixture();
        entries.insert(
            "data/tags.json".to_owned(),
            format!(r#"{{"schemaVersion":[{items}],"records":[]}}"#).into_bytes(),
        );
        let limits = ReadLimits {
            record_bytes: 1024,
            ..ReadLimits::DEFAULT
        };

        assert_eq!(
            "tags: data/tags.json holds a record or field larger than 1024 bytes.",
            refusal_within(&zip_of(&entries), limits)
        );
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

        let plan = read(&zip_of(&entries), &ReadLimits::DEFAULT, ReadMode::Account).unwrap();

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

    /// The API's fixture with the manifest fields a local copy reads.
    fn synced(cursor: Value, sequence: Value) -> Vec<u8> {
        changed("manifest.json", |manifest| {
            manifest["syncCursor"] = cursor;
            manifest["syncSequence"] = sequence;
        })
    }

    #[test]
    fn given_sync_fields_when_read_for_an_account_then_they_are_ignored() {
        let plan = read(
            &synced(json!("c-1"), json!(77)),
            &ReadLimits::DEFAULT,
            ReadMode::Account,
        )
        .unwrap();

        assert_eq!(None, plan.sync_cursor);
        assert_eq!(None, plan.sync_sequence);
        assert_eq!(Some(&4), plan.counts.get("imported-records"));
    }

    #[test]
    fn given_sync_fields_when_read_for_a_replica_then_the_imports_are_skipped() {
        let plan = read(
            &synced(json!("c-1"), json!(77)),
            &ReadLimits::DEFAULT,
            ReadMode::Replica,
        )
        .unwrap();

        assert_eq!(Some("c-1"), plan.sync_cursor.as_deref());
        assert_eq!(Some(77), plan.sync_sequence);
        assert!(plan.jobs.is_empty());
        assert!(
            plan.records
                .iter()
                .all(|record| record.resource != "imported-records")
        );
        // A reconciled transaction keeps its imported record's number, a plain field.
        assert!(
            plan.records
                .iter()
                .any(|record| record.resource == "transactions"
                    && record.body["importedRecordId"].is_number())
        );
    }

    #[test]
    fn given_replica_manifest_without_imports_listed_when_read_then_planned() {
        let content = changed("manifest.json", |manifest| {
            manifest["syncCursor"] = json!("c-1");
            manifest["syncSequence"] = json!(0);
            manifest["parts"].as_array_mut().unwrap().retain(|part| {
                !matches!(
                    part["name"].as_str(),
                    Some("import-jobs" | "imported-records")
                )
            });
        });

        let plan = read(&content, &ReadLimits::DEFAULT, ReadMode::Replica).unwrap();

        assert_eq!(Some(0), plan.sync_sequence);
    }

    #[test]
    fn given_replica_manifest_without_a_usable_cursor_or_sequence_when_read_then_refused() {
        for (cursor, sequence) in [
            (Value::Null, json!(77)),
            (json!(""), json!(77)),
            (json!("c-1"), Value::Null),
            (json!("c-1"), json!(-1)),
            (json!("c-1"), json!(1.5)),
            (json!("c-1"), json!("77")),
        ] {
            let reason = match read(
                &synced(cursor.clone(), sequence.clone()),
                &ReadLimits::DEFAULT,
                ReadMode::Replica,
            ) {
                Ok(_) => panic!("{cursor} {sequence} was not refused"),
                Err(reason) => reason,
            };

            assert_eq!(
                "manifest.json has no syncCursor or syncSequence: the archive was not made for a local copy.",
                reason,
                "{cursor} {sequence}"
            );
        }
    }

    #[test]
    fn given_replica_manifest_without_a_usable_cursor_or_sequence_when_checked_then_refused() {
        for (cursor, sequence) in [(Value::Null, json!(77)), (json!("c-1"), json!(-1))] {
            let reason = check_replica_manifest(
                &synced(cursor.clone(), sequence.clone()),
                &ReadLimits::DEFAULT,
            )
            .expect_err("the manifest was accepted");

            assert_eq!(
                "manifest.json has no syncCursor or syncSequence: the archive was not made for a local copy.",
                reason,
                "{cursor} {sequence}"
            );
        }
    }

    #[test]
    fn given_replica_manifest_when_checked_then_only_the_manifest_is_read() {
        // A part whose content is broken: the check never inflates it.
        let mut entries = unzip(&synced(json!("c-1"), json!(77)));
        entries.insert("data/transactions.json".to_owned(), b"not json".to_vec());

        assert_eq!(
            Ok(()),
            check_replica_manifest(&zip_of(&entries), &ReadLimits::DEFAULT)
        );
        assert_eq!(
            Err("The archive is not a ZIP file.".to_owned()),
            check_replica_manifest(b"not a zip", &ReadLimits::DEFAULT)
        );
    }

    #[test]
    fn given_statements_when_read_for_a_replica_then_their_archived_totals_are_kept_aside() {
        let plan = read(
            &synced(json!("c-1"), json!(77)),
            &ReadLimits::DEFAULT,
            ReadMode::Replica,
        )
        .unwrap();

        let statement = plan
            .records
            .iter()
            .find(|record| {
                record.resource == "statements"
                    && record.body["id"] == "00000007-0000-4000-8000-000000000001"
            })
            .unwrap();
        let extra = statement.extra.as_ref().unwrap();
        assert_eq!(json!(100), extra["syncedPurchaseTotal"]);
        assert_eq!(json!(100), extra["syncedAmountDue"]);
        let account = read(
            &synced(json!("c-1"), json!(77)),
            &ReadLimits::DEFAULT,
            ReadMode::Account,
        )
        .unwrap();
        assert!(account.records.iter().all(|record| {
            record
                .extra
                .as_ref()
                .is_none_or(|extra| extra.get("syncedPurchaseTotal").is_none())
        }));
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
