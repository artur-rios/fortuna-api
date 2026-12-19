//! Data-set exports (UC-73), ported from the HTTP host's `RequestDataExportCommandValidator`,
//! `RequestDataExportCommandHandler`, `DataExportBuilder` and `DataExportRenderer`: the table
//! reader's rows and totals, rendered as CSV, an xlsx workbook or a PDF (#200).
//!
//! Offline, every export is delivered at once: the file comes back as base64 in `data.content`
//! (the HTTP host answers with the file itself, and queues large exports). Numbers, dates and
//! times are formatted for one of the cultures in `CULTURES`, pt-BR by default; the HTTP host
//! accepts any specific .NET culture and defaults to `FORTUNA_LOCALE`.

use std::ffi::c_int;
use std::io::{Cursor, Write};

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use chrono::{DateTime, Datelike, NaiveDate, Timelike, Utc};
use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Value, json};
use uuid::Uuid;
use zip::ZipWriter;
use zip::write::SimpleFileOptions;

use super::operation::{
    OperationRequest, OperationSpec, currency_minor_units, currency_supported, failure,
    request_body, value_decimal,
};
use super::projection::push_display_error;
use super::search::applicable_rate;
use super::table::{self, Cell, Column, Snapshot, Total};
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_INTERNAL_ERROR,
    FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_OK, INTERNAL_ERROR, serialize,
};

const CREATED: &str = "The export was created successfully.";
const PROFILE_NOT_FOUND: &str = "The user profile was not found.";
const FORMAT_UNSUPPORTED: &str = "Format must be one of: csv, xlsx, pdf.";
const LOCALE_INVALID: &str = "Locale must be a specific culture name.";
const DISPLAY_CURRENCY_UNSUPPORTED: &str = "The display currency is not supported.";
const RECORD_SET_REQUIRED: &str = "RecordSet is required.";
const COLUMNS_REQUIRED: &str = "At least one column is required.";
const COLUMNS_MUST_BE_UNIQUE: &str = "Columns must not contain duplicates.";
const FILTER_FIELD_REQUIRED: &str = "Every filter field is required.";
const FILTER_OPERATOR_REQUIRED: &str = "Every filter operator is required.";
const FILTER_VALUE_REQUIRED: &str = "Every filter value is required.";
const SORT_FIELD_REQUIRED: &str = "Every sort field is required.";
const DEFAULT_LOCALE: &str = "pt-BR";
/// `DataExportDelivery.Direct`.
const DIRECT: i64 = 1;
/// `DataExportFormat`.
const CSV: i64 = 1;
const EXCEL: i64 = 2;
const PDF: i64 = 3;
const EXCEL_TYPE: &str = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
/// `DataExportRenderer.FormulaTriggers`.
const FORMULA_TRIGGERS: [char; 6] = ['=', '+', '-', '@', '\t', '\r'];

/// How a culture writes numbers, dates and times, as .NET formats them with ICU.
struct Culture {
    name: &'static str,
    decimal_separator: char,
    /// `TextInfo.ListSeparator`.
    list_separator: &'static str,
    /// The short date pattern, `d`.
    date: fn(NaiveDate) -> String,
    /// The long time pattern, the time half of `G`.
    time: fn(DateTime<Utc>) -> String,
}

fn day_month_year(on: NaiveDate) -> String {
    format!("{:02}/{:02}/{}", on.day(), on.month(), on.year())
}

fn twenty_four_hours(at: DateTime<Utc>) -> String {
    format!("{:02}:{:02}:{:02}", at.hour(), at.minute(), at.second())
}

const CULTURES: &[Culture] = &[
    Culture {
        name: "pt-BR",
        decimal_separator: ',',
        list_separator: ";",
        date: day_month_year,
        time: twenty_four_hours,
    },
    Culture {
        name: "pt-PT",
        decimal_separator: ',',
        list_separator: ";",
        date: day_month_year,
        time: twenty_four_hours,
    },
    Culture {
        name: "en-US",
        decimal_separator: '.',
        list_separator: ",",
        date: |on| format!("{}/{}/{}", on.month(), on.day(), on.year()),
        // ICU 72 and later put a narrow no-break space before the day period.
        time: |at| {
            let (afternoon, hour) = at.hour12();
            format!(
                "{hour}:{:02}:{:02}\u{202F}{}",
                at.minute(),
                at.second(),
                if afternoon { "PM" } else { "AM" }
            )
        },
    },
    Culture {
        name: "en-GB",
        decimal_separator: '.',
        list_separator: ",",
        date: day_month_year,
        time: twenty_four_hours,
    },
    Culture {
        name: "es-ES",
        decimal_separator: ',',
        list_separator: ";",
        date: |on| format!("{}/{}/{}", on.day(), on.month(), on.year()),
        time: |at| format!("{}:{:02}:{:02}", at.hour(), at.minute(), at.second()),
    },
    Culture {
        name: "fr-FR",
        decimal_separator: ',',
        list_separator: ";",
        date: day_month_year,
        time: twenty_four_hours,
    },
    Culture {
        name: "de-DE",
        decimal_separator: ',',
        list_separator: ";",
        date: |on| format!("{:02}.{:02}.{}", on.day(), on.month(), on.year()),
        time: twenty_four_hours,
    },
    Culture {
        name: "it-IT",
        decimal_separator: ',',
        list_separator: ";",
        date: day_month_year,
        time: twenty_four_hours,
    },
];

