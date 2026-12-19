//! The net position (UC-70), the cash-flow projection (UC-71) and the committed obligations
//! (UC-72), ported from the HTTP host's `GetNetPositionQueryHandler`, `EfNetPositionReader`,
//! `ProjectCashFlowQueryHandler`, `EfCashFlowProjectionReader`,
//! `ListCommittedObligationsQueryHandler`, `EfCommittedObligationReader` and `FigureConverter`,
//! with the same rules, messages and statuses (#200).

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::ffi::c_int;

use chrono::{Datelike, Duration, NaiveDate, Utc};
use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Value, json};
use uuid::Uuid;

use super::operation::{
    OperationRequest, OperationSpec, account_balance, currency_minor_units, currency_supported,
    decimal_number, failure, project_payload, query_string, success, value_decimal,
};
use super::persistence::{RecordTransaction, StoreError};
use super::planning::investment_position;
use super::recurrence::occurrences_between;
use super::search::applicable_rate;
use super::statement;
use super::transfer;
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_INTERNAL_ERROR,
    FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_OK, INTERNAL_ERROR, serialize,
};

const ACCOUNTS: &str = "accounts";
const CARDS: &str = "credit-cards";
const CATEGORIES: &str = "categories";
const INVESTMENTS: &str = "investments";
const TRANSACTIONS: &str = "transactions";
const RULES: &str = "recurring-transactions";
const PLANS: &str = "installment-plans";
const RATES: &str = "exchange-rates";

const PROFILE_NOT_FOUND: &str = "The user profile was not found.";
const DISPLAY_CURRENCY_INVALID: &str = "DisplayCurrencyCode must be a three-letter currency code.";
const DISPLAY_CURRENCY_UNSUPPORTED: &str = "The display currency is not supported.";
/// `FigureConversionMessages.RateUnavailable`.
const RATE_UNAVAILABLE: &str = "No exchange rate has ever been stored for this currency pair.";

const NET_POSITION_RETRIEVED: &str = "The net position was retrieved successfully.";
const NET_POSITION_PARTIAL: &str =
    "The net position was returned by source currency because one or more rates were unavailable.";
const AS_OF_OUT_OF_RANGE: &str = "AsOf must be between 1900-01-01 and 2100-12-31.";

const CASH_FLOW_RETRIEVED: &str = "The cash-flow projection was retrieved successfully.";
const CASH_FLOW_PARTIAL: &str =
    "The cash-flow projection excludes figures whose exchange rate is unavailable.";
const NO_PROJECTION_INPUTS: &str =
    "No recurring transactions or committed obligations fall within the horizon.";
const INSUFFICIENT_HISTORY: &str =
    "The estimated component was omitted because fewer than 30 days of history are available.";
const PERIODICITY_INVALID: &str = "Periodicity is not supported.";

const COMMITMENTS_RETRIEVED: &str = "The committed obligations were retrieved successfully.";
const COMMITMENTS_PARTIAL: &str =
    "The committed obligations include source amounts because one or more rates were unavailable.";

const HORIZON_REQUIRED: &str = "HorizonDays must be greater than zero.";
/// `FORTUNA_PROJECTION_MAX_HORIZON_DAYS`' default; the native core has no such setting.
const MAXIMUM_HORIZON_DAYS: i64 = 366;
/// `CashFlowProjectionOptions`' history window and the history an estimate needs.
const HISTORICAL_LOOKBACK_DAYS: i64 = 90;
const MINIMUM_HISTORY_DAYS: i64 = 30;

/// `TransactionDirection.Earning`.
const EARNING: i64 = 2;

/// `CashFlowPeriodicity`.
const DAILY: i64 = 1;
const WEEKLY: i64 = 2;
const MONTHLY: i64 = 3;

/// `CashFlowFigureKind`.
const RECORDED: i64 = 1;
const PROJECTED: i64 = 2;
const COMMITTED: i64 = 3;
const ESTIMATED: i64 = 4;

/// `CommittedObligationKind`.
const INSTALLMENT: i64 = 1;
const STATEMENT: i64 = 2;

