//! The personal-data archive the core writes (FR-EX-22): the API's format, `docs/archive-format.md`
//! — every part the API writes, in its order, with the API's own JSON Schemas, each record mapped
//! by [`archive_format`], and each attachment's file at `attachments/{publicId:N}/{safeFileName}`.

use std::collections::{BTreeMap, HashMap, HashSet};
use std::io::{Cursor, Write};

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use chrono::DateTime;
use rust_decimal::Decimal;
use serde_json::{Map, Value, json};
use zip::CompressionMethod;
use zip::ZipWriter;
use zip::write::SimpleFileOptions;

#[cfg(test)]
use crate::archive_format::safe_file_name;
use crate::archive_format::{self, ArchiveError};
use crate::operation::{decimal_number, value_decimal};

/// Every part of the API's archive in the order it writes them, with the part's JSON Schema:
/// the API's own, copied byte for byte from its archive (`tests/fixtures/archives/api-v1.zip`).
const PARTS: [(&str, &str); 25] = [
    (
        "profile",
        include_str!("archive_schemas/profile.schema.json"),
    ),
    (
        "local-account",
        include_str!("archive_schemas/local-account.schema.json"),
    ),
    (
        "financial-accounts",
        include_str!("archive_schemas/financial-accounts.schema.json"),
    ),
    (
        "credit-cards",
        include_str!("archive_schemas/credit-cards.schema.json"),
    ),
    (
        "credit-card-statements",
        include_str!("archive_schemas/credit-card-statements.schema.json"),
    ),
    (
        "investments",
        include_str!("archive_schemas/investments.schema.json"),
    ),
    (
        "investment-movements",
        include_str!("archive_schemas/investment-movements.schema.json"),
    ),
    (
        "investment-valuations",
        include_str!("archive_schemas/investment-valuations.schema.json"),
    ),
    (
        "transactions",
        include_str!("archive_schemas/transactions.schema.json"),
    ),
    (
        "transfers",
        include_str!("archive_schemas/transfers.schema.json"),
    ),
    (
        "installment-plans",
        include_str!("archive_schemas/installment-plans.schema.json"),
    ),
    (
        "recurring-transactions",
        include_str!("archive_schemas/recurring-transactions.schema.json"),
    ),
    (
        "categories",
        include_str!("archive_schemas/categories.schema.json"),
    ),
    ("tags", include_str!("archive_schemas/tags.schema.json")),
    (
        "counterparties",
        include_str!("archive_schemas/counterparties.schema.json"),
    ),
    (
        "budgets",
        include_str!("archive_schemas/budgets.schema.json"),
    ),
    ("goals", include_str!("archive_schemas/goals.schema.json")),
    (
        "connections",
        include_str!("archive_schemas/connections.schema.json"),
    ),
    (
        "processing-consents",
        include_str!("archive_schemas/processing-consents.schema.json"),
    ),
    (
        "connection-resources",
        include_str!("archive_schemas/connection-resources.schema.json"),
    ),
    (
        "import-jobs",
        include_str!("archive_schemas/import-jobs.schema.json"),
    ),
    (
        "imported-records",
        include_str!("archive_schemas/imported-records.schema.json"),
    ),
    (
        "attachments",
        include_str!("archive_schemas/attachments.schema.json"),
    ),
    (
        "audit-entries",
        include_str!("archive_schemas/audit-entries.schema.json"),
    ),
    (
        "export-history",
        include_str!("archive_schemas/export-history.schema.json"),
    ),
];

const PERSONAL_ARCHIVE_KIND: &str = "/api/me/data-export";
/// The storage mode the core's local-account route answers with when the client names none;
/// the core does not keep it.
const STORAGE_MODE: &str = "OperatingSystem";
/// `ExportFormat`'s names by the integers a data-set export request carries.
const EXPORT_FORMATS: [(i64, &str); 3] = [(1, "Csv"), (2, "Excel"), (3, "Pdf")];
const JOB_STATUSES: [(i64, &str); 4] = [
    (1, "Pending"),
    (2, "Running"),
    (3, "Completed"),
    (4, "Failed"),
];

/// A stored record and the archive fields kept aside when it was restored from an archive.
pub(crate) struct StoredRecord {
    pub(crate) body: Value,
    pub(crate) extra: Option<Value>,
}

/// What one owner's archive is built from, read in one go from the store.
pub(crate) struct PersonalDataSnapshot {
    pub(crate) owner: String,
    pub(crate) profile: Value,
    pub(crate) local_account: Option<Value>,
    pub(crate) records: BTreeMap<String, Vec<StoredRecord>>,
    pub(crate) audit_entries: Vec<Value>,
    pub(crate) import_jobs: Vec<StoredRecord>,
    pub(crate) export_history: Vec<Value>,
}

pub(crate) fn build(
    mut snapshot: PersonalDataSnapshot,
    generated_at: &str,
    expires_at: &str,
) -> Result<Vec<u8>, ArchiveError> {
    let files = derive(&mut snapshot);
    let mut by_part = BTreeMap::<&str, Vec<StoredRecord>>::new();
    for (resource, records) in std::mem::take(&mut snapshot.records) {
        // A resource the API's archive has no part for (the owner's manual exchange rates) is
        // not written: FR-EX-22 holds the core to the API's parts.
        if let Some(part) = archive_format::part_of(&resource) {
            by_part.entry(part).or_default().extend(records);
        }
    }

    let mut parts = Vec::with_capacity(PARTS.len());
    for (name, schema) in PARTS {
        let mut records = match name {
            "profile" => vec![archive_format::to_archive_record(
                "profile",
                &snapshot.profile,
                None,
            )?],
            "local-account" => snapshot
                .local_account
                .iter()
                .map(|account| local_account_record(account, &snapshot.owner))
                .collect(),
            "import-jobs" => snapshot
                .import_jobs
                .iter()
                .map(|job| {
                    archive_format::to_archive_record("import-jobs", &job.body, job.extra.as_ref())
                })
                .collect::<Result<_, _>>()?,
            "audit-entries" => snapshot.audit_entries.iter().map(audit_record).collect(),
            "export-history" => snapshot
                .export_history
                .iter()
                .map(|job| export_record(job, &snapshot.owner))
                .collect(),
            "connections" | "connection-resources" | "processing-consents" => Vec::new(),
            part => by_part
                .remove(part)
                .unwrap_or_default()
                .iter()
                .map(|record| {
                    let resource = record_resource(part);
                    archive_format::to_archive_record(resource, &record.body, record.extra.as_ref())
                })
                .collect::<Result<_, _>>()?,
        };
        if archive_format::names_owner(name) {
            for record in &mut records {
                if let Some(object) = record.as_object_mut() {
                    object.insert("userId".to_owned(), Value::String(snapshot.owner.clone()));
                }
            }
        }
        parts.push((name, schema, records));
    }
    settle_references(&mut parts)?;

    let cursor = Cursor::new(Vec::new());
    let mut zip = ZipWriter::new(cursor);
    let options = SimpleFileOptions::default().compression_method(CompressionMethod::Deflated);
    let failed = |_| ArchiveError::new("the archive could not be written");

    let mut attachments = Vec::new();
    let mut missing = Vec::new();
    for (name, _, records) in &parts {
        if *name != "attachments" {
            continue;
        }
        for record in records {
            let id = record["publicId"].as_str().unwrap_or_default();
            match (record["archivePath"].as_str(), files.get(id)) {
                (Some(path), Some(content)) => {
                    zip.start_file(path, options).map_err(failed)?;
                    zip.write_all(content)
                        .map_err(|_| ArchiveError::new("the archive could not be written"))?;
                    attachments.push(path.to_owned());
                }
                _ => missing.push(id.to_owned()),
            }
        }
    }
    attachments.sort();
    missing.sort();

    let mut manifest_parts = Vec::with_capacity(parts.len());
    for (name, schema, records) in &parts {
        let data_path = format!("data/{name}.json");
        let schema_path = format!("schemas/{name}.schema.json");
        write_json(
            &mut zip,
            &data_path,
            &json!({"schemaVersion": 1, "records": records}),
            options,
        )?;
        zip.start_file(&schema_path, options).map_err(failed)?;
        zip.write_all(schema.as_bytes())
            .map_err(|_| ArchiveError::new("the archive could not be written"))?;
        manifest_parts.push(json!({
            "name": name,
            "path": data_path,
            "schema": schema_path,
            "count": records.len()
        }));
    }
    write_json(
        &mut zip,
        "manifest.json",
        &json!({
            "schemaVersion": 1,
            "archiveType": "fortuna-personal-data",
            "generatedAt": generated_at,
            "expiresAt": expires_at,
            "parts": manifest_parts,
            "attachments": attachments,
            "missingAttachments": missing
        }),
        options,
    )?;
    zip.finish()
        .map(|cursor| cursor.into_inner())
        .map_err(failed)
}

