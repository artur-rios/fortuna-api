//! Installment purchases on a credit card (UC-36), ported from the HTTP host's
//! `RecordInstallmentPlanCommandHandler`, `InstallmentPlan.TrySplit`, `EfInstallmentPlanStore`
//! and the installment cascade of `EfTransactionStore`, with the same rules, messages and
//! statuses (#200).
//!
//! A plan splits a purchase into card charges, one per billing cycle from the purchase's on, each
//! assigned to its cycle's statement. Each installment carries its `installmentPlanId` and
//! `installmentNumber`; it is deleted, restored and erased only with the whole plan, and keeps its
//! amount, direction and date.

use std::collections::HashSet;
use std::ffi::c_int;

use chrono::{Months, NaiveDate, Utc};
use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Value, json};
use uuid::Uuid;

use super::capture::Role;
use super::classification;
use super::hard_delete;
use super::operation::{
    OperationRequest, OperationSpec, currency_minor_units, currency_supported, decimal_number,
    failure, project_payload, query_bool, request_body, route_uuid, success, value_decimal,
};
use super::persistence::{DeletionOutcome, RecordTransaction, StoreError};
use super::search::applicable_rate;
use super::statement::{self, BillingCycle};
use super::transfer::LegStep;
use super::validation;
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_CONFLICT, FORTUNA_STATUS_CREATED,
    FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_OK, INTERNAL_ERROR,
    serialize,
};

const PLANS: &str = "installment-plans";
const TRANSACTIONS: &str = "transactions";
const CARDS: &str = "credit-cards";
const CATEGORIES: &str = "categories";

const RECORDED: &str = "Installment plan recorded successfully.";
const RETRIEVED: &str = "Installment plan retrieved successfully.";
const DELETED: &str = "Installment plan deleted successfully.";
const RESTORED: &str = "Installment plan restored successfully.";
const NOT_FOUND: &str = "Installment plan not found.";
const CARD_NOT_FOUND: &str = "Credit card not found.";
const CATEGORY_NOT_FOUND: &str = "Category not found.";
const CURRENCY_NOT_SUPPORTED: &str = "Currency is not supported.";
const RATE_UNAVAILABLE: &str = "No exchange rate is available for the purchase date.";
const AMOUNT_TOO_SMALL: &str = "The total is too small to create positive installments.";
const SETTLED_STATEMENT_FROZEN: &str =
    "An installment belongs to a settled statement whose composition is frozen.";
const RESTORE_REQUIRES_SOFT_DELETION: &str =
    "Installment plan must be soft-deleted before it can be restored.";
/// `TransactionMessages.InstallmentFieldsRestricted`.
const FIELDS_RESTRICTED: &str =
    "An installment permits changes only to Description, CategoryId, Counterparty, and Tags.";

/// The fields of a transaction only an installment plan sets; a client value is dropped.
const MEMBER_FIELDS: &[&str] = &["installmentPlanId", "installmentNumber"];