/// Answers `GET /api/reports/net-position`, `GET /api/projections/cash-flow` and
/// `GET /api/projections/commitments`.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
) -> (c_int, String) {
    let today = Utc::now().date_naive();
    let requested_display = query_string(request, "DisplayCurrencyCode");
    let mut errors = Vec::new();
    let answer = match operation.path {
        "/api/reports/net-position" => {
            push_display_error(&mut errors, requested_display.as_deref());
            let as_of = match query_string(request, "AsOf") {
                None => Some(today),
                Some(text) => match date(&text) {
                    Some(date) if in_as_of_range(date) => Some(date),
                    Some(_) => {
                        errors.push(AS_OF_OUT_OF_RANGE.to_owned());
                        None
                    }
                    None => {
                        errors.push("AsOf: The request is invalid.".to_owned());
                        None
                    }
                },
            };
            if !errors.is_empty() {
                return refused(errors);
            }
            let display = match display_currency(core, user_id, requested_display, true) {
                Ok(display) => display,
                Err(refusal) => return refusal,
            };
            let as_of = as_of.unwrap_or(today);
            core.store
                .read(user_id, |records| net_position(records, &display, as_of))
        }
        "/api/projections/cash-flow" | "/api/projections/commitments" => {
            let horizon = query_integer(request, "HorizonDays");
            match horizon {
                Err(()) => errors.push("HorizonDays: The request is invalid.".to_owned()),
                Ok(days) if days <= 0 => errors.push(HORIZON_REQUIRED.to_owned()),
                Ok(days) if days > MAXIMUM_HORIZON_DAYS => errors.push(format!(
                    "HorizonDays cannot exceed the configured maximum of {MAXIMUM_HORIZON_DAYS} days."
                )),
                Ok(_) => {}
            }
            push_display_error(&mut errors, requested_display.as_deref());
            let cash_flow = operation.path == "/api/projections/cash-flow";
            let periodicity = if cash_flow {
                match periodicity(request) {
                    Ok(Some(periodicity)) => periodicity,
                    Ok(None) => {
                        errors.push(PERIODICITY_INVALID.to_owned());
                        MONTHLY
                    }
                    Err(()) => {
                        errors.push("Periodicity: The request is invalid.".to_owned());
                        MONTHLY
                    }
                }
            } else {
                MONTHLY
            };
            let include_estimate = match query_boolean(request, "IncludeEstimate") {
                Ok(include) => include,
                Err(()) => {
                    errors.push("IncludeEstimate: The request is invalid.".to_owned());
                    false
                }
            };
            if !errors.is_empty() {
                return refused(errors);
            }
            let display = match display_currency(core, user_id, requested_display, false) {
                Ok(display) => display,
                Err(refusal) => return refusal,
            };
            let through = today + Duration::days(horizon.unwrap_or_default());
            core.store.read(user_id, |records| {
                if cash_flow {
                    cash_flow_projection(
                        records,
                        &display,
                        today,
                        through,
                        periodicity,
                        include_estimate,
                    )
                } else {
                    committed_obligations(records, &display, today, through)
                }
            })
        }
        _ => return failure(FORTUNA_STATUS_NOT_FOUND, INTERNAL_ERROR),
    };
    match answer {
        Ok((data, message)) => success(
            FORTUNA_STATUS_OK,
            project_payload(operation.response_schema, &data),
            message,
        ),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `EfNetPositionReader` and `GetNetPositionQueryHandler`: what live accounts, investments and
/// cards amount to on `as_of`, per currency, each converted at `as_of`.
fn net_position(
    records: &RecordTransaction<'_>,
    display: &str,
    as_of: NaiveDate,
) -> Result<(Value, &'static str), StoreError> {
    let transactions = records.records(TRANSACTIONS, false)?;
    // Accounts, investments and cards per currency.
    let mut groups: BTreeMap<String, [Decimal; 3]> = BTreeMap::new();
    for account in records.records(ACCOUNTS, false)? {
        let balance = account_balance(&account, &transactions, as_of);
        groups.entry(currency_of(&account)).or_default()[0] += balance;
    }
    let created_by = |record: &Value| date_field(record, "createdAt").is_none_or(|on| on <= as_of);
    for investment in records.records(INVESTMENTS, false)? {
        if created_by(&investment) {
            let position = investment_position(records, &investment, as_of)?;
            groups.entry(currency_of(&investment)).or_default()[1] += position;
        }
    }
    for card in records.records(CARDS, false)? {
        if !created_by(&card) {
            continue;
        }
        let owed: Decimal = transactions
            .iter()
            .filter(|transaction| transaction["creditCardId"] == card["id"])
            .filter(|transaction| {
                date_field(transaction, "occurredOn").is_some_and(|on| on <= as_of)
            })
            .map(|transaction| signed(transaction).map_or(Decimal::ZERO, |amount| -amount))
            .sum();
        groups.entry(currency_of(&card)).or_default()[2] += owed;
    }

    let rates = records.records(RATES, false)?;
    let mut converter = Converter::new(display, &rates);
    let mut converted = Vec::new();
    let currency_groups: Vec<Value> = groups
        .into_iter()
        .map(|(currency, [accounts, investments, cards])| {
            let net = accounts + investments - cards;
            let conversion = converter.convert(&currency, net, as_of);
            converted.push(conversion.value);
            json!({
                "sourceCurrencyCode": currency,
                "financialAccounts": decimal_number(accounts),
                "investments": decimal_number(investments),
                "creditCards": decimal_number(cards),
                "sourceNet": decimal_number(net),
                "displayNet": converter.round_optional(conversion.value),
                "appliedRate": conversion.rate.map(|rate| rate["rate"].clone()),
                "rateDate": conversion.rate.map(|rate| rate["rateDate"].clone()),
                "rateSource": conversion.rate.map(|rate| rate["source"].clone()),
                "unconvertedReason": conversion.unconverted_reason(),
            })
        })
        .collect();
    let total = converter.total(converted);
    Ok((
        json!({
            "asOf": as_of.to_string(),
            "displayCurrencyCode": display,
            "total": total.map(decimal_number),
            "isFullyConverted": total.is_some(),
            "currencyGroups": currency_groups,
            "missingRates": converter.missing_rates(),
        }),
        if total.is_some() {
            NET_POSITION_RETRIEVED
        } else {
            NET_POSITION_PARTIAL
        },
    ))
}

/// One dated figure of the cash-flow projection, in its own currency.
struct Flow {
    date: NaiveDate,
    currency: String,
    amount: Decimal,
    kind: i64,
}

/// `EfCashFlowProjectionReader` and `ProjectCashFlowQueryHandler`: today's balances rolled forward
/// through `through` by the recurring rules (projected), the installments and closed statements
/// (committed) and, when asked, the daily average of recent history (estimated).
fn cash_flow_projection(
    records: &RecordTransaction<'_>,
    display: &str,
    as_of: NaiveDate,
    through: NaiveDate,
    periodicity: i64,
    include_estimate: bool,
) -> Result<(Value, &'static str), StoreError> {
    let first_day = as_of.succ_opt().ok_or(StoreError)?;
    let history_from = as_of - Duration::days(HISTORICAL_LOOKBACK_DAYS - 1);
    let transactions = records.records(TRANSACTIONS, false)?;
    let accounts = records.records(ACCOUNTS, false)?;
    let cards = records.records(CARDS, false)?;
    let targets = live_targets(&accounts, &cards);

    // Balances: the opening balance plus every live movement up to today, whenever opened.
    let mut balances = Vec::new();
    for account in &accounts {
        let moved: Decimal = transactions
            .iter()
            .filter(|transaction| transaction["financialAccountId"] == account["id"])
            .filter(|transaction| {
                date_field(transaction, "occurredOn").is_some_and(|on| on <= as_of)
            })
            .filter_map(signed)
            .sum();
        let opening = value_decimal(&account["openingBalance"]).unwrap_or_default();
        balances.push((currency_of(account), opening + moved));
    }

    let mut future = Vec::new();
    let live_categories: Vec<Uuid> = records
        .records(CATEGORIES, false)?
        .iter()
        .filter_map(|category| uuid(&category["id"]))
        .collect();
    for rule in records.records(RULES, false)? {
        let target = uuid(&rule["financialAccountId"]).or_else(|| uuid(&rule["creditCardId"]));
        let Some(target_currency) = target.and_then(|target| targets.get(&target)) else {
            continue;
        };
        let category_live =
            uuid(&rule["categoryId"]).is_some_and(|id| live_categories.contains(&id));
        let starts_in_time = date_field(&rule, "startsOn").is_some_and(|on| on <= through);
        let still_running = date_field(&rule, "endsOn").is_none_or(|ends| ends >= first_day);
        if !category_live || !starts_in_time || !still_running {
            continue;
        }
        let from = match date_field(&rule, "lastMaterializedOn") {
            Some(last) if last >= first_day => last.succ_opt().ok_or(StoreError)?,
            _ => first_day,
        };
        let Some(amount) = signed(&rule) else {
            continue;
        };
        for date in occurrences_between(&rule, from, through) {
            future.push(Flow {
                date,
                currency: target_currency.clone(),
                amount,
                kind: PROJECTED,
            });
        }
    }
    for installment in live_installments(records, &transactions, &targets)? {
        let Some(date) = date_field(installment, "occurredOn") else {
            continue;
        };
        if date >= first_day && date <= through {
            future.push(Flow {
                date,
                currency: transaction_currency(installment, &targets),
                amount: signed(installment).unwrap_or_default(),
                kind: COMMITTED,
            });
        }
    }
    for (statement, currency, amount_due) in closed_statements(records, &targets, through)? {
        let due = date_field(&statement, "dueDate").ok_or(StoreError)?;
        future.push(Flow {
            date: due.max(first_day),
            currency,
            amount: -amount_due,
            kind: COMMITTED,
        });
    }
    future.sort_by_key(|flow| flow.date);

    let rates = records.records(RATES, false)?;
    let mut converter = Converter::new(display, &rates);
    // Balances convert at today's rate; flows at their own date. A figure without a rate is
    // left out and reported instead.
    let starting: Decimal = balances
        .iter()
        .map(|(currency, amount)| {
            converter
                .convert(currency, *amount, as_of)
                .value
                .unwrap_or_default()
        })
        .sum();
    let converted: Vec<(NaiveDate, i64, Decimal)> = future
        .iter()
        .filter_map(|flow| {
            converter
                .convert(&flow.currency, flow.amount, flow.date)
                .value
                .map(|value| (flow.date, flow.kind, value))
        })
        .collect();

    let mut daily_estimate = None;
    let mut estimate_omitted = None;
    if include_estimate {
        let history: Vec<&Value> = transactions
            .iter()
            .filter(|transaction| is_live_history(transaction, &targets, &live_categories))
            .filter(|transaction| {
                date_field(transaction, "occurredOn").is_some_and(|on| on <= as_of)
            })
            .collect();
        let starts_on = history
            .iter()
            .filter_map(|transaction| date_field(transaction, "occurredOn"))
            .min();
        let observed_days = starts_on.map_or(0, |starts| {
            (as_of - starts.max(history_from)).num_days() + 1
        });
        if observed_days < MINIMUM_HISTORY_DAYS {
            estimate_omitted = Some(INSUFFICIENT_HISTORY);
        } else {
            let mut total = Decimal::ZERO;
            for transaction in history {
                let Some(on) = date_field(transaction, "occurredOn") else {
                    continue;
                };
                if on < history_from || !transaction["recurringTransactionId"].is_null() {
                    continue;
                }
                let amount = signed(transaction).unwrap_or_default();
                let currency = transaction_currency(transaction, &targets);
                total += converter
                    .convert(&currency, amount, on)
                    .value
                    .unwrap_or_default();
            }
            daily_estimate = Some(total / Decimal::from(observed_days));
        }
    }

    let mut periods = Vec::new();
    let mut opening = starting;
    for (index, (start, end)) in period_ranges(first_day, through, periodicity)
        .into_iter()
        .enumerate()
    {
        let in_period = converted
            .iter()
            .filter(|(date, _, _)| *date >= start && *date <= end);
        let projected: Decimal = in_period
            .clone()
            .filter(|(_, kind, _)| *kind == PROJECTED)
            .map(|(_, _, value)| *value)
            .sum();
        let committed: Decimal = in_period
            .filter(|(_, kind, _)| *kind == COMMITTED)
            .map(|(_, _, value)| *value)
            .sum();
        let estimated = daily_estimate.map_or(Decimal::ZERO, |daily| {
            daily * Decimal::from((end - start).num_days() + 1)
        });
        let mut figures = Vec::new();
        if index == 0 {
            figures.push(
                json!({"kind": RECORDED, "amount": decimal_number(converter.round(opening))}),
            );
        }
        for (kind, amount) in [(PROJECTED, projected), (COMMITTED, committed)] {
            let rounded = converter.round(amount);
            if !rounded.is_zero() {
                figures.push(json!({"kind": kind, "amount": decimal_number(rounded)}));
            }
        }
        if daily_estimate.is_some() {
            figures.push(
                json!({"kind": ESTIMATED, "amount": decimal_number(converter.round(estimated))}),
            );
        }
        let closing = opening + projected + committed + estimated;
        periods.push(json!({
            "periodStart": start.to_string(),
            "periodEnd": end.to_string(),
            "openingBalance": decimal_number(converter.round(opening)),
            "closingBalance": decimal_number(converter.round(closing)),
            "figures": figures,
        }));
        opening = closing;
    }
    let fully_converted = converter.is_fully_converted();
    Ok((
        json!({
            "asOf": as_of.to_string(),
            "through": through.to_string(),
            "displayCurrencyCode": display,
            "periodicity": periodicity,
            "startingBalance": decimal_number(converter.round(starting)),
            "flatReason": (future.is_empty() && daily_estimate.is_none()).then_some(NO_PROJECTION_INPUTS),
            "estimateOmittedReason": estimate_omitted,
            "periods": periods,
            "rates": converter.applied_rates(),
            "isFullyConverted": fully_converted,
            "missingRates": converter.missing_rates(),
        }),
        if fully_converted {
            CASH_FLOW_RETRIEVED
        } else {
            CASH_FLOW_PARTIAL
        },
    ))
}

/// `ProjectCashFlowQueryHandler.PeriodRanges`: consecutive periods from `first` through `through`,
/// a day, a week, or the rest of a calendar month each, the last cut at `through`.
fn period_ranges(
    first: NaiveDate,
    through: NaiveDate,
    periodicity: i64,
) -> Vec<(NaiveDate, NaiveDate)> {
    let mut ranges = Vec::new();
    let mut start = first;
    while start <= through {
        let candidate = match periodicity {
            DAILY => start,
            WEEKLY => start + Duration::days(6),
            _ => month_end(start),
        };
        let end = candidate.min(through);
        ranges.push((start, end));
        let Some(next) = end.succ_opt() else {
            break;
        };
        start = next;
    }
    ranges
}

/// `EfCommittedObligationReader` and `ListCommittedObligationsQueryHandler`: future installments
/// on open statements due by `through`, and closed statements with an amount due, each converted
/// at its due date; overdue ones first.
fn committed_obligations(
    records: &RecordTransaction<'_>,
    display: &str,
    as_of: NaiveDate,
    through: NaiveDate,
) -> Result<(Value, &'static str), StoreError> {
    let transactions = records.records(TRANSACTIONS, false)?;
    let accounts = records.records(ACCOUNTS, false)?;
    let cards = records.records(CARDS, false)?;
    let targets = live_targets(&accounts, &cards);
    // (id, kind, due date, cycle start, cycle end, currency, amount)
    let mut obligations: Vec<(Value, i64, NaiveDate, Value, Value, String, Decimal)> = Vec::new();
    for installment in live_installments(records, &transactions, &targets)? {
        if date_field(installment, "occurredOn").is_none_or(|on| on <= as_of) {
            continue;
        }
        let statement = match uuid(&installment["statementId"]) {
            Some(id) => records.get(statement::STATEMENTS, id)?,
            None => None,
        };
        let (due, cycle_start, cycle_end) = match &statement {
            Some(statement) => {
                if statement["status"].as_i64() != Some(statement::OPEN) {
                    continue;
                }
                (
                    date_field(statement, "dueDate"),
                    statement["periodStart"].clone(),
                    statement["periodEnd"].clone(),
                )
            }
            None => (
                date_field(installment, "occurredOn"),
                Value::Null,
                Value::Null,
            ),
        };
        let Some(due) = due.filter(|due| *due <= through) else {
            continue;
        };
        obligations.push((
            installment["id"].clone(),
            INSTALLMENT,
            due,
            cycle_start,
            cycle_end,
            transaction_currency(installment, &targets),
            value_decimal(&installment["amount"]).unwrap_or_default(),
        ));
    }
    for (statement, currency, amount_due) in closed_statements(records, &targets, through)? {
        obligations.push((
            statement["id"].clone(),
            STATEMENT,
            date_field(&statement, "dueDate").ok_or(StoreError)?,
            statement["periodStart"].clone(),
            statement["periodEnd"].clone(),
            currency,
            amount_due,
        ));
    }

    let rates = records.records(RATES, false)?;
    let mut converter = Converter::new(display, &rates);
    let mut items: Vec<(Option<Decimal>, Value)> = obligations
        .into_iter()
        .map(
            |(id, kind, due, cycle_start, cycle_end, currency, amount)| {
                let conversion = converter.convert(&currency, amount, due);
                let overdue = due < as_of;
                let item = json!({
                    "id": id,
                    "kind": kind,
                    "dueDate": due.to_string(),
                    "cycleStart": cycle_start,
                    "cycleEnd": cycle_end,
                    "isOverdue": overdue,
                    "daysOverdue": if overdue { (as_of - due).num_days() } else { 0 },
                    "currencyCode": currency,
                    "amount": decimal_number(amount),
                    "displayAmount": converter.round_optional(conversion.value),
                    "appliedRate": conversion.rate.map(|rate| rate["rate"].clone()),
                    "rateDate": conversion.rate.map(|rate| rate["rateDate"].clone()),
                    "rateSource": conversion.rate.map(|rate| rate["source"].clone()),
                    "unconvertedReason": conversion.unconverted_reason(),
                });
                (conversion.value, item)
            },
        )
        .collect();
    items.sort_by(|(_, left), (_, right)| {
        right["isOverdue"]
            .as_bool()
            .cmp(&left["isOverdue"].as_bool())
            .then_with(|| left["dueDate"].as_str().cmp(&right["dueDate"].as_str()))
            .then_with(|| left["kind"].as_i64().cmp(&right["kind"].as_i64()))
            .then_with(|| left["id"].as_str().cmp(&right["id"].as_str()))
    });
    let total = converter.total(items.iter().map(|(value, _)| *value).collect());
    let mut by_month: BTreeMap<(i32, u32), Vec<Option<Decimal>>> = BTreeMap::new();
    for (value, item) in &items {
        if let Some(due) = date_field(item, "dueDate") {
            by_month
                .entry((due.year(), due.month()))
                .or_default()
                .push(*value);
        }
    }
    let periods: Vec<Value> = by_month
        .into_iter()
        .filter_map(|((year, month), values)| {
            let start = NaiveDate::from_ymd_opt(year, month, 1)?;
            let period_total = converter.total(values);
            Some(json!({
                "periodStart": start.to_string(),
                "periodEnd": month_end(start).to_string(),
                "isFullyConverted": period_total.is_some(),
                "total": period_total.map(decimal_number),
            }))
        })
        .collect();
    Ok((
        json!({
            "asOf": as_of.to_string(),
            "through": through.to_string(),
            "displayCurrencyCode": display,
            "isFullyConverted": total.is_some(),
            "total": total.map(decimal_number),
            "items": items.into_iter().map(|(_, item)| item).collect::<Vec<_>>(),
            "periods": periods,
            "rates": converter.applied_rates(),
            "missingRates": converter.missing_rates(),
        }),
        if total.is_some() {
            COMMITMENTS_RETRIEVED
        } else {
            COMMITMENTS_PARTIAL
        },
    ))
}

/// The live installments of live plans on live cards.
fn live_installments<'a>(
    records: &RecordTransaction<'_>,
    transactions: &'a [Value],
    targets: &HashMap<Uuid, String>,
) -> Result<Vec<&'a Value>, StoreError> {
    let live_plans: Vec<Value> = records
        .records(PLANS, false)?
        .into_iter()
        .map(|plan| plan["id"].clone())
        .collect();
    Ok(transactions
        .iter()
        .filter(|transaction| live_plans.contains(&transaction["installmentPlanId"]))
        .filter(|transaction| {
            uuid(&transaction["creditCardId"]).is_some_and(|card| targets.contains_key(&card))
        })
        .collect())
}