fn culture(name: &str) -> Option<&'static Culture> {
    CULTURES
        .iter()
        .find(|culture| culture.name.eq_ignore_ascii_case(name.trim()))
}

/// An export request, as `RequestDataExportCommand` binds it.
struct Request {
    record_set: String,
    columns: Vec<String>,
    filters: Vec<(String, String, String)>,
    sorts: Vec<(String, bool)>,
    display: Option<String>,
    format: i64,
    culture: &'static Culture,
}

/// `DataExportTotal`.
struct ExportTotal {
    column: &'static str,
    currency: Option<String>,
    value: Option<Decimal>,
}

/// Answers `POST /api/exports`.
pub(crate) fn execute(
    core: &Core,
    _operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
) -> (c_int, String) {
    let request = match bind(&request_body(request)) {
        Ok(request) => request,
        Err(errors) => return refused(errors),
    };
    match core.store.get_profile(user_id) {
        Ok(Some(_)) => {}
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, PROFILE_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
    let display = request
        .display
        .as_ref()
        .map(|code| code.trim().to_ascii_uppercase())
        .filter(|code| !code.is_empty());
    if display
        .as_deref()
        .is_some_and(|code| !currency_supported(code))
    {
        return refused(vec![DISPLAY_CURRENCY_UNSUPPORTED.to_owned()]);
    }
    let built = core.store.read(user_id, |records| {
        let read = |columns: &[String]| {
            table::read(
                records,
                &request.record_set,
                columns,
                &request.filters,
                &request.sorts,
            )
        };
        let snapshot = match read(&request.columns)? {
            Ok(snapshot) => snapshot,
            Err(refusal) => return Ok(Err(refusal)),
        };
        // `BuildAsync`: a money column brings its currency column along.
        let needs_currency = snapshot
            .columns
            .iter()
            .any(|column| matches!(column.total, Total::Money(_)))
            && !request
                .columns
                .iter()
                .any(|name| name.eq_ignore_ascii_case("currencyCode"));
        let snapshot = if needs_currency {
            let mut columns = request.columns.clone();
            columns.push("currencyCode".to_owned());
            match read(&columns)? {
                Ok(snapshot) => snapshot,
                Err(refusal) => return Ok(Err(refusal)),
            }
        } else {
            snapshot
        };
        let rates = records.records("exchange-rates", false)?;
        let totals = totals(&snapshot, display.as_deref(), &rates);
        Ok(Ok((snapshot, totals)))
    });
    let (snapshot, totals) = match built {
        Ok(Ok(built)) => built,
        Ok(Err(refusal)) => return refused(vec![refusal]),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    let (content, content_type, extension) = match request.format {
        CSV => (
            csv(&snapshot, &totals, request.culture),
            "text/csv; charset=utf-8",
            "csv",
        ),
        EXCEL => match xlsx(&snapshot, &totals, request.culture) {
            Ok(content) => (content, EXCEL_TYPE, "xlsx"),
            Err(()) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        },
        _ => (
            pdf(&snapshot, &totals, request.culture),
            "application/pdf",
            "pdf",
        ),
    };
    let file_name = format!(
        "fortuna-{}-{}.{extension}",
        request.record_set.to_lowercase(),
        Utc::now().format("%Y%m%d%H%M%S")
    );
    let output = DataOutput::success(
        json!({
            "delivery": DIRECT,
            "exportId": null,
            "jobId": null,
            "format": request.format,
            "rowCount": snapshot.rows.len(),
            "fileName": file_name,
            "contentType": content_type,
            "content": STANDARD.encode(content),
        }),
        CREATED,
    );
    (FORTUNA_STATUS_OK, serialize(&output))
}

/// Binds the body and runs `RequestDataExportCommandValidator`, every failing rule in its order.
fn bind(body: &Value) -> Result<Request, Vec<String>> {
    let text = |value: Option<&Value>| value.and_then(Value::as_str).map(str::to_owned);
    let list = |name: &str| -> Vec<Value> {
        field(body, name)
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default()
    };
    let record_set = text(field(body, "recordSet")).unwrap_or_default();
    let columns: Vec<Option<String>> = list("columns")
        .iter()
        .map(|column| column.as_str().map(str::to_owned))
        .collect();
    let format_text = text(field(body, "format")).unwrap_or_default();
    let locale = text(field(body, "locale"));
    let display = text(field(body, "displayCurrencyCode"));

    let mut errors = Vec::new();
    if record_set.trim().is_empty() {
        errors.push(RECORD_SET_REQUIRED.to_owned());
    }
    if columns.is_empty() {
        errors.push(COLUMNS_REQUIRED.to_owned());
    } else {
        let mut seen: Vec<Option<String>> = Vec::new();
        for name in &columns {
            let key = name.as_ref().map(|name| name.trim().to_uppercase());
            if !seen.contains(&key) {
                seen.push(key);
            }
        }
        if seen.len() != columns.len() {
            errors.push(COLUMNS_MUST_BE_UNIQUE.to_owned());
        }
    }
    for name in &columns {
        if name.as_deref().is_none_or(|name| name.trim().is_empty()) {
            errors.push(COLUMNS_REQUIRED.to_owned());
        }
    }
    let format = match format_text.trim().to_lowercase().as_str() {
        "csv" => Some(CSV),
        "xlsx" | "excel" => Some(EXCEL),
        "pdf" => Some(PDF),
        _ => None,
    };
    if format.is_none() {
        errors.push(FORMAT_UNSUPPORTED.to_owned());
    }
    let culture = match locale.as_deref().filter(|locale| !locale.trim().is_empty()) {
        None => culture(DEFAULT_LOCALE),
        Some(locale) => {
            let found = culture(locale);
            if found.is_none() {
                errors.push(LOCALE_INVALID.to_owned());
            }
            found
        }
    };
    push_display_error(&mut errors, display.as_deref());
    let mut filters = Vec::new();
    for filter in list("filters") {
        let name = text(field(&filter, "field")).unwrap_or_default();
        let operator = match field(&filter, "operator") {
            None => Some("eq".to_owned()),
            other => text(other),
        };
        let value = match field(&filter, "value") {
            None => Some(String::new()),
            other => text(other),
        };
        if name.trim().is_empty() {
            errors.push(FILTER_FIELD_REQUIRED.to_owned());
        }
        if operator
            .as_deref()
            .is_none_or(|operator| operator.trim().is_empty())
        {
            errors.push(FILTER_OPERATOR_REQUIRED.to_owned());
        }
        if value.is_none() {
            errors.push(FILTER_VALUE_REQUIRED.to_owned());
        }
        filters.push((
            name.trim().to_owned(),
            operator.unwrap_or_default().trim().to_owned(),
            value.unwrap_or_default(),
        ));
    }
    let mut sorts = Vec::new();
    for sort in list("sorts") {
        let name = text(field(&sort, "field")).unwrap_or_default();
        if name.trim().is_empty() {
            errors.push(SORT_FIELD_REQUIRED.to_owned());
        }
        sorts.push((
            name.trim().to_owned(),
            field(&sort, "descending")
                .and_then(Value::as_bool)
                .unwrap_or(false),
        ));
    }
    let (Some(format), Some(culture), true) = (format, culture, errors.is_empty()) else {
        return Err(errors);
    };
    Ok(Request {
        record_set: record_set.trim().to_owned(),
        columns: columns
            .into_iter()
            .map(|name| name.unwrap_or_default().trim().to_owned())
            .collect(),
        filters,
        sorts,
        display,
        format,
        culture,
    })
}

/// `DataExportBuilder.ConvertTotalsAsync`: by column and currency without a display currency;
/// otherwise each column converted, rounded, and empty when a rate is missing.
fn totals(snapshot: &Snapshot, display: Option<&str>, rates: &[Value]) -> Vec<ExportTotal> {
    let Some(display) = display else {
        let mut totals: Vec<ExportTotal> = Vec::new();
        for group in &snapshot.groups {
            match totals
                .iter_mut()
                .find(|total| total.column == group.column && total.currency == group.currency)
            {
                Some(total) => {
                    total.value = total.value.map(|value| value + group.value);
                }
                None => totals.push(ExportTotal {
                    column: group.column,
                    currency: group.currency.clone(),
                    value: Some(group.value),
                }),
            }
        }
        totals.sort_by(|left, right| {
            ignoring_case(left.column, right.column)
                .then_with(|| left.currency.cmp(&right.currency))
        });
        return totals;
    };
    let today = Utc::now().date_naive();
    let mut totals = Vec::new();
    for column in &snapshot.columns {
        let groups: Vec<_> = snapshot
            .groups
            .iter()
            .filter(|group| group.column == column.name)
            .collect();
        if groups.is_empty() {
            continue;
        }
        let converted: Option<Decimal> = groups
            .iter()
            .map(|group| match group.currency.as_deref() {
                None => Some(group.value),
                Some(currency) if currency == display => Some(group.value),
                Some(currency) => {
                    let on = group.date.unwrap_or(today).to_string();
                    applicable_rate(rates, currency, display, &on)
                        .and_then(|rate| value_decimal(&rate["rate"]))
                        .map(|rate| group.value * rate)
                }
            })
            .sum();
        totals.push(ExportTotal {
            column: column.name,
            currency: groups
                .iter()
                .any(|group| group.currency.is_some())
                .then(|| display.to_owned()),
            value: converted.map(|value| {
                value.round_dp_with_strategy(
                    currency_minor_units(display),
                    RoundingStrategy::MidpointAwayFromZero,
                )
            }),
        });
    }
    totals
}

/// `DataExportRenderer.Csv`: a byte-order mark, the list separator, formulas neutralized.
fn csv(snapshot: &Snapshot, totals: &[ExportTotal], culture: &Culture) -> Vec<u8> {
    let separator = culture.list_separator;
    let escape = |value: &str| {
        if value.contains(separator) || value.contains(['"', '\r', '\n']) {
            format!("\"{}\"", value.replace('"', "\"\""))
        } else {
            value.to_owned()
        }
    };
    let mut output = String::new();
    let line = |output: &mut String, cells: Vec<String>| {
        output.push_str(&cells.join(separator));
        output.push('\n');
    };
    line(
        &mut output,
        snapshot
            .columns
            .iter()
            .map(|column| escape(column.name))
            .collect(),
    );
    for row in &snapshot.rows {
        line(
            &mut output,
            snapshot
                .columns
                .iter()
                .map(|column| {
                    let cell = row.get(column.name).unwrap_or(&Cell::Null);
                    let text = format_cell(cell, column, culture);
                    escape(&match cell {
                        Cell::Text(_) | Cell::Enumeration(_) => neutralize(&text),
                        _ => text,
                    })
                })
                .collect(),
        );
    }
    if !totals.is_empty() {
        output.push('\n');
        output.push_str("Totals\n");
        line(
            &mut output,
            vec!["Column".into(), "Currency".into(), "Value".into()],
        );
        for total in totals {
            line(
                &mut output,
                vec![
                    escape(&neutralize(total.column)),
                    escape(&neutralize(total.currency.as_deref().unwrap_or_default())),
                    escape(
                        &total
                            .value
                            .map(|value| number(value, culture))
                            .unwrap_or_default(),
                    ),
                ],
            );
        }
    }
    let mut bytes = vec![0xEF, 0xBB, 0xBF];
    bytes.extend_from_slice(output.as_bytes());
    bytes
}

/// `DataExportRenderer.Excel`: one sheet named "Export" of text cells, the totals below a
/// blank row. Written as the workbook's XML parts.
fn xlsx(snapshot: &Snapshot, totals: &[ExportTotal], culture: &Culture) -> Result<Vec<u8>, ()> {
    let mut rows: Vec<Vec<String>> = vec![
        snapshot
            .columns
            .iter()
            .map(|column| column.name.to_owned())
            .collect(),
    ];
    for row in &snapshot.rows {
        rows.push(
            snapshot
                .columns
                .iter()
                .map(|column| {
                    format_cell(row.get(column.name).unwrap_or(&Cell::Null), column, culture)
                })
                .collect(),
        );
    }
    if !totals.is_empty() {
        rows.push(Vec::new());
        rows.push(vec!["Totals".to_owned()]);
        rows.push(vec!["Column".into(), "Currency".into(), "Value".into()]);
        for total in totals {
            rows.push(vec![
                total.column.to_owned(),
                total.currency.clone().unwrap_or_default(),
                total
                    .value
                    .map(|value| number(value, culture))
                    .unwrap_or_default(),
            ]);
        }
    }
    let mut sheet = String::from(
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<worksheet \
         xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>",
    );
    for (index, cells) in rows.iter().enumerate() {
        let number = index + 1;
        let filled: Vec<(usize, &String)> = cells
            .iter()
            .enumerate()
            .filter(|(_, text)| !text.is_empty())
            .collect();
        if filled.is_empty() {
            continue;
        }
        sheet.push_str(&format!("<row r=\"{number}\">"));
        for (column, text) in filled {
            sheet.push_str(&format!(
                "<c r=\"{}{number}\" t=\"inlineStr\"><is><t>{}</t></is></c>",
                column_letters(column),
                xml_escape(text)
            ));
        }
        sheet.push_str("</row>");
    }
    sheet.push_str("</sheetData></worksheet>");
    let parts = [
        (
            "[Content_Types].xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Types \
             xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default \
             Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>\
             <Default Extension=\"xml\" ContentType=\"application/xml\"/><Override \
             PartName=\"/xl/workbook.xml\" \
             ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>\
             <Override PartName=\"/xl/worksheets/sheet1.xml\" \
             ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>\
             </Types>"
                .to_owned(),
        ),
        (
            "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Relationships \
             xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship \
             Id=\"rId1\" \
             Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" \
             Target=\"xl/workbook.xml\"/></Relationships>"
                .to_owned(),
        ),
        (
            "xl/workbook.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<workbook \
             xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" \
             xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>\
             <sheet name=\"Export\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"
                .to_owned(),
        ),
        (
            "xl/_rels/workbook.xml.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Relationships \
             xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship \
             Id=\"rId1\" \
             Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" \
             Target=\"worksheets/sheet1.xml\"/></Relationships>"
                .to_owned(),
        ),
        ("xl/worksheets/sheet1.xml", sheet),
    ];
    let mut zip = ZipWriter::new(Cursor::new(Vec::new()));
    let options = SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
    for (name, content) in parts {
        zip.start_file(name, options).map_err(|_| ())?;
        zip.write_all(content.as_bytes()).map_err(|_| ())?;
    }
    Ok(zip.finish().map_err(|_| ())?.into_inner())
}

/// `DataExportRenderer.Pdf`: a title, the header and one line per row, then the totals.
fn pdf(snapshot: &Snapshot, totals: &[ExportTotal], culture: &Culture) -> Vec<u8> {
    let mut lines = vec![
        format!("Fortuna export: {}", snapshot.record_set),
        snapshot
            .columns
            .iter()
            .map(|column| column.name)
            .collect::<Vec<_>>()
            .join(" | "),
    ];
    for row in &snapshot.rows {
        lines.push(
            snapshot
                .columns
                .iter()
                .map(|column| {
                    format_cell(row.get(column.name).unwrap_or(&Cell::Null), column, culture)
                })
                .collect::<Vec<_>>()
                .join(" | "),
        );
    }
    if !totals.is_empty() {
        lines.push(String::new());
        lines.push("Totals".to_owned());
        for total in totals {
            lines.push(format!(
                "{} | {} | {}",
                total.column,
                total.currency.as_deref().unwrap_or_default(),
                total
                    .value
                    .map(|value| number(value, culture))
                    .unwrap_or_default()
            ));
        }
    }
    simple_pdf(&lines)
}

/// `SimplePdf.Write`: 55 lines a page in 9-point Helvetica, each cut at 115 characters and
/// written in WinAnsi, where anything outside Latin-1's printable ranges becomes '?'.
fn simple_pdf(source: &[String]) -> Vec<u8> {
    const LINES_PER_PAGE: usize = 55;
    let lines: Vec<String> = source
        .iter()
        .map(|line| {
            line.chars()
                .take(115)
                .map(|character| {
                    if (' '..='~').contains(&character)
                        || ('\u{A0}'..='\u{FF}').contains(&character)
                    {
                        character
                    } else {
                        '?'
                    }
                })
                .collect()
        })
        .collect();
    let mut pages: Vec<&[String]> = lines.chunks(LINES_PER_PAGE).collect();
    if pages.is_empty() {
        pages.push(&[]);
    }
    let font_id = 3 + pages.len() * 2;
    let mut objects = vec![
        "<< /Type /Catalog /Pages 2 0 R >>".to_owned(),
        format!(
            "<< /Type /Pages /Count {} /Kids [{}] >>",
            pages.len(),
            (0..pages.len())
                .map(|index| format!("{} 0 R", 3 + index * 2))
                .collect::<Vec<_>>()
                .join(" ")
        ),
    ];
    for (index, page) in pages.iter().enumerate() {
        let content_id = 4 + index * 2;
        objects.push(format!(
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 842] \
             /Resources << /Font << /F1 {font_id} 0 R >> >> /Contents {content_id} 0 R >>"
        ));
        let content = format!(
            "BT /F1 9 Tf 36 806 Td 13 TL {} ET",
            page.iter()
                .map(|line| {
                    format!(
                        "({}) Tj T*",
                        line.replace('\\', "\\\\")
                            .replace('(', "\\(")
                            .replace(')', "\\)")
                    )
                })
                .collect::<Vec<_>>()
                .join(" ")
        );
        objects.push(format!(
            "<< /Length {} >>\nstream\n{content}\nendstream",
            content.chars().count()
        ));
    }
    objects.push(
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"
            .to_owned(),
    );
    let mut output: Vec<u8> = Vec::new();
    let write = |output: &mut Vec<u8>, text: &str| {
        // Latin-1: every character left is below U+0100.
        output.extend(
            text.chars()
                .map(|character| u8::try_from(u32::from(character)).unwrap_or(b'?')),
        );
    };
    write(&mut output, "%PDF-1.4\n");
    let mut offsets = Vec::new();
    for (index, object) in objects.iter().enumerate() {
        offsets.push(output.len());
        write(
            &mut output,
            &format!("{} 0 obj\n{object}\nendobj\n", index + 1),
        );
    }
    let xref = output.len();
    write(&mut output, &format!("xref\n0 {}\n", objects.len() + 1));
    write(&mut output, "0000000000 65535 f \n");
    for offset in offsets {
        write(&mut output, &format!("{offset:010} 00000 n \n"));
    }
    write(
        &mut output,
        &format!(
            "trailer\n<< /Size {} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF",
            objects.len() + 1
        ),
    );
    output
}

/// `DataExportRenderer.Format`: a cell as the culture writes it.
fn format_cell(cell: &Cell, column: &Column, culture: &Culture) -> String {
    match cell {
        Cell::Null => String::new(),
        Cell::Uuid(text) | Cell::Text(text) => text.clone(),
        Cell::Integer(value) => value.to_string(),
        Cell::Decimal(value) => number(*value, culture),
        Cell::Boolean(flag) => if *flag { "True" } else { "False" }.to_owned(),
        Cell::Date(on) => (culture.date)(*on),
        Cell::Timestamp(_, at) => format!(
            "{} {}",
            (culture.date)(at.date_naive()),
            (culture.time)(*at)
        ),
        Cell::Enumeration(value) => column
            .names
            .iter()
            .find(|(number, _)| number == value)
            .map(|(_, name)| (*name).to_owned())
            .unwrap_or_default(),
    }
}

/// `0.############################` in the culture: no grouping, its decimal separator.
fn number(value: Decimal, culture: &Culture) -> String {
    value
        .normalize()
        .to_string()
        .replace('.', &culture.decimal_separator.to_string())
}

/// `NeutralizeFormula`.
fn neutralize(value: &str) -> String {
    if value.starts_with(FORMULA_TRIGGERS) {
        format!("'{value}")
    } else {
        value.to_owned()
    }
}

fn column_letters(index: usize) -> String {
    let mut letters = String::new();
    let mut number = index + 1;
    while number > 0 {
        let remainder = (number - 1) % 26;
        letters.insert(0, char::from(b'A' + u8::try_from(remainder).unwrap_or(0)));
        number = (number - 1) / 26;
    }
    letters
}

fn xml_escape(text: &str) -> String {
    text.chars()
        .filter(|character| {
            matches!(character, '\t' | '\n' | '\r') || u32::from(*character) >= 0x20
        })
        .map(|character| match character {
            '&' => "&amp;".to_owned(),
            '<' => "&lt;".to_owned(),
            '>' => "&gt;".to_owned(),
            '"' => "&quot;".to_owned(),
            other => other.to_string(),
        })
        .collect()
}

/// `StringComparer.OrdinalIgnoreCase`.
fn ignoring_case(left: &str, right: &str) -> std::cmp::Ordering {
    left.chars()
        .flat_map(char::to_uppercase)
        .cmp(right.chars().flat_map(char::to_uppercase))
}

fn field<'a>(body: &'a Value, name: &str) -> Option<&'a Value> {
    let object = body.as_object()?;
    object.get(name).or_else(|| {
        object
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(name))
            .map(|(_, value)| value)
    })
}

