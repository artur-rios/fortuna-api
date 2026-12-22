//! The personal-data archive's format, `docs/archive-format.md`: the one format the API writes
//! and the core writes (FR-EX-22) and reads back. This module maps one record between the core's
//! stored document (`body`, with the archive fields the core keeps aside in `extra`) and the
//! archive's record of its part, field by field as the document's tables say.
//!
//! The owner's id (`userId`) is not mapped here: the builder writes the core's own user id into
//! every part that names the owner, and a restore ignores the archive's.

use std::str::FromStr;

use chrono::{DateTime, NaiveDate};
use rust_decimal::{Decimal, RoundingStrategy};
use serde_json::{Map, Number, Value};
use uuid::Uuid;

use crate::operation::DEFAULT_CURRENCY;

/// The parts a restore writes (FR-EX-19), the profile first and then dependencies first, the
/// order a restore writes them in (`docs/archive-format.md`, "Order of writing").
pub(crate) const RESTORED_PARTS: [&str; 19] = [
    "profile",
    "categories",
    "tags",
    "counterparties",
    "financial-accounts",
    "credit-cards",
    "credit-card-statements",
    "investments",
    "investment-movements",
    "investment-valuations",
    "import-jobs",
    "imported-records",
    "installment-plans",
    "recurring-transactions",
    "transactions",
    "transfers",
    "budgets",
    "goals",
    "attachments",
];

/// What a statement's archived `purchaseTotal` and `amountDue` differ by from the figures the
/// core derives from its charges, kept aside at a restore (a PDF invoice's own totals, say). The
/// builder adds them to the derived figures, so the archive's totals round-trip and a charge
/// added in the core still moves them.
pub(crate) const PURCHASE_TOTAL_OFFSET: &str = "purchaseTotalOffset";
pub(crate) const AMOUNT_DUE_OFFSET: &str = "amountDueOffset";

/// The API's column scale for money, `numeric(19, 4)`, and for rates, `numeric(19, 8)`.
const MONEY_SCALE: u32 = 4;
const RATE_SCALE: u32 = 8;

/// Why a record could not be mapped: the part, the record and the field it names.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct ArchiveError(String);

impl ArchiveError {
    pub(crate) fn new(reason: impl Into<String>) -> Self {
        Self(reason.into())
    }
}

impl std::fmt::Display for ArchiveError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str(&self.0)
    }
}

/// An enum's names and the integers the core stores (the C# values).
type Names = &'static [(&'static str, i64)];

const DIRECTIONS: Names = &[("Expense", 1), ("Earning", 2)];
const SOURCE_TYPES: Names = &[("Manual", 1), ("Pluggy", 2), ("Excel", 3), ("Pdf", 4)];
const ACCOUNT_TYPES: Names = &[("Checking", 1), ("Savings", 2), ("Cash", 3), ("Other", 4)];
const INVESTMENT_TYPES: Names = &[("FixedIncome", 1), ("Equity", 2), ("Fund", 3), ("Other", 4)];
const MOVEMENT_TYPES: Names = &[
    ("Contribution", 1),
    ("Withdrawal", 2),
    ("Yield", 3),
    ("Fee", 4),
];
const FREQUENCIES: Names = &[
    ("Weekly", 1),
    ("Monthly", 2),
    ("Quarterly", 3),
    ("Yearly", 4),
];
const PERIOD_TYPES: Names = &[("Monthly", 1), ("Quarterly", 2), ("Yearly", 3)];
const STATEMENT_STATUSES: Names = &[("Open", 1), ("Closed", 2), ("Settled", 3)];
const JOB_STATUSES: Names = &[
    ("Pending", 1),
    ("Running", 2),
    ("Completed", 3),
    ("Failed", 4),
];
const OUTCOMES: Names = &[("Imported", 1), ("Duplicate", 2), ("Rejected", 3)];

/// An import job's kind in the core, by its source type; Manual and Pluggy jobs are only ever
/// restored, never run.
const JOB_KINDS: [(&str, &str); 4] = [
    ("Excel", "/api/imports/excel"),
    ("Pdf", "/api/imports/pdf"),
    ("Manual", "/api/imports/manual"),
    ("Pluggy", "/api/imports/pluggy"),
];

/// How a field is encoded in the archive.
#[derive(Clone, Copy)]
enum Kind {
    Uuid,
    Text,
    Date,
    Instant,
    /// A decimal string of at most [`MONEY_SCALE`] places.
    Money,
    /// A decimal string of at most [`RATE_SCALE`] places.
    Rate,
    Integer,
    Boolean,
    Enum(Names),
    UuidList,
    /// Any JSON value; the core stores it as JSON text.
    Json,
}

