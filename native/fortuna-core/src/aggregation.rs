//! Transaction aggregation (UC-68) and drill-down (UC-69), ported from the HTTP host's
//! `AggregateTransactionsQueryValidator`, `AggregateTransactionsQueryHandler`,
//! `EfTransactionAggregationReader`, `DrillIntoAggregationQueryValidator` and
//! `DrillIntoAggregationQueryHandler`, with the same buckets, messages and statuses (#200).
//!
//! The HTTP host protects a bucket's drill-down key with ASP.NET Data Protection. The core signs
//! it instead with HMAC-SHA256 under a secret each process draws at random: the payload is
//! readable but cannot be altered, and a key from before a restart is refused as expired.

use std::cmp::Ordering;
use std::collections::{BTreeMap, HashMap, HashSet};
use std::ffi::c_int;
use std::str::FromStr;
use std::sync::OnceLock;

use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use chrono::{DateTime, Datelike, Duration, Months, NaiveDate, Utc};
use rust_decimal::Decimal;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use uuid::Uuid;

use super::operation::{
    OperationRequest, OperationSpec, decimal_number, failure, project_payload, query_value,
    value_decimal, with_reference_names,
};
use super::persistence::{RecordTransaction, StoreError};
use super::projection::{Converter, display_currency, push_display_error};
use super::search::fits_precision;
use super::transfer;
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_INTERNAL_ERROR,
    FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_OK, INTERNAL_ERROR, serialize,
};

const ACCOUNTS: &str = "accounts";
const CARDS: &str = "credit-cards";
const CATEGORIES: &str = "categories";
const COUNTERPARTIES: &str = "counterparties";
const TAGS: &str = "tags";
const TRANSACTIONS: &str = "transactions";
const RATES: &str = "exchange-rates";

const AGGREGATION_RETRIEVED: &str = "The transaction aggregation was retrieved successfully.";
const DIMENSION_REQUIRED: &str = "Dimension is required.";
const GRANULARITY_REQUIRED: &str = "Granularity is required when aggregating by period.";
const FROM_REQUIRED: &str = "From is required.";
const TO_REQUIRED: &str = "To is required.";
const DATE_RANGE_INVALID: &str = "From must be on or before To.";
const DIRECTION_INVALID: &str = "Direction is not supported.";
const MINIMUM_AMOUNT_INVALID: &str = "MinimumAmount cannot be negative.";
const MAXIMUM_AMOUNT_INVALID: &str = "MaximumAmount cannot be negative.";
const AMOUNT_PRECISION_INVALID: &str = "Amounts must fit numeric(19,4).";
const AMOUNT_RANGE_INVALID: &str = "MinimumAmount must be less than or equal to MaximumAmount.";
const TEXT_TOO_LONG: &str = "Text cannot exceed 500 characters.";
/// `FORTUNA_REPORT_MAX_RANGE_DAYS`' default; the native core has no such setting.
const MAXIMUM_SPAN_DAYS: i64 = 366;
const NO_COUNTERPARTY: &str = "No counterparty";
const NONE: &str = "none";

const AGGREGATION_LEVEL_RETRIEVED: &str = "The next aggregation level was retrieved successfully.";
const TRANSACTIONS_RETRIEVED: &str =
    "The transactions behind the aggregation were retrieved successfully.";
const TRANSACTION_RETRIEVED: &str =
    "The transaction behind the aggregation was retrieved successfully.";
const PROFILE_NOT_FOUND: &str = "The user profile was not found.";
const KEY_REQUIRED: &str = "Key is required.";
const KEY_TOO_LONG: &str = "Key cannot exceed 8192 characters.";
const KEY_INVALID_OR_EXPIRED: &str =
    "The drill-down key is malformed or expired; request the aggregation again.";
const BUCKET_NOT_FOUND: &str = "The aggregation bucket was not found.";
const DIMENSION_ALREADY_USED: &str =
    "The requested dimension is already present in the drill-down path.";
const RECORDS_CHANGED: &str =
    "Records changed after the chart was produced; totals may differ from the chart.";
const MAXIMUM_KEY_LENGTH: usize = 8192;
/// `FORTUNA_REPORT_KEY_TTL_MINUTES`' default.
const KEY_LIFETIME_MINUTES: i64 = 15;
const DEFAULT_PAGE_SIZE: i64 = 100;
const MAXIMUM_PAGE_SIZE: i64 = 100;

/// `AggregationDimension`.
const PERIOD: i64 = 1;
const CATEGORY: i64 = 2;
const ACCOUNT: i64 = 3;
const CARD: i64 = 4;
const COUNTERPARTY: i64 = 5;
const TAG: i64 = 6;
/// `AggregationModes`: wire names by value, in the enum's order.
const DIMENSIONS: [(&str, i64); 6] = [
    ("period", PERIOD),
    ("category", CATEGORY),
    ("account", ACCOUNT),
    ("card", CARD),
    ("counterparty", COUNTERPARTY),
    ("tag", TAG),
];
const SUPPORTED_DIMENSIONS: &str = "account, card, category, counterparty, period, tag";

/// `AggregationGranularity`.
const DAY: i64 = 1;
const WEEK: i64 = 2;
const MONTH: i64 = 3;
const QUARTER: i64 = 4;
const YEAR: i64 = 5;
const GRANULARITIES: [(&str, i64); 5] = [
    ("day", DAY),
    ("week", WEEK),
    ("month", MONTH),
    ("quarter", QUARTER),
    ("year", YEAR),
];
const SUPPORTED_GRANULARITIES: &str = "day, month, quarter, week, year";

/// `TransactionDirection`.
const EARNING: i64 = 2;

/// Answers `GET /api/reports/aggregate` and `GET /api/reports/drill-down`.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
) -> (c_int, String) {
    let answer = match operation.path {
        "/api/reports/aggregate" => aggregate_route(core, request, user_id),
        "/api/reports/drill-down" => drill_down_route(core, request, user_id),
        _ => return failure(FORTUNA_STATUS_NOT_FOUND, INTERNAL_ERROR),
    };
    match answer {
        Ok((data, messages)) => {
            let mut output = DataOutput::success(
                project_payload(operation.response_schema, &data),
                messages[0],
            );
            output
                .messages
                .extend(messages[1..].iter().map(|message| (*message).to_owned()));
            (FORTUNA_STATUS_OK, serialize(&output))
        }
        Err(refusal) => refusal,
    }
}

