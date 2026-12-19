//! Nubank credit card invoice PDFs (UC-60), ported from the HTTP host's
//! `NubankPdfInvoiceParser` with the same patterns, rules and messages (#200).
//!
//! The host reads the PDF's words with PdfPig. Here the page content is interpreted with `lopdf`:
//! each shown glyph becomes a letter at its position, letters become words where a space or a
//! gap separates them, and words become lines by their baseline, within the host's tolerance of
//! the line's average. Only the text layer is read: a scanned invoice has none, and OCR is not
//! attempted.

use std::collections::{BTreeMap, HashMap};
use std::sync::LazyLock;

use chrono::{Datelike, NaiveDate};
use lopdf::content::Content;

use lopdf::{Dictionary, Document, Encoding, Object, ObjectId, Stream};
use regex::{Captures, Regex};
use rust_decimal::{Decimal, RoundingStrategy};
use unicode_normalization::UnicodeNormalization;
use unicode_normalization::char::is_combining_mark;

use super::import::{json_string, parse_number};

pub(crate) const LAYOUT_NAME: &str = "Nubank credit card invoice";
pub(crate) const FILE_INVALID: &str = "The file is not a readable PDF.";
pub(crate) const NO_TEXT_LAYER: &str = "The PDF has no text layer; OCR is not supported.";
pub(crate) const UNSUPPORTED_LAYOUT: &str =
    "The PDF layout was not recognized. Supported layouts: Nubank credit card invoice.";
pub(crate) const INVOICE_INCOMPLETE: &str =
    "The Nubank invoice is missing required header or summary fields.";

/// `ReconciliationTolerance`.
const RECONCILIATION_TOLERANCE: Decimal = Decimal::from_parts(1, 0, 0, false, 2);
/// `LineTolerance`: how far a word's baseline may be from its line's average.
const LINE_TOLERANCE: f64 = 2.5;
/// The most decompressed content one page, or one form it draws, may hold.
const MAXIMUM_CONTENT_BYTES: usize = 64 * 1024 * 1024;
/// How deeply forms drawn inside forms are followed.
const MAXIMUM_FORM_DEPTH: usize = 8;
/// The width assumed for a glyph whose font gives none, in thousandths of the font size.
const ASSUMED_GLYPH_WIDTH: f64 = 500.0;
/// The gap between two glyphs, in font sizes, past which they belong to different words.
const WORD_GAP: f64 = 0.2;

const MONTHS: [(&str, u32); 12] = [
    ("JAN", 1),
    ("FEV", 2),
    ("MAR", 3),
    ("ABR", 4),
    ("MAI", 5),
    ("JUN", 6),
    ("JUL", 7),
    ("AGO", 8),
    ("SET", 9),
    ("OUT", 10),
    ("NOV", 11),
    ("DEZ", 12),
];

/// `PdfInvoiceLineKind`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Kind {
    Purchase,
    Tax,
    TaxReversal,
    PurchaseReversal,
    CreditAdjustment,
    Payment,
}

impl Kind {
    pub(crate) fn name(self) -> &'static str {
        match self {
            Self::Purchase => "Purchase",
            Self::Tax => "Tax",
            Self::TaxReversal => "TaxReversal",
            Self::PurchaseReversal => "PurchaseReversal",
            Self::CreditAdjustment => "CreditAdjustment",
            Self::Payment => "Payment",
        }
    }
}

/// `ParsedPdfInvoice`. The store needs no more than the host's does; the tests read the rest.
#[derive(Debug)]
#[cfg_attr(not(test), allow(dead_code))]
pub(crate) struct Invoice {
    pub(crate) due_date: NaiveDate,
    pub(crate) issue_date: NaiveDate,
    pub(crate) period_start: NaiveDate,
    pub(crate) period_end: NaiveDate,
    pub(crate) previous_balance: Decimal,
    pub(crate) payments_received: Decimal,
    pub(crate) purchase_total: Decimal,
    pub(crate) foreign_tax_total: Decimal,
    pub(crate) other_entries: Decimal,
    pub(crate) amount_due: Decimal,
    pub(crate) parsed_amount_due: Decimal,
    pub(crate) reconciliation_difference: Decimal,
    pub(crate) lines: Vec<Line>,
}

/// `ParsedPdfInvoiceLine`. The references a line resolves reach the store in its raw payload, as
/// in the host.
#[derive(Debug)]
#[cfg_attr(not(test), allow(dead_code))]
pub(crate) struct Line {
    pub(crate) sequence: usize,
    pub(crate) raw_payload: String,
    pub(crate) occurred_on: NaiveDate,
    pub(crate) masked_card_number: Option<String>,
    pub(crate) description: String,
    pub(crate) signed_amount: Decimal,
    pub(crate) kind: Kind,
    pub(crate) installment_number: Option<i16>,
    pub(crate) installment_count: Option<i16>,
    pub(crate) original_amount: Option<Decimal>,
    pub(crate) original_currency_code: Option<String>,
    pub(crate) applied_rate: Option<Decimal>,
    pub(crate) related_line_sequence: Option<usize>,
    pub(crate) original_purchase_reference: Option<String>,
    pub(crate) is_unmatched_reference: bool,
}

/// `InvoiceTextLine`.
struct TextLine {
    page: u32,
    position: usize,
    text: String,
}

/// `Parse`: the invoice in `content`, or why it cannot be read.
pub(crate) fn parse(content: &[u8]) -> Result<Invoice, String> {
    let Ok(lines) = read_lines(content) else {
        return Err(FILE_INVALID.to_owned());
    };
    if lines.is_empty() {
        return Err(NO_TEXT_LAYER.to_owned());
    }
    parse_lines(&lines)
}

/// `ParseTextLines`: the invoice in already extracted lines, one page, numbered in order.
#[cfg(test)]
fn parse_text_lines(lines: &[&str]) -> Result<Invoice, String> {
    let lines: Vec<TextLine> = lines
        .iter()
        .enumerate()
        .map(|(position, text)| TextLine {
            page: 1,
            position,
            text: clean(text),
        })
        .collect();
    parse_lines(&lines)
}

fn parse_lines(lines: &[TextLine]) -> Result<Invoice, String> {
    let text = lines
        .iter()
        .map(|line| line.text.as_str())
        .collect::<Vec<_>>()
        .join("\n");
    if !contains(&text, "Nubank") || !contains(&text, "FATURA") || !contains(&text, "TRANSAÇÕES")
    {
        return Err(UNSUPPORTED_LAYOUT.to_owned());
    }
    let incomplete = || INVOICE_INCOMPLETE.to_owned();
    let due_date = header_date(&text, &DUE_DATE).ok_or_else(incomplete)?;
    let issue_date = header_date(&text, &ISSUE_DATE).ok_or_else(incomplete)?;
    let (period_start, period_end) = billing_period(lines, issue_date).ok_or_else(incomplete)?;
    let previous_balance = summary(lines, &PREVIOUS_BALANCE).ok_or_else(incomplete)?;
    let payments_received = summary(lines, &PAYMENTS_RECEIVED)
        .ok_or_else(incomplete)?
        .abs();
    let purchase_total = summary(lines, &PURCHASE_TOTAL).ok_or_else(incomplete)?;
    let amount_due = summary(lines, &AMOUNT_DUE).ok_or_else(incomplete)?;
    let foreign_tax_total = summary(lines, &FOREIGN_TAX_TOTAL).unwrap_or_default();
    let other_entries = summary(lines, &OTHER_ENTRIES).unwrap_or_default();
    let parsed = transaction_lines(lines, period_start, period_end);
    if parsed.is_empty() {
        return Err(incomplete());
    }
    let parsed_amount_due = previous_balance
        + parsed
            .iter()
            .map(|line| line.signed_amount)
            .sum::<Decimal>();
    let difference = (parsed_amount_due - amount_due)
        .round_dp_with_strategy(2, RoundingStrategy::MidpointNearestEven);
    if difference.abs() > RECONCILIATION_TOLERANCE {
        return Err(reconciliation_failed(
            parsed_amount_due,
            amount_due,
            difference,
        ));
    }
    Ok(Invoice {
        due_date,
        issue_date,
        period_start,
        period_end,
        previous_balance,
        payments_received,
        purchase_total,
        foreign_tax_total,
        other_entries,
        amount_due,
        parsed_amount_due,
        reconciliation_difference: difference,
        lines: parsed,
    })
}

/// `PdfInvoiceImportMessages.ReconciliationFailed`, its figures written as `F2` writes them.
fn reconciliation_failed(parsed: Decimal, stated: Decimal, difference: Decimal) -> String {
    let fixed = |value: Decimal| {
        let rounded = value.round_dp_with_strategy(2, RoundingStrategy::MidpointAwayFromZero);
        format!("{rounded:.2}")
    };
    format!(
        "The invoice does not reconcile: parsed amount due {}, stated amount due {}, discrepancy {}.",
        fixed(parsed),
        fixed(stated),
        fixed(difference)
    )
}