fn refused(errors: Vec<String>) -> (c_int, String) {
    (
        FORTUNA_STATUS_BAD_REQUEST,
        serialize(&DataOutput::<Value>::failures(errors)),
    )
}

#[cfg(test)]
mod tests {
    use std::collections::HashMap;
    use std::io::{Cursor, Read};

    use chrono::{NaiveDate, TimeZone, Utc};
    use rust_decimal::Decimal;
    use serde_json::json;
    use zip::ZipArchive;

    use super::{
        Cell, Column, ExportTotal, Snapshot, Total, column_letters, csv, culture, number,
        simple_pdf, totals, xlsx,
    };
    use crate::table::Group;

    fn column(name: &'static str, kind: i64, total: Total) -> Column {
        Column {
            name,
            kind,
            total,
            names: &[(1, "Expense"), (2, "Income")],
        }
    }

    fn group(column: &'static str, currency: Option<&str>, day: u32, value: i64) -> Group {
        Group {
            column,
            currency: currency.map(str::to_owned),
            date: currency.map(|_| NaiveDate::from_ymd_opt(2026, 1, day).unwrap()),
            value: Decimal::new(value, 3),
        }
    }

    #[test]
    fn given_a_culture_when_formatting_then_numbers_dates_and_times_follow_it() {
        let brazil = culture("PT-br").unwrap();
        let states = culture("en-US").unwrap();
        let at = Utc.with_ymd_and_hms(2026, 1, 5, 17, 4, 9).unwrap();
        assert_eq!("-1234,5", number(Decimal::new(-12_3450, 2), brazil));
        assert_eq!("0.25", number(Decimal::new(25, 2), states));
        assert_eq!(
            "05/01/2026",
            (brazil.date)(NaiveDate::from_ymd_opt(2026, 1, 5).unwrap())
        );
        assert_eq!("17:04:09", (brazil.time)(at));
        assert_eq!("5:04:09\u{202F}PM", (states.time)(at));
        assert_eq!("1/5/2026", (states.date)(at.date_naive()));
        let morning = Utc.with_ymd_and_hms(2026, 1, 5, 9, 4, 9).unwrap();
        let spain = culture("es-ES").unwrap();
        assert_eq!(
            ("5/1/2026".to_owned(), "9:04:09".to_owned()),
            ((spain.date)(morning.date_naive()), (spain.time)(morning))
        );
        assert_eq!(
            "05.01.2026",
            (culture("de-DE").unwrap().date)(morning.date_naive())
        );
        assert_eq!(";", culture("fr-FR").unwrap().list_separator);
        assert!(culture("xx-YY").is_none());
        assert_eq!(
            vec!["A", "Z", "AA", "AZ", "BA"],
            [0, 25, 26, 51, 52].map(column_letters).to_vec()
        );
    }

