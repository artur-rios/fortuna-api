//! Reconciling a transaction with an imported record (UC-40), ported from the HTTP host's
//! `ReconcileTransactionCommandValidator`, `ReconcileTransactionCommandHandler` and
//! `EfTransactionStore.ReconcileAsync` (#200).
//!
//! A transaction points at the imported record it is reconciled with (`importedRecordId`, the
//! record's number) and carries the record's job, amount and date, as the host's read projects
//! them; a record's transaction is the one that points at it, deleted or not.

use std::ffi::c_int;

use chrono::NaiveDate;
use rust_decimal::Decimal;
use serde_json::{Value, json};
use uuid::Uuid;

use super::operation::{
    OperationRequest, OperationSpec, failure, project_payload, request_body, route_uuid, success,
    value_decimal, with_reference_names,
};
use super::persistence::{RecordTransaction, StoreError};
use super::statement;
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_CONFLICT,
    FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_OK, INTERNAL_ERROR,
    serialize,
};

pub(crate) const RECONCILE: &str = "/api/transactions/{id}/reconcile";

const TRANSACTIONS: &str = "transactions";
const IMPORTED_RECORDS: &str = "imported-records";
/// `ImportedRecordOutcome.Rejected`.
const REJECTED: i64 = 3;
/// `FORTUNA_RECONCILIATION_AMOUNT_TOLERANCE`'s default.
const AMOUNT_TOLERANCE: Decimal = Decimal::from_parts(1, 0, 0, false, 2);
/// `FORTUNA_RECONCILIATION_DATE_TOLERANCE_DAYS`'s default.
const DATE_TOLERANCE_DAYS: i64 = 1;

const RECONCILED: &str = "Transaction reconciled successfully.";
const UNRECONCILED: &str = "Transaction unreconciled successfully.";
const PROFILE_NOT_FOUND: &str = "The acting user's profile was not found.";
const NOT_FOUND: &str = "Transaction not found.";
const IMPORTED_RECORD_NOT_FOUND: &str = "Imported record not found.";
const ALREADY_RECONCILED: &str = "Transaction is already reconciled; unreconcile it first.";
const NOT_RECONCILED: &str = "Transaction is not reconciled.";
const ALREADY_MATCHED: &str = "Imported record is already matched to another transaction.";
const SETTLED_STATEMENT_FROZEN: &str =
    "The transaction belongs to a settled statement whose composition is frozen.";
const IMPORT_JOB_ID_REQUIRED: &str = "ImportJobId is required when reconciling.";
const IMPORTED_RECORD_ID_REQUIRED: &str =
    "ImportedRecordId must be greater than zero when reconciling.";
const REFERENCES_FORBIDDEN: &str =
    "ImportJobId and ImportedRecordId must be omitted when unreconciling.";

/// What the request asks: to match the transaction with a job's record, or to undo the match.
enum Change {
    Reconcile { job_id: Uuid, number: i64 },
    Unreconcile,
}

