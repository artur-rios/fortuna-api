//! Materializing recurring rules (UC-38), ported from the HTTP host's
//! `MaterializeRecurringTransactionsCommandHandler` and `EfRecurringTransactionStore.MaterializeAsync`
//! with the same rules, messages and statuses (#200).
//!
//! Each live rule that has started records a transaction for every occurrence due through today
//! that it has not recorded yet, from the day after its `lastMaterializedOn` marker. An occurrence
//! carries the rule's `recurringTransactionId` and is never recorded twice. One with an imported
//! twin (same target, direction, amount and date) is flagged `isPossibleDuplicate`. A rule whose
//! account, card or category is deleted is skipped with the reason.
//!
//! Unlike the HTTP host, which commits each occurrence on its own and reports one that fails
//! (UC-38 AF-04), the core runs the whole materialization in one store transaction: a store failure
//! answers 500 and records nothing, and the next run starts again from the same markers.

use std::cmp::Ordering;
use std::ffi::c_int;

use chrono::{NaiveDate, Utc};
use serde_json::{Value, json};
use uuid::Uuid;

use super::capture::Role;
use super::operation::{
    OperationRequest, OperationSpec, failure, project_payload, request_body, success, value_decimal,
};
use super::persistence::{RecordTransaction, StoreError};
use super::recurrence::{date_field, is_complete_on, occurrences_between};
use super::statement;
use super::{
    Core, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_OK,
    INTERNAL_ERROR,
};

const RULES: &str = "recurring-transactions";
const TRANSACTIONS: &str = "transactions";
const ACCOUNTS: &str = "accounts";
const CARDS: &str = "credit-cards";
const CATEGORIES: &str = "categories";
const COUNTERPARTIES: &str = "counterparties";

const MATERIALIZED: &str = "Recurring transactions materialized successfully.";
const OWNER_IMMUTABLE: &str = "OwnerId cannot be supplied; ownership is fixed.";

/// `TransactionSourceType.Manual`: a transaction stored without a source type is manual too.
const MANUAL: i64 = 1;

/// The fields of a transaction only materialization sets; a client value is dropped.
const OCCURRENCE_FIELDS: &[&str] = &["recurringTransactionId", "isPossibleDuplicate"];

