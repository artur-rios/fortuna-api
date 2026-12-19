//! Request validation the native core shares with the HTTP host, ported from its FluentValidation
//! validators with the same rules, order and messages (#201). A body is first checked for values
//! of the wrong shape, as the host's model binding does, and only a well-formed body is held to
//! the rules; either way every failure is listed.

use std::collections::HashSet;
use std::str::FromStr;

use chrono::{Duration, NaiveDate};
use rust_decimal::Decimal;
use serde_json::Value;
use uuid::Uuid;

/// `TagOptions.MaximumPerTransaction`'s default.
const MAXIMUM_TAGS: usize = 50;
/// The monetary storage precision (19, 4): at most 15 whole and 4 decimal digits.
const MONEY_SCALE: u32 = 4;

const INVALID_VALUE: &str = "The request is invalid.";

/// The shape each field of a transaction body must have, as the HTTP host binds it.
#[derive(Clone, Copy)]
enum Shape {
    Decimal,
    Date,
    Integer,
    Uuid,
    OptionalUuid,
    OptionalText,
    OptionalTextList,
}

const TRANSACTION_FIELDS: &[(&str, Shape)] = &[
    ("occurredOn", Shape::Date),
    ("amount", Shape::Decimal),
    ("direction", Shape::Integer),
    ("financialAccountId", Shape::OptionalUuid),
    ("creditCardId", Shape::OptionalUuid),
    ("categoryId", Shape::Uuid),
    ("currencyCode", Shape::OptionalText),
    ("description", Shape::OptionalText),
    ("counterparty", Shape::OptionalText),
    ("tags", Shape::OptionalTextList),
    ("ownerId", Shape::OptionalUuid),
];

const TRANSFER_FIELDS: &[(&str, Shape)] = &[
    ("originFinancialAccountId", Shape::Uuid),
    ("destinationFinancialAccountId", Shape::OptionalUuid),
    ("destinationStatementId", Shape::OptionalUuid),
    ("amount", Shape::Decimal),
    ("occurredOn", Shape::Date),
    ("ownerId", Shape::OptionalUuid),
];

/// The errors `RecordTransferCommandValidator` answers a transfer body with, or none.
pub(crate) fn transfer_errors(body: &Value, today: NaiveDate) -> Vec<String> {
    let malformed = malformed_fields(body, TRANSFER_FIELDS);
    if !malformed.is_empty() {
        return malformed;
    }
    let mut errors = Vec::new();
    if !present_uuid(body, "originFinancialAccountId") {
        errors.push("OriginFinancialAccountId is required.");
    }
    if present_uuid(body, "destinationFinancialAccountId")
        == present_uuid(body, "destinationStatementId")
    {
        errors.push(
            "Exactly one of DestinationFinancialAccountId or DestinationStatementId is required.",
        );
    }
    let uuid_of = |name: &str| text(body, name).and_then(|value| Uuid::from_str(value).ok());
    let origin = uuid_of("originFinancialAccountId").unwrap_or_default();
    if uuid_of("destinationFinancialAccountId").is_some_and(|destination| destination == origin) {
        errors.push("Origin and destination financial accounts must be different.");
    }
    let amount = body.get("amount").and_then(decimal).unwrap_or_default();
    if amount <= Decimal::ZERO {
        errors.push("Amount must be greater than zero.");
    } else if !fits_money_storage(amount) {
        errors.push("Amount must contain at most 15 whole and 4 decimal digits.");
    }
    match text(body, "occurredOn").and_then(date) {
        None => errors.push("OccurredOn is required."),
        Some(occurred_on) if occurred_on > today + Duration::days(1) => {
            errors.push("OccurredOn cannot be more than one day in the future.");
        }
        Some(_) => {}
    }
    if body.get("ownerId").is_some_and(|owner| !owner.is_null()) {
        errors.push("OwnerId cannot be supplied; ownership is fixed.");
    }
    errors.into_iter().map(str::to_owned).collect()
}

const INSTALLMENT_PLAN_FIELDS: &[(&str, Shape)] = &[
    ("creditCardId", Shape::Uuid),
    ("categoryId", Shape::Uuid),
    ("totalAmount", Shape::Decimal),
    ("installmentCount", Shape::Integer),
    ("purchasedOn", Shape::Date),
    ("currencyCode", Shape::OptionalText),
    ("counterparty", Shape::OptionalText),
    ("ownerId", Shape::OptionalUuid),
];