/// Why the store did not change the transaction.
enum Refusal {
    Status(c_int, &'static str),
    AlreadyMatched(Value),
}

/// Answers `POST /api/transactions/{id}/reconcile`.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let change = match change(&request_body(request)) {
        Ok(change) => change,
        Err(errors) => {
            let errors = errors.into_iter().map(str::to_owned).collect();
            return (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failures(errors)),
            );
        }
    };
    match core.store.get_profile(user_id) {
        Ok(Some(_)) => {}
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, PROFILE_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
    let Some(id) = route_uuid(request, "id") else {
        return failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND);
    };
    let unreconcile = matches!(change, Change::Unreconcile);
    let applied = core
        .store
        .write(user_id, timestamp, |records| apply(records, id, &change));
    // The answer is read as a transaction read is, in its holding's currency.
    let applied = applied.and_then(|outcome| match outcome {
        Ok(transaction) => with_reference_names(core, user_id, TRANSACTIONS, vec![transaction])
            .and_then(|mut read| read.pop().ok_or(StoreError))
            .map(Ok),
        Err(refusal) => Ok(Err(refusal)),
    });
    match applied {
        Ok(Ok(transaction)) => success(
            FORTUNA_STATUS_OK,
            project_payload(operation.response_schema, &output(&transaction)),
            if unreconcile {
                UNRECONCILED
            } else {
                RECONCILED
            },
        ),
        Ok(Err(Refusal::Status(status, error))) => failure(status, error),
        Ok(Err(Refusal::AlreadyMatched(conflicting))) => {
            let mut output = DataOutput::<Value>::failure(ALREADY_MATCHED);
            output.messages.push(format!(
                "Conflicting transaction: '{}'.",
                conflicting.as_str().unwrap_or_default()
            ));
            (FORTUNA_STATUS_CONFLICT, serialize(&output))
        }
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `ReconcileTransactionCommandValidator`'s rules, in its order. A value that is not a UUID or
/// a positive integer is read as missing.
fn change(body: &Value) -> Result<Change, Vec<&'static str>> {
    let unreconcile = body["unreconcile"].as_bool().unwrap_or(false);
    let mut errors = Vec::new();
    if unreconcile {
        if !body["importJobId"].is_null() {
            errors.push(REFERENCES_FORBIDDEN);
        }
        if !body["importedRecordId"].is_null() {
            errors.push(REFERENCES_FORBIDDEN);
        }
        return if errors.is_empty() {
            Ok(Change::Unreconcile)
        } else {
            Err(errors)
        };
    }
    let job_id = body["importJobId"]
        .as_str()
        .and_then(|id| Uuid::parse_str(id).ok())
        .filter(|id| !id.is_nil());
    let number = body["importedRecordId"]
        .as_i64()
        .filter(|number| *number > 0);
    if job_id.is_none() {
        errors.push(IMPORT_JOB_ID_REQUIRED);
    }
    if number.is_none() {
        errors.push(IMPORTED_RECORD_ID_REQUIRED);
    }
    match (job_id, number) {
        (Some(job_id), Some(number)) => Ok(Change::Reconcile { job_id, number }),
        _ => Err(errors),
    }
}

/// `EfTransactionStore.ReconcileAsync`.
fn apply(
    records: &RecordTransaction<'_>,
    id: Uuid,
    change: &Change,
) -> Result<Result<Value, Refusal>, StoreError> {
    let Some(transaction) = records
        .get(TRANSACTIONS, id)?
        .filter(|transaction| !is_deleted(transaction))
    else {
        return Ok(Err(Refusal::Status(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND)));
    };
    if let Some(statement_id) = uuid(&transaction["statementId"])
        && records
            .get(statement::STATEMENTS, statement_id)?
            .is_some_and(|statement| statement["status"].as_i64() == Some(statement::SETTLED))
    {
        return Ok(Err(Refusal::Status(
            FORTUNA_STATUS_CONFLICT,
            SETTLED_STATEMENT_FROZEN,
        )));
    }
    let reconciled = transaction["isReconciled"].as_bool().unwrap_or(false);
    let changes = match *change {
        Change::Unreconcile if !reconciled => {
            return Ok(Err(Refusal::Status(
                FORTUNA_STATUS_CONFLICT,
                NOT_RECONCILED,
            )));
        }
        Change::Unreconcile => json!({
            "isReconciled": false,
            "importedRecordId": null,
            "importJobId": null,
            "importedAmount": null,
            "importedOccurredOn": null,
        }),
        Change::Reconcile { .. } if reconciled => {
            return Ok(Err(Refusal::Status(
                FORTUNA_STATUS_CONFLICT,
                ALREADY_RECONCILED,
            )));
        }
        Change::Reconcile { job_id, number } => {
            let record = records
                .records(IMPORTED_RECORDS, false)?
                .into_iter()
                .find(|record| {
                    record["number"].as_i64() == Some(number)
                        && uuid(&record["importJobId"]) == Some(job_id)
                        && record["outcome"].as_i64() != Some(REJECTED)
                        && !record["amount"].is_null()
                        && !record["occurredOn"].is_null()
                });
            let Some(record) = record else {
                return Ok(Err(Refusal::Status(
                    FORTUNA_STATUS_NOT_FOUND,
                    IMPORTED_RECORD_NOT_FOUND,
                )));
            };
            if let Some(matched) = matched_transaction(records, number)? {
                return Ok(Err(Refusal::AlreadyMatched(matched)));
            }
            json!({
                "isReconciled": true,
                "importedRecordId": number,
                "importJobId": job_id,
                "importedAmount": record["amount"],
                "importedOccurredOn": record["occurredOn"],
            })
        }
    };
    let updated = records
        .update_with(TRANSACTIONS, id, |_| changes)?
        .ok_or(StoreError)?;
    Ok(Ok(updated))
}

