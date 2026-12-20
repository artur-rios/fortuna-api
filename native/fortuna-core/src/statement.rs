//! Credit-card statements (UC-20 … UC-23), ported from the HTTP host's `BillingCycle`,
//! `CreditCardStatement`, `CreditCardStatementResolver` and `EfCreditCardStatementStore` with the
//! same rules, messages and statuses (#200).
//!
//! Every card charge belongs to the statement of its billing cycle (`statementId`), created on
//! first use; one that arrives for a settled cycle goes to the next open statement and is marked
//! `isLateArriving`. A statement is open, closed or settled. Settling pays it with a transfer from
//! an account, carries any unpaid rest to the next statement that is not settled, and freezes its
//! composition: its charges can no longer be repriced, moved or deleted.

use std::cmp::Ordering;
use std::ffi::c_int;

use chrono::{Datelike, Duration, Months, NaiveDate, Utc};
use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Value, json};
use uuid::Uuid;

use super::capture::Role;
use super::operation::{
    OperationRequest, OperationSpec, currency_minor_units, decimal_number, failure, paginated,
    query_value, request_body, route_uuid, success, value_decimal,
};
use super::persistence::{RecordTransaction, StoreError};
use super::search::applicable_rate;
use super::transfer;
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_CONFLICT,
    FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_OK, INTERNAL_ERROR,
    serialize,
};

pub(crate) const STATEMENTS: &str = "statements";
const TRANSACTIONS: &str = "transactions";
const TRANSFERS: &str = "transfers";
const CARDS: &str = "credit-cards";
const ACCOUNTS: &str = "accounts";

pub(crate) const OPEN: i64 = 1;
pub(crate) const CLOSED: i64 = 2;
pub(crate) const SETTLED: i64 = 3;

const CLOSED_SUCCESSFULLY: &str = "Credit card statement closed successfully.";
const RETRIEVED: &str = "Credit card statement retrieved successfully.";
const LISTED: &str = "Credit card statements listed successfully.";
const SETTLED_SUCCESSFULLY: &str = "Credit card statement settled successfully.";
const NOT_FOUND: &str = "Credit card statement not found.";
const CARD_NOT_FOUND: &str = "Credit card not found.";
const ACCOUNT_NOT_FOUND: &str = "Financial account not found.";
const FROZEN: &str = "A settled credit card statement is frozen and cannot be recomputed.";
const STATEMENT_OPEN: &str =
    "An open credit card statement must be closed before it can be settled.";
const ALREADY_SETTLED: &str = "The credit card statement is already settled.";
const RATE_UNAVAILABLE: &str = "No exchange rate is available for the statement payment date.";
const CONVERTED_TOO_SMALL: &str =
    "The converted payment amount is too small for the card currency.";
/// `TransactionMessages.SettledStatementFrozen`.
pub(crate) const TRANSACTION_FROZEN: &str =
    "The transaction belongs to a settled statement whose composition is frozen.";

/// The fields of a transaction only statement assignment sets; a client value is dropped.
const ASSIGNMENT_FIELDS: &[&str] = &["statementId", "isLateArriving"];

/// `ListCreditCardStatementsQueryValidator`'s sort fields, lower-cased.
const SORT_FIELDS: &[&str] = &[
    "periodstart",
    "periodend",
    "closingdate",
    "duedate",
    "status",
    "purchasetotal",
    "amountdue",
    "createdat",
    "updatedat",
];

/// `BillingCycle`: the period a charge on `date` is billed in, for a card closing on
/// `closing_day` and due on `due_day` (each clamped to the month's last day).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct BillingCycle {
    pub(crate) period_start: NaiveDate,
    pub(crate) period_end: NaiveDate,
    pub(crate) due_date: NaiveDate,
}

impl BillingCycle {
    pub(crate) fn containing(date: NaiveDate, closing_day: u32, due_day: u32) -> Option<Self> {
        if !(1..=31).contains(&closing_day) || !(1..=31).contains(&due_day) {
            return None;
        }
        let mut closing = in_month(date, closing_day);
        if date > closing {
            closing = in_month(date.checked_add_months(Months::new(1))?, closing_day);
        }
        let previous = closing.checked_sub_months(Months::new(1))?;
        let period_start = in_month(previous, closing_day) + Duration::days(1);
        let due_month = if due_day > closing_day {
            closing
        } else {
            closing.checked_add_months(Months::new(1))?
        };
        let mut due_date = in_month(due_month, due_day);
        if due_date <= closing {
            // Clamping a late due day to a short month can land it on (or before) the closing
            // date, e.g. closing 30 / due 31 in April; the bill is then due the following month.
            due_date = in_month(due_month.checked_add_months(Months::new(1))?, due_day);
        }
        Some(Self {
            period_start,
            period_end: closing,
            due_date,
        })
    }

    pub(crate) fn next(self, closing_day: u32, due_day: u32) -> Option<Self> {
        Self::containing(self.period_end + Duration::days(1), closing_day, due_day)
    }
}

