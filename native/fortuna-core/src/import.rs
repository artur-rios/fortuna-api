//! Excel and PDF invoice imports and import jobs (UC-59 … UC-63), ported from the HTTP host's
//! import command validators and handlers, `ExcelWorkbookParser`, `ExcelImportJobHandler`,
//! `EfExcelImportStore`, `PdfInvoiceImportJobHandler`, `EfPdfInvoiceImportStore`,
//! `RetryImportJobCommandHandler` and the import-job queries (#200). The PDF parser is in
//! [`crate::invoice`].
//!
//! The file crosses the C ABI as base64 in the body's `content`, beside the form fields the
//! HTTP host binds. The job runs on a worker and keeps its file, so a failed job can be retried.
//! A job's counts and records are read from the imported records the job stored.

use std::collections::{HashMap, HashSet};
use std::ffi::c_int;
use std::io::Cursor;
use std::str::FromStr;

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use calamine::{Data, Reader, Xlsx};
use chrono::{Datelike, Duration, Months, NaiveDate, Utc};
use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use uuid::Uuid;

use super::capture::Role;
use super::invoice::{self, Invoice, Kind};
use super::operation::{
    OperationRequest, currency_minor_units, currency_supported, decimal_number, failure,
    query_value, route_uuid, value_decimal,
};
use super::persistence::{NativeStore, RecordTransaction, StoreError};
use super::search::fits_precision;
use super::statement::{self, BillingCycle};
use super::{
    Core, DataOutput, FORTUNA_STATUS_ACCEPTED, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_CONFLICT,
    FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_OK, INTERNAL_ERROR,
    serialize, wire_timestamp,
};

pub(crate) const EXCEL: &str = "/api/imports/excel";
pub(crate) const PDF: &str = "/api/imports/pdf";
pub(crate) const IMPORTED_RECORDS: &str = "imported-records";
const ACCOUNTS: &str = "accounts";
const CARDS: &str = "credit-cards";
const CATEGORIES: &str = "categories";
const TRANSACTIONS: &str = "transactions";
const PLANS: &str = "installment-plans";

/// `ExcelImportOptions.MaximumFileBytes`: `FORTUNA_EXCEL_IMPORT_MAX_BYTES`'s default.
const MAXIMUM_FILE_BYTES: usize = 10 * 1024 * 1024;
/// `FORTUNA_PDF_IMPORT_MAX_BYTES`'s default.
const MAXIMUM_PDF_BYTES: usize = 20 * 1024 * 1024;
const CATEGORY_NAME_MAXIMUM_LENGTH: usize = 200;
const EXTERNAL_ID_MAXIMUM_LENGTH: usize = 200;
const DESCRIPTION_MAXIMUM_LENGTH: usize = 500;
const FILE_NAME_MAXIMUM_LENGTH: usize = 300;

/// `TransactionSourceType`.
const SOURCE_EXCEL: i64 = 3;
const SOURCE_PDF: i64 = 4;
/// `ImportJobStatus`.
const PENDING: i64 = 1;
const RUNNING: i64 = 2;
const COMPLETED: i64 = 3;
const FAILED: i64 = 4;
/// `ImportedRecordOutcome`.
const IMPORTED: i64 = 1;
const DUPLICATE: i64 = 2;
const REJECTED: i64 = 3;

const ACCEPTED: &str = "Excel import queued successfully.";
const PROFILE_NOT_FOUND: &str = "The user profile was not found.";
const TARGET_ID_REQUIRED: &str = "TargetId is required.";
const TARGET_NOT_FOUND: &str = "The import target was not found.";
const TARGET_DELETED: &str = "The import target is deleted.";
const TARGET_UNAVAILABLE: &str = "The import target was deleted or removed while the import ran.";
const FILE_REQUIRED: &str = "A workbook file is required.";
const FILE_TOO_LARGE: &str = "The workbook exceeds the configured size limit.";
const FILE_NAME_TOO_LONG: &str = "The workbook file name cannot exceed 300 characters.";
const WORKBOOK_INVALID: &str = "The file is not a readable Excel workbook.";
const TARGET_TYPE_INVALID: &str = "TargetType must be 'account' or 'creditCard'.";
const DATE_COLUMN_REQUIRED: &str = "DateColumn is required.";
const AMOUNT_COLUMN_REQUIRED: &str = "AmountColumn is required.";
const DIRECTION_COLUMN_REQUIRED: &str = "DirectionColumn is required.";
const COLUMNS_MUST_BE_DISTINCT: &str = "Mapped columns must be distinct.";
const ROW_DATE_INVALID: &str = "The row date could not be parsed.";
const ROW_AMOUNT_INVALID: &str = "The row amount could not be parsed.";
const ROW_DIRECTION_INVALID: &str = "The row direction could not be parsed.";
const ROW_CATEGORY_TOO_LONG: &str = "The row category cannot exceed 200 characters.";

const PDF_ACCEPTED: &str = "PDF invoice import queued successfully.";
const CREDIT_CARD_ID_REQUIRED: &str = "CreditCardId is required.";
const CREDIT_CARD_NOT_FOUND: &str = "The target credit card was not found.";
const CREDIT_CARD_DELETED: &str = "The target credit card is deleted.";
const PDF_FILE_REQUIRED: &str = "A PDF invoice file is required.";
const PDF_FILE_TOO_LARGE: &str = "The PDF invoice exceeds the configured size limit.";
const PDF_FILE_NAME_TOO_LONG: &str = "The PDF invoice file name cannot exceed 300 characters.";
const CREDIT_CARD_UNAVAILABLE: &str =
    "The target credit card was deleted or removed while the import ran.";
const BILLING_CYCLE_INVALID: &str =
    "The invoice due date must fall after the end of its billing period.";
const SUMMARY_DOES_NOT_RECONCILE: &str =
    "The invoice summary does not reconcile with its previous balance, payments and charges.";
const LINE_AMOUNT_ZERO: &str = "The invoice contains a line with a zero amount.";

const JOB_NOT_FOUND: &str = "The import job was not found.";
const PROCESSING_FAILED: &str = "The import could not be processed.";
const JOB_RETRIEVED: &str = "Import job retrieved successfully.";
const JOBS_LISTED: &str = "Import jobs listed successfully.";
const RECORDS_LISTED: &str = "Import job records listed successfully.";
const RETRY_ACCEPTED: &str = "Import job retry queued successfully.";
const RETRY_REQUIRES_FAILED_JOB: &str = "Only a failed import job can be retried.";
const SOURCE_FILE_NOT_RETAINED: &str =
    "The source file is no longer retained. Upload the file again to create a new import job.";
const INVALID_PAGE_NUMBER: &str = "PageNumber must be greater than or equal to 1.";
const INVALID_PAGE_SIZE: &str = "PageSize must be greater than or equal to 1.";
const SOURCE_TYPE_INVALID: &str = "SourceType is invalid.";
const STATUS_INVALID: &str = "Status is invalid.";
const SORT_BY_UNSUPPORTED: &str = "SortBy is not supported.";
const DEFAULT_PAGE_SIZE: usize = 100;
const MAXIMUM_PAGE_SIZE: usize = 100;

/// `ExcelColumnMapping`, each name as the caller sent it.
#[derive(Clone, Default)]
struct Mapping {
    date: String,
    amount: String,
    direction: String,
    description: Option<String>,
    category: Option<String>,
    external_id: Option<String>,
}

impl Mapping {
    /// `MappedColumns`: the named columns, trimmed, in the mapping's order.
    fn columns(&self) -> Vec<String> {
        [
            Some(&self.date),
            Some(&self.amount),
            Some(&self.direction),
            self.description.as_ref(),
            self.category.as_ref(),
            self.external_id.as_ref(),
        ]
        .into_iter()
        .flatten()
        .filter(|column| !column.trim().is_empty())
        .map(|column| column.trim().to_owned())
        .collect()
    }

    fn to_json(&self) -> Value {
        json!({
            "dateColumn": self.date,
            "amountColumn": self.amount,
            "directionColumn": self.direction,
            "descriptionColumn": self.description,
            "categoryColumn": self.category,
            "externalIdColumn": self.external_id,
        })
    }

    fn from_json(value: &Value) -> Self {
        let text = |name: &str| {
            field(value, name)
                .and_then(Value::as_str)
                .map(str::to_owned)
        };
        Self {
            date: text("dateColumn").unwrap_or_default(),
            amount: text("amountColumn").unwrap_or_default(),
            direction: text("directionColumn").unwrap_or_default(),
            description: text("descriptionColumn"),
            category: text("categoryColumn"),
            external_id: text("externalIdColumn"),
        }
    }
}

/// `ExcelWorkbookRow`.
struct Row {
    raw_payload: String,
    occurred_on: Option<NaiveDate>,
    amount: Option<Decimal>,
    direction: Option<i64>,
    description: Option<String>,
    category: Option<String>,
    external_id: Option<String>,
    rejection: Option<&'static str>,
}

/// The file a request names: none, one that is not base64, or its bytes.
enum Upload {
    Missing,
    Unreadable,
    Bytes(Vec<u8>),
}

impl Upload {
    fn of(content: Option<String>) -> Self {
        match content {
            None => Self::Missing,
            Some(content) if content.is_empty() => Self::Missing,
            Some(content) => match STANDARD.decode(content.trim()) {
                Ok(bytes) if bytes.is_empty() => Self::Missing,
                Ok(bytes) => Self::Bytes(bytes),
                Err(_) => Self::Unreadable,
            },
        }
    }
}