/// Settles the archive's references against the records it holds (`docs/archive-format.md`,
/// "References"): a nullable reference to a record the core no longer holds is written as
/// `null`, and a list leaves it out, as a reference never set; a required one fails the export
/// with the part, record and field. A core whose hard delete did not yet follow the API's
/// `Restrict` rule could leave such references, and both readers refuse an archive holding one.
fn settle_references(parts: &mut [(&str, &str, Vec<Value>)]) -> Result<(), ArchiveError> {
    let held: HashMap<&str, HashSet<String>> = parts
        .iter()
        .map(|(name, _, records)| {
            let ids = records
                .iter()
                .filter_map(|record| record["publicId"].as_str().map(str::to_owned))
                .collect();
            (*name, ids)
        })
        .collect();
    for (name, _, records) in parts.iter_mut() {
        for (part, field, target) in archive_format::REFERENCES {
            if part != *name {
                continue;
            }
            let ids = held.get(target);
            let holds = |id: &str| ids.is_some_and(|ids| ids.contains(id));
            let nullable = archive_format::reference_nullable(part, field);
            for record in records.iter_mut() {
                let label = record["publicId"].as_str().unwrap_or_default().to_owned();
                let Some(value) = record.get_mut(field) else {
                    continue;
                };
                match value {
                    Value::String(id) if !holds(id) => {
                        if !nullable {
                            return Err(ArchiveError::new(format!(
                                "{part}: record {label}: {field} names a record this core no longer holds"
                            )));
                        }
                        *value = Value::Null;
                    }
                    Value::Array(list) => list.retain(|id| id.as_str().is_some_and(holds)),
                    _ => {}
                }
            }
        }
    }
    Ok(())
}

/// The core resource whose records make `part`.
fn record_resource(part: &str) -> &str {
    match part {
        "financial-accounts" => "accounts",
        "credit-card-statements" => "statements",
        other => other,
    }
}

/// Adds to the records what the core derives from other records when it serves them, so each
/// maps on its own: a transaction's or rule's currency when it names none (its account's or
/// card's), a statement's purchase total and amount due (from its live charges), an import
/// job's counts (from its imported records). Returns the attachments' files by id; an
/// attachment whose file is gone or unreadable is archived without one.
fn derive(snapshot: &mut PersonalDataSnapshot) -> HashMap<String, Vec<u8>> {
    let records = &mut snapshot.records;
    let mut currencies = HashMap::new();
    for holding in ["accounts", "credit-cards"] {
        for record in records.get(holding).into_iter().flatten() {
            if let (Some(id), Some(code)) = (
                record.body["id"].as_str(),
                record.body["currencyCode"].as_str(),
            ) {
                currencies.insert(id.to_lowercase(), code.to_owned());
            }
        }
    }
    for resource in ["transactions", "recurring-transactions"] {
        for record in records.get_mut(resource).into_iter().flatten() {
            let named = record.body["currencyCode"]
                .as_str()
                .is_some_and(|code| !code.trim().is_empty());
            if named {
                continue;
            }
            let holding = ["financialAccountId", "creditCardId"]
                .iter()
                .find_map(|field| {
                    record.body[*field]
                        .as_str()
                        .and_then(|id| currencies.get(&id.to_lowercase()))
                });
            if let (Some(code), Some(object)) = (holding, record.body.as_object_mut()) {
                object.insert("currencyCode".to_owned(), Value::String(code.clone()));
            }
        }
    }

    let mut charges = HashMap::<String, Vec<Value>>::new();
    for record in records.get("transactions").into_iter().flatten() {
        let live = !record.body["isDeleted"].as_bool().unwrap_or(false);
        if let (true, Some(statement)) = (live, record.body["statementId"].as_str()) {
            charges
                .entry(statement.to_lowercase())
                .or_default()
                .push(record.body.clone());
        }
    }
    for record in records.get_mut("statements").into_iter().flatten() {
        let id = record.body["id"]
            .as_str()
            .unwrap_or_default()
            .to_lowercase();
        // A restored statement whose archived totals differ from its charges keeps the
        // difference aside (`archive_format::PURCHASE_TOTAL_OFFSET`): the totals round-trip, and
        // a charge added in the core still counts.
        let offset = |name: &str| {
            record
                .extra
                .as_ref()
                .and_then(|extra| extra.get(name))
                .and_then(value_decimal)
                .unwrap_or(Decimal::ZERO)
        };
        let purchases =
            crate::statement::purchase_total(charges.get(&id).map_or(&[][..], Vec::as_slice))
                + offset(archive_format::PURCHASE_TOTAL_OFFSET);
        let figure = |name: &str| value_decimal(&record.body[name]).unwrap_or(Decimal::ZERO);
        let amount_due = figure("previousBalance") - figure("paymentsReceived")
            + purchases
            + figure("foreignTaxTotal")
            + figure("otherEntries")
            + offset(archive_format::AMOUNT_DUE_OFFSET);
        if let Some(object) = record.body.as_object_mut() {
            object.insert(
                "purchaseTotal".to_owned(),
                Value::Number(decimal_number(purchases)),
            );
            object.insert(
                "amountDue".to_owned(),
                Value::Number(decimal_number(amount_due)),
            );
        }
    }

    let mut counts = HashMap::<(String, i64), i64>::new();
    for record in records.get("imported-records").into_iter().flatten() {
        if let (Some(job), Some(outcome)) = (
            record.body["importJobId"].as_str(),
            record.body["outcome"].as_i64(),
        ) {
            *counts.entry((job.to_lowercase(), outcome)).or_default() += 1;
        }
    }
    for job in &mut snapshot.import_jobs {
        let id = job.body["id"].as_str().unwrap_or_default().to_lowercase();
        let count = |outcome: i64| counts.get(&(id.clone(), outcome)).copied().unwrap_or(0);
        let (imported, duplicate, rejected) = (count(1), count(2), count(3));
        if let Some(object) = job.body.as_object_mut() {
            object.insert("importedCount".to_owned(), Value::from(imported));
            object.insert("duplicateCount".to_owned(), Value::from(duplicate));
            object.insert("rejectedCount".to_owned(), Value::from(rejected));
        }
    }

    let mut files = HashMap::new();
    for record in records.get_mut("attachments").into_iter().flatten() {
        let Some(object) = record.body.as_object_mut() else {
            continue;
        };
        let content = object
            .get("content")
            .and_then(Value::as_str)
            .and_then(|encoded| STANDARD.decode(encoded).ok());
        // Keyed by the canonical id, the form the record's `publicId` is written in, whatever
        // form the core stored.
        let id = object
            .get("id")
            .and_then(Value::as_str)
            .and_then(|id| uuid::Uuid::parse_str(id).ok())
            .map(|id| id.hyphenated().to_string());
        match (content, id) {
            (Some(content), Some(id)) => {
                object.insert("sizeInBytes".to_owned(), Value::from(content.len()));
                files.insert(id, content);
            }
            _ => {
                object.remove("content");
            }
        }
    }
    files
}

fn local_account_record(account: &Value, owner: &str) -> Value {
    json!({
        "createdAt": account["createdAt"],
        "name": account["name"],
        "publicId": account["id"],
        "storageMode": STORAGE_MODE,
        "updatedAt": account["updatedAt"],
        "userId": owner,
    })
}

fn audit_record(entry: &Value) -> Value {
    json!({
        "entityPublicId": entry["entityId"],
        "entityType": entry["entityType"],
        "occurredAt": entry["occurredAt"],
        "operation": entry["operation"],
        "outcome": entry["outcome"],
        "reason": null,
        "subjectReference": entry["subjectReference"],
    })
}

