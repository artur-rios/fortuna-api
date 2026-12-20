//! Transaction search (`GET /api/transactions`), ported from the HTTP host's
//! `SearchTransactionsQueryValidator`, `SearchTransactionsQueryHandler` and
//! `EfTransactionStore.Filter`/`SummarizeAsync`: the same filters, sort orders, validation messages
//! and per-currency totals, converted to the display currency as its `FigureConverter` does (#201).

use std::cmp::Ordering;
use std::collections::{BTreeMap, HashSet};
use std::ffi::c_int;
use std::str::FromStr;

use chrono::{NaiveDate, Utc};
use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Value, json};
use uuid::Uuid;

use super::operation::{
    DEFAULT_CURRENCY, OperationRequest, currency_minor_units, currency_supported, query_value,
    with_reference_names,
};
use super::transfer;
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_OK,
    INTERNAL_ERROR, serialize,
};

const DEFAULT_PAGE_SIZE: i64 = 100;
const MAXIMUM_PAGE_SIZE: i64 = 100;
const LISTED: &str = "Transactions retrieved successfully.";
const PARTIALLY_CONVERTED: &str = "Figure returned with unconverted currency groups.";
const RATE_UNAVAILABLE: &str = "No exchange rate has ever been stored for this currency pair.";
const SORT_FIELDS: &[&str] = &[
    "occurredon",
    "amount",
    "direction",
    "category",
    "counterparty",
    "currencycode",
    "description",
    "createdat",
    "updatedat",
];

/// A search as `SearchTransactionsQuery` binds it.
struct Search {
    from: Option<NaiveDate>,
    to: Option<NaiveDate>,
    financial_account_id: Option<Uuid>,
    credit_card_id: Option<Uuid>,
    category_id: Option<Uuid>,
    tag_id: Option<Uuid>,
    counterparty_id: Option<Uuid>,
    direction: Option<i64>,
    minimum_amount: Option<Decimal>,
    maximum_amount: Option<Decimal>,
    text: Option<String>,
    include_deleted: bool,
    deleted_only: bool,
    display_currency_code: Option<String>,
    figure_date: Option<NaiveDate>,
    sort_by: String,
    descending: bool,
    page_number: i64,
    page_size: i64,
}

pub(crate) fn search_transactions(
    core: &Core,
    request: &OperationRequest,
    user_id: Uuid,
) -> (c_int, String) {
    let search = match bind(request) {
        Ok(search) => search,
        Err(errors) => return refused(errors, Vec::new()),
    };
    let errors = validate(&search);
    if !errors.is_empty() {
        return refused(errors, Vec::new());
    }
    let display_code = match &search.display_currency_code {
        Some(code) => code.clone(),
        None => core
            .store
            .get_profile(user_id)
            .ok()
            .flatten()
            .and_then(|profile| profile["displayCurrency"].as_str().map(str::to_owned))
            .unwrap_or_else(|| DEFAULT_CURRENCY.to_owned())
            .trim()
            .to_ascii_uppercase(),
    };
    if !currency_supported(&display_code) {
        return refused(
            vec!["CurrencyCode is not supported.".to_owned()],
            vec![format!("Unknown currency code '{display_code}'.")],
        );
    }
    match answer(core, user_id, &search, &display_code) {
        Ok(response) => response,
        Err(()) => refused_with(
            FORTUNA_STATUS_INTERNAL_ERROR,
            vec![INTERNAL_ERROR.to_owned()],
        ),
    }
}