/// Closed statements of live cards due by `through` with an amount due, with their currency and
/// amount due.
fn closed_statements(
    records: &RecordTransaction<'_>,
    targets: &HashMap<Uuid, String>,
    through: NaiveDate,
) -> Result<Vec<(Value, String, Decimal)>, StoreError> {
    let mut closed = Vec::new();
    for statement in records.records(statement::STATEMENTS, false)? {
        if statement["status"].as_i64() != Some(statement::CLOSED)
            || date_field(&statement, "dueDate").is_none_or(|due| due > through)
        {
            continue;
        }
        let Some(currency) = uuid(&statement["creditCardId"]).and_then(|card| targets.get(&card))
        else {
            continue;
        };
        let amount_due = statement::amount_due(records, &statement)?;
        if !amount_due.is_zero() {
            closed.push((statement, currency.clone(), amount_due));
        }
    }
    Ok(closed)
}

/// `WhereLive` and `WhereNotTransfer` on an account's transaction: a live category and a live
/// account, and no transfer leg.
fn is_live_history(
    transaction: &Value,
    targets: &HashMap<Uuid, String>,
    categories: &[Uuid],
) -> bool {
    uuid(&transaction["financialAccountId"]).is_some_and(|account| targets.contains_key(&account))
        && uuid(&transaction["categoryId"]).is_some_and(|category| categories.contains(&category))
        && !transfer::is_leg(transaction)
}