/// `day` of `date`'s month, clamped to the month's last day.
fn in_month(date: NaiveDate, day: u32) -> NaiveDate {
    (1..=day)
        .rev()
        .find_map(|day| NaiveDate::from_ymd_opt(date.year(), date.month(), day))
        .unwrap_or(date)
}

/// Answers the statement routes: `/api/statements/{id}`, its `close` and `settle`, and
/// `GET /api/credit-cards/{id}/statements`.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let id = route_uuid(request, "id");
    match (operation.method, operation.path) {
        ("GET", "/api/credit-cards/{id}/statements") => match id {
            Some(card) => list(core, request, user_id, card),
            None => failure(FORTUNA_STATUS_NOT_FOUND, CARD_NOT_FOUND),
        },
        ("GET", "/api/statements/{id}") => {
            let Some(id) = id else {
                return failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND);
            };
            let found = core.store.read(user_id, |records| {
                let Some((statement, card)) = live_statement(records, id)? else {
                    return Ok(None);
                };
                output(records, &statement, &card).map(Some)
            });
            match found {
                Ok(Some(statement)) => success(FORTUNA_STATUS_OK, statement, RETRIEVED),
                Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
                Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
            }
        }
        ("POST", "/api/statements/{id}/close") => match id {
            Some(id) => close(core, user_id, id, timestamp),
            None => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
        },
        ("POST", "/api/statements/{id}/settle") => settle(core, request, user_id, id, timestamp),
        _ => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
    }
}