/// `MatchedTransactionIdAsync`: the transaction, deleted or not, reconciled with record `number`.
pub(crate) fn matched_transaction(
    records: &RecordTransaction<'_>,
    number: i64,
) -> Result<Option<Value>, StoreError> {
    Ok(records
        .records(TRANSACTIONS, true)?
        .into_iter()
        .find(|transaction| transaction["importedRecordId"].as_i64() == Some(number))
        .map(|transaction| transaction["id"].clone()))
}

/// `ReconcileTransactionCommandOutput`, with `CreateReconciliation`'s discrepancy check.
fn output(transaction: &Value) -> Value {
    json!({
        "id": transaction["id"],
        "amount": transaction["amount"],
        "currencyCode": transaction["currencyCode"],
        "occurredOn": transaction["occurredOn"],
        "isReconciled": transaction["isReconciled"],
        "reconciliation": reconciliation(transaction),
        "updatedAt": transaction["updatedAt"],
    })
}

fn reconciliation(transaction: &Value) -> Value {
    let date = |name: &str| {
        transaction[name]
            .as_str()
            .and_then(|on| NaiveDate::parse_from_str(on, "%Y-%m-%d").ok())
    };
    let (true, Some(_), Some(_), Some(amount), Some(imported_amount), Some(on), Some(imported_on)) = (
        transaction["isReconciled"].as_bool().unwrap_or(false),
        uuid(&transaction["importJobId"]),
        transaction["importedRecordId"].as_i64(),
        value_decimal(&transaction["amount"]),
        value_decimal(&transaction["importedAmount"]),
        date("occurredOn"),
        date("importedOccurredOn"),
    ) else {
        return Value::Null;
    };
    let amount_differs = (amount - imported_amount).abs() > AMOUNT_TOLERANCE;
    let date_differs = (on - imported_on).num_days().abs() > DATE_TOLERANCE_DAYS;
    json!({
        "importJobId": transaction["importJobId"],
        "importedRecordId": transaction["importedRecordId"],
        "hasDiscrepancy": amount_differs || date_differs,
        "transactionAmount": transaction["amount"],
        "importedAmount": transaction["importedAmount"],
        "transactionOccurredOn": transaction["occurredOn"],
        "importedOccurredOn": transaction["importedOccurredOn"],
    })
}

/// The fields only an import or a reconciliation sets: the HTTP API's transaction commands bind
/// none of them, so a client's are dropped before a create or an update.
const IMPORT_FIELDS: &[&str] = &[
    "sourceType",
    "isReconciled",
    "importJobId",
    "importedRecordId",
    "importedAmount",
    "importedOccurredOn",
];

pub(crate) fn drop_import_fields(body: &mut Value) {
    if let Some(object) = body.as_object_mut() {
        for field in IMPORT_FIELDS {
            object.remove(*field);
        }
    }
}

fn is_deleted(record: &Value) -> bool {
    record["isDeleted"].as_bool().unwrap_or(false)
}

fn uuid(value: &Value) -> Option<Uuid> {
    value.as_str().and_then(|value| Uuid::parse_str(value).ok())
}