/// The currency of every live account and card, by id.
fn live_targets(accounts: &[Value], cards: &[Value]) -> HashMap<Uuid, String> {
    accounts
        .iter()
        .chain(cards)
        .filter_map(|target| Some((uuid(&target["id"])?, currency_of(target))))
        .collect()
}

/// The transaction's currency: its own, else its account's or card's.
fn transaction_currency(transaction: &Value, targets: &HashMap<Uuid, String>) -> String {
    let own = currency_of(transaction);
    if !own.is_empty() {
        return own;
    }
    uuid(&transaction["financialAccountId"])
        .or_else(|| uuid(&transaction["creditCardId"]))
        .and_then(|target| targets.get(&target).cloned())
        .unwrap_or_default()
}

/// An earning's amount, or an expense's negated.
fn signed(record: &Value) -> Option<Decimal> {
    let amount = value_decimal(&record["amount"])?;
    Some(if record["direction"].as_i64() == Some(EARNING) {
        amount
    } else {
        -amount
    })
}

/// `FigureConverter`: converts figures into the display currency at the rate applicable on their
/// date, remembering the rates applied and the currencies left without one.
pub(crate) struct Converter<'a> {
    display: String,
    digits: u32,
    rates: &'a [Value],
    cache: HashMap<(String, NaiveDate), Option<&'a Value>>,
    applied: Vec<&'a Value>,
    missing: BTreeSet<String>,
}