/// Where a field's value comes from in the core, and where a restore puts it.
#[derive(Clone, Copy)]
enum Rule {
    /// The record's identity: the archive's `publicId`, the core's `id`.
    Identity,
    /// The core field at this path (a dot separates the fields of a nested object).
    Core(&'static str),
    /// Kept aside: the archive's value is stored in the extra and written back verbatim; the
    /// value is computed only for records the core created.
    Aside(Computed),
    /// Names the owner: written by the builder, ignored by a restore.
    Owner,
    /// The imported record's archive-local `id`, the core's `number`.
    Number,
    /// The attachment's file in the archive; the file itself travels beside the record.
    ArchivePath,
    /// A figure the builder derives into the body from other records before mapping, as the
    /// API refreshes it (a statement's totals): written from the body, checked and dropped on
    /// a restore, never kept aside.
    Derived,
}

/// How a kept-aside field is computed for a record the core created.
#[derive(Clone, Copy)]
enum Computed {
    /// `null` for a live record; the record's own id (a cascade of one) for one the core
    /// soft-deleted.
    DeletionCascade,
    /// The core field, trimmed and upper-cased as the HTTP host's `ToUpperInvariant`.
    Normalized(&'static str),
    /// A figure the builder derives into the body before mapping (an import job's counts).
    Derived(&'static str),
    /// `attachments/{id:N}`.
    StorageKey,
    /// The core has none.
    Null,
    /// From the job's kind.
    SourceType,
}

struct Field {
    name: &'static str,
    kind: Kind,
    nullable: bool,
    rule: Rule,
}

const fn core(name: &'static str, kind: Kind) -> Field {
    Field {
        name,
        kind,
        nullable: false,
        rule: Rule::Core(name),
    }
}

const fn optional(name: &'static str, kind: Kind) -> Field {
    Field {
        name,
        kind,
        nullable: true,
        rule: Rule::Core(name),
    }
}

const fn renamed(name: &'static str, path: &'static str, kind: Kind, nullable: bool) -> Field {
    Field {
        name,
        kind,
        nullable,
        rule: Rule::Core(path),
    }
}

const fn derived(name: &'static str, kind: Kind) -> Field {
    Field {
        name,
        kind,
        nullable: false,
        rule: Rule::Derived,
    }
}

const fn aside(name: &'static str, kind: Kind, nullable: bool, computed: Computed) -> Field {
    Field {
        name,
        kind,
        nullable,
        rule: Rule::Aside(computed),
    }
}

const PUBLIC_ID: Field = Field {
    name: "publicId",
    kind: Kind::Uuid,
    nullable: false,
    rule: Rule::Identity,
};
const USER_ID: Field = Field {
    name: "userId",
    kind: Kind::Uuid,
    nullable: false,
    rule: Rule::Owner,
};
const CREATED_AT: Field = core("createdAt", Kind::Instant);
const UPDATED_AT: Field = core("updatedAt", Kind::Instant);
const IS_DELETED: Field = core("isDeleted", Kind::Boolean);
const DELETION_CASCADE: Field = aside(
    "deletionCascadeId",
    Kind::Uuid,
    true,
    Computed::DeletionCascade,
);
const NORMALIZED_NAME: Field = aside(
    "normalizedName",
    Kind::Text,
    false,
    Computed::Normalized("name"),
);
const NAME: Field = core("name", Kind::Text);

/// A restored part: its name in the archive, the core's resource and its fields.
struct Part {
    name: &'static str,
    resource: &'static str,
    fields: &'static [Field],
    /// Fields the schema declares and no writer writes; a reader ignores them.
    schema_only: &'static [&'static str],
}

const PARTS: &[Part] = &[
    Part {
        name: "financial-accounts",
        resource: "accounts",
        fields: &[
            core("accountType", Kind::Enum(ACCOUNT_TYPES)),
            CREATED_AT,
            core("currencyCode", Kind::Text),
            DELETION_CASCADE,
            optional("institution", Kind::Text),
            IS_DELETED,
            NAME,
            NORMALIZED_NAME,
            core("openingBalance", Kind::Money),
            PUBLIC_ID,
            UPDATED_AT,
            USER_ID,
        ],
        schema_only: &["goalIds"],
    },
    Part {
        name: "credit-cards",
        resource: "credit-cards",
        fields: &[
            core("closingDay", Kind::Integer),
            CREATED_AT,
            core("creditLimit", Kind::Money),
            core("currencyCode", Kind::Text),
            DELETION_CASCADE,
            core("dueDay", Kind::Integer),
            IS_DELETED,
            core("issuer", Kind::Text),
            optional("lastFourDigits", Kind::Text),
            NAME,
            NORMALIZED_NAME,
            PUBLIC_ID,
            UPDATED_AT,
            USER_ID,
        ],
        schema_only: &[],
    },
    Part {
        name: "credit-card-statements",
        resource: "statements",
        fields: &[
            derived("amountDue", Kind::Money),
            core("closingDate", Kind::Date),
            CREATED_AT,
            core("creditCardId", Kind::Uuid),
            DELETION_CASCADE,
            core("dueDate", Kind::Date),
            core("foreignTaxTotal", Kind::Money),
            IS_DELETED,
            core("otherEntries", Kind::Money),
            core("paymentsReceived", Kind::Money),
            core("periodEnd", Kind::Date),
            core("periodStart", Kind::Date),
            core("previousBalance", Kind::Money),
            PUBLIC_ID,
            derived("purchaseTotal", Kind::Money),
            optional("settlementTransactionId", Kind::Uuid),
            core("status", Kind::Enum(STATEMENT_STATUSES)),
            UPDATED_AT,
        ],
        schema_only: &[],
    },
    Part {
        name: "investments",
        resource: "investments",
        fields: &[
            CREATED_AT,
            core("currencyCode", Kind::Text),
            DELETION_CASCADE,
            optional("institution", Kind::Text),
            core("instrument", Kind::Text),
            core("investmentType", Kind::Enum(INVESTMENT_TYPES)),
            IS_DELETED,
            aside(
                "normalizedInstrument",
                Kind::Text,
                false,
                Computed::Normalized("instrument"),
            ),
            PUBLIC_ID,
            UPDATED_AT,
            USER_ID,
        ],
        schema_only: &["goalIds"],
    },
    Part {
        name: "investment-movements",
        resource: "investment-movements",
        fields: &[
            core("amount", Kind::Money),
            CREATED_AT,
            DELETION_CASCADE,
            core("investmentId", Kind::Uuid),
            IS_DELETED,
            core("movementType", Kind::Enum(MOVEMENT_TYPES)),
            core("occurredOn", Kind::Date),
            PUBLIC_ID,
            UPDATED_AT,
        ],
        schema_only: &[],
    },
    Part {
        name: "investment-valuations",
        resource: "investment-valuations",
        fields: &[
            CREATED_AT,
            DELETION_CASCADE,
            core("investmentId", Kind::Uuid),
            IS_DELETED,
            PUBLIC_ID,
            UPDATED_AT,
            core("value", Kind::Money),
            core("valuedOn", Kind::Date),
        ],
        schema_only: &[],
    },
    Part {
        name: "transactions",
        resource: "transactions",
        fields: &[
            core("amount", Kind::Money),
            optional("appliedRate", Kind::Rate),
            core("categoryId", Kind::Uuid),
            optional("counterpartyId", Kind::Uuid),
            CREATED_AT,
            optional("creditCardId", Kind::Uuid),
            core("currencyCode", Kind::Text),
            DELETION_CASCADE,
            optional("description", Kind::Text),
            core("direction", Kind::Enum(DIRECTIONS)),
            optional("financialAccountId", Kind::Uuid),
            optional("importedRecordId", Kind::Integer),
            optional("installmentNumber", Kind::Integer),
            optional("installmentPlanId", Kind::Uuid),
            IS_DELETED,
            core("isLateArriving", Kind::Boolean),
            core("isManuallyCorrected", Kind::Boolean),
            core("isPossibleDuplicate", Kind::Boolean),
            core("isReconciled", Kind::Boolean),
            core("occurredOn", Kind::Date),
            optional("originalAmount", Kind::Money),
            optional("originalCurrencyCode", Kind::Text),
            PUBLIC_ID,
            optional("rateDate", Kind::Date),
            optional("recurringTransactionId", Kind::Uuid),
            core("sourceType", Kind::Enum(SOURCE_TYPES)),
            optional("statementId", Kind::Uuid),
            UPDATED_AT,
            USER_ID,
            renamed("tagsIds", "tagIds", Kind::UuidList, false),
        ],
        schema_only: &[],
    },
    Part {
        name: "transfers",
        resource: "transfers",
        fields: &[
            optional("appliedRate", Kind::Rate),
            CREATED_AT,
            DELETION_CASCADE,
            aside(
                "inboundInvestmentMovementId",
                Kind::Uuid,
                true,
                Computed::Null,
            ),
            optional("inboundTransactionId", Kind::Uuid),
            IS_DELETED,
            core("outboundTransactionId", Kind::Uuid),
            PUBLIC_ID,
            optional("rateDate", Kind::Date),
            UPDATED_AT,
        ],
        schema_only: &[],
    },
    Part {
        name: "installment-plans",
        resource: "installment-plans",
        fields: &[
            CREATED_AT,
            core("creditCardId", Kind::Uuid),
            DELETION_CASCADE,
            core("installmentCount", Kind::Integer),
            IS_DELETED,
            PUBLIC_ID,
            core("purchasedOn", Kind::Date),
            core("totalAmount", Kind::Money),
            UPDATED_AT,
        ],
        schema_only: &[],
    },
    Part {
        name: "recurring-transactions",
        resource: "recurring-transactions",
        fields: &[
            core("amount", Kind::Money),
            core("categoryId", Kind::Uuid),
            optional("counterpartyId", Kind::Uuid),
            CREATED_AT,
            optional("creditCardId", Kind::Uuid),
            core("currencyCode", Kind::Text),
            DELETION_CASCADE,
            optional("description", Kind::Text),
            core("direction", Kind::Enum(DIRECTIONS)),
            optional("endsOn", Kind::Date),
            optional("financialAccountId", Kind::Uuid),
            core("frequency", Kind::Enum(FREQUENCIES)),
            IS_DELETED,
            optional("lastMaterializedOn", Kind::Date),
            PUBLIC_ID,
            core("startsOn", Kind::Date),
            UPDATED_AT,
            USER_ID,
        ],
        schema_only: &[],
    },
    Part {
        name: "categories",
        resource: "categories",
        fields: &[
            CREATED_AT,
            DELETION_CASCADE,
            IS_DELETED,
            NAME,
            NORMALIZED_NAME,
            optional("parentId", Kind::Uuid),
            PUBLIC_ID,
            UPDATED_AT,
            USER_ID,
        ],
        schema_only: &["budgetIds"],
    },
    Part {
        name: "tags",
        resource: "tags",
        fields: &[
            CREATED_AT,
            DELETION_CASCADE,
            IS_DELETED,
            NAME,
            NORMALIZED_NAME,
            PUBLIC_ID,
            UPDATED_AT,
            USER_ID,
        ],
        schema_only: &["financialTransactionIds"],
    },
    Part {
        name: "counterparties",
        resource: "counterparties",
        fields: &[
            CREATED_AT,
            DELETION_CASCADE,
            IS_DELETED,
            NAME,
            NORMALIZED_NAME,
            PUBLIC_ID,
            UPDATED_AT,
            USER_ID,
        ],
        schema_only: &[],
    },
    Part {
        name: "budgets",
        resource: "budgets",
        fields: &[
            core("amount", Kind::Money),
            CREATED_AT,
            core("currencyCode", Kind::Text),
            DELETION_CASCADE,
            core("includeDescendants", Kind::Boolean),
            IS_DELETED,
            core("periodStart", Kind::Date),
            core("periodType", Kind::Enum(PERIOD_TYPES)),
            PUBLIC_ID,
            UPDATED_AT,
            USER_ID,
            renamed("categoriesIds", "categoryIds", Kind::UuidList, false),
        ],
        schema_only: &[],
    },
    Part {
        name: "goals",
        resource: "goals",
        fields: &[
            CREATED_AT,
            core("currencyCode", Kind::Text),
            DELETION_CASCADE,
            IS_DELETED,
            NAME,
            PUBLIC_ID,
            core("targetAmount", Kind::Money),
            core("targetDate", Kind::Date),
            UPDATED_AT,
            USER_ID,
            renamed("accountsIds", "accountIds", Kind::UuidList, false),
            renamed("investmentsIds", "investmentIds", Kind::UuidList, false),
        ],
        schema_only: &[],
    },
    Part {
        name: "attachments",
        resource: "attachments",
        fields: &[
            core("contentType", Kind::Text),
            CREATED_AT,
            DELETION_CASCADE,
            core("fileName", Kind::Text),
            IS_DELETED,
            PUBLIC_ID,
            core("sizeInBytes", Kind::Integer),
            aside("storageKey", Kind::Text, false, Computed::StorageKey),
            core("transactionId", Kind::Uuid),
            UPDATED_AT,
            Field {
                name: "archivePath",
                kind: Kind::Text,
                nullable: true,
                rule: Rule::ArchivePath,
            },
        ],
        schema_only: &[],
    },
    Part {
        name: "import-jobs",
        resource: "import-jobs",
        fields: &[
            aside("connectionId", Kind::Uuid, true, Computed::Null),
            CREATED_AT,
            aside(
                "duplicateCount",
                Kind::Integer,
                false,
                Computed::Derived("duplicateCount"),
            ),
            optional("failureReason", Kind::Text),
            aside(
                "importedCount",
                Kind::Integer,
                false,
                Computed::Derived("importedCount"),
            ),
            renamed("periodEnd", "request.periodEnd", Kind::Date, true),
            renamed("periodStart", "request.periodStart", Kind::Date, true),
            PUBLIC_ID,
            aside(
                "rejectedCount",
                Kind::Integer,
                false,
                Computed::Derived("rejectedCount"),
            ),
            aside(
                "sourceType",
                Kind::Enum(SOURCE_TYPES),
                false,
                Computed::SourceType,
            ),
            core("status", Kind::Enum(JOB_STATUSES)),
            UPDATED_AT,
            USER_ID,
        ],
        schema_only: &[],
    },
    Part {
        name: "imported-records",
        resource: "imported-records",
        fields: &[
            optional("amount", Kind::Money),
            optional("externalId", Kind::Text),
            core("importJobId", Kind::Uuid),
            optional("occurredOn", Kind::Date),
            core("outcome", Kind::Enum(OUTCOMES)),
            optional("rawPayload", Kind::Json),
            optional("rejectionReason", Kind::Text),
            Field {
                name: "id",
                kind: Kind::Integer,
                nullable: false,
                rule: Rule::Number,
            },
        ],
        schema_only: &[],
    },
];

fn part_named(name: &str) -> Option<&'static Part> {
    PARTS.iter().find(|part| part.name == name)
}

fn part_serving(resource: &str) -> Option<&'static Part> {
    PARTS.iter().find(|part| part.resource == resource)
}