fn answer(
    core: &Core,
    user_id: Uuid,
    search: &Search,
    display_code: &str,
) -> Result<(c_int, String), ()> {
    let records = core
        .store
        .list_records(user_id, "transactions", true)
        .map_err(|_| ())?;
    let records = with_reference_names(core, user_id, "transactions", records).map_err(|_| ())?;
    let deleted = |resource: &str| -> Result<HashSet<String>, ()> {
        Ok(core
            .store
            .list_records(user_id, resource, true)
            .map_err(|_| ())?
            .iter()
            .filter(|record| record["isDeleted"].as_bool().unwrap_or(false))
            .filter_map(|record| record["id"].as_str().map(str::to_lowercase))
            .collect())
    };
    let hidden = Hidden {
        categories: deleted("categories")?,
        accounts: deleted("accounts")?,
        cards: deleted("credit-cards")?,
        tags: deleted("tags")?,
    };

    let mut matching: Vec<Value> = records
        .into_iter()
        .filter(|record| matches(record, search, &hidden))
        .collect();
    matching.sort_by(|left, right| order(left, right, search));

    let rates = core
        .store
        .list_records(user_id, "exchange-rates", false)
        .unwrap_or_default();
    let figure_date = search
        .figure_date
        .unwrap_or_else(|| Utc::now().date_naive());
    let totals = totals(&matching, &hidden, display_code, figure_date, &rates);
    let fully_converted = totals["isFullyConverted"].as_bool().unwrap_or(false);

    let page_size = search.page_size.min(MAXIMUM_PAGE_SIZE);
    let total_items = matching.len();
    let skip =
        usize::try_from((search.page_number - 1).saturating_mul(page_size)).unwrap_or(usize::MAX);
    let page_size_items = usize::try_from(page_size).unwrap_or(usize::MAX);
    let items: Vec<Value> = matching
        .into_iter()
        .skip(skip)
        .take(page_size_items)
        .collect();
    let total_pages = total_items.div_ceil(page_size_items.max(1));

    let mut response = DataOutput::success(
        json!({
            "items": items,
            "pageNumber": search.page_number,
            "pageSize": page_size,
            "totalItems": total_items,
            "totalPages": total_pages,
            "totals": totals,
        }),
        LISTED,
    );
    if !fully_converted {
        response.messages.push(PARTIALLY_CONVERTED.to_owned());
    }
    Ok((FORTUNA_STATUS_OK, serialize(&response)))
}

/// The ids, lower-cased, of the soft-deleted records a transaction's visibility depends on.
struct Hidden {
    categories: HashSet<String>,
    accounts: HashSet<String>,
    cards: HashSet<String>,
    tags: HashSet<String>,
}

/// `TransactionVisibility.WhereLive`: the transaction and what it is filed under are all live.
fn is_live(record: &Value, hidden: &Hidden) -> bool {
    let references = |field: &str, set: &HashSet<String>| {
        record[field]
            .as_str()
            .is_some_and(|id| set.contains(&id.to_lowercase()))
    };
    !record["isDeleted"].as_bool().unwrap_or(false)
        && !references("categoryId", &hidden.categories)
        && !references("financialAccountId", &hidden.accounts)
        && !references("creditCardId", &hidden.cards)
}

fn matches(record: &Value, search: &Search, hidden: &Hidden) -> bool {
    if search.deleted_only {
        if !record["isDeleted"].as_bool().unwrap_or(false) {
            return false;
        }
    } else if !search.include_deleted && !is_live(record, hidden) {
        return false;
    }
    let occurred_on = date(&record["occurredOn"]);
    if search
        .from
        .is_some_and(|from| occurred_on.is_none_or(|on| on < from))
        || search
            .to
            .is_some_and(|to| occurred_on.is_none_or(|on| on > to))
    {
        return false;
    }
    let same = |field: &str, id: Option<Uuid>| id.is_none_or(|id| uuid(&record[field]) == Some(id));
    if !same("financialAccountId", search.financial_account_id)
        || !same("creditCardId", search.credit_card_id)
        || !same("categoryId", search.category_id)
        || !same("counterpartyId", search.counterparty_id)
    {
        return false;
    }
    if let Some(tag_id) = search.tag_id {
        let tagged = record["tagIds"]
            .as_array()
            .is_some_and(|tags| tags.iter().any(|tag| uuid(tag) == Some(tag_id)));
        if !tagged || hidden.tags.contains(&tag_id.to_string()) {
            return false;
        }
    }
    if search
        .direction
        .is_some_and(|direction| record["direction"].as_i64() != Some(direction))
    {
        return false;
    }
    let amount = decimal(&record["amount"]).unwrap_or_default();
    if search
        .minimum_amount
        .is_some_and(|minimum| amount < minimum)
        || search
            .maximum_amount
            .is_some_and(|maximum| amount > maximum)
    {
        return false;
    }
    if let Some(text) = &search.text {
        let found = record["description"]
            .as_str()
            .is_some_and(|description| description.to_lowercase().contains(&text.to_lowercase()));
        if !found {
            return false;
        }
    }
    true
}