fn header_date(text: &str, expression: &Regex) -> Option<NaiveDate> {
    let found = expression.captures(text)?;
    date_of(&found["day"], &found["month"], &found["year"])
}

/// `TryBillingPeriod`: the period the purchase total names, in the issue date's year or the one
/// before, ending by the issue date and spanning at most 62 days.
fn billing_period(lines: &[TextLine], issue_date: NaiveDate) -> Option<(NaiveDate, NaiveDate)> {
    let line = lines
        .iter()
        .map(|line| line.text.as_str())
        .find(|text| contains(text, "Total de compras") && PERIOD.is_match(text))?;
    let found = PERIOD.captures(line)?;
    let start_month = month(&found["startMonth"])?;
    let end_month = month(&found["endMonth"])?;
    let start_day: u32 = found["startDay"].parse().ok()?;
    let end_day: u32 = found["endDay"].parse().ok()?;
    for end_year in [issue_date.year(), issue_date.year() - 1] {
        let start_year = if start_month > end_month {
            end_year - 1
        } else {
            end_year
        };
        let (Some(start), Some(end)) = (
            calendar_date(start_day, start_month, start_year),
            calendar_date(end_day, end_month, end_year),
        ) else {
            continue;
        };
        if start <= end && end <= issue_date && (end - start).num_days() <= 62 {
            return Some((start, end));
        }
    }
    None
}

/// `TrySummary`: the amount of the first line `expression` matches with a readable amount.
fn summary(lines: &[TextLine], expression: &Regex) -> Option<Decimal> {
    lines.iter().find_map(|line| {
        expression
            .captures(&line.text)
            .and_then(|found| amount(&found["amount"]))
    })
}

/// `ParsedLineBuilder`.
struct Builder {
    sequence: usize,
    page: u32,
    position: usize,
    occurred_on: NaiveDate,
    masked_card_number: Option<String>,
    description: String,
    signed_amount: Decimal,
    kind: Option<Kind>,
    installment_number: Option<i16>,
    installment_count: Option<i16>,
    original_amount: Option<Decimal>,
    original_currency_code: Option<String>,
    applied_rate: Option<Decimal>,
    related_line_sequence: Option<usize>,
    original_purchase_reference: Option<String>,
    is_unmatched_reference: bool,
    raw_lines: Vec<String>,
}

impl Builder {
    fn new(
        sequence: usize,
        source: &TextLine,
        occurred_on: NaiveDate,
        masked_card_number: Option<String>,
        description: String,
        signed_amount: Decimal,
    ) -> Self {
        Self {
            sequence,
            page: source.page,
            position: source.position,
            occurred_on,
            masked_card_number,
            description,
            signed_amount,
            kind: None,
            installment_number: None,
            installment_count: None,
            original_amount: None,
            original_currency_code: None,
            applied_rate: None,
            related_line_sequence: None,
            original_purchase_reference: None,
            is_unmatched_reference: false,
            raw_lines: vec![source.text.clone()],
        }
    }

    /// `Classify`: takes an installment marker off the description and names the line's kind.
    fn classify(&mut self) {
        if let Some(found) = INSTALLMENT.captures(&self.description)
            && let (Ok(number), Ok(count)) = (
                found["number"].parse::<i16>(),
                found["count"].parse::<i16>(),
            )
            && number >= 1
            && count >= 2
            && number <= count
        {
            self.installment_number = Some(number);
            self.installment_count = Some(count);
            self.description = clean(&INSTALLMENT.replace_all(&self.description, ""));
        }
        let description = self.description.as_str();
        self.kind = Some(if contains(description, "pagamento") {
            Kind::Payment
        } else if contains(description, "IOF de volta")
            || (contains(description, "IOF") && self.signed_amount < Decimal::ZERO)
        {
            Kind::TaxReversal
        } else if contains(description, "IOF") {
            Kind::Tax
        } else if contains(description, "estorno") || contains(description, "reversão") {
            Kind::PurchaseReversal
        } else if contains(description, "ajuste") || contains(description, "crédito") {
            Kind::CreditAdjustment
        } else {
            Kind::Purchase
        });
    }

    fn build(self) -> Line {
        let kind = self.kind.unwrap_or(Kind::Purchase);
        let optional = |value: Option<&str>| value.map_or_else(|| "null".to_owned(), json_string);
        let raw_payload = format!(
            "{{\"layout\":{},\"Page\":{},\"Position\":{},\"lines\":[{}],\"maskedCardNumber\":{},\"kind\":{},\"relatedLineSequence\":{},\"originalPurchaseReference\":{},\"isUnmatchedReference\":{}}}",
            json_string(LAYOUT_NAME),
            self.page,
            self.position,
            self.raw_lines
                .iter()
                .map(|line| json_string(line))
                .collect::<Vec<_>>()
                .join(","),
            optional(self.masked_card_number.as_deref()),
            json_string(kind.name()),
            self.related_line_sequence
                .map_or_else(|| "null".to_owned(), |sequence| sequence.to_string()),
            optional(self.original_purchase_reference.as_deref()),
            self.is_unmatched_reference
        );
        Line {
            sequence: self.sequence,
            raw_payload,
            occurred_on: self.occurred_on,
            masked_card_number: self.masked_card_number,
            description: self.description,
            signed_amount: self.signed_amount,
            kind,
            installment_number: self.installment_number,
            installment_count: self.installment_count,
            original_amount: self.original_amount,
            original_currency_code: self.original_currency_code,
            applied_rate: self.applied_rate,
            related_line_sequence: self.related_line_sequence,
            original_purchase_reference: self.original_purchase_reference,
            is_unmatched_reference: self.is_unmatched_reference,
        }
    }
}

/// `TransactionLines`: the dated lines of the period, the undated tax and credit lines that
/// follow one, and the foreign currency details under them.
fn transaction_lines(
    lines: &[TextLine],
    period_start: NaiveDate,
    period_end: NaiveDate,
) -> Vec<Line> {
    let mut builders: Vec<Builder> = Vec::new();
    let mut previous: Option<usize> = None;
    for item in lines {
        let found = TRANSACTION
            .captures(&item.text)
            .or_else(|| PAYMENT.captures(&item.text));
        if let Some(found) = &found
            && let Some(occurred_on) =
                occurred_on(&found["day"], &found["month"], period_start, period_end)
            && let Some(signed_amount) = amount(&found["amount"])
        {
            let description = clean(&found["description"]);
            if ignored(&description) || summary_description(&description) {
                continue;
            }
            builders.push(Builder::new(
                builders.len() + 1,
                item,
                occurred_on,
                card(found),
                description,
                signed_amount,
            ));
            previous = Some(builders.len() - 1);
            continue;
        }
        if let Some(undated) = UNDATED_SPECIAL_LINE.captures(&item.text)
            && let Some(index) = previous
            && let Some(signed_amount) = amount(&undated["amount"])
        {
            let occurred_on = builders[index].occurred_on;
            builders.push(Builder::new(
                builders.len() + 1,
                item,
                occurred_on,
                None,
                clean(&undated["description"]),
                signed_amount,
            ));
            previous = Some(builders.len() - 1);
            continue;
        }
        if let Some(index) = previous
            && apply_foreign_details(&mut builders[index], &item.text)
        {
            builders[index].raw_lines.push(item.text.clone());
        }
    }

    for index in 0..builders.len() {
        builders[index].classify();
        if !matches!(
            builders[index].kind,
            Some(Kind::Tax | Kind::TaxReversal | Kind::PurchaseReversal)
        ) {
            continue;
        }
        builders[index].original_purchase_reference =
            purchase_reference(&builders[index].description);
        let related = related_purchase(&builders, index);
        builders[index].related_line_sequence = related;
        builders[index].is_unmatched_reference = related.is_none();
    }
    builders.into_iter().map(Builder::build).collect()
}

/// `FindRelatedPurchase`: the purchase a tax or reversal names, the nearest earlier one first.
/// Only lines classified so far are purchases, as in the host.
fn related_purchase(builders: &[Builder], index: usize) -> Option<usize> {
    let reference = &builders[index];
    let name = normalize_reference(reference.original_purchase_reference.as_deref());
    if name.is_empty() {
        return None;
    }
    let mut candidates: Vec<&Builder> = builders
        .iter()
        .filter(|candidate| {
            candidate.kind == Some(Kind::Purchase) && candidate.sequence != reference.sequence
        })
        .collect();
    candidates.sort_by_key(|candidate| {
        (
            candidate.sequence >= reference.sequence,
            candidate.sequence.abs_diff(reference.sequence),
        )
    });
    candidates
        .into_iter()
        .find(|candidate| {
            let description = normalize_reference(Some(&candidate.description));
            description.contains(&name) || name.contains(&description)
        })
        .map(|candidate| candidate.sequence)
}