type Answer = Result<(Value, Vec<&'static str>), (c_int, String)>;

/// The figures' filters, as `TransactionDrillDownFilters` carries them.
#[derive(Clone, Default, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Filters {
    financial_account_id: Option<Uuid>,
    credit_card_id: Option<Uuid>,
    category_id: Option<Uuid>,
    tag_id: Option<Uuid>,
    counterparty_id: Option<Uuid>,
    direction: Option<i64>,
    minimum_amount: Option<String>,
    maximum_amount: Option<String>,
    text: Option<String>,
}

/// A bucket chosen on the way down, as `TransactionAggregationSelection` carries it.
#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Selection {
    dimension: i64,
    value: String,
    rollup_categories: bool,
    from: Option<NaiveDate>,
    to: Option<NaiveDate>,
}

/// `TransactionAggregationCriteria`.
struct Criteria {
    dimension: i64,
    granularity: Option<i64>,
    from: NaiveDate,
    to: NaiveDate,
    rollup_categories: bool,
    filters: Filters,
    selections: Vec<Selection>,
}

/// `TransactionDrillDownKeyPayload`.
#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct DrillKey {
    version: i64,
    owner_id: Uuid,
    issued_at: DateTime<Utc>,
    expires_at: DateTime<Utc>,
    dimension: i64,
    granularity: Option<i64>,
    display_currency_code: String,
    from: NaiveDate,
    to: NaiveDate,
    selections: Vec<Selection>,
    record_count: i64,
    filters: Filters,
}

fn aggregate_route(core: &Core, request: &OperationRequest, user_id: Uuid) -> Answer {
    let mut malformed = Vec::new();
    let mut take = |name: &str, convert: &dyn Fn(&Value) -> Option<Value>| -> Option<Value> {
        let value = present(request, name)?;
        let converted = convert(&value);
        if converted.is_none() {
            malformed.push(format!("{name}: The request is invalid."));
        }
        converted
    };
    let dimension = take("Dimension", &as_text);
    let granularity = take("Granularity", &as_text);
    let from = take("From", &as_date);
    let to = take("To", &as_date);
    let rollup = take("RollupCategories", &as_bool);
    let ids: Vec<Option<Value>> = [
        "FinancialAccountId",
        "CreditCardId",
        "CategoryId",
        "TagId",
        "CounterpartyId",
    ]
    .iter()
    .map(|name| take(name, &as_uuid))
    .collect();
    let direction = take("Direction", &as_direction);
    let minimum = take("MinimumAmount", &as_decimal);
    let maximum = take("MaximumAmount", &as_decimal);
    let text = take("Text", &as_text);
    let display = take("DisplayCurrencyCode", &as_text);
    if !malformed.is_empty() {
        return Err(refused(malformed));
    }

    let text_of = |value: &Option<Value>| value.as_ref().and_then(Value::as_str).map(str::to_owned);
    let dimension_text = text_of(&dimension);
    let granularity_text = text_of(&granularity);
    let from = from.as_ref().and_then(|value| date(value.as_str()?));
    let to = to.as_ref().and_then(|value| date(value.as_str()?));
    let id = |index: usize| ids[index].as_ref().and_then(uuid);
    let minimum = minimum.as_ref().and_then(|value| decimal(value.as_str()?));
    let maximum = maximum.as_ref().and_then(|value| decimal(value.as_str()?));
    let direction = direction.as_ref().and_then(Value::as_i64);
    let text = text_of(&text);
    let display = text_of(&display);

    let mut errors = Vec::new();
    let parsed_dimension = dimension_text.as_deref().and_then(parse_dimension);
    if dimension_text
        .as_deref()
        .is_none_or(|value| value.trim().is_empty())
    {
        errors.push(DIMENSION_REQUIRED.to_owned());
    }
    if parsed_dimension.is_none() {
        errors.push(unknown_dimension(
            dimension_text.as_deref().unwrap_or_default(),
        ));
    }
    let blank_granularity = granularity_text
        .as_deref()
        .is_none_or(|value| value.trim().is_empty());
    if parsed_dimension == Some(PERIOD) && blank_granularity {
        errors.push(GRANULARITY_REQUIRED.to_owned());
    }
    let parsed_granularity = granularity_text.as_deref().and_then(parse_granularity);
    if !blank_granularity && parsed_granularity.is_none() {
        errors.push(format!(
            "Granularity '{}' is not supported. Supported granularities: {SUPPORTED_GRANULARITIES}.",
            granularity_text.as_deref().unwrap_or_default()
        ));
    }
    if from.is_none() {
        errors.push(FROM_REQUIRED.to_owned());
    }
    if to.is_none() {
        errors.push(TO_REQUIRED.to_owned());
    }
    if let (Some(from), Some(to)) = (from, to) {
        if from > to {
            errors.push(DATE_RANGE_INVALID.to_owned());
        } else if (to - from).num_days() >= MAXIMUM_SPAN_DAYS {
            errors.push(format!(
                "The maximum aggregation range is {MAXIMUM_SPAN_DAYS} days."
            ));
        }
    }
    for (index, name) in [
        "FinancialAccountId",
        "CreditCardId",
        "CategoryId",
        "TagId",
        "CounterpartyId",
    ]
    .iter()
    .enumerate()
    {
        if id(index).is_some_and(|id| id.is_nil()) {
            errors.push(format!(
                "{name} must be a non-empty identifier when supplied."
            ));
        }
    }
    if direction.is_some_and(|direction| !(1..=2).contains(&direction)) {
        errors.push(DIRECTION_INVALID.to_owned());
    }
    for (amount, negative) in [
        (minimum, MINIMUM_AMOUNT_INVALID),
        (maximum, MAXIMUM_AMOUNT_INVALID),
    ] {
        if amount.is_some_and(|amount| amount < Decimal::ZERO) {
            errors.push(negative.to_owned());
        }
    }
    for amount in [minimum, maximum] {
        if amount.is_some_and(|amount| amount >= Decimal::ZERO && !fits_precision(amount)) {
            errors.push(AMOUNT_PRECISION_INVALID.to_owned());
        }
    }
    if minimum
        .zip(maximum)
        .is_some_and(|(minimum, maximum)| minimum > maximum)
    {
        errors.push(AMOUNT_RANGE_INVALID.to_owned());
    }
    if text.as_ref().is_some_and(|text| text.chars().count() > 500) {
        errors.push(TEXT_TOO_LONG.to_owned());
    }
    push_display_error(&mut errors, display.as_deref());
    if !errors.is_empty() {
        return Err(refused(errors));
    }

    let (Some(dimension), Some(from), Some(to)) = (parsed_dimension, from, to) else {
        return Err(failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR));
    };
    let display = display_currency(core, user_id, display, true)?;
    let criteria = Criteria {
        dimension,
        granularity: parsed_granularity,
        from,
        to,
        rollup_categories: rollup.and_then(|value| value.as_bool()).unwrap_or(false),
        filters: Filters {
            financial_account_id: id(0),
            credit_card_id: id(1),
            category_id: id(2),
            tag_id: id(3),
            counterparty_id: id(4),
            direction,
            minimum_amount: minimum.map(|amount| amount.to_string()),
            maximum_amount: maximum.map(|amount| amount.to_string()),
            text: text
                .map(|text| text.trim().to_owned())
                .filter(|text| !text.is_empty()),
        },
        selections: Vec::new(),
    };
    let data = core
        .store
        .read(user_id, |records| {
            aggregation(records, user_id, &criteria, &display)
        })
        .map_err(|_| failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR))?;
    Ok((data, vec![AGGREGATION_RETRIEVED]))
}

