//! Transfers between the owner's own accounts (UC-34, UC-35), ported from the HTTP host's
//! `RecordTransferCommandHandler`, `EfTransferStore` and the transfer cascade of
//! `EfTransactionStore` with the same rules, messages and statuses (#200).
//!
//! A transfer is two transactions in the `Transfers` category, an expense on the origin and an
//! earning on the destination, recorded together with the `transfers` record that pairs them.
//! Each leg carries `isTransfer` and its `transferId`; a leg is deleted, restored and erased only
//! with the other one and the transfer, and is left out of income and expense totals.

use std::collections::HashSet;
use std::ffi::c_int;

use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Value, json};
use uuid::Uuid;

use super::capture::Role;
use super::hard_delete;
use super::operation::{
    OperationRequest, OperationSpec, currency_minor_units, decimal_number, failure,
    project_payload, query_bool, request_body, route_uuid, success, value_decimal,
};
use super::persistence::{DeletionOutcome, RecordTransaction, StoreError};
use super::search::applicable_rate;
use super::statement;
use super::validation;
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_CONFLICT, FORTUNA_STATUS_CREATED,
    FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_OK, INTERNAL_ERROR,
    serialize,
};

const TRANSFERS: &str = "transfers";
const TRANSACTIONS: &str = "transactions";
const MOVEMENTS: &str = "investment-movements";
const ACCOUNTS: &str = "accounts";
const CATEGORIES: &str = "categories";
/// `TransactionCategoryResolver.Transfers`: the root category both legs are filed under.
const TRANSFERS_CATEGORY: &str = "Transfers";

const RECORDED: &str = "Transfer recorded successfully.";
const RETRIEVED: &str = "Transfer retrieved successfully.";
const DELETED: &str = "Transfer deleted successfully.";
const RESTORED: &str = "Transfer restored successfully.";
const NOT_FOUND: &str = "Transfer not found.";
const ORIGIN_NOT_FOUND: &str = "Origin financial account not found.";
const DESTINATION_NOT_FOUND: &str = "Destination financial account not found.";
const RATE_UNAVAILABLE: &str = "No exchange rate is available for the transfer date.";
const CONVERTED_TOO_SMALL: &str = "The converted amount is too small for the destination currency.";
const RESTORE_REQUIRES_SOFT_DELETION: &str =
    "Transfer must be soft-deleted before it can be restored.";
/// `TransactionMessages.TransferFieldsRestricted`.
pub(crate) const LEG_FIELDS_RESTRICTED: &str =
    "A transfer leg permits changes only to Description, CategoryId, and Tags.";
const SETTLED_STATEMENT_FROZEN: &str =
    "The transfer settled a statement whose composition is frozen.";

/// The fields of a transaction only a transfer sets; a client value for them is dropped, so a
/// transaction cannot pass for a transfer leg, and a leg cannot stop being one.
const LEG_FIELDS: &[&str] = &["isTransfer", "transferId"];