/// `SearchTransactionsQueryHandler.Order`, ties broken by id. A missing value sorts as
/// PostgreSQL's NULL does: last ascending, first descending.
fn order(left: &Value, right: &Value, search: &Search) -> Ordering {
    let text = |record: &Value, field: &str| record[field].as_str().map(str::to_owned);
    let by_text = |field: &str| nulls_last(text(left, field), text(right, field));
    let ordering = match search.sort_by.to_lowercase().as_str() {
        "amount" => decimal(&left["amount"]).cmp(&decimal(&right["amount"])),
        "direction" => left["direction"].as_i64().cmp(&right["direction"].as_i64()),
        "category" => by_text("categoryName"),
        "counterparty" => by_text("counterpartyName"),
        "currencycode" => by_text("currencyCode"),
        "description" => by_text("description"),
        "createdat" => by_text("createdAt"),
        "updatedat" => by_text("updatedAt"),
        _ => by_text("occurredOn").then_with(|| by_text("createdAt")),
    }
    .then_with(|| by_text("id"));
    if search.descending {
        ordering.reverse()
    } else {
        ordering
    }
}

fn nulls_last(left: Option<String>, right: Option<String>) -> Ordering {
    match (left, right) {
        (Some(left), Some(right)) => left.cmp(&right),
        (Some(_), None) => Ordering::Less,
        (None, Some(_)) => Ordering::Greater,
        (None, None) => Ordering::Equal,
    }
}