/// Answers the `/api/installment-plans` routes.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    if operation.method == "POST" && operation.path == "/api/installment-plans" {
        return record(core, operation, request, user_id, timestamp);
    }
    let Some(id) = route_uuid(request, "id") else {
        return failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND);
    };
    let answer = match (operation.method, operation.path) {
        ("GET", "/api/installment-plans/{id}") => {
            return read(
                core,
                operation,
                user_id,
                id,
                query_bool(request, "includeDeleted"),
            );
        }
        ("DELETE", "/api/installment-plans/{id}") => {
            core.store.write(user_id, timestamp, |records| {
                let Some(plan) = records.get(PLANS, id)? else {
                    return Ok(None);
                };
                let installments = installments(records, id)?;
                if statement::frozen(records, &installments)? {
                    return Ok(Some((FORTUNA_STATUS_CONFLICT, SETTLED_STATEMENT_FROZEN)));
                }
                cascade(records, &plan, &installments, true)?;
                Ok(Some((FORTUNA_STATUS_OK, DELETED)))
            })
        }
        ("POST", "/api/installment-plans/{id}/restore") => {
            core.store.write(user_id, timestamp, |records| {
                let Some(plan) = records.get(PLANS, id)? else {
                    return Ok(None);
                };
                let installments = installments(records, id)?;
                // As the HTTP host, which restores through the first installment.
                if !installments.first().is_some_and(is_deleted) {
                    return Ok(Some((
                        FORTUNA_STATUS_CONFLICT,
                        RESTORE_REQUIRES_SOFT_DELETION,
                    )));
                }
                if statement::frozen(records, &installments)? {
                    return Ok(Some((FORTUNA_STATUS_CONFLICT, SETTLED_STATEMENT_FROZEN)));
                }
                cascade(records, &plan, &installments, false)?;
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
    let errors = validation::installment_plan_errors(&body, Utc::now().date_naive());
    if !errors.is_empty() {
        return (
            FORTUNA_STATUS_BAD_REQUEST,
            serialize(&DataOutput::<Value>::failures(errors)),
        );
    }
    let (Some(card_id), Some(category_id), Some(total), Some(count), Some(purchased_on)) = (
        uuid(&body["creditCardId"]),
        uuid(&body["categoryId"]),
        value_decimal(&body["totalAmount"]),
        body["installmentCount"]
            .as_i64()
            .and_then(|count| u32::try_from(count).ok()),
        date(&body["purchasedOn"]),
    ) else {
        // The validator has already required each of them.
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let counterparty = body["counterparty"]
        .as_str()
        .map(str::trim)
        .filter(|name| !name.is_empty())
        .map(str::to_owned);

    let recorded = core.store.write(user_id, timestamp, |records| {
        let Some(card) = records
            .get(CARDS, card_id)?
            .filter(|card| !is_deleted(card))
        else {
            return Ok(Err((FORTUNA_STATUS_NOT_FOUND, CARD_NOT_FOUND)));
        };
        if records
            .get(CATEGORIES, category_id)?
            .filter(|category| !is_deleted(category))
            .is_none()
        {
            return Ok(Err((FORTUNA_STATUS_NOT_FOUND, CATEGORY_NOT_FOUND)));
        }
        let card_currency = currency_of(&card["currencyCode"]);
        let source_currency = body["currencyCode"]
            .as_str()
            .map(currency_of_text)
            .filter(|code| !code.is_empty())
            .unwrap_or_else(|| card_currency.clone());

        // In another currency the total is converted at the purchase date's rate, and each
        // installment keeps its share of the original total.
        let mut conversion = None;
        let mut billed_total = total;
        if source_currency != card_currency {
            if !currency_supported(&source_currency) {
                return Ok(Err((FORTUNA_STATUS_BAD_REQUEST, CURRENCY_NOT_SUPPORTED)));
            }
            let rates = records.records("exchange-rates", false)?;
            let Some(rate) = applicable_rate(
                &rates,
                &source_currency,
                &card_currency,
                &purchased_on.to_string(),
            ) else {
                return Ok(Err((FORTUNA_STATUS_CONFLICT, RATE_UNAVAILABLE)));
            };
            let (Some(factor), Some(rate_date)) =
                (value_decimal(&rate["rate"]), rate["rateDate"].as_str())
            else {
                return Err(StoreError);
            };
            billed_total = (total * factor).round_dp_with_strategy(
                currency_minor_units(&card_currency),
                RoundingStrategy::MidpointAwayFromZero,
            );
            conversion = Some((factor, rate_date.to_owned()));
        }
        let Some(billed) = split(billed_total, count, currency_minor_units(&card_currency)) else {
            return Ok(Err((FORTUNA_STATUS_BAD_REQUEST, AMOUNT_TOO_SMALL)));
        };
        let original = match conversion {
            Some(_) => match split(total, count, currency_minor_units(&source_currency)) {
                Some(amounts) => Some(amounts),
                None => return Ok(Err((FORTUNA_STATUS_BAD_REQUEST, AMOUNT_TOO_SMALL))),
            },
            None => None,
        };
        let Some((closing_day, due_day)) = statement::cycle_days(&card) else {
            return Err(StoreError);
        };
        let Some(mut cycle) = BillingCycle::containing(purchased_on, closing_day, due_day) else {
            return Err(StoreError);
        };

        // The split brings the total to the card currency's minor unit; the plan records that
        // total so it always equals the sum of its installments (BR-10).
        let plan_id = Uuid::new_v4();
        let plan = records.insert(
            Role::Id,
            PLANS,
            json!({
                "id": plan_id,
                "creditCardId": card_id,
                "totalAmount": decimal_number(billed.iter().copied().sum()),
                "installmentCount": count,
                "purchasedOn": purchased_on.to_string(),
            }),
        )?;
        let mut stored = Vec::new();
        for (index, amount) in billed.iter().enumerate() {
            // FR-TX-20: each installment goes to the cycle after the previous one, on the same
            // day of the month when that day is inside its cycle, else on the cycle's edge.
            if index > 0 {
                cycle = cycle.next(closing_day, due_day).ok_or(StoreError)?;
            }
            let months = u32::try_from(index).map_err(|_| StoreError)?;
            let same_day = purchased_on
                .checked_add_months(Months::new(months))
                .ok_or(StoreError)?;
            let occurred_on = same_day.clamp(cycle.period_start, cycle.period_end);
            let mut installment = json!({
                "creditCardId": card_id,
                "financialAccountId": null,
                "categoryId": category_id,
                "currencyCode": card_currency,
                "direction": 1,
                "amount": decimal_number(*amount),
                "occurredOn": occurred_on.to_string(),
                "description": null,
                "counterparty": counterparty,
                "tags": [],
                "installmentPlanId": plan_id,
                "installmentNumber": index + 1,
            });
            if let (Some((rate, rate_date)), Some(original)) = (&conversion, &original) {
                installment["originalAmount"] = Value::Number(decimal_number(original[index]));
                installment["originalCurrencyCode"] = Value::String(source_currency.clone());
                installment["appliedRate"] = Value::Number(decimal_number(*rate));
                installment["rateDate"] = Value::String(rate_date.clone());
            }
            let link = classification::counterparty_link(&mut installment, true)
                .map_err(|_| StoreError)?;
            classification::apply_counterparty_link(records, &mut installment, link)?;
            statement::assign(records, &mut installment)?;
            stored.push(records.insert(Role::Charge(index + 1), TRANSACTIONS, installment)?);
        }
        Ok(Ok(snapshot(&plan, &stored, &card_currency)))
    });
    match recorded {
        Ok(Ok(plan)) => success(
            FORTUNA_STATUS_CREATED,
            project_payload(operation.response_schema, &plan),
            RECORDED,
        ),
        Ok(Err((status, error))) => failure(status, error),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `InstallmentPlan.TrySplit`: `count` installments in `digits` decimal places adding up to
/// `total`, the first taking the remainder; `None` when one would not be positive.
fn split(total: Decimal, count: u32, digits: u32) -> Option<Vec<Decimal>> {
    if total <= Decimal::ZERO || count < 2 || digits > 4 {
        return None;
    }
    // A total finer than the currency's minor unit would leak the excess into the first
    // installment, so the total is brought to the currency scale before splitting.
    let total = total.round_dp_with_strategy(digits, RoundingStrategy::MidpointAwayFromZero);
    let regular =
        (total / Decimal::from(count)).round_dp_with_strategy(digits, RoundingStrategy::ToZero);
    if regular <= Decimal::ZERO {
        return None;
    }
    let mut amounts = vec![regular; usize::try_from(count).ok()?];
    amounts[0] = total - regular * Decimal::from(count - 1);
    Some(amounts)
}

fn read(
    core: &Core,
    operation: OperationSpec,
    user_id: Uuid,
    id: Uuid,
    include_deleted: bool,
) -> (c_int, String) {
    let found = core.store.read(user_id, |records| {
        let Some(plan) = records.get(PLANS, id)? else {
            return Ok(None);
        };
        if is_deleted(&plan) && !include_deleted {
            return Ok(None);
        }
        let card = match uuid(&plan["creditCardId"]) {
            Some(card) => records.get(CARDS, card)?,
            None => None,
        };
        let currency = card.map_or_else(String::new, |card| currency_of(&card["currencyCode"]));
        Ok(Some(snapshot(
            &plan,
            &installments(records, id)?,
            &currency,
        )))
    });
    match found {
        Ok(Some(plan)) => success(
            FORTUNA_STATUS_OK,
            project_payload(operation.response_schema, &plan),
            RETRIEVED,
        ),
        Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `EfInstallmentPlanStore.Snapshot`: the plan with its installments in order.
fn snapshot(plan: &Value, installments: &[Value], currency: &str) -> Value {
    let converted: Vec<&Value> = installments
        .iter()
        .filter(|installment| !installment["originalAmount"].is_null())
        .collect();
    let original_total = (!converted.is_empty()).then(|| {
        decimal_number(
            converted
                .iter()
                .filter_map(|installment| value_decimal(&installment["originalAmount"]))
                .sum(),
        )
    });
    let first = installments.first();
    let of_first = |name: &str| first.map_or(Value::Null, |first| first[name].clone());
    let mut snapshot = plan.clone();
    snapshot["currencyCode"] = json!(currency);
    snapshot["originalTotalAmount"] = json!(original_total);
    snapshot["originalCurrencyCode"] = of_first("originalCurrencyCode");
    snapshot["appliedRate"] = of_first("appliedRate");
    snapshot["rateDate"] = of_first("rateDate");
    snapshot["installments"] = installments
        .iter()
        .map(|installment| {
            json!({
                "transactionId": installment["id"],
                "number": installment["installmentNumber"],
                "amount": installment["amount"],
                "currencyCode": currency,
                "originalAmount": installment["originalAmount"],
                "originalCurrencyCode": installment["originalCurrencyCode"],
                "appliedRate": installment["appliedRate"],
                "rateDate": installment["rateDate"],
                "occurredOn": installment["occurredOn"],
                "statementId": installment["statementId"],
                "isLateArriving": installment["isLateArriving"].as_bool().unwrap_or(false),
                "isDeleted": is_deleted(installment),
            })
        })
        .collect();
    snapshot
}

/// Takes `step` on transaction `id` and, when it is an installment, on the whole plan with it,
/// as `EfTransactionStore` does. `None` when `id` is not an installment.
pub(crate) fn member_lifecycle(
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
        let Some(plan_id) = uuid(&transaction["installmentPlanId"]) else {
            return Ok(None);
        };
        let Some(plan) = records.get(PLANS, plan_id)? else {
            return Ok(None);
        };
        let installments = installments(records, plan_id)?;
        match step {
            LegStep::Delete => {
                if statement::frozen(records, &installments)? {
                    return Ok(Some(DeletionOutcome::Frozen));
                }
                cascade(records, &plan, &installments, true)?;
            }
            LegStep::Restore => {
                if !is_deleted(&transaction) {
                    return Ok(Some(DeletionOutcome::NotSoftDeleted));
                }
                if statement::frozen(records, &installments)? {
                    return Ok(Some(DeletionOutcome::Frozen));
                }
                cascade(records, &plan, &installments, false)?;
            }
            LegStep::HardDelete => {
                if !is_deleted(&plan) || !installments.iter().all(is_deleted) {
                    return Ok(Some(DeletionOutcome::NotSoftDeleted));
                }
                if statement::frozen(records, &installments)? {
                    return Ok(Some(DeletionOutcome::Frozen));
                }
                // As `EfTransactionStore.HardDeleteAsync`: the plan, every installment and their
                // attachments go together.
                let mut erasure = hard_delete::Erasure::default();
                let mut ids = HashSet::new();
                for installment in &installments {
                    let id = record_id(installment).ok_or(StoreError)?;
                    erasure.add(TRANSACTIONS, id);
                    ids.insert(id);
                }
                erasure.add(PLANS, plan_id);
                erasure.add_attachments_of(records, &ids)?;
                return erasure.erase(records).map(Some);
            }
        }
        Ok(Some(DeletionOutcome::Changed))
    })
}

/// The refusal a transaction update gets when transaction `id` is a live installment and the
/// update changes its amount, direction or date.
pub(crate) fn member_update_refusal(
    core: &Core,
    user_id: Uuid,
    id: Uuid,
    body: &Value,
) -> Result<Option<&'static str>, StoreError> {
    let Some(installment) = core.store.get_record(user_id, TRANSACTIONS, id, false)? else {
        return Ok(None);
    };
    if installment["installmentPlanId"].is_null() {
        return Ok(None);
    }
    let changed = value_decimal(&body["amount"]) != value_decimal(&installment["amount"])
        || body["direction"].as_i64() != installment["direction"].as_i64()
        || date(&body["occurredOn"]) != date(&installment["occurredOn"]);
    Ok(changed.then_some(FIELDS_RESTRICTED))
}

/// Drops the fields only an installment plan sets from a transaction create or update `body`.
pub(crate) fn drop_member_fields(body: &mut Value) {
    if let Some(object) = body.as_object_mut() {
        for field in MEMBER_FIELDS {
            object.remove(*field);
        }
    }
}

/// Soft-deletes (`deleted`) or restores the plan and every installment together, auditing each
/// one whose state changes.
fn cascade(
    records: &RecordTransaction<'_>,
    plan: &Value,
    installments: &[Value],
    deleted: bool,
) -> Result<(), StoreError> {
    let operation = if deleted { "Delete" } else { "Restore" };
    let parts = std::iter::once((PLANS, plan)).chain(
        installments
            .iter()
            .map(|installment| (TRANSACTIONS, installment)),
    );
    for (resource, record) in parts {
        if is_deleted(record) != deleted {
            let mut record = record.clone();
            record["isDeleted"] = Value::Bool(deleted);
            records.replace(resource, &record, operation)?;
        }
    }
    Ok(())
}

/// Plan `plan_id`'s installments, deleted or not, by number.
fn installments(records: &RecordTransaction<'_>, plan_id: Uuid) -> Result<Vec<Value>, StoreError> {
    let mut installments: Vec<Value> = records
        .records(TRANSACTIONS, true)?
        .into_iter()
        .filter(|transaction| uuid(&transaction["installmentPlanId"]) == Some(plan_id))
        .collect();
    installments.sort_by_key(|installment| installment["installmentNumber"].as_i64());
    Ok(installments)
}

fn currency_of(value: &Value) -> String {
    value.as_str().map(currency_of_text).unwrap_or_default()
}

fn currency_of_text(code: &str) -> String {
    code.trim().to_ascii_uppercase()
}

fn date(value: &Value) -> Option<NaiveDate> {
    NaiveDate::parse_from_str(value.as_str()?.get(..10)?, "%Y-%m-%d").ok()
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

#[cfg(test)]
mod tests {
    use std::str::FromStr;

    use rust_decimal::Decimal;

    use super::split;

    fn amounts(total: &str, count: u32, digits: u32) -> Option<Vec<String>> {
        split(Decimal::from_str(total).unwrap(), count, digits)
            .map(|amounts| amounts.iter().map(ToString::to_string).collect())
    }

    #[test]
    fn given_a_total_when_split_then_the_first_installment_takes_the_remainder() {
        assert_eq!(
            Some(vec![
                "33.34".to_owned(),
                "33.33".to_owned(),
                "33.33".to_owned()
            ]),
            amounts("100", 3, 2)
        );
        // A total finer than the minor unit is rounded first, away from zero.
        assert_eq!(
            Some(vec!["5.01".to_owned(), "5.00".to_owned()]),
            amounts("10.005", 2, 2)
        );
        assert_eq!(
            Some(vec!["4".to_owned(), "3".to_owned(), "3".to_owned()]),
            amounts("10", 3, 0)
        );
        // Too small to give each installment a minor unit, or fewer than two.
        assert_eq!(None, amounts("0.02", 3, 2));
        assert_eq!(None, amounts("10", 1, 2));
        assert_eq!(None, amounts("0", 2, 2));
    }
}