pub(crate) struct Conversion<'a> {
    pub(crate) value: Option<Decimal>,
    pub(crate) rate: Option<&'a Value>,
}

impl Conversion<'_> {
    pub(crate) fn unconverted_reason(&self) -> Option<&'static str> {
        self.value.is_none().then_some(RATE_UNAVAILABLE)
    }
}

impl<'a> Converter<'a> {
    pub(crate) fn new(display: &str, rates: &'a [Value]) -> Self {
        Self {
            display: display.to_owned(),
            digits: currency_minor_units(display),
            rates,
            cache: HashMap::new(),
            applied: Vec::new(),
            missing: BTreeSet::new(),
        }
    }

    pub(crate) fn convert(
        &mut self,
        currency: &str,
        amount: Decimal,
        on: NaiveDate,
    ) -> Conversion<'a> {
        if currency == self.display {
            return Conversion {
                value: Some(amount),
                rate: None,
            };
        }
        let key = (currency.to_owned(), on);
        let rate = match self.cache.get(&key) {
            Some(rate) => *rate,
            None => {
                let rate = applicable_rate(self.rates, currency, &self.display, &on.to_string());
                self.cache.insert(key, rate);
                match rate {
                    None => {
                        self.missing.insert(currency.to_owned());
                    }
                    Some(rate) => {
                        if !self
                            .applied
                            .iter()
                            .any(|applied| std::ptr::eq(*applied, rate))
                        {
                            self.applied.push(rate);
                        }
                    }
                }
                rate
            }
        };
        Conversion {
            value: rate
                .and_then(|rate| value_decimal(&rate["rate"]))
                .map(|factor| amount * factor),
            rate,
        }
    }

    pub(crate) fn round(&self, value: Decimal) -> Decimal {
        value.round_dp_with_strategy(self.digits, RoundingStrategy::MidpointAwayFromZero)
    }

    pub(crate) fn round_optional(&self, value: Option<Decimal>) -> Value {
        value.map_or(Value::Null, |value| {
            Value::Number(decimal_number(self.round(value)))
        })
    }

    /// The rounded sum, or `None` when a value is unconverted.
    pub(crate) fn total(&self, values: Vec<Option<Decimal>>) -> Option<Decimal> {
        values
            .into_iter()
            .sum::<Option<Decimal>>()
            .map(|total| self.round(total))
    }

    pub(crate) fn is_fully_converted(&self) -> bool {
        self.missing.is_empty()
    }

    pub(crate) fn missing_rates(&self) -> Value {
        self.missing
            .iter()
            .map(|code| json!({"baseCurrencyCode": code, "quoteCurrencyCode": self.display}))
            .collect()
    }

    pub(crate) fn applied_rates(&self) -> Value {
        self.applied
            .iter()
            .map(|rate| {
                json!({
                    "baseCurrencyCode": rate["baseCurrencyCode"],
                    "quoteCurrencyCode": rate["quoteCurrencyCode"],
                    "rate": rate["rate"],
                    "rateDate": rate["rateDate"],
                    "source": rate["source"],
                })
            })
            .collect()
    }
}