    #[test]
    fn given_cells_of_every_kind_when_rendered_then_csv_and_workbook_write_them_as_text() {
        let at = Utc.with_ymd_and_hms(2026, 3, 1, 9, 5, 0).unwrap();
        let snapshot = Snapshot {
            record_set: "transactions",
            columns: vec![
                column("note", 2, Total::None),
                column("flag", 5, Total::None),
                column("at", 7, Total::None),
                column("direction", 8, Total::None),
                column("count", 3, Total::Plain),
            ],
            rows: vec![HashMap::from([
                ("note", Cell::Text("-1 & <b>\"x\"\n".to_owned())),
                ("flag", Cell::Boolean(true)),
                ("at", Cell::Timestamp(at.to_rfc3339(), at)),
                ("direction", Cell::Enumeration(2)),
                ("count", Cell::Integer(3)),
            ])],
            groups: Vec::new(),
        };
        let brazil = culture("pt-BR").unwrap();
        assert_eq!(
            "note;flag;at;direction;count\n\"'-1 & <b>\"\"x\"\"\n\";True;01/03/2026 09:05:00;Income;3\n",
            String::from_utf8(csv(&snapshot, &[], brazil)[3..].to_vec()).unwrap()
        );
        let mut workbook =
            ZipArchive::new(Cursor::new(xlsx(&snapshot, &[], brazil).unwrap())).unwrap();
        let mut sheet = String::new();
        workbook
            .by_name("xl/worksheets/sheet1.xml")
            .unwrap()
            .read_to_string(&mut sheet)
            .unwrap();
        assert!(sheet.contains("<c r=\"A2\" t=\"inlineStr\"><is><t>-1 &amp; &lt;b&gt;&quot;x&quot;\n</t></is></c><c r=\"B2\" t=\"inlineStr\"><is><t>True</t>"), "{sheet}");
        assert!(sheet.contains("<t>01/03/2026 09:05:00</t>") && sheet.contains("<t>Income</t>"));
        assert!(!sheet.contains("<row r=\"3\""), "{sheet}");
    }