/// `ApplyForeignDetails`: whether `text` gives the line's foreign currency details.
fn apply_foreign_details(line: &mut Builder, text: &str) -> bool {
    if let Some(found) = FOREIGN_RATE.captures(text)
        && let Some(rate) = unsigned_foreign_number(&found["rate"])
    {
        let currency = upper(&found["currency"]);
        line.applied_rate = Some(rate);
        let foreign = currency != "BRL";
        line.original_currency_code = Some(currency);
        return foreign;
    }
    let Some(found) = FOREIGN_DETAIL.captures(text) else {
        return false;
    };
    let (Some(converted), Some(original)) = (
        unsigned_foreign_number(&found["converted"]),
        unsigned_foreign_number(&found["original"]),
    ) else {
        return false;
    };
    let currency = upper(&found["currency"]);
    line.original_amount = Some(original);
    if line.applied_rate.is_none() {
        line.applied_rate = converted
            .checked_div(original)
            .map(|rate| rate.round_dp_with_strategy(8, RoundingStrategy::MidpointNearestEven));
    }
    let foreign = currency != "BRL";
    line.original_currency_code = Some(currency);
    foreign
}

/// `TryOccurredOn`: the day in or around the period's years that falls inside the period.
fn occurred_on(
    day: &str,
    month_text: &str,
    period_start: NaiveDate,
    period_end: NaiveDate,
) -> Option<NaiveDate> {
    let day: u32 = day.parse().ok()?;
    let month = month(month_text)?;
    (period_start.year() - 1..=period_end.year() + 1)
        .filter_map(|year| calendar_date(day, month, year))
        .find(|candidate| *candidate >= period_start && *candidate <= period_end)
}

fn date_of(day: &str, month_text: &str, year: &str) -> Option<NaiveDate> {
    calendar_date(day.parse().ok()?, month(month_text)?, year.parse().ok()?)
}

/// `TryDate`: a date of years 1 to 9999.
fn calendar_date(day: u32, month: u32, year: i32) -> Option<NaiveDate> {
    if !(1..=9999).contains(&year) {
        return None;
    }
    NaiveDate::from_ymd_opt(year, month, day)
}

fn month(value: &str) -> Option<u32> {
    let key = upper(&remove_diacritics(value.trim()));
    MONTHS
        .iter()
        .find(|(name, _)| *name == key)
        .map(|(_, number)| *number)
}

/// `TryAmount`: a pt-BR amount with an optional `R$`, read with a leading sign, thousands and a
/// decimal comma.
fn amount(value: &str) -> Option<Decimal> {
    let normalized = remove_ignoring_case(&clean(value), "R$")
        .replace('−', "-")
        .replace(' ', "");
    if normalized.chars().any(char::is_whitespace) || normalized.ends_with(['-', '+']) {
        return None;
    }
    parse_number(&normalized, '.', ',')
}

/// `TryUnsignedForeignNumber`: a positive number, read the pt-BR way when it has a comma.
fn unsigned_foreign_number(value: &str) -> Option<Decimal> {
    let (group, decimal) = if value.contains(',') {
        ('.', ',')
    } else {
        (',', '.')
    };
    parse_number(value, group, decimal).filter(|amount| *amount > Decimal::ZERO)
}

fn card(found: &Captures<'_>) -> Option<String> {
    let value = found.name("card").map_or("", |card| card.as_str());
    if value.trim().is_empty() {
        return None;
    }
    let digits: String = value.chars().filter(char::is_ascii_digit).collect();
    Some(if digits.is_empty() {
        value.trim().to_owned()
    } else {
        digits
    })
}

fn ignored(description: &str) -> bool {
    contains(description, "subtotal")
        || contains(description, "total do cartão")
        || contains(description, "total deste cartão")
}

fn summary_description(description: &str) -> bool {
    contains(description, "fatura anterior")
        || contains(description, "pagamento recebido")
        || contains(description, "total de compras")
        || contains(description, "total a pagar")
        || contains(description, "outros lançamentos")
}

/// `PurchaseReference`: the quoted purchase a tax or reversal names, or its description without
/// the prefix.
fn purchase_reference(description: &str) -> Option<String> {
    if let Some(found) = QUOTED_REFERENCE.captures(description) {
        return Some(clean(&found["reference"]));
    }
    let value = REFERENCE_PREFIX.replace(description, "");
    let value = value.trim_matches([' ', ':', '-', '–']);
    (!value.is_empty()).then(|| value.to_owned())
}

fn normalize_reference(value: Option<&str>) -> String {
    let Some(value) = value.filter(|value| !value.trim().is_empty()) else {
        return String::new();
    };
    upper(&remove_diacritics(value))
        .chars()
        .filter(|character| character.is_alphanumeric() || character.is_whitespace())
        .collect::<String>()
        .trim()
        .to_owned()
}

/// `Contains`: ignoring case and diacritics.
fn contains(value: &str, expected: &str) -> bool {
    upper(&remove_diacritics(value)).contains(&upper(&remove_diacritics(expected)))
}

fn remove_diacritics(value: &str) -> String {
    value
        .nfd()
        .filter(|character| !is_combining_mark(*character))
        .nfc()
        .collect()
}

/// `ToUpperInvariant`: one character for one, so `ß` stays as it is.
pub(crate) fn upper(value: &str) -> String {
    value
        .chars()
        .map(|character| {
            let mut upper = character.to_uppercase();
            match (upper.next(), upper.next()) {
                (Some(single), None) => single,
                _ => character,
            }
        })
        .collect()
}

/// `Replace(value, string.Empty, StringComparison.OrdinalIgnoreCase)`.
fn remove_ignoring_case(text: &str, value: &str) -> String {
    let needle = upper(value);
    let characters: Vec<char> = text.chars().collect();
    let length = needle.chars().count();
    let mut output = String::new();
    let mut index = 0;
    while index < characters.len() {
        let end = (index + length).min(characters.len());
        if end - index == length
            && upper(&characters[index..end].iter().collect::<String>()) == needle
        {
            index = end;
        } else {
            output.push(characters[index]);
            index += 1;
        }
    }
    output
}

/// `Clean`: whitespace runs as one space, trimmed.
fn clean(value: &str) -> String {
    value.split_whitespace().collect::<Vec<_>>().join(" ")
}

fn expression(pattern: &str) -> Regex {
    Regex::new(pattern).unwrap_or_else(|_| unreachable!("the invoice patterns are valid"))
}