/// One figure row of `EfTransactionAggregationReader`: a transaction under one bucket.
struct Row {
    value: String,
    label: String,
    bucket_start: Option<NaiveDate>,
    currency: String,
    date: NaiveDate,
    amount: Decimal,
}

/// `AggregateTransactionsQueryHandler`: the live, non-transfer transactions in range that pass
/// the filters and selections, summed per bucket of the dimension and per currency and date,
/// each converted at its date.
fn aggregation(
    records: &RecordTransaction<'_>,
    user_id: Uuid,
    criteria: &Criteria,
    display: &str,
) -> Result<Value, StoreError> {
    let ledger = Ledger::read(records)?;
    let mut rows = Vec::new();
    for transaction in &ledger.transactions {
        if !ledger.is_live(transaction) || transfer::is_leg(transaction) {
            continue;
        }
        let Some(on) = date_field(transaction, "occurredOn") else {
            continue;
        };
        if on < criteria.from
            || on > criteria.to
            || !passes(transaction, &criteria.filters, &ledger)
            || !criteria
                .selections
                .iter()
                .all(|selection| ledger.selects(transaction, selection, on))
        {
            continue;
        }
        for (value, label, bucket_start) in ledger.buckets_of(transaction, criteria, on) {
            rows.push(Row {
                value,
                label,
                bucket_start,
                currency: ledger.currency_of(transaction),
                date: on,
                amount: signed(transaction),
            });
        }
    }

    // Bucket identity -> (currency, date) -> (amount, rows).
    type Identity = (String, String, Option<NaiveDate>);
    type Figures = BTreeMap<(String, NaiveDate), (Decimal, i64)>;
    let mut buckets: Vec<(Identity, Figures)> = Vec::new();
    let mut index: HashMap<Identity, usize> = HashMap::new();
    let mut bucket = |buckets: &mut Vec<(Identity, Figures)>, identity: Identity| {
        *index.entry(identity.clone()).or_insert_with(|| {
            buckets.push((identity, BTreeMap::new()));
            buckets.len() - 1
        })
    };
    let granularity = criteria.granularity.unwrap_or(DAY);
    for row in rows {
        let label = match row.bucket_start {
            Some(start) if criteria.dimension == PERIOD => period_label(start, granularity),
            _ => row.label,
        };
        let at = bucket(&mut buckets, (row.value, label, row.bucket_start));
        let figure = buckets[at].1.entry((row.currency, row.date)).or_default();
        figure.0 += row.amount;
        figure.1 += 1;
    }
    if criteria.dimension == PERIOD {
        let mut start = period_start(criteria.from, granularity);
        while start <= criteria.to {
            bucket(
                &mut buckets,
                (
                    start.to_string(),
                    period_label(start, granularity),
                    Some(start),
                ),
            );
            start = next_period(start, granularity);
        }
    }
    if criteria.dimension == PERIOD {
        buckets.sort_by_key(|((_, _, start), _)| *start);
    } else {
        buckets.sort_by(|((left_value, left, _), _), ((right_value, right, _), _)| {
            ignoring_case(left, right).then_with(|| left_value.cmp(right_value))
        });
    }

    let rates = records.records(RATES, false)?;
    let mut converter = Converter::new(display, &rates);
    let issued_at = Utc::now();
    let mut totals = Vec::new();
    let mut outputs = Vec::new();
    for ((value, label, bucket_start), figures) in buckets {
        let mut values = Vec::new();
        let mut conversions = Vec::new();
        let mut record_count = 0;
        for ((currency, on), (amount, count)) in figures {
            record_count += count;
            let conversion = converter.convert(&currency, amount, on);
            values.push(conversion.value);
            conversions.push(json!({
                "sourceCurrencyCode": currency,
                "sourceAmount": decimal_number(amount),
                "figureDate": on.to_string(),
                "displayAmount": converter.round_optional(conversion.value),
                "appliedRate": conversion.rate.map(|rate| rate["rate"].clone()),
                "rateDate": conversion.rate.map(|rate| rate["rateDate"].clone()),
                "rateSource": conversion.rate.map(|rate| rate["source"].clone()),
                "unconvertedReason": conversion.unconverted_reason(),
            }));
        }
        let total = converter.total(values);
        let period_start = bucket_start.map(|start| start.max(criteria.from));
        let period_end = bucket_start
            .map(|start| (next_period(start, granularity) - Duration::days(1)).min(criteria.to));
        let mut selections = criteria.selections.clone();
        selections.push(Selection {
            dimension: criteria.dimension,
            value,
            rollup_categories: criteria.dimension == CATEGORY && criteria.rollup_categories,
            from: period_start,
            to: period_end,
        });
        let key = DrillKey {
            version: 1,
            owner_id: user_id,
            issued_at,
            expires_at: issued_at + Duration::minutes(KEY_LIFETIME_MINUTES),
            dimension: criteria.dimension,
            granularity: criteria.granularity,
            display_currency_code: display.to_owned(),
            from: criteria.from,
            to: criteria.to,
            selections,
            record_count,
            filters: criteria.filters.clone(),
        };
        totals.push(total);
        outputs.push(json!({
            "label": label,
            "total": total.map(decimal_number),
            "periodStart": period_start.map(|on| on.to_string()),
            "periodEnd": period_end.map(|on| on.to_string()),
            "drillDownKey": seal(&key),
            "isFullyConverted": total.is_some(),
            "conversions": conversions,
        }));
    }
    // `ApplyShares`: each total's share of the absolute totals, once every bucket converts.
    if let Some(totals) = totals.into_iter().collect::<Option<Vec<Decimal>>>() {
        let denominator: Decimal = totals.iter().map(|total| total.abs()).sum();
        for (output, total) in outputs.iter_mut().zip(totals) {
            let share = if denominator.is_zero() {
                Decimal::ZERO
            } else {
                total.abs() / denominator
            };
            output["share"] = Value::Number(decimal_number(share.normalize()));
        }
    }
    Ok(json!({
        "dimension": dimension_name(criteria.dimension),
        "granularity": criteria.granularity.map(granularity_name),
        "from": criteria.from.to_string(),
        "to": criteria.to.to_string(),
        "displayCurrencyCode": display,
        "isFullyConverted": converter.is_fully_converted(),
        "buckets": outputs,
        "missingRates": converter.missing_rates(),
    }))
}