/// An export job as the API's `DataExport`: a personal-data archive (`Zip`, locale `und`) or a
/// data-set export; the core keeps the archive in its database, so there is no storage key.
fn export_record(job: &Value, owner: &str) -> Value {
    let request = &job["request"];
    let personal = job["kind"].as_str() == Some(PERSONAL_ARCHIVE_KIND);
    let status = job["status"].as_i64().unwrap_or(1);
    let status_name = JOB_STATUSES
        .iter()
        .find(|(value, _)| *value == status)
        .map_or("Pending", |(_, name)| name);
    let created_at = job["createdAt"].as_str().unwrap_or_default();
    let stamp = DateTime::parse_from_rfc3339(created_at)
        .map(|at| at.format("%Y%m%d%H%M%S").to_string())
        .unwrap_or_default();
    let format = if personal {
        "Zip"
    } else {
        let value = request["format"].as_i64().unwrap_or(1);
        EXPORT_FORMATS
            .iter()
            .find(|(number, _)| *number == value)
            .map_or("Csv", |(_, name)| name)
    };
    let file_name = if personal {
        format!("fortuna-personal-data-{stamp}.zip")
    } else {
        request["fileName"]
            .as_str()
            .map_or_else(|| format!("fortuna-export-{stamp}"), str::to_owned)
    };
    let mut record = Map::new();
    record.insert("backgroundJobId".to_owned(), job["id"].clone());
    record.insert(
        "contentType".to_owned(),
        if personal && status == 3 {
            Value::String("application/zip".to_owned())
        } else {
            Value::Null
        },
    );
    record.insert("createdAt".to_owned(), job["createdAt"].clone());
    record.insert(
        "expiresAt".to_owned(),
        request
            .get("expiresAt")
            .cloned()
            .unwrap_or_else(|| job["createdAt"].clone()),
    );
    record.insert("failureReason".to_owned(), job["failureReason"].clone());
    record.insert("fileName".to_owned(), Value::String(file_name));
    record.insert("format".to_owned(), Value::String(format.to_owned()));
    record.insert(
        "kind".to_owned(),
        Value::String(
            if personal {
                "PersonalArchive"
            } else {
                "DataSet"
            }
            .to_owned(),
        ),
    );
    record.insert(
        "locale".to_owned(),
        request
            .get("locale")
            .filter(|_| !personal)
            .cloned()
            .unwrap_or_else(|| Value::String(if personal { "und" } else { "pt-BR" }.to_owned())),
    );
    record.insert("publicId".to_owned(), job["id"].clone());
    record.insert("requestJson".to_owned(), Value::String(request.to_string()));
    record.insert("rowCount".to_owned(), Value::Null);
    record.insert("status".to_owned(), Value::String(status_name.to_owned()));
    record.insert("storageKey".to_owned(), Value::Null);
    record.insert("updatedAt".to_owned(), job["updatedAt"].clone());
    record.insert("userId".to_owned(), Value::String(owner.to_owned()));
    Value::Object(record)
}