fn close(core: &Core, user_id: Uuid, id: Uuid, timestamp: &str) -> (c_int, String) {
    let closed = core.store.write(user_id, timestamp, |records| {
        let Some((mut statement, card)) = live_statement(records, id)? else {
            return Ok(Err((FORTUNA_STATUS_NOT_FOUND, NOT_FOUND)));
        };
        match statement["status"].as_i64() {
            Some(SETTLED) => return Ok(Err((FORTUNA_STATUS_CONFLICT, FROZEN))),
            Some(OPEN) => {
                statement["status"] = json!(CLOSED);
                records.replace(STATEMENTS, &statement, "Update")?;
                statement = records.get(STATEMENTS, id)?.ok_or(StoreError)?;
            }
            _ => {}
        }
        let output = output(records, &statement, &card)?;
        Ok(Ok(json!({
            "id": output["id"],
            "creditCardId": output["creditCardId"],
            "periodStart": output["periodStart"],
            "periodEnd": output["periodEnd"],
            "closingDate": output["closingDate"],
            "dueDate": output["dueDate"],
            "status": output["status"],
            "purchaseTotal": output["purchaseTotal"],
            "amountDue": output["amountDue"],
        })))
    });
    match closed {
        Ok(Ok(statement)) => success(FORTUNA_STATUS_OK, statement, CLOSED_SUCCESSFULLY),
        Ok(Err((status, error))) => failure(status, error),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn settle(
    core: &Core,
    request: &OperationRequest,
    user_id: Uuid,
    id: Option<Uuid>,
    timestamp: &str,
) -> (c_int, String) {
    let body = request_body(request);
    let errors = settlement_errors(id, &body, Utc::now().date_naive());
    if !errors.is_empty() {
        return (
            FORTUNA_STATUS_BAD_REQUEST,
            serialize(&DataOutput::<Value>::failures(errors)),
        );
    }
    let (Some(id), Some(account), Some(amount), Some(payment_date)) = (
        id,
        uuid(&body["financialAccountId"]),
        value_decimal(&body["amount"]),
        body["paymentDate"].as_str(),
    ) else {
        // The validator has already required each of them.
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let paid = core.store.write(user_id, timestamp, |records| {
        pay(records, id, account, amount, payment_date, Role::Transfer)
    });
    match paid {
        Ok(Ok(settlement)) => success(FORTUNA_STATUS_OK, settlement, SETTLED_SUCCESSFULLY),
        Ok(Err((status, error))) => failure(status, error),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `SettleCreditCardStatementCommandValidator`'s messages for a settle body, in its order.
fn settlement_errors(id: Option<Uuid>, body: &Value, today: NaiveDate) -> Vec<String> {
    let mut errors = Vec::new();
    if id.is_none_or(|id| id.is_nil()) {
        errors.push("StatementId is required.");
    }
    if uuid(&body["financialAccountId"]).is_none_or(|id| id.is_nil()) {
        errors.push("FinancialAccountId is required.");
    }
    let amount = value_decimal(&body["amount"]).unwrap_or_default();
    if amount <= Decimal::ZERO {
        errors.push("Amount must be greater than zero.");
    } else if !fits_money(amount) {
        errors.push("Amount must contain at most 15 whole and 4 decimal digits.");
    }
    match date(&body["paymentDate"]) {
        None => errors.push("PaymentDate is required."),
        Some(paid_on) if paid_on > today + Duration::days(1) => {
            errors.push("PaymentDate cannot be more than one day in the future.");
        }
        Some(_) => {}
    }
    errors.into_iter().map(str::to_owned).collect()
}

/// Pays statement `id` with `amount` from account `account_id` on `payment_date`, as
/// `EfCreditCardStatementStore.SettleAsync` does: an expense on the account and an earning on the
/// card, paired as a transfer that plays `transfer_role` in the write; the statement is settled
/// by the earning, and what the payment leaves unpaid carries to the next statement that is not
/// settled. Answers the settlement, or the refusal's status and message.
pub(crate) fn pay(
    records: &RecordTransaction<'_>,
    id: Uuid,
    account_id: Uuid,
    amount: Decimal,
    payment_date: &str,
    transfer_role: Role<'_>,
) -> Result<Result<Value, (c_int, &'static str)>, StoreError> {
    let Some((mut statement, card)) = live_statement(records, id)? else {
        return Ok(Err((FORTUNA_STATUS_NOT_FOUND, NOT_FOUND)));
    };
    match statement["status"].as_i64() {
        Some(OPEN) => return Ok(Err((FORTUNA_STATUS_CONFLICT, STATEMENT_OPEN))),
        Some(SETTLED) => return Ok(Err((FORTUNA_STATUS_CONFLICT, ALREADY_SETTLED))),
        _ => {}
    }
    let Some(account) = records
        .get(ACCOUNTS, account_id)?
        .filter(|account| !is_deleted(account))
    else {
        return Ok(Err((FORTUNA_STATUS_NOT_FOUND, ACCOUNT_NOT_FOUND)));
    };
    let account_currency = currency_of(&account);
    let card_currency = currency_of(&card);
    let mut conversion = None;
    let mut applied = amount;
    if account_currency != card_currency {
        let rates = records.records("exchange-rates", false)?;
        let Some(rate) = applicable_rate(&rates, &account_currency, &card_currency, payment_date)
        else {
            return Ok(Err((FORTUNA_STATUS_CONFLICT, RATE_UNAVAILABLE)));
        };
        let (Some(factor), Some(rate_date)) =
            (value_decimal(&rate["rate"]), rate["rateDate"].as_str())
        else {
            return Err(StoreError);
        };
        applied = (amount * factor).round_dp_with_strategy(
            currency_minor_units(&card_currency),
            RoundingStrategy::MidpointAwayFromZero,
        );
        if applied <= Decimal::ZERO {
            return Ok(Err((FORTUNA_STATUS_BAD_REQUEST, CONVERTED_TOO_SMALL)));
        }
        conversion = Some((factor, rate_date.to_owned()));
    }

    let amount_due = amount_due(records, &statement)?;
    let category = transfer::transfers_category(records)?;
    let card_id = record_id(&card).ok_or(StoreError)?;
    let (transfer_id, outbound_id, inbound_id) = (Uuid::new_v4(), Uuid::new_v4(), Uuid::new_v4());
    let leg = |id: Uuid, holding: (&str, Uuid), currency: &str, direction: i64, value: Decimal| {
        let mut leg = json!({
            "id": id,
            "financialAccountId": null,
            "creditCardId": null,
            "categoryId": category,
            "currencyCode": currency,
            "direction": direction,
            "amount": decimal_number(value),
            "occurredOn": payment_date,
            "description": null,
            "counterparty": null,
            "tags": [],
            "isTransfer": true,
            "transferId": transfer_id,
        });
        leg[holding.0] = json!(holding.1);
        leg
    };
    records.insert(
        Role::Outbound,
        TRANSACTIONS,
        leg(
            outbound_id,
            ("financialAccountId", account_id),
            &account_currency,
            1,
            amount,
        ),
    )?;
    // The card-side leg settles the statement and is never part of one.
    let mut inbound = leg(
        inbound_id,
        ("creditCardId", card_id),
        &card_currency,
        2,
        applied,
    );
    if let Some((rate, rate_date)) = &conversion {
        inbound["originalAmount"] = Value::Number(decimal_number(amount));
        inbound["originalCurrencyCode"] = Value::String(account_currency.clone());
        inbound["appliedRate"] = Value::Number(decimal_number(*rate));
        inbound["rateDate"] = Value::String(rate_date.clone());
    }
    records.insert(Role::Inbound, TRANSACTIONS, inbound)?;
    let applied_rate = conversion.as_ref().map(|(rate, _)| decimal_number(*rate));
    let rate_date = conversion.as_ref().map(|(_, date)| date.clone());
    records.insert(
        transfer_role,
        TRANSFERS,
        json!({
            "id": transfer_id,
            "outboundTransactionId": outbound_id,
            "inboundTransactionId": inbound_id,
            "originFinancialAccountId": account_id,
            "destinationCreditCardId": card_id,
            "destinationStatementId": id,
            "outboundAmount": decimal_number(amount),
            "outboundCurrencyCode": account_currency,
            "inboundAmount": decimal_number(applied),
            "inboundCurrencyCode": card_currency,
            "appliedRate": applied_rate,
            "rateDate": rate_date,
            "occurredOn": payment_date,
        }),
    )?;

    let remaining = (amount_due - applied).max(Decimal::ZERO);
    let credit = (applied - amount_due).max(Decimal::ZERO);
    let mut carry_id = None;
    if remaining > Decimal::ZERO {
        let mut carry = carry_statement(records, &statement, &card)?;
        let previous = value_decimal(&carry["previousBalance"]).unwrap_or_default();
        carry["previousBalance"] = Value::Number(decimal_number(previous + remaining));
        records.replace(STATEMENTS, &carry, "Update")?;
        carry_id = record_id(&carry);
    }
    statement["status"] = json!(SETTLED);
    statement["settlementTransactionId"] = json!(inbound_id);
    records.replace(STATEMENTS, &statement, "Update")?;

    Ok(Ok(json!({
        "id": id,
        "status": "Settled",
        "transferId": transfer_id,
        "outboundTransactionId": outbound_id,
        "inboundTransactionId": inbound_id,
        "financialAccountId": account_id,
        "creditCardId": card_id,
        "paymentAmount": decimal_number(amount),
        "paymentCurrencyCode": account_currency,
        "appliedAmount": decimal_number(applied),
        "creditCardCurrencyCode": card_currency,
        "statementAmountDue": decimal_number(amount_due),
        "remainingBalance": decimal_number(remaining),
        "carryStatementId": carry_id,
        "creditAmount": decimal_number(credit),
        "appliedRate": applied_rate,
        "rateDate": rate_date,
        "paymentDate": payment_date,
    })))
}

/// The first statement after `statement` that is not settled, created when its cycle has none.
fn carry_statement(
    records: &RecordTransaction<'_>,
    statement: &Value,
    card: &Value,
) -> Result<Value, StoreError> {
    let (closing_day, due_day) = cycle_days(card).ok_or(StoreError)?;
    let period_end = date(&statement["periodEnd"]).ok_or(StoreError)?;
    let mut cycle = BillingCycle::containing(period_end + Duration::days(1), closing_day, due_day)
        .ok_or(StoreError)?;
    loop {
        let carry = get_or_create(records, card, cycle)?;
        if carry["status"].as_i64() != Some(SETTLED) {
            return Ok(carry);
        }
        cycle = cycle.next(closing_day, due_day).ok_or(StoreError)?;
    }
}

fn list(core: &Core, request: &OperationRequest, user_id: Uuid, card_id: Uuid) -> (c_int, String) {
    let query = match ListQuery::bind(request) {
        Ok(query) => query,
        Err(errors) => {
            return (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failures(errors)),
            );
        }
    };
    let listed = core.store.read(user_id, |records| {
        let Some(card) = records
            .get(CARDS, card_id)?
            .filter(|card| !is_deleted(card))
        else {
            return Ok(None);
        };
        let mut statements = Vec::new();
        for statement in records.records(STATEMENTS, false)? {
            if uuid(&statement["creditCardId"]) != Some(card_id) {
                continue;
            }
            let output = output(records, &statement, &card)?;
            if query.matches(&statement) {
                statements.push(output);
            }
        }
        statements.sort_by(|left, right| query.order(left, right));
        Ok(Some(statements))
    });
    match listed {
        Ok(Some(statements)) => paginated(statements, request, LISTED),
        Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, CARD_NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `ListCreditCardStatementsRequest`, bound and validated.
struct ListQuery {
    status: Option<i64>,
    from: Option<NaiveDate>,
    to: Option<NaiveDate>,
    sort_by: String,
    descending: bool,
}

impl ListQuery {
    fn bind(request: &OperationRequest) -> Result<Self, Vec<String>> {
        let take = |name: &str| {
            query_value(request, name).filter(|value| {
                !value.is_null() && value.as_str().is_none_or(|text| !text.trim().is_empty())
            })
        };
        let mut malformed = Vec::new();
        let mut errors = Vec::new();
        let integer = |name: &str, malformed: &mut Vec<String>| -> Option<i64> {
            let value = take(name)?;
            let parsed = match value {
                Value::Number(number) => number.as_i64(),
                Value::String(text) => text.trim().parse().ok(),
                _ => None,
            };
            if parsed.is_none() {
                malformed.push(format!("{name}: The request is invalid."));
            }
            parsed
        };
        let page_number = integer("PageNumber", &mut malformed);
        let page_size = integer("PageSize", &mut malformed);
        // The status binds by name, as the host's enum binding does, or by number.
        let status = take("Status").map(|value| match value {
            Value::Number(number) => number.as_i64(),
            Value::String(text) => match text.trim().to_ascii_lowercase().as_str() {
                "open" => Some(OPEN),
                "closed" => Some(CLOSED),
                "settled" => Some(SETTLED),
                other => other.parse().ok(),
            },
            _ => None,
        });
        if status == Some(None) {
            malformed.push("Status: The request is invalid.".to_owned());
        }
        let mut dated = |name: &str| -> Option<NaiveDate> {
            let value = take(name)?;
            let parsed = date(value);
            if parsed.is_none() {
                malformed.push(format!("{name}: The request is invalid."));
            }
            parsed
        };
        let from = dated("From");
        let to = dated("To");
        let descending = match take("Descending") {
            None => true,
            Some(Value::Bool(flag)) => *flag,
            Some(Value::String(text)) => match text.trim().to_ascii_lowercase().as_str() {
                "true" => true,
                "false" => false,
                _ => {
                    malformed.push("Descending: The request is invalid.".to_owned());
                    true
                }
            },
            Some(_) => {
                malformed.push("Descending: The request is invalid.".to_owned());
                true
            }
        };
        if !malformed.is_empty() {
            return Err(malformed);
        }
        let sort_by = take("SortBy")
            .and_then(Value::as_str)
            .map_or("PeriodStart", str::trim)
            .to_owned();

        if page_number.is_some_and(|number| number < 1) {
            errors.push("PageNumber must be at least 1.".to_owned());
        }
        if page_size.is_some_and(|size| size < 1) {
            errors.push("PageSize must be at least 1.".to_owned());
        }
        let status = status.flatten();
        if status.is_some_and(|status| !(OPEN..=SETTLED).contains(&status)) {
            errors.push("Status must be Open, Closed or Settled.".to_owned());
        }
        if from.zip(to).is_some_and(|(from, to)| from > to) {
            errors.push("From must be on or before To.".to_owned());
        }
        if !SORT_FIELDS.contains(&sort_by.to_ascii_lowercase().as_str()) {
            errors.push("SortBy is not supported.".to_owned());
        }
        if !errors.is_empty() {
            return Err(errors);
        }
        Ok(Self {
            status,
            from,
            to,
            sort_by: sort_by.to_ascii_lowercase(),
            descending,
        })
    }

    /// A statement matches when its period overlaps the requested range.
    fn matches(&self, statement: &Value) -> bool {
        let start = date(&statement["periodStart"]);
        let end = date(&statement["periodEnd"]);
        self.status
            .is_none_or(|status| statement["status"].as_i64() == Some(status))
            && self
                .from
                .is_none_or(|from| end.is_some_and(|end| end >= from))
            && self
                .to
                .is_none_or(|to| start.is_some_and(|start| start <= to))
    }

    fn order(&self, left: &Value, right: &Value) -> Ordering {
        let field = match self.sort_by.as_str() {
            "periodend" => "periodEnd",
            "closingdate" => "closingDate",
            "duedate" => "dueDate",
            "status" => "status",
            "purchasetotal" => "purchaseTotal",
            "amountdue" => "amountDue",
            "createdat" => "createdAt",
            "updatedat" => "updatedAt",
            _ => "periodStart",
        };
        let key = |statement: &Value| -> (Option<Decimal>, String) {
            let value = &statement[field];
            match field {
                "purchaseTotal" | "amountDue" => (value_decimal(value), String::new()),
                "status" => (None, status_rank(value).to_string()),
                _ => (None, value.as_str().unwrap_or_default().to_owned()),
            }
        };
        let ordering = key(left)
            .cmp(&key(right))
            .then_with(|| left["id"].as_str().cmp(&right["id"].as_str()));
        if self.descending {
            ordering.reverse()
        } else {
            ordering
        }
    }
}

fn status_rank(status: &Value) -> i64 {
    match status.as_str() {
        Some("Open") => OPEN,
        Some("Closed") => CLOSED,
        _ => SETTLED,
    }
}

/// `CreditCardStatementOutput`: the stored statement with its live charges and the totals they
/// make.
fn output(
    records: &RecordTransaction<'_>,
    statement: &Value,
    card: &Value,
) -> Result<Value, StoreError> {
    let id = record_id(statement).ok_or(StoreError)?;
    let mut charges: Vec<Value> = records
        .records(TRANSACTIONS, false)?
        .into_iter()
        .filter(|transaction| uuid(&transaction["statementId"]) == Some(id))
        .collect();
    charges.sort_by(|left, right| {
        let key = |transaction: &Value| {
            (
                transaction["occurredOn"]
                    .as_str()
                    .unwrap_or_default()
                    .to_owned(),
                transaction["createdAt"]
                    .as_str()
                    .unwrap_or_default()
                    .to_owned(),
                transaction["id"].as_str().unwrap_or_default().to_owned(),
            )
        };
        key(left).cmp(&key(right))
    });
    let (purchase_offset, due_offset) = offsets(records, id)?;
    let purchase_total = purchase_total(&charges) + purchase_offset;
    let decimal = |name: &str| value_decimal(&statement[name]).unwrap_or_default();
    let amount_due = decimal("previousBalance") - decimal("paymentsReceived")
        + purchase_total
        + decimal("foreignTaxTotal")
        + decimal("otherEntries")
        + due_offset;
    let number = |value: Decimal| Value::Number(decimal_number(value));
    Ok(json!({
        "id": id,
        "creditCardId": statement["creditCardId"],
        "currencyCode": currency_of(card),
        "periodStart": statement["periodStart"],
        "periodEnd": statement["periodEnd"],
        "closingDate": statement["closingDate"],
        "dueDate": statement["dueDate"],
        "previousBalance": number(decimal("previousBalance")),
        "paymentsReceived": number(decimal("paymentsReceived")),
        "purchaseTotal": number(purchase_total),
        "foreignTaxTotal": number(decimal("foreignTaxTotal")),
        "otherEntries": number(decimal("otherEntries")),
        "amountDue": number(amount_due),
        "status": match statement["status"].as_i64() {
            Some(OPEN) => "Open",
            Some(CLOSED) => "Closed",
            _ => "Settled",
        },
        "settlementTransactionId": statement["settlementTransactionId"],
        "createdAt": statement["createdAt"],
        "updatedAt": statement["updatedAt"],
        "transactions": charges.iter().map(|charge| json!({
            "id": charge["id"],
            "direction": if charge["direction"].as_i64() == Some(2) { "Earning" } else { "Expense" },
            "amount": charge["amount"],
            "occurredOn": charge["occurredOn"],
            "isLateArriving": charge["isLateArriving"].as_bool().unwrap_or(false),
            "originalAmount": charge["originalAmount"],
            "originalCurrencyCode": charge["originalCurrencyCode"],
            "appliedRate": charge["appliedRate"],
            "rateDate": charge["rateDate"],
            "createdAt": charge["createdAt"],
            "updatedAt": charge["updatedAt"],
        })).collect::<Vec<_>>(),
    }))
}

/// What a statement's live charges add to it: expenses less earnings.
pub(crate) fn purchase_total(charges: &[Value]) -> Decimal {
    charges.iter().fold(Decimal::ZERO, |total, charge| {
        let amount = value_decimal(&charge["amount"]).unwrap_or_default();
        if charge["direction"].as_i64() == Some(2) {
            total - amount
        } else {
            total + amount
        }
    })
}

pub(crate) fn amount_due(
    records: &RecordTransaction<'_>,
    statement: &Value,
) -> Result<Decimal, StoreError> {
    Ok(figures(records, statement)?.1)
}

/// The statement's purchase total, from its live charges, and its amount due.
pub(crate) fn figures(
    records: &RecordTransaction<'_>,
    statement: &Value,
) -> Result<(Decimal, Decimal), StoreError> {
    let id = record_id(statement).ok_or(StoreError)?;
    let charges: Vec<Value> = records
        .records(TRANSACTIONS, false)?
        .into_iter()
        .filter(|transaction| uuid(&transaction["statementId"]) == Some(id))
        .collect();
    let decimal = |name: &str| value_decimal(&statement[name]).unwrap_or_default();
    let (purchase_offset, due_offset) = offsets(records, id)?;
    let purchases = purchase_total(&charges) + purchase_offset;
    Ok((
        purchases,
        decimal("previousBalance") - decimal("paymentsReceived")
            + purchases
            + decimal("foreignTaxTotal")
            + decimal("otherEntries")
            + due_offset,
    ))
}

/// What a restored statement's archived totals differ by from its charges
/// (`archive_format::PURCHASE_TOTAL_OFFSET`, `AMOUNT_DUE_OFFSET`): zero for any other
/// statement. Served, settled and archived alike, so the three agree.
fn offsets(records: &RecordTransaction<'_>, id: Uuid) -> Result<(Decimal, Decimal), StoreError> {
    let extra = records.archive_extra(STATEMENTS, id)?;
    let offset = |name: &str| {
        extra
            .as_ref()
            .and_then(|extra| extra.get(name))
            .and_then(value_decimal)
            .unwrap_or_default()
    };
    Ok((
        offset(crate::archive_format::PURCHASE_TOTAL_OFFSET),
        offset(crate::archive_format::AMOUNT_DUE_OFFSET),
    ))
}

/// The live statement `id` and its live card.
fn live_statement(
    records: &RecordTransaction<'_>,
    id: Uuid,
) -> Result<Option<(Value, Value)>, StoreError> {
    let Some(statement) = records
        .get(STATEMENTS, id)?
        .filter(|record| !is_deleted(record))
    else {
        return Ok(None);
    };
    let card = match uuid(&statement["creditCardId"]) {
        Some(card) => records.get(CARDS, card)?.filter(|card| !is_deleted(card)),
        None => None,
    };
    Ok(card.map(|card| (statement, card)))
}

/// The card's live statement for `cycle`, created open when it has none.
fn get_or_create(
    records: &RecordTransaction<'_>,
    card: &Value,
    cycle: BillingCycle,
) -> Result<Value, StoreError> {
    let card_id = record_id(card).ok_or(StoreError)?;
    let start = cycle.period_start.to_string();
    let end = cycle.period_end.to_string();
    let existing = records
        .records(STATEMENTS, false)?
        .into_iter()
        .find(|statement| {
            uuid(&statement["creditCardId"]) == Some(card_id)
                && statement["periodStart"].as_str() == Some(start.as_str())
                && statement["periodEnd"].as_str() == Some(end.as_str())
        });
    match existing {
        Some(statement) => Ok(statement),
        None => insert(records, card_id, cycle),
    }
}

/// Stores a new open statement of card `card_id` for `cycle`, closing on its last day: the
/// card's statement for that closing date in the write.
pub(crate) fn insert(
    records: &RecordTransaction<'_>,
    card_id: Uuid,
    cycle: BillingCycle,
) -> Result<Value, StoreError> {
    let end = cycle.period_end.to_string();
    records.insert(
        Role::Statement {
            card: card_id,
            closing: cycle.period_end,
        },
        STATEMENTS,
        json!({
            "creditCardId": card_id,
            "periodStart": cycle.period_start.to_string(),
            "periodEnd": end,
            "closingDate": end,
            "dueDate": cycle.due_date.to_string(),
            "previousBalance": 0,
            "paymentsReceived": 0,
            "foreignTaxTotal": 0,
            "otherEntries": 0,
            "status": OPEN,
            "settlementTransactionId": null,
        }),
    )
}

/// `CreditCardStatementResolver.ResolveAsync`: the statement a charge on `occurred_on` belongs
/// to, and whether it arrives late — when its own cycle is settled it moves to the first later
/// statement that is still open.
fn resolve(
    records: &RecordTransaction<'_>,
    card: &Value,
    occurred_on: NaiveDate,
) -> Result<Option<(Uuid, bool)>, StoreError> {
    let Some((closing_day, due_day)) = cycle_days(card) else {
        return Ok(None);
    };
    let Some(mut cycle) = BillingCycle::containing(occurred_on, closing_day, due_day) else {
        return Ok(None);
    };
    let statement = get_or_create(records, card, cycle)?;
    if statement["status"].as_i64() != Some(SETTLED) {
        return Ok(record_id(&statement).map(|id| (id, false)));
    }
    loop {
        cycle = cycle.next(closing_day, due_day).ok_or(StoreError)?;
        let statement = get_or_create(records, card, cycle)?;
        if statement["status"].as_i64() == Some(OPEN) {
            return Ok(record_id(&statement).map(|id| (id, true)));
        }
    }
}

/// Assigns a new card charge `transaction` (not a transfer leg) to its statement, before it is
/// stored.
pub(crate) fn assign(
    records: &RecordTransaction<'_>,
    transaction: &mut Value,
) -> Result<(), StoreError> {
    if transfer::is_leg(transaction) {
        return Ok(());
    }
    let Some(card) = card_of(records, transaction)? else {
        return Ok(());
    };
    let Some(occurred_on) = date(&transaction["occurredOn"]) else {
        return Ok(());
    };
    if let Some((statement, late)) = resolve(records, &card, occurred_on)? {
        transaction["statementId"] = json!(statement);
        transaction["isLateArriving"] = json!(late);
    }
    Ok(())
}

/// What an update `body` does to stored transaction `id`'s statement, as `EfTransactionStore`
/// decides it: a settled statement's charge may not be repriced or moved to another cycle; one
/// that changes cycle, or was never assigned, moves to its new cycle's statement.
pub(crate) enum UpdatePlan {
    Keep,
    Frozen,
    Assign(Uuid, bool),
}

pub(crate) fn plan_update(
    records: &RecordTransaction<'_>,
    id: Uuid,
    body: &Value,
) -> Result<UpdatePlan, StoreError> {
    let Some(stored) = records
        .get(TRANSACTIONS, id)?
        .filter(|record| !is_deleted(record))
    else {
        return Ok(UpdatePlan::Keep);
    };
    let Some(card) = card_of(records, &stored)? else {
        return Ok(UpdatePlan::Keep);
    };
    let old_statement = match uuid(&stored["statementId"]) {
        Some(statement) => records.get(STATEMENTS, statement)?,
        None => None,
    };
    let (Some(old_date), Some(new_date)) = (date(&stored["occurredOn"]), date(&body["occurredOn"]))
    else {
        return Ok(UpdatePlan::Keep);
    };
    let signed_amount_changed = value_decimal(&stored["amount"]) != value_decimal(&body["amount"])
        || stored["direction"].as_i64() != body["direction"].as_i64();
    let cycle = |on: NaiveDate| {
        cycle_days(&card).and_then(|(closing, due)| BillingCycle::containing(on, closing, due))
    };
    let cycle_changed = cycle(old_date) != cycle(new_date);
    // A card-side transfer leg is a statement payment: it settles its statement and is never
    // part of one.
    let requires_assignment =
        !transfer::is_leg(&stored) && (old_statement.is_none() || cycle_changed);
    let settled = old_statement
        .as_ref()
        .is_some_and(|statement| statement["status"].as_i64() == Some(SETTLED));
    if settled && (signed_amount_changed || requires_assignment) {
        return Ok(UpdatePlan::Frozen);
    }
    if !requires_assignment {
        return Ok(UpdatePlan::Keep);
    }
    Ok(match resolve(records, &card, new_date)? {
        Some((statement, late)) => UpdatePlan::Assign(statement, late),
        None => UpdatePlan::Keep,
    })
}

/// `HasSettledStatementAsync`: whether any of `transactions` belongs to a settled statement or
/// settled one, which freezes it.
pub(crate) fn frozen(
    records: &RecordTransaction<'_>,
    transactions: &[Value],
) -> Result<bool, StoreError> {
    let statements = records.records(STATEMENTS, true)?;
    let settled = |statement: &Value| statement["status"].as_i64() == Some(SETTLED);
    Ok(transactions.iter().any(|transaction| {
        let id = transaction["id"].as_str();
        statements
            .iter()
            .filter(|statement| settled(statement))
            .any(|statement| {
                let holds = transaction["statementId"].is_string()
                    && statement["id"].as_str() == transaction["statementId"].as_str();
                let paid_by = id.is_some() && statement["settlementTransactionId"].as_str() == id;
                holds || paid_by
            })
    }))
}

/// Drops the fields only statement assignment sets from a transaction create or update `body`.
pub(crate) fn drop_assignment_fields(body: &mut Value) {
    if let Some(object) = body.as_object_mut() {
        for field in ASSIGNMENT_FIELDS {
            object.remove(*field);
        }
    }
}

/// Version 7: earlier versions stored card charges with no statement. Each one that is not a
/// transfer leg is assigned to its cycle's statement once, as it would have been on creation;
/// the charges' own timestamps are kept.
pub(crate) fn assign_unassigned(records: &RecordTransaction<'_>) -> Result<(), StoreError> {
    let mut charges: Vec<Value> = records
        .records(TRANSACTIONS, true)?
        .into_iter()
        .filter(|transaction| {
            transaction["creditCardId"].is_string()
                && transaction["statementId"].is_null()
                && !transfer::is_leg(transaction)
        })
        .collect();
    charges.sort_by(|left, right| {
        left["occurredOn"]
            .as_str()
            .cmp(&right["occurredOn"].as_str())
    });
    for mut charge in charges {
        assign(records, &mut charge)?;
        if charge["statementId"].is_string() {
            records.rewrite_keeping_timestamp(TRANSACTIONS, &charge)?;
        }
    }
    Ok(())
}

fn card_of(
    records: &RecordTransaction<'_>,
    transaction: &Value,
) -> Result<Option<Value>, StoreError> {
    match uuid(&transaction["creditCardId"]) {
        Some(card) => records.get(CARDS, card),
        None => Ok(None),
    }
}

pub(crate) fn cycle_days(card: &Value) -> Option<(u32, u32)> {
    let day = |name: &str| {
        card[name]
            .as_u64()
            .or_else(|| {
                card[name]
                    .as_str()
                    .and_then(|text| text.trim().parse().ok())
            })
            .and_then(|day| u32::try_from(day).ok())
    };
    Some((day("closingDay")?, day("dueDay")?))
}

fn currency_of(record: &Value) -> String {
    record["currencyCode"]
        .as_str()
        .unwrap_or_default()
        .trim()
        .to_ascii_uppercase()
}

/// The monetary storage precision (19, 4): at most 15 whole and 4 decimal digits.
fn fits_money(amount: Decimal) -> bool {
    amount.scale() <= 4 && amount.trunc().abs() < Decimal::from(1_000_000_000_000_000_i64)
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
    use chrono::NaiveDate;

    use super::BillingCycle;

    fn day(text: &str) -> NaiveDate {
        NaiveDate::parse_from_str(text, "%Y-%m-%d").unwrap()
    }

    fn cycle(on: &str, closing: u32, due: u32) -> (String, String, String) {
        let cycle = BillingCycle::containing(day(on), closing, due).unwrap();
        (
            cycle.period_start.to_string(),
            cycle.period_end.to_string(),
            cycle.due_date.to_string(),
        )
    }

    #[test]
    fn given_dates_around_the_closing_day_when_cycled_then_they_fall_in_the_http_hosts_cycles() {
        let expected =
            |start: &str, end: &str, due: &str| (start.to_owned(), end.to_owned(), due.to_owned());
        assert_eq!(
            expected("2026-02-06", "2026-03-05", "2026-03-15"),
            cycle("2026-03-01", 5, 15)
        );
        assert_eq!(
            expected("2026-02-06", "2026-03-05", "2026-03-15"),
            cycle("2026-03-05", 5, 15)
        );
        assert_eq!(
            expected("2026-03-06", "2026-04-05", "2026-04-15"),
            cycle("2026-03-06", 5, 15)
        );
        // A due day on or before the closing day is in the following month.
        assert_eq!(
            expected("2026-02-26", "2026-03-25", "2026-04-05"),
            cycle("2026-03-01", 25, 5)
        );
        // A closing day past the month's end is clamped to it.
        assert_eq!(
            expected("2026-02-01", "2026-02-28", "2026-03-10"),
            cycle("2026-02-28", 31, 10)
        );
        // A due day clamped onto the closing date moves to the following month.
        assert_eq!(
            expected("2026-03-31", "2026-04-30", "2026-05-31"),
            cycle("2026-04-30", 30, 31)
        );
        assert!(BillingCycle::containing(day("2026-03-01"), 0, 10).is_none());
        assert!(BillingCycle::containing(day("2026-03-01"), 5, 32).is_none());
    }

    #[test]
    fn given_a_cycle_when_the_next_is_asked_then_it_starts_the_day_after_it_closes() {
        let february = BillingCycle::containing(day("2026-02-10"), 31, 10).unwrap();
        let march = february.next(31, 10).unwrap();
        assert_eq!(day("2026-03-01"), march.period_start);
        assert_eq!(day("2026-03-31"), march.period_end);
        assert_eq!(day("2026-04-10"), march.due_date);
    }
}