static DUE_DATE: LazyLock<Regex> = LazyLock::new(|| {
    expression(r"(?i)FATURA\s+(?<day>\d{1,2})\s+(?<month>[A-ZÇ]{3})\s+(?<year>\d{4})")
});
static ISSUE_DATE: LazyLock<Regex> = LazyLock::new(|| {
    expression(
        r"(?i)EMISS[ÃA]O\s+E\s+ENVIO\s+(?<day>\d{1,2})\s+(?<month>[A-ZÇ]{3})\s+(?<year>\d{4})",
    )
});
static PERIOD: LazyLock<Regex> = LazyLock::new(|| {
    expression(
        r"(?i)(?<startDay>\d{1,2})\s+(?<startMonth>[A-ZÇ]{3})\s+A\s+(?<endDay>\d{1,2})\s+(?<endMonth>[A-ZÇ]{3})",
    )
});
static PREVIOUS_BALANCE: LazyLock<Regex> = LazyLock::new(|| {
    expression(r"(?i)Fatura\s+anterior.*?(?<amount>[−-]?\s*R\$\s*[\d.]+,\d{2})\s*$")
});
static PAYMENTS_RECEIVED: LazyLock<Regex> = LazyLock::new(|| {
    expression(r"(?i)Pagamentos?\s+recebidos?.*?(?<amount>[−-]?\s*R\$\s*[\d.]+,\d{2})\s*$")
});
static PURCHASE_TOTAL: LazyLock<Regex> = LazyLock::new(|| {
    expression(r"(?i)Total\s+de\s+compras.*?(?<amount>[−-]?\s*R\$\s*[\d.]+,\d{2})\s*$")
});
static FOREIGN_TAX_TOTAL: LazyLock<Regex> = LazyLock::new(|| {
    expression(
        r"(?i)IOF\s+de\s+compras\s+internacionais.*?(?<amount>[−-]?\s*R\$\s*[\d.]+,\d{2})\s*$",
    )
});
static OTHER_ENTRIES: LazyLock<Regex> = LazyLock::new(|| {
    expression(r"(?i)Outros\s+lan[çc]amentos.*?(?<amount>[−-]?\s*R\$\s*[\d.]+,\d{2})\s*$")
});
static AMOUNT_DUE: LazyLock<Regex> = LazyLock::new(|| {
    expression(r"(?i)Total\s+a\s+pagar.*?(?<amount>[−-]?\s*R\$\s*[\d.]+,\d{2})\s*$")
});
static TRANSACTION: LazyLock<Regex> = LazyLock::new(|| {
    expression(
        r"(?i)^(?<day>\d{1,2})\s+(?<month>[A-ZÇ]{3})\s+(?:(?<card>(?:[•*Xx]{4}\s*)?\d{4})\s+)?(?<description>.+?)\s+(?<amount>(?:[−-]\s*)?R\$\s*[\d.]+,\d{2})$",
    )
});
static PAYMENT: LazyLock<Regex> = LazyLock::new(|| {
    expression(
        r"(?i)^(?<description>Pagamento\s+em\s+(?<day>\d{1,2})\s+(?<month>[A-ZÇ]{3}).*?)\s+(?<amount>(?:[−-]\s*)?R\$\s*[\d.]+,\d{2})$",
    )
});
static UNDATED_SPECIAL_LINE: LazyLock<Regex> = LazyLock::new(|| {
    expression(
        r"(?i)^(?<description>(?:IOF|Estorno|Revers[aã]o|Ajuste|Cr[eé]dito).+?)\s+(?<amount>(?:[−-]\s*)?R\$\s*[\d.]+,\d{2})$",
    )
});
static INSTALLMENT: LazyLock<Regex> = LazyLock::new(|| {
    expression(r"(?i)(?:^|\s)Parcela\s+(?<number>\d{1,2})/(?<count>\d{1,2})(?:\s|$)")
});
static FOREIGN_DETAIL: LazyLock<Regex> = LazyLock::new(|| {
    expression(
        r"(?i)^BRL\s*(?<converted>[\d.]+[,\.]\d+)\s*=\s*(?<currency>[A-Z]{3})\s*(?<original>[\d.]+[,\.]\d+)",
    )
});
static FOREIGN_RATE: LazyLock<Regex> = LazyLock::new(|| {
    expression(
        r"(?i)^Convers[aã]o:\s*BRL\s*(?<rate>[\d.]+[,\.]\d+)\s*=\s*(?<currency>[A-Z]{3})\s*1(?:[,\.]0+)?\b",
    )
});
static QUOTED_REFERENCE: LazyLock<Regex> =
    LazyLock::new(|| expression(r#"["“](?<reference>.+?)["”]"#));
static REFERENCE_PREFIX: LazyLock<Regex> = LazyLock::new(|| {
    expression(r"(?i)^(?:IOF\s+de\s+volta|IOF\s+de|Estorno\s+de|Revers[aã]o\s+de)\s*")
});

/// A shown glyph: its text, where its origin is on the page and how far it advances.
struct Letter {
    text: String,
    x: f64,
    y: f64,
    width: f64,
    size: f64,
}

/// A word: its text, its left edge and its baseline.
struct Word {
    text: String,
    left: f64,
    right: f64,
    bottom: f64,
    size: f64,
}

/// The text lines of every page, in page order.
fn read_lines(content: &[u8]) -> Result<Vec<TextLine>, ()> {
    let document = Document::load_mem(content).map_err(|_| ())?;
    let mut lines = Vec::new();
    for (number, page_id) in document.get_pages() {
        let page_content = document
            .get_page_content_with_limit(page_id, MAXIMUM_CONTENT_BYTES)
            .map_err(|_| ())?;
        let resources = page_resources(&document, page_id);
        let mut reader = Reader {
            document: &document,
            letters: Vec::new(),
        };
        reader.run(&page_content, &resources, IDENTITY, 0)?;
        lines.extend(page_lines(number, reader.letters));
    }
    Ok(lines)
}

/// `Lines`: words grouped into lines by their baselines, top to bottom; a word joins the line
/// being built when its baseline is within tolerance of the line's average.
fn page_lines(page: u32, letters: Vec<Letter>) -> Vec<TextLine> {
    let mut words = page_words(letters);
    words.sort_by(|left, right| right.bottom.total_cmp(&left.bottom));
    let mut groups: Vec<(f64, Vec<Word>)> = Vec::new();
    for word in words {
        match groups.last_mut() {
            Some((sum, group))
                if (*sum / group.len() as f64 - word.bottom).abs() <= LINE_TOLERANCE =>
            {
                *sum += word.bottom;
                group.push(word);
            }
            _ => groups.push((word.bottom, vec![word])),
        }
    }
    groups
        .into_iter()
        .enumerate()
        .map(|(position, (_, mut group))| {
            group.sort_by(|left, right| left.left.total_cmp(&right.left));
            let text = group
                .iter()
                .map(|word| word.text.as_str())
                .collect::<Vec<_>>()
                .join(" ");
            TextLine {
                page,
                position,
                text: clean(&text),
            }
        })
        .filter(|line| !line.text.is_empty())
        .collect()
}

/// Letters in the order they are drawn, joined into words. A word ends at a space, and where
/// the next letter is on another baseline, or starts well past or before the word's end.
fn page_words(letters: Vec<Letter>) -> Vec<Word> {
    let mut words: Vec<Word> = Vec::new();
    let mut current: Option<Word> = None;
    for letter in letters {
        if letter.text.chars().all(char::is_whitespace) {
            words.extend(current.take());
            continue;
        }
        if let Some(word) = &current {
            let gap = letter.x - word.right;
            let size = word.size.max(letter.size).max(f64::EPSILON);
            if (letter.y - word.bottom).abs() > size * 0.5 || gap > size * WORD_GAP || gap < -size {
                words.extend(current.take());
            }
        }
        match &mut current {
            Some(word) => {
                word.text.push_str(&letter.text);
                word.right = letter.x + letter.width;
            }
            None => {
                current = Some(Word {
                    text: letter.text,
                    left: letter.x,
                    right: letter.x + letter.width,
                    bottom: letter.y,
                    size: letter.size,
                });
            }
        }
    }
    words.extend(current);
    words
}

type Matrix = [f64; 6];

const IDENTITY: Matrix = [1.0, 0.0, 0.0, 1.0, 0.0, 0.0];

fn multiply(left: &Matrix, right: &Matrix) -> Matrix {
    [
        left[0] * right[0] + left[1] * right[2],
        left[0] * right[1] + left[1] * right[3],
        left[2] * right[0] + left[3] * right[2],
        left[2] * right[1] + left[3] * right[3],
        left[4] * right[0] + left[5] * right[2] + right[4],
        left[4] * right[1] + left[5] * right[3] + right[5],
    ]
}

fn translation(x: f64, y: f64) -> Matrix {
    [1.0, 0.0, 0.0, 1.0, x, y]
}

/// A page's or form's resources: its fonts and the forms it may draw.
struct Resources<'a> {
    fonts: BTreeMap<Vec<u8>, &'a Dictionary>,
    forms: BTreeMap<Vec<u8>, &'a Stream>,
}

fn page_resources(document: &Document, page_id: ObjectId) -> Resources<'_> {
    let fonts = document.get_page_fonts(page_id).unwrap_or_default();
    let mut forms = BTreeMap::new();
    if let Ok((inline, ids)) = document.get_page_resources(page_id) {
        let dictionaries = inline.into_iter().chain(
            ids.iter()
                .filter_map(|id| document.get_dictionary(*id).ok()),
        );
        for dictionary in dictionaries {
            for (name, form) in forms_of(document, dictionary) {
                forms.entry(name).or_insert(form);
            }
        }
    }
    Resources { fonts, forms }
}

fn forms_of<'a>(document: &'a Document, resources: &'a Dictionary) -> Vec<(Vec<u8>, &'a Stream)> {
    let Ok(objects) = resources
        .get_deref(b"XObject", document)
        .and_then(Object::as_dict)
    else {
        return Vec::new();
    };
    objects
        .iter()
        .filter_map(|(name, object)| {
            let stream = document.dereference(object).ok()?.1.as_stream().ok()?;
            let subtype = stream.dict.get(b"Subtype").and_then(Object::as_name).ok()?;
            (subtype == b"Form").then(|| (name.clone(), stream))
        })
        .collect()
}

fn fonts_of<'a>(
    document: &'a Document,
    resources: &'a Dictionary,
) -> BTreeMap<Vec<u8>, &'a Dictionary> {
    let Ok(fonts) = resources
        .get_deref(b"Font", document)
        .and_then(Object::as_dict)
    else {
        return BTreeMap::new();
    };
    fonts
        .iter()
        .filter_map(|(name, object)| {
            let font = document.dereference(object).ok()?.1.as_dict().ok()?;
            Some((name.clone(), font))
        })
        .collect()
}

/// What the reader knows of a font: how to read its codes and how wide its glyphs are.
struct Font<'a> {
    encoding: Option<Encoding<'a>>,
    two_byte: bool,
    widths: Widths,
}

enum Widths {
    Simple {
        first: i64,
        widths: Vec<f64>,
    },
    Composite {
        default: f64,
        widths: HashMap<u32, f64>,
    },
}