/// The errors `RecordInstallmentPlanCommandValidator` answers an installment plan body with, or
/// none.
pub(crate) fn installment_plan_errors(body: &Value, today: NaiveDate) -> Vec<String> {
    let malformed = malformed_fields(body, INSTALLMENT_PLAN_FIELDS);
    if !malformed.is_empty() {
        return malformed;
    }
    let mut errors = Vec::new();
    if !present_uuid(body, "creditCardId") {
        errors.push("CreditCardId is required.");
    }
    if !present_uuid(body, "categoryId") {
        errors.push("CategoryId is required.");
    }
    let total = body
        .get("totalAmount")
        .and_then(decimal)
        .unwrap_or_default();
    if total <= Decimal::ZERO {
        errors.push("TotalAmount must be greater than zero.");
    } else if !fits_money_storage(total) {
        errors.push("TotalAmount must contain at most 15 whole and 4 decimal digits.");
    }
    if body
        .get("installmentCount")
        .and_then(Value::as_i64)
        .unwrap_or_default()
        < 2
    {
        errors.push("InstallmentCount must be at least two.");
    }
    match text(body, "purchasedOn").and_then(date) {
        None => errors.push("PurchasedOn is required."),
        Some(purchased_on) if purchased_on > today + Duration::days(1) => {
            errors.push("PurchasedOn cannot be more than one day in the future.");
        }
        Some(_) => {}
    }
    if text(body, "currencyCode").is_some_and(|code| {
        let code = code.trim();
        !code.is_empty() && !(code.len() == 3 && code.chars().all(|c| c.is_ascii_alphabetic()))
    }) {
        errors.push("CurrencyCode must contain three letters.");
    }
    if text(body, "counterparty").is_some_and(|name| name.trim().chars().count() > 200) {
        errors.push("Counterparty cannot exceed 200 characters.");
    }
    if body.get("ownerId").is_some_and(|owner| !owner.is_null()) {
        errors.push("OwnerId cannot be supplied; ownership is fixed.");
    }
    errors.into_iter().map(str::to_owned).collect()
}

/// The errors the HTTP host answers a transaction body with — `RecordTransactionCommandValidator`
/// when `creating`, `UpdateTransactionCommandValidator` otherwise — or none. The rules an update's
/// immutable fields follow are `keep_immutable_fields`' and are not repeated here.
pub(crate) fn transaction_errors(body: &Value, creating: bool, today: NaiveDate) -> Vec<String> {
    let malformed = malformed_fields(body, TRANSACTION_FIELDS);
    if !malformed.is_empty() {
        return malformed;
    }

    let mut errors = Vec::new();
    match body.get("occurredOn").and_then(Value::as_str) {
        None => errors.push("OccurredOn is required."),
        Some(text) => {
            if date(text).is_some_and(|occurred_on| occurred_on > today + Duration::days(1)) {
                errors.push("OccurredOn cannot be more than one day in the future.");
            }
        }
    }
    let amount = body.get("amount").and_then(decimal).unwrap_or_default();
    if amount <= Decimal::ZERO {
        errors.push("Amount must be greater than zero.");
    } else if !fits_money_storage(amount) {
        errors.push("Amount must contain at most 15 whole and 4 decimal digits.");
    }
    if !matches!(body.get("direction").and_then(Value::as_i64), Some(1 | 2)) {
        errors.push("Direction must be Expense or Earning.");
    }
    if creating && (present_uuid(body, "financialAccountId") == present_uuid(body, "creditCardId"))
    {
        errors.push("Exactly one of FinancialAccountId or CreditCardId is required.");
    }
    if !present_uuid(body, "categoryId") {
        errors.push("CategoryId is required.");
    }
    if creating
        && text(body, "currencyCode").is_some_and(|code| {
            !code.trim().is_empty()
                && !(code.trim().len() == 3 && code.trim().chars().all(|c| c.is_ascii_alphabetic()))
        })
    {
        errors.push("CurrencyCode must contain three characters.");
    }
    if text(body, "description").is_some_and(|description| description.chars().count() > 500) {
        errors.push("Description cannot exceed 500 characters.");
    }
    if text(body, "counterparty").is_some_and(|name| name.trim().chars().count() > 200) {
        errors.push("Counterparty cannot exceed 200 characters.");
    }
    let mut errors: Vec<String> = errors.into_iter().map(str::to_owned).collect();
    if let Some(tags) = body.get("tags").and_then(Value::as_array) {
        let tags: Vec<&str> = tags.iter().filter_map(Value::as_str).collect();
        let distinct: HashSet<String> = tags
            .iter()
            .filter(|tag| !tag.trim().is_empty())
            .map(|tag| tag.trim().to_uppercase())
            .collect();
        if distinct.len() > MAXIMUM_TAGS {
            errors.push(
                "The configured maximum number of tags per transaction was exceeded.".to_owned(),
            );
            errors.push(format!(
                "A transaction can have at most {MAXIMUM_TAGS} tags."
            ));
        }
        for tag in tags {
            if tag.trim().is_empty() {
                errors.push("Tag names cannot be empty.".to_owned());
            } else if tag.trim().chars().count() > 200 {
                errors.push("Tag names cannot exceed 200 characters.".to_owned());
            }
        }
    }
    if creating && present_uuid(body, "ownerId") {
        errors.push("OwnerId cannot be supplied; ownership is fixed.".to_owned());
    }

    // As `ValidatingCommandHandler`: every message, in the validator's order, repeats included.
    errors
}