/// The references between restored parts: the part, its field and the part it names. Each is a
/// uuid or a list of them; a reference to a never-restored part (`import-jobs.connectionId`) is
/// not checked.
pub(crate) const REFERENCES: [(&str, &str, &str); 26] = [
    ("categories", "parentId", "categories"),
    ("credit-card-statements", "creditCardId", "credit-cards"),
    (
        "credit-card-statements",
        "settlementTransactionId",
        "transactions",
    ),
    ("investment-movements", "investmentId", "investments"),
    ("investment-valuations", "investmentId", "investments"),
    ("transactions", "categoryId", "categories"),
    ("transactions", "counterpartyId", "counterparties"),
    ("transactions", "creditCardId", "credit-cards"),
    ("transactions", "financialAccountId", "financial-accounts"),
    ("transactions", "installmentPlanId", "installment-plans"),
    (
        "transactions",
        "recurringTransactionId",
        "recurring-transactions",
    ),
    ("transactions", "statementId", "credit-card-statements"),
    ("transactions", "tagsIds", "tags"),
    ("transfers", "outboundTransactionId", "transactions"),
    ("transfers", "inboundTransactionId", "transactions"),
    (
        "transfers",
        "inboundInvestmentMovementId",
        "investment-movements",
    ),
    ("installment-plans", "creditCardId", "credit-cards"),
    ("recurring-transactions", "categoryId", "categories"),
    ("recurring-transactions", "counterpartyId", "counterparties"),
    ("recurring-transactions", "creditCardId", "credit-cards"),
    (
        "recurring-transactions",
        "financialAccountId",
        "financial-accounts",
    ),
    ("budgets", "categoriesIds", "categories"),
    ("goals", "accountsIds", "financial-accounts"),
    ("goals", "investmentsIds", "investments"),
    ("attachments", "transactionId", "transactions"),
    ("imported-records", "importJobId", "import-jobs"),
];

/// The core's resource of the archive's `part`.
pub(crate) fn resource_of(part: &str) -> Option<&'static str> {
    part_named(part).map(|part| part.resource)
}

/// Where the core keeps the reference `field` of `part`: the path in the record's body, or
/// `None` when the archive's value is kept aside under the field's own name.
pub(crate) fn reference_path(part: &str, field: &str) -> Option<&'static str> {
    match part_named(part)?
        .fields
        .iter()
        .find(|candidate| candidate.name == field)?
        .rule
    {
        Rule::Core(path) => Some(path),
        _ => None,
    }
}

/// Whether the reference `field` of `part` may be `null`; a list is never null but may be empty.
pub(crate) fn reference_nullable(part: &str, field: &str) -> bool {
    part_named(part)
        .and_then(|part| part.fields.iter().find(|candidate| candidate.name == field))
        .is_some_and(|field| field.nullable)
}

/// The archive part of the core's `resource`, when the archive has one.
pub(crate) fn part_of(resource: &str) -> Option<&'static str> {
    if resource == "profile" {
        return Some("profile");
    }
    part_serving(resource).map(|part| part.name)
}

/// Whether the records of `part` name their owner (`userId`), which the builder writes.
pub(crate) fn names_owner(part: &str) -> bool {
    part_named(part).is_some_and(|part| {
        part.fields
            .iter()
            .any(|field| matches!(field.rule, Rule::Owner))
    })
}

/// The archive record of the core's record `body` of `resource`, with the fields the core keeps
/// aside taken from `extra` (the archive's own values, written back verbatim) or, for a record
/// the core created, computed. Money is rounded to the API's scale (see [`money_text`]); the
/// owner's id is the builder's to write.
pub(crate) fn to_archive_record(
    resource: &str,
    body: &Value,
    extra: Option<&Value>,
) -> Result<Value, ArchiveError> {
    if resource == "profile" {
        return profile_record(body);
    }
    let part = part_serving(resource)
        .ok_or_else(|| ArchiveError::new(format!("{resource} has no part in the archive")))?;
    let refused = |field: &Field, reason: &str| {
        ArchiveError::new(format!(
            "{}: record {}: {} {reason}",
            part.name,
            record_label(body),
            field.name
        ))
    };
    let mut record = Map::new();
    for field in part.fields {
        let value = match field.rule {
            Rule::Owner => continue,
            Rule::Identity => core_value(field, body.get("id"), &refused)?,
            Rule::Core(path) => core_value(field, lookup(body, path), &refused)?,
            Rule::Number => core_value(field, body.get("number"), &refused)?,
            Rule::Derived => core_value(field, body.get(field.name), &refused)?,
            Rule::ArchivePath => match body.get("content") {
                Some(Value::String(_)) => Value::String(attachment_path(body)?),
                _ => Value::Null,
            },
            Rule::Aside(computed) => match extra.and_then(|extra| extra.get(field.name)) {
                Some(kept) if !matches!(computed, Computed::DeletionCascade) => kept.clone(),
                kept => computed_value(field, computed, body, kept, &refused)?,
            },
        };
        record.insert(field.name.to_owned(), value);
    }
    Ok(Value::Object(record))
}

/// The core's resource, record and kept-aside fields of the archive `record` of `part`. The
/// record's fields are checked as its schema declares them; the owner's id, schema-only fields
/// and the attachment's `archivePath` (whose file the reader takes from the archive) are not
/// part of the result. Identifiers are stored in their canonical form (lower case, with dashes),
/// so a reference always meets the record it names. The reader maps through
/// `from_archive_record_at`, which can name a record by its position.
#[cfg(test)]
pub(crate) fn from_archive_record(
    part: &str,
    record: &Value,
) -> Result<(String, Value, Option<Value>), ArchiveError> {
    from_archive_record_at(part, record, None)
}