impl Font<'_> {
    fn width(&self, code: u32) -> f64 {
        match &self.widths {
            Widths::Simple { first, widths } => usize::try_from(i64::from(code) - first)
                .ok()
                .and_then(|index| widths.get(index).copied())
                .filter(|width| *width > 0.0)
                .unwrap_or(ASSUMED_GLYPH_WIDTH),
            Widths::Composite { default, widths } => widths.get(&code).copied().unwrap_or(*default),
        }
    }
}

fn font<'a>(document: &'a Document, dictionary: &'a Dictionary) -> Font<'a> {
    let encoding = dictionary
        .get_font_encoding_with_limit(document, MAXIMUM_CONTENT_BYTES)
        .ok();
    let number = |object: &Object| object.as_float_f64().ok();
    let resolve = |object: &'a Object| document.dereference(object).map(|(_, object)| object).ok();
    let composite = dictionary
        .get(b"Subtype")
        .and_then(Object::as_name)
        .is_ok_and(|subtype| subtype == b"Type0");
    if composite {
        let descendant = dictionary
            .get(b"DescendantFonts")
            .ok()
            .and_then(resolve)
            .and_then(|fonts| fonts.as_array().ok())
            .and_then(|fonts| fonts.first())
            .and_then(resolve)
            .and_then(|font| font.as_dict().ok());
        let default = descendant
            .and_then(|font| font.get(b"DW").ok())
            .and_then(number)
            .unwrap_or(1000.0);
        let mut widths = HashMap::new();
        if let Some(entries) = descendant
            .and_then(|font| font.get(b"W").ok())
            .and_then(resolve)
            .and_then(|entries| entries.as_array().ok())
        {
            let mut index = 0;
            while index + 1 < entries.len() {
                let Some(first) = number(&entries[index]) else {
                    break;
                };
                let first = first as u32;
                match resolve(&entries[index + 1]).map(Object::as_array) {
                    Some(Ok(list)) => {
                        for (offset, width) in list.iter().enumerate() {
                            if let Some(width) = resolve(width).and_then(number) {
                                widths.insert(first + offset as u32, width);
                            }
                        }
                        index += 2;
                    }
                    _ => {
                        let (Some(last), Some(width)) = (
                            entries.get(index + 1).and_then(number),
                            entries.get(index + 2).and_then(number),
                        ) else {
                            break;
                        };
                        for code in first..=(last as u32).min(first.saturating_add(65_535)) {
                            widths.insert(code, width);
                        }
                        index += 3;
                    }
                }
            }
        }
        return Font {
            encoding,
            two_byte: true,
            widths: Widths::Composite { default, widths },
        };
    }
    let first = dictionary
        .get(b"FirstChar")
        .ok()
        .and_then(|first| first.as_i64().ok())
        .unwrap_or(0);
    let widths = dictionary
        .get(b"Widths")
        .ok()
        .and_then(resolve)
        .and_then(|widths| widths.as_array().ok())
        .map(|widths| {
            widths
                .iter()
                .map(|width| resolve(width).and_then(number).unwrap_or(0.0))
                .collect()
        })
        .unwrap_or_default();
    Font {
        encoding,
        two_byte: false,
        widths: Widths::Simple { first, widths },
    }
}

/// The graphics and text state the shown glyphs depend on.
#[derive(Clone)]
struct State {
    ctm: Matrix,
    font: Option<Vec<u8>>,
    size: f64,
    character_spacing: f64,
    word_spacing: f64,
    scale: f64,
    leading: f64,
    rise: f64,
}

struct Reader<'a> {
    document: &'a Document,
    letters: Vec<Letter>,
}

impl<'a> Reader<'a> {
    /// Interprets `content` drawn with `resources` under `ctm`, collecting its letters.
    fn run(
        &mut self,
        content: &[u8],
        resources: &Resources<'a>,
        ctm: Matrix,
        depth: usize,
    ) -> Result<(), ()> {
        let content = Content::decode(content).map_err(|_| ())?;
        let fonts: HashMap<&[u8], Font<'a>> = resources
            .fonts
            .iter()
            .map(|(name, dictionary)| (name.as_slice(), font(self.document, dictionary)))
            .collect();
        let mut state = State {
            ctm,
            font: None,
            size: 0.0,
            character_spacing: 0.0,
            word_spacing: 0.0,
            scale: 1.0,
            leading: 0.0,
            rise: 0.0,
        };
        let mut saved: Vec<State> = Vec::new();
        let mut text_matrix = IDENTITY;
        let mut line_matrix = IDENTITY;
        for operation in &content.operations {
            let operands = &operation.operands;
            let float = |index: usize| {
                operands
                    .get(index)
                    .and_then(|operand| operand.as_float_f64().ok())
            };
            match operation.operator.as_str() {
                "q" => saved.push(state.clone()),
                "Q" => {
                    if let Some(previous) = saved.pop() {
                        state = previous;
                    }
                }
                "cm" => {
                    if let Some(matrix) = matrix_of(operands) {
                        state.ctm = multiply(&matrix, &state.ctm);
                    }
                }
                "BT" => {
                    text_matrix = IDENTITY;
                    line_matrix = IDENTITY;
                }
                "Tf" => {
                    state.font = operands
                        .first()
                        .and_then(|name| name.as_name().ok())
                        .map(<[u8]>::to_vec);
                    state.size = float(1).unwrap_or(0.0);
                }
                "Tc" => state.character_spacing = float(0).unwrap_or(0.0),
                "Tw" => state.word_spacing = float(0).unwrap_or(0.0),
                "Tz" => state.scale = float(0).unwrap_or(100.0) / 100.0,
                "TL" => state.leading = float(0).unwrap_or(0.0),
                "Ts" => state.rise = float(0).unwrap_or(0.0),
                "Td" | "TD" => {
                    let (x, y) = (float(0).unwrap_or(0.0), float(1).unwrap_or(0.0));
                    if operation.operator == "TD" {
                        state.leading = -y;
                    }
                    line_matrix = multiply(&translation(x, y), &line_matrix);
                    text_matrix = line_matrix;
                }
                "Tm" => {
                    if let Some(matrix) = matrix_of(operands) {
                        line_matrix = matrix;
                        text_matrix = matrix;
                    }
                }
                "T*" => {
                    line_matrix = multiply(&translation(0.0, -state.leading), &line_matrix);
                    text_matrix = line_matrix;
                }
                "Tj" | "'" | "\"" => {
                    if operation.operator != "Tj" {
                        if operation.operator == "\"" {
                            state.word_spacing = float(0).unwrap_or(0.0);
                            state.character_spacing = float(1).unwrap_or(0.0);
                        }
                        line_matrix = multiply(&translation(0.0, -state.leading), &line_matrix);
                        text_matrix = line_matrix;
                    }
                    if let Some(Ok(bytes)) = operands.last().map(Object::as_str) {
                        self.show(bytes, &state, &fonts, &mut text_matrix);
                    }
                }
                "TJ" => {
                    let Some(Ok(parts)) = operands.first().map(Object::as_array) else {
                        continue;
                    };
                    for part in parts {
                        if let Ok(bytes) = part.as_str() {
                            self.show(bytes, &state, &fonts, &mut text_matrix);
                        } else if let Ok(adjustment) = part.as_float_f64() {
                            let shift = -adjustment / 1000.0 * state.size * state.scale;
                            text_matrix = multiply(&translation(shift, 0.0), &text_matrix);
                        }
                    }
                }
                "Do" if depth < MAXIMUM_FORM_DEPTH => {
                    let Some(form) = operands
                        .first()
                        .and_then(|name| name.as_name().ok())
                        .and_then(|name| resources.forms.get(name))
                    else {
                        continue;
                    };
                    self.form(form, resources, &state, depth)?;
                }
                _ => {}
            }
        }
        Ok(())
    }

    /// Draws form `form` as `Do` does: under its matrix, with its own resources if it has any.
    fn form(
        &mut self,
        form: &'a Stream,
        inherited: &Resources<'a>,
        state: &State,
        depth: usize,
    ) -> Result<(), ()> {
        let content = form
            .decompressed_content_with_limit(MAXIMUM_CONTENT_BYTES)
            .map_err(|_| ())?;
        let matrix = form
            .dict
            .get(b"Matrix")
            .ok()
            .and_then(|matrix| matrix.as_array().ok())
            .and_then(|matrix| matrix_of(matrix))
            .unwrap_or(IDENTITY);
        let own = form
            .dict
            .get_deref(b"Resources", self.document)
            .and_then(Object::as_dict)
            .ok();
        let ctm = multiply(&matrix, &state.ctm);
        match own {
            Some(resources) => {
                let resources = Resources {
                    fonts: fonts_of(self.document, resources),
                    forms: forms_of(self.document, resources).into_iter().collect(),
                };
                self.run(&content, &resources, ctm, depth + 1)
            }
            None => self.run(&content, inherited, ctm, depth + 1),
        }
    }