/// The fields whose value cannot be bound to the shape the host expects, each named as
/// `field: The request is invalid.`. A field left out is not malformed: it binds to its default.
fn malformed_fields(body: &Value, fields: &[(&str, Shape)]) -> Vec<String> {
    fields
        .iter()
        .filter(|(name, shape)| body.get(*name).is_some_and(|value| !binds(value, *shape)))
        .map(|(name, _)| format!("{name}: {INVALID_VALUE}"))
        .collect()
}

fn binds(value: &Value, shape: Shape) -> bool {
    match shape {
        Shape::Decimal => decimal(value).is_some(),
        Shape::Date => value.as_str().and_then(date).is_some(),
        Shape::Integer => value.as_i64().is_some(),
        Shape::Uuid => value
            .as_str()
            .is_some_and(|text| Uuid::from_str(text).is_ok()),
        Shape::OptionalUuid => {
            value.is_null()
                || value
                    .as_str()
                    .is_some_and(|text| Uuid::from_str(text).is_ok())
        }
        Shape::OptionalText => value.is_null() || value.is_string(),
        Shape::OptionalTextList => {
            value.is_null()
                || value
                    .as_array()
                    .is_some_and(|items| items.iter().all(Value::is_string))
        }
    }
}

/// A decimal as the contract carries it: a decimal string, or a JSON number.
fn decimal(value: &Value) -> Option<Decimal> {
    match value {
        Value::String(text) => {
            let valid = !text.is_empty()
                && text
                    .strip_prefix('-')
                    .unwrap_or(text)
                    .split_once('.')
                    .map_or_else(
                        || digits(text.strip_prefix('-').unwrap_or(text)),
                        |(whole, fraction)| digits(whole) && digits(fraction),
                    );
            if valid {
                Decimal::from_str(text).ok()
            } else {
                None
            }
        }
        Value::Number(number) => Decimal::from_str(number.as_str()).ok(),
        _ => None,
    }
}

fn digits(text: &str) -> bool {
    !text.is_empty() && text.chars().all(|c| c.is_ascii_digit())
}

fn date(text: &str) -> Option<NaiveDate> {
    NaiveDate::parse_from_str(text, "%Y-%m-%d").ok()
}

fn fits_money_storage(amount: Decimal) -> bool {
    amount.scale() <= MONEY_SCALE && amount.abs() < Decimal::from(1_000_000_000_000_000_i64)
}

fn present_uuid(body: &Value, name: &str) -> bool {
    body.get(name)
        .and_then(Value::as_str)
        .and_then(|text| Uuid::from_str(text).ok())
        .is_some_and(|id| !id.is_nil())
}

fn text<'a>(body: &'a Value, name: &str) -> Option<&'a str> {
    body.get(name).and_then(Value::as_str)
}