/// `from_archive_record` for the record at `position` (from 1) of its part, which a refusal
/// names when the record has no identifier it can name.
pub(crate) fn from_archive_record_at(
    part: &str,
    record: &Value,
    position: Option<usize>,
) -> Result<(String, Value, Option<Value>), ArchiveError> {
    if part == "profile" {
        return profile_from_record(record);
    }
    let spec = part_named(part)
        .ok_or_else(|| ArchiveError::new(format!("{part} is not a restored part")))?;
    let object = record
        .as_object()
        .ok_or_else(|| ArchiveError::new(format!("{part}: a record is not an object")))?;
    let label = archive_label(record, position);
    let refused = |name: &str, reason: &str| {
        ArchiveError::new(format!("{part}: record {label}: {name} {reason}"))
    };
    if let Some(unknown) = object.keys().find(|name| {
        !spec.schema_only.contains(&name.as_str())
            && !spec.fields.iter().any(|field| field.name == name.as_str())
    }) {
        return Err(refused(unknown, "is not a field of the part"));
    }
    let mut body = Map::new();
    let mut extra = Map::new();
    for field in spec.fields {
        let value = match object.get(field.name) {
            Some(value) => value,
            // The owner's id is ignored, so it may be absent.
            None if matches!(field.rule, Rule::Owner) => continue,
            None if field.nullable => &Value::Null,
            None => return Err(refused(field.name, "is missing")),
        };
        let core = archive_value(field, value).map_err(|reason| refused(field.name, reason))?;
        match field.rule {
            Rule::Owner | Rule::ArchivePath | Rule::Derived => {}
            Rule::Identity => {
                body.insert("id".to_owned(), core);
            }
            Rule::Number => {
                body.insert("number".to_owned(), core);
            }
            Rule::Core(path) => insert_path(&mut body, path, core),
            // Kept verbatim, but an identifier in its canonical form, as every other one is.
            Rule::Aside(_) if matches!(field.kind, Kind::Uuid) => {
                extra.insert(field.name.to_owned(), core);
            }
            Rule::Aside(_) => {
                extra.insert(field.name.to_owned(), value.clone());
            }
        }
    }
    if part == "import-jobs" {
        let source = extra
            .get("sourceType")
            .and_then(Value::as_str)
            .unwrap_or_default();
        let kind = JOB_KINDS
            .iter()
            .find(|(name, _)| *name == source)
            .map(|(_, kind)| *kind)
            .ok_or_else(|| refused("sourceType", "is not a source type"))?;
        let finished = matches!(body.get("status").and_then(Value::as_i64), Some(3 | 4));
        body.insert("kind".to_owned(), Value::String(kind.to_owned()));
        body.insert(
            "progress".to_owned(),
            Value::from(if finished { 100 } else { 0 }),
        );
    }
    let extra = (!extra.is_empty()).then_some(Value::Object(extra));
    Ok((spec.resource.to_owned(), Value::Object(body), extra))
}

/// The profile part's record: the display name and currency, and the core's own identity for
/// the fields that name the owner (`docs/archive-format.md`, *owner, not restored*). The core
/// has no e-mail or Heimdall subject, so both are `null`.
fn profile_record(profile: &Value) -> Result<Value, ArchiveError> {
    let text = |name: &str| {
        profile
            .get(name)
            .and_then(Value::as_str)
            .map(|value| Value::String(value.to_owned()))
            .ok_or_else(|| ArchiveError::new(format!("profile: {name} is missing")))
    };
    let currency = profile
        .get("displayCurrencyCode")
        .and_then(Value::as_str)
        .unwrap_or(DEFAULT_CURRENCY);
    let mut record = Map::new();
    record.insert("createdAt".to_owned(), text("createdAt")?);
    record.insert("deletionCascadeId".to_owned(), Value::Null);
    record.insert(
        "displayCurrencyCode".to_owned(),
        Value::String(currency.to_owned()),
    );
    record.insert("displayName".to_owned(), text("displayName")?);
    record.insert("email".to_owned(), Value::Null);
    record.insert("externalSubject".to_owned(), Value::Null);
    record.insert("isDeleted".to_owned(), Value::Bool(false));
    record.insert("publicId".to_owned(), text("id")?);
    record.insert("updatedAt".to_owned(), text("updatedAt")?);
    Ok(Value::Object(record))
}

/// The profile part's fields (`docs/archive-format.md`, `profile`).
const PROFILE_FIELDS: [&str; 9] = [
    "createdAt",
    "deletionCascadeId",
    "displayCurrencyCode",
    "displayName",
    "email",
    "externalSubject",
    "isDeleted",
    "publicId",
    "updatedAt",
];

/// What a restore takes of the profile: its display name and currency only.
fn profile_from_record(record: &Value) -> Result<(String, Value, Option<Value>), ArchiveError> {
    let object = record
        .as_object()
        .ok_or_else(|| ArchiveError::new("profile: a record is not an object"))?;
    if let Some(unknown) = object
        .keys()
        .find(|name| !PROFILE_FIELDS.contains(&name.as_str()))
    {
        return Err(ArchiveError::new(format!(
            "profile: {unknown} is not a field of the part"
        )));
    }
    let text = |name: &str| {
        record
            .get(name)
            .and_then(Value::as_str)
            .filter(|value| !value.trim().is_empty())
            .map(|value| Value::String(value.to_owned()))
            .ok_or_else(|| ArchiveError::new(format!("profile: {name} is missing")))
    };
    let mut body = Map::new();
    body.insert("displayName".to_owned(), text("displayName")?);
    body.insert(
        "displayCurrencyCode".to_owned(),
        text("displayCurrencyCode")?,
    );
    Ok(("profile".to_owned(), Value::Object(body), None))
}

/// The archive's encoding of the core's `value` of `field`; an absent value is `null` for a
/// nullable field, `false` for a flag and `[]` for a list, as the core reads them.
fn core_value(
    field: &Field,
    value: Option<&Value>,
    refused: &impl Fn(&Field, &str) -> ArchiveError,
) -> Result<Value, ArchiveError> {
    let value = match value {
        None | Some(Value::Null) => {
            return match field.kind {
                Kind::Boolean => Ok(Value::Bool(false)),
                Kind::UuidList => Ok(Value::Array(Vec::new())),
                _ if field.nullable => Ok(Value::Null),
                _ => Err(refused(field, "is missing")),
            };
        }
        Some(value) => value,
    };
    // The value itself is never named: a failed export's reason must hold no record data.
    let invalid = || refused(field, "has an invalid value");
    match field.kind {
        Kind::Uuid => uuid_text(value).ok_or_else(invalid),
        Kind::Text => value.as_str().map(|_| value.clone()).ok_or_else(invalid),
        Kind::Date => value
            .as_str()
            .filter(|text| is_date(text))
            .map(|_| value.clone())
            .ok_or_else(invalid),
        Kind::Instant => value
            .as_str()
            .filter(|text| is_instant(text))
            .map(|_| value.clone())
            .ok_or_else(invalid),
        Kind::Money => money_text(value, MONEY_SCALE).ok_or_else(invalid),
        Kind::Rate => money_text(value, RATE_SCALE).ok_or_else(invalid),
        Kind::Integer => value.as_i64().map(Value::from).ok_or_else(invalid),
        Kind::Boolean => value.as_bool().map(Value::Bool).ok_or_else(invalid),
        Kind::Enum(names) => enum_name(value, names).ok_or_else(invalid),
        Kind::UuidList => {
            let mut ids = value
                .as_array()
                .ok_or_else(invalid)?
                .iter()
                .map(|id| uuid_text(id).and_then(|id| id.as_str().map(str::to_owned)))
                .collect::<Option<Vec<String>>>()
                .ok_or_else(invalid)?;
            ids.sort();
            Ok(Value::Array(ids.into_iter().map(Value::String).collect()))
        }
        Kind::Json => {
            let mut payload = match value {
                Value::String(text) => serde_json::from_str(text).unwrap_or_else(|_| value.clone()),
                other => other.clone(),
            };
            redact(&mut payload);
            Ok(payload)
        }
    }
}

/// The value of a kept-aside field the archive gave no value for: computed for a record the
/// core created. `kept` is the extra's value of the deletion cascade, which is written only
/// while the record is soft-deleted, as the API keeps it.
fn computed_value(
    field: &Field,
    computed: Computed,
    body: &Value,
    kept: Option<&Value>,
    refused: &impl Fn(&Field, &str) -> ArchiveError,
) -> Result<Value, ArchiveError> {
    match computed {
        Computed::DeletionCascade => {
            if !body["isDeleted"].as_bool().unwrap_or(false) {
                return Ok(Value::Null);
            }
            match kept {
                Some(Value::String(cascade)) => Ok(Value::String(cascade.clone())),
                _ => core_value(field, body.get("id"), refused),
            }
        }
        Computed::Normalized(source) => body
            .get(source)
            .and_then(Value::as_str)
            .map(|name| Value::String(normalize_name(name)))
            .ok_or_else(|| refused(field, &format!("cannot be computed without {source}"))),
        Computed::Derived(source) => core_value(field, body.get(source), refused),
        Computed::StorageKey => Ok(Value::String(format!(
            "attachments/{}",
            simple_id(body).map_err(|_| refused(field, "has no record id"))?
        ))),
        Computed::Null => Ok(Value::Null),
        Computed::SourceType => {
            let kind = body.get("kind").and_then(Value::as_str);
            match JOB_KINDS.iter().find(|(_, path)| Some(*path) == kind) {
                Some((name, _)) => Ok(Value::String((*name).to_owned())),
                None => Err(refused(field, "cannot be computed from the job's kind")),
            }
        }
    }
}