fn drill_down_route(core: &Core, request: &OperationRequest, user_id: Uuid) -> Answer {
    let mut malformed = Vec::new();
    let mut take = |name: &str, convert: &dyn Fn(&Value) -> Option<Value>| -> Option<Value> {
        let value = query_value(request, name)
            .filter(|value| !value.is_null())?
            .clone();
        let converted = convert(&value);
        if converted.is_none() {
            malformed.push(format!("{name}: The request is invalid."));
        }
        converted
    };
    let key = take("Key", &as_text);
    let dimension = take("Dimension", &as_text);
    let page_number = take("PageNumber", &as_integer);
    let page_size = take("PageSize", &as_integer);
    if !malformed.is_empty() {
        return Err(refused(malformed));
    }
    let key = key
        .and_then(|value| value.as_str().map(str::to_owned))
        .unwrap_or_default();
    let dimension = dimension.and_then(|value| value.as_str().map(str::to_owned));
    let page_number = page_number.and_then(|value| value.as_i64()).unwrap_or(1);
    let page_size = page_size
        .and_then(|value| value.as_i64())
        .unwrap_or(DEFAULT_PAGE_SIZE);

    let mut errors = Vec::new();
    if key.trim().is_empty() {
        errors.push(KEY_REQUIRED.to_owned());
    } else if key.chars().count() > MAXIMUM_KEY_LENGTH {
        errors.push(KEY_TOO_LONG.to_owned());
    }
    let blank_dimension = dimension
        .as_deref()
        .is_none_or(|value| value.trim().is_empty());
    let requested = dimension.as_deref().and_then(parse_dimension);
    if !blank_dimension && requested.is_none() {
        errors.push(unknown_dimension(dimension.as_deref().unwrap_or_default()));
    }
    if page_number < 1 {
        errors.push("PageNumber must be at least 1.".to_owned());
    }
    if page_size < 1 {
        errors.push("PageSize must be at least 1.".to_owned());
    }
    if !errors.is_empty() {
        return Err(refused(errors));
    }

    match core.store.get_profile(user_id) {
        Ok(Some(_)) => {}
        Ok(None) => return Err(failure(FORTUNA_STATUS_NOT_FOUND, PROFILE_NOT_FOUND)),
        Err(_) => return Err(failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR)),
    }
    let Some(key) = open(&key, Utc::now()) else {
        return Err(refused(vec![KEY_INVALID_OR_EXPIRED.to_owned()]));
    };
    if key.owner_id != user_id {
        return Err(failure(FORTUNA_STATUS_NOT_FOUND, BUCKET_NOT_FOUND));
    }
    if requested.is_some_and(|requested| {
        requested != PERIOD
            && key
                .selections
                .iter()
                .any(|selection| selection.dimension == requested)
    }) {
        return Err(refused(vec![DIMENSION_ALREADY_USED.to_owned()]));
    }
    let target = match requested {
        Some(PERIOD) => Some((PERIOD, Some(finer(key.granularity).unwrap_or(DAY)))),
        Some(requested) => Some((requested, None)),
        None if key.dimension == PERIOD => {
            finer(key.granularity).map(|finer| (PERIOD, Some(finer)))
        }
        None => None,
    };

    let internal = |_| failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    let (mut selected, changed) = core
        .store
        .read(user_id, |records| {
            let ledger = Ledger::read(records)?;
            let selected = ledger.drilled(&key);
            let changed = i64::try_from(selected.len()).unwrap_or(i64::MAX) != key.record_count
                || selected.iter().any(|transaction| {
                    timestamp(&transaction["updatedAt"]).is_some_and(|at| at > key.issued_at)
                });
            Ok((selected, changed))
        })
        .map_err(internal)?;
    let source_dimension = dimension_name(key.dimension);
    let complete = |data: Value, message: &'static str| {
        let mut messages = vec![message];
        if changed {
            messages.push(RECORDS_CHANGED);
        }
        Ok((data, messages))
    };

    if selected.len() == 1 {
        let transaction = with_reference_names(core, user_id, TRANSACTIONS, selected)
            .map_err(internal)?
            .pop();
        return complete(
            json!({
                "mode": "transaction",
                "sourceDimension": source_dimension,
                "mayDifferFromChart": changed,
                "transaction": transaction,
                "totalItems": 1,
                "pageNumber": 1,
                "pageSize": 1,
                "totalPages": 1,
            }),
            TRANSACTION_RETRIEVED,
        );
    }
    if let Some((dimension, granularity)) = target.filter(|_| selected.len() > 1) {
        let (from, to) = narrowed_period(&key);
        let criteria = Criteria {
            dimension,
            granularity,
            from,
            to,
            rollup_categories: false,
            filters: key.filters.clone(),
            selections: key.selections.clone(),
        };
        let display =
            display_currency(core, user_id, Some(key.display_currency_code.clone()), true)?;
        let aggregated = core
            .store
            .read(user_id, |records| {
                aggregation(records, user_id, &criteria, &display)
            })
            .map_err(internal)?;
        return complete(
            json!({
                "mode": "aggregation",
                "sourceDimension": source_dimension,
                "dimension": dimension_name(dimension),
                "mayDifferFromChart": changed,
                "buckets": aggregated["buckets"],
                "totalItems": 0,
                "pageNumber": 0,
                "pageSize": 0,
                "totalPages": 0,
            }),
            AGGREGATION_LEVEL_RETRIEVED,
        );
    }

    selected.sort_by(|left, right| {
        let text = |record: &Value, field: &str| record[field].as_str().map(str::to_owned);
        let by = |field: &str| text(right, field).cmp(&text(left, field));
        by("occurredOn")
            .then_with(|| by("createdAt"))
            .then_with(|| by("id"))
    });
    let page_size = page_size.min(MAXIMUM_PAGE_SIZE);
    let total_items = selected.len();
    let size = usize::try_from(page_size).unwrap_or(usize::MAX);
    let skip = usize::try_from((page_number - 1).saturating_mul(page_size)).unwrap_or(usize::MAX);
    let page: Vec<Value> = selected.into_iter().skip(skip).take(size).collect();
    let page = with_reference_names(core, user_id, TRANSACTIONS, page).map_err(internal)?;
    complete(
        json!({
            "mode": "transactions",
            "sourceDimension": source_dimension,
            "mayDifferFromChart": changed,
            "transactions": page,
            "pageNumber": page_number,
            "pageSize": page_size,
            "totalItems": total_items,
            "totalPages": total_items.div_ceil(size.max(1)),
        }),
        TRANSACTIONS_RETRIEVED,
    )
}

