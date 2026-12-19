//! A recurring rule's schedule, ported from the HTTP host's `RecurringTransaction.OccurrenceAt`
//! and `NextOccurrences` and `EfRecurringTransactionStore`'s preview (#201).

use chrono::{Duration, Months, NaiveDate};
use serde_json::Value;

/// How many upcoming dates a rule answers with, as `NextOccurrences`' default.
const PREVIEW_LENGTH: usize = 5;

/// The rule's next occurrences from `today`, or from the day after the last one materialized
/// when that is today or later, as `wire` dates. A rule the core cannot read has none.
pub(crate) fn next_occurrences(rule: &Value, today: NaiveDate) -> Value {
    let Some(starts_on) = date_field(rule, "startsOn") else {
        return Value::Array(Vec::new());
    };
    let ends_on = date_field(rule, "endsOn");
    let from = match date_field(rule, "lastMaterializedOn") {
        Some(last) if last >= today => last + Duration::days(1),
        _ => today,
    };
    let Some(frequency) = rule["frequency"].as_i64() else {
        return Value::Array(Vec::new());
    };

    let mut dates = Vec::with_capacity(PREVIEW_LENGTH);
    for index in 0_u32.. {
        if dates.len() == PREVIEW_LENGTH {
            break;
        }
        let Some(occurrence) = occurrence_at(starts_on, frequency, index) else {
            break;
        };
        if ends_on.is_some_and(|ends_on| occurrence > ends_on) {
            break;
        }
        if occurrence >= from {
            dates.push(Value::String(occurrence.format("%Y-%m-%d").to_string()));
        }
    }
    Value::Array(dates)
}

/// `RecurringTransaction.OccurrencesBetween`: the rule's occurrences from `from` through
/// `through`, none past its end.
pub(crate) fn occurrences_between(
    rule: &Value,
    from: NaiveDate,
    through: NaiveDate,
) -> Vec<NaiveDate> {
    let (Some(starts_on), Some(frequency)) =
        (date_field(rule, "startsOn"), rule["frequency"].as_i64())
    else {
        return Vec::new();
    };
    if through < from || through < starts_on {
        return Vec::new();
    }
    let ends_on = date_field(rule, "endsOn");
    let mut dates = Vec::new();
    for index in 0_u32.. {
        let Some(occurrence) = occurrence_at(starts_on, frequency, index) else {
            break;
        };
        if occurrence > through || ends_on.is_some_and(|ends_on| occurrence > ends_on) {
            break;
        }
        if occurrence >= from {
            dates.push(occurrence);
        }
    }
    dates
}

/// `RecurringTransaction.IsCompleteOn`: the rule ends and has no occurrence after `date`.
pub(crate) fn is_complete_on(rule: &Value, date: NaiveDate) -> bool {
    let (Some(starts_on), Some(ends_on), Some(frequency)) = (
        date_field(rule, "startsOn"),
        date_field(rule, "endsOn"),
        rule["frequency"].as_i64(),
    ) else {
        return false;
    };
    for index in 0_u32.. {
        match occurrence_at(starts_on, frequency, index) {
            Some(occurrence) if occurrence > ends_on => return true,
            Some(occurrence) if occurrence > date => return false,
            Some(_) => {}
            None => return true,
        }
    }
    true
}

/// The `index`th occurrence counted from the start, each month-based date clamped to the end of
/// its month as .NET's `AddMonths` does; `None` past the calendar or for an unknown frequency.
fn occurrence_at(starts_on: NaiveDate, frequency: i64, index: u32) -> Option<NaiveDate> {
    match frequency {
        1 => starts_on.checked_add_signed(Duration::days(i64::from(index) * 7)),
        2 => starts_on.checked_add_months(Months::new(index)),
        3 => starts_on.checked_add_months(Months::new(index.checked_mul(3)?)),
        4 => starts_on.checked_add_months(Months::new(index.checked_mul(12)?)),
        _ => None,
    }
}

pub(crate) fn date_field(record: &Value, name: &str) -> Option<NaiveDate> {
    NaiveDate::parse_from_str(record[name].as_str()?, "%Y-%m-%d").ok()
}