    #[test]
    fn given_long_odd_text_when_written_as_pdf_then_it_is_escaped_cut_and_paged() {
        let mut lines = vec![format!("(a\\b) ação ✓ {}", "x".repeat(200))];
        lines.extend((2..=56).map(|line| format!("line {line}")));
        let pdf = simple_pdf(&lines);
        let text: String = pdf.iter().map(|byte| char::from(*byte)).collect();
        let first = format!("(\\(a\\\\b\\) ação ? {}) Tj T*", "x".repeat(115 - 13));
        assert!(text.contains(&first), "{}", &text[..600]);
        assert!(text.contains("<< /Type /Pages /Count 2 /Kids [3 0 R 5 0 R] >>"));
        assert!(text.contains("(line 55) Tj T* ET"));
        assert!(text.contains("BT /F1 9 Tf 36 806 Td 13 TL (line 56) Tj T* ET"));
        assert!(text.contains("/Font << /F1 7 0 R >>"));
        // The first page's /Length counts bytes, its accented letters one byte each.
        let at = |needle: &[u8]| {
            pdf.windows(needle.len())
                .position(|window| window == needle)
                .unwrap()
        };
        let declared = at(b"/Length ") + 8;
        let length: usize = String::from_utf8_lossy(&pdf[declared..declared + 6])
            .split(' ')
            .next()
            .unwrap()
            .parse()
            .unwrap();
        let start = at(b">>\nstream\n") + 10;
        assert_eq!(b"\nendstream", &pdf[start + length..start + length + 10]);
        assert!(simple_pdf(&[]).starts_with(b"%PDF-1.4\n1 0 obj"));
        assert!(String::from_utf8_lossy(&simple_pdf(&[])).contains("/Count 1 /Kids [3 0 R]"));
    }

