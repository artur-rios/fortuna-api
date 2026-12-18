//! Budget consumption (UC-49) and goal progress (UC-51), ported from the HTTP host's
//! `GetBudgetConsumptionQueryHandler`, `EfBudgetStore.CalculateConsumptionAsync`,
//! `GetGoalProgressQueryHandler`, `EfGoalStore.CalculateProgressAsync` and
//! `InvestmentPositionReader`, with the same rules, messages and statuses (#200).

use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use std::ffi::c_int;

use chrono::{Datelike, Months, NaiveDate, Utc};
use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Value, json};
use uuid::Uuid;

use super::operation::{
    OperationRequest, OperationSpec, account_balance, currency_minor_units, decimal_number,
    failure, project_payload, query_string, route_uuid, success, value_decimal,
};
use super::persistence::{RecordTransaction, StoreError};
use super::search::applicable_rate;
use super::transfer;
use super::{
    Core, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_NOT_FOUND,
    FORTUNA_STATUS_OK, INTERNAL_ERROR,
};

const BUDGETS: &str = "budgets";
const GOALS: &str = "goals";
const CATEGORIES: &str = "categories";
const TRANSACTIONS: &str = "transactions";
const ACCOUNTS: &str = "accounts";
const CARDS: &str = "credit-cards";
const INVESTMENTS: &str = "investments";
const VALUATIONS: &str = "investment-valuations";
const MOVEMENTS: &str = "investment-movements";
const RATES: &str = "exchange-rates";

const CONSUMPTION_RETRIEVED: &str = "Budget consumption retrieved successfully.";
const PERIOD_PRECEDES_BUDGET: &str = "The requested period precedes the budget's start.";
const BUDGET_NOT_FOUND: &str = "Budget not found.";
const PROGRESS_RETRIEVED: &str = "Goal progress retrieved successfully.";
const GOAL_NOT_FOUND: &str = "Goal not found.";
const RESOURCE_DELETED: &str = "The linked resource is soft-deleted.";
/// `FigureConversionMessages.PartiallyConverted`.
const PARTIALLY_CONVERTED: &str = "Figure returned with unconverted currency groups.";
/// `FigureConversionMessages.RateUnavailable`.
const RATE_UNAVAILABLE: &str = "No exchange rate has ever been stored for this currency pair.";
const PERIOD_START_INVALID: &str = "PeriodStart: The request is invalid.";

/// `TransactionDirection.Expense`.
const EXPENSE: i64 = 1;
/// `GoalResourceType`.
const ACCOUNT_RESOURCE: i64 = 1;
const INVESTMENT_RESOURCE: i64 = 2;