/// `OptionalCurrencyCode`: a requested display currency is blank or three ASCII letters.
pub(crate) fn push_display_error(errors: &mut Vec<String>, requested: Option<&str>) {
    let Some(code) = requested.map(str::trim).filter(|code| !code.is_empty()) else {
        return;
    };
    if !(code.len() == 3 && code.chars().all(|c| c.is_ascii_alphabetic())) {
        errors.push(DISPLAY_CURRENCY_INVALID.to_owned());
    }
}

/// `DisplayCurrency.ResolveCode`: the requested currency, else the profile's, refused when
/// unsupported (the net position also names the unknown code).
pub(crate) fn display_currency(
    core: &Core,
    user_id: Uuid,
    requested: Option<String>,
    name_unknown: bool,
) -> Result<String, (c_int, String)> {
    let requested = requested
        .map(|code| code.trim().to_ascii_uppercase())
        .filter(|code| !code.is_empty());
    let code = match requested {
        Some(code) => code,
        None => match core.store.get_profile(user_id) {
            Ok(Some(profile)) => profile["displayCurrency"]
                .as_str()
                .unwrap_or_default()
                .trim()
                .to_ascii_uppercase(),
            Ok(None) => return Err(failure(FORTUNA_STATUS_NOT_FOUND, PROFILE_NOT_FOUND)),
            Err(_) => return Err(failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR)),
        },
    };
    if currency_supported(&code) {
        return Ok(code);
    }
    let mut output = DataOutput::<Value>::failures(vec![DISPLAY_CURRENCY_UNSUPPORTED.to_owned()]);
    if name_unknown {
        output.messages = vec![format!(
            "Currency '{code}' is not present in the reference set."
        )];
    }
    Err((FORTUNA_STATUS_BAD_REQUEST, serialize(&output)))
}