    #[test]
    fn given_total_groups_when_totalled_then_currencies_merge_sort_convert_and_round() {
        let snapshot = Snapshot {
            record_set: "transactions",
            columns: vec![
                column("count", 3, Total::Plain),
                column("amount", 4, Total::Money(Some("occurredOn"))),
            ],
            rows: Vec::new(),
            groups: vec![
                group("count", None, 0, 2000),
                group("amount", Some("USD"), 2, 333),
                group("amount", Some("BRL"), 3, 1000),
                group("amount", Some("USD"), 4, 1),
            ],
        };
        let shown = |totals: Vec<ExportTotal>| -> Vec<(String, Option<String>, Option<String>)> {
            totals
                .into_iter()
                .map(|total| {
                    (
                        total.column.to_owned(),
                        total.currency,
                        total.value.map(|value| value.normalize().to_string()),
                    )
                })
                .collect()
        };
        assert_eq!(
            vec![
                (
                    "amount".to_owned(),
                    Some("BRL".to_owned()),
                    Some("1".to_owned())
                ),
                (
                    "amount".to_owned(),
                    Some("USD".to_owned()),
                    Some("0.334".to_owned())
                ),
                ("count".to_owned(), None, Some("2".to_owned())),
            ],
            shown(totals(&snapshot, None, &[]))
        );
        let rates = [
            json!({"baseCurrencyCode": "USD", "quoteCurrencyCode": "BRL", "rateDate": "2026-01-01", "rate": 5, "source": 1}),
            json!({"baseCurrencyCode": "USD", "quoteCurrencyCode": "BRL", "rateDate": "2026-01-03", "rate": 7, "source": 1}),
        ];
        // 0.333 × 5 + 1 + 0.001 × 7 = 2.672, rounded to BRL's two digits.
        assert_eq!(
            vec![
                ("count".to_owned(), None, Some("2".to_owned())),
                (
                    "amount".to_owned(),
                    Some("BRL".to_owned()),
                    Some("2.67".to_owned())
                ),
            ],
            shown(totals(&snapshot, Some("BRL"), &rates))
        );
        // Half a cent rounds away from zero.
        let half = Snapshot {
            groups: vec![
                group("amount", Some("BRL"), 3, 5),
                group("amount", Some("BRL"), 4, 0),
            ],
            ..snapshot
        };
        let half = Snapshot {
            groups: vec![Group {
                value: Decimal::new(125, 3),
                ..group("amount", Some("BRL"), 3, 0)
            }],
            ..half
        };
        assert_eq!(
            Some("0.13".to_owned()),
            shown(totals(&half, Some("BRL"), &rates))[0].2
        );
        // Without a rate the column total is empty.
        assert_eq!(
            None,
            shown(totals(
                &Snapshot {
                    groups: vec![group("amount", Some("EUR"), 3, 1)],
                    ..half
                },
                Some("BRL"),
                &rates
            ))[0]
                .2
        );
    }
}