/// What the figures are read against: the transactions, and every record they are filed under,
/// soft-deleted ones included.
struct Ledger {
    transactions: Vec<Value>,
    categories: HashMap<String, Value>,
    accounts: HashMap<String, Value>,
    cards: HashMap<String, Value>,
    counterparties: HashMap<String, Value>,
    tags: HashMap<String, Value>,
}

impl Ledger {
    fn read(records: &RecordTransaction<'_>) -> Result<Self, StoreError> {
        let by_id = |resource: &str| -> Result<HashMap<String, Value>, StoreError> {
            Ok(records
                .records(resource, true)?
                .into_iter()
                .filter_map(|record| Some((key_text(&record["id"])?, record)))
                .collect())
        };
        Ok(Self {
            transactions: records.records(TRANSACTIONS, false)?,
            categories: by_id(CATEGORIES)?,
            accounts: by_id(ACCOUNTS)?,
            cards: by_id(CARDS)?,
            counterparties: by_id(COUNTERPARTIES)?,
            tags: by_id(TAGS)?,
        })
    }

    fn deleted(set: &HashMap<String, Value>, id: &Value) -> bool {
        key_text(id)
            .and_then(|id| set.get(&id))
            .is_some_and(|record| record["isDeleted"].as_bool().unwrap_or(false))
    }

    /// `TransactionVisibility.WhereLive`: a live category, and a live account or card.
    fn is_live(&self, transaction: &Value) -> bool {
        key_text(&transaction["categoryId"]).is_some_and(|id| self.categories.contains_key(&id))
            && !Self::deleted(&self.categories, &transaction["categoryId"])
            && !Self::deleted(&self.accounts, &transaction["financialAccountId"])
            && !Self::deleted(&self.cards, &transaction["creditCardId"])
    }

    fn live_tag(&self, id: &str) -> Option<&Value> {
        self.tags
            .get(id)
            .filter(|tag| !tag["isDeleted"].as_bool().unwrap_or(false))
    }

    fn has_tag(&self, transaction: &Value, id: &str, live_only: bool) -> bool {
        transaction["tagIds"].as_array().is_some_and(|tags| {
            tags.iter()
                .filter_map(key_text)
                .any(|tag| tag == id && (!live_only || self.live_tag(id).is_some()))
        })
    }

    /// The root of a category's parent chain, `category_roots`.
    fn root_of(&self, id: &str) -> Option<String> {
        let mut current = id.to_owned();
        for _ in 0..=self.categories.len() {
            let parent = key_text(&self.categories.get(&current)?["parentId"]);
            match parent {
                Some(parent) => current = parent,
                None => return Some(current),
            }
        }
        None
    }

    /// A category and every category under it, soft-deleted ones included.
    fn descendants_of(&self, id: &str) -> HashSet<String> {
        let mut found = HashSet::new();
        let mut pending = vec![id.to_owned()];
        while let Some(current) = pending.pop() {
            if !found.insert(current.clone()) {
                continue;
            }
            pending.extend(
                self.categories
                    .iter()
                    .filter(|(_, category)| {
                        key_text(&category["parentId"]).as_deref() == Some(current.as_str())
                    })
                    .map(|(child, _)| child.clone()),
            );
        }
        found
    }

    /// `BuildSelectionWhere`: the aggregation's test of one selection.
    fn selects(&self, transaction: &Value, selection: &Selection, on: NaiveDate) -> bool {
        let field = |name: &str| key_text(&transaction[name]);
        let value = selection.value.to_lowercase();
        match selection.dimension {
            PERIOD => selection
                .from
                .zip(selection.to)
                .is_some_and(|(from, to)| on >= from && on <= to),
            CATEGORY if selection.rollup_categories => field("categoryId")
                .and_then(|category| self.root_of(&category))
                .is_some_and(|root| root == value),
            CATEGORY => field("categoryId").is_some_and(|id| id == value),
            ACCOUNT => field("financialAccountId").is_some_and(|id| id == value),
            CARD => field("creditCardId").is_some_and(|id| id == value),
            COUNTERPARTY if value == NONE => field("counterpartyId").is_none(),
            COUNTERPARTY => field("counterpartyId").is_some_and(|id| id == value),
            TAG => self.has_tag(transaction, &value, true),
            _ => false,
        }
    }