/// Answers `POST /api/imports/excel`.
pub(crate) fn excel(
    core: &Core,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let body = super::operation::request_body(request);
    let text = |name: &str| {
        field(&body, name)
            .and_then(Value::as_str)
            .map(str::to_owned)
    };
    let target_id = text("targetId")
        .and_then(|id| Uuid::parse_str(id.trim()).ok())
        .unwrap_or_default();
    let target_type = match field(&body, "targetType") {
        Some(Value::Number(number)) => number.as_i64().filter(|kind| matches!(kind, 1 | 2)),
        Some(Value::String(kind)) => match kind.trim().to_ascii_lowercase().as_str() {
            "1" | "account" => Some(1),
            "2" | "creditcard" => Some(2),
            _ => None,
        },
        _ => None,
    };
    let file_name = text("fileName").unwrap_or_default();
    let upload = Upload::of(text("content"));
    let mapping = Mapping::from_json(&body);
    let create_missing = match field(&body, "createMissingCategories") {
        Some(Value::Bool(flag)) => *flag,
        Some(Value::String(flag)) => flag.trim().eq_ignore_ascii_case("true"),
        _ => false,
    };

    // `ImportExcelWorkbookCommandValidator`, every failing rule in its order.
    let mut errors = Vec::new();
    if target_id.is_nil() {
        errors.push(TARGET_ID_REQUIRED);
    }
    if target_type.is_none() {
        errors.push(TARGET_TYPE_INVALID);
    }
    match &upload {
        Upload::Missing => errors.push(FILE_REQUIRED),
        Upload::Bytes(bytes) if bytes.len() > MAXIMUM_FILE_BYTES => errors.push(FILE_TOO_LARGE),
        Upload::Bytes(bytes) if !bytes.starts_with(&[0x50, 0x4B, 0x03, 0x04]) => {
            errors.push(WORKBOOK_INVALID);
        }
        Upload::Unreadable => errors.push(WORKBOOK_INVALID),
        Upload::Bytes(_) => {}
    }
    if file_name.trim().chars().count() > FILE_NAME_MAXIMUM_LENGTH {
        errors.push(FILE_NAME_TOO_LONG);
    }
    if mapping.date.trim().is_empty() {
        errors.push(DATE_COLUMN_REQUIRED);
    }
    if mapping.amount.trim().is_empty() {
        errors.push(AMOUNT_COLUMN_REQUIRED);
    }
    if mapping.direction.trim().is_empty() {
        errors.push(DIRECTION_COLUMN_REQUIRED);
    }
    let columns = mapping.columns();
    let distinct: HashSet<String> = columns.iter().map(|column| upper(column)).collect();
    if distinct.len() != columns.len() {
        errors.push(COLUMNS_MUST_BE_DISTINCT);
    }
    let (Upload::Bytes(content), Some(target_type), true) =
        (upload, target_type, errors.is_empty())
    else {
        return refused(errors.into_iter().map(str::to_owned).collect());
    };

    // `ImportExcelWorkbookCommandHandler`: the workbook and its header first.
    if let Err(error) = read_header(&content, &mapping) {
        return refused(vec![error]);
    }
    match core.store.get_profile(user_id) {
        Ok(Some(_)) => {}
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, PROFILE_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
    let request = json!({
        "targetId": target_id,
        "targetType": target_type,
        "fileName": file_name.trim(),
        "mapping": mapping.to_json(),
        "createMissingCategories": create_missing,
    });
    let queued = core.store.write(user_id, timestamp, |records| {
        let resource = if target_type == 1 { ACCOUNTS } else { CARDS };
        match records.get(resource, target_id)? {
            None => return Ok(Err((FORTUNA_STATUS_NOT_FOUND, TARGET_NOT_FOUND))),
            Some(target) if is_deleted(&target) => {
                return Ok(Err((FORTUNA_STATUS_CONFLICT, TARGET_DELETED)));
            }
            Some(_) => {}
        }
        records
            .create_job_with_file(EXCEL, &request, &content)
            .map(Ok)
    });
    let job = match queued {
        Ok(Ok(job)) => job,
        Ok(Err((status, error))) => return failure(status, error),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    let Some(job_id) = uuid(&job["id"]) else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let store = core.store.clone();
    core.spawn_worker(move || process(&store, user_id, job_id));
    let output = DataOutput::success(json!({"importJobId": job_id, "status": PENDING}), ACCEPTED);
    (FORTUNA_STATUS_ACCEPTED, serialize(&output))
}

/// Answers `POST /api/imports/pdf`, as `ImportPdfInvoiceCommandValidator` and
/// `ImportPdfInvoiceCommandHandler` do: the invoice is read by the worker the job queues.
pub(crate) fn pdf(
    core: &Core,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let body = super::operation::request_body(request);
    let text = |name: &str| {
        field(&body, name)
            .and_then(Value::as_str)
            .map(str::to_owned)
    };
    let card_id = text("creditCardId")
        .and_then(|id| Uuid::parse_str(id.trim()).ok())
        .unwrap_or_default();
    let file_name = text("fileName").unwrap_or_default();
    let upload = Upload::of(text("content"));

    let mut errors = Vec::new();
    if card_id.is_nil() {
        errors.push(CREDIT_CARD_ID_REQUIRED);
    }
    match &upload {
        Upload::Missing => errors.push(PDF_FILE_REQUIRED),
        Upload::Bytes(bytes) if bytes.len() > MAXIMUM_PDF_BYTES => errors.push(PDF_FILE_TOO_LARGE),
        Upload::Bytes(bytes) if !bytes.starts_with(b"%PDF-") => errors.push(invoice::FILE_INVALID),
        Upload::Unreadable => errors.push(invoice::FILE_INVALID),
        Upload::Bytes(_) => {}
    }
    if file_name.trim().chars().count() > FILE_NAME_MAXIMUM_LENGTH {
        errors.push(PDF_FILE_NAME_TOO_LONG);
    }
    let (Upload::Bytes(content), true) = (upload, errors.is_empty()) else {
        return refused(errors.into_iter().map(str::to_owned).collect());
    };
    match core.store.get_profile(user_id) {
        Ok(Some(_)) => {}
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, PROFILE_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
    let request = json!({"creditCardId": card_id, "fileName": file_name.trim()});
    let queued = core.store.write(user_id, timestamp, |records| {
        match records.get(CARDS, card_id)? {
            None => return Ok(Err((FORTUNA_STATUS_NOT_FOUND, CREDIT_CARD_NOT_FOUND))),
            Some(card) if is_deleted(&card) => {
                return Ok(Err((FORTUNA_STATUS_CONFLICT, CREDIT_CARD_DELETED)));
            }
            Some(_) => {}
        }
        records
            .create_job_with_file(PDF, &request, &content)
            .map(Ok)
    });
    let job = match queued {
        Ok(Ok(job)) => job,
        Ok(Err((status, error))) => return failure(status, error),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    let Some(job_id) = uuid(&job["id"]) else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let store = core.store.clone();
    core.spawn_worker(move || process(&store, user_id, job_id));
    let output = DataOutput::success(
        json!({"importJobId": job_id, "status": PENDING}),
        PDF_ACCEPTED,
    );
    (FORTUNA_STATUS_ACCEPTED, serialize(&output))
}

/// Answers `POST /api/import-jobs/{id}/retry`: a failed import whose file is kept is queued
/// again, its earlier attempt having stored nothing.
pub(crate) fn retry(
    core: &Core,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    match core.store.get_profile(user_id) {
        Ok(Some(_)) => {}
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, PROFILE_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
    let Some(id) = route_uuid(request, "id") else {
        return failure(FORTUNA_STATUS_NOT_FOUND, JOB_NOT_FOUND);
    };
    let retried = core.store.write(user_id, timestamp, |records| {
        let Some(job) = records.job(id)?.filter(is_import) else {
            return Ok(None);
        };
        let outcome = if job["status"].as_i64() != Some(FAILED) {
            Err(RETRY_REQUIRES_FAILED_JOB)
        } else if records.job_file(id)?.is_none() {
            Err(SOURCE_FILE_NOT_RETAINED)
        } else {
            records.set_job_state(id, PENDING, 0, None)?;
            Ok(())
        };
        let job = records.job(id)?.ok_or(StoreError)?;
        let imported = records.records(IMPORTED_RECORDS, true)?;
        Ok(Some((outcome, job, imported)))
    });
    let (outcome, job, imported) = match retried {
        Ok(Some(retried)) => retried,
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, JOB_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    let summary = job_output(&job, &imported);
    let data = json!({
        "id": summary["id"],
        "sourceType": summary["sourceType"],
        "status": summary["status"],
        "periodStart": summary["periodStart"],
        "periodEnd": summary["periodEnd"],
        "importedCount": summary["importedCount"],
        "duplicateCount": summary["duplicateCount"],
        "rejectedCount": summary["rejectedCount"],
        "createdAt": summary["createdAt"],
        "updatedAt": summary["updatedAt"],
    });
    match outcome {
        Ok(()) => {
            let store = core.store.clone();
            core.spawn_worker(move || process(&store, user_id, id));
            (
                FORTUNA_STATUS_ACCEPTED,
                serialize(&DataOutput::success(data, RETRY_ACCEPTED)),
            )
        }
        Err(error) => {
            let mut output = DataOutput::<Value>::failure(error);
            output.data = Some(data);
            (FORTUNA_STATUS_CONFLICT, serialize(&output))
        }
    }
}

/// `ExcelImportJobHandler` and `PdfInvoiceImportJobHandler`: runs a pending or running import
/// job; a finished one is left alone.
pub(crate) fn process(store: &NativeStore, user_id: Uuid, job_id: Uuid) {
    let now = || wire_timestamp(Utc::now());
    let begun = store.write(user_id, &now(), |records| {
        let Some(job) = records.job(job_id)?.filter(is_import) else {
            return Ok(None);
        };
        match job["status"].as_i64() {
            Some(PENDING) => records.set_job_state(job_id, RUNNING, 0, None)?,
            Some(RUNNING) => {}
            _ => return Ok(None),
        }
        Ok(Some((job, records.job_file(job_id)?)))
    });
    let (job, content) = match begun {
        Ok(Some(begun)) => begun,
        Ok(None) => return,
        Err(_) => return fail(store, user_id, job_id, PROCESSING_FAILED),
    };
    let request = &job["request"];
    let Some(content) = content else {
        return fail(store, user_id, job_id, PROCESSING_FAILED);
    };
    match job["kind"].as_str() {
        Some(EXCEL) => process_workbook(store, user_id, job_id, request, &content),
        Some(PDF) => process_invoice(store, user_id, job_id, request, &content),
        _ => fail(store, user_id, job_id, PROCESSING_FAILED),
    }
}

fn process_workbook(
    store: &NativeStore,
    user_id: Uuid,
    job_id: Uuid,
    request: &Value,
    content: &[u8],
) {
    let now = || wire_timestamp(Utc::now());
    let mapping = Mapping::from_json(&request["mapping"]);
    let rows = match parse(content, &mapping) {
        Ok(rows) => rows,
        Err(error) => return fail(store, user_id, job_id, &error),
    };
    let applied = store.write(user_id, &now(), |records| {
        apply(records, job_id, request, &rows)
    });
    match applied {
        Ok(Applied::Completed | Applied::NotRunning) => {}
        Ok(Applied::TargetUnavailable) => fail(store, user_id, job_id, TARGET_UNAVAILABLE),
        // Nothing was kept: the rows' transaction rolled back.
        Err(_) => fail(store, user_id, job_id, PROCESSING_FAILED),
    }
}

fn process_invoice(
    store: &NativeStore,
    user_id: Uuid,
    job_id: Uuid,
    request: &Value,
    content: &[u8],
) {
    let invoice = match invoice::parse(content) {
        Ok(invoice) => invoice,
        Err(error) => return fail(store, user_id, job_id, &error),
    };
    let mut rejection = None;
    let applied = store.write(user_id, &wire_timestamp(Utc::now()), |records| {
        apply_invoice(records, job_id, request, &invoice, &mut rejection)
    });
    match (applied, rejection) {
        // A rejected invoice kept nothing: the transaction rolled back.
        (_, Some(reason)) => fail(store, user_id, job_id, &reason),
        (Ok(Applied::Completed | Applied::NotRunning), None) => {}
        (Ok(Applied::TargetUnavailable), None) => {
            fail(store, user_id, job_id, CREDIT_CARD_UNAVAILABLE);
        }
        (Err(_), None) => fail(store, user_id, job_id, PROCESSING_FAILED),
    }
}

fn fail(store: &NativeStore, user_id: Uuid, job_id: Uuid, reason: &str) {
    let _ = store.write(user_id, &wire_timestamp(Utc::now()), |records| {
        if let Some(job) = records.job(job_id)?
            && matches!(job["status"].as_i64(), Some(PENDING | RUNNING))
        {
            records.set_job_state(job_id, FAILED, 100, Some(reason))?;
        }
        Ok(())
    });
}

enum Applied {
    Completed,
    NotRunning,
    TargetUnavailable,
}

/// `EfExcelImportStore.ApplyAsync`: every row in one transaction, which an amount the store
/// cannot hold rolls back whole.
fn apply(
    records: &RecordTransaction<'_>,
    job_id: Uuid,
    request: &Value,
    rows: &[Row],
) -> Result<Applied, StoreError> {
    if records.job(job_id)?.and_then(|job| job["status"].as_i64()) != Some(RUNNING) {
        return Ok(Applied::NotRunning);
    }
    let target_id = uuid(&request["targetId"]).ok_or(StoreError)?;
    let on_card = request["targetType"].as_i64() == Some(2);
    let Some(target) = records
        .get(if on_card { CARDS } else { ACCOUNTS }, target_id)?
        .filter(|target| !is_deleted(target))
    else {
        return Ok(Applied::TargetUnavailable);
    };
    let create_missing = request["createMissingCategories"].as_bool() == Some(true);
    let (account, card) = if on_card {
        (Value::Null, json!(target_id))
    } else {
        (json!(target_id), Value::Null)
    };

    // What was stored before this import: the duplicate check reads only that, as the HTTP
    // host's query does not see the rows it has not saved yet.
    let earlier = records.records(TRANSACTIONS, false)?;
    let earlier_records = records.records(IMPORTED_RECORDS, true)?;
    let external_ids: HashMap<i64, Option<String>> = earlier_records
        .iter()
        .filter_map(|record| {
            Some((
                record["number"].as_i64()?,
                record["externalId"].as_str().map(str::to_owned),
            ))
        })
        .collect();
    let mut recorder = Recorder {
        records,
        job: job_id.to_string(),
        number: earlier_records
            .iter()
            .filter_map(|record| record["number"].as_i64())
            .max()
            .unwrap_or(0),
    };
    let mut categories: Vec<Value> = records.records(CATEGORIES, false)?;
    let mut signatures = HashSet::new();

    for row in rows {
        let stored_amount = row.amount.map(stored);
        let (Some(occurred_on), Some(amount), Some(direction), None) = (
            row.occurred_on,
            stored_amount.filter(|amount| *amount > Decimal::ZERO),
            row.direction,
            row.rejection,
        ) else {
            let reason = row.rejection.unwrap_or(if row.occurred_on.is_none() {
                ROW_DATE_INVALID
            } else if stored_amount.is_none_or(|amount| amount <= Decimal::ZERO) {
                ROW_AMOUNT_INVALID
            } else {
                ROW_DIRECTION_INVALID
            });
            let kept = stored_amount.filter(|amount| *amount > Decimal::ZERO);
            recorder.record(
                REJECTED,
                &row.raw_payload,
                row.occurred_on,
                kept,
                valid_external_id(row),
                Some(reason),
            )?;
            continue;
        };
        if create_missing
            && row.category.as_ref().is_some_and(|category| {
                category.trim().chars().count() > CATEGORY_NAME_MAXIMUM_LENGTH
            })
        {
            // A category that cannot be created rejects its row only (BR-27).
            recorder.record(
                REJECTED,
                &row.raw_payload,
                row.occurred_on,
                row.amount,
                valid_external_id(row),
                Some(ROW_CATEGORY_TOO_LONG),
            )?;
            continue;
        }
        if !fits_precision(amount) {
            // Beyond numeric(19,4): the HTTP host's database refuses the whole import.
            return Err(StoreError);
        }
        let external_id = valid_external_id(row);
        let signature = format!(
            "{occurred_on}|{amount}|{}",
            external_id.as_deref().unwrap_or_default()
        );
        let date = occurred_on.to_string();
        let duplicate = !signatures.insert(signature)
            || earlier.iter().any(|transaction| {
                transaction["occurredOn"].as_str() == Some(date.as_str())
                    && value_decimal(&transaction["amount"]) == Some(amount)
                    && transaction["financialAccountId"] == account
                    && transaction["creditCardId"] == card
                    && external_id.as_ref().is_none_or(|external_id| {
                        transaction["importedRecordId"]
                            .as_i64()
                            .and_then(|number| external_ids.get(&number))
                            .is_some_and(|stored| stored.as_ref() == Some(external_id))
                    })
            });
        if duplicate {
            recorder.record(
                DUPLICATE,
                &row.raw_payload,
                row.occurred_on,
                Some(amount),
                external_id,
                None,
            )?;
            continue;
        }
        let category = resolve_category(records, &mut categories, row, create_missing)?;
        let mut transaction = json!({
            "financialAccountId": account,
            "creditCardId": card,
            "categoryId": category,
            "currencyCode": target["currencyCode"],
            "direction": direction,
            "amount": decimal_number(amount),
            "occurredOn": date,
            "description": row.description.as_ref().map(|description| description.chars().take(DESCRIPTION_MAXIMUM_LENGTH).collect::<String>()),
            "counterparty": null,
            "counterpartyId": null,
            "tags": [],
            "sourceType": SOURCE_EXCEL,
            "isReconciled": true,
            "importJobId": recorder.job,
            "importedRecordId": recorder.number + 1,
            "importedAmount": decimal_number(amount),
            "importedOccurredOn": date,
        });
        if on_card {
            statement::assign(records, &mut transaction)?;
        }
        records.insert(Role::Id, TRANSACTIONS, transaction)?;
        recorder.record(
            IMPORTED,
            &row.raw_payload,
            row.occurred_on,
            Some(amount),
            external_id,
            None,
        )?;
    }
    records.set_job_state(job_id, COMPLETED, 100, None)?;
    Ok(Applied::Completed)
}

/// Stores a row's imported record, numbered in the order the owner's records were stored.
struct Recorder<'a, 'b> {
    records: &'a RecordTransaction<'b>,
    job: String,
    number: i64,
}

impl Recorder<'_, '_> {
    fn record(
        &mut self,
        outcome: i64,
        raw_payload: &str,
        occurred_on: Option<NaiveDate>,
        amount: Option<Decimal>,
        external_id: Option<String>,
        rejection: Option<&str>,
    ) -> Result<(), StoreError> {
        self.number += 1;
        self.records.insert(
            Role::Id,
            IMPORTED_RECORDS,
            json!({
                "number": self.number,
                "importJobId": self.job,
                "rawPayload": raw_payload,
                "externalId": external_id,
                "outcome": outcome,
                "rejectionReason": rejection,
                "amount": amount.map(decimal_number),
                "occurredOn": occurred_on.map(|on| on.to_string()),
            }),
        )?;
        Ok(())
    }
}

/// Fails the import with `reason`: the error rolls back what the import stored.
fn rejected(
    rejection: &mut Option<String>,
    reason: impl Into<String>,
) -> Result<Applied, StoreError> {
    *rejection = Some(reason.into());
    Err(StoreError)
}

/// `EfPdfInvoiceImportStore.ApplyAsync`: the invoice's lines on its card in one transaction,
/// on the statement of its period, which takes the invoice's summary and closes; a payment
/// settles the statement before it when the figures agree. A line already imported is a
/// duplicate. A reason to refuse the invoice is set in `rejection` and rolls everything back.
fn apply_invoice(
    records: &RecordTransaction<'_>,
    job_id: Uuid,
    request: &Value,
    invoice: &Invoice,
    rejection: &mut Option<String>,
) -> Result<Applied, StoreError> {
    let job = records.job(job_id)?.filter(is_import);
    if job.and_then(|job| job["status"].as_i64()) != Some(RUNNING) {
        return Ok(Applied::NotRunning);
    }
    let card = match uuid(&request["creditCardId"]) {
        Some(id) => records.get(CARDS, id)?.filter(|card| !is_deleted(card)),
        None => None,
    };
    let Some(card) = card else {
        return Ok(Applied::TargetUnavailable);
    };
    let card_id = uuid(&card["id"]).ok_or(StoreError)?;
    if !(invoice.period_start <= invoice.period_end && invoice.due_date > invoice.period_end) {
        return rejected(rejection, BILLING_CYCLE_INVALID);
    }
    if invoice
        .lines
        .iter()
        .any(|line| line.signed_amount.is_zero())
    {
        return rejected(rejection, LINE_AMOUNT_ZERO);
    }
    let category = uncategorized(records)?;
    let mut statements: Vec<Value> = records
        .records(statement::STATEMENTS, false)?
        .into_iter()
        .filter(|statement| uuid(&statement["creditCardId"]) == Some(card_id))
        .collect();
    statements.sort_by(|left, right| {
        left["periodStart"]
            .as_str()
            .cmp(&right["periodStart"].as_str())
    });
    let (start, end) = (
        invoice.period_start.to_string(),
        invoice.period_end.to_string(),
    );
    let existing = statements.iter().find(|statement| {
        statement["periodStart"].as_str() == Some(start.as_str())
            && statement["periodEnd"].as_str() == Some(end.as_str())
    });
    let intended = match existing {
        Some(statement) => statement.clone(),
        None => {
            let cycle = BillingCycle {
                period_start: invoice.period_start,
                period_end: invoice.period_end,
                due_date: invoice.due_date,
            };
            let created = statement::insert(records, card_id, cycle)?;
            statements.push(created.clone());
            created
        }
    };
    let intended_id = uuid(&intended["id"]).ok_or(StoreError)?;
    let late = intended["status"].as_i64() == Some(statement::SETTLED);
    let target = if late {
        next_open_statement(records, &card, &intended, &mut statements)?
    } else {
        intended_id
    };
    let number = |value: Decimal| Value::Number(decimal_number(value));
    if !late {
        // `CreditCardStatement.TryApplyImportedSummary`.
        let currency = card["currencyCode"]
            .as_str()
            .unwrap_or(crate::operation::DEFAULT_CURRENCY);
        let minor_unit = Decimal::new(1, currency_minor_units(currency));
        let calculated = invoice.previous_balance - invoice.payments_received
            + invoice.purchase_total
            + invoice.foreign_tax_total
            + invoice.other_entries;
        if (calculated - invoice.amount_due).abs() > minor_unit {
            return rejected(rejection, SUMMARY_DOES_NOT_RECONCILE);
        }
        records.update_with(statement::STATEMENTS, intended_id, |_| {
            json!({
                "previousBalance": number(invoice.previous_balance),
                "paymentsReceived": number(invoice.payments_received),
                "foreignTaxTotal": number(invoice.foreign_tax_total),
                "otherEntries": number(invoice.other_entries),
            })
        })?;
    }

    let earlier: Vec<Value> = records
        .records(TRANSACTIONS, false)?
        .into_iter()
        .filter(|transaction| uuid(&transaction["creditCardId"]) == Some(card_id))
        .collect();
    let earlier_records = records.records(IMPORTED_RECORDS, true)?;
    let external_ids: HashMap<i64, Option<String>> = earlier_records
        .iter()
        .filter_map(|record| {
            Some((
                record["number"].as_i64()?,
                record["externalId"].as_str().map(str::to_owned),
            ))
        })
        .collect();
    let mut recorder = Recorder {
        records,
        job: job_id.to_string(),
        number: external_ids.keys().copied().max().unwrap_or(0),
    };
    let mut signatures = HashSet::new();
    let mut payments: Vec<Value> = Vec::new();
    for line in &invoice.lines {
        let amount = line.signed_amount.abs();
        let external_id = external_id(invoice, line);
        let duplicate = !signatures.insert(external_id.clone())
            || earlier.iter().any(|transaction| {
                transaction["importedRecordId"]
                    .as_i64()
                    .and_then(|number| external_ids.get(&number))
                    .is_some_and(|stored| stored.as_deref() == Some(external_id.as_str()))
            });
        if duplicate {
            recorder.record(
                DUPLICATE,
                &line.raw_payload,
                Some(line.occurred_on),
                Some(amount),
                Some(external_id),
                None,
            )?;
            continue;
        }
        if !fits_precision(amount) {
            // Beyond numeric(19,4): the HTTP host's database refuses the whole import.
            return Err(StoreError);
        }
        let date = line.occurred_on.to_string();
        let direction = if line.signed_amount < Decimal::ZERO {
            2
        } else {
            1
        };
        let description = line.description.trim();
        let mut transaction = json!({
            "financialAccountId": null,
            "creditCardId": card_id,
            "categoryId": category,
            "currencyCode": card["currencyCode"],
            "direction": direction,
            "amount": number(amount),
            "occurredOn": date,
            "description": (!description.is_empty()).then(|| description.chars().take(DESCRIPTION_MAXIMUM_LENGTH).collect::<String>()),
            "counterparty": null,
            "counterpartyId": null,
            "tags": [],
            "sourceType": SOURCE_PDF,
            "isReconciled": true,
            "importJobId": recorder.job,
            "importedRecordId": recorder.number + 1,
            "importedAmount": number(amount),
            "importedOccurredOn": date,
        });
        if let (Some(original), Some(rate), Some(code)) = (
            line.original_amount,
            line.applied_rate,
            line.original_currency_code
                .as_deref()
                .filter(|code| !code.trim().is_empty()),
        ) {
            if !currency_supported(code) {
                return rejected(
                    rejection,
                    format!("The invoice contains an unsupported currency '{code}'."),
                );
            }
            transaction["originalAmount"] = number(original);
            transaction["originalCurrencyCode"] = json!(code);
            transaction["appliedRate"] = number(rate);
            transaction["rateDate"] = json!(date);
        }
        let payment = line.kind == Kind::Payment;
        if !payment {
            transaction["statementId"] = json!(target);
            transaction["isLateArriving"] = json!(late);
            if let (Some(number), Some(count), 1) =
                (line.installment_number, line.installment_count, direction)
            {
                assign_installment(records, &mut transaction, line, card_id, number, count)?;
            }
        }
        let stored = records.insert(Role::Id, TRANSACTIONS, transaction)?;
        recorder.record(
            IMPORTED,
            &line.raw_payload,
            Some(line.occurred_on),
            Some(amount),
            Some(external_id),
            None,
        )?;
        if payment {
            payments.push(stored);
        }
    }

    if !late && intended["status"].as_i64() == Some(statement::OPEN) {
        records.update_with(
            statement::STATEMENTS,
            intended_id,
            |_| json!({"status": statement::CLOSED}),
        )?;
    }
    settle_previous(
        records,
        &statements,
        &intended,
        invoice.payments_received,
        &payments,
    )?;
    let mut request = request.clone();
    request["periodStart"] = json!(start);
    request["periodEnd"] = json!(end);
    records.set_job_request(job_id, &request)?;
    records.set_job_state(job_id, COMPLETED, 100, None)?;
    Ok(Applied::Completed)
}

/// `ExternalId`: what identifies an invoice line across imports of the same invoice.
fn external_id(invoice: &Invoice, line: &invoice::Line) -> String {
    let source = [
        invoice.period_start.to_string(),
        invoice.period_end.to_string(),
        format!("{:04}", line.sequence),
        line.occurred_on.to_string(),
        line.masked_card_number.clone().unwrap_or_default(),
        invoice::upper(line.description.trim()),
        line.signed_amount.to_string(),
        line.kind.name().to_owned(),
    ]
    .join("|");
    let hash: String = Sha256::digest(source.as_bytes())
        .iter()
        .map(|byte| format!("{byte:02X}"))
        .collect();
    format!(
        "nubank:{}:{:04}:{}",
        invoice.period_end.format("%Y%m%d"),
        line.sequence,
        &hash[..32]
    )
}

/// `UncategorizedAsync`: the owner's live root `Uncategorized` category, created if missing.
fn uncategorized(records: &RecordTransaction<'_>) -> Result<Value, StoreError> {
    let existing = records
        .records(CATEGORIES, false)?
        .into_iter()
        .find(|category| {
            category["parentId"].is_null()
                && category["name"]
                    .as_str()
                    .is_some_and(|name| upper(name.trim()) == "UNCATEGORIZED")
        });
    match existing {
        Some(category) => Ok(category["id"].clone()),
        None => Ok(records.insert(
            Role::Category("UNCATEGORIZED"),
            CATEGORIES,
            json!({"name": "Uncategorized", "parentId": null}),
        )?["id"]
            .clone()),
    }
}

/// `NextOpenStatement`: the first open statement after `settled`, else a new one for the
/// card's first cycle after it that has none.
fn next_open_statement(
    records: &RecordTransaction<'_>,
    card: &Value,
    settled: &Value,
    statements: &mut Vec<Value>,
) -> Result<Uuid, StoreError> {
    let settled_end = settled["periodEnd"].as_str().unwrap_or_default();
    let open = statements
        .iter()
        .filter(|statement| {
            statement["periodStart"].as_str() > Some(settled_end)
                && statement["status"].as_i64() == Some(statement::OPEN)
        })
        .min_by(|left, right| {
            left["periodStart"]
                .as_str()
                .cmp(&right["periodStart"].as_str())
        });
    if let Some(open) = open {
        return uuid(&open["id"]).ok_or(StoreError);
    }
    let (closing_day, due_day) = statement::cycle_days(card).ok_or(StoreError)?;
    let after = NaiveDate::from_str(settled_end)
        .ok()
        .and_then(|end| end.succ_opt())
        .ok_or(StoreError)?;
    let mut cycle = BillingCycle::containing(after, closing_day, due_day).ok_or(StoreError)?;
    let taken = |cycle: &BillingCycle, statements: &[Value]| {
        let (start, end) = (cycle.period_start.to_string(), cycle.period_end.to_string());
        statements.iter().any(|statement| {
            statement["periodStart"].as_str() == Some(start.as_str())
                && statement["periodEnd"].as_str() == Some(end.as_str())
        })
    };
    while taken(&cycle, statements) {
        cycle = cycle.next(closing_day, due_day).ok_or(StoreError)?;
    }
    let card_id = uuid(&card["id"]).ok_or(StoreError)?;
    let created = statement::insert(records, card_id, cycle)?;
    let id = uuid(&created["id"]).ok_or(StoreError)?;
    statements.push(created);
    Ok(id)
}

/// `AssignInstallmentAsync`: the installment joins the card's plan of as many installments
/// whose other installments carry its description, bought nearest the date the line implies;
/// else it starts a plan of its own.
fn assign_installment(
    records: &RecordTransaction<'_>,
    transaction: &mut Value,
    line: &invoice::Line,
    card_id: Uuid,
    number: i16,
    count: i16,
) -> Result<(), StoreError> {
    let months = u32::try_from(number - 1).map_err(|_| StoreError)?;
    let purchased_on = line
        .occurred_on
        .checked_sub_months(Months::new(months))
        .ok_or(StoreError)?;
    let normalized = |description: Option<&str>| {
        description.map_or_else(String::new, |description| upper(description.trim()))
    };
    let wanted = normalized(Some(&line.description));
    let installments = records.records(TRANSACTIONS, true)?;
    let of_plan = |plan: &Value| {
        installments
            .iter()
            .filter(|installment| installment["installmentPlanId"] == plan["id"])
            .collect::<Vec<_>>()
    };
    let mut candidates: Vec<(i64, Value)> = records
        .records(PLANS, false)?
        .into_iter()
        .filter(|plan| {
            uuid(&plan["creditCardId"]) == Some(card_id)
                && plan["installmentCount"].as_i64() == Some(i64::from(count))
                && of_plan(plan).iter().all(|installment| {
                    installment["installmentNumber"].as_i64() != Some(i64::from(number))
                })
        })
        .map(|plan| {
            let distance = plan["purchasedOn"]
                .as_str()
                .and_then(|on| NaiveDate::from_str(on).ok())
                .map_or(i64::MAX, |on| (on - purchased_on).num_days().abs());
            (distance, plan)
        })
        .collect();
    candidates.sort_by_key(|(distance, _)| *distance);
    let found = candidates.into_iter().map(|(_, plan)| plan).find(|plan| {
        of_plan(plan)
            .iter()
            .any(|installment| normalized(installment["description"].as_str()) == wanted)
    });
    let plan_id = match found {
        Some(plan) => plan["id"].clone(),
        None => {
            let amount = value_decimal(&transaction["amount"]).ok_or(StoreError)?;
            records.insert(
                Role::Id,
                PLANS,
                json!({
                    "creditCardId": card_id,
                    "totalAmount": decimal_number(amount * Decimal::from(count)),
                    "installmentCount": count,
                    "purchasedOn": purchased_on.to_string(),
                }),
            )?["id"]
                .clone()
        }
    };
    transaction["installmentPlanId"] = plan_id;
    transaction["installmentNumber"] = json!(number);
    Ok(())
}

/// `SettlePreviousStatement`: the invoice's payments settle the closed statement before it when
/// they add up to the payments the invoice reports and to what that statement left due.
fn settle_previous(
    records: &RecordTransaction<'_>,
    statements: &[Value],
    current: &Value,
    payments_received: Decimal,
    payments: &[Value],
) -> Result<(), StoreError> {
    let Some(last) = payments.last() else {
        return Ok(());
    };
    if payments_received <= Decimal::ZERO {
        return Ok(());
    }
    let tolerance = Decimal::new(1, 2);
    let start = current["periodStart"].as_str();
    let previous = statements
        .iter()
        .filter(|statement| {
            statement["periodEnd"].as_str() < start
                && statement["status"].as_i64() == Some(statement::CLOSED)
        })
        .max_by(|left, right| left["periodEnd"].as_str().cmp(&right["periodEnd"].as_str()));
    let Some(previous) = previous else {
        return Ok(());
    };
    let paid: Decimal = payments
        .iter()
        .filter_map(|payment| value_decimal(&payment["amount"]))
        .sum();
    let due = statement::amount_due(records, previous)?;
    if (paid - payments_received).abs() <= tolerance && (due - payments_received).abs() <= tolerance
    {
        let id = uuid(&previous["id"]).ok_or(StoreError)?;
        records.update_with(
            statement::STATEMENTS,
            id,
            |_| json!({"status": statement::SETTLED, "settlementTransactionId": last["id"]}),
        )?;
    }
    Ok(())
}

/// `ResolveCategoryAsync`: the requested root category when it exists, else the one the import
/// creates or the default `Uncategorized`.
fn resolve_category(
    records: &RecordTransaction<'_>,
    categories: &mut Vec<Value>,
    row: &Row,
    create_missing: bool,
) -> Result<Value, StoreError> {
    let requested = row
        .category
        .as_deref()
        .map(str::trim)
        .filter(|name| !name.is_empty());
    let find = |categories: &[Value], name: &str| {
        let wanted = upper(name.trim());
        categories
            .iter()
            .find(|category| {
                category["parentId"].is_null()
                    && !is_deleted(category)
                    && category["name"].as_str().map(|name| upper(name.trim()))
                        == Some(wanted.clone())
            })
            .map(|category| category["id"].clone())
    };
    if let Some(found) = requested.and_then(|name| find(categories, name)) {
        return Ok(found);
    }
    let name = match requested {
        Some(name) if create_missing => name,
        _ => "Uncategorized",
    };
    if let Some(found) = find(categories, name) {
        return Ok(found);
    }
    let created = records.insert(
        Role::Category(&upper(name.trim())),
        CATEGORIES,
        json!({"name": name, "parentId": null}),
    )?;
    let id = created["id"].clone();
    categories.push(created);
    Ok(id)
}

/// `StoredAmount`: amounts are kept at four decimal places, half away from zero.
fn stored(amount: Decimal) -> Decimal {
    amount.round_dp_with_strategy(4, RoundingStrategy::MidpointAwayFromZero)
}

/// `ValidExternalId`.
fn valid_external_id(row: &Row) -> Option<String> {
    row.external_id
        .as_deref()
        .map(str::trim)
        .filter(|id| !id.is_empty() && id.chars().count() <= EXTERNAL_ID_MAXIMUM_LENGTH)
        .map(str::to_owned)
}

// ---- The workbook ----------------------------------------------------------------------------

/// The first worksheet's used cells, by absolute (row, column).
struct Sheet {
    cells: Vec<Vec<Data>>,
    start: (usize, usize),
}

impl Sheet {
    fn cell(&self, row: usize, column: usize) -> &Data {
        static EMPTY: Data = Data::Empty;
        row.checked_sub(self.start.0)
            .zip(column.checked_sub(self.start.1))
            .and_then(|(row, column)| self.cells.get(row)?.get(column))
            .unwrap_or(&EMPTY)
    }

    fn rows(&self) -> std::ops::Range<usize> {
        self.start.0..self.start.0 + self.cells.len()
    }

    fn row_used(&self, row: usize) -> bool {
        row.checked_sub(self.start.0)
            .and_then(|row| self.cells.get(row))
            .is_some_and(|cells| cells.iter().any(|cell| !is_empty(cell)))
    }
}

fn open(content: &[u8]) -> Result<Sheet, String> {
    let mut workbook =
        Xlsx::new(Cursor::new(content.to_vec())).map_err(|_| WORKBOOK_INVALID.to_owned())?;
    let range = match workbook.worksheet_range_at(0) {
        Some(Ok(range)) => range,
        _ => return Err(WORKBOOK_INVALID.to_owned()),
    };
    let Some((row, column)) = range.start() else {
        return Ok(Sheet {
            cells: Vec::new(),
            start: (0, 0),
        });
    };
    Ok(Sheet {
        cells: range.rows().map(<[Data]>::to_vec).collect(),
        start: (row as usize, column as usize),
    })
}

/// `ReadHeader`: the first used row names the columns, each once; the mapped ones must be there.
fn header(sheet: &Sheet, mapping: &Mapping) -> Result<(usize, Vec<(String, usize)>), String> {
    let Some(row) = sheet.rows().find(|row| sheet.row_used(*row)) else {
        return Err(WORKBOOK_INVALID.to_owned());
    };
    let mut columns: Vec<(String, usize)> = Vec::new();
    let width = sheet.cells.first().map_or(0, Vec::len);
    for column in sheet.start.1..sheet.start.1 + width {
        let cell = sheet.cell(row, column);
        if is_empty(cell) {
            continue;
        }
        let name = text(cell).trim().to_owned();
        if name.is_empty()
            || columns
                .iter()
                .any(|(known, _)| upper(known) == upper(&name))
        {
            return Err(WORKBOOK_INVALID.to_owned());
        }
        columns.push((name, column));
    }
    if let Some(missing) = mapping
        .columns()
        .into_iter()
        .find(|column| !columns.iter().any(|(name, _)| upper(name) == upper(column)))
    {
        return Err(format!(
            "The mapped column '{missing}' was not found in the workbook."
        ));
    }
    Ok((row, columns))
}

/// `ExcelWorkbookParser.Validate`.
fn read_header(content: &[u8], mapping: &Mapping) -> Result<(), String> {
    header(&open(content)?, mapping).map(|_| ())
}

/// `ExcelWorkbookParser.Parse`: every used row below the header with a cell under one of its
/// columns, read as the parser reads it.
fn parse(content: &[u8], mapping: &Mapping) -> Result<Vec<Row>, String> {
    let sheet = open(content)?;
    let (header_row, columns) = header(&sheet, mapping)?;
    let column_of = |name: &str| {
        columns
            .iter()
            .find(|(known, _)| upper(known) == upper(name.trim()))
            .map(|(_, column)| *column)
    };
    let optional = |row: usize, name: &Option<String>| {
        name.as_deref()
            .filter(|name| !name.trim().is_empty())
            .and_then(column_of)
            .map(|column| text(sheet.cell(row, column)).trim().to_owned())
            .filter(|value| !value.is_empty())
    };
    let mut rows = Vec::new();
    for row in sheet
        .rows()
        .filter(|row| *row > header_row && sheet.row_used(*row))
    {
        if columns
            .iter()
            .all(|(_, column)| is_empty(sheet.cell(row, *column)))
        {
            continue;
        }
        let raw: Vec<(String, String)> = columns
            .iter()
            .map(|(name, column)| (name.clone(), text(sheet.cell(row, *column))))
            .collect();
        let cell_of = |name: &str| sheet.cell(row, column_of(name).unwrap_or(usize::MAX));
        let occurred_on = date(cell_of(&mapping.date));
        let amount = amount(cell_of(&mapping.amount));
        let direction = direction(cell_of(&mapping.direction));
        let rejection = if occurred_on.is_none() {
            Some(ROW_DATE_INVALID)
        } else if amount.is_none_or(|amount| amount <= Decimal::ZERO) {
            Some(ROW_AMOUNT_INVALID)
        } else if direction.is_none() {
            Some(ROW_DIRECTION_INVALID)
        } else {
            None
        };
        rows.push(Row {
            raw_payload: json_object(&raw),
            occurred_on,
            amount: amount.filter(|amount| *amount > Decimal::ZERO),
            direction,
            description: optional(row, &mapping.description),
            category: optional(row, &mapping.category),
            external_id: optional(row, &mapping.external_id),
            rejection,
        });
    }
    Ok(rows)
}

fn is_empty(cell: &Data) -> bool {
    match cell {
        Data::Empty => true,
        Data::String(text) => text.is_empty(),
        _ => false,
    }
}

/// `GetFormattedString(CultureInfo.InvariantCulture)`: dates in ClosedXML's default formats.
fn text(cell: &Data) -> String {
    match cell {
        Data::Empty => String::new(),
        Data::String(text) | Data::DateTimeIso(text) | Data::DurationIso(text) => text.clone(),
        Data::Int(value) => value.to_string(),
        Data::Float(value) => number_text(*value),
        Data::Bool(flag) => if *flag { "TRUE" } else { "FALSE" }.to_owned(),
        Data::Error(error) => error.to_string(),
        Data::DateTime(value) => match value.as_datetime() {
            Some(at) if at.time() == chrono::NaiveTime::MIN => {
                format!("{}/{}/{}", at.month(), at.day(), at.year())
            }
            Some(at) => format!(
                "{}/{}/{} {}",
                at.month(),
                at.day(),
                at.year(),
                at.format("%-H:%M")
            ),
            None => number_text(value.as_f64()),
        },
    }
}

/// A double as .NET writes it: the shortest round-trip form, in exponent notation from 1E+15
/// and below 1E-04.
fn number_text(value: f64) -> String {
    let magnitude = value.abs();
    if value != 0.0 && !(1e-4..1e15).contains(&magnitude) {
        let formatted = format!("{value:E}");
        let (mantissa, exponent) = formatted.split_once('E').unwrap_or((&formatted, "0"));
        let exponent: i32 = exponent.parse().unwrap_or(0);
        let sign = if exponent < 0 { '-' } else { '+' };
        return format!("{mantissa}E{sign}{:02}", exponent.abs());
    }
    format!("{value}")
}

/// `Date`: a date cell or a serial number, else the text, the pt-BR way first when it has a
/// slash.
fn date(cell: &Data) -> Option<NaiveDate> {
    match cell {
        Data::DateTime(value) => return value.as_datetime().map(|at| at.date()),
        Data::Float(serial) => return serial_date(*serial),
        Data::Int(serial) => return serial_date(*serial as f64),
        _ => {}
    }
    let text = text(cell);
    let text = text.trim();
    let first = if text.contains('/') {
        Culture::Brazil
    } else {
        Culture::Invariant
    };
    parse_date(text, first).or_else(|| parse_date(text, Culture::Invariant))
}

/// An Excel serial day as ClosedXML reads it, 1900's phantom leap day included.
fn serial_date(serial: f64) -> Option<NaiveDate> {
    if !(-657_435.0..2_958_466.0).contains(&serial) {
        return None;
    }
    let days = serial.floor() as i64;
    let epoch = if days < 61 {
        NaiveDate::from_ymd_opt(1899, 12, 31)
    } else {
        NaiveDate::from_ymd_opt(1899, 12, 30)
    }?;
    epoch.checked_add_signed(Duration::days(days))
}

#[derive(Clone, Copy, PartialEq)]
enum Culture {
    Brazil,
    Invariant,
}

const ENGLISH_MONTHS: [&str; 12] = [
    "january",
    "february",
    "march",
    "april",
    "may",
    "june",
    "july",
    "august",
    "september",
    "october",
    "november",
    "december",
];
const PORTUGUESE_MONTHS: [&str; 12] = [
    "janeiro",
    "fevereiro",
    "março",
    "abril",
    "maio",
    "junho",
    "julho",
    "agosto",
    "setembro",
    "outubro",
    "novembro",
    "dezembro",
];

/// `DateOnly.TryParse` in pt-BR or the invariant culture, for the forms a bank's workbook uses:
/// numeric dates (day first in pt-BR, month first in the invariant culture, the year first in
/// both), and dates with a month's name or its three-letter abbreviation. A time is accepted
/// only at midnight.
fn parse_date(text: &str, culture: Culture) -> Option<NaiveDate> {
    let text = text
        .strip_suffix("T00:00:00")
        .or_else(|| text.strip_suffix(" 00:00:00"))
        .or_else(|| text.strip_suffix(" 00:00"))
        .unwrap_or(text);
    let tokens: Vec<&str> = text
        .split(['/', '-', '.', ' ', ','])
        .filter(|token| !token.is_empty())
        .collect();
    let numeric = |token: &str| token.chars().all(|character| character.is_ascii_digit());
    let month_named = |token: &str| {
        let lower = token.to_lowercase();
        let months = match culture {
            Culture::Brazil => &PORTUGUESE_MONTHS,
            Culture::Invariant => &ENGLISH_MONTHS,
        };
        months
            .iter()
            .position(|month| {
                *month == lower || (lower.chars().count() == 3 && month.starts_with(&lower))
            })
            .map(|index| index as u32 + 1)
    };
    let year = |token: &str| -> Option<i32> {
        let value: i32 = token.parse().ok()?;
        Some(match token.len() {
            1 | 2 if value <= 49 => 2000 + value,
            1 | 2 => 1900 + value,
            _ => value,
        })
    };
    let number = |token: &str| token.parse::<u32>().ok();
    let this_year = Utc::now().year();
    let (year, month, day) = match tokens.as_slice() {
        [first, second, third] if tokens.iter().all(|token| numeric(token)) => {
            if first.len() == 4 {
                (year(first)?, number(second)?, number(third)?)
            } else if culture == Culture::Brazil {
                (year(third)?, number(second)?, number(first)?)
            } else {
                (year(third)?, number(first)?, number(second)?)
            }
        }
        [first, second] if tokens.iter().all(|token| numeric(token)) => {
            if culture == Culture::Brazil {
                (this_year, number(second)?, number(first)?)
            } else {
                (this_year, number(first)?, number(second)?)
            }
        }
        [first, second, third] if numeric(first) && numeric(third) => {
            (year(third)?, month_named(second)?, number(first)?)
        }
        [first, second, third] if numeric(second) && numeric(third) => {
            (year(third)?, month_named(first)?, number(second)?)
        }
        [first, second] if numeric(second) && second.len() == 4 => {
            (year(second)?, month_named(first)?, 1)
        }
        _ => return None,
    };
    NaiveDate::from_ymd_opt(year, month, day)
}

/// `Amount`: a number cell's value; otherwise its text, the pt-BR way first when it has a comma.
fn amount(cell: &Data) -> Option<Decimal> {
    match cell {
        Data::Float(value) => return Decimal::from_str(&format!("{value}")).ok(),
        Data::Int(value) => return Some(Decimal::from(*value)),
        _ => {}
    }
    let text = text(cell);
    let text = text.trim();
    if text.contains(',') {
        parse_number(text, '.', ',').or_else(|| parse_number(text, ',', '.'))
    } else {
        parse_number(text, ',', '.')
    }
}

/// `decimal.TryParse` with `NumberStyles.Number`: surrounding white space, a leading or trailing
/// sign, group separators among the integral digits and one decimal separator.
pub(crate) fn parse_number(text: &str, group: char, decimal: char) -> Option<Decimal> {
    let mut body = text.trim();
    let mut negative = false;
    if let Some(rest) = body.strip_prefix('-') {
        negative = true;
        body = rest;
    } else if let Some(rest) = body.strip_prefix('+') {
        body = rest;
    } else if let Some(rest) = body.strip_suffix('-') {
        negative = true;
        body = rest;
    } else if let Some(rest) = body.strip_suffix('+') {
        body = rest;
    }
    let (integral, fraction) = match body.split_once(decimal) {
        Some((integral, fraction)) => (integral, Some(fraction)),
        None => (body, None),
    };
    let integral_valid = integral.is_empty()
        || (integral.starts_with(|character: char| character.is_ascii_digit())
            && integral
                .chars()
                .all(|character| character.is_ascii_digit() || character == group));
    let fraction_valid = fraction
        .is_none_or(|fraction| fraction.chars().all(|character| character.is_ascii_digit()));
    let digits: String = integral
        .chars()
        .filter(|character| *character != group)
        .collect();
    let fraction = fraction.unwrap_or_default();
    if !integral_valid || !fraction_valid || digits.len() + fraction.len() == 0 {
        return None;
    }
    let value = Decimal::from_str(&format!(
        "{}{}{}{}",
        if negative { "-" } else { "" },
        if digits.is_empty() { "0" } else { &digits },
        if fraction.is_empty() { "" } else { "." },
        fraction
    ))
    .ok()?;
    Some(value)
}

/// `Direction`.
fn direction(cell: &Data) -> Option<i64> {
    match text(cell).trim().to_uppercase().as_str() {
        "EXPENSE" | "DEBIT" | "OUTFLOW" | "SAÍDA" | "SAIDA" | "1" => Some(1),
        "EARNING" | "INCOME" | "CREDIT" | "INFLOW" | "ENTRADA" | "2" => Some(2),
        _ => None,
    }
}

/// A row's cells as `JsonSerializer.Serialize` writes a dictionary, with the default encoder's
/// escaping of HTML-sensitive and non-ASCII characters.
fn json_object(pairs: &[(String, String)]) -> String {
    let fields: Vec<String> = pairs
        .iter()
        .map(|(name, value)| format!("{}:{}", json_string(name), json_string(value)))
        .collect();
    format!("{{{}}}", fields.join(","))
}

/// `text` as a JSON string, escaped as `JsonSerializer`'s default encoder escapes it.
pub(crate) fn json_string(text: &str) -> String {
    let mut output = String::from("\"");
    for unit in text.encode_utf16() {
        match unit {
            0x22 | 0x26 | 0x27 | 0x2B | 0x3C | 0x3E | 0x60 => {
                output.push_str(&format!("\\u{unit:04X}"));
            }
            0x5C => output.push_str("\\\\"),
            0x08 => output.push_str("\\b"),
            0x0C => output.push_str("\\f"),
            0x0A => output.push_str("\\n"),
            0x0D => output.push_str("\\r"),
            0x09 => output.push_str("\\t"),
            0x20..=0x7E => output.push(char::from(u8::try_from(unit).unwrap_or(b'?'))),
            _ => output.push_str(&format!("\\u{unit:04X}")),
        }
    }
    output.push('"');
    output
}

// ---- Import-job reads ------------------------------------------------------------------------

pub(crate) fn is_import(job: &Value) -> bool {
    job["kind"]
        .as_str()
        .is_some_and(|kind| kind.starts_with("/api/imports/"))
}

/// `ImportJobProjection`: the counts come from the records the job stored.
pub(crate) fn job_output(job: &Value, imported: &[Value]) -> Value {
    let id = &job["id"];
    let count = |outcome: i64| {
        imported
            .iter()
            .filter(|record| {
                record["importJobId"] == *id && record["outcome"].as_i64() == Some(outcome)
            })
            .count()
    };
    let (imported_count, duplicate_count, rejected_count) =
        (count(IMPORTED), count(DUPLICATE), count(REJECTED));
    json!({
        "id": id,
        "connectionId": null,
        "sourceType": source_type(job),
        "status": job["status"],
        "periodStart": job["request"]["periodStart"],
        "periodEnd": job["request"]["periodEnd"],
        "processedCount": imported_count + duplicate_count + rejected_count,
        "importedCount": imported_count,
        "duplicateCount": duplicate_count,
        "rejectedCount": rejected_count,
        "failureReason": job["failureReason"],
        "progress": job["progress"],
        "createdAt": job["createdAt"],
        "updatedAt": job["updatedAt"],
    })
}

/// The job's `TransactionSourceType`. Manual and Pluggy jobs are only ever restored from a
/// personal-data archive, never run.
fn source_type(job: &Value) -> i64 {
    match job["kind"].as_str() {
        Some(EXCEL) => SOURCE_EXCEL,
        Some("/api/imports/manual") => 1,
        Some("/api/imports/pluggy") => 2,
        _ => SOURCE_PDF,
    }
}

/// Answers `GET /api/import-jobs`, `GET /api/import-jobs/{id}` and its `records`.
pub(crate) fn read(
    core: &Core,
    path: &str,
    request: &OperationRequest,
    user_id: Uuid,
) -> (c_int, String) {
    match core.store.get_profile(user_id) {
        Ok(Some(_)) => {}
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, PROFILE_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
    if path == "/api/import-jobs" {
        return list(core, request, user_id);
    }
    let Some(id) = route_uuid(request, "id") else {
        return failure(FORTUNA_STATUS_NOT_FOUND, JOB_NOT_FOUND);
    };
    let read = core.store.read(user_id, |records| {
        let Some(job) = records.job(id)?.filter(is_import) else {
            return Ok(None);
        };
        let imported = records.records(IMPORTED_RECORDS, true)?;
        let transactions = records.records(TRANSACTIONS, true)?;
        Ok(Some((job, imported, transactions)))
    });
    let (job, imported, transactions) = match read {
        Ok(Some(read)) => read,
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, JOB_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    if !path.ends_with("/records") {
        return (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(
                job_output(&job, &imported),
                JOB_RETRIEVED,
            )),
        );
    }
    let (number, size) = match page(request) {
        Ok(page) => page,
        Err(errors) => return refused(errors),
    };
    let mut records: Vec<&Value> = imported
        .iter()
        .filter(|record| record["importJobId"] == job["id"])
        .collect();
    records.sort_by_key(|record| record["number"].as_i64());
    let outputs: Vec<Value> = records
        .into_iter()
        .map(|record| {
            // A record's transaction is the one reconciled with it, deleted or not.
            let transaction = record["number"].as_i64().and_then(|number| {
                transactions
                    .iter()
                    .find(|transaction| transaction["importedRecordId"].as_i64() == Some(number))
            });
            json!({
                "rawPayload": record["rawPayload"],
                "externalId": record["externalId"],
                "outcome": record["outcome"],
                "rejectionReason": record["rejectionReason"],
                "amount": record["amount"],
                "occurredOn": record["occurredOn"],
                "transactionId": transaction.map(|transaction| transaction["id"].clone()),
                "hasLiveTransaction": transaction.is_some_and(|transaction| !is_deleted(transaction)),
            })
        })
        .collect();
    paginated(outputs, number, size, RECORDS_LISTED)
}

/// `ListImportJobsQueryHandler`, with its validator's rules.
fn list(core: &Core, request: &OperationRequest, user_id: Uuid) -> (c_int, String) {
    let mut errors = Vec::new();
    let (number, size) = match page(request) {
        Ok(page) => page,
        Err(mut page_errors) => {
            errors.append(&mut page_errors);
            (1, DEFAULT_PAGE_SIZE)
        }
    };
    let source_type = match query_value(request, "SourceType") {
        None => None,
        Some(value) => {
            let parsed = enumeration(value, &["manual", "pluggy", "excel", "pdf"]);
            if parsed.is_none() {
                errors.push(SOURCE_TYPE_INVALID.to_owned());
            }
            parsed
        }
    };
    let status = match query_value(request, "Status") {
        None => None,
        Some(value) => {
            let parsed = enumeration(value, &["pending", "running", "completed", "failed"]);
            if parsed.is_none() {
                errors.push(STATUS_INVALID.to_owned());
            }
            parsed
        }
    };
    let sort_by = match query_value(request, "SortBy") {
        None => Some("createdat".to_owned()),
        Some(value) => value
            .as_str()
            .map(|field| field.trim().to_lowercase())
            .filter(|field| {
                matches!(
                    field.as_str(),
                    "sourcetype" | "status" | "createdat" | "updatedat"
                )
            }),
    };
    let Some(sort_by) = sort_by else {
        errors.push(SORT_BY_UNSUPPORTED.to_owned());
        return refused(errors);
    };
    if !errors.is_empty() {
        return refused(errors);
    }
    let descending = match query_value(request, "Descending") {
        Some(Value::Bool(flag)) => *flag,
        Some(Value::String(flag)) => !flag.trim().eq_ignore_ascii_case("false"),
        _ => true,
    };
    let read = core
        .store
        .read(user_id, |records| records.records(IMPORTED_RECORDS, true));
    let (jobs, imported) = match (core.store.list_jobs(user_id), read) {
        (Ok(jobs), Ok(imported)) => (jobs, imported),
        _ => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    let mut outputs: Vec<Value> = jobs
        .iter()
        .filter(|job| is_import(job))
        .map(|job| job_output(job, &imported))
        .filter(|job| source_type.is_none_or(|kind| job["sourceType"].as_i64() == Some(kind)))
        .filter(|job| status.is_none_or(|status| job["status"].as_i64() == Some(status)))
        .collect();
    outputs.sort_by(|left, right| {
        let key = |job: &Value| -> (Option<i64>, Option<String>) {
            match sort_by.as_str() {
                "sourcetype" => (job["sourceType"].as_i64(), None),
                "status" => (job["status"].as_i64(), None),
                "updatedat" => (None, job["updatedAt"].as_str().map(str::to_owned)),
                _ => (None, job["createdAt"].as_str().map(str::to_owned)),
            }
        };
        let ordering = key(left)
            .cmp(&key(right))
            .then_with(|| left["id"].as_str().cmp(&right["id"].as_str()));
        if descending {
            ordering.reverse()
        } else {
            ordering
        }
    });
    paginated(outputs, number, size, JOBS_LISTED)
}

/// An enumeration's number or name, case ignored, as the HTTP host binds a query value.
fn enumeration(value: &Value, names: &[&str]) -> Option<i64> {
    let number = match value {
        Value::Number(number) => number.as_i64(),
        Value::String(text) => text.trim().parse::<i64>().ok().or_else(|| {
            names
                .iter()
                .position(|name| name.eq_ignore_ascii_case(text.trim()))
                .and_then(|index| i64::try_from(index + 1).ok())
        }),
        _ => None,
    }?;
    (1..=i64::try_from(names.len()).ok()?)
        .contains(&number)
        .then_some(number)
}

/// The requested page, every page rule that fails listed.
fn page(request: &OperationRequest) -> Result<(usize, usize), Vec<String>> {
    let read = |name: &str| {
        query_value(request, name).map(|value| match value {
            Value::Number(number) => number.as_i64(),
            Value::String(text) => text.trim().parse::<i64>().ok(),
            _ => None,
        })
    };
    let mut errors = Vec::new();
    let number = match read("PageNumber") {
        None => 1,
        Some(Some(number)) if number >= 1 => usize::try_from(number).unwrap_or(usize::MAX),
        Some(_) => {
            errors.push(INVALID_PAGE_NUMBER.to_owned());
            1
        }
    };
    let size = match read("PageSize") {
        None => DEFAULT_PAGE_SIZE,
        Some(Some(size)) if size >= 1 => usize::try_from(size)
            .unwrap_or(usize::MAX)
            .min(MAXIMUM_PAGE_SIZE),
        Some(_) => {
            errors.push(INVALID_PAGE_SIZE.to_owned());
            DEFAULT_PAGE_SIZE
        }
    };
    if errors.is_empty() {
        Ok((number, size))
    } else {
        Err(errors)
    }
}

fn paginated(items: Vec<Value>, number: usize, size: usize, message: &str) -> (c_int, String) {
    let total = items.len();
    let page: Vec<Value> = number
        .checked_sub(1)
        .and_then(|skip| skip.checked_mul(size))
        .map(|skip| items.into_iter().skip(skip).take(size).collect())
        .unwrap_or_default();
    let output = json!({
        "data": page,
        "messages": [message],
        "errors": [],
        "timestamp": wire_timestamp(Utc::now()),
        "success": true,
        "pageNumber": number,
        "pageSize": size,
        "totalItems": total,
        "totalPages": total.div_ceil(size),
    });
    (FORTUNA_STATUS_OK, output.to_string())
}

// ---- Helpers ---------------------------------------------------------------------------------

/// `ToUpperInvariant`, for the ordinal comparisons that ignore case.
fn upper(text: &str) -> String {
    text.to_uppercase()
}

fn is_deleted(record: &Value) -> bool {
    record["isDeleted"].as_bool() == Some(true)
}

fn uuid(value: &Value) -> Option<Uuid> {
    Uuid::parse_str(value.as_str()?).ok()
}

fn field<'a>(body: &'a Value, name: &str) -> Option<&'a Value> {
    let object = body.as_object()?;
    object.get(name).or_else(|| {
        object
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(name))
            .map(|(_, value)| value)
    })
}

fn refused(errors: Vec<String>) -> (c_int, String) {
    (
        FORTUNA_STATUS_BAD_REQUEST,
        serialize(&DataOutput::<Value>::failures(errors)),
    )
}

#[cfg(test)]
mod tests {
    use calamine::Data;
    use chrono::{Datelike, NaiveDate, Utc};
    use rust_decimal::Decimal;
    use std::str::FromStr;

    use super::{
        Culture, amount, date, direction, json_object, number_text, parse_date, serial_date,
    };

    fn on(year: i32, month: u32, day: u32) -> Option<NaiveDate> {
        NaiveDate::from_ymd_opt(year, month, day)
    }

    fn text(value: &str) -> Data {
        Data::String(value.to_owned())
    }

    #[test]
    fn given_date_cells_when_read_then_they_follow_the_http_parser() {
        let year = Utc::now().year();
        // Measured with DateOnly.TryParse, pt-BR first when the text has a slash.
        for (value, expected) in [
            ("2026-01-10", on(2026, 1, 10)),
            ("2026/01/10", on(2026, 1, 10)),
            ("10/01/2026", on(2026, 1, 10)),
            ("1/2/2026", on(2026, 2, 1)),
            ("10/01/26", on(2026, 1, 10)),
            ("10-01-2026", on(2026, 10, 1)),
            ("10.01.2026", on(2026, 10, 1)),
            ("Jan 10 2026", on(2026, 1, 10)),
            ("10 Jan 2026", on(2026, 1, 10)),
            ("January 10, 2026", on(2026, 1, 10)),
            ("2026-01-10T00:00:00", on(2026, 1, 10)),
            ("2026-01-10 13:00", None),
            ("13/01/2026", on(2026, 1, 13)),
            ("2026-1-5", on(2026, 1, 5)),
            ("12/31/2026", on(2026, 12, 31)),
            ("1/13/2026", on(2026, 1, 13)),
            ("10/01", on(year, 1, 10)),
            ("Jan 2026", on(2026, 1, 1)),
            ("2026-13-01", None),
            ("29/02/2025", None),
            ("10/jan/2026", on(2026, 1, 10)),
            ("10/fev/2026", on(2026, 2, 10)),
            ("nope", None),
            ("", None),
        ] {
            assert_eq!(expected, date(&text(value)), "{value}");
        }
        // A number is a serial day, as ClosedXML converts it.
        assert_eq!(on(2025, 12, 9), date(&Data::Float(46000.0)));
        assert_eq!(on(1900, 1, 12), date(&Data::Float(12.5)));
        assert_eq!(on(1899, 12, 31), date(&Data::Float(0.1)));
        assert_eq!(None, date(&Data::Float(1e15)));
        assert_eq!(None, serial_date(2_958_466.0));
        assert_eq!(on(1900, 3, 1), serial_date(61.0));
        assert_eq!(None, date(&Data::Bool(true)));
        assert_eq!(
            None,
            parse_date("10/01/2026", Culture::Invariant).filter(|day| day.month() == 1)
        );
    }

    #[test]
    fn given_amount_cells_when_read_then_text_with_a_comma_is_read_the_pt_br_way_first() {
        let decimal = |value: &str| Some(Decimal::from_str(value).unwrap());
        for (value, expected) in [
            ("12,50", decimal("12.50")),
            ("1,234.56", decimal("1234.56")),
            ("1.234,56", decimal("1234.56")),
            ("-10", decimal("-10")),
            ("10-", decimal("-10")),
            ("+5", decimal("5")),
            (" 7 ", decimal("7")),
            ("1,2,3", decimal("123")),
            ("12.345,6", decimal("12345.6")),
            ("0,5", decimal("0.5")),
            ("10.000", decimal("10.000")),
            ("10,000.5", decimal("10000.5")),
            (".5", decimal("0.5")),
            ("5.", decimal("5")),
            ("(10)", None),
            ("$10", None),
            ("R$ 10,00", None),
            ("1e3", None),
            ("12%", None),
            ("1 234,56", None),
            ("1.5.6", None),
            ("-", None),
            (",5", decimal("0.5")),
            ("-5-", None),
            ("", None),
        ] {
            assert_eq!(expected, amount(&text(value)), "{value}");
        }
        assert_eq!(decimal("12.5"), amount(&Data::Float(12.5)));
        assert_eq!(decimal("0.1"), amount(&Data::Float(0.1)));
        assert_eq!(
            decimal("33.333333333333336"),
            amount(&Data::Float(100.0 / 3.0))
        );
        assert_eq!(decimal("4"), amount(&Data::Int(4)));
        assert_eq!(None, amount(&Data::Bool(true)));
    }

    #[test]
    fn given_cells_when_written_as_text_then_they_read_as_closedxml_formats_them() {
        assert_eq!(
            vec![
                "12.5", "0.1", "1E+15", "1E-05", "0.0001", "46000", "-2.5E+20"
            ],
            [12.5, 0.1, 1e15, 1e-5, 1e-4, 46000.0, -2.5e20]
                .map(number_text)
                .to_vec()
        );
        assert_eq!(Some(1), direction(&text(" saída ")));
        assert_eq!(Some(2), direction(&Data::Float(2.0)));
        assert_eq!(Some(2), direction(&text("Inflow")));
        assert_eq!(None, direction(&text("3")));
        assert_eq!(
            "{\"A\\u0022\":\"\\\\ \\u0026\\u0027\\u002B\\u0060 \\n\\t\\u0001 \\u00E7 \\uD83D\\uDE00\"}",
            json_object(&[("A\"".to_owned(), "\\ &'+` \n\t\u{1} ç 😀".to_owned())])
        );
    }
}