/// Answers `POST /api/recurring-transactions/materialize`.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    if request_body(request)
        .get("ownerId")
        .is_some_and(|owner| !owner.is_null())
    {
        return failure(FORTUNA_STATUS_BAD_REQUEST, OWNER_IMMUTABLE);
    }
    let through = Utc::now().date_naive();
    let run = core
        .store
        .write(user_id, timestamp, |records| materialize(records, through));
    match run {
        Ok(rules) => {
            let count = |field: &str| {
                rules
                    .iter()
                    .map(|rule| rule[field].as_u64().unwrap_or_default())
                    .sum::<u64>()
            };
            let output = json!({
                "materializedThrough": through.to_string(),
                "createdCount": count("createdCount"),
                "possibleDuplicateCount": count("possibleDuplicateCount"),
                "rules": rules,
            });
            success(
                FORTUNA_STATUS_OK,
                project_payload(operation.response_schema, &output),
                MATERIALIZED,
            )
        }
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// Materializes every live rule that starts by `through`, oldest first, and answers what each did.
fn materialize(
    records: &RecordTransaction<'_>,
    through: NaiveDate,
) -> Result<Vec<Value>, StoreError> {
    let mut rules: Vec<Value> = records
        .records(RULES, false)?
        .into_iter()
        .filter(|rule| date_field(rule, "startsOn").is_some_and(|starts| starts <= through))
        .collect();
    rules.sort_by(|left, right| {
        compare_text(&left["createdAt"], &right["createdAt"])
            .then_with(|| compare_text(&left["id"], &right["id"]))
    });
    rules
        .into_iter()
        .map(|rule| materialize_rule(records, rule, through))
        .collect()
}

fn materialize_rule(
    records: &RecordTransaction<'_>,
    mut rule: Value,
    through: NaiveDate,
) -> Result<Value, StoreError> {
    let rule_id = rule["id"].clone();
    let account = referenced(records, ACCOUNTS, &rule["financialAccountId"])?;
    let card = referenced(records, CARDS, &rule["creditCardId"])?;
    let category = referenced(records, CATEGORIES, &rule["categoryId"])?;
    let skip_reason = if account.as_ref().is_some_and(|account| account.is_none()) {
        Some("FinancialAccountDeleted")
    } else if card.as_ref().is_some_and(|card| card.is_none()) {
        Some("CreditCardDeleted")
    } else if category.as_ref().is_none_or(|category| category.is_none()) {
        Some("CategoryDeleted")
    } else {
        None
    };
    if let Some(reason) = skip_reason {
        return Ok(rule_result(
            &rule_id,
            Vec::new(),
            is_complete_on(&rule, through),
            Some(reason),
        ));
    }
    let target = account.flatten().or(card.flatten()).ok_or(StoreError)?;
    let currency = target["currencyCode"].clone();
    let counterparty = match uuid(&rule["counterpartyId"]) {
        Some(id) => records
            .get(COUNTERPARTIES, id)?
            .filter(|counterparty| !is_deleted(counterparty)),
        None => None,
    };

    let first_due = match date_field(&rule, "lastMaterializedOn") {
        Some(last) => last.succ_opt().ok_or(StoreError)?,
        None => date_field(&rule, "startsOn").ok_or(StoreError)?,
    };
    let mut occurrences = Vec::new();
    for due in occurrences_between(&rule, first_due, through) {
        let due_text = due.to_string();
        let transactions = records.records(TRANSACTIONS, true)?;
        let recorded = transactions.iter().any(|transaction| {
            transaction["recurringTransactionId"] == rule_id
                && transaction["occurredOn"].as_str() == Some(due_text.as_str())
        });
        if !recorded {
            let possible_duplicate = transactions
                .iter()
                .any(|transaction| is_imported_twin(transaction, &rule, &due_text));
            let mut transaction = json!({
                "financialAccountId": rule["financialAccountId"],
                "creditCardId": rule["creditCardId"],
                "categoryId": rule["categoryId"],
                "currencyCode": currency,
                "direction": rule["direction"],
                "amount": rule["amount"],
                "occurredOn": due_text,
                "description": rule["description"],
                "counterparty": counterparty.as_ref().map_or(Value::Null, |c| c["name"].clone()),
                "counterpartyId": counterparty.as_ref().map_or(Value::Null, |c| c["id"].clone()),
                "tags": [],
                "recurringTransactionId": rule_id,
                "isPossibleDuplicate": possible_duplicate,
            });
            statement::assign(records, &mut transaction)?;
            let role = Role::Occurrence {
                rule: uuid(&rule_id).ok_or(StoreError)?,
                date: due,
            };
            let stored = records.insert(role, TRANSACTIONS, transaction)?;
            occurrences.push(json!({
                "occurredOn": due_text,
                "transactionId": stored["id"],
                "isPossibleDuplicate": possible_duplicate,
                "error": null,
            }));
        }
        // `MarkMaterializedThrough`: the marker only moves forward.
        if date_field(&rule, "lastMaterializedOn").is_none_or(|last| due > last) {
            rule["lastMaterializedOn"] = Value::String(due_text);
            records.replace(RULES, &rule, "Update")?;
        }
    }
    let complete = is_complete_on(&rule, through);
    Ok(rule_result(&rule_id, occurrences, complete, None))
}

fn rule_result(
    rule_id: &Value,
    occurrences: Vec<Value>,
    is_complete: bool,
    skip_reason: Option<&str>,
) -> Value {
    let created = occurrences
        .iter()
        .filter(|occurrence| !occurrence["transactionId"].is_null())
        .count();
    let duplicates = occurrences
        .iter()
        .filter(|occurrence| occurrence["isPossibleDuplicate"].as_bool() == Some(true))
        .count();
    json!({
        "ruleId": rule_id,
        "createdCount": created,
        "possibleDuplicateCount": duplicates,
        "isComplete": is_complete,
        "skipReason": skip_reason,
        "occurrences": occurrences,
    })
}

/// `IsPossibleImportedDuplicateAsync`: a live imported transaction on the rule's target, in its
/// direction, of its amount, on `date`.
fn is_imported_twin(transaction: &Value, rule: &Value, date: &str) -> bool {
    !is_deleted(transaction)
        && transaction["sourceType"]
            .as_i64()
            .is_some_and(|source| source != MANUAL)
        && uuid(&transaction["financialAccountId"]) == uuid(&rule["financialAccountId"])
        && uuid(&transaction["creditCardId"]) == uuid(&rule["creditCardId"])
        && transaction["direction"].as_i64() == rule["direction"].as_i64()
        && value_decimal(&transaction["amount"]) == value_decimal(&rule["amount"])
        && transaction["occurredOn"].as_str() == Some(date)
}

/// The live record `id` names in `resource`: `None` when the rule names none, `Some(None)` when
/// it names one that is deleted or gone.
fn referenced(
    records: &RecordTransaction<'_>,
    resource: &str,
    id: &Value,
) -> Result<Option<Option<Value>>, StoreError> {
    let Some(id) = uuid(id) else {
        return Ok(None);
    };
    Ok(Some(
        records
            .get(resource, id)?
            .filter(|record| !is_deleted(record)),
    ))
}

/// Drops the fields only materialization sets from a transaction create or update `body`.
pub(crate) fn drop_occurrence_fields(body: &mut Value) {
    if let Some(object) = body.as_object_mut() {
        for field in OCCURRENCE_FIELDS {
            object.remove(*field);
        }
    }
}

/// Drops the materialization marker from a recurring rule create or update `body`.
pub(crate) fn drop_marker(body: &mut Value) {
    if let Some(object) = body.as_object_mut() {
        object.remove("lastMaterializedOn");
    }
}

fn compare_text(left: &Value, right: &Value) -> Ordering {
    left.as_str().cmp(&right.as_str())
}

fn is_deleted(record: &Value) -> bool {
    record["isDeleted"].as_bool().unwrap_or(false)
}

fn uuid(value: &Value) -> Option<Uuid> {
    value.as_str().and_then(|text| Uuid::parse_str(text).ok())
}