/// Answers the `/api/transfers` routes.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    if operation.method == "POST" && operation.path == "/api/transfers" {
        return record(core, operation, request, user_id, timestamp);
    }
    let Some(id) = route_uuid(request, "id") else {
        return failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND);
    };
    let answer = match (operation.method, operation.path) {
        ("GET", "/api/transfers/{id}") => {
            return read(
                core,
                operation,
                user_id,
                id,
                query_bool(request, "includeDeleted"),
            );
        }
        ("DELETE", "/api/transfers/{id}") => core.store.write(user_id, timestamp, |records| {
            let Some(transfer) = records.get(TRANSFERS, id)? else {
                return Ok(None);
            };
            if frozen(records, &transfer)? {
                return Ok(Some((FORTUNA_STATUS_CONFLICT, SETTLED_STATEMENT_FROZEN)));
            }
            cascade(records, &transfer, true)?;
            Ok(Some((FORTUNA_STATUS_OK, DELETED)))
        }),
        ("POST", "/api/transfers/{id}/restore") => {
            core.store.write(user_id, timestamp, |records| {
                let Some(transfer) = records.get(TRANSFERS, id)? else {
                    return Ok(None);
                };
                // As the HTTP host, which restores through the outbound leg.
                let outbound = leg(records, &transfer, "outboundTransactionId")?;
                if !outbound.as_ref().is_some_and(is_deleted) {
                    return Ok(Some((
                        FORTUNA_STATUS_CONFLICT,
                        RESTORE_REQUIRES_SOFT_DELETION,
                    )));
                }
                if frozen(records, &transfer)? {
                    return Ok(Some((FORTUNA_STATUS_CONFLICT, SETTLED_STATEMENT_FROZEN)));
                }
                cascade(records, &transfer, false)?;
                Ok(Some((FORTUNA_STATUS_OK, RESTORED)))
            })
        }
        _ => return failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
    };
    match answer {
        Ok(Some((FORTUNA_STATUS_OK, message))) => {
            success(FORTUNA_STATUS_OK, json!({"id": id}), message)
        }
        Ok(Some((status, error))) => failure(status, error),
        Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn record(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let body = request_body(request);
    let errors = validation::transfer_errors(&body, chrono::Utc::now().date_naive());
    if !errors.is_empty() {
        return (
            FORTUNA_STATUS_BAD_REQUEST,
            serialize(&DataOutput::<Value>::failures(errors)),
        );
    }
    if let Some(statement_id) = uuid(&body["destinationStatementId"]) {
        return pay_statement(core, operation, &body, statement_id, user_id, timestamp);
    }
    let (Some(origin_id), Some(destination_id), Some(amount), Some(occurred_on)) = (
        uuid(&body["originFinancialAccountId"]),
        uuid(&body["destinationFinancialAccountId"]),
        value_decimal(&body["amount"]),
        body["occurredOn"].as_str(),
    ) else {
        // The validator has already required each of them.
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };

    let recorded = core.store.write(user_id, timestamp, |records| {
        let Some(origin) = live_account(records, origin_id)? else {
            return Ok(Err((FORTUNA_STATUS_NOT_FOUND, ORIGIN_NOT_FOUND)));
        };
        let Some(destination) = live_account(records, destination_id)? else {
            return Ok(Err((FORTUNA_STATUS_NOT_FOUND, DESTINATION_NOT_FOUND)));
        };
        let origin_currency = currency_of(&origin);
        let destination_currency = currency_of(&destination);

        // UC-34 AF-03, AF-04: across currencies the inbound leg is converted at the latest rate
        // on or before the transfer date, rounded to the destination's minor units.
        let mut conversion = None;
        let mut inbound_amount = amount;
        if origin_currency != destination_currency {
            let rates = records.records("exchange-rates", false)?;
            let Some(rate) =
                applicable_rate(&rates, &origin_currency, &destination_currency, occurred_on)
            else {
                return Ok(Err((FORTUNA_STATUS_CONFLICT, RATE_UNAVAILABLE)));
            };
            let (Some(applied), Some(rate_date)) =
                (value_decimal(&rate["rate"]), rate["rateDate"].as_str())
            else {
                return Err(StoreError);
            };
            inbound_amount = (amount * applied).round_dp_with_strategy(
                currency_minor_units(&destination_currency),
                RoundingStrategy::MidpointAwayFromZero,
            );
            if inbound_amount <= Decimal::ZERO {
                return Ok(Err((FORTUNA_STATUS_BAD_REQUEST, CONVERTED_TOO_SMALL)));
            }
            conversion = Some((applied, rate_date.to_owned()));
        }

        let category = transfers_category(records)?;
        let (transfer_id, outbound_id, inbound_id) =
            (Uuid::new_v4(), Uuid::new_v4(), Uuid::new_v4());
        let leg = |id: Uuid, account: Uuid, currency: &str, direction: i64, amount: Decimal| {
            json!({
                "id": id,
                "financialAccountId": account,
                "creditCardId": null,
                "categoryId": category,
                "currencyCode": currency,
                "direction": direction,
                "amount": decimal_number(amount),
                "occurredOn": occurred_on,
                "description": null,
                "counterparty": null,
                "tags": [],
                "isTransfer": true,
                "transferId": transfer_id,
            })
        };
        records.insert(
            Role::Outbound,
            TRANSACTIONS,
            leg(outbound_id, origin_id, &origin_currency, 1, amount),
        )?;
        let mut inbound = leg(
            inbound_id,
            destination_id,
            &destination_currency,
            2,
            inbound_amount,
        );
        if let Some((rate, rate_date)) = &conversion {
            inbound["originalAmount"] = Value::Number(decimal_number(amount));
            inbound["originalCurrencyCode"] = Value::String(origin_currency.clone());
            inbound["appliedRate"] = Value::Number(decimal_number(*rate));
            inbound["rateDate"] = Value::String(rate_date.clone());
        }
        records.insert(Role::Inbound, TRANSACTIONS, inbound)?;
        let transfer = records.insert(
            Role::Id,
            TRANSFERS,
            json!({
                "id": transfer_id,
                "outboundTransactionId": outbound_id,
                "inboundTransactionId": inbound_id,
                "originFinancialAccountId": origin_id,
                "destinationFinancialAccountId": destination_id,
                "outboundAmount": decimal_number(amount),
                "outboundCurrencyCode": origin_currency,
                "inboundAmount": decimal_number(inbound_amount),
                "inboundCurrencyCode": destination_currency,
                "appliedRate": conversion.as_ref().map(|(rate, _)| decimal_number(*rate)),
                "rateDate": conversion.as_ref().map(|(_, date)| date.clone()),
                "occurredOn": occurred_on,
            }),
        )?;
        Ok(Ok(transfer))
    });
    match recorded {
        Ok(Ok(transfer)) => success(
            FORTUNA_STATUS_CREATED,
            project_payload(operation.response_schema, &transfer),
            RECORDED,
        ),
        Ok(Err((status, error))) => failure(status, error),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// UC-34 AF-06: a transfer to a statement settles it, as `POST /api/statements/{id}/settle` does
/// (`CreditCardStatementPayment`), answered as a transfer.
fn pay_statement(
    core: &Core,
    operation: OperationSpec,
    body: &Value,
    statement_id: Uuid,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let (Some(origin_id), Some(amount), Some(occurred_on)) = (
        uuid(&body["originFinancialAccountId"]),
        value_decimal(&body["amount"]),
        body["occurredOn"].as_str(),
    ) else {
        // The validator has already required each of them.
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let paid = core.store.write(user_id, timestamp, |records| {
        let paid = statement::pay(
            records,
            statement_id,
            origin_id,
            amount,
            occurred_on,
            Role::Id,
        )?;
        let settlement = match paid {
            Ok(settlement) => settlement,
            Err(refusal) => return Ok(Err(refusal)),
        };
        let transfer_id = uuid(&settlement["transferId"]).ok_or(StoreError)?;
        let transfer = records.get(TRANSFERS, transfer_id)?.ok_or(StoreError)?;
        Ok(Ok(transfer))
    });
    match paid {
        Ok(Ok(transfer)) => success(
            FORTUNA_STATUS_CREATED,
            project_payload(operation.response_schema, &transfer),
            RECORDED,
        ),
        Ok(Err((status, error))) => failure(status, error),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn read(
    core: &Core,
    operation: OperationSpec,
    user_id: Uuid,
    id: Uuid,
    include_deleted: bool,
) -> (c_int, String) {
    let found = core.store.read(user_id, |records| {
        let Some(mut transfer) = records.get(TRANSFERS, id)? else {
            return Ok(None);
        };
        if is_deleted(&transfer) && !include_deleted {
            return Ok(None);
        }
        for (field, flag) in [
            ("outboundTransactionId", "outboundIsDeleted"),
            ("inboundTransactionId", "inboundIsDeleted"),
        ] {
            let deleted = leg(records, &transfer, field)?
                .as_ref()
                .is_none_or(is_deleted);
            transfer[flag] = Value::Bool(deleted);
        }
        Ok(Some(transfer))
    });
    match found {
        Ok(Some(transfer)) => success(
            FORTUNA_STATUS_OK,
            project_payload(operation.response_schema, &transfer),
            RETRIEVED,
        ),
        Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// A step of a transaction's lifecycle, taken on one transfer leg.
#[derive(Clone, Copy)]
pub(crate) enum LegStep {
    Delete,
    Restore,
    HardDelete,
}

/// Takes `step` on transaction `id` and, when it is a transfer leg, on the other leg and the
/// transfer with it (UC-35 AF-01, AF-03), as `EfTransactionStore` does. `None` when `id` is not
/// a transfer leg, for the caller to treat as any transaction.
pub(crate) fn leg_lifecycle(
    core: &Core,
    user_id: Uuid,
    id: Uuid,
    step: LegStep,
    timestamp: &str,
) -> Result<Option<DeletionOutcome>, StoreError> {
    core.store.write(user_id, timestamp, |records| {
        let Some(transaction) = records.get(TRANSACTIONS, id)? else {
            return Ok(None);
        };
        let Some(transfer) = transfer_of(records, &transaction)? else {
            return Ok(None);
        };
        match step {
            LegStep::Delete => {
                if frozen(records, &transfer)? {
                    return Ok(Some(DeletionOutcome::Frozen));
                }
                cascade(records, &transfer, true)?;
            }
            LegStep::Restore => {
                if !is_deleted(&transaction) {
                    return Ok(Some(DeletionOutcome::NotSoftDeleted));
                }
                if frozen(records, &transfer)? {
                    return Ok(Some(DeletionOutcome::Frozen));
                }
                cascade(records, &transfer, false)?;
            }
            LegStep::HardDelete => {
                // As `EfTransactionStore.HardDeleteAsync`: the transfer, both legs, the
                // investment movement it paid into and the legs' attachments go together.
                let parts = parts(records, &transfer)?;
                let transfer_id = record_id(&transfer).ok_or(StoreError)?;
                let movement = hard_delete::inbound_movement(records, transfer_id)?;
                if !parts.iter().all(|(_, record)| is_deleted(record))
                    || movement
                        .as_ref()
                        .is_some_and(|movement| !is_deleted(movement))
                {
                    return Ok(Some(DeletionOutcome::NotSoftDeleted));
                }
                if frozen(records, &transfer)? {
                    return Ok(Some(DeletionOutcome::Frozen));
                }
                let mut erasure = hard_delete::Erasure::default();
                let mut legs = HashSet::new();
                for (resource, record) in &parts {
                    let id = record_id(record).ok_or(StoreError)?;
                    erasure.add(resource, id);
                    if *resource == TRANSACTIONS {
                        legs.insert(id);
                    }
                }
                if let Some(movement) = movement {
                    erasure.add(MOVEMENTS, record_id(&movement).ok_or(StoreError)?);
                }
                erasure.add_attachments_of(records, &legs)?;
                return erasure.erase(records).map(Some);
            }
        }
        Ok(Some(DeletionOutcome::Changed))
    })
}

/// The refusal a transaction update gets when transaction `id` is a live transfer leg and the
/// update changes what the transfer fixes: its amount, direction, date or counterparty.
pub(crate) fn leg_update_refusal(
    core: &Core,
    user_id: Uuid,
    id: Uuid,
    body: &Value,
) -> Result<Option<&'static str>, StoreError> {
    let Some(leg) = core.store.get_record(user_id, TRANSACTIONS, id, false)? else {
        return Ok(None);
    };
    if !is_leg(&leg) {
        return Ok(None);
    }
    let decimal = |record: &Value| value_decimal(&record["amount"]);
    let date = |record: &Value| {
        record["occurredOn"]
            .as_str()
            .and_then(|text| text.get(..10))
            .map(str::to_owned)
    };
    // A leg has no counterparty, so any name is a change.
    let names_counterparty = body["counterparty"]
        .as_str()
        .is_some_and(|name| !name.trim().is_empty());
    let changed = decimal(body) != decimal(&leg)
        || body["direction"].as_i64() != leg["direction"].as_i64()
        || date(body) != date(&leg)
        || names_counterparty;
    Ok(changed.then_some(LEG_FIELDS_RESTRICTED))
}

/// Drops the fields only a transfer sets from a transaction create or update `body`.
pub(crate) fn drop_leg_fields(body: &mut Value) {
    if let Some(object) = body.as_object_mut() {
        for field in LEG_FIELDS {
            object.remove(*field);
        }
    }
}

/// Whether `transaction` is a leg of a transfer, and so is neither income nor expense.
pub(crate) fn is_leg(transaction: &Value) -> bool {
    transaction["isTransfer"].as_bool().unwrap_or(false)
}

/// Soft-deletes (`deleted`) or restores the transfer and both legs together, auditing each one
/// whose state changes, so a half-deleted transfer is made whole.
fn cascade(
    records: &RecordTransaction<'_>,
    transfer: &Value,
    deleted: bool,
) -> Result<(), StoreError> {
    let operation = if deleted { "Delete" } else { "Restore" };
    for (resource, mut record) in parts(records, transfer)? {
        if is_deleted(&record) != deleted {
            record["isDeleted"] = Value::Bool(deleted);
            records.replace(resource, &record, operation)?;
        }
    }
    Ok(())
}

/// Whether a leg of `transfer` belongs to, or paid, a settled statement.
fn frozen(records: &RecordTransaction<'_>, transfer: &Value) -> Result<bool, StoreError> {
    let legs: Vec<Value> = parts(records, transfer)?
        .into_iter()
        .filter(|(resource, _)| *resource == TRANSACTIONS)
        .map(|(_, leg)| leg)
        .collect();
    statement::frozen(records, &legs)
}

/// The transfer and the legs that exist of it.
fn parts(
    records: &RecordTransaction<'_>,
    transfer: &Value,
) -> Result<Vec<(&'static str, Value)>, StoreError> {
    let mut parts = vec![(TRANSFERS, transfer.clone())];
    for field in ["outboundTransactionId", "inboundTransactionId"] {
        if let Some(leg) = leg(records, transfer, field)? {
            parts.push((TRANSACTIONS, leg));
        }
    }
    Ok(parts)
}

fn leg(
    records: &RecordTransaction<'_>,
    transfer: &Value,
    field: &str,
) -> Result<Option<Value>, StoreError> {
    match uuid(&transfer[field]) {
        Some(id) => records.get(TRANSACTIONS, id),
        None => Ok(None),
    }
}

fn transfer_of(
    records: &RecordTransaction<'_>,
    transaction: &Value,
) -> Result<Option<Value>, StoreError> {
    if !is_leg(transaction) {
        return Ok(None);
    }
    match uuid(&transaction["transferId"]) {
        Some(id) => records.get(TRANSFERS, id),
        None => Ok(None),
    }
}

fn live_account(records: &RecordTransaction<'_>, id: Uuid) -> Result<Option<Value>, StoreError> {
    Ok(records
        .get(ACCOUNTS, id)?
        .filter(|account| !is_deleted(account)))
}

/// The live root `Transfers` category, created on first use, as
/// `ClassificationResolver.GetOrCreateRootCategoryAsync` matches it: by trimmed, upper-cased name.
pub(crate) fn transfers_category(records: &RecordTransaction<'_>) -> Result<Uuid, StoreError> {
    let normalized = TRANSFERS_CATEGORY.to_uppercase();
    let existing = records
        .records(CATEGORIES, false)?
        .into_iter()
        .find(|category| {
            category["parentId"].is_null()
                && category["name"]
                    .as_str()
                    .is_some_and(|name| name.trim().to_uppercase() == normalized)
        });
    let category = match existing {
        Some(category) => category,
        None => records.insert(
            Role::CategoryTransfers,
            CATEGORIES,
            json!({"name": TRANSFERS_CATEGORY, "parentId": null}),
        )?,
    };
    record_id(&category).ok_or(StoreError)
}

fn currency_of(account: &Value) -> String {
    account["currencyCode"]
        .as_str()
        .unwrap_or_default()
        .trim()
        .to_ascii_uppercase()
}

fn is_deleted(record: &Value) -> bool {
    record["isDeleted"].as_bool().unwrap_or(false)
}

fn record_id(record: &Value) -> Option<Uuid> {
    uuid(&record["id"])
}

fn uuid(value: &Value) -> Option<Uuid> {
    value.as_str().and_then(|text| Uuid::parse_str(text).ok())
}