    /// `ResolveDimension`: the buckets one transaction falls in: none, one, or one per tag.
    fn buckets_of(
        &self,
        transaction: &Value,
        criteria: &Criteria,
        on: NaiveDate,
    ) -> Vec<(String, String, Option<NaiveDate>)> {
        let named = |set: &HashMap<String, Value>,
                     field: &str|
         -> Vec<(String, String, Option<NaiveDate>)> {
            key_text(&transaction[field])
                .and_then(|id| {
                    let record = set.get(&id)?;
                    (!record["isDeleted"].as_bool().unwrap_or(false))
                        .then(|| (id, text(&record["name"]), None))
                })
                .into_iter()
                .collect()
        };
        match criteria.dimension {
            PERIOD => {
                let start = period_start(on, criteria.granularity.unwrap_or(DAY));
                vec![(start.to_string(), start.to_string(), Some(start))]
            }
            CATEGORY if criteria.rollup_categories => key_text(&transaction["categoryId"])
                .and_then(|category| self.root_of(&category))
                .and_then(|root| {
                    let record = self.categories.get(&root)?;
                    (!record["isDeleted"].as_bool().unwrap_or(false))
                        .then(|| (root, text(&record["name"]), None))
                })
                .into_iter()
                .collect(),
            CATEGORY => key_text(&transaction["categoryId"])
                .and_then(|id| Some((id.clone(), text(&self.categories.get(&id)?["name"]), None)))
                .into_iter()
                .collect(),
            ACCOUNT => named(&self.accounts, "financialAccountId"),
            CARD => named(&self.cards, "creditCardId"),
            COUNTERPARTY => match key_text(&transaction["counterpartyId"])
                .and_then(|id| Some((id.clone(), self.counterparties.get(&id)?)))
            {
                None => vec![(NONE.to_owned(), NO_COUNTERPARTY.to_owned(), None)],
                Some((_, record)) if record["isDeleted"].as_bool().unwrap_or(false) => Vec::new(),
                Some((id, record)) => vec![(id, text(&record["name"]), None)],
            },
            TAG => transaction["tagIds"]
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(key_text)
                .filter_map(|id| Some((id.clone(), text(&self.live_tag(&id)?["name"]), None)))
                .collect(),
            _ => Vec::new(),
        }
    }

    /// `SelectTransactionsAsync`: the live, non-transfer transactions behind a bucket.
    fn drilled(&self, key: &DrillKey) -> Vec<Value> {
        let (from, to) = narrowed_period(key);
        let required_tags: Vec<String> = key
            .selections
            .iter()
            .filter(|selection| selection.dimension == TAG)
            .map(|selection| selection.value.to_lowercase())
            .collect();
        let rollups: HashMap<String, HashSet<String>> = key
            .selections
            .iter()
            .filter(|selection| selection.dimension == CATEGORY && selection.rollup_categories)
            .map(|selection| {
                let root = selection.value.to_lowercase();
                (root.clone(), self.descendants_of(&root))
            })
            .collect();
        self.transactions
            .iter()
            .filter(|transaction| self.is_live(transaction) && !transfer::is_leg(transaction))
            .filter(|transaction| {
                date_field(transaction, "occurredOn").is_some_and(|on| on >= from && on <= to)
            })
            .filter(|transaction| passes(transaction, &key.filters, self))
            .filter(|transaction| {
                required_tags
                    .iter()
                    .all(|tag| self.has_tag(transaction, tag, false))
            })
            .filter(|transaction| {
                key.selections.iter().all(|selection| {
                    let field = |name: &str| key_text(&transaction[name]);
                    let value = selection.value.to_lowercase();
                    match selection.dimension {
                        ACCOUNT => field("financialAccountId").is_some_and(|id| id == value),
                        CARD => field("creditCardId").is_some_and(|id| id == value),
                        CATEGORY if selection.rollup_categories => {
                            field("categoryId").is_some_and(|id| {
                                rollups.get(&value).is_some_and(|set| set.contains(&id))
                            })
                        }
                        CATEGORY => field("categoryId").is_some_and(|id| id == value),
                        COUNTERPARTY if value == NONE => field("counterpartyId").is_none(),
                        COUNTERPARTY => field("counterpartyId").is_some_and(|id| id == value),
                        _ => true,
                    }
                })
            })
            .cloned()
            .collect()
    }

    /// The transaction's currency: its own, else its account's or card's.
    fn currency_of(&self, transaction: &Value) -> String {
        let own = currency(&transaction["currencyCode"]);
        if !own.is_empty() {
            return own;
        }
        key_text(&transaction["financialAccountId"])
            .and_then(|id| self.accounts.get(&id))
            .or_else(|| key_text(&transaction["creditCardId"]).and_then(|id| self.cards.get(&id)))
            .map(|target| currency(&target["currencyCode"]))
            .unwrap_or_default()
    }
}

/// The filters both the aggregation and the drill-down apply.
fn passes(transaction: &Value, filters: &Filters, ledger: &Ledger) -> bool {
    let same = |field: &str, id: Option<Uuid>| {
        id.is_none_or(|id| key_text(&transaction[field]) == Some(id.to_string()))
    };
    if !same("financialAccountId", filters.financial_account_id)
        || !same("creditCardId", filters.credit_card_id)
        || !same("categoryId", filters.category_id)
        || !same("counterpartyId", filters.counterparty_id)
    {
        return false;
    }
    if filters
        .tag_id
        .is_some_and(|tag| !ledger.has_tag(transaction, &tag.to_string(), true))
    {
        return false;
    }
    if filters
        .direction
        .is_some_and(|direction| transaction["direction"].as_i64() != Some(direction))
    {
        return false;
    }
    let amount = value_decimal(&transaction["amount"]).unwrap_or_default();
    let bound = |text: &Option<String>| text.as_deref().and_then(decimal);
    if bound(&filters.minimum_amount).is_some_and(|minimum| amount < minimum)
        || bound(&filters.maximum_amount).is_some_and(|maximum| amount > maximum)
    {
        return false;
    }
    filters.text.as_ref().is_none_or(|needle| {
        transaction["description"]
            .as_str()
            .is_some_and(|description| description.to_lowercase().contains(&needle.to_lowercase()))
    })
}