/// The core's value of the archive's `value` of `field`, checked as the schema declares it.
fn archive_value(field: &Field, value: &Value) -> Result<Value, &'static str> {
    if value.is_null() {
        return if field.nullable {
            Ok(Value::Null)
        } else {
            Err("is null")
        };
    }
    let text = value.as_str();
    match field.kind {
        Kind::Uuid => text
            .and_then(canonical_uuid)
            .map(Value::String)
            .ok_or("is not a uuid"),
        Kind::Text => text.map(|_| value.clone()).ok_or("is not a string"),
        Kind::Date => text
            .filter(|text| is_date(text))
            .map(|_| value.clone())
            .ok_or("is not a date"),
        Kind::Instant => text
            .filter(|text| is_instant(text))
            .map(|_| value.clone())
            .ok_or("is not a date-time with an offset"),
        Kind::Money | Kind::Rate => text
            .filter(|text| is_decimal_text(text))
            .and_then(|text| Number::from_str(text).ok())
            .map(Value::Number)
            .ok_or("is not a decimal string"),
        Kind::Integer => value.as_i64().map(Value::from).ok_or("is not an integer"),
        Kind::Boolean => value.as_bool().map(Value::Bool).ok_or("is not a boolean"),
        Kind::Enum(names) => text
            .and_then(|text| names.iter().find(|(name, _)| *name == text))
            .map(|(_, number)| Value::from(*number))
            .ok_or("is not one of the enum's names"),
        Kind::UuidList => value
            .as_array()
            .ok_or("is not a list of uuids")?
            .iter()
            .map(|id| id.as_str().and_then(canonical_uuid).map(Value::String))
            .collect::<Option<Vec<Value>>>()
            .map(Value::Array)
            .ok_or("is not a list of uuids"),
        Kind::Json => serde_json::to_string(value)
            .map(Value::String)
            .map_err(|_| "is not JSON"),
    }
}

/// The money or rate `value` (a JSON number or a decimal string) as the archive's invariant
/// decimal string. The API keeps money at four decimal places and rates at eight
/// (`numeric(19, 4)` and `numeric(19, 8)`) and its restore refuses a finer value; the core does
/// not bound most of its figures, so a finer one is rounded half away from zero, as the API
/// rounds a value it stores.
fn money_text(value: &Value, scale: u32) -> Option<Value> {
    let text = match value {
        Value::Number(number) => number.as_str().to_owned(),
        Value::String(text) => text.trim().to_owned(),
        _ => return None,
    };
    let decimal = Decimal::from_str(&text)
        .or_else(|_| Decimal::from_scientific(&text))
        .ok()?;
    let decimal = if decimal.scale() > scale {
        decimal.round_dp_with_strategy(scale, RoundingStrategy::MidpointAwayFromZero)
    } else {
        decimal
    };
    Some(Value::String(decimal.to_string()))
}

fn is_decimal_text(text: &str) -> bool {
    let unsigned = text.strip_prefix('-').unwrap_or(text);
    let (whole, fraction) = unsigned.split_once('.').unwrap_or((unsigned, "0"));
    let digits = |part: &str| !part.is_empty() && part.bytes().all(|byte| byte.is_ascii_digit());
    digits(whole) && digits(fraction)
}

fn is_date(text: &str) -> bool {
    text.len() == 10 && NaiveDate::parse_from_str(text, "%Y-%m-%d").is_ok()
}

fn is_instant(text: &str) -> bool {
    DateTime::parse_from_rfc3339(text).is_ok()
}

/// The uuid `value` in the archive's form: lower case, with dashes, whatever form the core
/// stored.
fn uuid_text(value: &Value) -> Option<Value> {
    value
        .as_str()
        .and_then(|text| Uuid::parse_str(text).ok())
        .map(|id| Value::String(id.hyphenated().to_string()))
}

/// The name of the core's enum `value` (its integer, or already its name).
fn enum_name(value: &Value, names: Names) -> Option<Value> {
    let found = match value {
        Value::String(text) => names.iter().find(|(name, _)| name == text),
        other => {
            let number = other.as_i64()?;
            names.iter().find(|(_, value)| *value == number)
        }
    };
    found.map(|(name, _)| Value::String((*name).to_owned()))
}

fn lookup<'a>(body: &'a Value, path: &str) -> Option<&'a Value> {
    path.split('.')
        .try_fold(body, |value, name| value.get(name))
}

fn insert_path(body: &mut Map<String, Value>, path: &str, value: Value) {
    match path.split_once('.') {
        None => {
            body.insert(path.to_owned(), value);
        }
        Some((head, rest)) => {
            let child = body
                .entry(head.to_owned())
                .or_insert_with(|| Value::Object(Map::new()));
            if let Value::Object(child) = child {
                insert_path(child, rest, value);
            }
        }
    }
}

/// An archive uuid in its canonical form, lower case with dashes; the archive writes it so, and
/// a reader accepts any case of it.
pub(crate) fn canonical_uuid(text: &str) -> Option<String> {
    (text.len() == 36)
        .then(|| Uuid::parse_str(text).ok())
        .flatten()
        .map(|id| id.hyphenated().to_string())
}

/// An archive record's name for a refusal: its `publicId` when it is a uuid, its `id` when it is
/// an integer, else its position in the part. Never the raw value, which may be anything.
pub(crate) fn archive_label(record: &Value, position: Option<usize>) -> String {
    if let Some(id) = record
        .get("publicId")
        .and_then(Value::as_str)
        .and_then(canonical_uuid)
    {
        return id;
    }
    if let Some(number) = record.get("id").filter(|id| id.is_i64() || id.is_u64()) {
        return number.to_string();
    }
    position.map_or_else(|| "?".to_owned(), |position| format!("#{position}"))
}

/// The record's id for a refusal: its uuid or number only, so the reason holds no record data.
fn record_label(body: &Value) -> String {
    match body.get("id").or_else(|| body.get("number")) {
        Some(Value::String(text)) => {
            Uuid::parse_str(text).map_or_else(|_| "?".to_owned(), |id| id.hyphenated().to_string())
        }
        Some(Value::Number(number)) if number.is_i64() || number.is_u64() => number.to_string(),
        _ => "?".to_owned(),
    }
}

/// The record's id without dashes, the API's `{publicId:N}`.
fn simple_id(body: &Value) -> Result<String, ArchiveError> {
    body.get("id")
        .and_then(Value::as_str)
        .and_then(|id| Uuid::parse_str(id).ok())
        .map(|id| id.simple().to_string())
        .ok_or_else(|| ArchiveError::new(format!("record {} has no id", record_label(body))))
}

/// An attachment's file in the archive: `attachments/{publicId:N}/{safeFileName}`.
pub(crate) fn attachment_path(body: &Value) -> Result<String, ArchiveError> {
    let name = body
        .get("fileName")
        .and_then(Value::as_str)
        .unwrap_or_default();
    Ok(format!(
        "attachments/{}/{}",
        simple_id(body)?,
        safe_file_name(name)
    ))
}

/// The API's `SafeFileName`: the last segment of the name, either slash a separator, with the
/// characters a Linux file name cannot hold replaced; never empty, `.` or `..`.
pub(crate) fn safe_file_name(value: &str) -> String {
    let replaced = value.replace('\\', "/");
    let name = replaced
        .rsplit('/')
        .next()
        .unwrap_or_default()
        .replace('\0', "_");
    if name.trim().is_empty() || name == "." || name == ".." {
        "attachment".to_owned()
    } else {
        name
    }
}

/// The HTTP host's `Trim().ToUpperInvariant()`, as the core matches names
/// (`classification::normalize_name`).
fn normalize_name(name: &str) -> String {
    crate::classification::normalize_name(name)
}

/// The API's `RedactSensitiveValues`: an object member whose name looks secret is replaced by
/// `[redacted]`, at any depth.
fn redact(value: &mut Value) {
    match value {
        Value::Object(object) => {
            for (name, child) in object.iter_mut() {
                if sensitive_name(name) {
                    *child = Value::String("[redacted]".to_owned());
                } else {
                    redact(child);
                }
            }
        }
        Value::Array(items) => items.iter_mut().for_each(redact),
        _ => {}
    }
}

fn sensitive_name(name: &str) -> bool {
    let name: String = name
        .chars()
        .filter(|character| character.is_alphanumeric())
        .flat_map(char::to_lowercase)
        .collect();
    ["password", "secret", "token", "credential", "recoverycode"]
        .iter()
        .any(|marker| name.contains(marker))
}

#[cfg(test)]
mod tests {
    use serde_json::{Value, json};

    use super::{RESTORED_PARTS, Rule, from_archive_record, part_named, to_archive_record};

    fn parse(text: &str) -> Value {
        serde_json::from_str(text).unwrap()
    }

