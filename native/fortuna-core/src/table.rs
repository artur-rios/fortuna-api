//! Records as a table (UC-67), ported from the HTTP host's `QueryRecordsAsTableQueryValidator`,
//! `QueryRecordsAsTableQueryHandler` and `EfTableReportReader`: the same record sets, columns,
//! filter operators, default orders, totals, messages and statuses (#200).
//!
//! Text sorts compare case-insensitively, then ordinally, where PostgreSQL applies its collation.

use std::cmp::Ordering;
use std::collections::{BTreeMap, HashMap};
use std::ffi::c_int;
use std::str::FromStr;

use chrono::{DateTime, NaiveDate, NaiveDateTime, Utc};
use rust_decimal::Decimal;
use serde_json::{Map, Value, json};
use uuid::Uuid;

use super::operation::{
    OperationRequest, OperationSpec, decimal_number, failure, project_payload, request_body,
    success, value_decimal,
};
use super::persistence::{RecordTransaction, StoreError};
use super::projection::{Converter, display_currency, push_display_error};
use super::statement;
use super::{
    Core, DataOutput, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_OK,
    INTERNAL_ERROR, serialize,
};

const RETRIEVED: &str = "The table was retrieved successfully.";
const RECORD_SET_REQUIRED: &str = "RecordSet is required.";
const COLUMNS_REQUIRED: &str = "At least one column is required.";
const COLUMNS_MUST_BE_UNIQUE: &str = "Columns must not contain duplicates.";
const INVALID_PAGE_NUMBER: &str = "PageNumber must be at least 1.";
const INVALID_PAGE_SIZE: &str = "PageSize must be at least 1.";
const FILTER_FIELD_REQUIRED: &str = "Every filter field is required.";
const FILTER_OPERATOR_REQUIRED: &str = "Every filter operator is required.";
const FILTER_VALUE_REQUIRED: &str = "Every filter value is required.";
const SORT_FIELD_REQUIRED: &str = "Every sort field is required.";
const FILTERS_REQUIRED: &str = "Filters must be a list; send an empty list for none.";
const FILTER_REQUIRED: &str = "Every filter must be an object.";
const SORTS_REQUIRED: &str = "Sorts must be a list; send an empty list for none.";
const SORT_REQUIRED: &str = "Every sort must be an object.";
const DEFAULT_PAGE_SIZE: i64 = 100;
const MAXIMUM_PAGE_SIZE: i64 = 100;

/// `TableColumnType`.
const UUID: i64 = 1;
const TEXT: i64 = 2;
const INTEGER: i64 = 3;
const DECIMAL: i64 = 4;
const BOOLEAN: i64 = 5;
const DATE: i64 = 6;
const TIMESTAMP: i64 = 7;
const ENUMERATION: i64 = 8;

pub(crate) type Names = &'static [(i64, &'static str)];
const DIRECTIONS: Names = &[(1, "Expense"), (2, "Earning")];
const SOURCE_TYPES: Names = &[(1, "Manual"), (2, "Pluggy"), (3, "Excel"), (4, "Pdf")];
const ACCOUNT_TYPES: Names = &[(1, "Checking"), (2, "Savings"), (3, "Cash"), (4, "Other")];
const INVESTMENT_TYPES: Names = &[(1, "FixedIncome"), (2, "Equity"), (3, "Fund"), (4, "Other")];
const PERIOD_TYPES: Names = &[(1, "Monthly"), (2, "Quarterly"), (3, "Yearly")];
const STATEMENT_STATUSES: Names = &[(1, "Open"), (2, "Closed"), (3, "Settled")];
const MOVEMENT_TYPES: Names = &[
    (1, "Contribution"),
    (2, "Withdrawal"),
    (3, "Yield"),
    (4, "Fee"),
];
const FREQUENCIES: Names = &[
    (1, "Weekly"),
    (2, "Monthly"),
    (3, "Quarterly"),
    (4, "Yearly"),
];
const CONNECTION_STATUSES: Names = &[
    (1, "Active"),
    (2, "RequiresReauthentication"),
    (3, "Revoked"),
];
const JOB_STATUSES: Names = &[
    (1, "Pending"),
    (2, "Running"),
    (3, "Completed"),
    (4, "Failed"),
];

/// What a column's figures total to: nothing, a plain sum, or money converted per currency and
/// figure date (`None`: today).
#[derive(Clone, Copy, PartialEq)]
pub(crate) enum Total {
    None,
    Plain,
    Money(Option<&'static str>),
}

/// `ColumnDefinition`.
#[derive(Clone, Copy)]
pub(crate) struct Column {
    pub(crate) name: &'static str,
    pub(crate) kind: i64,
    pub(crate) total: Total,
    pub(crate) names: Names,
}

const fn column(name: &'static str, kind: i64) -> Column {
    Column {
        name,
        kind,
        total: Total::None,
        names: &[],
    }
}

const fn integer(name: &'static str) -> Column {
    Column {
        name,
        kind: INTEGER,
        total: Total::Plain,
        names: &[],
    }
}

const fn decimal(name: &'static str) -> Column {
    Column {
        name,
        kind: DECIMAL,
        total: Total::Plain,
        names: &[],
    }
}

const fn money(name: &'static str, figure_date: Option<&'static str>) -> Column {
    Column {
        name,
        kind: DECIMAL,
        total: Total::Money(figure_date),
        names: &[],
    }
}

const fn enumeration(name: &'static str, names: Names) -> Column {
    Column {
        name,
        kind: ENUMERATION,
        total: Total::None,
        names,
    }
}

/// `RecordSetDefinition`: its columns and its default order, before the id.
struct RecordSet {
    name: &'static str,
    columns: &'static [Column],
    default_order: &'static [(&'static str, bool)],
}

const CREATED_AT: Column = column("createdAt", TIMESTAMP);
const UPDATED_AT: Column = column("updatedAt", TIMESTAMP);