    /// Shows `bytes` in the current font, a letter per character code, advancing the text matrix.
    fn show(
        &mut self,
        bytes: &[u8],
        state: &State,
        fonts: &HashMap<&[u8], Font<'a>>,
        text_matrix: &mut Matrix,
    ) {
        let font = state.font.as_deref().and_then(|name| fonts.get(name));
        let two_byte = font.is_some_and(|font| font.two_byte);
        let step = if two_byte { 2 } else { 1 };
        for code_bytes in bytes.chunks(step) {
            let code = code_bytes
                .iter()
                .fold(0_u32, |code, byte| (code << 8) | u32::from(*byte));
            let text = font
                .and_then(|font| font.encoding.as_ref())
                .and_then(|encoding| encoding.bytes_to_string(code_bytes).ok())
                .unwrap_or_default();
            let glyph_width = font.map_or(ASSUMED_GLYPH_WIDTH, |font| font.width(code)) / 1000.0;
            let rendering = multiply(text_matrix, &state.ctm);
            let origin = multiply(&translation(0.0, state.rise), &rendering);
            let horizontal = rendering[0].hypot(rendering[1]);
            let vertical = rendering[2].hypot(rendering[3]);
            let size = state.size * vertical;
            if size.is_finite() && origin[4].is_finite() && origin[5].is_finite() {
                self.letters.push(Letter {
                    text,
                    x: origin[4],
                    y: origin[5],
                    width: glyph_width * state.size * state.scale * horizontal,
                    size,
                });
            }
            let spacing = if !two_byte && code == 32 {
                state.word_spacing
            } else {
                0.0
            };
            let advance =
                (glyph_width * state.size + state.character_spacing + spacing) * state.scale;
            *text_matrix = multiply(&translation(advance, 0.0), text_matrix);
        }
    }
}

fn matrix_of(operands: &[Object]) -> Option<Matrix> {
    if operands.len() != 6 {
        return None;
    }
    let mut matrix = [0.0; 6];
    for (slot, operand) in matrix.iter_mut().zip(operands) {
        *slot = operand.as_float_f64().ok()?;
    }
    Some(matrix)
}

#[cfg(test)]
pub(crate) mod tests {
    use chrono::NaiveDate;
    use lopdf::content::{Content, Operation};
    use lopdf::{Document, Object, Stream, dictionary};
    use rust_decimal::Decimal;
    use std::str::FromStr;

    use super::{
        FILE_INVALID, INVOICE_INCOMPLETE, Invoice, Kind, LAYOUT_NAME, NO_TEXT_LAYER,
        UNSUPPORTED_LAYOUT, parse, parse_text_lines,
    };