/// `SummarizeAsync` and `BuildTotalsAsync`: the live matches' expenses and earnings by currency,
/// each converted at `figure_date`, and the display totals only once every currency converts.
fn totals(
    matching: &[Value],
    hidden: &Hidden,
    display_code: &str,
    figure_date: NaiveDate,
    rates: &[Value],
) -> Value {
    let mut sums = BTreeMap::<String, (Decimal, Decimal)>::new();
    // `WhereNotTransfer`: a transfer moves money between the owner's accounts and is neither
    // income nor expense (UC-34).
    for record in matching
        .iter()
        .filter(|record| is_live(record, hidden) && !transfer::is_leg(record))
    {
        let Some(code) = record["currencyCode"].as_str() else {
            continue;
        };
        let amount = decimal(&record["amount"]).unwrap_or_default();
        let entry = sums.entry(code.to_owned()).or_default();
        match record["direction"].as_i64() {
            Some(1) => entry.0 += amount,
            Some(2) => entry.1 += amount,
            _ => {}
        }
    }

    let digits = currency_minor_units(display_code);
    let round = |value: Decimal| {
        value.round_dp_with_strategy(digits, RoundingStrategy::MidpointAwayFromZero)
    };
    let figure_date = figure_date.format("%Y-%m-%d").to_string();
    let mut missing = Vec::new();
    let mut groups = Vec::new();
    let mut expenses = Vec::new();
    let mut earnings = Vec::new();
    for (code, (expense, earning)) in sums {
        let rate = (code != display_code)
            .then(|| applicable_rate(rates, &code, display_code, &figure_date))
            .flatten();
        let factor = if code == display_code {
            Some(Decimal::ONE)
        } else {
            rate.and_then(|rate| decimal(&rate["rate"]))
        };
        if factor.is_none() {
            missing.push(json!({"baseCurrencyCode": code, "quoteCurrencyCode": display_code}));
        }
        let display_expense = factor.map(|factor| expense * factor);
        let display_earning = factor.map(|factor| earning * factor);
        expenses.push(display_expense);
        earnings.push(display_earning);
        groups.push(json!({
            "currencyCode": code,
            "expense": text(expense),
            "earning": text(earning),
            "net": text(earning - expense),
            "displayCurrencyCode": display_code,
            "displayExpense": display_expense.map(|value| text(round(value))),
            "displayEarning": display_earning.map(|value| text(round(value))),
            "displayNet": display_earning
                .zip(display_expense)
                .map(|(earning, expense)| text(round(earning - expense))),
            "appliedRate": rate.and_then(|rate| decimal(&rate["rate"])).map(text),
            "rateDate": rate.map_or(Value::Null, |rate| rate["rateDate"].clone()),
            "rateSource": rate.map_or(Value::Null, |rate| rate["source"].clone()),
            "unconvertedReason": factor.is_none().then_some(RATE_UNAVAILABLE),
        }));
    }
    let fully_converted = missing.is_empty();
    let total = |values: &[Option<Decimal>]| -> Option<Decimal> {
        values.iter().copied().sum::<Option<Decimal>>().map(round)
    };
    let (display_expense, display_earning, display_net) = if fully_converted {
        let expense = total(&expenses);
        let earning = total(&earnings);
        let net = total(
            &earnings
                .iter()
                .zip(&expenses)
                .map(|(earning, expense)| earning.zip(*expense).map(|(e, x)| e - x))
                .collect::<Vec<_>>(),
        );
        (expense, earning, net)
    } else {
        (None, None, None)
    };
    json!({
        "byCurrency": groups,
        "displayCurrencyCode": display_code,
        "displayExpense": display_expense.map(text),
        "displayEarning": display_earning.map(text),
        "displayNet": display_net.map(text),
        "isFullyConverted": fully_converted,
        "missingRates": missing,
    })
}

/// `ExchangeRateLookup.Applicable`: the latest rate for the pair on or before the date.
pub(crate) fn applicable_rate<'a>(
    rates: &'a [Value],
    base: &str,
    quote: &str,
    on_or_before: &str,
) -> Option<&'a Value> {
    rates
        .iter()
        .filter(|rate| {
            rate["baseCurrencyCode"] == base
                && rate["quoteCurrencyCode"] == quote
                && rate["rateDate"]
                    .as_str()
                    .is_some_and(|date| date <= on_or_before)
        })
        .max_by(|left, right| {
            left["rateDate"]
                .as_str()
                .cmp(&right["rateDate"].as_str())
                .then_with(|| left["source"].as_i64().cmp(&right["source"].as_i64()))
        })
}

fn text(value: Decimal) -> String {
    value.normalize().to_string()
}

fn refused(errors: Vec<String>, messages: Vec<String>) -> (c_int, String) {
    let mut output = DataOutput::<Value>::failures(errors);
    output.messages = messages;
    (FORTUNA_STATUS_BAD_REQUEST, serialize(&output))
}

fn refused_with(status: c_int, errors: Vec<String>) -> (c_int, String) {
    (status, serialize(&DataOutput::<Value>::failures(errors)))
}