const RECORD_SETS: &[RecordSet] = &[
    RecordSet {
        name: "transactions",
        columns: &[
            column("id", UUID),
            column("accountId", UUID),
            column("accountName", TEXT),
            column("creditCardId", UUID),
            column("creditCardName", TEXT),
            column("categoryId", UUID),
            column("categoryName", TEXT),
            column("counterpartyId", UUID),
            column("counterpartyName", TEXT),
            enumeration("direction", DIRECTIONS),
            money("amount", Some("occurredOn")),
            column("currencyCode", TEXT),
            column("occurredOn", DATE),
            column("description", TEXT),
            column("attachmentNames", TEXT),
            enumeration("sourceType", SOURCE_TYPES),
            column("isReconciled", BOOLEAN),
            column("isManuallyCorrected", BOOLEAN),
            column("isLateArriving", BOOLEAN),
            column("isPossibleDuplicate", BOOLEAN),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("occurredOn", true)],
    },
    RecordSet {
        name: "accounts",
        columns: &[
            column("id", UUID),
            column("name", TEXT),
            column("institution", TEXT),
            enumeration("accountType", ACCOUNT_TYPES),
            column("currencyCode", TEXT),
            money("openingBalance", None),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("name", false)],
    },
    RecordSet {
        name: "creditCards",
        columns: &[
            column("id", UUID),
            column("name", TEXT),
            column("issuer", TEXT),
            column("currencyCode", TEXT),
            money("creditLimit", None),
            integer("closingDay"),
            integer("dueDay"),
            column("lastFourDigits", TEXT),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("name", false)],
    },
    RecordSet {
        name: "investments",
        columns: &[
            column("id", UUID),
            column("instrument", TEXT),
            column("institution", TEXT),
            enumeration("investmentType", INVESTMENT_TYPES),
            column("currencyCode", TEXT),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("instrument", false)],
    },
    RecordSet {
        name: "categories",
        columns: &[
            column("id", UUID),
            column("parentId", UUID),
            column("parentName", TEXT),
            column("name", TEXT),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("name", false)],
    },
    RecordSet {
        name: "tags",
        columns: &[
            column("id", UUID),
            column("name", TEXT),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("name", false)],
    },
    RecordSet {
        name: "counterparties",
        columns: &[
            column("id", UUID),
            column("name", TEXT),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("name", false)],
    },
    RecordSet {
        name: "budgets",
        columns: &[
            column("id", UUID),
            money("amount", Some("periodStart")),
            column("currencyCode", TEXT),
            enumeration("periodType", PERIOD_TYPES),
            column("periodStart", DATE),
            column("includeDescendants", BOOLEAN),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("periodStart", true)],
    },
    RecordSet {
        name: "goals",
        columns: &[
            column("id", UUID),
            column("name", TEXT),
            money("targetAmount", Some("targetDate")),
            column("currencyCode", TEXT),
            column("targetDate", DATE),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("targetDate", false)],
    },
    RecordSet {
        name: "creditCardStatements",
        columns: &[
            column("id", UUID),
            column("creditCardId", UUID),
            column("creditCardName", TEXT),
            column("currencyCode", TEXT),
            column("periodStart", DATE),
            column("periodEnd", DATE),
            column("closingDate", DATE),
            column("dueDate", DATE),
            money("previousBalance", Some("dueDate")),
            money("paymentsReceived", Some("dueDate")),
            money("purchaseTotal", Some("dueDate")),
            money("foreignTaxTotal", Some("dueDate")),
            money("otherEntries", Some("dueDate")),
            money("amountDue", Some("dueDate")),
            enumeration("status", STATEMENT_STATUSES),
            column("settlementTransactionId", UUID),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("periodStart", true)],
    },
    RecordSet {
        name: "investmentMovements",
        columns: &[
            column("id", UUID),
            column("investmentId", UUID),
            column("instrument", TEXT),
            enumeration("movementType", MOVEMENT_TYPES),
            money("amount", Some("occurredOn")),
            column("currencyCode", TEXT),
            column("occurredOn", DATE),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("occurredOn", true)],
    },
    RecordSet {
        name: "investmentValuations",
        columns: &[
            column("id", UUID),
            column("investmentId", UUID),
            column("instrument", TEXT),
            money("value", Some("valuedOn")),
            column("currencyCode", TEXT),
            column("valuedOn", DATE),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("valuedOn", true)],
    },
    RecordSet {
        name: "recurringTransactions",
        columns: &[
            column("id", UUID),
            column("accountId", UUID),
            column("accountName", TEXT),
            column("creditCardId", UUID),
            column("creditCardName", TEXT),
            column("categoryId", UUID),
            column("categoryName", TEXT),
            column("counterpartyId", UUID),
            column("counterpartyName", TEXT),
            enumeration("direction", DIRECTIONS),
            money("amount", Some("startsOn")),
            column("currencyCode", TEXT),
            enumeration("frequency", FREQUENCIES),
            column("startsOn", DATE),
            column("endsOn", DATE),
            column("lastMaterializedOn", DATE),
            column("description", TEXT),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("startsOn", false)],
    },
    RecordSet {
        name: "installmentPlans",
        columns: &[
            column("id", UUID),
            column("creditCardId", UUID),
            column("creditCardName", TEXT),
            money("totalAmount", Some("purchasedOn")),
            column("currencyCode", TEXT),
            integer("installmentCount"),
            column("purchasedOn", DATE),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("purchasedOn", true)],
    },
    RecordSet {
        name: "transfers",
        columns: &[
            column("id", UUID),
            column("outboundTransactionId", UUID),
            column("inboundTransactionId", UUID),
            column("inboundInvestmentMovementId", UUID),
            column("occurredOn", DATE),
            decimal("appliedRate"),
            column("rateDate", DATE),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("occurredOn", true)],
    },
    RecordSet {
        name: "attachments",
        columns: &[
            column("id", UUID),
            column("transactionId", UUID),
            column("fileName", TEXT),
            column("contentType", TEXT),
            integer("sizeInBytes"),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("createdAt", true)],
    },
    RecordSet {
        name: "connections",
        columns: &[
            column("id", UUID),
            enumeration("dataSourceType", SOURCE_TYPES),
            column("externalReference", TEXT),
            enumeration("status", CONNECTION_STATUSES),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("createdAt", true)],
    },
    RecordSet {
        name: "importJobs",
        columns: &[
            column("id", UUID),
            column("connectionId", UUID),
            enumeration("sourceType", SOURCE_TYPES),
            enumeration("status", JOB_STATUSES),
            column("periodStart", DATE),
            column("periodEnd", DATE),
            integer("importedCount"),
            integer("duplicateCount"),
            integer("rejectedCount"),
            column("failureReason", TEXT),
            CREATED_AT,
            UPDATED_AT,
        ],
        default_order: &[("createdAt", true)],
    },
];

/// A cell, as the reader selects it.
#[derive(Clone, Debug, PartialEq)]
pub(crate) enum Cell {
    Null,
    Uuid(String),
    Text(String),
    Integer(i64),
    Decimal(Decimal),
    Boolean(bool),
    Date(NaiveDate),
    Timestamp(String, DateTime<Utc>),
    Enumeration(i64),
}

pub(crate) type Row = HashMap<&'static str, Cell>;

/// `FilterOperator`.
#[derive(Clone, Copy, PartialEq)]
enum Operator {
    Equal,
    NotEqual,
    Greater,
    GreaterOrEqual,
    Less,
    LessOrEqual,
    Contains,
    StartsWith,
    EndsWith,
}