    pub(crate) fn fixture() -> Vec<&'static str> {
        vec![
            "Nubank",
            "FATURA 10 FEV 2027 EMISSÃO E ENVIO 01 FEV 2027",
            "TRANSAÇÕES",
            "Fatura anterior R$ 100,00",
            "Pagamento recebido −R$ 100,00",
            "Total de compras de todos os cartões, 14 DEZ a 12 JAN R$ 165,00",
            "IOF de compras internacionais R$ 5,00",
            "Outros lançamentos −R$ 10,00",
            "Aviso regulatório que deve ser ignorado",
            "Subtotal do cartão R$ 170,00",
            "Total a pagar R$ 160,00",
            "20 DEZ •••• 1234 Mercado exemplo R$ 100,00",
            "28 DEZ Curso exemplo Parcela 2/6 R$ 50,00",
            "03 JAN Loja exterior R$ 20,00",
            "BRL 20,00 = USD 4,00",
            "Conversão: BRL 5,00 = USD 1 = R$ 5,00",
            "03 JAN IOF de \"Loja exterior\" R$ 6,00",
            "04 JAN IOF de volta de \"Loja exterior\" −R$ 1,00",
            "04 JAN Estorno de \"Mercado exemplo\" -R$ 5,00",
            "05 JAN Crédito de confiança −R$ 10,00",
            "Pagamentos -R$ 100,00",
            "Pagamento em 05 JAN −R$ 100,00",
        ]
    }

    fn parsed(lines: &[&str]) -> Invoice {
        parse_text_lines(lines).unwrap_or_else(|error| panic!("{error}"))
    }

    fn on(year: i32, month: u32, day: u32) -> NaiveDate {
        NaiveDate::from_ymd_opt(year, month, day).unwrap()
    }

    fn decimal(value: &str) -> Decimal {
        Decimal::from_str(value).unwrap()
    }

    #[test]
    fn given_sanitized_nubank_fixture_when_parsed_then_all_supported_line_forms_are_resolved() {
        let invoice = parsed(&fixture());

        assert_eq!(
            (
                on(2027, 2, 10),
                on(2027, 2, 1),
                on(2026, 12, 14),
                on(2027, 1, 12)
            ),
            (
                invoice.due_date,
                invoice.issue_date,
                invoice.period_start,
                invoice.period_end
            )
        );
        assert_eq!(decimal("160"), invoice.amount_due);
        assert_eq!(invoice.amount_due, invoice.parsed_amount_due);
        assert_eq!(Decimal::ZERO, invoice.reconciliation_difference);
        assert_eq!(
            (
                decimal("100"),
                decimal("100"),
                decimal("165"),
                decimal("5"),
                decimal("-10")
            ),
            (
                invoice.previous_balance,
                invoice.payments_received,
                invoice.purchase_total,
                invoice.foreign_tax_total,
                invoice.other_entries
            )
        );
        assert_eq!(8, invoice.lines.len());

        let installments: Vec<_> = invoice
            .lines
            .iter()
            .filter(|line| line.installment_number.is_some())
            .collect();
        assert_eq!(1, installments.len());
        assert_eq!(
            (Some(2), Some(6), "Curso exemplo"),
            (
                installments[0].installment_number,
                installments[0].installment_count,
                installments[0].description.as_str()
            )
        );

        let foreign: Vec<_> = invoice
            .lines
            .iter()
            .filter(|line| line.original_amount.is_some())
            .collect();
        assert_eq!(1, foreign.len());
        assert_eq!(
            (Some(decimal("4")), Some("USD"), Some(decimal("5"))),
            (
                foreign[0].original_amount,
                foreign[0].original_currency_code.as_deref(),
                foreign[0].applied_rate
            )
        );

        let of_kind = |kind: Kind| {
            let lines: Vec<_> = invoice
                .lines
                .iter()
                .filter(|line| line.kind == kind)
                .collect();
            assert_eq!(1, lines.len(), "{kind:?}");
            lines[0]
        };
        let tax = of_kind(Kind::Tax);
        let tax_reversal = of_kind(Kind::TaxReversal);
        assert_eq!(Some(3), tax.related_line_sequence);
        assert_eq!(
            tax.related_line_sequence,
            tax_reversal.related_line_sequence
        );
        assert!(!tax.is_unmatched_reference);
        assert_eq!(decimal("-1"), tax_reversal.signed_amount);

        let reversal = of_kind(Kind::PurchaseReversal);
        assert_eq!(
            Some("Mercado exemplo"),
            reversal.original_purchase_reference.as_deref()
        );
        assert_eq!(Some(1), reversal.related_line_sequence);
        assert_eq!(decimal("-5"), reversal.signed_amount);

        let payment = of_kind(Kind::Payment);
        assert_eq!(on(2027, 1, 5), payment.occurred_on);
        assert_eq!(decimal("-100"), payment.signed_amount);
        assert_eq!(Kind::CreditAdjustment, invoice.lines[6].kind);

        // The raw payload is what the host's serializer writes.
        assert_eq!(
            format!(
                "{{\"layout\":\"{LAYOUT_NAME}\",\"Page\":1,\"Position\":13,\"lines\":[\"03 JAN Loja exterior R$ 20,00\",\"BRL 20,00 = USD 4,00\",\"Convers\\u00E3o: BRL 5,00 = USD 1 = R$ 5,00\"],\"maskedCardNumber\":null,\"kind\":\"Purchase\",\"relatedLineSequence\":null,\"originalPurchaseReference\":null,\"isUnmatchedReference\":false}}"
            ),
            invoice.lines[2].raw_payload
        );
        assert_eq!(Some("1234"), invoice.lines[0].masked_card_number.as_deref());
        assert_eq!(
            "{\"layout\":\"Nubank credit card invoice\",\"Page\":1,\"Position\":17,\"lines\":[\"04 JAN IOF de volta de \\u0022Loja exterior\\u0022 \\u2212R$ 1,00\"],\"maskedCardNumber\":null,\"kind\":\"TaxReversal\",\"relatedLineSequence\":3,\"originalPurchaseReference\":\"Loja exterior\",\"isUnmatchedReference\":false}",
            tax_reversal.raw_payload
        );
    }

    #[test]
    fn given_tax_for_absent_purchase_when_parsed_then_standalone_line_is_flagged_unmatched() {
        let mut lines = fixture();
        let last = lines.len() - 1;
        lines.insert(last, "11 JAN IOF de \"Compra ausente\" R$ 2,00");
        lines[6] = "IOF de compras internacionais R$ 7,00";
        lines[10] = "Total a pagar R$ 162,00";

        let invoice = parsed(&lines);

        let unmatched: Vec<_> = invoice
            .lines
            .iter()
            .filter(|line| line.is_unmatched_reference)
            .collect();
        assert_eq!(1, unmatched.len());
        assert_eq!(
            (Kind::Tax, None),
            (unmatched[0].kind, unmatched[0].related_line_sequence)
        );
    }

    #[test]
    fn given_ascii_and_unicode_minus_signs_when_parsed_then_both_become_negative_amounts() {
        let invoice = parsed(&fixture());

        for amount in ["-5", "-1", "-10"] {
            assert!(
                invoice
                    .lines
                    .iter()
                    .any(|line| line.signed_amount == decimal(amount)),
                "{amount}"
            );
        }
    }

    #[test]
    fn given_non_reconciling_lines_when_parsed_then_both_figures_and_difference_are_reported() {
        let mut lines = fixture();
        lines[10] = "Total a pagar R$ 161,00";

        assert_eq!(
            Err("The invoice does not reconcile: parsed amount due 160.00, stated amount due 161.00, discrepancy -1.00.".to_owned()),
            parse_text_lines(&lines).map(|_| ())
        );
    }

    #[test]
    fn given_unknown_layout_when_parsed_then_supported_layout_is_named() {
        assert_eq!(
            Err(UNSUPPORTED_LAYOUT.to_owned()),
            parse_text_lines(&["Another bank", "STATEMENT"]).map(|_| ())
        );
        assert!(UNSUPPORTED_LAYOUT.contains(LAYOUT_NAME));
    }

    #[test]
    fn given_impossible_header_date_or_missing_summary_when_parsed_then_invoice_is_incomplete() {
        for header in [
            "FATURA 10 FEV 0000 EMISSÃO E ENVIO 01 FEV 2027",
            "FATURA 10 FEV 2027 EMISSÃO E ENVIO 01 FEV 0000",
            "FATURA 30 FEV 2027 EMISSÃO E ENVIO 01 FEV 2027",
        ] {
            let mut lines = fixture();
            lines[1] = header;
            assert_eq!(
                Err(INVOICE_INCOMPLETE.to_owned()),
                parse_text_lines(&lines).map(|_| ()),
                "{header}"
            );
        }
        let lines: Vec<&str> = fixture()
            .into_iter()
            .filter(|line| !line.starts_with("Total a pagar"))
            .collect();
        assert_eq!(
            Err(INVOICE_INCOMPLETE.to_owned()),
            parse_text_lines(&lines).map(|_| ())
        );
        // A period longer than 62 days, or starting after it ends, is no billing period.
        for period in [
            "Total de compras de todos os cartões, 01 NOV a 12 JAN R$ 165,00",
            "Total de compras de todos os cartões, 14 JAN a 12 JAN R$ 165,00",
        ] {
            let mut lines = fixture();
            lines[5] = period;
            assert_eq!(
                Err(INVOICE_INCOMPLETE.to_owned()),
                parse_text_lines(&lines).map(|_| ()),
                "{period}"
            );
        }
    }

    /// A PDF of `pages`, each a list of `(x, y, text)` drawn in Helvetica at size 9.
    pub(crate) fn pdf(pages: &[Vec<(f64, f64, &str)>]) -> Vec<u8> {
        let mut document = Document::with_version("1.5");
        let pages_id = document.new_object_id();
        let font_id = document.add_object(dictionary! {
            "Type" => "Font",
            "Subtype" => "Type1",
            "BaseFont" => "Helvetica",
            "Encoding" => "WinAnsiEncoding",
        });
        let mut kids = Vec::new();
        for page in pages {
            let mut operations = Vec::new();
            for (x, y, text) in page {
                operations.push(Operation::new("BT", vec![]));
                operations.push(Operation::new("Tf", vec!["F1".into(), 9.into()]));
                operations.push(Operation::new("Td", vec![(*x).into(), (*y).into()]));
                operations.push(Operation::new(
                    "Tj",
                    vec![Object::string_literal(text.to_string())],
                ));
                operations.push(Operation::new("ET", vec![]));
            }
            kids.push(page_object(&mut document, pages_id, font_id, operations).into());
        }
        finish(document, pages_id, kids)
    }

    fn page_object(
        document: &mut Document,
        pages_id: lopdf::ObjectId,
        font_id: lopdf::ObjectId,
        operations: Vec<Operation>,
    ) -> lopdf::ObjectId {
        let content = Content { operations };
        let content_id =
            document.add_object(Stream::new(dictionary! {}, content.encode().unwrap()));
        document.add_object(dictionary! {
            "Type" => "Page",
            "Parent" => pages_id,
            "Contents" => content_id,
            "Resources" => dictionary! { "Font" => dictionary! { "F1" => font_id } },
        })
    }

    fn finish(mut document: Document, pages_id: lopdf::ObjectId, kids: Vec<Object>) -> Vec<u8> {
        let count = kids.len() as i64;
        document.objects.insert(
            pages_id,
            Object::Dictionary(dictionary! {
                "Type" => "Pages",
                "Kids" => kids,
                "Count" => count,
                "MediaBox" => vec![0.into(), 0.into(), 595.into(), 842.into()],
            }),
        );
        let catalog_id = document.add_object(dictionary! {
            "Type" => "Catalog",
            "Pages" => pages_id,
        });
        document.trailer.set("Root", catalog_id);
        let mut bytes = Vec::new();
        document.save_to(&mut bytes).unwrap();
        bytes
    }

    pub(crate) fn ascii(line: &str) -> String {
        use unicode_normalization::UnicodeNormalization;
        line.replace('−', "-")
            .replace("•••• ", "")
            .nfd()
            .filter(char::is_ascii)
            .collect()
    }

    #[test]
    fn given_text_pdf_when_parsed_then_positioned_words_are_reconstructed_into_lines() {
        let lines: Vec<String> = fixture().into_iter().map(ascii).collect();
        let page: Vec<(f64, f64, &str)> = lines
            .iter()
            .enumerate()
            .map(|(index, line)| (25.0, 800.0 - 22.0 * index as f64, line.as_str()))
            .collect();

        let invoice = parse(&pdf(&[page])).unwrap_or_else(|error| panic!("{error}"));

        assert_eq!(8, invoice.lines.len());
        assert_eq!(decimal("160"), invoice.parsed_amount_due);
    }

    #[test]
    fn given_columns_drawn_apart_and_out_of_order_when_parsed_then_lines_read_left_to_right() {
        let lines: Vec<String> = fixture().into_iter().map(ascii).collect();
        // Each line's amount is drawn first, far right; its text follows on the left, a little
        // off the baseline; the invoice continues on a second page.
        let mut pages = [Vec::new(), Vec::new()];
        for (index, line) in lines.iter().enumerate() {
            let (page, row) = if index < 11 {
                (0, index)
            } else {
                (1, index - 11)
            };
            let y = 800.0 - 22.0 * row as f64;
            match line.rfind("R$") {
                Some(at) if at > 0 => {
                    let (text, amount) = line.split_at(at);
                    let (text, sign) = match text.trim_end().strip_suffix('-') {
                        Some(text) => (text, "-"),
                        None => (text.trim_end(), ""),
                    };
                    pages[page].push((480.0, y, format!("{sign}{amount}")));
                    pages[page].push((25.0, y + 1.0, text.to_owned()));
                }
                _ => pages[page].push((25.0, y, line.clone())),
            }
        }
        let pages: Vec<Vec<(f64, f64, &str)>> = pages
            .iter()
            .map(|page| {
                page.iter()
                    .map(|(x, y, text)| (*x, *y, text.as_str()))
                    .collect()
            })
            .collect();

        let invoice = parse(&pdf(&pages)).unwrap_or_else(|error| panic!("{error}"));

        assert_eq!(8, invoice.lines.len());
        assert_eq!(decimal("160"), invoice.parsed_amount_due);
        assert!(
            invoice.lines[0]
                .raw_payload
                .contains("\"Page\":2,\"Position\":0,")
        );
    }

    #[test]
    fn given_glyphs_placed_one_by_one_and_kerned_apart_when_parsed_then_words_are_kept() {
        let mut document = Document::with_version("1.5");
        let pages_id = document.new_object_id();
        let font_id = document.add_object(dictionary! {
            "Type" => "Font",
            "Subtype" => "Type1",
            "BaseFont" => "Helvetica",
            "FirstChar" => 32,
            "Widths" => vec![Object::Integer(278); 95],
        });
        let mut operations = vec![
            Operation::new(
                "cm",
                vec![2.into(), 0.into(), 0.into(), 2.into(), 10.into(), 10.into()],
            ),
            Operation::new("BT", vec![]),
            Operation::new("Tf", vec!["F1".into(), 10.into()]),
            Operation::new("Td", vec![10.into(), 300.into()]),
        ];
        // "Nubank": one glyph a time, each placed where the last one ended.
        for (index, letter) in "Nubank".chars().enumerate() {
            let x = if index == 0 { 0.0 } else { 2.78 };
            operations.push(Operation::new("Td", vec![x.into(), 0.into()]));
            operations.push(Operation::new(
                "Tj",
                vec![Object::string_literal(letter.to_string())],
            ));
        }
        // "FATURA" and "TRANSACOES" set apart by a kerning gap and no space.
        operations.push(Operation::new("T*", vec![]));
        operations.push(Operation::new("TL", vec![20.into()]));
        operations.push(Operation::new("T*", vec![]));
        operations.push(Operation::new(
            "TJ",
            vec![Object::Array(vec![
                Object::string_literal("FATURA"),
                Object::Integer(-600),
                Object::string_literal("TRANSACOES"),
            ])],
        ));
        operations.push(Operation::new("ET", vec![]));
        let page = page_object(&mut document, pages_id, font_id, operations);
        let content = finish(document, pages_id, vec![page.into()]);

        let lines = super::read_lines(&content).unwrap();

        assert_eq!(
            vec!["Nubank", "FATURA TRANSACOES"],
            lines
                .iter()
                .map(|line| line.text.as_str())
                .collect::<Vec<_>>()
        );
        assert_eq!(
            Err(INVOICE_INCOMPLETE.to_owned()),
            parse(&content).map(|_| ())
        );
    }

    #[test]
    fn given_issue_date_before_period_end_this_year_when_parsed_then_period_is_the_year_before() {
        let mut lines = fixture();
        lines[1] = "FATURA 10 FEV 2027 EMISSÃO E ENVIO 10 JAN 2027";

        let invoice = parsed(&lines);

        assert_eq!(
            (on(2025, 12, 14), on(2026, 1, 12), on(2025, 12, 20)),
            (
                invoice.period_start,
                invoice.period_end,
                invoice.lines[0].occurred_on
            )
        );
    }

    #[test]
    fn given_dated_summary_lines_when_parsed_then_they_are_not_transactions() {
        let mut lines = fixture();
        lines.push("12 JAN Total a pagar R$ 160,00");
        lines.push("12 JAN Pagamento recebido R$ 100,00");

        assert_eq!(8, parsed(&lines).lines.len());
    }

    #[test]
    fn given_reversal_references_when_parsed_then_the_nearest_earlier_purchase_named_is_related() {
        // A purchase of the same name after the reversal is nearer, but it is not classified
        // yet when the reversal is, so the earlier one is related.
        let mut lines = fixture();
        lines.insert(19, "05 JAN Mercado exemplo R$ 5,00");
        lines[10] = "Total a pagar R$ 165,00";
        let invoice = parsed(&lines);
        assert_eq!(
            (Kind::PurchaseReversal, Some(1)),
            (
                invoice.lines[5].kind,
                invoice.lines[5].related_line_sequence
            )
        );

        // A reference naming more than the purchase's description still finds it; an unquoted
        // one loses its prefix and the punctuation around it.
        let mut lines = fixture();
        lines[18] = "04 JAN Estorno de \"Mercado exemplo centro\" -R$ 5,00";
        let invoice = parsed(&lines);
        assert_eq!(
            (Some(1), false),
            (
                invoice.lines[5].related_line_sequence,
                invoice.lines[5].is_unmatched_reference
            )
        );
        let mut lines = fixture();
        lines[18] = "04 JAN Estorno de - Mercado exemplo: -R$ 5,00";
        let invoice = parsed(&lines);
        assert_eq!(
            (Some("Mercado exemplo"), Some(1)),
            (
                invoice.lines[5].original_purchase_reference.as_deref(),
                invoice.lines[5].related_line_sequence
            )
        );
    }

    #[test]
    fn given_impossible_installment_markers_when_parsed_then_they_stay_in_the_description() {
        for marker in ["Parcela 7/6", "Parcela 1/1", "Parcela 0/6"] {
            let mut lines = fixture();
            let line = format!("28 DEZ Curso exemplo {marker} R$ 50,00");
            lines[12] = line.as_str();

            let invoice = parsed(&lines);

            assert_eq!(
                (None, None, format!("Curso exemplo {marker}")),
                (
                    invoice.lines[1].installment_number,
                    invoice.lines[1].installment_count,
                    invoice.lines[1].description.clone()
                )
            );
        }
    }

    #[test]
    fn given_negative_tax_line_when_parsed_then_it_is_a_tax_reversal() {
        let mut lines = fixture();
        lines[17] = "04 JAN IOF \"Loja exterior\" −R$ 1,00";

        assert_eq!(Kind::TaxReversal, parsed(&lines).lines[4].kind);
    }

    #[test]
    fn given_foreign_details_when_parsed_then_a_stated_rate_wins_and_brl_lines_are_not_kept() {
        // The stated rate comes first: the conversion under it does not replace it.
        let mut lines = fixture();
        lines[14] = "Conversão: BRL 5,10 = USD 1 = R$ 5,10";
        lines[15] = "BRL 20,00 = USD 4,00";
        let loja = &parsed(&lines).lines[2];
        assert_eq!(
            (Some(decimal("5.10")), Some(decimal("4"))),
            (loja.applied_rate, loja.original_amount)
        );

        // A conversion into reais is read but is not one of the line's foreign details.
        let mut lines = fixture();
        lines[14] = "BRL 20,00 = BRL 20,00";
        lines.remove(15);
        let loja = &parsed(&lines).lines[2];
        assert!(
            loja.raw_payload
                .contains("\"lines\":[\"03 JAN Loja exterior R$ 20,00\"],"),
            "{}",
            loja.raw_payload
        );
        assert_eq!(Some("BRL"), loja.original_currency_code.as_deref());
    }

    #[test]
    fn given_amount_texts_when_read_then_the_currency_sign_is_dropped_in_any_case() {
        assert_eq!(
            vec![
                Some(decimal("1234.56")),
                Some(decimal("-5")),
                Some(decimal("7.5")),
                None
            ],
            ["r$ 1.234,56", "−R$ 5,00", "R$7,50", "R$ 5,00-"]
                .into_iter()
                .map(super::amount)
                .collect::<Vec<_>>()
        );
    }

    #[test]
    fn given_words_drawn_right_to_left_on_one_baseline_when_read_then_line_reads_left_to_right() {
        let content = pdf(&[vec![(300.0, 800.0, "R$ 5,00"), (25.0, 800.0, "Loja")]]);

        let lines = super::read_lines(&content).unwrap();

        assert_eq!("Loja R$ 5,00", lines[0].text);
    }

    #[test]
    fn given_text_moved_by_a_saved_transformation_when_read_then_lines_follow_where_it_lands() {
        let mut document = Document::with_version("1.5");
        let pages_id = document.new_object_id();
        let font_id = document.add_object(dictionary! {
            "Type" => "Font",
            "Subtype" => "Type1",
            "BaseFont" => "Helvetica",
        });
        let text = |x: i64, y: i64, value: &str| {
            vec![
                Operation::new("BT", vec![]),
                Operation::new("Tf", vec!["F1".into(), 10.into()]),
                Operation::new("Td", vec![x.into(), y.into()]),
                Operation::new("Tj", vec![Object::string_literal(value)]),
                Operation::new("ET", vec![]),
            ]
        };
        // "first" is drawn highest but moved below "second"; the move ends with its state.
        let mut operations = vec![
            Operation::new("q", vec![]),
            Operation::new(
                "cm",
                vec![
                    1.into(),
                    0.into(),
                    0.into(),
                    1.into(),
                    0.into(),
                    (-100).into(),
                ],
            ),
        ];
        operations.extend(text(25, 800, "first"));
        operations.push(Operation::new("Q", vec![]));
        operations.extend(text(25, 750, "second"));
        operations.extend(text(25, 650, "third"));
        let page = page_object(&mut document, pages_id, font_id, operations);
        let content = finish(document, pages_id, vec![page.into()]);

        let lines = super::read_lines(&content).unwrap();

        assert_eq!(
            vec!["second", "first", "third"],
            lines
                .iter()
                .map(|line| line.text.as_str())
                .collect::<Vec<_>>()
        );
    }

    #[test]
    fn given_pdf_without_text_layer_or_bytes_that_are_not_a_pdf_when_parsed_then_they_are_refused()
    {
        assert_eq!(
            Err(NO_TEXT_LAYER.to_owned()),
            parse(&pdf(&[Vec::new()])).map(|_| ())
        );
        assert_eq!(
            Err(FILE_INVALID.to_owned()),
            parse(&[1, 2, 3, 4]).map(|_| ())
        );
        assert_eq!(
            Err(FILE_INVALID.to_owned()),
            parse(b"%PDF-1.7\nnot really").map(|_| ())
        );
    }
}