fn refused(errors: Vec<String>) -> (c_int, String) {
    (
        FORTUNA_STATUS_BAD_REQUEST,
        serialize(&DataOutput::<Value>::failures(errors)),
    )
}

/// An integer query value, as a number or its text; absent is zero, as the HTTP binder leaves it.
fn query_integer(request: &OperationRequest, name: &str) -> Result<i64, ()> {
    match query_value(request, name) {
        None | Some(Value::Null) => Ok(0),
        Some(Value::Number(number)) => number.as_i64().ok_or(()),
        Some(Value::String(text)) => text.trim().parse().map_err(|_| ()),
        Some(_) => Err(()),
    }
}

fn query_boolean(request: &OperationRequest, name: &str) -> Result<bool, ()> {
    match query_value(request, name) {
        None | Some(Value::Null) => Ok(false),
        Some(Value::Bool(flag)) => Ok(flag),
        Some(Value::String(text)) => text.trim().to_ascii_lowercase().parse().map_err(|_| ()),
        Some(_) => Err(()),
    }
}

/// `Periodicity` by number or name, Monthly when absent; `Ok(None)` for a number out of the enum.
fn periodicity(request: &OperationRequest) -> Result<Option<i64>, ()> {
    let number = match query_value(request, "Periodicity") {
        None | Some(Value::Null) => return Ok(Some(MONTHLY)),
        Some(Value::Number(number)) => number.as_i64().ok_or(())?,
        Some(Value::String(text)) => match text.trim().to_ascii_lowercase().as_str() {
            "daily" => DAILY,
            "weekly" => WEEKLY,
            "monthly" => MONTHLY,
            other => other.parse().map_err(|_| ())?,
        },
        Some(_) => return Err(()),
    };
    Ok((DAILY..=MONTHLY).contains(&number).then_some(number))
}