/// A table request, as `QueryRecordsAsTableQuery` binds it.
struct Query {
    record_set: String,
    columns: Vec<String>,
    filters: Vec<(String, String, String)>,
    sorts: Vec<(String, bool)>,
    page_number: i64,
    page_size: i64,
    display: Option<String>,
}

/// Answers `POST /api/reports/table`.
pub(crate) fn execute(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
    user_id: Uuid,
) -> (c_int, String) {
    let query = match bind(&request_body(request)) {
        Ok(query) => query,
        Err(errors) => return refused(errors),
    };
    let display = match display_currency(core, user_id, query.display.clone(), true) {
        Ok(display) => display,
        Err(refusal) => return refusal,
    };
    let answer = core
        .store
        .read(user_id, |records| report(records, &query, &display));
    match answer {
        Ok(Ok(data)) => success(
            FORTUNA_STATUS_OK,
            project_payload(operation.response_schema, &data),
            RETRIEVED,
        ),
        Ok(Err(error)) => refused(vec![error]),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// Binds the body and runs `QueryRecordsAsTableQueryValidator`, every failing rule in its order.
fn bind(body: &Value) -> Result<Query, Vec<String>> {
    let mut malformed = Vec::new();
    let mut invalid = |name: &str| malformed.push(format!("{name}: The request is invalid."));
    let text = |value: Option<&Value>| value.and_then(Value::as_str).map(str::to_owned);
    let record_set = match field(body, "recordSet") {
        None | Some(Value::Null) => None,
        Some(Value::String(name)) => Some(name.clone()),
        Some(_) => {
            invalid("RecordSet");
            None
        }
    };
    // `None`: the list was sent as null; absent, it is empty.
    let list = |name: &str, invalid: &mut dyn FnMut(&str)| -> Option<Vec<Value>> {
        match field(body, name) {
            None => Some(Vec::new()),
            Some(Value::Null) => None,
            Some(Value::Array(items)) => Some(items.clone()),
            Some(_) => {
                invalid(name);
                Some(Vec::new())
            }
        }
    };
    let columns = list("Columns", &mut invalid);
    let filters = list("Filters", &mut invalid);
    let sorts = list("Sorts", &mut invalid);
    let integer = |name: &str, default: i64, invalid: &mut dyn FnMut(&str)| match field(body, name)
    {
        None | Some(Value::Null) => default,
        Some(value) => value.as_i64().unwrap_or_else(|| {
            invalid(name);
            default
        }),
    };
    let page_number = integer("PageNumber", 1, &mut invalid);
    let page_size = integer("PageSize", DEFAULT_PAGE_SIZE, &mut invalid);
    let display = match field(body, "displayCurrencyCode") {
        None | Some(Value::Null) => None,
        Some(Value::String(code)) => Some(code.clone()),
        Some(_) => {
            invalid("DisplayCurrencyCode");
            None
        }
    };
    let columns: Option<Vec<Option<String>>> = columns.map(|columns| {
        columns
            .iter()
            .map(|item| match item {
                Value::Null => None,
                Value::String(name) => Some(name.clone()),
                _ => {
                    invalid("Columns");
                    None
                }
            })
            .collect()
    });
    if !malformed.is_empty() {
        return Err(malformed);
    }

    let mut errors = Vec::new();
    let blank = |value: &Option<String>| value.as_deref().is_none_or(|text| text.trim().is_empty());
    if blank(&record_set) {
        errors.push(RECORD_SET_REQUIRED.to_owned());
    }
    match &columns {
        None => errors.push(COLUMNS_REQUIRED.to_owned()),
        Some(columns) if columns.is_empty() => errors.push(COLUMNS_REQUIRED.to_owned()),
        Some(columns) => {
            let mut seen: Vec<Option<String>> = Vec::new();
            for name in columns {
                let key = name.as_ref().map(|name| name.trim().to_uppercase());
                if !seen.contains(&key) {
                    seen.push(key);
                }
            }
            if seen.len() != columns.len() {
                errors.push(COLUMNS_MUST_BE_UNIQUE.to_owned());
            }
        }
    }
    for name in columns.iter().flatten() {
        if blank(name) {
            errors.push(COLUMNS_REQUIRED.to_owned());
        }
    }
    if page_number < 1 {
        errors.push(INVALID_PAGE_NUMBER.to_owned());
    }
    if page_size < 1 {
        errors.push(INVALID_PAGE_SIZE.to_owned());
    }
    let mut bound_filters = Vec::new();
    match &filters {
        None => errors.push(FILTERS_REQUIRED.to_owned()),
        Some(filters) => {
            for filter in filters {
                if !filter.is_object() {
                    errors.push(FILTER_REQUIRED.to_owned());
                    continue;
                }
                let name = text(field(filter, "field")).unwrap_or_default();
                let operator = match field(filter, "operator") {
                    None => Some("eq".to_owned()),
                    other => text(other),
                };
                let value = match field(filter, "value") {
                    None => Some(String::new()),
                    other => text(other),
                };
                if name.trim().is_empty() {
                    errors.push(FILTER_FIELD_REQUIRED.to_owned());
                }
                if blank(&operator) {
                    errors.push(FILTER_OPERATOR_REQUIRED.to_owned());
                }
                if value.is_none() {
                    errors.push(FILTER_VALUE_REQUIRED.to_owned());
                }
                bound_filters.push((
                    name.trim().to_owned(),
                    operator.unwrap_or_default().trim().to_owned(),
                    value.unwrap_or_default(),
                ));
            }
        }
    }
    let mut bound_sorts = Vec::new();
    match &sorts {
        None => errors.push(SORTS_REQUIRED.to_owned()),
        Some(sorts) => {
            for sort in sorts {
                if !sort.is_object() {
                    errors.push(SORT_REQUIRED.to_owned());
                    continue;
                }
                let name = text(field(sort, "field")).unwrap_or_default();
                if name.trim().is_empty() {
                    errors.push(SORT_FIELD_REQUIRED.to_owned());
                }
                let descending = field(sort, "descending")
                    .and_then(Value::as_bool)
                    .unwrap_or(false);
                bound_sorts.push((name.trim().to_owned(), descending));
            }
        }
    }
    push_display_error(&mut errors, display.as_deref());
    if !errors.is_empty() {
        return Err(errors);
    }
    Ok(Query {
        record_set: record_set.unwrap_or_default().trim().to_owned(),
        columns: columns
            .unwrap_or_default()
            .into_iter()
            .map(|name| name.unwrap_or_default().trim().to_owned())
            .collect(),
        filters: bound_filters,
        sorts: bound_sorts,
        page_number,
        page_size: page_size.min(MAXIMUM_PAGE_SIZE),
        display,
    })
}

/// What `EfTableReportReader` reads: the matching rows in order, and the selected numeric
/// columns' sums per currency and figure date.
pub(crate) struct Snapshot {
    pub(crate) record_set: &'static str,
    pub(crate) columns: Vec<Column>,
    pub(crate) rows: Vec<Row>,
    pub(crate) groups: Vec<Group>,
}

/// `TableTotalGroupSnapshot`: a numeric column's sum for one currency and figure date; neither
/// for a plain figure.
pub(crate) struct Group {
    pub(crate) column: &'static str,
    pub(crate) currency: Option<String>,
    pub(crate) date: Option<NaiveDate>,
    pub(crate) value: Decimal,
}

/// `EfTableReportReader.ReadAsync`, every row: a refusal names what it does not support.
pub(crate) fn read(
    records: &RecordTransaction<'_>,
    record_set: &str,
    columns: &[String],
    filters: &[(String, String, String)],
    sorts: &[(String, bool)],
) -> Result<Result<Snapshot, String>, StoreError> {
    let Some(set) = RECORD_SETS
        .iter()
        .find(|set| set.name.eq_ignore_ascii_case(record_set))
    else {
        let mut names: Vec<&str> = RECORD_SETS.iter().map(|set| set.name).collect();
        names.sort_by(|left, right| ignoring_case(left, right));
        return Ok(Err(format!(
            "Record set '{record_set}' is not supported. Supported record sets: {}.",
            names.join(", ")
        )));
    };
    let find = |name: &str| {
        set.columns
            .iter()
            .find(|column| column.name.eq_ignore_ascii_case(name))
    };
    let mut selected = Vec::new();
    for name in columns {
        let Some(column) = find(name) else {
            return Ok(Err(format!(
                "Column '{name}' is not supported by record set '{record_set}'."
            )));
        };
        selected.push(*column);
    }
    let mut prepared = Vec::new();
    for (name, operator, value) in filters {
        let Some(column) = find(name) else {
            return Ok(Err(format!(
                "Filter field '{name}' is not supported by record set '{record_set}'."
            )));
        };
        let Some(normalized) =
            normalize_operator(operator).filter(|operator| supports(column.kind, *operator))
        else {
            return Ok(Err(format!(
                "Filter operator '{operator}' is not supported for field '{}'.",
                column.name
            )));
        };
        let Some(parsed) = parse(column, value) else {
            return Ok(Err(format!(
                "Filter value '{value}' is invalid for field '{}'.",
                column.name
            )));
        };
        prepared.push((column.name, normalized, parsed, value.to_lowercase()));
    }
    let mut order_by = Vec::new();
    for (name, descending) in sorts {
        let Some(column) = find(name) else {
            return Ok(Err(format!(
                "Sort field '{name}' is not supported by record set '{record_set}'."
            )));
        };
        order_by.push((column.name, *descending));
    }
    if order_by.is_empty() {
        order_by.extend(set.default_order.iter().copied());
    }
    order_by.push(("id", false));

    let mut rows: Vec<Row> = rows_of(set.name, records)?
        .into_iter()
        .filter(|row| {
            prepared.iter().all(|(name, operator, value, lowered)| {
                matches(
                    row.get(name).unwrap_or(&Cell::Null),
                    *operator,
                    value,
                    lowered,
                )
            })
        })
        .collect();
    rows.sort_by(|left, right| {
        order_by
            .iter()
            .fold(Ordering::Equal, |ordering, (name, descending)| {
                ordering.then_with(|| {
                    let ascending = order(
                        left.get(name).unwrap_or(&Cell::Null),
                        right.get(name).unwrap_or(&Cell::Null),
                    );
                    if *descending {
                        ascending.reverse()
                    } else {
                        ascending
                    }
                })
            })
    });

    // `ReadTotalsAsync`: no rows, no groups.
    let today = Utc::now().date_naive();
    let mut groups = Vec::new();
    for column in selected.iter().filter(|column| column.total != Total::None) {
        let figure = |row: &Row| match row.get(column.name) {
            Some(Cell::Decimal(value)) => *value,
            Some(Cell::Integer(value)) => Decimal::from(*value),
            _ => Decimal::ZERO,
        };
        let mut sums: BTreeMap<(Option<String>, Option<NaiveDate>), Decimal> = BTreeMap::new();
        for row in &rows {
            let key = match column.total {
                Total::Money(figure_date) => (
                    match row.get("currencyCode") {
                        Some(Cell::Text(code)) => Some(code.clone()),
                        _ => None,
                    },
                    Some(match figure_date.and_then(|name| row.get(name)) {
                        Some(Cell::Date(on)) => *on,
                        _ => today,
                    }),
                ),
                _ => (None, None),
            };
            *sums.entry(key).or_default() += figure(row);
        }
        groups.extend(sums.into_iter().map(|((currency, date), value)| Group {
            column: column.name,
            currency,
            date,
            value,
        }));
    }
    Ok(Ok(Snapshot {
        record_set: set.name,
        columns: selected,
        rows,
        groups,
    }))
}

/// `QueryRecordsAsTableQueryHandler`: one page of the rows, and the totals converted.
fn report(
    records: &RecordTransaction<'_>,
    query: &Query,
    display: &str,
) -> Result<Result<Value, String>, StoreError> {
    let snapshot = match read(
        records,
        &query.record_set,
        &query.columns,
        &query.filters,
        &query.sorts,
    )? {
        Ok(snapshot) => snapshot,
        Err(refusal) => return Ok(Err(refusal)),
    };
    let rates = records.records("exchange-rates", false)?;
    let mut converter = Converter::new(display, &rates);
    let today = Utc::now().date_naive();
    let mut totals = Vec::new();
    for column in &snapshot.columns {
        let groups: Vec<&Group> = snapshot
            .groups
            .iter()
            .filter(|group| group.column == column.name)
            .collect();
        if groups.is_empty() {
            continue;
        }
        // Counts and other non-monetary figures are neither converted nor rounded.
        if groups.iter().all(|group| group.currency.is_none()) {
            let sum: Decimal = groups.iter().map(|group| group.value).sum();
            totals.push(json!({
                "column": column.name,
                "currencyCode": null,
                "value": decimal_number(sum),
                "isFullyConverted": false,
                "conversions": groups.iter().map(|group| json!({
                    "sourceCurrencyCode": null,
                    "sourceValue": decimal_number(group.value),
                    "figureDate": group.date.map(|on| on.to_string()),
                    "convertedValue": decimal_number(group.value),
                    "appliedRate": null,
                    "rateDate": null,
                    "rateSource": null,
                    "unconvertedReason": null,
                })).collect::<Vec<_>>(),
            }));
            continue;
        }
        let mut values = Vec::new();
        let mut conversions = Vec::new();
        for group in groups {
            let currency = group.currency.clone().unwrap_or_else(|| display.to_owned());
            let on = group.date.unwrap_or(today);
            let conversion = converter.convert(&currency, group.value, on);
            values.push(conversion.value);
            conversions.push(json!({
                "sourceCurrencyCode": group.currency,
                "sourceValue": decimal_number(group.value),
                "figureDate": group.date.map(|on| on.to_string()),
                "convertedValue": converter.round_optional(conversion.value),
                "appliedRate": conversion.rate.map(|rate| rate["rate"].clone()),
                "rateDate": conversion.rate.map(|rate| rate["rateDate"].clone()),
                "rateSource": conversion.rate.map(|rate| rate["source"].clone()),
                "unconvertedReason": conversion.unconverted_reason(),
            }));
        }
        let total = converter.total(values);
        totals.push(json!({
            "column": column.name,
            "currencyCode": display,
            "value": total.map(decimal_number),
            "isFullyConverted": total.is_some(),
            "conversions": conversions,
        }));
    }

    let rows = &snapshot.rows;
    let selected = &snapshot.columns;

    let total_count = rows.len();
    let size = usize::try_from(query.page_size).unwrap_or(usize::MAX);
    let skip = usize::try_from((query.page_number - 1).saturating_mul(query.page_size))
        .unwrap_or(usize::MAX);
    let page: Vec<Value> = rows
        .iter()
        .skip(skip)
        .take(size)
        .map(|row| {
            Value::Object(
                selected
                    .iter()
                    .map(|column| {
                        (
                            column.name.to_owned(),
                            output(row.get(column.name).unwrap_or(&Cell::Null), column),
                        )
                    })
                    .collect::<Map<String, Value>>(),
            )
        })
        .collect();
    Ok(Ok(json!({
        "recordSet": snapshot.record_set,
        "columns": selected.iter().map(|column| json!({
            "name": column.name,
            "type": column.kind,
            "isNumeric": column.total != Total::None,
            "currencyColumn": matches!(column.total, Total::Money(_)).then_some("currencyCode"),
        })).collect::<Vec<_>>(),
        "rows": page,
        "totalCount": total_count,
        "pageNumber": query.page_number,
        "pageSize": query.page_size,
        "totals": totals,
        "missingRates": converter.missing_rates(),
    })))
}

/// Every live row of a record set, with all its columns.
fn rows_of(set: &str, records: &RecordTransaction<'_>) -> Result<Vec<Row>, StoreError> {
    let all = |resource: &str| -> Result<HashMap<String, Value>, StoreError> {
        Ok(records
            .records(resource, true)?
            .into_iter()
            .filter_map(|record| Some((key_text(&record["id"])?, record)))
            .collect())
    };
    let live = |resource: &str| records.records(resource, false);
    let linked = |set: &HashMap<String, Value>, record: &Value, field: &str| -> Option<Value> {
        set.get(&key_text(&record[field])?).cloned()
    };
    let name_of = |record: Option<&Value>, field: &str| {
        record.map_or(Cell::Null, |record| text(record, field))
    };
    let mut rows = Vec::new();
    match set {
        "transactions" => {
            let accounts = all("accounts")?;
            let cards = all("credit-cards")?;
            let categories = all("categories")?;
            let counterparties = all("counterparties")?;
            let mut attachments: HashMap<String, Vec<String>> = HashMap::new();
            for attachment in live("attachments")? {
                if let (Some(transaction), Some(name)) = (
                    key_text(&attachment["transactionId"]),
                    attachment["fileName"].as_str(),
                ) {
                    attachments
                        .entry(transaction)
                        .or_default()
                        .push(name.to_owned());
                }
            }
            for transaction in live("transactions")? {
                let account = linked(&accounts, &transaction, "financialAccountId");
                let card = linked(&cards, &transaction, "creditCardId");
                let category = linked(&categories, &transaction, "categoryId");
                let counterparty = linked(&counterparties, &transaction, "counterpartyId");
                let hidden = |record: &Option<Value>| record.as_ref().is_some_and(is_deleted);
                if category.as_ref().is_none_or(is_deleted) || hidden(&account) || hidden(&card) {
                    continue;
                }
                let currency = currency_of(&transaction, &[account.as_ref(), card.as_ref()]);
                let names = key_text(&transaction["id"])
                    .and_then(|id| attachments.get(&id).cloned())
                    .map_or(Cell::Null, |mut names| {
                        names.sort();
                        Cell::Text(names.join(", "))
                    });
                rows.push(Row::from([
                    ("id", uuid_cell(&transaction["id"])),
                    (
                        "accountId",
                        account
                            .as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("accountName", name_of(account.as_ref(), "name")),
                    (
                        "creditCardId",
                        card.as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("creditCardName", name_of(card.as_ref(), "name")),
                    (
                        "categoryId",
                        category
                            .as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("categoryName", name_of(category.as_ref(), "name")),
                    (
                        "counterpartyId",
                        counterparty
                            .as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("counterpartyName", name_of(counterparty.as_ref(), "name")),
                    (
                        "direction",
                        enum_cell(&transaction["direction"], DIRECTIONS, None),
                    ),
                    ("amount", decimal_cell(&transaction["amount"])),
                    ("currencyCode", currency),
                    ("occurredOn", date_cell(&transaction["occurredOn"])),
                    ("description", text(&transaction, "description")),
                    ("attachmentNames", names),
                    (
                        "sourceType",
                        enum_cell(&transaction["sourceType"], SOURCE_TYPES, Some(1)),
                    ),
                    ("isReconciled", flag(&transaction, "isReconciled")),
                    (
                        "isManuallyCorrected",
                        flag(&transaction, "isManuallyCorrected"),
                    ),
                    ("isLateArriving", flag(&transaction, "isLateArriving")),
                    (
                        "isPossibleDuplicate",
                        flag(&transaction, "isPossibleDuplicate"),
                    ),
                    ("createdAt", timestamp_cell(&transaction["createdAt"])),
                    ("updatedAt", timestamp_cell(&transaction["updatedAt"])),
                ]));
            }
        }
        "creditCardStatements" => {
            let cards = all("credit-cards")?;
            for statement in live(statement::STATEMENTS)? {
                let Some(card) =
                    linked(&cards, &statement, "creditCardId").filter(|card| !is_deleted(card))
                else {
                    continue;
                };
                let (purchase_total, amount_due) = statement::figures(records, &statement)?;
                let mut row = base_row(&statement);
                row.extend([
                    ("creditCardId", uuid_cell(&card["id"])),
                    ("creditCardName", text(&card, "name")),
                    ("currencyCode", currency_of(&card, &[])),
                    ("periodStart", date_cell(&statement["periodStart"])),
                    ("periodEnd", date_cell(&statement["periodEnd"])),
                    ("closingDate", date_cell(&statement["closingDate"])),
                    ("dueDate", date_cell(&statement["dueDate"])),
                    (
                        "previousBalance",
                        amount_or_zero(&statement["previousBalance"]),
                    ),
                    (
                        "paymentsReceived",
                        amount_or_zero(&statement["paymentsReceived"]),
                    ),
                    ("purchaseTotal", Cell::Decimal(purchase_total)),
                    (
                        "foreignTaxTotal",
                        amount_or_zero(&statement["foreignTaxTotal"]),
                    ),
                    ("otherEntries", amount_or_zero(&statement["otherEntries"])),
                    ("amountDue", Cell::Decimal(amount_due)),
                    (
                        "status",
                        enum_cell(&statement["status"], STATEMENT_STATUSES, None),
                    ),
                    (
                        "settlementTransactionId",
                        uuid_cell(&statement["settlementTransactionId"]),
                    ),
                ]);
                rows.push(row);
            }
        }
        "investmentMovements" | "investmentValuations" => {
            let investments = all("investments")?;
            let movements = set == "investmentMovements";
            let resource = if movements {
                "investment-movements"
            } else {
                "investment-valuations"
            };
            for record in live(resource)? {
                let Some(investment) = linked(&investments, &record, "investmentId")
                    .filter(|investment| !is_deleted(investment))
                else {
                    continue;
                };
                let mut row = base_row(&record);
                row.extend([
                    ("investmentId", uuid_cell(&investment["id"])),
                    ("instrument", text(&investment, "instrument")),
                    ("currencyCode", currency_of(&investment, &[])),
                ]);
                if movements {
                    row.extend([
                        (
                            "movementType",
                            enum_cell(&record["movementType"], MOVEMENT_TYPES, None),
                        ),
                        ("amount", decimal_cell(&record["amount"])),
                        ("occurredOn", date_cell(&record["occurredOn"])),
                    ]);
                } else {
                    row.extend([
                        ("value", decimal_cell(&record["value"])),
                        ("valuedOn", date_cell(&record["valuedOn"])),
                    ]);
                }
                rows.push(row);
            }
        }
        "recurringTransactions" => {
            let accounts = all("accounts")?;
            let cards = all("credit-cards")?;
            let categories = all("categories")?;
            let counterparties = all("counterparties")?;
            for rule in live("recurring-transactions")? {
                let account = linked(&accounts, &rule, "financialAccountId");
                let card = linked(&cards, &rule, "creditCardId");
                let category = linked(&categories, &rule, "categoryId");
                let counterparty = linked(&counterparties, &rule, "counterpartyId");
                let mut row = base_row(&rule);
                row.extend([
                    (
                        "accountId",
                        account
                            .as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("accountName", name_of(account.as_ref(), "name")),
                    (
                        "creditCardId",
                        card.as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("creditCardName", name_of(card.as_ref(), "name")),
                    (
                        "categoryId",
                        category
                            .as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("categoryName", name_of(category.as_ref(), "name")),
                    (
                        "counterpartyId",
                        counterparty
                            .as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("counterpartyName", name_of(counterparty.as_ref(), "name")),
                    ("direction", enum_cell(&rule["direction"], DIRECTIONS, None)),
                    ("amount", decimal_cell(&rule["amount"])),
                    (
                        "currencyCode",
                        currency_of(&rule, &[account.as_ref(), card.as_ref()]),
                    ),
                    (
                        "frequency",
                        enum_cell(&rule["frequency"], FREQUENCIES, None),
                    ),
                    ("startsOn", date_cell(&rule["startsOn"])),
                    ("endsOn", date_cell(&rule["endsOn"])),
                    ("lastMaterializedOn", date_cell(&rule["lastMaterializedOn"])),
                    ("description", text(&rule, "description")),
                ]);
                rows.push(row);
            }
        }
        "installmentPlans" => {
            let cards = all("credit-cards")?;
            for plan in live("installment-plans")? {
                let Some(card) =
                    linked(&cards, &plan, "creditCardId").filter(|card| !is_deleted(card))
                else {
                    continue;
                };
                let mut row = base_row(&plan);
                row.extend([
                    ("creditCardId", uuid_cell(&card["id"])),
                    ("creditCardName", text(&card, "name")),
                    ("totalAmount", decimal_cell(&plan["totalAmount"])),
                    ("currencyCode", currency_of(&card, &[])),
                    ("installmentCount", integer_cell(&plan["installmentCount"])),
                    ("purchasedOn", date_cell(&plan["purchasedOn"])),
                ]);
                rows.push(row);
            }
        }
        "transfers" => {
            let transactions = all("transactions")?;
            for transfer in live("transfers")? {
                let Some(outbound) = linked(&transactions, &transfer, "outboundTransactionId")
                    .filter(|outbound| !is_deleted(outbound))
                else {
                    continue;
                };
                let mut row = base_row(&transfer);
                row.extend([
                    ("outboundTransactionId", uuid_cell(&outbound["id"])),
                    (
                        "inboundTransactionId",
                        uuid_cell(&transfer["inboundTransactionId"]),
                    ),
                    (
                        "inboundInvestmentMovementId",
                        uuid_cell(&transfer["inboundInvestmentMovementId"]),
                    ),
                    ("occurredOn", date_cell(&outbound["occurredOn"])),
                    ("appliedRate", decimal_cell(&transfer["appliedRate"])),
                    ("rateDate", date_cell(&transfer["rateDate"])),
                ]);
                rows.push(row);
            }
        }
        "attachments" => {
            let transactions = all("transactions")?;
            for attachment in live("attachments")? {
                let Some(transaction) = linked(&transactions, &attachment, "transactionId")
                    .filter(|transaction| !is_deleted(transaction))
                else {
                    continue;
                };
                let mut row = base_row(&attachment);
                row.extend([
                    ("transactionId", uuid_cell(&transaction["id"])),
                    ("fileName", text(&attachment, "fileName")),
                    ("contentType", text(&attachment, "contentType")),
                    ("sizeInBytes", integer_cell(&attachment["sizeInBytes"])),
                ]);
                rows.push(row);
            }
        }
        "categories" => {
            let categories = all("categories")?;
            for category in live("categories")? {
                let parent = linked(&categories, &category, "parentId");
                let mut row = base_row(&category);
                row.extend([
                    (
                        "parentId",
                        parent
                            .as_ref()
                            .map_or(Cell::Null, |record| uuid_cell(&record["id"])),
                    ),
                    ("parentName", name_of(parent.as_ref(), "name")),
                    ("name", text(&category, "name")),
                ]);
                rows.push(row);
            }
        }
        "connections" | "importJobs" => {
            let connections = all("connections")?;
            let jobs = set == "importJobs";
            for record in records.records(if jobs { "import-jobs" } else { "connections" }, true)? {
                let mut row = base_row(&record);
                if jobs {
                    row.extend([
                        (
                            "connectionId",
                            linked(&connections, &record, "connectionId")
                                .map_or(Cell::Null, |connection| uuid_cell(&connection["id"])),
                        ),
                        (
                            "sourceType",
                            enum_cell(&record["sourceType"], SOURCE_TYPES, None),
                        ),
                        ("status", enum_cell(&record["status"], JOB_STATUSES, None)),
                        ("periodStart", date_cell(&record["periodStart"])),
                        ("periodEnd", date_cell(&record["periodEnd"])),
                        ("importedCount", integer_cell(&record["importedCount"])),
                        ("duplicateCount", integer_cell(&record["duplicateCount"])),
                        ("rejectedCount", integer_cell(&record["rejectedCount"])),
                        ("failureReason", text(&record, "failureReason")),
                    ]);
                } else {
                    row.extend([
                        (
                            "dataSourceType",
                            enum_cell(&record["dataSourceType"], SOURCE_TYPES, None),
                        ),
                        ("externalReference", text(&record, "externalReference")),
                        (
                            "status",
                            enum_cell(&record["status"], CONNECTION_STATUSES, None),
                        ),
                    ]);
                }
                rows.push(row);
            }
        }
        // Accounts, cards, investments, tags, counterparties, budgets and goals: their own fields.
        _ => {
            let (resource, fields): (&str, &[(&'static str, i64, Names)]) = match set {
                "accounts" => (
                    "accounts",
                    &[
                        ("name", TEXT, &[]),
                        ("institution", TEXT, &[]),
                        ("accountType", ENUMERATION, ACCOUNT_TYPES),
                        ("openingBalance", DECIMAL, &[]),
                    ],
                ),
                "creditCards" => (
                    "credit-cards",
                    &[
                        ("name", TEXT, &[]),
                        ("issuer", TEXT, &[]),
                        ("creditLimit", DECIMAL, &[]),
                        ("closingDay", INTEGER, &[]),
                        ("dueDay", INTEGER, &[]),
                        ("lastFourDigits", TEXT, &[]),
                    ],
                ),
                "investments" => (
                    "investments",
                    &[
                        ("instrument", TEXT, &[]),
                        ("institution", TEXT, &[]),
                        ("investmentType", ENUMERATION, INVESTMENT_TYPES),
                    ],
                ),
                "tags" => ("tags", &[("name", TEXT, &[])]),
                "counterparties" => ("counterparties", &[("name", TEXT, &[])]),
                "budgets" => (
                    "budgets",
                    &[
                        ("amount", DECIMAL, &[]),
                        ("periodType", ENUMERATION, PERIOD_TYPES),
                        ("periodStart", DATE, &[]),
                        ("includeDescendants", BOOLEAN, &[]),
                    ],
                ),
                "goals" => (
                    "goals",
                    &[
                        ("name", TEXT, &[]),
                        ("targetAmount", DECIMAL, &[]),
                        ("targetDate", DATE, &[]),
                    ],
                ),
                _ => return Ok(rows),
            };
            for record in live(resource)? {
                let mut row = base_row(&record);
                if !matches!(set, "tags" | "counterparties") {
                    row.insert("currencyCode", currency_of(&record, &[]));
                }
                for (name, kind, names) in fields {
                    let value = &record[*name];
                    row.insert(
                        name,
                        match *kind {
                            DECIMAL => decimal_cell(value),
                            INTEGER => integer_cell(value),
                            DATE => date_cell(value),
                            BOOLEAN => flag(&record, name),
                            ENUMERATION => enum_cell(value, names, None),
                            _ => text(&record, name),
                        },
                    );
                }
                rows.push(row);
            }
        }
    }
    Ok(rows)
}

fn base_row(record: &Value) -> Row {
    Row::from([
        ("id", uuid_cell(&record["id"])),
        ("createdAt", timestamp_cell(&record["createdAt"])),
        ("updatedAt", timestamp_cell(&record["updatedAt"])),
    ])
}

/// A cell as the HTTP host serializes it: decimals as exact text, enumerations by name.
fn output(cell: &Cell, column: &Column) -> Value {
    match cell {
        Cell::Null => Value::Null,
        Cell::Uuid(text) | Cell::Text(text) | Cell::Timestamp(text, _) => {
            Value::String(text.clone())
        }
        Cell::Integer(value) => Value::from(*value),
        Cell::Decimal(value) => Value::String(value.normalize().to_string()),
        Cell::Boolean(flag) => Value::Bool(*flag),
        Cell::Date(on) => Value::String(on.to_string()),
        Cell::Enumeration(value) => column
            .names
            .iter()
            .find(|(number, _)| number == value)
            .map_or(Value::Null, |(_, name)| Value::String((*name).to_owned())),
    }
}

/// `NormalizeOperator`.
fn normalize_operator(value: &str) -> Option<Operator> {
    Some(match value.trim().to_lowercase().as_str() {
        "eq" | "equals" => Operator::Equal,
        "ne" | "notequals" => Operator::NotEqual,
        "gt" => Operator::Greater,
        "gte" => Operator::GreaterOrEqual,
        "lt" => Operator::Less,
        "lte" => Operator::LessOrEqual,
        "contains" => Operator::Contains,
        "startswith" => Operator::StartsWith,
        "endswith" => Operator::EndsWith,
        _ => return None,
    })
}

/// `Supports`.
fn supports(kind: i64, operator: Operator) -> bool {
    let equality = matches!(operator, Operator::Equal | Operator::NotEqual);
    match kind {
        TEXT => !matches!(
            operator,
            Operator::Greater | Operator::GreaterOrEqual | Operator::Less | Operator::LessOrEqual
        ),
        UUID | BOOLEAN | ENUMERATION => equality,
        _ => !matches!(
            operator,
            Operator::Contains | Operator::StartsWith | Operator::EndsWith
        ),
    }
}

/// `TryParse`: the filter value in the column's type.
fn parse(column: &Column, value: &str) -> Option<Cell> {
    let trimmed = value.trim();
    Some(match column.kind {
        TEXT => Cell::Text(value.to_owned()),
        UUID => Cell::Uuid(Uuid::from_str(trimmed).ok()?.to_string()),
        INTEGER => Cell::Integer(trimmed.parse().ok()?),
        DECIMAL => Cell::Decimal(Decimal::from_str(&trimmed.replace(',', "")).ok()?),
        BOOLEAN => Cell::Boolean(match trimmed.to_ascii_lowercase().as_str() {
            "true" => true,
            "false" => false,
            _ => return None,
        }),
        DATE => Cell::Date(NaiveDate::parse_from_str(value, "%Y-%m-%d").ok()?),
        TIMESTAMP => {
            let at = DateTime::parse_from_rfc3339(trimmed)
                .map(|at| at.with_timezone(&Utc))
                .ok()
                .or_else(|| {
                    ["%Y-%m-%dT%H:%M:%S%.f", "%Y-%m-%d %H:%M:%S%.f"]
                        .iter()
                        .find_map(|format| NaiveDateTime::parse_from_str(trimmed, format).ok())
                        .or_else(|| {
                            NaiveDate::parse_from_str(trimmed, "%Y-%m-%d")
                                .ok()
                                .and_then(|on| on.and_hms_opt(0, 0, 0))
                        })
                        .map(|at| at.and_utc())
                })?;
            Cell::Timestamp(trimmed.to_owned(), at)
        }
        ENUMERATION => Cell::Enumeration(
            column
                .names
                .iter()
                .find(|(_, name)| name.eq_ignore_ascii_case(value))?
                .0,
        ),
        _ => return None,
    })
}

/// A filter on one cell, with SQL's null semantics: a null cell matches nothing.
fn matches(cell: &Cell, operator: Operator, value: &Cell, lowered: &str) -> bool {
    if *cell == Cell::Null {
        return false;
    }
    let text = || match cell {
        Cell::Text(text) => text.to_lowercase(),
        _ => String::new(),
    };
    match operator {
        Operator::Contains => text().contains(lowered),
        Operator::StartsWith => text().starts_with(lowered),
        Operator::EndsWith => text().ends_with(lowered),
        _ => {
            let ordering = compare(cell, value);
            match operator {
                Operator::Equal => ordering == Some(Ordering::Equal),
                Operator::NotEqual => ordering.is_some_and(Ordering::is_ne),
                Operator::Greater => ordering == Some(Ordering::Greater),
                Operator::GreaterOrEqual => ordering.is_some_and(Ordering::is_ge),
                Operator::Less => ordering == Some(Ordering::Less),
                _ => ordering.is_some_and(Ordering::is_le),
            }
        }
    }
}

/// Two cells of one type, compared as their column's SQL type compares them.
fn compare(left: &Cell, right: &Cell) -> Option<Ordering> {
    Some(match (left, right) {
        (Cell::Uuid(left), Cell::Uuid(right)) | (Cell::Text(left), Cell::Text(right)) => {
            left.cmp(right)
        }
        (Cell::Integer(left), Cell::Integer(right))
        | (Cell::Enumeration(left), Cell::Enumeration(right)) => left.cmp(right),
        (Cell::Decimal(left), Cell::Decimal(right)) => left.cmp(right),
        (Cell::Boolean(left), Cell::Boolean(right)) => left.cmp(right),
        (Cell::Date(left), Cell::Date(right)) => left.cmp(right),
        (Cell::Timestamp(_, left), Cell::Timestamp(_, right)) => left.cmp(right),
        _ => return None,
    })
}

/// The ascending order: nulls last, as PostgreSQL sorts them; text case-insensitively first.
fn order(left: &Cell, right: &Cell) -> Ordering {
    match (left, right) {
        (Cell::Null, Cell::Null) => Ordering::Equal,
        (Cell::Null, _) => Ordering::Greater,
        (_, Cell::Null) => Ordering::Less,
        (Cell::Text(left), Cell::Text(right)) => {
            ignoring_case(left, right).then_with(|| left.cmp(right))
        }
        _ => compare(left, right).unwrap_or(Ordering::Equal),
    }
}

/// `StringComparer.OrdinalIgnoreCase`.
fn ignoring_case(left: &str, right: &str) -> Ordering {
    left.chars()
        .flat_map(char::to_uppercase)
        .cmp(right.chars().flat_map(char::to_uppercase))
}

/// A body field under its camel-case name, or any casing of it, as ASP.NET binds JSON.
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

fn is_deleted(record: &Value) -> bool {
    record["isDeleted"].as_bool().unwrap_or(false)
}

fn key_text(value: &Value) -> Option<String> {
    Uuid::from_str(value.as_str()?.trim())
        .ok()
        .map(|id| id.to_string())
}

fn uuid_cell(value: &Value) -> Cell {
    key_text(value).map_or(Cell::Null, Cell::Uuid)
}

fn text(record: &Value, field: &str) -> Cell {
    record[field]
        .as_str()
        .map_or(Cell::Null, |text| Cell::Text(text.to_owned()))
}

fn decimal_cell(value: &Value) -> Cell {
    value_decimal(value).map_or(Cell::Null, Cell::Decimal)
}

fn amount_or_zero(value: &Value) -> Cell {
    Cell::Decimal(value_decimal(value).unwrap_or_default())
}

fn integer_cell(value: &Value) -> Cell {
    match value {
        Value::Number(number) => number.as_i64().map_or(Cell::Null, Cell::Integer),
        Value::String(text) => text.trim().parse().map_or(Cell::Null, Cell::Integer),
        _ => Cell::Null,
    }
}

fn date_cell(value: &Value) -> Cell {
    value
        .as_str()
        .and_then(|text| text.get(..10))
        .and_then(|text| NaiveDate::parse_from_str(text, "%Y-%m-%d").ok())
        .map_or(Cell::Null, Cell::Date)
}

fn timestamp_cell(value: &Value) -> Cell {
    value
        .as_str()
        .and_then(|text| {
            DateTime::parse_from_rfc3339(text)
                .ok()
                .map(|at| Cell::Timestamp(text.to_owned(), at.with_timezone(&Utc)))
        })
        .unwrap_or(Cell::Null)
}

/// A not-null flag column: absent is false.
fn flag(record: &Value, field: &str) -> Cell {
    Cell::Boolean(record[field].as_bool().unwrap_or(false))
}

/// An enumeration stored by number or by name; absent takes the column's default, if any.
fn enum_cell(value: &Value, names: Names, default: Option<i64>) -> Cell {
    match value {
        Value::Number(number) => number.as_i64().map_or(Cell::Null, Cell::Enumeration),
        Value::String(name) => names
            .iter()
            .find(|(_, known)| known.eq_ignore_ascii_case(name.trim()))
            .map_or(Cell::Null, |(number, _)| Cell::Enumeration(*number)),
        _ => default.map_or(Cell::Null, Cell::Enumeration),
    }
}

/// The record's currency: its own, else the first of `targets` that has one.
fn currency_of(record: &Value, targets: &[Option<&Value>]) -> Cell {
    let code = |record: &Value| {
        record["currencyCode"]
            .as_str()
            .map(|code| code.trim().to_ascii_uppercase())
            .filter(|code| !code.is_empty())
    };
    code(record)
        .or_else(|| targets.iter().flatten().find_map(|target| code(target)))
        .map_or(Cell::Null, Cell::Text)
}