    /// One record of each restored resource as a restore leaves it: the body and the fields kept
    /// aside. The profile and an attachment's file are checked apart: the profile restores its
    /// name and currency only, and a file travels beside its record.
    fn samples() -> Vec<(&'static str, &'static str, Value, Option<Value>)> {
        vec![
            (
                "financial-accounts",
                "accounts",
                parse(
                    r#"{"id":"00000005-0000-4000-8000-000000000001","name":"Checking",
                    "institution":"Bank One","accountType":1,"currencyCode":"BRL",
                    "openingBalance":1000.5,"isDeleted":false,
                    "createdAt":"2026-07-12T12:00:00+00:00","updatedAt":"2026-07-12T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null, "normalizedName": "CHECKING"})),
            ),
            (
                "credit-cards",
                "credit-cards",
                parse(
                    r#"{"id":"00000006-0000-4000-8000-000000000001","name":"Gold","issuer":"Visa",
                    "lastFourDigits":"1234","closingDay":10,"dueDay":20,"creditLimit":5000.0,
                    "currencyCode":"BRL","isDeleted":true,
                    "createdAt":"2026-07-12T12:00:00+00:00","updatedAt":"2026-07-13T12:00:00+00:00"}"#,
                ),
                Some(json!({
                    "deletionCascadeId": "00000090-0000-4000-8000-000000000002",
                    "normalizedName": "GOLD"
                })),
            ),
            (
                "credit-card-statements",
                "statements",
                parse(
                    r#"{"id":"00000007-0000-4000-8000-000000000001",
                    "creditCardId":"00000006-0000-4000-8000-000000000001",
                    "periodStart":"2026-08-11","periodEnd":"2026-09-10","closingDate":"2026-09-10",
                    "dueDate":"2026-09-20","previousBalance":0.0,"paymentsReceived":0.0,
                    "foreignTaxTotal":1.25,"otherEntries":0,"status":2,
                    "settlementTransactionId":null,"isDeleted":false,
                    "purchaseTotal":100.0,"amountDue":101.25,
                    "createdAt":"2026-08-11T12:00:00+00:00","updatedAt":"2026-09-08T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null})),
            ),
            (
                "investments",
                "investments",
                parse(
                    r#"{"id":"00000008-0000-4000-8000-000000000001","instrument":"Treasury 2030",
                    "institution":null,"investmentType":1,"currencyCode":"BRL","isDeleted":false,
                    "createdAt":"2026-07-12T12:00:00+00:00","updatedAt":"2026-07-12T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null, "normalizedInstrument": "TREASURY 2030"})),
            ),
            (
                "investment-movements",
                "investment-movements",
                parse(
                    r#"{"id":"00000009-0000-4000-8000-000000000001",
                    "investmentId":"00000008-0000-4000-8000-000000000001","movementType":3,
                    "amount":12.3456,"occurredOn":"2026-08-01","isDeleted":false,
                    "createdAt":"2026-08-01T12:00:00+00:00","updatedAt":"2026-08-01T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null})),
            ),
            (
                "investment-valuations",
                "investment-valuations",
                parse(
                    r#"{"id":"00000010-0000-4000-8000-000000000001",
                    "investmentId":"00000008-0000-4000-8000-000000000001","value":1050.75,
                    "valuedOn":"2026-08-31","isDeleted":false,
                    "createdAt":"2026-08-31T12:00:00+00:00","updatedAt":"2026-08-31T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null})),
            ),
            (
                "transactions",
                "transactions",
                parse(
                    r#"{"id":"00000011-0000-4000-8000-000000000001","amount":42.1,
                    "appliedRate":5.12345678,"categoryId":"00000002-0000-4000-8000-000000000002",
                    "counterpartyId":"00000004-0000-4000-8000-000000000001","creditCardId":null,
                    "currencyCode":"BRL","description":"Weekly market","direction":1,
                    "financialAccountId":"00000005-0000-4000-8000-000000000001",
                    "importedRecordId":1,"installmentNumber":null,"installmentPlanId":null,
                    "isLateArriving":false,"isManuallyCorrected":true,"isPossibleDuplicate":false,
                    "isReconciled":true,"occurredOn":"2026-07-28","originalAmount":8.22,
                    "originalCurrencyCode":"USD","rateDate":"2026-07-27",
                    "recurringTransactionId":null,"sourceType":3,"statementId":null,
                    "tagIds":["00000003-0000-4000-8000-000000000001",
                        "00000003-0000-4000-8000-000000000002"],
                    "isDeleted":true,"createdAt":"2026-07-28T12:00:00+00:00",
                    "updatedAt":"2026-07-29T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": "00000090-0000-4000-8000-000000000001"})),
            ),
            (
                "transfers",
                "transfers",
                parse(
                    r#"{"id":"00000012-0000-4000-8000-000000000001","appliedRate":null,
                    "inboundTransactionId":"00000011-0000-4000-8000-000000000008",
                    "outboundTransactionId":"00000011-0000-4000-8000-000000000007",
                    "rateDate":null,"isDeleted":false,
                    "createdAt":"2026-08-29T12:00:00+00:00","updatedAt":"2026-08-29T12:00:00+00:00"}"#,
                ),
                Some(json!({
                    "deletionCascadeId": null,
                    "inboundInvestmentMovementId": "00000009-0000-4000-8000-000000000005"
                })),
            ),
            (
                "installment-plans",
                "installment-plans",
                parse(
                    r#"{"id":"00000013-0000-4000-8000-000000000001",
                    "creditCardId":"00000006-0000-4000-8000-000000000001","installmentCount":3,
                    "purchasedOn":"2026-08-20","totalAmount":300.0,"isDeleted":false,
                    "createdAt":"2026-08-20T12:00:00+00:00","updatedAt":"2026-08-20T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null})),
            ),
            (
                "recurring-transactions",
                "recurring-transactions",
                parse(
                    r#"{"id":"00000014-0000-4000-8000-000000000001","amount":1500.0,
                    "categoryId":"00000002-0000-4000-8000-000000000001","counterpartyId":null,
                    "creditCardId":null,"currencyCode":"BRL","description":"Rent","direction":1,
                    "endsOn":null,"financialAccountId":"00000005-0000-4000-8000-000000000001",
                    "frequency":2,"lastMaterializedOn":"2026-09-01","startsOn":"2026-07-01",
                    "isDeleted":false,"createdAt":"2026-07-01T12:00:00+00:00",
                    "updatedAt":"2026-09-01T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null})),
            ),
            (
                "categories",
                "categories",
                parse(
                    r#"{"id":"00000002-0000-4000-8000-000000000002","name":"Groceries",
                    "parentId":"00000002-0000-4000-8000-000000000001","isDeleted":false,
                    "createdAt":"2026-06-12T12:00:00+00:00","updatedAt":"2026-06-12T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null, "normalizedName": "GROCERIES"})),
            ),
            (
                "tags",
                "tags",
                parse(
                    r#"{"id":"00000003-0000-4000-8000-000000000001","name":"Food","isDeleted":false,
                    "createdAt":"2026-06-12T12:00:00+00:00","updatedAt":"2026-06-12T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null, "normalizedName": "FOOD"})),
            ),
            (
                "counterparties",
                "counterparties",
                parse(
                    r#"{"id":"00000004-0000-4000-8000-000000000001","name":"Market","isDeleted":false,
                    "createdAt":"2026-06-12T12:00:00+00:00","updatedAt":"2026-06-12T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null, "normalizedName": "MARKET"})),
            ),
            (
                "budgets",
                "budgets",
                parse(
                    r#"{"id":"00000015-0000-4000-8000-000000000001","amount":800.0,
                    "currencyCode":"BRL","includeDescendants":true,"periodStart":"2026-09-01",
                    "periodType":1,"categoryIds":["00000002-0000-4000-8000-000000000001",
                        "00000002-0000-4000-8000-000000000002"],
                    "isDeleted":false,"createdAt":"2026-09-01T12:00:00+00:00",
                    "updatedAt":"2026-09-01T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null})),
            ),
            (
                "goals",
                "goals",
                parse(
                    r#"{"id":"00000016-0000-4000-8000-000000000001","name":"Trip",
                    "currencyCode":"BRL","targetAmount":10000.0,"targetDate":"2027-06-30",
                    "accountIds":["00000005-0000-4000-8000-000000000002"],
                    "investmentIds":["00000008-0000-4000-8000-000000000001"],"isDeleted":false,
                    "createdAt":"2026-09-01T12:00:00+00:00","updatedAt":"2026-09-01T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null})),
            ),
            (
                "attachments",
                "attachments",
                parse(
                    r#"{"id":"00000019-0000-4000-8000-000000000001",
                    "transactionId":"00000011-0000-4000-8000-000000000001","fileName":"receipt.pdf",
                    "contentType":"application/pdf","sizeInBytes":11,"isDeleted":false,
                    "createdAt":"2026-07-28T12:00:00+00:00","updatedAt":"2026-07-28T12:00:00+00:00"}"#,
                ),
                Some(json!({"deletionCascadeId": null, "storageKey": "attachments/seed/one"})),
            ),
            (
                "import-jobs",
                "import-jobs",
                parse(
                    r#"{"id":"00000018-0000-4000-8000-000000000002","kind":"/api/imports/pluggy",
                    "status":3,"progress":100,"failureReason":null,
                    "request":{"periodEnd":"2026-08-11","periodStart":"2026-08-01"},
                    "createdAt":"2026-08-06T12:00:00+00:00","updatedAt":"2026-08-07T12:00:00+00:00"}"#,
                ),
                Some(json!({
                    "connectionId": "00000017-0000-4000-8000-000000000001",
                    "duplicateCount": 0, "importedCount": 1, "rejectedCount": 0,
                    "sourceType": "Pluggy"
                })),
            ),
            (
                "imported-records",
                "imported-records",
                parse(
                    r#"{"number":1,"importJobId":"00000018-0000-4000-8000-000000000001",
                    "rawPayload":"{\"amount\":\"42.10\",\"description\":\"Market\"}",
                    "externalId":"excel-row-1","outcome":1,"rejectionReason":null,"amount":42.1,
                    "occurredOn":"2026-07-28"}"#,
                ),
                None,
            ),
        ]
    }

    #[test]
    fn given_each_resource_when_mapped_there_and_back_then_identical() {
        let samples = samples();
        let mapped: Vec<&str> = samples.iter().map(|(part, ..)| *part).collect();
        for part in RESTORED_PARTS.iter().filter(|part| **part != "profile") {
            assert!(mapped.contains(part), "no sample of {part}");
        }
        for (part, resource, body, extra) in samples {
            let record = to_archive_record(resource, &body, extra.as_ref())
                .unwrap_or_else(|error| panic!("{part}: {error}"));
            let (back_resource, back_body, back_extra) = from_archive_record(part, &record)
                .unwrap_or_else(|error| panic!("{part}: {error}"));

            // A derived figure is recomputed by the builder, never stored.
            let mut body = body;
            for field in part_named(part).unwrap().fields {
                if matches!(field.rule, Rule::Derived) {
                    body.as_object_mut().unwrap().remove(field.name);
                }
            }
            assert_eq!(resource, back_resource, "{part}");
            assert_eq!(body, back_body, "{part}: {record}");
            assert_eq!(extra, back_extra, "{part}: {record}");
        }
    }

    #[test]
    fn given_restored_statement_when_archived_then_totals_come_from_the_body_not_the_extra() {
        let statement = parse(
            r#"{"id":"00000007-0000-4000-8000-000000000001",
            "creditCardId":"00000006-0000-4000-8000-000000000001",
            "periodStart":"2026-08-11","periodEnd":"2026-09-10","closingDate":"2026-09-10",
            "dueDate":"2026-09-20","previousBalance":0,"paymentsReceived":0,
            "foreignTaxTotal":0,"otherEntries":0,"status":1,"settlementTransactionId":null,
            "purchaseTotal":30,"amountDue":30,"isDeleted":false,
            "createdAt":"2026-08-11T12:00:00Z","updatedAt":"2026-09-08T12:00:00Z"}"#,
        );
        let frozen = json!({"deletionCascadeId": null, "purchaseTotal": "999.0",
            "amountDue": "999.0"});

        let record = to_archive_record("statements", &statement, Some(&frozen)).unwrap();

        assert_eq!("30", record["purchaseTotal"]);
        assert_eq!("30", record["amountDue"]);
        let (_, body, extra) = from_archive_record("credit-card-statements", &record).unwrap();
        assert_eq!(None, body.get("purchaseTotal"));
        assert_eq!(None, body.get("amountDue"));
        assert_eq!(Some(json!({"deletionCascadeId": null})), extra);
    }

    #[test]
    fn given_upper_case_uuid_when_archived_then_written_lower_case_with_dashes() {
        let tag = parse(
            r#"{"id":"C0000003-0000-4000-8000-0000000000AB","name":"Food","isDeleted":false,
            "createdAt":"2026-07-28T12:00:00Z","updatedAt":"2026-07-28T12:00:00Z"}"#,
        );

        let record = to_archive_record("tags", &tag, None).unwrap();

        assert_eq!("c0000003-0000-4000-8000-0000000000ab", record["publicId"]);
    }

    #[test]
    fn given_profile_when_mapped_there_and_back_then_name_and_currency_restored() {
        let profile = json!({
            "id": "00000001-0000-4000-8000-000000000001", "displayName": "Owner",
            "displayCurrencyCode": "USD", "createdAt": "2026-06-12T12:00:00+00:00",
            "updatedAt": "2026-06-12T12:00:00+00:00"
        });

        let record = to_archive_record("profile", &profile, None).unwrap();
        let (resource, body, extra) = from_archive_record("profile", &record).unwrap();

        assert_eq!(
            json!({
                "createdAt": "2026-06-12T12:00:00+00:00", "deletionCascadeId": null,
                "displayCurrencyCode": "USD", "displayName": "Owner", "email": null,
                "externalSubject": null, "isDeleted": false,
                "publicId": "00000001-0000-4000-8000-000000000001",
                "updatedAt": "2026-06-12T12:00:00+00:00"
            }),
            record
        );
        assert_eq!("profile", resource);
        assert_eq!(
            json!({"displayName": "Owner", "displayCurrencyCode": "USD"}),
            body
        );
        assert_eq!(None, extra);
    }

    #[test]
    fn given_profile_without_display_currency_when_archived_then_core_default_written() {
        let profile = json!({
            "id": "00000001-0000-4000-8000-000000000001", "displayName": "Owner",
            "displayCurrencyCode": null, "createdAt": "2026-06-12T12:00:00Z",
            "updatedAt": "2026-06-12T12:00:00Z"
        });

        let record = to_archive_record("profile", &profile, None).unwrap();

        assert_eq!("BRL", record["displayCurrencyCode"]);
    }

    fn core_category(deleted: bool) -> Value {
        json!({
            "id": "c0000002-0000-4000-8000-000000000001", "name": "  Café ß ",
            "parentId": null, "isDeleted": deleted,
            "createdAt": "2026-06-12T12:00:00.0000000Z", "updatedAt": "2026-06-13T12:00:00.0000000Z"
        })
    }

    #[test]
    fn given_record_the_core_soft_deleted_when_archived_then_its_own_id_is_the_cascade() {
        let record = to_archive_record("categories", &core_category(true), None).unwrap();

        assert_eq!(true, record["isDeleted"]);
        assert_eq!(
            "c0000002-0000-4000-8000-000000000001",
            record["deletionCascadeId"]
        );
    }

    #[test]
    fn given_restored_cascade_when_the_core_restored_the_record_then_no_cascade_is_written() {
        let extra = json!({
            "deletionCascadeId": "00000090-0000-4000-8000-000000000001",
            "normalizedName": "CAFÉ ß"
        });

        let live = to_archive_record("categories", &core_category(false), Some(&extra)).unwrap();
        let deleted = to_archive_record("categories", &core_category(true), Some(&extra)).unwrap();

        assert_eq!(Value::Null, live["deletionCascadeId"]);
        assert_eq!(
            "00000090-0000-4000-8000-000000000001",
            deleted["deletionCascadeId"]
        );
    }

    #[test]
    fn given_record_the_core_created_when_archived_then_normalized_name_is_computed() {
        let record = to_archive_record("categories", &core_category(false), None).unwrap();

        assert_eq!("CAFÉ ß", record["normalizedName"]);
        assert_eq!(Value::Null, record["deletionCascadeId"]);
        assert!(
            record.get("userId").is_none(),
            "the builder writes the owner"
        );
    }

    #[test]
    fn given_money_finer_than_the_api_stores_when_archived_then_rounded_half_away_from_zero() {
        let transaction = parse(
            r#"{"id":"c0000011-0000-4000-8000-000000000001","amount":0.00005,
            "appliedRate":5.123456785,"categoryId":"c0000002-0000-4000-8000-000000000001",
            "currencyCode":"BRL","direction":1,
            "financialAccountId":"c0000005-0000-4000-8000-000000000001",
            "occurredOn":"2026-07-28","originalAmount":"-1.23455","sourceType":1,
            "isDeleted":false,"createdAt":"2026-07-28T12:00:00Z","updatedAt":"2026-07-28T12:00:00Z"}"#,
        );

        let record = to_archive_record("transactions", &transaction, None).unwrap();

        assert_eq!("0.0001", record["amount"]);
        assert_eq!("5.12345679", record["appliedRate"]);
        assert_eq!("-1.2346", record["originalAmount"]);
    }

    #[test]
    fn given_core_transaction_with_unset_flags_when_archived_then_defaults_are_written() {
        let transaction = parse(
            r#"{"id":"c0000011-0000-4000-8000-000000000001","amount":19.9,
            "categoryId":"c0000002-0000-4000-8000-000000000001","currencyCode":"BRL",
            "direction":2,"financialAccountId":"c0000005-0000-4000-8000-000000000001",
            "occurredOn":"2026-07-28","sourceType":1,"counterparty":"Shop","tags":[],
            "tagIds":["c0000003-0000-4000-8000-000000000002","c0000003-0000-4000-8000-000000000001"],
            "isTransfer":true,"transferId":"c0000012-0000-4000-8000-000000000001",
            "isDeleted":false,"createdAt":"2026-07-28T12:00:00Z","updatedAt":"2026-07-28T12:00:00Z"}"#,
        );

        let record = to_archive_record("transactions", &transaction, None).unwrap();

        assert_eq!(false, record["isReconciled"]);
        assert_eq!(Value::Null, record["statementId"]);
        assert_eq!("Earning", record["direction"]);
        assert_eq!("Manual", record["sourceType"]);
        assert_eq!(
            json!([
                "c0000003-0000-4000-8000-000000000001",
                "c0000003-0000-4000-8000-000000000002"
            ]),
            record["tagsIds"]
        );
        for derived in [
            "counterparty",
            "tags",
            "tagIds",
            "isTransfer",
            "transferId",
            "id",
        ] {
            assert!(record.get(derived).is_none(), "{derived} is not archived");
        }
    }

    #[test]
    fn given_raw_payload_with_secrets_when_archived_then_they_are_redacted() {
        let imported = parse(
            r#"{"id":"c0000022-0000-4000-8000-000000000001","number":7,
            "importJobId":"c0000018-0000-4000-8000-000000000001",
            "rawPayload":"{\"access_token\":\"T\",\"nested\":{\"password\":\"P\"},\"amount\":\"1\"}",
            "externalId":null,"outcome":3,"rejectionReason":"bad row","amount":null,
            "occurredOn":null}"#,
        );

        let record = to_archive_record("imported-records", &imported, None).unwrap();

        assert_eq!(7, record["id"]);
        assert_eq!(
            json!({"access_token": "[redacted]", "nested": {"password": "[redacted]"},
                "amount": "1"}),
            record["rawPayload"]
        );
        assert_eq!("Rejected", record["outcome"]);
    }