/// Binds the query as the host's model binding does: an absent or empty value is the default, and
/// a value of the wrong shape is refused naming its parameter, each one listed.
fn bind(request: &OperationRequest) -> Result<Search, Vec<String>> {
    let mut malformed = Vec::new();
    let take = |name: &str| -> Option<Value> {
        let value = query_value(request, name)?;
        match value {
            Value::Null => None,
            Value::String(text) if text.trim().is_empty() => None,
            _ => Some(value.clone()),
        }
    };
    let mut parse = |name: &str, convert: &dyn Fn(&Value) -> Option<Value>| -> Option<Value> {
        let value = take(name)?;
        let converted = convert(&value);
        if converted.is_none() {
            malformed.push(format!("{name}: The request is invalid."));
        }
        converted
    };
    let as_date = |value: &Value| date(value).map(|date| json!(date.to_string()));
    let as_uuid = |value: &Value| uuid(value).map(|id| json!(id.to_string()));
    let as_integer = |value: &Value| integer(value).map(Value::from);
    let as_decimal = |value: &Value| decimal(value).map(|amount| json!(amount.to_string()));
    let as_bool = |value: &Value| boolean(value).map(Value::Bool);
    let as_text = |value: &Value| match value {
        Value::String(text) => Some(Value::String(text.clone())),
        Value::Number(number) => Some(Value::String(number.to_string())),
        Value::Bool(flag) => Some(Value::String(flag.to_string())),
        _ => None,
    };

    let from = parse("From", &as_date);
    let to = parse("To", &as_date);
    let financial_account_id = parse("FinancialAccountId", &as_uuid);
    let credit_card_id = parse("CreditCardId", &as_uuid);
    let category_id = parse("CategoryId", &as_uuid);
    let tag_id = parse("TagId", &as_uuid);
    let counterparty_id = parse("CounterpartyId", &as_uuid);
    let direction = parse("Direction", &as_integer);
    let minimum_amount = parse("MinimumAmount", &as_decimal);
    let maximum_amount = parse("MaximumAmount", &as_decimal);
    let text = parse("Text", &as_text);
    let include_deleted = parse("IncludeDeleted", &as_bool);
    let deleted_only = parse("DeletedOnly", &as_bool);
    let display_currency_code = parse("DisplayCurrencyCode", &as_text);
    let figure_date = parse("FigureDate", &as_date);
    let sort_by = parse("SortBy", &as_text);
    let descending = parse("Descending", &as_bool);
    let page_number = parse("PageNumber", &as_integer);
    let page_size = parse("PageSize", &as_integer);
    if !malformed.is_empty() {
        return Err(malformed);
    }

    let read_date = |value: Option<Value>| value.as_ref().and_then(date);
    let read_uuid = |value: Option<Value>| value.as_ref().and_then(uuid);
    let read_decimal = |value: Option<Value>| value.as_ref().and_then(decimal);
    let read_text =
        |value: Option<Value>| value.and_then(|value| value.as_str().map(str::to_owned));
    let read_bool = |value: Option<Value>, default: bool| {
        value.and_then(|value| value.as_bool()).unwrap_or(default)
    };
    Ok(Search {
        from: read_date(from),
        to: read_date(to),
        financial_account_id: read_uuid(financial_account_id),
        credit_card_id: read_uuid(credit_card_id),
        category_id: read_uuid(category_id),
        tag_id: read_uuid(tag_id),
        counterparty_id: read_uuid(counterparty_id),
        direction: direction.and_then(|value| value.as_i64()),
        minimum_amount: read_decimal(minimum_amount),
        maximum_amount: read_decimal(maximum_amount),
        text: read_text(text).map(|text| text.trim().to_owned()),
        include_deleted: read_bool(include_deleted, false),
        deleted_only: read_bool(deleted_only, false),
        display_currency_code: read_text(display_currency_code)
            .map(|code| code.trim().to_ascii_uppercase()),
        figure_date: read_date(figure_date),
        sort_by: read_text(sort_by).unwrap_or_else(|| "OccurredOn".to_owned()),
        descending: read_bool(descending, true),
        page_number: page_number.and_then(|value| value.as_i64()).unwrap_or(1),
        page_size: page_size
            .and_then(|value| value.as_i64())
            .unwrap_or(DEFAULT_PAGE_SIZE),
    })
}