/// `NarrowedPeriod`: the key's range cut to its period selections.
fn narrowed_period(key: &DrillKey) -> (NaiveDate, NaiveDate) {
    key.selections
        .iter()
        .filter(|selection| selection.dimension == PERIOD)
        .fold((key.from, key.to), |(from, to), selection| {
            (
                selection.from.map_or(from, |start| from.max(start)),
                selection.to.map_or(to, |end| to.min(end)),
            )
        })
}

fn finer(granularity: Option<i64>) -> Option<i64> {
    match granularity {
        Some(YEAR) => Some(QUARTER),
        Some(QUARTER) => Some(MONTH),
        Some(MONTH | WEEK) => Some(DAY),
        _ => None,
    }
}

/// `PeriodStart`: weeks start on Monday.
fn period_start(on: NaiveDate, granularity: i64) -> NaiveDate {
    let first = |month: u32| NaiveDate::from_ymd_opt(on.year(), month, 1).unwrap_or(on);
    match granularity {
        WEEK => on - Duration::days(i64::from(on.weekday().num_days_from_monday())),
        MONTH => first(on.month()),
        QUARTER => first((on.month() - 1) / 3 * 3 + 1),
        YEAR => first(1),
        _ => on,
    }
}

fn next_period(start: NaiveDate, granularity: i64) -> NaiveDate {
    let months = |count: u32| {
        start
            .checked_add_months(Months::new(count))
            .unwrap_or(NaiveDate::MAX)
    };
    match granularity {
        WEEK => start + Duration::days(7),
        MONTH => months(1),
        QUARTER => months(3),
        YEAR => months(12),
        _ => start + Duration::days(1),
    }
}

fn period_label(start: NaiveDate, granularity: i64) -> String {
    match granularity {
        WEEK => format!("{start} - {}", start + Duration::days(6)),
        MONTH => start.format("%Y-%m").to_string(),
        QUARTER => format!("{}-Q{}", start.year(), (start.month() - 1) / 3 + 1),
        YEAR => start.format("%Y").to_string(),
        _ => start.to_string(),
    }
}

/// `StringComparer.OrdinalIgnoreCase`.
fn ignoring_case(left: &str, right: &str) -> Ordering {
    left.chars()
        .flat_map(char::to_uppercase)
        .cmp(right.chars().flat_map(char::to_uppercase))
}

fn parse_dimension(value: &str) -> Option<i64> {
    let value = value.trim();
    DIMENSIONS
        .iter()
        .find(|(name, _)| name.eq_ignore_ascii_case(value))
        .map(|(_, dimension)| *dimension)
}

fn parse_granularity(value: &str) -> Option<i64> {
    let value = value.trim();
    GRANULARITIES
        .iter()
        .find(|(name, _)| name.eq_ignore_ascii_case(value))
        .map(|(_, granularity)| *granularity)
}

fn dimension_name(dimension: i64) -> &'static str {
    DIMENSIONS
        .iter()
        .find(|(_, value)| *value == dimension)
        .map_or("", |(name, _)| name)
}

fn granularity_name(granularity: i64) -> &'static str {
    GRANULARITIES
        .iter()
        .find(|(_, value)| *value == granularity)
        .map_or("", |(name, _)| name)
}

fn unknown_dimension(value: &str) -> String {
    format!("Dimension '{value}' is not supported. Supported dimensions: {SUPPORTED_DIMENSIONS}.")
}

/// The key's payload, then its HMAC-SHA256 under this process' secret, each base64url.
fn seal(key: &DrillKey) -> String {
    let payload = serde_json::to_vec(key).unwrap_or_default();
    format!(
        "{}.{}",
        URL_SAFE_NO_PAD.encode(&payload),
        URL_SAFE_NO_PAD.encode(hmac_sha256(secret(), &payload))
    )
}

/// `TryDecode`, `IsValid` and the expiry check: a key this process sealed, still valid at `now`.
fn open(key: &str, now: DateTime<Utc>) -> Option<DrillKey> {
    open_with(secret(), key, now)
}

fn open_with(secret: &[u8], key: &str, now: DateTime<Utc>) -> Option<DrillKey> {
    let (payload, mac) = key.trim().split_once('.')?;
    let payload = URL_SAFE_NO_PAD.decode(payload).ok()?;
    let mac = URL_SAFE_NO_PAD.decode(mac).ok()?;
    let expected = hmac_sha256(secret, &payload);
    if mac.len() != expected.len()
        || mac
            .iter()
            .zip(expected.iter())
            .fold(0_u8, |difference, (left, right)| {
                difference | (left ^ right)
            })
            != 0
    {
        return None;
    }
    let key: DrillKey = serde_json::from_slice(&payload).ok()?;
    let valid_selection = |selection: &Selection| match selection.dimension {
        PERIOD => selection
            .from
            .zip(selection.to)
            .is_some_and(|(from, to)| from <= to),
        COUNTERPARTY if selection.value == NONE => true,
        CATEGORY | ACCOUNT | CARD | COUNTERPARTY | TAG => {
            Uuid::from_str(&selection.value).is_ok_and(|id| !id.is_nil())
        }
        _ => false,
    };
    let valid = key.version == 1
        && !key.owner_id.is_nil()
        && key.from <= key.to
        && key.issued_at < key.expires_at
        && key.record_count >= 0
        && !key.display_currency_code.trim().is_empty()
        && !key.selections.is_empty()
        && (PERIOD..=TAG).contains(&key.dimension)
        && key
            .granularity
            .is_none_or(|granularity| (DAY..=YEAR).contains(&granularity))
        && key.selections.iter().all(valid_selection)
        && key.expires_at > now;
    valid.then_some(key)
}

/// A secret drawn once per process from the operating system's random source.
fn secret() -> &'static [u8; 32] {
    static SECRET: OnceLock<[u8; 32]> = OnceLock::new();
    SECRET.get_or_init(|| {
        let mut secret = [0_u8; 32];
        secret[..16].copy_from_slice(Uuid::new_v4().as_bytes());
        secret[16..].copy_from_slice(Uuid::new_v4().as_bytes());
        secret
    })
}