    #[test]
    fn given_core_import_job_when_archived_then_source_and_counts_come_from_the_job() {
        let job = parse(
            r#"{"id":"c0000018-0000-4000-8000-000000000001","kind":"/api/imports/excel",
            "status":3,"progress":100,"failureReason":null,
            "request":{"targetType":1,"periodStart":"2026-07-01","periodEnd":"2026-07-31"},
            "importedCount":2,"duplicateCount":1,"rejectedCount":0,
            "createdAt":"2026-07-27T12:00:00Z","updatedAt":"2026-07-28T12:00:00Z"}"#,
        );

        let record = to_archive_record("import-jobs", &job, None).unwrap();

        assert_eq!(
            json!({
                "connectionId": null, "createdAt": "2026-07-27T12:00:00Z", "duplicateCount": 1,
                "failureReason": null, "importedCount": 2, "periodEnd": "2026-07-31",
                "periodStart": "2026-07-01", "publicId": "c0000018-0000-4000-8000-000000000001",
                "rejectedCount": 0, "sourceType": "Excel", "status": "Completed",
                "updatedAt": "2026-07-28T12:00:00Z"
            }),
            record
        );
    }

    #[test]
    fn given_core_attachment_when_archived_then_path_and_storage_key_are_its_own() {
        let attachment = parse(
            r#"{"id":"c0000019-0000-4000-8000-000000000001",
            "transactionId":"c0000011-0000-4000-8000-000000000001","fileName":"../a\\receipt.pdf",
            "contentType":"application/pdf","sizeInBytes":4,"content":"JVBERg==",
            "isDeleted":false,"createdAt":"2026-07-28T12:00:00Z","updatedAt":"2026-07-28T12:00:00Z"}"#,
        );

        let record = to_archive_record("attachments", &attachment, None).unwrap();

        assert_eq!(
            "attachments/c0000019000040008000000000000001/receipt.pdf",
            record["archivePath"]
        );
        assert_eq!(
            "attachments/c0000019000040008000000000000001",
            record["storageKey"]
        );
        assert!(record.get("content").is_none());
    }

    #[test]
    fn given_bad_values_when_mapped_then_refused_naming_part_and_field() {
        let mut account = parse(
            r#"{"id":"c0000005-0000-4000-8000-000000000001","name":"A","accountType":9,
            "currencyCode":"BRL","openingBalance":1,"isDeleted":false,
            "createdAt":"2026-07-28T12:00:00Z","updatedAt":"2026-07-28T12:00:00Z"}"#,
        );
        let error = to_archive_record("accounts", &account, None).unwrap_err();
        assert!(error.to_string().contains("accountType"), "{error}");
        assert!(
            error
                .to_string()
                .contains("c0000005-0000-4000-8000-000000000001"),
            "{error}"
        );

        // The reason names the field, never its value, which may be anything the record holds.
        account["accountType"] = json!("correct-horse-battery-staple");
        let error = to_archive_record("accounts", &account, None).unwrap_err();
        assert!(!error.to_string().contains("correct-horse"), "{error}");

        account["accountType"] = json!(1);
        let mut record = to_archive_record("accounts", &account, None).unwrap();
        record["openingBalance"] = json!("1e5");
        let error = from_archive_record("financial-accounts", &record).unwrap_err();
        assert!(error.to_string().contains("openingBalance"), "{error}");

        record["openingBalance"] = json!("1");
        record["unknown"] = json!(true);
        let error = from_archive_record("financial-accounts", &record).unwrap_err();
        assert!(error.to_string().contains("unknown"), "{error}");

        record.as_object_mut().unwrap().remove("unknown");
        record["userId"] = json!("00000001-0000-4000-8000-000000000001");
        record["goalIds"] = json!([]);
        assert!(from_archive_record("financial-accounts", &record).is_ok());
        assert!(from_archive_record("audit-entries", &record).is_err());
    }

    #[test]
    fn given_record_with_a_raw_id_when_read_then_the_reason_never_echoes_it() {
        let mut record = to_archive_record(
            "tags",
            &parse(
                r#"{"id":"c0000003-0000-4000-8000-000000000001","name":"Food","isDeleted":false,
                "createdAt":"2026-07-28T12:00:00Z","updatedAt":"2026-07-28T12:00:00Z"}"#,
            ),
            None,
        )
        .unwrap();
        record["publicId"] = json!("correct-horse-battery-staple");

        let error = from_archive_record("tags", &record)
            .unwrap_err()
            .to_string();

        assert!(error.contains("tags"), "{error}");
        assert!(error.contains("publicId"), "{error}");
        assert!(!error.contains("correct-horse"), "{error}");

        // An imported record's id that is not an integer is not echoed either.
        let imported = json!({"amount": null, "externalId": null,
            "importJobId": "00000018-0000-4000-8000-000000000001", "occurredOn": null,
            "outcome": "Imported", "rawPayload": {}, "rejectionReason": null,
            "id": "correct-horse-battery-staple"});
        let error = from_archive_record("imported-records", &imported)
            .unwrap_err()
            .to_string();
        assert!(error.contains("id"), "{error}");
        assert!(!error.contains("correct-horse"), "{error}");
    }

    #[test]
    fn given_upper_case_uuids_when_read_then_stored_lower_case_with_dashes() {
        let record = json!({"contentType": "application/pdf",
            "createdAt": "2026-07-28T12:00:00+00:00", "deletionCascadeId": null,
            "fileName": "receipt.pdf", "isDeleted": false,
            "publicId": "00000019-0000-4000-8000-00000000000A", "sizeInBytes": 3,
            "storageKey": "attachments/seed/one",
            "transactionId": "00000011-0000-4000-8000-00000000000B",
            "updatedAt": "2026-07-28T12:00:00+00:00",
            "archivePath": "attachments/0000001900004000800000000000000A/receipt.pdf"});

        let (_, body, _) = from_archive_record("attachments", &record).unwrap();

        assert_eq!("00000019-0000-4000-8000-00000000000a", body["id"]);
        assert_eq!(
            "00000011-0000-4000-8000-00000000000b",
            body["transactionId"]
        );
    }

    #[test]
    fn given_profile_with_an_unknown_field_when_read_then_refused_naming_it() {
        let record = json!({"createdAt": "2026-06-12T12:00:00+00:00",
            "deletionCascadeId": null, "displayCurrencyCode": "BRL",
            "displayName": "Owner", "email": null, "externalSubject": null,
            "isDeleted": false, "publicId": "00000001-0000-4000-8000-000000000001",
            "updatedAt": "2026-06-12T12:00:00+00:00", "nickname": "x"});

        let error = from_archive_record("profile", &record)
            .unwrap_err()
            .to_string();

        assert!(error.contains("profile"), "{error}");
        assert!(error.contains("nickname"), "{error}");
    }
}