/// `SearchTransactionsQueryValidator`, every failing rule in its order.
fn validate(search: &Search) -> Vec<String> {
    let mut errors: Vec<&str> = Vec::new();
    if search.page_number < 1 {
        errors.push("PageNumber must be at least 1.");
    }
    if search.page_size < 1 {
        errors.push("PageSize must be at least 1.");
    }
    if search
        .from
        .zip(search.to)
        .is_some_and(|(from, to)| from > to)
    {
        errors.push("From cannot be later than To.");
    }
    for (id, error) in [
        (
            search.financial_account_id,
            "FinancialAccountId cannot be empty.",
        ),
        (search.credit_card_id, "CreditCardId cannot be empty."),
        (search.category_id, "CategoryId cannot be empty."),
        (search.tag_id, "TagId cannot be empty."),
        (search.counterparty_id, "CounterpartyId cannot be empty."),
    ] {
        if id.is_some_and(|id| id.is_nil()) {
            errors.push(error);
        }
    }
    if search
        .direction
        .is_some_and(|direction| !matches!(direction, 1 | 2))
    {
        errors.push("Direction must be Expense or Earning.");
    }
    if search
        .minimum_amount
        .is_some_and(|amount| amount < Decimal::ZERO)
    {
        errors.push("MinimumAmount cannot be negative.");
    }
    if search
        .maximum_amount
        .is_some_and(|amount| amount < Decimal::ZERO)
    {
        errors.push("MaximumAmount cannot be negative.");
    }
    for amount in [search.minimum_amount, search.maximum_amount] {
        if amount.is_some_and(|amount| amount >= Decimal::ZERO && !fits_precision(amount)) {
            errors.push("Amount must contain at most 15 whole and 4 decimal digits.");
        }
    }
    if search
        .minimum_amount
        .zip(search.maximum_amount)
        .is_some_and(|(minimum, maximum)| minimum > maximum)
    {
        errors.push("MinimumAmount cannot be greater than MaximumAmount.");
    }
    if search
        .text
        .as_ref()
        .is_some_and(|text| text.chars().count() > 500)
    {
        errors.push("Text cannot exceed 500 characters.");
    }
    if search.display_currency_code.as_ref().is_some_and(|code| {
        !(code.len() == 3
            && code
                .chars()
                .all(|character| character.is_ascii_alphabetic()))
    }) {
        errors.push("DisplayCurrencyCode must contain three characters.");
    }
    if !SORT_FIELDS.contains(&search.sort_by.trim().to_lowercase().as_str()) {
        errors.push("SortBy is not supported.");
    }
    errors.into_iter().map(str::to_owned).collect()
}

/// FluentValidation's `PrecisionScale(19, 4, false)`: at most 4 decimal and 15 whole digits.
pub(crate) fn fits_precision(amount: Decimal) -> bool {
    amount.scale() <= 4 && amount.trunc().abs() < Decimal::from(1_000_000_000_000_000_i64)
}

fn date(value: &Value) -> Option<NaiveDate> {
    NaiveDate::parse_from_str(value.as_str()?, "%Y-%m-%d").ok()
}

fn uuid(value: &Value) -> Option<Uuid> {
    Uuid::from_str(value.as_str()?).ok()
}

fn integer(value: &Value) -> Option<i64> {
    match value {
        Value::Number(number) => number.as_i64(),
        Value::String(text) => text.trim().parse().ok(),
        _ => None,
    }
}

fn boolean(value: &Value) -> Option<bool> {
    match value {
        Value::Bool(flag) => Some(*flag),
        Value::String(text) => match text.trim().to_ascii_lowercase().as_str() {
            "true" => Some(true),
            "false" => Some(false),
            _ => None,
        },
        _ => None,
    }
}

fn decimal(value: &Value) -> Option<Decimal> {
    match value {
        Value::String(text) => Decimal::from_str(text.trim()).ok(),
        Value::Number(number) => Decimal::from_str(number.as_str()).ok(),
        _ => None,
    }
}