fn write_json(
    zip: &mut ZipWriter<Cursor<Vec<u8>>>,
    path: &str,
    value: &Value,
    options: SimpleFileOptions,
) -> Result<(), ArchiveError> {
    let failed = || ArchiveError::new("the archive could not be written");
    zip.start_file(path, options).map_err(|_| failed())?;
    serde_json::to_writer_pretty(zip, value).map_err(|_| failed())?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use std::collections::{BTreeMap, BTreeSet};
    use std::io::{Cursor, Read};
    use std::path::{Path, PathBuf};

    use rusqlite::{Connection, params};
    use serde_json::{Value, json};
    use uuid::Uuid;
    use zip::ZipArchive;

    use super::safe_file_name;
    use crate::archive_format;
    use crate::persistence::NativeStore;

    /// The committed archive the seeded core writes (`FORTUNA_WRITE_ARCHIVE_FIXTURES=1` writes it
    /// again), and the API's, whose schemas the core's must equal.
    const CORE_FIXTURE: &str = "tests/fixtures/archives/core-v1.zip";
    const API_FIXTURE: &str = "tests/fixtures/archives/api-v1.zip";
    const GENERATED_AT: &str = "2026-09-10T12:00:00.0000000Z";
    const EXPIRES_AT: &str = "2026-09-11T12:00:00.0000000Z";
    /// The fields a schema declares and no writer writes (`docs/archive-format.md`).
    const SCHEMA_ONLY: [(&str, &str); 4] = [
        ("financial-accounts", "goalIds"),
        ("investments", "goalIds"),
        ("categories", "budgetIds"),
        ("tags", "financialTransactionIds"),
    ];

    #[test]
    fn given_traversal_file_names_when_used_as_archive_entries_then_only_the_file_name_is_kept() {
        assert_eq!("receipt.pdf", safe_file_name("receipt.pdf"));
        assert_eq!("evil.bat", safe_file_name("..\\..\\evil.bat"));
        assert_eq!("evil.bat", safe_file_name("../../evil.bat"));
        assert_eq!("a_b.pdf", safe_file_name("a\0b.pdf"));
        assert_eq!("attachment", safe_file_name("folder/"));
        assert_eq!("attachment", safe_file_name(".."));
        assert_eq!("attachment", safe_file_name("."));
        assert_eq!("attachment", safe_file_name("  "));
        assert_eq!("attachment", safe_file_name(""));
    }

    /// `c{kind}-0000-4000-8000-{n}`: the seed's fixed identifiers, one prefix per kind of record.
    fn id(kind: u32, n: u32) -> String {
        format!("c{kind:07}-0000-4000-8000-{n:012}")
    }

    /// A fixed instant in the core's wire format.
    fn at(month: u32, day: u32) -> String {
        format!("2026-{month:02}-{day:02}T12:00:00.0000000Z")
    }

    fn temp_database() -> PathBuf {
        std::env::temp_dir().join(format!("fortuna-archive-{}.db", Uuid::new_v4()))
    }

    fn remove_database(path: &Path) {
        for suffix in ["", "-wal", "-shm"] {
            let mut file = path.as_os_str().to_owned();
            file.push(suffix);
            let _ = std::fs::remove_file(file);
        }
    }

    /// One stored record: its resource, body and the archive fields kept aside, if it was
    /// restored from an archive.
    struct Seed {
        resource: &'static str,
        body: Value,
        extra: Option<Value>,
    }

    fn seed(resource: &'static str, body: Value) -> Seed {
        Seed {
            resource,
            body,
            extra: None,
        }
    }

    fn restored(resource: &'static str, body: Value, extra: Value) -> Seed {
        Seed {
            resource,
            body,
            extra: Some(extra),
        }
    }

    /// The core's records as its operations store them, with fixed identifiers and times. It
    /// holds what the API fixture covers wherever the core can: a soft-deleted transaction, a
    /// live transaction whose category is soft-deleted, two attachments named `receipt.pdf`,
    /// installment plans, transfers (one from an account to an investment, restored with its
    /// movement kept aside), recurring rules, a restored cascade over a transfer and
    /// its legs, a cascade the core made itself, an attachment restored without its file, and
    /// at least two records of every part the core serves.
    fn records() -> Vec<Seed> {
        let owner_category = |n: u32, name: &str, parent: Option<String>, deleted: bool| {
            json!({"id": id(2, n), "name": name, "parentId": parent, "isDeleted": deleted,
                "createdAt": at(6, 12), "updatedAt": if deleted { at(8, 17) } else { at(6, 12) }})
        };
        let transaction = |n: u32, fields: Value| {
            let mut body = json!({
                "id": id(11, n), "financialAccountId": id(5, 1), "creditCardId": null,
                "categoryId": id(2, 1), "direction": 1, "description": null,
                "counterparty": null, "counterpartyId": null, "tags": [], "sourceType": 1,
                "isDeleted": false, "createdAt": at(8, n), "updatedAt": at(8, n)
            });
            for (key, value) in fields.as_object().unwrap() {
                body[key] = value.clone();
            }
            body
        };
        let cascade = id(90, 1);
        vec![
            seed("categories", owner_category(1, "Groceries", None, false)),
            seed(
                "categories",
                owner_category(2, "Fuel", Some(id(2, 1)), false),
            ),
            restored(
                "categories",
                owner_category(3, "Salary", None, false),
                json!({"deletionCascadeId": null, "normalizedName": "SALARY"}),
            ),
            seed("categories", owner_category(4, "Transfers", None, false)),
            seed("categories", owner_category(5, "Leisure", None, true)),
            seed(
                "tags",
                json!({"id": id(3, 1), "name": "Food", "isDeleted": false,
                    "createdAt": at(6, 12), "updatedAt": at(6, 12)}),
            ),
            restored(
                "tags",
                json!({"id": id(3, 2), "name": "Work", "isDeleted": false,
                    "createdAt": at(6, 13), "updatedAt": at(6, 13)}),
                json!({"deletionCascadeId": null, "normalizedName": "WORK"}),
            ),
            seed(
                "counterparties",
                json!({"id": id(4, 1), "name": "Market", "isDeleted": false,
                    "createdAt": at(6, 14), "updatedAt": at(6, 14)}),
            ),
            seed(
                "counterparties",
                json!({"id": id(4, 2), "name": "Employer", "isDeleted": false,
                    "createdAt": at(6, 14), "updatedAt": at(6, 14)}),
            ),
            seed(
                "accounts",
                json!({"id": id(5, 1), "name": "Checking", "institution": "Core Bank",
                    "accountType": 1, "currencyCode": "BRL", "openingBalance": 1000.5,
                    "isDeleted": false, "createdAt": at(7, 12), "updatedAt": at(7, 12)}),
            ),
            seed(
                "accounts",
                json!({"id": id(5, 2), "name": "Savings", "institution": null,
                    "accountType": 2, "currencyCode": "BRL", "openingBalance": 250,
                    "isDeleted": false, "createdAt": at(7, 12), "updatedAt": at(7, 12)}),
            ),
            seed(
                "credit-cards",
                json!({"id": id(6, 1), "name": "Core Card", "issuer": "Visa",
                    "lastFourDigits": "1234", "closingDay": 10, "dueDay": 20,
                    "creditLimit": 5000, "currencyCode": "BRL", "isDeleted": false,
                    "createdAt": at(7, 13), "updatedAt": at(7, 13)}),
            ),
            seed(
                "credit-cards",
                json!({"id": id(6, 2), "name": "Spare Card", "issuer": "Master",
                    "lastFourDigits": null, "closingDay": 5, "dueDay": 15,
                    "creditLimit": 2500.75, "currencyCode": "BRL", "isDeleted": false,
                    "createdAt": at(7, 13), "updatedAt": at(7, 13)}),
            ),
            seed(
                "statements",
                json!({"id": id(7, 1), "creditCardId": id(6, 1), "periodStart": "2026-08-11",
                    "periodEnd": "2026-09-10", "closingDate": "2026-09-10",
                    "dueDate": "2026-09-20", "previousBalance": 0, "paymentsReceived": 0,
                    "foreignTaxTotal": 2.1, "otherEntries": 0, "status": 2,
                    "settlementTransactionId": null, "isDeleted": false,
                    "createdAt": at(8, 11), "updatedAt": at(9, 10)}),
            ),
            seed(
                "statements",
                json!({"id": id(7, 2), "creditCardId": id(6, 2), "periodStart": "2026-08-06",
                    "periodEnd": "2026-09-05", "closingDate": "2026-09-05",
                    "dueDate": "2026-09-15", "previousBalance": 0, "paymentsReceived": 0,
                    "foreignTaxTotal": 0, "otherEntries": 0, "status": 1,
                    "settlementTransactionId": null, "isDeleted": false,
                    "createdAt": at(8, 11), "updatedAt": at(8, 11)}),
            ),
            seed(
                "investments",
                json!({"id": id(8, 1), "instrument": "Treasury 2030", "institution": null,
                    "investmentType": 1, "currencyCode": "BRL", "isDeleted": false,
                    "createdAt": at(7, 14), "updatedAt": at(7, 14)}),
            ),
            seed(
                "investments",
                json!({"id": id(8, 2), "instrument": "Index Fund", "institution": "Broker",
                    "investmentType": 3, "currencyCode": "BRL", "isDeleted": false,
                    "createdAt": at(7, 14), "updatedAt": at(7, 14)}),
            ),
            seed(
                "investment-movements",
                json!({"id": id(9, 1), "investmentId": id(8, 1), "movementType": 1,
                    "amount": 1000, "occurredOn": "2026-08-01", "financialAccountId": id(5, 1),
                    "isDeleted": false, "createdAt": at(8, 1), "updatedAt": at(8, 1)}),
            ),
            seed(
                "investment-movements",
                json!({"id": id(9, 2), "investmentId": id(8, 1), "movementType": 3,
                    "amount": 12.3456, "occurredOn": "2026-08-31", "isDeleted": false,
                    "createdAt": at(8, 31), "updatedAt": at(8, 31)}),
            ),
            seed(
                "investment-valuations",
                json!({"id": id(10, 1), "investmentId": id(8, 1), "value": 1012.35,
                    "valuedOn": "2026-08-31", "isDeleted": false,
                    "createdAt": at(8, 31), "updatedAt": at(8, 31)}),
            ),
            seed(
                "investment-valuations",
                json!({"id": id(10, 2), "investmentId": id(8, 2), "value": 500,
                    "valuedOn": "2026-08-31", "isDeleted": false,
                    "createdAt": at(8, 31), "updatedAt": at(8, 31)}),
            ),
            seed(
                "installment-plans",
                json!({"id": id(13, 1), "creditCardId": id(6, 1), "installmentCount": 2,
                    "purchasedOn": "2026-08-20", "totalAmount": 300, "isDeleted": false,
                    "createdAt": at(8, 20), "updatedAt": at(8, 20)}),
            ),
            seed(
                "installment-plans",
                json!({"id": id(13, 2), "creditCardId": id(6, 2), "installmentCount": 2,
                    "purchasedOn": "2026-08-21", "totalAmount": 100, "isDeleted": true,
                    "createdAt": at(8, 21), "updatedAt": at(8, 22)}),
            ),
            seed(
                "recurring-transactions",
                json!({"id": id(14, 1), "amount": 1500, "categoryId": id(2, 1),
                    "counterparty": null, "counterpartyId": null, "creditCardId": null,
                    "currencyCode": "BRL", "description": "Rent", "direction": 1,
                    "endsOn": null, "financialAccountId": id(5, 1), "frequency": 2,
                    "lastMaterializedOn": "2026-09-01", "startsOn": "2026-07-01",
                    "isDeleted": false, "createdAt": at(7, 1), "updatedAt": at(9, 1)}),
            ),
            seed(
                "recurring-transactions",
                json!({"id": id(14, 2), "amount": 39.9, "categoryId": id(2, 1),
                    "counterparty": "Market", "counterpartyId": id(4, 1),
                    "creditCardId": id(6, 2), "description": "Streaming", "direction": 1,
                    "endsOn": "2026-12-31", "financialAccountId": null, "frequency": 1,
                    "startsOn": "2026-08-01", "isDeleted": false,
                    "createdAt": at(8, 1), "updatedAt": at(8, 1)}),
            ),
            seed(
                "transactions",
                transaction(
                    1,
                    json!({"amount": 42.1, "description": "Weekly market",
                        "counterparty": "Market", "counterpartyId": id(4, 1),
                        "tagIds": [id(3, 2), id(3, 1)], "sourceType": 3, "isReconciled": true,
                        "importJobId": id(18, 1), "importedRecordId": 1,
                        "importedAmount": 42.1, "importedOccurredOn": "2026-07-28",
                        "occurredOn": "2026-07-28", "createdAt": at(7, 28),
                        "updatedAt": at(7, 28)}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    2,
                    json!({"amount": 5000, "direction": 2, "categoryId": id(2, 3),
                        "description": "September salary", "counterparty": "Employer",
                        "counterpartyId": id(4, 2), "occurredOn": "2026-08-05"}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    3,
                    json!({"amount": 9.99, "description": "Entered twice",
                        "occurredOn": "2026-08-16", "isDeleted": true, "updatedAt": at(8, 17)}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    4,
                    json!({"amount": 30, "categoryId": id(2, 5), "description": "Cinema",
                        "occurredOn": "2026-08-18"}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    5,
                    json!({"amount": 200, "categoryId": id(2, 4), "occurredOn": "2026-08-29",
                        "isTransfer": true, "transferId": id(12, 1)}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    6,
                    json!({"amount": 200, "direction": 2, "financialAccountId": id(5, 2),
                        "categoryId": id(2, 4), "occurredOn": "2026-08-29",
                        "isTransfer": true, "transferId": id(12, 1)}),
                ),
            ),
            restored(
                "transactions",
                transaction(
                    7,
                    json!({"amount": 50, "categoryId": id(2, 4), "occurredOn": "2026-08-30",
                        "isTransfer": true, "transferId": id(12, 2), "isDeleted": true,
                        "updatedAt": at(9, 2)}),
                ),
                json!({"deletionCascadeId": cascade}),
            ),
            restored(
                "transactions",
                transaction(
                    8,
                    json!({"amount": 50, "direction": 2, "financialAccountId": id(5, 2),
                        "categoryId": id(2, 4), "occurredOn": "2026-08-30",
                        "isTransfer": true, "transferId": id(12, 2), "isDeleted": true,
                        "updatedAt": at(9, 2)}),
                ),
                json!({"deletionCascadeId": cascade}),
            ),
            seed(
                "transactions",
                transaction(
                    9,
                    json!({"amount": 150, "financialAccountId": null, "creditCardId": id(6, 1),
                        "description": "Phone", "occurredOn": "2026-08-20",
                        "installmentPlanId": id(13, 1), "installmentNumber": 1,
                        "statementId": id(7, 1), "isLateArriving": false}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    10,
                    json!({"amount": 150, "financialAccountId": null, "creditCardId": id(6, 1),
                        "description": "Phone", "occurredOn": "2026-09-20",
                        "installmentPlanId": id(13, 1), "installmentNumber": 2,
                        "statementId": null}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    11,
                    json!({"amount": 50, "financialAccountId": null, "creditCardId": id(6, 2),
                        "description": "Headphones", "occurredOn": "2026-08-21",
                        "installmentPlanId": id(13, 2), "installmentNumber": 1,
                        "statementId": id(7, 2), "isDeleted": true, "updatedAt": at(8, 22)}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    12,
                    json!({"amount": 50, "financialAccountId": null, "creditCardId": id(6, 2),
                        "description": "Headphones", "occurredOn": "2026-09-21",
                        "installmentPlanId": id(13, 2), "installmentNumber": 2,
                        "statementId": null, "isDeleted": true, "updatedAt": at(8, 22)}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    13,
                    json!({"amount": 1500, "description": "Rent", "occurredOn": "2026-09-01",
                        "recurringTransactionId": id(14, 1)}),
                ),
            ),
            seed(
                "transactions",
                transaction(
                    14,
                    json!({"amount": 51.23, "financialAccountId": null, "creditCardId": id(6, 1),
                        "currencyCode": "BRL", "description": "Book store",
                        "occurredOn": "2026-08-25", "originalAmount": 10,
                        "originalCurrencyCode": "USD", "appliedRate": 5.12345678,
                        "rateDate": "2026-08-24", "statementId": id(7, 1),
                        "isPossibleDuplicate": true, "isManuallyCorrected": true}),
                ),
            ),
            // The outbound leg of an account-to-investment transfer, restored: the movement it
            // funded is the transfer's kept-aside inbound side.
            restored(
                "transactions",
                transaction(
                    15,
                    json!({"amount": 1000, "categoryId": id(2, 4), "occurredOn": "2026-08-01",
                        "isTransfer": true, "transferId": id(12, 3),
                        "createdAt": at(8, 1), "updatedAt": at(8, 1)}),
                ),
                json!({"deletionCascadeId": null}),
            ),
            seed(
                "transfers",
                json!({"id": id(12, 1), "outboundTransactionId": id(11, 5),
                    "inboundTransactionId": id(11, 6), "originFinancialAccountId": id(5, 1),
                    "destinationFinancialAccountId": id(5, 2), "outboundAmount": 200,
                    "outboundCurrencyCode": "BRL", "inboundAmount": 200,
                    "inboundCurrencyCode": "BRL", "appliedRate": null, "rateDate": null,
                    "occurredOn": "2026-08-29", "isDeleted": false,
                    "createdAt": at(8, 29), "updatedAt": at(8, 29)}),
            ),
            restored(
                "transfers",
                json!({"id": id(12, 2), "outboundTransactionId": id(11, 7),
                    "inboundTransactionId": id(11, 8), "appliedRate": null, "rateDate": null,
                    "isDeleted": true, "createdAt": at(8, 30), "updatedAt": at(9, 2)}),
                json!({"deletionCascadeId": cascade, "inboundInvestmentMovementId": null}),
            ),
            restored(
                "transfers",
                json!({"id": id(12, 3), "outboundTransactionId": id(11, 15),
                    "inboundTransactionId": null, "appliedRate": null, "rateDate": null,
                    "isDeleted": false, "createdAt": at(8, 1), "updatedAt": at(8, 1)}),
                json!({"deletionCascadeId": null, "inboundInvestmentMovementId": id(9, 1)}),
            ),
            seed(
                "budgets",
                json!({"id": id(15, 1), "amount": 800, "currencyCode": "BRL",
                    "includeDescendants": true, "periodStart": "2026-09-01", "periodType": 1,
                    "categoryIds": [id(2, 2), id(2, 1)], "isDeleted": false,
                    "createdAt": at(9, 1), "updatedAt": at(9, 1)}),
            ),
            seed(
                "budgets",
                json!({"id": id(15, 2), "amount": 12000, "currencyCode": "BRL",
                    "includeDescendants": false, "periodStart": "2026-01-01", "periodType": 3,
                    "categoryIds": [id(2, 3)], "isDeleted": false,
                    "createdAt": at(9, 1), "updatedAt": at(9, 1)}),
            ),
            seed(
                "goals",
                json!({"id": id(16, 1), "name": "Trip", "currencyCode": "BRL",
                    "targetAmount": 10000, "targetDate": "2027-06-30",
                    "accountIds": [id(5, 2)], "investmentIds": [id(8, 1)], "isDeleted": false,
                    "createdAt": at(9, 1), "updatedAt": at(9, 1)}),
            ),
            seed(
                "goals",
                json!({"id": id(16, 2), "name": "Emergency", "currencyCode": "BRL",
                    "targetAmount": 20000, "targetDate": "2027-12-31",
                    "accountIds": [id(5, 2), id(5, 1)], "investmentIds": [], "isDeleted": false,
                    "createdAt": at(9, 1), "updatedAt": at(9, 1)}),
            ),
            seed(
                "attachments",
                json!({"id": id(19, 1), "transactionId": id(11, 1), "fileName": "receipt.pdf",
                    "contentType": "application/pdf", "sizeInBytes": 12,
                    "content": "JVBERi0xLjQgb25l", "isDeleted": false,
                    "createdAt": at(7, 28), "updatedAt": at(7, 28)}),
            ),
            seed(
                "attachments",
                json!({"id": id(19, 2), "transactionId": id(11, 1), "fileName": "receipt.pdf",
                    "contentType": "application/pdf", "sizeInBytes": 12,
                    "content": "JVBERi0xLjQgdHdv", "isDeleted": false,
                    "createdAt": at(7, 29), "updatedAt": at(7, 29)}),
            ),
            seed(
                "attachments",
                json!({"id": id(19, 3), "transactionId": id(11, 2), "fileName": "photo.png",
                    "contentType": "image/png", "sizeInBytes": 8, "content": "iVBORw0KGgo=",
                    "isDeleted": true, "createdAt": at(8, 5), "updatedAt": at(8, 6)}),
            ),
            restored(
                "attachments",
                json!({"id": id(19, 4), "transactionId": id(11, 14), "fileName": "scan.pdf",
                    "contentType": "application/pdf", "sizeInBytes": 2048, "isDeleted": false,
                    "createdAt": at(8, 25), "updatedAt": at(8, 25)}),
                json!({"deletionCascadeId": null, "storageKey": "attachments/api/scan"}),
            ),
            seed(
                "imported-records",
                json!({"id": id(22, 1), "number": 1, "importJobId": id(18, 1),
                    "rawPayload": "{\"amount\":\"42,10\",\"description\":\"Market\",\"token\":\"FIXTURE-TOKEN\"}",
                    "externalId": "excel-row-1", "outcome": 1, "rejectionReason": null,
                    "amount": 42.1, "occurredOn": "2026-07-28", "isDeleted": false,
                    "createdAt": at(7, 28), "updatedAt": at(7, 28)}),
            ),
            seed(
                "imported-records",
                json!({"id": id(22, 2), "number": 2, "importJobId": id(18, 1),
                    "rawPayload": "{\"amount\":\"42,10\",\"description\":\"Market\"}",
                    "externalId": "excel-row-2", "outcome": 2, "rejectionReason": null,
                    "amount": 42.1, "occurredOn": "2026-07-28", "isDeleted": false,
                    "createdAt": at(7, 28), "updatedAt": at(7, 28)}),
            ),
            seed(
                "imported-records",
                json!({"id": id(22, 3), "number": 3, "importJobId": id(18, 1),
                    "rawPayload": "{\"amount\":\"\",\"description\":\"Blank\"}",
                    "externalId": "excel-row-3", "outcome": 3,
                    "rejectionReason": "Amount is required.", "amount": null,
                    "occurredOn": null, "isDeleted": false,
                    "createdAt": at(7, 28), "updatedAt": at(7, 28)}),
            ),
            seed(
                "exchange-rates",
                json!({"id": id(23, 1), "baseCurrencyCode": "USD", "quoteCurrencyCode": "BRL",
                    "rate": 5.12345678, "rateDate": "2026-08-24", "source": 2,
                    "isDeleted": false, "createdAt": at(8, 24), "updatedAt": at(8, 24)}),
            ),
        ]
    }

    /// Stores the seed through a connection of the test's own, after the store has migrated the
    /// schema, and archives it with the core's builder.
    fn seeded_archive() -> Vec<u8> {
        let path = temp_database();
        let store = NativeStore::initialize(path.clone()).unwrap();
        let owner = id(1, 1);
        let export = id(24, 1);
        let connection = Connection::open(&path).unwrap();
        connection
            .execute(
                "INSERT INTO native_user_profile(public_id, display_name, display_currency, created_at, updated_at)
                 VALUES (?1, 'Core Fixture Owner', 'BRL', ?2, ?3)",
                params![owner, at(6, 12), at(6, 15)],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_local_account(public_id, user_id, name, secret_hash, created_at, updated_at)
                 VALUES (?1, ?2, 'Core Fixture Owner', '$argon2id$FIXTURE-SECRET-HASH', ?3, ?3)",
                params![id(21, 1), owner, at(6, 12)],
            )
            .unwrap();
        insert_seeds(&connection, &owner, records());
        let jobs = [
            (
                id(18, 1),
                "/api/imports/excel",
                3,
                100,
                json!({"targetType": 1, "targetId": id(5, 1), "createMissingCategories": false,
                    "periodStart": "2026-07-28", "periodEnd": "2026-07-28"}),
                at(7, 27),
                at(7, 28),
                None,
            ),
            (
                id(18, 2),
                "/api/imports/pdf",
                4,
                100,
                json!({"creditCardId": id(6, 1), "fileName": "invoice.pdf"}),
                at(8, 7),
                at(8, 7),
                Some("The PDF has no text layer; OCR is not supported."),
            ),
            (
                export.clone(),
                "/api/me/data-export",
                1,
                0,
                json!({"expiresAt": EXPIRES_AT}),
                "2026-09-10T11:59:00.0000000Z".to_owned(),
                "2026-09-10T11:59:00.0000000Z".to_owned(),
                None,
            ),
        ];
        for (job, kind, status, progress, request, created, updated, reason) in jobs {
            connection
                .execute(
                    "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                         request_json, created_at, updated_at, failure_reason)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)",
                    params![
                        job,
                        owner,
                        kind,
                        status,
                        progress,
                        request.to_string(),
                        created,
                        updated,
                        reason
                    ],
                )
                .unwrap();
        }
        connection
            .execute(
                "INSERT INTO native_audit_subject(user_id, subject_reference) VALUES (?1, ?2)",
                params![owner, id(20, 1)],
            )
            .unwrap();
        for (n, entity, operation) in [(1, id(11, 1), "Create"), (2, id(11, 3), "Delete")] {
            connection
                .execute(
                    "INSERT INTO native_audit_entry(public_id, subject_reference, entity_type,
                         entity_id, operation, outcome, occurred_at)
                     VALUES (?1, ?2, 'transactions', ?3, ?4, 'Succeeded', ?5)",
                    params![id(25, n), id(20, 1), entity, operation, at(8, n)],
                )
                .unwrap();
        }
        drop(connection);

        let owner = Uuid::parse_str(&owner).unwrap();
        let export = Uuid::parse_str(&export).unwrap();
        store
            .generate_personal_archive(owner, export, GENERATED_AT, EXPIRES_AT)
            .unwrap();
        let content = store
            .get_personal_archive(owner, export)
            .unwrap()
            .unwrap()
            .content
            .unwrap();
        drop(store);
        remove_database(&path);
        content
    }

    /// The seeds of [`records`] with these ids: what a smaller store's records name.
    fn records_with_ids(ids: &[String]) -> Vec<Seed> {
        records()
            .into_iter()
            .filter(|seed| ids.iter().any(|id| seed.body["id"] == id.as_str()))
            .collect()
    }

    /// Stores `seeds` as the owner's records, through the test's own connection.
    fn insert_seeds(connection: &Connection, owner: &str, seeds: Vec<Seed>) {
        for record in seeds {
            connection
                .execute(
                    "INSERT INTO native_offline_record(
                         public_id, user_id, resource, body_json, is_deleted, created_at, updated_at,
                         archive_extra_json)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)",
                    params![
                        record.body["id"].as_str().unwrap(),
                        owner,
                        record.resource,
                        record.body.to_string(),
                        record.body["isDeleted"].as_bool().unwrap(),
                        record.body["createdAt"].as_str().unwrap(),
                        record.body["updatedAt"].as_str().unwrap(),
                        record.extra.map(|extra| extra.to_string()),
                    ],
                )
                .unwrap();
        }
    }

    /// A store holding the owner's profile, `seeds` and a queued export job: the store, the
    /// owner and the job.
    fn small_store(seeds: Vec<Seed>) -> (PathBuf, NativeStore, Uuid, Uuid) {
        let path = temp_database();
        let store = NativeStore::initialize(path.clone()).unwrap();
        let owner = id(1, 1);
        let export = id(24, 1);
        let connection = Connection::open(&path).unwrap();
        connection
            .execute(
                "INSERT INTO native_user_profile(public_id, display_name, display_currency, created_at, updated_at)
                 VALUES (?1, 'Owner', 'BRL', ?2, ?2)",
                params![owner, at(6, 12)],
            )
            .unwrap();
        insert_seeds(&connection, &owner, seeds);
        connection
            .execute(
                "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                     request_json, created_at, updated_at)
                 VALUES (?1, ?2, '/api/me/data-export', 1, 0, ?3, ?4, ?4)",
                params![
                    export,
                    owner,
                    json!({"expiresAt": EXPIRES_AT}).to_string(),
                    at(9, 10)
                ],
            )
            .unwrap();
        let owner = Uuid::parse_str(&owner).unwrap();
        let export = Uuid::parse_str(&export).unwrap();
        (path, store, owner, export)
    }

    /// The archive `export` of `owner`, unpacked.
    fn archive_of(store: &NativeStore, owner: Uuid, export: Uuid) -> BTreeMap<String, Vec<u8>> {
        store
            .generate_personal_archive(owner, export, GENERATED_AT, EXPIRES_AT)
            .unwrap();
        let state = store.get_personal_archive(owner, export).unwrap().unwrap();
        assert_eq!(3, state.status, "{:?}", state.failure_reason);
        entries(&state.content.unwrap())
    }

    /// The record `publicId` of the archive's `part`.
    fn record_in(archive: &BTreeMap<String, Vec<u8>>, part: &str, public_id: &str) -> Value {
        json_of(archive, &format!("data/{part}.json"))["records"]
            .as_array()
            .unwrap()
            .iter()
            .find(|record| record["publicId"] == public_id)
            .unwrap_or_else(|| panic!("{part} has no {public_id}"))
            .clone()
    }

    fn named(n: u32, name: &str, deleted: bool) -> Value {
        json!({"id": id(2, n), "name": name, "parentId": null, "isDeleted": deleted,
            "createdAt": at(6, 12), "updatedAt": at(8, 17)})
    }

    #[test]
    fn given_restored_record_with_a_cascade_when_the_core_deletes_it_again_then_it_carries_its_own_id()
     {
        let cascade = id(90, 7);
        let kept = |name: &str| json!({"deletionCascadeId": cascade, "normalizedName": name});
        let (path, store, owner, export) = small_store(vec![
            restored("categories", named(1, "Groceries", true), kept("GROCERIES")),
            restored("categories", named(2, "Fuel", true), kept("FUEL")),
        ]);
        let first = Uuid::parse_str(&id(2, 1)).unwrap();
        let extra_of = |n: u32| -> Value {
            let connection = Connection::open(&path).unwrap();
            let json: String = connection
                .query_row(
                    "SELECT archive_extra_json FROM native_offline_record WHERE public_id = ?1",
                    [id(2, n)],
                    |row| row.get(0),
                )
                .unwrap();
            serde_json::from_str(&json).unwrap()
        };

        // Restored, then deleted again: through the lifecycle routes' store call...
        store
            .set_deleted(owner, "categories", first, false, false, &at(9, 3))
            .unwrap();
        assert_eq!(json!({"normalizedName": "GROCERIES"}), extra_of(1));
        store
            .set_deleted(owner, "categories", first, true, false, &at(9, 4))
            .unwrap();
        // ...and through a rewrite, as a cascade deletes the records it reaches.
        for deleted in [false, true] {
            store
                .write(owner, &at(9, 4), |records| {
                    records.rewrite("categories", &named(2, "Fuel", deleted))
                })
                .unwrap();
        }
        assert_eq!(json!({"normalizedName": "FUEL"}), extra_of(2));

        let archive = archive_of(&store, owner, export);
        for n in [1, 2] {
            let record = record_in(&archive, "categories", &id(2, n));
            assert_eq!(true, record["isDeleted"]);
            assert_eq!(id(2, n), record["deletionCascadeId"], "{record}");
        }
        drop(store);
        remove_database(&path);
    }

    #[test]
    fn given_record_with_a_bad_value_when_archived_then_the_job_fails_naming_record_and_field() {
        let mut tag = json!({"id": id(3, 1), "name": "Food", "isDeleted": false,
            "createdAt": at(6, 12), "updatedAt": at(6, 12)});
        tag["name"] = json!({"secret": "correct-horse-battery-staple"});
        let (path, store, owner, export) = small_store(vec![seed("tags", tag)]);

        store
            .generate_personal_archive(owner, export, GENERATED_AT, EXPIRES_AT)
            .unwrap();

        let state = store.get_personal_archive(owner, export).unwrap().unwrap();
        assert_eq!(4, state.status);
        assert_eq!(None, state.content);
        let reason = state.failure_reason.unwrap();
        assert!(reason.contains("tags"), "{reason}");
        assert!(reason.contains(&id(3, 1)), "{reason}");
        assert!(reason.contains("name"), "{reason}");
        assert!(!reason.contains("correct-horse"), "{reason}");
        drop(store);
        remove_database(&path);
    }

    #[test]
    fn given_restored_statement_with_totals_when_charges_change_then_archive_derives_them() {
        let statement = json!({"id": id(7, 1), "creditCardId": id(6, 1),
            "periodStart": "2026-08-11", "periodEnd": "2026-09-10", "closingDate": "2026-09-10",
            "dueDate": "2026-09-20", "previousBalance": 10, "paymentsReceived": 0,
            "foreignTaxTotal": 0, "otherEntries": 0, "status": 1,
            "settlementTransactionId": null, "isDeleted": false,
            "createdAt": at(8, 11), "updatedAt": at(8, 11)});
        let charge = |n: u32, amount: u32, deleted: bool| {
            json!({"id": id(11, n), "financialAccountId": null, "creditCardId": id(6, 1),
                "categoryId": id(2, 1), "direction": 1, "description": null,
                "counterparty": null, "counterpartyId": null, "tags": [], "sourceType": 1,
                "amount": amount, "currencyCode": "BRL", "occurredOn": "2026-08-20",
                "statementId": id(7, 1), "isDeleted": deleted,
                "createdAt": at(8, 20), "updatedAt": at(8, 20)})
        };
        let mut seeds = records_with_ids(&[id(2, 1), id(6, 1)]);
        seeds.extend([
            restored(
                "statements",
                statement,
                json!({"deletionCascadeId": null, "purchaseTotal": "999", "amountDue": "1009"}),
            ),
            seed("transactions", charge(1, 100, false)),
            seed("transactions", charge(2, 50, true)),
        ]);
        let (path, store, owner, export) = small_store(seeds);

        let archive = archive_of(&store, owner, export);

        let record = record_in(&archive, "credit-card-statements", &id(7, 1));
        assert_eq!("100", record["purchaseTotal"], "{record}");
        assert_eq!("110", record["amountDue"], "{record}");
        drop(store);
        remove_database(&path);
    }

    #[test]
    fn given_restored_import_job_when_archived_then_kept_aside_fields_are_written_back() {
        let (path, store, owner, export) = small_store(vec![]);
        let connection = Connection::open(&path).unwrap();
        connection
            .execute(
                "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                     request_json, created_at, updated_at, archive_extra_json)
                 VALUES (?1, ?2, '/api/imports/pluggy', 3, 100, '{}', ?3, ?3, ?4)",
                params![
                    id(18, 1),
                    owner.to_string(),
                    at(7, 27),
                    json!({"connectionId": null, "importedCount": 7, "duplicateCount": 1,
                        "rejectedCount": 2, "sourceType": "Pluggy"})
                    .to_string()
                ],
            )
            .unwrap();
        drop(connection);

        let archive = archive_of(&store, owner, export);

        let job = record_in(&archive, "import-jobs", &id(18, 1));
        assert_eq!(7, job["importedCount"], "{job}");
        assert_eq!(1, job["duplicateCount"], "{job}");
        assert_eq!(2, job["rejectedCount"], "{job}");
        assert_eq!("Pluggy", job["sourceType"], "{job}");
        drop(store);
        remove_database(&path);
    }

    /// Task 6 compares an archive the API wrote with the core's archive of its restore. The core
    /// derives statement totals from the charges, so they must agree with the API's stored ones
    /// for the API's fixture.
    #[test]
    fn given_api_fixture_when_statement_totals_derived_from_charges_then_they_equal_its_own() {
        let api = entries(&std::fs::read(API_FIXTURE).unwrap());
        let records = |part: &str| -> Vec<Value> {
            json_of(&api, &format!("data/{part}.json"))["records"]
                .as_array()
                .unwrap()
                .clone()
        };
        let charges: Vec<Value> = records("transactions")
            .iter()
            .map(|record| {
                archive_format::from_archive_record("transactions", record)
                    .unwrap()
                    .1
            })
            .filter(|body| body["isDeleted"] == false)
            .collect();
        let statements = records("credit-card-statements");
        assert!(!statements.is_empty());
        for statement in statements {
            let id = statement["publicId"].as_str().unwrap();
            let own: Vec<Value> = charges
                .iter()
                .filter(|charge| charge["statementId"] == id)
                .cloned()
                .collect();
            let number = |name: &str| {
                statement[name]
                    .as_str()
                    .unwrap()
                    .parse::<rust_decimal::Decimal>()
                    .unwrap()
            };
            let purchases = crate::statement::purchase_total(&own);
            let due = number("previousBalance") - number("paymentsReceived")
                + purchases
                + number("foreignTaxTotal")
                + number("otherEntries");
            assert_eq!(number("purchaseTotal"), purchases, "{statement}");
            assert_eq!(number("amountDue"), due, "{statement}");
        }
    }

    fn entries(content: &[u8]) -> BTreeMap<String, Vec<u8>> {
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

    fn json_of(entries: &BTreeMap<String, Vec<u8>>, name: &str) -> Value {
        serde_json::from_slice(
            entries
                .get(name)
                .unwrap_or_else(|| panic!("{name} missing")),
        )
        .unwrap()
    }

    /// Checks `value` against the parts of JSON Schema the API's schemas use: `type`, `format`
    /// (uuid, date, date-time), `pattern`, `enum`, `const`, `items`, `properties` and
    /// `additionalProperties: false`.
    fn violations(schema: &Value, value: &Value, at: &str) -> Vec<String> {
        let mut found = Vec::new();
        if let Some(expected) = schema.get("type") {
            let types: Vec<&str> = match expected {
                Value::String(name) => vec![name.as_str()],
                Value::Array(names) => names.iter().filter_map(Value::as_str).collect(),
                _ => vec![],
            };
            let matches = types.iter().any(|name| match *name {
                "string" => value.is_string(),
                "integer" => value.is_i64() || value.is_u64(),
                "number" => value.is_number(),
                "boolean" => value.is_boolean(),
                "null" => value.is_null(),
                "array" => value.is_array(),
                "object" => value.is_object(),
                _ => false,
            });
            if !matches {
                found.push(format!("{at}: {value} is not {expected}"));
                return found;
            }
        }
        if let Some(text) = value.as_str() {
            let valid = match schema.get("format").and_then(Value::as_str) {
                Some("uuid") => text.len() == 36 && Uuid::parse_str(text).is_ok(),
                Some("date") => chrono::NaiveDate::parse_from_str(text, "%Y-%m-%d").is_ok(),
                Some("date-time") => chrono::DateTime::parse_from_rfc3339(text).is_ok(),
                _ => true,
            };
            if !valid {
                found.push(format!("{at}: {text} is not a {}", schema["format"]));
            }
            if let Some(pattern) = schema.get("pattern").and_then(Value::as_str)
                && !regex::Regex::new(pattern).unwrap().is_match(text)
            {
                found.push(format!("{at}: {text} does not match {pattern}"));
            }
        }
        if let Some(allowed) = schema.get("enum").and_then(Value::as_array)
            && !value.is_null()
            && !allowed.contains(value)
        {
            found.push(format!("{at}: {value} is not one of {allowed:?}"));
        }
        if let Some(constant) = schema.get("const")
            && constant != value
        {
            found.push(format!("{at}: {value} is not {constant}"));
        }
        if let (Some(items), Some(array)) = (schema.get("items"), value.as_array()) {
            for (index, item) in array.iter().enumerate() {
                found.extend(violations(items, item, &format!("{at}[{index}]")));
            }
        }
        if let Some(object) = value.as_object() {
            let properties = schema.get("properties").and_then(Value::as_object);
            for (name, child) in object {
                match properties.and_then(|properties| properties.get(name)) {
                    Some(property) => {
                        found.extend(violations(property, child, &format!("{at}.{name}")))
                    }
                    None if schema["additionalProperties"] == false => {
                        found.push(format!("{at}: {name} is not declared"));
                    }
                    None => {}
                }
            }
        }
        found
    }

    #[test]
    fn given_seeded_core_when_archived_then_parts_and_fields_match_api_schemas() {
        let archive = entries(&seeded_archive());
        let api = entries(&std::fs::read(API_FIXTURE).unwrap());
        let manifest = json_of(&archive, "manifest.json");
        let api_manifest = json_of(&api, "manifest.json");

        let parts: Vec<&Value> = manifest["parts"].as_array().unwrap().iter().collect();
        let names = |parts: &[&Value]| -> Vec<String> {
            parts
                .iter()
                .map(|part| part["name"].as_str().unwrap().to_owned())
                .collect()
        };
        let api_parts: Vec<&Value> = api_manifest["parts"].as_array().unwrap().iter().collect();
        assert_eq!(
            names(&api_parts),
            names(&parts),
            "the API's parts, in its order"
        );
        assert_eq!(
            api_manifest.as_object().unwrap().keys().collect::<Vec<_>>(),
            manifest.as_object().unwrap().keys().collect::<Vec<_>>()
        );
        assert_eq!(1, manifest["schemaVersion"]);
        assert_eq!("fortuna-personal-data", manifest["archiveType"]);
        assert_eq!(json!([id(19, 4)]), manifest["missingAttachments"]);

        for part in parts {
            let name = part["name"].as_str().unwrap();
            let schema_path = part["schema"].as_str().unwrap();
            assert_eq!(format!("schemas/{name}.schema.json"), schema_path);
            assert_eq!(
                api[schema_path], archive[schema_path],
                "{name}: the API's schema"
            );
            let schema = json_of(&archive, schema_path);
            let data = json_of(&archive, part["path"].as_str().unwrap());
            let errors = violations(&schema, &data, name);
            assert!(errors.is_empty(), "{errors:#?}");

            let records = data["records"].as_array().unwrap();
            assert_eq!(part["count"], records.len(), "{name}");
            let expected: BTreeSet<&str> = schema["properties"]["records"]["items"]["properties"]
                .as_object()
                .unwrap()
                .keys()
                .map(String::as_str)
                .filter(|field| !SCHEMA_ONLY.contains(&(name, *field)))
                .collect();
            for record in records {
                let fields: BTreeSet<&str> = record
                    .as_object()
                    .unwrap()
                    .keys()
                    .map(String::as_str)
                    .collect();
                assert_eq!(expected, fields, "{name}: {record}");
            }
            let served = !matches!(
                name,
                "local-account"
                    | "connections"
                    | "connection-resources"
                    | "processing-consents"
                    | "profile"
                    | "export-history"
            );
            if served {
                assert!(records.len() >= 2, "{name} has fewer than two records");
            }
        }

        let transactions = json_of(&archive, "data/transactions.json");
        let deleted: Vec<&Value> = transactions["records"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|record| record["isDeleted"] == true)
            .collect();
        assert!(!deleted.is_empty());
        for record in deleted {
            assert!(record["deletionCascadeId"].is_string(), "{record}");
        }
        let to_investment = record_in(&archive, "transfers", &id(12, 3));
        assert_eq!(id(9, 1), to_investment["inboundInvestmentMovementId"]);
        assert_eq!(Value::Null, to_investment["inboundTransactionId"]);
        let text = archive
            .values()
            .map(|bytes| String::from_utf8_lossy(bytes).into_owned())
            .collect::<String>();
        assert!(!text.contains("FIXTURE-SECRET-HASH"));
        assert!(!text.contains("FIXTURE-TOKEN"));
        assert!(!text.contains("exchange-rates"));
    }

    #[test]
    fn given_seeded_core_when_archived_then_matches_committed_core_fixture() {
        let content = seeded_archive();
        if std::env::var("FORTUNA_WRITE_ARCHIVE_FIXTURES").as_deref() == Ok("1") {
            std::fs::write(CORE_FIXTURE, &content).unwrap();
        }
        let actual = entries(&content);
        let committed = entries(&std::fs::read(CORE_FIXTURE).unwrap());

        assert_eq!(
            committed.keys().collect::<Vec<_>>(),
            actual.keys().collect::<Vec<_>>()
        );
        for (name, bytes) in &committed {
            if name.ends_with(".json") {
                assert_eq!(json_of(&committed, name), json_of(&actual, name), "{name}");
            } else {
                assert_eq!(bytes, &actual[name], "{name}");
            }
        }
    }

    #[test]
    fn given_attachment_when_archived_then_path_has_no_hyphens() {
        let archive = entries(&seeded_archive());
        let manifest = json_of(&archive, "manifest.json");
        let attachments = json_of(&archive, "data/attachments.json");

        let paths: Vec<&str> = manifest["attachments"]
            .as_array()
            .unwrap()
            .iter()
            .map(|path| path.as_str().unwrap())
            .collect();
        assert_eq!(
            vec![
                "attachments/c0000019000040008000000000000001/receipt.pdf",
                "attachments/c0000019000040008000000000000002/receipt.pdf",
                "attachments/c0000019000040008000000000000003/photo.png",
            ],
            paths
        );
        for path in &paths {
            let folder = path.split('/').nth(1).unwrap();
            assert_eq!(32, folder.len(), "{path}");
            assert!(!folder.contains('-'), "{path}");
            assert!(archive.contains_key(*path), "{path} has no file");
        }
        assert_eq!(b"%PDF-1.4 one".as_slice(), archive[paths[0]].as_slice());
        assert_eq!(b"%PDF-1.4 two".as_slice(), archive[paths[1]].as_slice());
        for record in attachments["records"].as_array().unwrap() {
            let id = record["publicId"].as_str().unwrap();
            if id == id_of_missing() {
                assert_eq!(Value::Null, record["archivePath"]);
            } else {
                assert!(paths.contains(&record["archivePath"].as_str().unwrap()));
            }
        }
    }

    #[test]
    fn given_attachment_stored_under_an_upper_case_id_when_archived_then_its_file_is_kept() {
        let upper = id(19, 9).to_uppercase();
        let mut seeds = records_with_ids(&[id(2, 1), id(5, 1), id(11, 3)]);
        seeds.push(seed(
            "attachments",
            json!({"id": upper, "transactionId": id(11, 3), "fileName": "scan.pdf",
                "contentType": "application/pdf", "sizeInBytes": 3, "content": "JVBE",
                "isDeleted": false, "createdAt": at(7, 28), "updatedAt": at(7, 28)}),
        ));
        let (path, store, owner, export) = small_store(seeds);

        let archive = archive_of(&store, owner, export);

        let manifest = json_of(&archive, "manifest.json");
        assert_eq!(json!([]), manifest["missingAttachments"], "{manifest}");
        let file = format!("attachments/{}/scan.pdf", id(19, 9).replace('-', ""));
        assert_eq!(json!([file]), manifest["attachments"], "{manifest}");
        assert_eq!(b"%PD".as_slice(), archive[&file].as_slice());
        drop(store);
        remove_database(&path);
    }

    fn id_of_missing() -> String {
        id(19, 4)
    }
}