/// Answers `GET /api/budgets/{id}/consumption` and `GET /api/goals/{id}/progress`.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
) -> (c_int, String) {
    let today = Utc::now().date_naive();
    if operation.path == "/api/budgets/{id}/consumption" {
        let period_date = match query_string(request, "periodStart") {
            None => today,
            Some(value) => match date(&value) {
                Some(date) => date,
                None => return failure(FORTUNA_STATUS_BAD_REQUEST, PERIOD_START_INVALID),
            },
        };
        let Some(id) = route_uuid(request, "id") else {
            return failure(FORTUNA_STATUS_NOT_FOUND, BUDGET_NOT_FOUND);
        };
        let answer = core.store.read(user_id, |records| {
            budget_consumption(records, id, period_date)
        });
        return match answer {
            Ok(Some((detail, message))) => {
                answer_with(operation, &detail, message, "isFullyConverted")
            }
            Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, BUDGET_NOT_FOUND),
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    let Some(id) = route_uuid(request, "id") else {
        return failure(FORTUNA_STATUS_NOT_FOUND, GOAL_NOT_FOUND);
    };
    let answer = core
        .store
        .read(user_id, |records| goal_progress(records, id, today));
    match answer {
        Ok(Some(detail)) => answer_with(operation, &detail, PROGRESS_RETRIEVED, "isFullyConverted"),
        Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, GOAL_NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// Answers `detail` with `message`, and the partial-conversion message when a figure was left
/// unconverted.
fn answer_with(
    operation: OperationSpec,
    detail: &Value,
    message: &str,
    converted_field: &str,
) -> (c_int, String) {
    let (status, body) = success(
        FORTUNA_STATUS_OK,
        project_payload(operation.response_schema, detail),
        message,
    );
    if detail[converted_field].as_bool() != Some(false) {
        return (status, body);
    }
    let mut envelope: Value = match serde_json::from_str(&body) {
        Ok(envelope) => envelope,
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    if let Some(messages) = envelope["messages"].as_array_mut() {
        messages.push(Value::String(PARTIALLY_CONVERTED.to_owned()));
    }
    (status, envelope.to_string())
}

/// `EfBudgetStore.GetConsumptionAsync`: the budget's consumption in the period containing
/// `period_date`, with the message to answer; `None` for no live budget `id`.
fn budget_consumption(
    records: &RecordTransaction<'_>,
    id: Uuid,
    period_date: NaiveDate,
) -> Result<Option<(Value, &'static str)>, StoreError> {
    let Some(budget) = records
        .get(BUDGETS, id)?
        .filter(|budget| !is_deleted(budget))
    else {
        return Ok(None);
    };
    let currency = text(&budget["currencyCode"]);
    let amount = value_decimal(&budget["amount"]).unwrap_or_default();
    let mut detail = json!({
        "budgetId": id,
        "budgetAmount": decimal_number(amount),
        "currencyCode": currency,
        "requestedDate": period_date.to_string(),
        "periodStart": null,
        "periodEnd": null,
        "spent": null,
        "remaining": null,
        "isExceeded": null,
        "overage": null,
        "isCovered": false,
        "isFullyConverted": true,
        "reason": null,
        "conversions": [],
    });
    let (Some(anchor), Some(months)) = (
        date_field(&budget, "periodStart"),
        months_per_period(budget["periodType"].as_i64()),
    ) else {
        return Err(StoreError);
    };
    if period_date < anchor {
        detail["reason"] = json!(PERIOD_PRECEDES_BUDGET);
        return Ok(Some((detail, PERIOD_PRECEDES_BUDGET)));
    }
    let (start, end) = period_containing(anchor, months, period_date).ok_or(StoreError)?;
    let covered = covered_categories(records, &budget)?;
    let digits = currency_minor_units(&currency);
    let round = |value: Decimal| {
        value.round_dp_with_strategy(digits, RoundingStrategy::MidpointAwayFromZero)
    };

    // Expenses are summed per currency and day, then each sum is converted at its day's rate.
    let target_currencies = target_currencies(records)?;
    let mut by_day: BTreeMap<(String, NaiveDate), Decimal> = BTreeMap::new();
    for transaction in records.records(TRANSACTIONS, false)? {
        let Some(occurred_on) = date_field(&transaction, "occurredOn") else {
            continue;
        };
        let counted = transaction["direction"].as_i64() == Some(EXPENSE)
            && !transfer::is_leg(&transaction)
            && uuid(&transaction["categoryId"]).is_some_and(|category| covered.contains(&category))
            && occurred_on >= start
            && occurred_on <= end;
        if counted {
            *by_day
                .entry((
                    transaction_currency(&transaction, &target_currencies),
                    occurred_on,
                ))
                .or_default() += value_decimal(&transaction["amount"]).unwrap_or_default();
        }
    }
    let rates = records.records(RATES, false)?;
    let mut figures = Vec::new();
    for ((source, occurred_on), source_amount) in by_day {
        let figure = if source == currency {
            Figure::same(source, source_amount)
        } else {
            match applicable_rate(&rates, &source, &currency, &occurred_on.to_string()) {
                Some(rate) => Figure::converted(source, source_amount, rate)?,
                None => Figure::unconverted(source, source_amount),
            }
        };
        figures.push(figure);
    }

    // Converted figures are grouped by currency and rate, ordered by currency then rate date.
    let mut groups: Vec<(GroupKey, Vec<&Figure>)> = Vec::new();
    for figure in &figures {
        let key = figure.key();
        match groups.iter_mut().find(|(existing, _)| *existing == key) {
            Some((_, members)) => members.push(figure),
            None => groups.push((key, vec![figure])),
        }
    }
    groups.sort_by(|(left, _), (right, _)| {
        left.source
            .cmp(&right.source)
            .then_with(|| left.rate_date.cmp(&right.rate_date))
    });
    let conversions: Vec<Value> = groups
        .iter()
        .map(|(key, members)| {
            let converted: Option<Decimal> = members
                .iter()
                .map(|figure| figure.converted)
                .sum::<Option<Decimal>>()
                .map(round);
            json!({
                "sourceCurrencyCode": key.source,
                "sourceAmount": decimal_number(members.iter().map(|figure| figure.source_amount).sum()),
                "convertedAmount": converted.map(decimal_number),
                "appliedRate": key.rate.map(decimal_number),
                "rateDate": key.rate_date,
                "rateSource": key.rate_source,
                "unconvertedReason": key.reason,
            })
        })
        .collect();
    let spent = figures
        .iter()
        .map(|figure| figure.converted)
        .sum::<Option<Decimal>>()
        .map(round);

    detail["periodStart"] = json!(start.to_string());
    detail["periodEnd"] = json!(end.to_string());
    detail["isCovered"] = json!(true);
    detail["isFullyConverted"] = json!(spent.is_some());
    detail["conversions"] = Value::Array(conversions);
    if let Some(spent) = spent {
        detail["spent"] = json!(decimal_number(spent));
        detail["remaining"] = json!(decimal_number((amount - spent).max(Decimal::ZERO)));
        detail["isExceeded"] = json!(spent > amount);
        detail["overage"] = json!(decimal_number((spent - amount).max(Decimal::ZERO)));
    }
    Ok(Some((detail, CONSUMPTION_RETRIEVED)))
}

/// The currency of every account and card, deleted ones included, by id.
fn target_currencies(records: &RecordTransaction<'_>) -> Result<HashMap<Uuid, String>, StoreError> {
    let mut currencies = HashMap::new();
    for resource in [ACCOUNTS, CARDS] {
        for target in records.records(resource, true)? {
            if let Some(id) = uuid(&target["id"]) {
                currencies.insert(id, text(&target["currencyCode"]));
            }
        }
    }
    Ok(currencies)
}

/// The transaction's currency: its own, else its account's or card's, as the HTTP host records
/// every transaction in its target's currency.
fn transaction_currency(transaction: &Value, targets: &HashMap<Uuid, String>) -> String {
    let own = text(&transaction["currencyCode"]);
    if !own.is_empty() {
        return own;
    }
    uuid(&transaction["financialAccountId"])
        .or_else(|| uuid(&transaction["creditCardId"]))
        .and_then(|target| targets.get(&target).cloned())
        .unwrap_or_default()
}

/// One currency's expenses of one day, converted or not.
struct Figure {
    source: String,
    source_amount: Decimal,
    converted: Option<Decimal>,
    rate: Option<Decimal>,
    rate_date: Option<String>,
    rate_source: Option<i64>,
    reason: Option<&'static str>,
}

#[derive(PartialEq)]
struct GroupKey {
    source: String,
    rate: Option<Decimal>,
    rate_date: Option<String>,
    rate_source: Option<i64>,
    reason: Option<&'static str>,
}

impl Figure {
    fn same(source: String, amount: Decimal) -> Self {
        Self {
            source,
            source_amount: amount,
            converted: Some(amount),
            rate: None,
            rate_date: None,
            rate_source: None,
            reason: None,
        }
    }

    fn converted(source: String, amount: Decimal, rate: &Value) -> Result<Self, StoreError> {
        let factor = value_decimal(&rate["rate"]).ok_or(StoreError)?;
        Ok(Self {
            source,
            source_amount: amount,
            converted: Some(amount * factor),
            rate: Some(factor),
            rate_date: rate["rateDate"].as_str().map(str::to_owned),
            rate_source: rate["source"].as_i64(),
            reason: None,
        })
    }

    fn unconverted(source: String, amount: Decimal) -> Self {
        Self {
            source,
            source_amount: amount,
            converted: None,
            rate: None,
            rate_date: None,
            rate_source: None,
            reason: Some(RATE_UNAVAILABLE),
        }
    }

    fn key(&self) -> GroupKey {
        GroupKey {
            source: self.source.clone(),
            rate: self.rate,
            rate_date: self.rate_date.clone(),
            rate_source: self.rate_source,
            reason: self.reason,
        }
    }
}

/// `BudgetPeriodType`'s months per period.
fn months_per_period(period_type: Option<i64>) -> Option<u32> {
    match period_type? {
        1 => Some(1),
        2 => Some(3),
        3 => Some(12),
        _ => None,
    }
}

/// `EfBudgetStore.PeriodContaining`: the period of `months` months counted from `anchor` that
/// holds `as_of`. Both bounds count from the anchor, so no day falls between periods.
fn period_containing(
    anchor: NaiveDate,
    months: u32,
    as_of: NaiveDate,
) -> Option<(NaiveDate, NaiveDate)> {
    let elapsed =
        (as_of.year() - anchor.year()) * 12 + as_of.month0() as i32 - anchor.month0() as i32;
    let months = i32::try_from(months).ok()?;
    let mut periods = if elapsed < 0 { 0 } else { elapsed / months };
    let shifted =
        |count: i32| anchor.checked_add_months(Months::new(u32::try_from(count * months).ok()?));
    if periods > 0 && shifted(periods)? > as_of {
        periods -= 1;
    }
    Some((shifted(periods)?, shifted(periods + 1)?.pred_opt()?))
}

/// `CoveredCategoryIdsAsync`: the budget's categories and, when it includes descendants, every
/// live category below them.
fn covered_categories(
    records: &RecordTransaction<'_>,
    budget: &Value,
) -> Result<HashSet<Uuid>, StoreError> {
    let mut covered: HashSet<Uuid> = budget["categoryIds"]
        .as_array()
        .map(|ids| ids.iter().filter_map(uuid).collect())
        .unwrap_or_default();
    if !budget["includeDescendants"].as_bool().unwrap_or(false) {
        return Ok(covered);
    }
    let mut children: HashMap<Uuid, Vec<Uuid>> = HashMap::new();
    for category in records.records(CATEGORIES, false)? {
        if let (Some(id), Some(parent)) = (uuid(&category["id"]), uuid(&category["parentId"])) {
            children.entry(parent).or_default().push(id);
        }
    }
    let mut pending: VecDeque<Uuid> = covered.iter().copied().collect();
    while let Some(parent) = pending.pop_front() {
        for child in children.get(&parent).into_iter().flatten() {
            if covered.insert(*child) {
                pending.push_back(*child);
            }
        }
    }
    Ok(covered)
}

/// `EfGoalStore.CalculateProgressAsync`: the goal's progress on `as_of`; `None` for no live goal
/// `id`.
fn goal_progress(
    records: &RecordTransaction<'_>,
    id: Uuid,
    as_of: NaiveDate,
) -> Result<Option<Value>, StoreError> {
    let Some(goal) = records.get(GOALS, id)?.filter(|goal| !is_deleted(goal)) else {
        return Ok(None);
    };
    let currency = text(&goal["currencyCode"]);
    let target = value_decimal(&goal["targetAmount"]).unwrap_or_default();
    let target_date = date_field(&goal, "targetDate").ok_or(StoreError)?;
    let digits = currency_minor_units(&currency);
    let round = |value: Decimal| {
        value.round_dp_with_strategy(digits, RoundingStrategy::MidpointAwayFromZero)
    };
    let transactions = records.records(TRANSACTIONS, false)?;
    let rates = records.records(RATES, false)?;
    let as_of_text = as_of.to_string();

    let linked = |resource: &str, field: &str, name: &str| -> Result<Vec<Value>, StoreError> {
        let mut linked = Vec::new();
        for id in goal[field]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(uuid)
        {
            if let Some(record) = records.get(resource, id)? {
                linked.push(record);
            }
        }
        linked.sort_by(|left, right| left[name].as_str().cmp(&right[name].as_str()));
        Ok(linked)
    };
    let mut resources = Vec::new();
    let add = |record: &Value, name: &str, kind: i64, amount: Option<Decimal>| {
        let source = text(&record["currencyCode"]);
        let mut resource = json!({
            "id": record["id"],
            "name": record[name],
            "resourceType": kind,
            "sourceCurrencyCode": source,
            "sourceAmount": null,
            "convertedAmount": null,
            "appliedRate": null,
            "rateDate": null,
            "rateSource": null,
            "isIncluded": false,
            "exclusionReason": RESOURCE_DELETED,
            "unconvertedReason": null,
        });
        let Some(amount) = amount else {
            return resource;
        };
        resource["sourceAmount"] = json!(decimal_number(amount));
        resource["isIncluded"] = json!(true);
        resource["exclusionReason"] = Value::Null;
        if source == currency {
            resource["convertedAmount"] = json!(decimal_number(round(amount)));
        } else if let Some(rate) = applicable_rate(&rates, &source, &currency, &as_of_text) {
            let factor = value_decimal(&rate["rate"]).unwrap_or_default();
            resource["convertedAmount"] = json!(decimal_number(round(amount * factor)));
            resource["appliedRate"] = json!(decimal_number(factor));
            resource["rateDate"] = rate["rateDate"].clone();
            resource["rateSource"] = rate["source"].clone();
        } else {
            resource["unconvertedReason"] = json!(RATE_UNAVAILABLE);
        }
        resource
    };
    for account in linked(ACCOUNTS, "accountIds", "name")? {
        let balance =
            (!is_deleted(&account)).then(|| account_balance(&account, &transactions, as_of));
        resources.push(add(&account, "name", ACCOUNT_RESOURCE, balance));
    }
    for investment in linked(INVESTMENTS, "investmentIds", "instrument")? {
        let position = if is_deleted(&investment) {
            None
        } else {
            Some(investment_position(records, &investment, as_of)?)
        };
        resources.push(add(
            &investment,
            "instrument",
            INVESTMENT_RESOURCE,
            position,
        ));
    }

    let included: Vec<&Value> = resources
        .iter()
        .filter(|resource| resource["isIncluded"].as_bool() == Some(true))
        .collect();
    let current: Option<Decimal> = included
        .iter()
        .map(|resource| value_decimal(&resource["convertedAmount"]))
        .sum::<Option<Decimal>>()
        .map(round);
    let days_remaining = (target_date - as_of).num_days();
    let proportion = current.and_then(|current| {
        (target > Decimal::ZERO).then(|| {
            (current.max(Decimal::ZERO) / target)
                .round_dp_with_strategy(4, RoundingStrategy::MidpointNearestEven)
        })
    });
    Ok(Some(json!({
        "goalId": id,
        "targetAmount": decimal_number(target),
        "currencyCode": currency,
        "targetDate": target_date.to_string(),
        "asOf": as_of_text,
        "currentAmount": current.map(decimal_number),
        "shortfall": current.map(|current| decimal_number((target - current).max(Decimal::ZERO))),
        "proportionReached": proportion.map(decimal_number),
        "isReached": current.map(|current| current >= target),
        "daysRemaining": days_remaining,
        "isPastDue": current.map(|current| days_remaining < 0 && current < target),
        "isFullyConverted": current.is_some(),
        "resources": resources,
    })))
}

/// `InvestmentPositionReader`: the latest live valuation on or before `as_of`, plus the live
/// movements after it (dated later, or the same day and recorded after it) up to `as_of`.
pub(crate) fn investment_position(
    records: &RecordTransaction<'_>,
    investment: &Value,
    as_of: NaiveDate,
) -> Result<Decimal, StoreError> {
    let id = &investment["id"];
    let latest = records
        .records(VALUATIONS, false)?
        .into_iter()
        .filter(|valuation| valuation["investmentId"] == *id)
        .filter(|valuation| date_field(valuation, "valuedOn").is_some_and(|on| on <= as_of))
        .max_by(|left, right| {
            date_field(left, "valuedOn")
                .cmp(&date_field(right, "valuedOn"))
                .then_with(|| left["updatedAt"].as_str().cmp(&right["updatedAt"].as_str()))
        });
    let valued_on = latest
        .as_ref()
        .and_then(|valuation| date_field(valuation, "valuedOn"));
    let valued_at = latest
        .as_ref()
        .and_then(|valuation| valuation["updatedAt"].as_str().map(str::to_owned));
    let mut position = latest
        .as_ref()
        .and_then(|valuation| value_decimal(&valuation["value"]))
        .unwrap_or_default();
    for movement in records.records(MOVEMENTS, false)? {
        let Some(occurred_on) = date_field(&movement, "occurredOn") else {
            continue;
        };
        let after_valuation = match valued_on {
            None => true,
            Some(valued_on) => {
                occurred_on > valued_on
                    || (occurred_on == valued_on
                        && movement["createdAt"].as_str() > valued_at.as_deref())
            }
        };
        if movement["investmentId"] != *id || occurred_on > as_of || !after_valuation {
            continue;
        }
        let amount = value_decimal(&movement["amount"]).unwrap_or_default();
        // `InvestmentMovementType`: contributions and yields add, withdrawals and fees subtract.
        position += match movement["movementType"].as_i64() {
            Some(1 | 3) => amount,
            _ => -amount,
        };
    }
    Ok(position)
}

fn date(text: &str) -> Option<NaiveDate> {
    NaiveDate::parse_from_str(text, "%Y-%m-%d").ok()
}

fn date_field(record: &Value, name: &str) -> Option<NaiveDate> {
    record[name].as_str()?.get(..10).and_then(date)
}

fn text(value: &Value) -> String {
    value
        .as_str()
        .unwrap_or_default()
        .trim()
        .to_ascii_uppercase()
}

fn is_deleted(record: &Value) -> bool {
    record["isDeleted"].as_bool().unwrap_or(false)
}

fn uuid(value: &Value) -> Option<Uuid> {
    value.as_str().and_then(|text| Uuid::parse_str(text).ok())
}

#[cfg(test)]
mod tests {
    use chrono::NaiveDate;

    use super::period_containing;

    fn day(text: &str) -> NaiveDate {
        NaiveDate::parse_from_str(text, "%Y-%m-%d").unwrap()
    }

    #[test]
    fn given_an_anchor_at_a_month_end_when_a_period_is_found_then_both_bounds_count_from_it() {
        assert_eq!(
            Some((day("2026-02-28"), day("2026-03-30"))),
            period_containing(day("2026-01-31"), 1, day("2026-03-10"))
        );
        assert_eq!(
            Some((day("2026-03-31"), day("2026-04-29"))),
            period_containing(day("2026-01-31"), 1, day("2026-03-31"))
        );
        assert_eq!(
            Some((day("2026-01-31"), day("2026-02-27"))),
            period_containing(day("2026-01-31"), 1, day("2026-01-31"))
        );
        assert_eq!(
            Some((day("2026-04-01"), day("2026-06-30"))),
            period_containing(day("2026-01-01"), 3, day("2026-06-30"))
        );
        assert_eq!(
            Some((day("2026-01-15"), day("2027-01-14"))),
            period_containing(day("2026-01-15"), 12, day("2027-01-14"))
        );
    }
}