fn query_value(request: &OperationRequest, name: &str) -> Option<Value> {
    super::operation::query_value(request, name).cloned()
}

fn in_as_of_range(date: NaiveDate) -> bool {
    (1900..=2100).contains(&date.year())
}

fn month_end(date: NaiveDate) -> NaiveDate {
    let next_month = if date.month() == 12 {
        NaiveDate::from_ymd_opt(date.year() + 1, 1, 1)
    } else {
        NaiveDate::from_ymd_opt(date.year(), date.month() + 1, 1)
    };
    next_month
        .and_then(|first| first.pred_opt())
        .unwrap_or(date)
}

fn currency_of(record: &Value) -> String {
    record["currencyCode"]
        .as_str()
        .unwrap_or_default()
        .trim()
        .to_ascii_uppercase()
}

/// A record's date field, read from the day of a timestamp too.
fn date_field(record: &Value, name: &str) -> Option<NaiveDate> {
    record[name].as_str()?.get(..10).and_then(date)
}

fn date(text: &str) -> Option<NaiveDate> {
    NaiveDate::parse_from_str(text.trim(), "%Y-%m-%d").ok()
}

fn uuid(value: &Value) -> Option<Uuid> {
    value.as_str().and_then(|text| Uuid::parse_str(text).ok())
}

#[cfg(test)]
mod tests {
    use chrono::NaiveDate;

    use super::{DAILY, MONTHLY, WEEKLY, period_ranges};

    fn day(text: &str) -> NaiveDate {
        NaiveDate::parse_from_str(text, "%Y-%m-%d").unwrap()
    }

    #[test]
    fn given_a_horizon_when_split_into_periods_then_they_are_contiguous_and_cut_at_its_end() {
        assert_eq!(
            vec![
                (day("2026-12-19"), day("2026-12-31")),
                (day("2027-01-01"), day("2027-01-31")),
                (day("2027-02-01"), day("2027-02-10")),
            ],
            period_ranges(day("2026-12-19"), day("2027-02-10"), MONTHLY)
        );
        assert_eq!(
            vec![
                (day("2026-12-19"), day("2026-12-25")),
                (day("2026-12-26"), day("2026-12-28")),
            ],
            period_ranges(day("2026-12-19"), day("2026-12-28"), WEEKLY)
        );
        assert_eq!(
            2,
            period_ranges(day("2026-12-19"), day("2026-12-20"), DAILY).len()
        );
    }
}