/// HMAC-SHA256 (RFC 2104).
fn hmac_sha256(key: &[u8], message: &[u8]) -> [u8; 32] {
    const BLOCK: usize = 64;
    let mut block = [0_u8; BLOCK];
    if key.len() > BLOCK {
        block[..32].copy_from_slice(&Sha256::digest(key));
    } else {
        block[..key.len()].copy_from_slice(key);
    }
    let pad = |byte: u8| block.map(|value| value ^ byte);
    let inner = Sha256::new()
        .chain_update(pad(0x36))
        .chain_update(message)
        .finalize();
    Sha256::new()
        .chain_update(pad(0x5c))
        .chain_update(inner)
        .finalize()
        .into()
}

fn refused(errors: Vec<String>) -> (c_int, String) {
    (
        FORTUNA_STATUS_BAD_REQUEST,
        serialize(&DataOutput::<Value>::failures(errors)),
    )
}

/// A query value, absent when null or blank text.
fn present(request: &OperationRequest, name: &str) -> Option<Value> {
    match query_value(request, name)? {
        Value::Null => None,
        Value::String(text) if text.trim().is_empty() => None,
        value => Some(value.clone()),
    }
}

fn as_text(value: &Value) -> Option<Value> {
    match value {
        Value::String(text) => Some(Value::String(text.clone())),
        Value::Number(number) => Some(Value::String(number.to_string())),
        Value::Bool(flag) => Some(Value::String(flag.to_string())),
        _ => None,
    }
}

fn as_date(value: &Value) -> Option<Value> {
    date(value.as_str()?).map(|on| Value::String(on.to_string()))
}

fn as_uuid(value: &Value) -> Option<Value> {
    uuid(value).map(|id| Value::String(id.to_string()))
}

fn as_bool(value: &Value) -> Option<Value> {
    match value {
        Value::Bool(flag) => Some(Value::Bool(*flag)),
        Value::String(text) => match text.trim().to_ascii_lowercase().as_str() {
            "true" => Some(Value::Bool(true)),
            "false" => Some(Value::Bool(false)),
            _ => None,
        },
        _ => None,
    }
}

fn as_integer(value: &Value) -> Option<Value> {
    match value {
        Value::Number(number) => number.as_i64().map(Value::from),
        Value::String(text) => text.trim().parse::<i64>().ok().map(Value::from),
        _ => None,
    }
}

/// `TransactionDirection` by number or name.
fn as_direction(value: &Value) -> Option<Value> {
    match value.as_str().map(|text| text.trim().to_ascii_lowercase()) {
        Some(name) if name == "expense" => Some(Value::from(1)),
        Some(name) if name == "earning" => Some(Value::from(EARNING)),
        _ => as_integer(value),
    }
}

fn as_decimal(value: &Value) -> Option<Value> {
    let text = match value {
        Value::String(text) => text.clone(),
        Value::Number(number) => number.to_string(),
        _ => return None,
    };
    decimal(&text).map(|amount| Value::String(amount.to_string()))
}

fn signed(transaction: &Value) -> Decimal {
    let amount = value_decimal(&transaction["amount"]).unwrap_or_default();
    if transaction["direction"].as_i64() == Some(EARNING) {
        amount
    } else {
        -amount
    }
}

fn date_field(record: &Value, name: &str) -> Option<NaiveDate> {
    record[name].as_str()?.get(..10).and_then(date)
}

fn date(text: &str) -> Option<NaiveDate> {
    NaiveDate::parse_from_str(text.trim(), "%Y-%m-%d").ok()
}

fn timestamp(value: &Value) -> Option<DateTime<Utc>> {
    DateTime::parse_from_rfc3339(value.as_str()?)
        .ok()
        .map(|at| at.with_timezone(&Utc))
}

fn decimal(text: &str) -> Option<Decimal> {
    Decimal::from_str(text.trim()).ok()
}

fn uuid(value: &Value) -> Option<Uuid> {
    Uuid::from_str(value.as_str()?.trim()).ok()
}

/// An id as the store keeps it, lower-cased.
fn key_text(value: &Value) -> Option<String> {
    uuid(value).map(|id| id.to_string())
}

fn text(value: &Value) -> String {
    value.as_str().unwrap_or_default().to_owned()
}

fn currency(value: &Value) -> String {
    value
        .as_str()
        .unwrap_or_default()
        .trim()
        .to_ascii_uppercase()
}

#[cfg(test)]
mod tests {
    use chrono::{Duration, NaiveDate, Utc};
    use uuid::Uuid;

    use super::{DAY, DrillKey, Filters, PERIOD, Selection, hmac_sha256, open_with, seal, secret};

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|byte| format!("{byte:02x}")).collect()
    }

    #[test]
    fn given_rfc_4231_vectors_when_signed_then_the_macs_match() {
        assert_eq!(
            "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843",
            hex(&hmac_sha256(b"Jefe", b"what do ya want for nothing?"))
        );
        assert_eq!(
            "60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54",
            hex(&hmac_sha256(
                &[0xaa; 131],
                b"Test Using Larger Than Block-Size Key - Hash Key First"
            ))
        );
    }

    #[test]
    fn given_a_sealed_key_when_opened_then_only_its_own_unexpired_key_opens() {
        let issued_at = Utc::now();
        let day = NaiveDate::from_ymd_opt(2026, 1, 1).unwrap();
        let key = DrillKey {
            version: 1,
            owner_id: Uuid::new_v4(),
            issued_at,
            expires_at: issued_at + Duration::minutes(15),
            dimension: PERIOD,
            granularity: Some(DAY),
            display_currency_code: "BRL".to_owned(),
            from: day,
            to: day,
            selections: vec![Selection {
                dimension: PERIOD,
                value: "2026-01-01".to_owned(),
                rollup_categories: false,
                from: Some(day),
                to: Some(day),
            }],
            record_count: 2,
            filters: Filters::default(),
        };
        let sealed = seal(&key);
        let opened = open_with(secret(), &sealed, issued_at).unwrap();
        assert_eq!(key.owner_id, opened.owner_id);
        assert!(open_with(secret(), &sealed, issued_at + Duration::minutes(15)).is_none());
        assert!(open_with(&[7; 32], &sealed, issued_at).is_none());
        let mut expired = key.clone();
        expired.expires_at = issued_at;
        assert!(open_with(secret(), &seal(&expired), issued_at - Duration::minutes(1)).is_none());
        let mut unselected = key;
        unselected.selections.clear();
        assert!(open_with(secret(), &seal(&unselected), issued_at).is_none());
    }
}
