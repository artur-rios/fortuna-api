use std::collections::{BTreeMap, HashMap};
use std::ffi::{c_char, c_int};
use std::str::FromStr;
use std::sync::OnceLock;

use argon2::Argon2;
use argon2::password_hash::{PasswordVerifier, phc::PasswordHash};
use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use chrono::{DateTime, Datelike, Duration, NaiveDate, Utc};
use rust_decimal::{Decimal, RoundingStrategy};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Number, Value};
use sha2::{Digest, Sha256};
use uuid::Uuid;
use zeroize::Zeroize;

use super::aggregation;
use super::archive_import;
use super::capture::{self, CaptureGuard, CapturedRequest, Role};
use super::classification::{self, CounterpartyLink, CounterpartyRename};
use super::export;
use super::hard_delete;
use super::import;
use super::installment;
use super::materialize;
use super::persistence::{self, DeletionOutcome, LocalAccountCreationError, Refusal};
use super::planning;
use super::projection;
use super::reconcile;
use super::recurrence;
use super::search;
use super::statement::{self, UpdatePlan};
use super::table;
use super::transfer::{self, LegStep};
use super::validation;
use super::{
    AUTHENTICATED, AuthenticateRequest, Core, DataOutput, FORTUNA_STATUS_ACCEPTED,
    FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_CONFLICT, FORTUNA_STATUS_CREATED,
    FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_NOT_FOUND, FORTUNA_STATUS_NOT_IMPLEMENTED,
    FORTUNA_STATUS_NOT_INITIALIZED, FORTUNA_STATUS_OK, FORTUNA_STATUS_PAYLOAD_TOO_LARGE,
    FORTUNA_STATUS_UNAUTHORIZED, INTERNAL_ERROR, INVALID_AUTHENTICATION_REQUEST,
    INVALID_CREDENTIALS, INVALID_JSON, LOCAL_AUTH_DISABLED, NATIVE_OPERATIONS,
    NOT_IMPLEMENTED_OPERATIONS, NOT_INITIALIZED, current_core, hash_secret, read_json, serialize,
    wire_timestamp,
};

const INVALID_TOKEN: &str = "The local authentication token is invalid or expired.";
const INVALID_REQUEST: &str =
    "The request does not contain the route values or body required by this operation.";
const NOT_FOUND: &str = "The requested record was not found.";
const RECOVERY_WARNING: &str = "Store these recovery codes securely. They are shown only once.";
const INVALID_RECOVERY_CODE: &str = "The recovery code is invalid or has already been used.";
const LOCAL_ACCOUNT_EXISTS: &str = "A local account already exists on this installation.";
const IMPORT_EMPTY: &str = "empty";
const IMPORT_REPLACE: &str = "replace";
const IMPORT_MODE_INVALID: &str = "The mode must be empty or replace.";
pub(crate) const IMPORT_ARCHIVE_REQUIRED: &str = "An archive file is required.";
pub(crate) const IMPORT_ARCHIVE_NOT_BASE64: &str = "The archive is not valid base64.";
const IMPORT_NOT_FOUND: &str = "The personal data archive import was not found.";
const IMPORT_RESTORE_FAILED: &str = "The archive could not be restored.";
/// Mirrors `LocalAccountInputLimits` in the HTTP host. Lengths count characters, not bytes.
const NAME_MAXIMUM_LENGTH: usize = 200;
/// `FORTUNA_UPLOAD_MAX_BYTES`'s default, the limit of an attachment's file.
const ATTACHMENT_MAXIMUM_BYTES: usize = 10 * 1024 * 1024;
const ATTACHMENT_CONTENT_TYPES: [&str; 3] = ["application/pdf", "image/jpeg", "image/png"];
const ATTACHMENT_FILE_REQUIRED: &str = "A document file is required.";
/// The route that uploads a transaction's attachment.
const ATTACHMENTS: &str = "/api/transactions/{id}/attachments";
const SECRET_MINIMUM_LENGTH: usize = 8;
/// Bounds the input handed to Argon2 from anonymous requests.
const SECRET_MAXIMUM_LENGTH: usize = 1024;
const AS_OF_OUT_OF_RANGE: &str = "AsOf must be between 1900-01-01 and 2100-12-31.";
const INVALID_PAGE_NUMBER: &str = "PageNumber must be at least 1.";
const INVALID_PAGE_SIZE: &str = "PageSize must be at least 1.";
/// Mirrors the HTTP host: `BaseQuery.PageSize` defaults to 100 and every paginated handler
/// clamps the requested size to `FORTUNA_PAGE_SIZE_MAX`, whose default is also 100.
const DEFAULT_PAGE_SIZE: usize = 100;
const MAXIMUM_PAGE_SIZE: usize = 100;

#[derive(Clone, Copy, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct OperationSpec {
    pub(crate) symbol: &'static str,
    pub(crate) method: &'static str,
    pub(crate) path: &'static str,
    pub(crate) area: &'static str,
    pub(crate) long_running: bool,
    pub(crate) response_schema: &'static str,
}

/// An exported route the native core does not implement, and why.
#[derive(Clone, Copy, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct NotImplementedOperation {
    #[serde(flatten)]
    pub(crate) operation: OperationSpec,
    pub(crate) reason: &'static str,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct OperationRequest {
    #[serde(default)]
    token: String,
    #[serde(default)]
    route: BTreeMap<String, Value>,
    #[serde(default)]
    query: BTreeMap<String, Value>,
    #[serde(default)]
    body: Option<Value>,
    #[serde(flatten)]
    extra: BTreeMap<String, Value>,
}

struct SensitiveValue(Value);

impl Drop for SensitiveValue {
    fn drop(&mut self) {
        zeroize_sensitive(&mut self.0, None);
    }
}

impl Drop for OperationRequest {
    fn drop(&mut self) {
        self.token.zeroize();
        if let Some(body) = self.body.as_mut() {
            zeroize_sensitive(body, None);
        }
        for (key, value) in &mut self.extra {
            zeroize_sensitive(value, Some(key));
        }
    }
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct CapabilitiesOutput<'a> {
    /// Exported routes the native core implements.
    operations: &'a [OperationSpec],
    /// Exported routes that always answer `FORTUNA_STATUS_NOT_IMPLEMENTED`.
    not_implemented: &'a [NotImplementedOperation],
    /// Route families that are deliberately not exported at all.
    unavailable: &'a [UnavailableOperation<'a>],
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct UnavailableOperation<'a> {
    routes: &'a str,
    reason: &'a str,
}

const UNAVAILABLE: &[UnavailableOperation<'_>] = &[
    UnavailableOperation {
        routes: "POST /api/exchange-rates/sync",
        reason: "External exchange-rate synchronization requires a network source.",
    },
    UnavailableOperation {
        routes: "GET /api/data-sources; /api/connections/**",
        reason: "Pluggy discovery, connections, synchronization, reauthentication and revocation require the remote provider.",
    },
    UnavailableOperation {
        routes: "/api/me/consents/**",
        reason: "External-processing consent applies to hosted integrations; local entry and file imports remain offline and ungated.",
    },
    UnavailableOperation {
        routes: "/api/auth/**",
        reason: "Connected identity and credential management require Heimdall.",
    },
    UnavailableOperation {
        routes: "POST /api/local-accounts/password-reset",
        reason: "An offline local account is recovered with its one-time recovery codes.",
    },
    UnavailableOperation {
        routes: "DELETE /api/users/{id}",
        reason: "A single-user offline installation has no instance administrator; its owner uses POST /api/me/erasure.",
    },
    UnavailableOperation {
        routes: "/api/sync/**",
        reason: "Local copies sync with the server; a copy never serves the sync feed itself.",
    },
    UnavailableOperation {
        routes: "GET /healthcheck; GET /healthcheck/detailed",
        reason: "HTTP-host health is represented in-process by fortuna_health.",
    },
];

#[derive(Debug, Serialize)]
struct PaginatedOutput<T: Serialize> {
    data: Vec<T>,
    messages: Vec<String>,
    errors: Vec<String>,
    timestamp: String,
    success: bool,
    #[serde(rename = "pageNumber")]
    page_number: usize,
    #[serde(rename = "pageSize")]
    page_size: usize,
    #[serde(rename = "totalItems")]
    total_items: usize,
    #[serde(rename = "totalPages")]
    total_pages: usize,
}

pub(crate) fn capabilities(request_json: *const c_char) -> (c_int, String) {
    if read_json::<Value>(request_json).is_err() {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    }
    success(
        FORTUNA_STATUS_OK,
        CapabilitiesOutput {
            operations: NATIVE_OPERATIONS,
            not_implemented: NOT_IMPLEMENTED_OPERATIONS,
            unavailable: UNAVAILABLE,
        },
        "Offline capabilities retrieved successfully.",
    )
}

/// The answer of every exported route the native core does not implement: a failure that says
/// so, never a success for work that was not done.
pub(crate) fn not_implemented(operation: NotImplementedOperation) -> (c_int, String) {
    failure(
        FORTUNA_STATUS_NOT_IMPLEMENTED,
        format!(
            "{} {} is not available offline. {}",
            operation.operation.method, operation.operation.path, operation.reason
        ),
    )
}

pub(crate) fn execute(operation: OperationSpec, request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED);
    };
    let Ok(mut request) = read_json::<OperationRequest>(request_json) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    };

    if let Some(refused) =
        super::replica::refuse_server_only(&core, operation.method, operation.path)
    {
        return refused;
    }
    // In a local copy, the writes this call commits are recorded in its outbox entry, until the
    // guard is dropped with the call.
    let _capture = match begin_capture(&core, operation, &request) {
        Ok(capture) => capture,
        Err(response) => return response,
    };
    let response = match (operation.method, operation.path) {
        ("POST", "/api/local-accounts") => create_local_account(&core, &mut request),
        ("GET", "/api/local-accounts/status") => local_account_status(&core),
        ("POST", "/api/local-accounts/authenticate") => authenticate(&core, &mut request),
        ("POST", "/api/local-accounts/recover") => recover_local_account(&core, &mut request),
        ("POST", "/api/local-accounts/recovery-codes/regenerate") => {
            regenerate_recovery_codes(&core, &mut request)
        }
        _ => execute_authenticated(&core, operation, &mut request),
    };
    normalize_decimal_response(operation, response)
}

/// Begins capturing `request` when this core holds a local copy and records `operation` in its
/// outbox (see [`super::replica::captured`]), before the route reads or consumes the request.
fn begin_capture(
    core: &Core,
    operation: OperationSpec,
    request: &OperationRequest,
) -> Result<Option<CaptureGuard>, (c_int, String)> {
    if !super::replica::captured(operation.method, operation.path) {
        return Ok(None);
    }
    match core.store.replica_marker() {
        Ok(Some(_)) => Ok(Some(capture::begin(captured_request(operation, request)))),
        Ok(None) => Ok(None),
        Err(_) => Err(failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR)),
    }
}

/// The request `operation` executes, as its outbox entry replays it: the values the route reads
/// (a missing `body` or route value falls back to the request's top level, as
/// [`request_body`] and [`route_value`] do), an attachment's file apart from its body, and the
/// record the route targets.
fn captured_request(operation: OperationSpec, request: &OperationRequest) -> CapturedRequest {
    let mut body = request.body.clone().or_else(|| {
        (!request.extra.is_empty())
            .then(|| Value::Object(request.extra.clone().into_iter().collect()))
    });
    let mut upload = None;
    let uploads = (operation.method, operation.path) == ("POST", ATTACHMENTS);
    if uploads && let Some(Value::Object(fields)) = body.as_mut() {
        let file: Map<String, Value> = ["fileName", "contentType", "content"]
            .into_iter()
            .map(|name| (name.to_owned(), fields.remove(name).unwrap_or(Value::Null)))
            .collect();
        upload = Some(Value::Object(file));
        if fields.is_empty() {
            body = None;
        }
    }
    // The records a route adds to its parent are not the parent's changes: their base version
    // is not the parent's.
    let adds_to_parent = matches!(
        (operation.method, operation.path),
        (
            "POST",
            "/api/investments/{id}/movements" | "/api/investments/{id}/valuations" | ATTACHMENTS
        )
    );
    let target = if adds_to_parent || !operation.path.contains("{id}") {
        None
    } else {
        route_uuid(request, "id")
    };
    CapturedRequest {
        method: operation.method,
        route: concrete_route(operation.path, request),
        query: Value::Object(request.query.clone().into_iter().collect()),
        body,
        upload,
        target,
    }
}

/// `path` with each `{name}` replaced by the request's route value, an id in its canonical
/// (lowercase, hyphenated) form.
fn concrete_route(path: &str, request: &OperationRequest) -> String {
    let mut route = String::with_capacity(path.len());
    let mut rest = path;
    while let Some((before, after)) = rest.split_once('{') {
        let Some((name, remainder)) = after.split_once('}') else {
            break;
        };
        route.push_str(before);
        match route_value(request, name) {
            Some(Value::String(text)) => match Uuid::parse_str(text) {
                Ok(id) => route.push_str(&id.to_string()),
                Err(_) => route.push_str(text),
            },
            Some(other) => route.push_str(&other.to_string()),
            None => {}
        }
        rest = remainder;
    }
    route.push_str(rest);
    route
}

fn execute_authenticated(
    core: &Core,
    operation: OperationSpec,
    request: &mut OperationRequest,
) -> (c_int, String) {
    let Ok(user_id) = core.authorize(&mut request.token) else {
        return failure(FORTUNA_STATUS_UNAUTHORIZED, INVALID_TOKEN);
    };
    let timestamp = wire_timestamp(Utc::now());

    if operation.path == "/api/me" {
        return match core.store.get_profile(user_id) {
            Ok(Some(profile)) => success(
                FORTUNA_STATUS_OK,
                profile,
                "User profile retrieved successfully.",
            ),
            Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    if operation.path == "/api/me/erasure" {
        let confirmed = request
            .body
            .as_ref()
            .and_then(|body| body.get("confirmation"))
            .and_then(Value::as_str)
            == Some("ERASE");
        if !confirmed {
            return failure(
                FORTUNA_STATUS_BAD_REQUEST,
                "Confirmation must be exactly 'ERASE'.",
            );
        }
        return match core.store.erase_user(user_id, &timestamp) {
            Ok(Some(result)) => success(
                FORTUNA_STATUS_OK,
                result,
                "The user account and all owned data were erased permanently.",
            ),
            Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, "The user was not found."),
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    if operation.path == "/api/currencies" {
        return success(
            FORTUNA_STATUS_OK,
            serde_json::json!({"currencies": supported_currencies()}),
            "Supported currencies retrieved successfully.",
        );
    }
    if operation.path == "/api/currencies/{code}" {
        let Some(code) = route_string(request, "code") else {
            return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
        };
        return supported_currencies()
            .iter()
            .find(|currency| currency["code"].as_str() == Some(&code.to_ascii_uppercase()))
            .map_or_else(
                || failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
                |currency| {
                    success(
                        FORTUNA_STATUS_OK,
                        currency.clone(),
                        "Currency retrieved successfully.",
                    )
                },
            );
    }
    if operation.path == "/api/audit-entries" {
        return match core.store.audit_entries(user_id) {
            Ok(entries) => paginated(entries, request, "Audit entries retrieved successfully."),
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    if operation.path == "/api/me/data-export" {
        return request_personal_archive(core, user_id, &timestamp);
    }
    if operation.path == "/api/me/data-export/{jobId}" {
        return get_personal_archive(core, request, user_id);
    }
    if operation.path == "/api/me/data-import" {
        return request_data_import(core, request, user_id, &timestamp);
    }
    if operation.path == "/api/me/data-import/{jobId}" {
        return get_data_import(core, request, user_id);
    }
    if operation.path == import::EXCEL {
        return import::excel(core, request, user_id, &timestamp);
    }
    if operation.path == import::PDF {
        return import::pdf(core, request, user_id, &timestamp);
    }
    if operation.path == "/api/import-jobs/{id}/retry" {
        return import::retry(core, request, user_id, &timestamp);
    }
    if operation.path.starts_with("/api/import-jobs") {
        return import::read(core, operation.path, request, user_id);
    }
    if operation.path == "/api/exports/{id}" {
        return export_job(core, request, user_id);
    }
    if operation.path == "/api/exchange-rates" && operation.method == "POST" {
        return record_manual_rate(core, request, user_id, &timestamp);
    }
    if operation.path == "/api/exchange-rates/convert" {
        return convert_figure(core, request, user_id);
    }
    if operation.path.starts_with("/api/statements/")
        || operation.path == "/api/credit-cards/{id}/statements"
    {
        return statement::execute(core, operation, request, user_id, &timestamp);
    }
    if operation.path == "/api/exports" {
        return export::execute(core, operation, request, user_id);
    }
    if operation.path == "/api/reports/table" {
        return table::execute(core, operation, request, user_id);
    }
    if matches!(
        operation.path,
        "/api/reports/aggregate" | "/api/reports/drill-down"
    ) {
        return aggregation::execute(core, operation, request, user_id);
    }
    if matches!(
        operation.path,
        "/api/reports/net-position" | "/api/projections/cash-flow" | "/api/projections/commitments"
    ) {
        return projection::execute(core, operation, request, user_id);
    }
    if operation.path == "/api/budgets/{id}/consumption"
        || operation.path == "/api/goals/{id}/progress"
    {
        return planning::execute(core, operation, request, user_id);
    }
    if operation.path == "/api/recurring-transactions/materialize" {
        return materialize::execute(core, operation, request, user_id, &timestamp);
    }
    if operation.path.starts_with("/api/installment-plans") {
        return installment::execute(core, operation, request, user_id, &timestamp);
    }
    if operation.path.starts_with("/api/transfers") {
        return transfer::execute(core, operation, request, user_id, &timestamp);
    }
    if operation.path == reconcile::RECONCILE {
        return reconcile::execute(core, operation, request, user_id, &timestamp);
    }
    execute_record_operation(core, operation, request, user_id, &timestamp)
}

fn request_personal_archive(core: &Core, user_id: Uuid, timestamp: &str) -> (c_int, String) {
    let expires_at = wire_timestamp(Utc::now() + Duration::hours(24));
    let request = serde_json::json!({"expiresAt": expires_at});
    match core
        .store
        .create_job(user_id, "/api/me/data-export", &request, timestamp)
    {
        Ok(job) => {
            let Some(job_id) = job["id"]
                .as_str()
                .and_then(|value| Uuid::parse_str(value).ok())
            else {
                return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
            };
            let store = core.store.clone();
            let expires_at_for_job = expires_at.clone();
            core.spawn_worker(move || {
                let generated_at = wire_timestamp(Utc::now());
                if store
                    .generate_personal_archive(user_id, job_id, &generated_at, &expires_at_for_job)
                    .is_err()
                {
                    let _ =
                        store.fail_personal_archive(user_id, job_id, &wire_timestamp(Utc::now()));
                }
            });
            success(
                FORTUNA_STATUS_ACCEPTED,
                serde_json::json!({
                    "jobId": job_id,
                    "status": 1,
                    "progress": 0,
                    "expiresAt": expires_at
                }),
                "Personal data archive queued successfully.",
            )
        }
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn get_personal_archive(core: &Core, request: &OperationRequest, user_id: Uuid) -> (c_int, String) {
    let Some(job_id) = route_uuid(request, "jobId") else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    match core.store.get_personal_archive(user_id, job_id) {
        Ok(Some(archive)) => {
            let expired = DateTime::parse_from_rfc3339(&archive.expires_at)
                .map(|expires_at| expires_at <= Utc::now())
                .unwrap_or(true);
            if expired {
                return failure(
                    FORTUNA_STATUS_NOT_FOUND,
                    "The personal data archive has expired.",
                );
            }
            let content = archive.content.map(|value| STANDARD.encode(value));
            success(
                FORTUNA_STATUS_OK,
                serde_json::json!({
                    "jobId": job_id,
                    "status": archive.status,
                    "progress": archive.progress,
                    "fileName": if archive.status == 3 {
                        Value::String("fortuna-personal-data.zip".to_owned())
                    } else {
                        Value::Null
                    },
                    "contentType": if archive.status == 3 {
                        Value::String("application/zip".to_owned())
                    } else {
                        Value::Null
                    },
                    "failureReason": archive.failure_reason,
                    "contentBase64": content,
                    "createdAt": archive.created_at,
                    "updatedAt": archive.updated_at,
                    "expiresAt": archive.expires_at
                }),
                "Personal data archive status retrieved successfully.",
            )
        }
        Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// Answers `POST /api/me/data-import` as `RequestPersonalDataImportCommandHandler` does (UC-92):
/// what can be decided at once is, before anything is stored; the archive is then imported by a
/// job, answered by its handle. Natively the archive is the body's base64 `content`.
fn request_data_import(
    core: &Core,
    request: &mut OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let body = take_request_body(request);
    let text = |name: &str| {
        body.as_object().and_then(|object| {
            object
                .get(name)
                .or_else(|| {
                    object
                        .iter()
                        .find(|(key, _)| key.eq_ignore_ascii_case(name))
                        .map(|(_, value)| value)
                })
                .and_then(Value::as_str)
        })
    };
    let encoded = text("content").map(str::trim).unwrap_or_default();
    // The size is known before the archive is decoded, so an oversized one never is.
    let limit = archive_import::archive_limit();
    if encoded.len() / 4 * 3 > limit.saturating_add(2) {
        return failure(FORTUNA_STATUS_PAYLOAD_TOO_LARGE, archive_too_large(limit));
    }
    let mode = text("mode").unwrap_or_default().to_owned();
    let mut errors = Vec::new();
    if mode != IMPORT_EMPTY && mode != IMPORT_REPLACE {
        errors.push(IMPORT_MODE_INVALID.to_owned());
    }
    let given = !encoded.is_empty();
    let content = match STANDARD.decode(encoded) {
        Ok(content) => content,
        Err(_) => {
            errors.push(IMPORT_ARCHIVE_NOT_BASE64.to_owned());
            Vec::new()
        }
    };
    // The base64 text is a third larger than the archive; with an inline worker (the web
    // core) it would otherwise stay alive through the whole restore.
    drop(body);
    if content.is_empty() && !given {
        errors.push(IMPORT_ARCHIVE_REQUIRED.to_owned());
    }
    if !errors.is_empty() {
        return failures(FORTUNA_STATUS_BAD_REQUEST, errors);
    }
    if content.len() > limit {
        return failure(FORTUNA_STATUS_PAYLOAD_TOO_LARGE, archive_too_large(limit));
    }
    match core.store.get_profile(user_id) {
        Ok(Some(_)) => {}
        Ok(None) => return failure(FORTUNA_STATUS_NOT_FOUND, "The user was not found."),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
    let replace = mode == IMPORT_REPLACE;
    let restore = if replace {
        persistence::RestoreMode::Replace
    } else {
        persistence::RestoreMode::Empty
    };
    match core.store.holds_records(user_id) {
        Ok(true) if !replace => {
            return failure(FORTUNA_STATUS_CONFLICT, persistence::ACCOUNT_NOT_EMPTY);
        }
        Ok(_) => {}
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
    // Replace deletes the owner's other jobs; one still running would write into the
    // restored account. The restore checks again in its own transaction.
    if replace {
        match core.store.runs_jobs(user_id) {
            Ok(true) => return failure(FORTUNA_STATUS_CONFLICT, persistence::JOBS_RUNNING),
            Ok(false) => {}
            Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        }
    }
    let job = match core.store.create_job(
        user_id,
        persistence::DATA_IMPORT,
        &serde_json::json!({"mode": mode}),
        timestamp,
    ) {
        Ok(job) => job,
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    let Some(job_id) = job["id"].as_str().and_then(|id| Uuid::parse_str(id).ok()) else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let store = core.store.clone();
    core.spawn_worker(move || run_data_import(&store, user_id, job_id, restore, content));
    success(
        FORTUNA_STATUS_ACCEPTED,
        serde_json::json!({"jobId": job_id, "mode": mode, "status": 1}),
        "The personal data archive import was queued successfully.",
    )
}

pub(crate) fn archive_too_large(limit: usize) -> String {
    format!("The archive exceeds the configured size limit of {limit} bytes.")
}

/// `PersonalDataImportJobHandler`: reads and checks the archive, then restores it in one
/// transaction, or fails the import with the reason. A finished import is readable for as
/// long as a personal-data archive is. A local copy's start (`mode` `Replica`) that fails is
/// undone instead: the core is left as it was before the start, and its job is gone.
pub(crate) fn run_data_import(
    store: &persistence::NativeStore,
    user_id: Uuid,
    job_id: Uuid,
    mode: persistence::RestoreMode,
    content: Vec<u8>,
) {
    let replica = mode == persistence::RestoreMode::Replica;
    let now = || wire_timestamp(Utc::now());
    let expiry = || wire_timestamp(Utc::now() + Duration::hours(24));
    let fail = |reason: &str| {
        if replica {
            // Undone if the store still can be written; otherwise the next initialization
            // undoes it as unfinished.
            let _ = store.discard_replica_start(user_id);
        } else {
            let _ = store.fail_data_import(user_id, job_id, reason, &now(), &expiry());
        }
    };
    if store.begin_data_import(user_id, job_id, &now()).is_err() {
        // Failed if the store still can be written; otherwise the next start fails it as
        // interrupted, with its expiry.
        fail(IMPORT_RESTORE_FAILED);
        return;
    }
    let read_mode = if replica {
        archive_import::ReadMode::Replica
    } else {
        archive_import::ReadMode::Account
    };
    let plan = archive_import::read(&content, &archive_import::ReadLimits::DEFAULT, read_mode);
    drop(content);
    let reason = match plan {
        Err(reason) => reason,
        Ok(plan) => match store.restore_archive(user_id, job_id, plan, mode, &now(), &expiry()) {
            Ok(persistence::RestoreOutcome::Restored) => return,
            Ok(persistence::RestoreOutcome::Refused(reason)) => reason,
            Err(_) => IMPORT_RESTORE_FAILED.to_owned(),
        },
    };
    fail(&reason);
}

/// Answers `GET /api/me/data-import/{jobId}` as `GetPersonalDataImportQueryHandler` does: another
/// user's, an unknown and an expired import are not found.
fn get_data_import(core: &Core, request: &OperationRequest, user_id: Uuid) -> (c_int, String) {
    let Some(job_id) = route_uuid(request, "jobId") else {
        return failure(FORTUNA_STATUS_NOT_FOUND, IMPORT_NOT_FOUND);
    };
    let job = match core.store.get_job(user_id, job_id) {
        Ok(Some(job)) if job["kind"] == persistence::DATA_IMPORT => job,
        Ok(_) => return failure(FORTUNA_STATUS_NOT_FOUND, IMPORT_NOT_FOUND),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    let expires_at = job["request"]["expiresAt"].as_str();
    if expires_at
        .and_then(|at| DateTime::parse_from_rfc3339(at).ok())
        .is_some_and(|at| at <= Utc::now())
    {
        return failure(
            FORTUNA_STATUS_NOT_FOUND,
            "The personal data archive import has expired.",
        );
    }
    let status = job["status"].as_i64().unwrap_or(1);
    success(
        FORTUNA_STATUS_OK,
        serde_json::json!({
            "jobId": job_id,
            "mode": job["request"]["mode"],
            "status": status,
            "counts": if status == 3 { job["request"]["counts"].clone() } else { Value::Null },
            "reason": if status == 4 { job["failureReason"].clone() } else { Value::Null },
            "createdAt": job["createdAt"],
            "updatedAt": job["updatedAt"],
            "expiresAt": expires_at,
        }),
        "The personal data archive import was retrieved successfully.",
    )
}

/// Whether a local account exists, asked before sign-in, as the HTTP host answers it: no name,
/// and hidden where local accounts are off.
fn local_account_status(core: &Core) -> (c_int, String) {
    if !core.local_auth_enabled {
        return failure(FORTUNA_STATUS_NOT_FOUND, LOCAL_AUTH_DISABLED);
    }
    match core.store.local_account_exists() {
        Ok(exists) => success(
            FORTUNA_STATUS_OK,
            serde_json::json!({ "exists": exists }),
            "Local account status retrieved.",
        ),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn create_local_account(core: &Core, request: &mut OperationRequest) -> (c_int, String) {
    if !core.local_auth_enabled {
        return failure(FORTUNA_STATUS_NOT_FOUND, LOCAL_AUTH_DISABLED);
    }
    let body = SensitiveValue(take_request_body(request));
    let Some(display_name) = body
        .0
        .get("displayName")
        .and_then(Value::as_str)
        .map(str::trim)
    else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let Some(secret) = body.0.get("secret").and_then(Value::as_str) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    if display_name.is_empty()
        || display_name.chars().count() > NAME_MAXIMUM_LENGTH
        || !secret_length_is_valid(secret)
    {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    }
    let Ok(secret_hash) = hash_secret(secret) else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let codes = recovery_codes();
    let hashes = codes
        .iter()
        .map(|code| sha256_hex(code))
        .collect::<Vec<_>>();
    let timestamp = wire_timestamp(Utc::now());
    match core
        .store
        .create_local_account(display_name, &secret_hash, &hashes, &timestamp)
    {
        Ok((id, user_id)) => success(
            FORTUNA_STATUS_CREATED,
            serde_json::json!({
                "id": id,
                "userId": user_id,
                "displayName": display_name,
                "storageMode": body.0.get("storageMode").cloned().unwrap_or(Value::Number(1.into())),
                "recoveryCodes": codes,
                "recoveryWarning": RECOVERY_WARNING,
                "createdAt": timestamp,
            }),
            "Local account created successfully.",
        ),
        Err(LocalAccountCreationError::AlreadyExists) => {
            failure(FORTUNA_STATUS_CONFLICT, LOCAL_ACCOUNT_EXISTS)
        }
        Err(LocalAccountCreationError::Store) => {
            failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR)
        }
    }
}

/// Secrets are bounded in characters, as the HTTP host's validators count them.
fn secret_length_is_valid(secret: &str) -> bool {
    (SECRET_MINIMUM_LENGTH..=SECRET_MAXIMUM_LENGTH).contains(&secret.chars().count())
}

/// Recovery codes are issued in upper case; case and surrounding whitespace in user input do
/// not matter, as in the HTTP host's `LocalRecoveryCodeHash.Normalize`.
fn normalize_recovery_code(code: &str) -> String {
    code.trim().to_uppercase()
}

fn authenticate(core: &Core, request: &mut OperationRequest) -> (c_int, String) {
    let mut body = SensitiveValue(take_request_body(request));
    let Ok(mut command) =
        serde_json::from_value::<AuthenticateRequest>(std::mem::take(&mut body.0))
    else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    };
    match core.authenticate(&mut command) {
        Ok(output) => success(FORTUNA_STATUS_OK, output, AUTHENTICATED),
        Err(super::AuthError::Disabled) => failure(FORTUNA_STATUS_NOT_FOUND, LOCAL_AUTH_DISABLED),
        Err(super::AuthError::InvalidRequest) => {
            failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_AUTHENTICATION_REQUEST)
        }
        Err(super::AuthError::InvalidCredentials) => {
            failure(FORTUNA_STATUS_UNAUTHORIZED, INVALID_CREDENTIALS)
        }
        Err(super::AuthError::Internal) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn recover_local_account(core: &Core, request: &mut OperationRequest) -> (c_int, String) {
    if !core.local_auth_enabled {
        return failure(FORTUNA_STATUS_NOT_FOUND, LOCAL_AUTH_DISABLED);
    }
    let body = SensitiveValue(take_request_body(request));
    let Some(name) = body.0.get("name").and_then(Value::as_str).map(str::trim) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let Some(code) = body.0.get("recoveryCode").and_then(Value::as_str) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let Some(new_secret) = body.0.get("newSecret").and_then(Value::as_str) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    if name.is_empty()
        || name.chars().count() > NAME_MAXIMUM_LENGTH
        || !secret_length_is_valid(new_secret)
    {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    }
    // The new secret is hashed before the name is looked up, so an unknown name costs the same
    // Argon2 run as a known one and the response time does not reveal which names exist.
    let Ok(new_hash) = hash_secret(new_secret) else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let Ok(Some(account)) = core.store.find_local_account(name) else {
        return failure(FORTUNA_STATUS_UNAUTHORIZED, INVALID_RECOVERY_CODE);
    };
    // Everything that can fail runs before the one-time code is consumed, so a failure never
    // burns a code without issuing the session that should come with it.
    let Ok(user_id) = Uuid::parse_str(&account.user_id) else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let Some(expires_at) = core.session_expiry() else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let timestamp = wire_timestamp(Utc::now());
    match core.store.consume_recovery_code(
        &account.account_id,
        &sha256_hex(&normalize_recovery_code(code)),
        &new_hash,
        &timestamp,
    ) {
        Ok(Some(remaining)) => {
            let session = core.issue_session(user_id, expires_at);
            success(
                FORTUNA_STATUS_OK,
                serde_json::json!({
                    "token": session.token,
                    "expiresAt": session.expires_at,
                    "remainingRecoveryCodes": remaining,
                }),
                "Local account recovered successfully.",
            )
        }
        Ok(None) => failure(FORTUNA_STATUS_UNAUTHORIZED, INVALID_RECOVERY_CODE),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn regenerate_recovery_codes(core: &Core, request: &mut OperationRequest) -> (c_int, String) {
    if !core.local_auth_enabled {
        return failure(FORTUNA_STATUS_NOT_FOUND, LOCAL_AUTH_DISABLED);
    }
    let Ok(user_id) = core.authorize(&mut request.token) else {
        return failure(FORTUNA_STATUS_UNAUTHORIZED, INVALID_TOKEN);
    };
    let body = SensitiveValue(take_request_body(request));
    let Some(secret) = body
        .0
        .get("secret")
        .and_then(Value::as_str)
        .filter(|secret| secret.chars().count() <= SECRET_MAXIMUM_LENGTH)
    else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let Ok(Some(account)) = core.store.find_local_account_by_user(user_id) else {
        return failure(FORTUNA_STATUS_NOT_FOUND, LOCAL_AUTH_DISABLED);
    };
    let verified = PasswordHash::new(&account.secret_hash)
        .ok()
        .is_some_and(|hash| {
            Argon2::default()
                .verify_password(secret.as_bytes(), &hash)
                .is_ok()
        });
    if !verified {
        return failure(
            FORTUNA_STATUS_UNAUTHORIZED,
            "The local account secret is invalid.",
        );
    }
    let codes = recovery_codes();
    let hashes = codes
        .iter()
        .map(|code| sha256_hex(code))
        .collect::<Vec<_>>();
    match core.store.replace_recovery_codes(
        &account.account_id,
        &hashes,
        &wire_timestamp(Utc::now()),
    ) {
        Ok(()) => success(
            FORTUNA_STATUS_OK,
            serde_json::json!({"recoveryCodes": codes, "recoveryWarning": RECOVERY_WARNING}),
            "Local account recovery codes regenerated successfully.",
        ),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn execute_record_operation(
    core: &Core,
    operation: OperationSpec,
    request: &mut OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let resource = resource_for(operation.path);
    let id = route_uuid(request, "id");
    let include_deleted = query_bool(request, "includeDeleted");

    if operation.method == "GET" && operation.path == "/api/transactions" {
        return search::search_transactions(core, request, user_id);
    }
    if operation.method == "GET" && !operation.path.contains("{id}") {
        // DeletedOnly, as the HTTP host offers it on these two lists, narrows to the
        // soft-deleted records whatever IncludeDeleted says.
        let deleted_only = matches!(operation.path, "/api/accounts" | "/api/transactions")
            && query_bool(request, "DeletedOnly");
        return match core
            .store
            .list_records(user_id, resource, include_deleted || deleted_only)
        {
            Ok(mut records) => {
                if deleted_only {
                    records.retain(|record| record["isDeleted"].as_bool().unwrap_or(false));
                }
                match with_reference_names(core, user_id, resource, records) {
                    Ok(records) => list_result(operation, records, request),
                    Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
                }
            }
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    if operation.method == "POST" && !operation.path.contains("{id}") {
        let mut body = request_body(request);
        if resource == "transactions" {
            transfer::drop_leg_fields(&mut body);
            statement::drop_assignment_fields(&mut body);
            installment::drop_member_fields(&mut body);
            materialize::drop_occurrence_fields(&mut body);
            reconcile::drop_import_fields(&mut body);
        } else if resource == "recurring-transactions" {
            materialize::drop_marker(&mut body);
        }
        if let Err(response) = validate(resource, &body, true) {
            return response;
        }
        if resource == "counterparties" {
            return create_counterparty(core, operation, &body, user_id, timestamp);
        }
        let created = if classification::names_counterparty(resource) {
            let link = match classification::counterparty_link(&mut body, true) {
                Ok(link) => link,
                Err((status, error)) => return failure(status, error),
            };
            core.store.write(user_id, timestamp, |records| {
                classification::apply_counterparty_link(records, &mut body, link)?;
                if resource == "transactions" {
                    statement::assign(records, &mut body)?;
                }
                records.insert(Role::Id, resource, body)
            })
        } else {
            core.store.create_record(user_id, resource, body, timestamp)
        };
        let created = created.and_then(|record| named(core, user_id, resource, record));
        return match created {
            Ok(record) => success(
                FORTUNA_STATUS_CREATED,
                project_payload(operation.response_schema, &record),
                format!("{} created successfully.", operation.area),
            ),
            Err(_) => failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST),
        };
    }
    let Some(id) = id else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };

    if operation.method == "GET" && operation.path.ends_with("/{id}") {
        let found = core
            .store
            .get_record(user_id, resource, id, include_deleted)
            .and_then(|record| {
                record
                    .map(|record| named(core, user_id, resource, record))
                    .transpose()
            });
        return match found {
            Ok(Some(record)) => {
                // A local copy holds an attachment's file only once it was downloaded.
                if resource == "attachments" && record.get("content").is_none_or(Value::is_null) {
                    match core.store.replica_marker() {
                        Ok(Some(_)) => {
                            return crate::replica::refusal(
                                FORTUNA_STATUS_NOT_FOUND,
                                crate::replica::ATTACHMENT_NOT_DOWNLOADED,
                            );
                        }
                        Ok(None) => {}
                        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
                    }
                }
                success(
                    FORTUNA_STATUS_OK,
                    project_payload(operation.response_schema, &record),
                    format!("{} retrieved successfully.", operation.area),
                )
            }
            Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    if operation.method == "PUT" {
        let mut body = request_body(request);
        if let Err(error) = keep_immutable_fields(resource, &mut body) {
            return failure(FORTUNA_STATUS_BAD_REQUEST, error);
        }
        if let Err(response) = validate(resource, &body, false) {
            return response;
        }
        if resource == "recurring-transactions" {
            materialize::drop_marker(&mut body);
        }
        if resource == "transactions" {
            transfer::drop_leg_fields(&mut body);
            statement::drop_assignment_fields(&mut body);
            installment::drop_member_fields(&mut body);
            materialize::drop_occurrence_fields(&mut body);
            reconcile::drop_import_fields(&mut body);
            let refusal =
                transfer::leg_update_refusal(core, user_id, id, &body).and_then(|refusal| {
                    match refusal {
                        Some(refusal) => Ok(Some(refusal)),
                        None => installment::member_update_refusal(core, user_id, id, &body),
                    }
                });
            match refusal {
                Ok(None) => {}
                Ok(Some(error)) => return failure(FORTUNA_STATUS_BAD_REQUEST, error),
                Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
            }
        }
        if resource == "counterparties" {
            return rename_counterparty(core, operation, &body, user_id, id, timestamp);
        }
        let updated = if classification::names_counterparty(resource) {
            let link = match classification::counterparty_link(&mut body, false) {
                Ok(link) => link,
                Err((status, error)) => return failure(status, error),
            };
            core.store.write(user_id, timestamp, |records| {
                // A transaction's statement plan commits with its update, or neither does.
                if resource == "transactions" {
                    match statement::plan_update(records, id, &body)? {
                        UpdatePlan::Keep => {}
                        UpdatePlan::Frozen => return Ok(Err(statement::TRANSACTION_FROZEN)),
                        UpdatePlan::Assign(statement_id, late) => {
                            body["statementId"] = Value::String(statement_id.to_string());
                            body["isLateArriving"] = Value::Bool(late);
                        }
                    }
                }
                // Nothing, not even a counterparty, is created for a record that is not live.
                if matches!(link, CounterpartyLink::Unchanged) {
                    return records.update_with(resource, id, |_| body).map(Ok);
                }
                let live = records
                    .records(resource, false)?
                    .iter()
                    .any(|record| persistence::record_id(record) == Some(id));
                if !live {
                    return Ok(Ok(None));
                }
                classification::apply_counterparty_link(records, &mut body, link)?;
                records.update_with(resource, id, |_| body).map(Ok)
            })
        } else {
            core.store
                .update_record(user_id, resource, id, body, timestamp)
                .map(Ok)
        };
        let updated = updated.and_then(|updated| match updated {
            Ok(Some(record)) => {
                named(core, user_id, resource, record).map(|record| Ok(Some(record)))
            }
            other => Ok(other),
        });
        return match updated {
            Ok(Ok(Some(record))) => success(
                FORTUNA_STATUS_OK,
                project_payload(operation.response_schema, &record),
                format!("{} updated successfully.", operation.area),
            ),
            Ok(Ok(None)) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
            Ok(Err(frozen)) => failure(FORTUNA_STATUS_CONFLICT, frozen),
            Err(_) => failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST),
        };
    }
    if operation.method == "DELETE"
        && (operation.path.ends_with("/{id}") || operation.path.ends_with("/hard"))
    {
        let hard = operation.path.ends_with("/hard");
        let step = if hard {
            LegStep::HardDelete
        } else {
            LegStep::Delete
        };
        return match lifecycle(core, user_id, resource, id, step, timestamp) {
            Ok(DeletionOutcome::Changed) => success(
                FORTUNA_STATUS_OK,
                serde_json::json!({"id": id, "isDeleted": true, "hardDeleted": hard}),
                format!("{} deleted successfully.", operation.area),
            ),
            Ok(DeletionOutcome::NotFound) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
            Ok(DeletionOutcome::NotSoftDeleted) => failure(
                FORTUNA_STATUS_CONFLICT,
                soft_deletion_required(resource, SoftDeletionStep::HardDelete),
            ),
            Ok(DeletionOutcome::Frozen) => {
                failure(FORTUNA_STATUS_CONFLICT, statement::TRANSACTION_FROZEN)
            }
            Ok(DeletionOutcome::Referenced(refusal)) => {
                failure(FORTUNA_STATUS_CONFLICT, still_referenced(resource, refusal))
            }
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    if operation.method == "POST" && operation.path.ends_with("/restore") {
        return match lifecycle(core, user_id, resource, id, LegStep::Restore, timestamp) {
            Ok(DeletionOutcome::Changed) => success(
                FORTUNA_STATUS_OK,
                serde_json::json!({"id": id, "isDeleted": false, "hardDeleted": false}),
                format!("{} restored successfully.", operation.area),
            ),
            Ok(DeletionOutcome::NotFound) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
            Ok(DeletionOutcome::NotSoftDeleted) => failure(
                FORTUNA_STATUS_CONFLICT,
                soft_deletion_required(resource, SoftDeletionStep::Restore),
            ),
            Ok(DeletionOutcome::Frozen) => {
                failure(FORTUNA_STATUS_CONFLICT, statement::TRANSACTION_FROZEN)
            }
            Ok(DeletionOutcome::Referenced(refusal)) => {
                failure(FORTUNA_STATUS_CONFLICT, still_referenced(resource, refusal))
            }
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    nested_operation(core, operation, request, user_id, id, timestamp)
}

/// Takes a lifecycle `step` on record `id` of `resource`; a transfer leg takes the other leg and
/// its transfer with it (UC-35 AF-01).
fn lifecycle(
    core: &Core,
    user_id: Uuid,
    resource: &str,
    id: Uuid,
    step: LegStep,
    timestamp: &str,
) -> Result<DeletionOutcome, persistence::StoreError> {
    if resource == "transactions" {
        if let Some(outcome) = transfer::leg_lifecycle(core, user_id, id, step, timestamp)? {
            return Ok(outcome);
        }
        if let Some(outcome) = installment::member_lifecycle(core, user_id, id, step, timestamp)? {
            return Ok(outcome);
        }
        // As `EfTransactionStore`: not found, then not soft-deleted, then a settled statement.
        let refusal = core.store.read(user_id, |records| {
            let Some(transaction) = records.get("transactions", id)? else {
                return Ok(Some(DeletionOutcome::NotFound));
            };
            let deleted = transaction["isDeleted"].as_bool().unwrap_or(false);
            if !matches!(step, LegStep::Delete) && !deleted {
                return Ok(Some(DeletionOutcome::NotSoftDeleted));
            }
            Ok(statement::frozen(records, &[transaction])?.then_some(DeletionOutcome::Frozen))
        })?;
        if let Some(outcome) = refusal {
            return Ok(outcome);
        }
    }
    let deleted = match step {
        LegStep::Delete => true,
        LegStep::Restore => false,
        LegStep::HardDelete => {
            return core.store.write(user_id, timestamp, |records| {
                hard_delete::hard_delete(records, resource, id)
            });
        }
    };
    core.store
        .set_deleted(user_id, resource, id, deleted, timestamp)
}

fn nested_operation(
    core: &Core,
    operation: OperationSpec,
    request: &mut OperationRequest,
    user_id: Uuid,
    parent_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    match (operation.method, operation.path) {
        ("POST", "/api/categories/{id}/reassign") => {
            return classification::reassign_category_transactions(
                core, request, user_id, parent_id, timestamp,
            );
        }
        ("POST", "/api/counterparties/{id}/merge") => {
            return classification::merge_counterparties(
                core, request, user_id, parent_id, timestamp,
            );
        }
        ("GET", "/api/counterparties/{id}/suggested-category") => {
            return classification::suggest_category(core, user_id, parent_id);
        }
        _ => {}
    }
    // The HTTP host validates a file before it looks for the transaction it is for.
    let attachment_body = if operation.method == "POST" && operation.path == ATTACHMENTS {
        match attachment_upload(request_body(request)) {
            Ok(body) => Some(body),
            Err(errors) => return failures(FORTUNA_STATUS_BAD_REQUEST, errors),
        }
    } else {
        None
    };
    let parent_resource = resource_for(operation.path);
    let Ok(Some(parent)) = core
        .store
        .get_record(user_id, parent_resource, parent_id, false)
    else {
        return failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND);
    };
    let action = operation.path.rsplit('/').next().unwrap_or("operation");
    if operation.method == "GET" && action == "balance" {
        let as_of = match query_string(request, "asOf") {
            None => Utc::now().date_naive(),
            Some(value) => match NaiveDate::parse_from_str(&value, "%Y-%m-%d") {
                Ok(date) if (1900..=2100).contains(&date.year()) => date,
                _ => return failure(FORTUNA_STATUS_BAD_REQUEST, AS_OF_OUT_OF_RANGE),
            },
        };
        let Ok(transactions) = core.store.list_records(user_id, "transactions", false) else {
            return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
        };
        let balance = account_balance(&parent, &transactions, as_of);
        return success(
            FORTUNA_STATUS_OK,
            serde_json::json!({
                "id": parent_id,
                "balance": decimal_number(balance),
                "currencyCode": parent.get("currencyCode").cloned().unwrap_or(Value::Null),
                "asOf": as_of.to_string(),
            }),
            "Financial account balance retrieved successfully.",
        );
    }
    if operation.method == "GET" {
        let child_resource = child_resource(parent_resource, action);
        // A list row is the output schema's, which for an attachment has no file: only a
        // read of one attachment carries it. The store filters by parent and leaves the
        // content out in SQL, so listing one transaction's attachments reads no other
        // transaction's rows and no file into memory.
        let omitted = (child_resource == "attachments").then_some("content");
        return match core.store.list_children(
            user_id,
            &child_resource,
            parent_key(parent_resource),
            parent_id,
            omitted,
            false,
        ) {
            Ok(records) => paginated(
                records
                    .into_iter()
                    .map(|record| {
                        if child_resource == "attachments" {
                            return project_payload("AttachmentOutput", &record);
                        }
                        record
                    })
                    .collect(),
                request,
                "Related records retrieved successfully.",
            ),
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    if operation.path.contains("/tags/{tagId}") {
        let Some(tag_id) = route_uuid(request, "tagId") else {
            return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
        };
        let tag = tag_id.to_string();
        let add = operation.method == "POST";
        let remove = operation.method == "DELETE";
        // The tag list is read and rewritten inside the store's write transaction, so
        // concurrent assignments to one transaction cannot overwrite each other.
        return match core.store.update_record_with(
            user_id,
            parent_resource,
            parent_id,
            timestamp,
            |current| {
                let mut tags = current
                    .get("tagIds")
                    .and_then(Value::as_array)
                    .cloned()
                    .unwrap_or_default();
                if add && !tags.iter().any(|value| value.as_str() == Some(&tag)) {
                    tags.push(Value::String(tag.clone()));
                } else if remove {
                    tags.retain(|value| value.as_str() != Some(&tag));
                }
                serde_json::json!({ "tagIds": tags })
            },
        ) {
            Ok(Some(_)) => success(
                FORTUNA_STATUS_OK,
                serde_json::json!({"transactionId": parent_id, "tagId": tag_id}),
                "Transaction tags updated successfully.",
            ),
            _ => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    }
    let child_resource = child_resource(parent_resource, action);
    let mut body = attachment_body.unwrap_or_else(|| request_body(request));
    if !body.is_object() {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    }
    body.as_object_mut().expect("object").insert(
        parent_key(parent_resource).to_owned(),
        Value::String(parent_id.to_string()),
    );
    match core
        .store
        .create_record(user_id, &child_resource, body, timestamp)
    {
        Ok(record) => success(
            FORTUNA_STATUS_CREATED,
            project_payload(operation.response_schema, &record),
            "Related record created successfully.",
        ),
        Err(_) => failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST),
    }
}

/// `GET /api/exports/{id}`: exports are delivered at once offline, so only a job an earlier
/// version queued can be read, as it was left.
fn export_job(core: &Core, request: &OperationRequest, user_id: Uuid) -> (c_int, String) {
    let Some(id) = route_uuid(request, "id") else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    // The export route sees only export jobs, as in the HTTP host, where jobs of each kind have
    // their own table; any other kind is indistinguishable from missing.
    match core.store.get_job(user_id, id) {
        Ok(Some(job))
            if job["kind"]
                .as_str()
                .is_some_and(|kind| kind.starts_with("/api/exports")) =>
        {
            success(
                FORTUNA_STATUS_OK,
                export_job_output(job),
                "Operation job retrieved successfully.",
            )
        }
        Ok(_) => failure(FORTUNA_STATUS_NOT_FOUND, NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// The balance of `account` on `as_of`, by the HTTP host's `AccountBalanceCalculator`: before the
/// UTC day the account was opened it is the opening balance; from then on it adds every movement
/// of the live `transactions` dated on or before `as_of`.
pub(crate) fn account_balance(
    account: &Value,
    transactions: &[Value],
    as_of: NaiveDate,
) -> Decimal {
    let opening_balance = account
        .get("openingBalance")
        .and_then(value_decimal)
        .unwrap_or(Decimal::ZERO);
    if record_date(account, "createdAt").is_some_and(|opened| as_of < opened) {
        return opening_balance;
    }
    let account_id = account["id"]
        .as_str()
        .and_then(|id| Uuid::parse_str(id).ok());
    transactions
        .iter()
        .filter(|transaction| {
            transaction["financialAccountId"]
                .as_str()
                .and_then(|value| Uuid::parse_str(value).ok())
                == account_id
        })
        .filter(|transaction| {
            record_date(transaction, "occurredOn").is_none_or(|occurred| occurred <= as_of)
        })
        .fold(opening_balance, |total, transaction| {
            let amount = transaction
                .get("amount")
                .and_then(value_decimal)
                .unwrap_or(Decimal::ZERO);
            if transaction["direction"].as_i64() == Some(1) {
                total - amount
            } else {
                total + amount
            }
        })
}

fn export_job_output(job: Value) -> Value {
    serde_json::json!({
        "id": job["id"],
        "jobId": job["id"],
        "status": job["status"],
        "format": job["request"].get("format").cloned().unwrap_or(Value::Number(1.into())),
        "rowCount": 0,
        "fileName": Value::Null,
        "contentType": Value::Null,
        "failureReason": job["failureReason"],
        "progress": job["progress"],
        "createdAt": job["createdAt"],
        "updatedAt": job["updatedAt"],
        "expiresAt": Value::Null,
    })
}

fn record_manual_rate(
    core: &Core,
    request: &OperationRequest,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let body = request_body(request);
    let Some(base) = body
        .get("baseCurrencyCode")
        .and_then(Value::as_str)
        .map(|value| value.trim().to_ascii_uppercase())
    else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let Some(quote) = body
        .get("quoteCurrencyCode")
        .and_then(Value::as_str)
        .map(|value| value.trim().to_ascii_uppercase())
    else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let Some(rate) = decimal_field(&body, "rate").filter(|rate| *rate > Decimal::ZERO) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let Some(rate_date) = body.get("rateDate").and_then(Value::as_str) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    if base == quote || !currency_supported(&base) || !currency_supported(&quote) {
        return failure(
            FORTUNA_STATUS_BAD_REQUEST,
            "The exchange-rate currencies are invalid or unsupported.",
        );
    }
    let existing = core
        .store
        .list_records(user_id, "exchange-rates", false)
        .unwrap_or_default()
        .into_iter()
        .find(|record| {
            record["baseCurrencyCode"] == base
                && record["quoteCurrencyCode"] == quote
                && record["rateDate"] == rate_date
        });
    let replaced = existing.is_some();
    let storage = serde_json::json!({
        "baseCurrencyCode": base,
        "quoteCurrencyCode": quote,
        "rate": decimal_number(rate),
        "rateDate": rate_date,
        "source": 2,
    });
    let stored = if let Some(existing) = existing {
        let Some(id) = existing["id"]
            .as_str()
            .and_then(|value| Uuid::parse_str(value).ok())
        else {
            return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
        };
        core.store
            .update_record(user_id, "exchange-rates", id, storage, timestamp)
    } else {
        core.store
            .create_record(user_id, "exchange-rates", storage, timestamp)
            .map(Some)
    };
    if !matches!(stored, Ok(Some(_))) {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    }
    success(
        if replaced {
            FORTUNA_STATUS_OK
        } else {
            FORTUNA_STATUS_CREATED
        },
        serde_json::json!({
            "baseCurrencyCode": base,
            "quoteCurrencyCode": quote,
            "rate": decimal_number(rate),
            "rateDate": rate_date,
            "source": 2,
            "replacedExisting": replaced,
            "takesPrecedence": true,
        }),
        if replaced {
            "Manual exchange rate replaced and continues to take precedence for the pair and date."
        } else {
            "Manual exchange rate recorded and now takes precedence for the pair and date."
        },
    )
}

fn convert_figure(core: &Core, request: &OperationRequest, user_id: Uuid) -> (c_int, String) {
    let body = request
        .body
        .as_ref()
        .cloned()
        .unwrap_or_else(|| Value::Object(Map::new()));
    let display_code = body
        .get("displayCurrencyCode")
        .and_then(Value::as_str)
        .map(|value| value.trim().to_ascii_uppercase())
        .or_else(|| {
            core.store
                .get_profile(user_id)
                .ok()
                .flatten()
                .and_then(|profile| profile["displayCurrency"].as_str().map(str::to_owned))
        });
    let Some(display_code) = display_code else {
        return failure(FORTUNA_STATUS_NOT_FOUND, "The user profile was not found.");
    };
    if !currency_supported(&display_code) {
        return failure(
            FORTUNA_STATUS_BAD_REQUEST,
            "The display currency is not supported.",
        );
    }
    let Some(figure_date) = body.get("figureDate").and_then(Value::as_str) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let Some(amounts) = body.get("amounts").and_then(Value::as_array) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
    };
    let mut source_groups = BTreeMap::<String, Decimal>::new();
    for item in amounts {
        let Some(code) = item
            .get("currencyCode")
            .and_then(Value::as_str)
            .map(|value| value.trim().to_ascii_uppercase())
        else {
            return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
        };
        let Some(amount) = decimal_field(item, "amount") else {
            return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_REQUEST);
        };
        if !currency_supported(&code) {
            return failure(
                FORTUNA_STATUS_BAD_REQUEST,
                format!("Currency '{code}' is not supported."),
            );
        }
        *source_groups.entry(code).or_default() += amount;
    }
    let rates = core
        .store
        .list_records(user_id, "exchange-rates", false)
        .unwrap_or_default();
    let digits = currency_minor_units(&display_code);
    let mut groups = Vec::new();
    let mut total = Decimal::ZERO;
    let mut fully_converted = true;
    for (code, source_amount) in source_groups {
        if code == display_code {
            let converted = source_amount
                .round_dp_with_strategy(digits, RoundingStrategy::MidpointAwayFromZero);
            total += converted;
            groups.push(serde_json::json!({
                "sourceCurrencyCode": code,
                "sourceAmount": decimal_number(source_amount),
                "displayAmount": decimal_number(converted),
                "appliedRate": null,
                "rateDate": null,
                "rateSource": null,
                "unconvertedReason": null,
            }));
            continue;
        }
        let selected = rates
            .iter()
            .filter(|rate| {
                rate["baseCurrencyCode"] == code
                    && rate["quoteCurrencyCode"] == display_code
                    && rate["rateDate"]
                        .as_str()
                        .is_some_and(|date| date <= figure_date)
            })
            .max_by_key(|rate| rate["rateDate"].as_str().unwrap_or_default());
        if let Some(rate_record) = selected {
            let Some(rate) = decimal_field(rate_record, "rate") else {
                return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
            };
            let converted = (source_amount * rate)
                .round_dp_with_strategy(digits, RoundingStrategy::MidpointAwayFromZero);
            total += converted;
            groups.push(serde_json::json!({
                "sourceCurrencyCode": code,
                "sourceAmount": decimal_number(source_amount),
                "displayAmount": decimal_number(converted),
                "appliedRate": decimal_number(rate),
                "rateDate": rate_record["rateDate"],
                "rateSource": rate_record["source"],
                "unconvertedReason": null,
            }));
        } else {
            fully_converted = false;
            groups.push(serde_json::json!({
                "sourceCurrencyCode": code,
                "sourceAmount": decimal_number(source_amount),
                "displayAmount": null,
                "appliedRate": null,
                "rateDate": null,
                "rateSource": null,
                "unconvertedReason": "No applicable exchange rate is available.",
            }));
        }
    }
    success(
        FORTUNA_STATUS_OK,
        serde_json::json!({
            "displayCurrencyCode": display_code,
            "figureDate": figure_date,
            "total": fully_converted.then(|| decimal_number(total)),
            "isFullyConverted": fully_converted,
            "groups": groups,
        }),
        if fully_converted {
            "Figures converted successfully."
        } else {
            "Figures were partially converted."
        },
    )
}

pub(crate) fn request_body(request: &OperationRequest) -> Value {
    request
        .body
        .clone()
        .unwrap_or_else(|| Value::Object(request.extra.clone().into_iter().collect()))
}

fn take_request_body(request: &mut OperationRequest) -> Value {
    request
        .body
        .take()
        .unwrap_or_else(|| Value::Object(std::mem::take(&mut request.extra).into_iter().collect()))
}

fn route_value<'a>(request: &'a OperationRequest, name: &str) -> Option<&'a Value> {
    request.route.get(name).or_else(|| request.extra.get(name))
}

fn route_string(request: &OperationRequest, name: &str) -> Option<String> {
    route_value(request, name)
        .and_then(Value::as_str)
        .map(str::to_owned)
}

pub(crate) fn route_uuid(request: &OperationRequest, name: &str) -> Option<Uuid> {
    route_string(request, name).and_then(|value| Uuid::parse_str(&value).ok())
}

/// The query value `name` carries, under its own name or with a lower-case first letter.
pub(crate) fn query_value<'a>(request: &'a OperationRequest, name: &str) -> Option<&'a Value> {
    request
        .query
        .get(name)
        .or_else(|| request.query.get(&lower_first(name)))
}

pub(crate) fn query_bool(request: &OperationRequest, name: &str) -> bool {
    request
        .query
        .get(name)
        .or_else(|| request.query.get(&lower_first(name)))
        .or_else(|| request.extra.get(name))
        .and_then(Value::as_bool)
        .unwrap_or(false)
}

pub(crate) fn query_string(request: &OperationRequest, name: &str) -> Option<String> {
    request
        .query
        .get(name)
        .or_else(|| request.query.get(&lower_first(name)))
        .and_then(Value::as_str)
        .map(str::to_owned)
}

fn lower_first(value: &str) -> String {
    let mut characters = value.chars();
    characters
        .next()
        .map(|first| first.to_ascii_lowercase().to_string() + characters.as_str())
        .unwrap_or_default()
}

/// The fields an update body carries but may not change, by resource, each with the message the
/// HTTP host's update validator answers a value with (UC-13, UC-32 AF-03, BR-08). In validator
/// order, so the first refused field names the same error the HTTP host lists first.
const IMMUTABLE_UPDATE_FIELDS: &[(&str, &[(&str, &str)])] = &[
    (
        "accounts",
        &[
            (
                "ownerId",
                "OwnerId cannot be changed after account creation.",
            ),
            (
                "currencyCode",
                "CurrencyCode cannot be changed after account creation.",
            ),
            (
                "openingBalance",
                "OpeningBalance cannot be changed after account creation.",
            ),
        ],
    ),
    (
        "credit-cards",
        &[(
            "currencyCode",
            "CurrencyCode cannot be changed after card creation.",
        )],
    ),
    (
        "investments",
        &[(
            "currencyCode",
            "CurrencyCode cannot be changed after investment creation.",
        )],
    ),
    (
        "transactions",
        &[
            ("financialAccountId", TRANSACTION_TARGET_IMMUTABLE),
            ("creditCardId", TRANSACTION_TARGET_IMMUTABLE),
            (
                "currencyCode",
                "CurrencyCode cannot be supplied; the transaction currency is fixed by its target.",
            ),
            ("ownerId", OWNER_FIXED),
        ],
    ),
    ("recurring-transactions", &[("ownerId", OWNER_FIXED)]),
];

const TRANSACTION_TARGET_IMMUTABLE: &str =
    "FinancialAccountId and CreditCardId cannot be supplied; the transaction target is fixed.";
const OWNER_FIXED: &str = "OwnerId cannot be supplied; ownership is fixed.";

/// Holds an update `body` to the fields of `resource` it may change. The HTTP host requires
/// each [`IMMUTABLE_UPDATE_FIELDS`] entry to be null and never reads it, so a value is refused
/// with its message, and a null is dropped here: merged, it would clear the stored value the
/// HTTP host keeps.
fn keep_immutable_fields(resource: &str, body: &mut Value) -> Result<(), &'static str> {
    let Some(object) = body.as_object_mut() else {
        return Ok(());
    };
    let fields = IMMUTABLE_UPDATE_FIELDS
        .iter()
        .find(|(name, _)| *name == resource)
        .map_or(&[][..], |(_, fields)| fields);
    if let Some((_, error)) = fields
        .iter()
        .find(|(field, _)| object.get(*field).is_some_and(|value| !value.is_null()))
    {
        return Err(error);
    }
    for (field, _) in fields {
        object.remove(*field);
    }
    Ok(())
}

fn create_counterparty(
    core: &Core,
    operation: OperationSpec,
    body: &Value,
    user_id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let name = match classification::counterparty_name(body) {
        Ok(name) => name,
        Err((status, error)) => return failure(status, error),
    };
    match core.store.write(user_id, timestamp, |records| {
        classification::create_counterparty(records, name)
    }) {
        Ok((record, reused)) => success(
            if reused {
                FORTUNA_STATUS_OK
            } else {
                FORTUNA_STATUS_CREATED
            },
            project_payload(operation.response_schema, &record),
            if reused {
                classification::COUNTERPARTY_REUSED.to_owned()
            } else {
                format!("{} created successfully.", operation.area)
            },
        ),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

fn rename_counterparty(
    core: &Core,
    operation: OperationSpec,
    body: &Value,
    user_id: Uuid,
    id: Uuid,
    timestamp: &str,
) -> (c_int, String) {
    let name = match classification::counterparty_name(body) {
        Ok(name) => name,
        Err((status, error)) => return failure(status, error),
    };
    match core.store.write(user_id, timestamp, |records| {
        classification::rename_counterparty(records, id, name)
    }) {
        Ok(CounterpartyRename::Renamed(record)) => success(
            FORTUNA_STATUS_OK,
            project_payload(operation.response_schema, &record),
            format!("{} updated successfully.", operation.area),
        ),
        Ok(outcome) => classification::rename_refusal(&outcome),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// The referenced records whose names a transaction or recurring rule answers with, as the HTTP
/// host's projections: `(id field, name field, resource)`. A deleted reference keeps its name.
const REFERENCE_NAMES: &[(&str, &str, &str)] = &[
    ("categoryId", "categoryName", "categories"),
    ("counterpartyId", "counterpartyName", "counterparties"),
    ("financialAccountId", "financialAccountName", "accounts"),
    ("creditCardId", "creditCardName", "credit-cards"),
];

/// Fills the names of the records each of `records` references and, for a recurring rule, its
/// next occurrences (#201). Only transactions and recurring rules carry them; the response schema
/// drops any field it does not list.
pub(crate) fn with_reference_names(
    core: &Core,
    user_id: Uuid,
    resource: &str,
    mut records: Vec<Value>,
) -> Result<Vec<Value>, persistence::StoreError> {
    if !classification::names_counterparty(resource) || records.is_empty() {
        return Ok(records);
    }
    for (id_field, name_field, referenced) in REFERENCE_NAMES {
        let names: HashMap<String, Value> = core
            .store
            .list_records(user_id, referenced, true)?
            .into_iter()
            .filter_map(|record| {
                Some((
                    record["id"].as_str()?.to_lowercase(),
                    record["name"].clone(),
                ))
            })
            .collect();
        for record in records.iter_mut() {
            let name = record[*id_field]
                .as_str()
                .and_then(|id| names.get(&id.to_lowercase()))
                .cloned()
                .unwrap_or(Value::Null);
            if let Some(object) = record.as_object_mut() {
                object.insert((*name_field).to_owned(), name);
            }
        }
    }
    if resource == "transactions" {
        // As the HTTP host: a transaction is in its holding's currency unless it named one.
        let mut currencies = HashMap::new();
        for holding in ["accounts", "credit-cards"] {
            for record in core.store.list_records(user_id, holding, true)? {
                if let (Some(id), Some(code)) =
                    (record["id"].as_str(), record["currencyCode"].as_str())
                {
                    currencies.insert(id.to_lowercase(), code.trim().to_ascii_uppercase());
                }
            }
        }
        for record in records.iter_mut() {
            let named = record["currencyCode"]
                .as_str()
                .map(|code| code.trim().to_ascii_uppercase())
                .filter(|code| !code.is_empty());
            let code = named.or_else(|| {
                ["financialAccountId", "creditCardId"]
                    .iter()
                    .find_map(|field| {
                        record[*field]
                            .as_str()
                            .and_then(|id| currencies.get(&id.to_lowercase()).cloned())
                    })
            });
            if let (Some(code), Some(object)) = (code, record.as_object_mut()) {
                object.insert("currencyCode".to_owned(), Value::String(code));
            }
        }
    }
    if resource == "recurring-transactions" {
        let today = Utc::now().date_naive();
        for record in records.iter_mut() {
            let next = recurrence::next_occurrences(record, today);
            if let Some(object) = record.as_object_mut() {
                object.insert("nextOccurrences".to_owned(), next);
            }
        }
    }
    Ok(records)
}

fn named(
    core: &Core,
    user_id: Uuid,
    resource: &str,
    record: Value,
) -> Result<Value, persistence::StoreError> {
    Ok(with_reference_names(core, user_id, resource, vec![record])?
        .pop()
        .unwrap_or(Value::Null))
}

/// Holds a create (`creating`) or update body to the HTTP host's validator for `resource`, answering
/// 400 with every message it fails.
fn validate(resource: &str, body: &Value, creating: bool) -> Result<(), (c_int, String)> {
    let errors = match resource {
        "transactions" => validation::transaction_errors(body, creating, Utc::now().date_naive()),
        _ => return Ok(()),
    };
    if errors.is_empty() {
        Ok(())
    } else {
        Err((
            FORTUNA_STATUS_BAD_REQUEST,
            serialize(&DataOutput::<Value>::failures(errors)),
        ))
    }
}

#[derive(Clone, Copy)]
enum SoftDeletionStep {
    Restore,
    HardDelete,
}

/// The HTTP host's message for restoring or erasing a record that is not soft-deleted, by
/// resource (its `*Messages.RestoreRequiresSoftDeletion` and `HardDeleteRequiresSoftDeletion`).
fn soft_deletion_required(resource: &str, step: SoftDeletionStep) -> &'static str {
    use SoftDeletionStep::{HardDelete, Restore};
    match (resource, step) {
        ("accounts", Restore) => {
            "Financial account must be soft-deleted before it can be restored."
        }
        ("accounts", HardDelete) => {
            "Financial account must be soft-deleted before permanent deletion."
        }
        ("categories", Restore) => "Only a soft-deleted category can be restored.",
        ("categories", HardDelete) => {
            "A category must be soft-deleted before it can be permanently deleted."
        }
        ("credit-cards", Restore) => "Credit card must be soft-deleted before it can be restored.",
        ("credit-cards", HardDelete) => {
            "Credit card must be soft-deleted before permanent deletion."
        }
        ("investments", Restore) => "Investment must be soft-deleted before it can be restored.",
        ("investments", HardDelete) => "Investment must be soft-deleted before permanent deletion.",
        ("transactions", Restore) => "Transaction must be soft-deleted before it can be restored.",
        ("transactions", HardDelete) => {
            "Transaction must be soft-deleted before permanent deletion."
        }
        ("attachments", _) => {
            "The attachment must be soft-deleted before it can be permanently deleted."
        }
        (_, Restore) => "The record must be soft-deleted before it can be restored.",
        (_, HardDelete) => "The record must be soft-deleted before permanent deletion.",
    }
}

/// The `409` a hard delete gets while other records need the record, in the HTTP host's words
/// for `resource` (its `*Messages.HardDeleteHasLiveTransactions`, `HardDeleteHasLiveGoal` and
/// `HardDeleteHasDependents`).
fn still_referenced(resource: &str, refusal: Refusal) -> &'static str {
    let live_transactions = refusal == Refusal::LiveTransactions;
    match resource {
        "categories" if live_transactions => {
            "The category cannot be permanently deleted while live transactions reference it. \
             Reassign them first."
        }
        "categories" => {
            "The category cannot be permanently deleted while budgets, live transfers, \
             installment plans or statement settlements still reference it."
        }
        "accounts" if live_transactions => {
            "Financial account cannot be permanently deleted while live transactions reference it."
        }
        "accounts" => {
            "Financial account cannot be permanently deleted while goals, recurring transactions, \
             connections, live transfers or statement settlements still reference it."
        }
        "credit-cards" if live_transactions => {
            "Credit card cannot be permanently deleted while live transactions reference it."
        }
        "credit-cards" => {
            "Credit card cannot be permanently deleted while recurring transactions, connections, \
             live transfers or installment plans still reference it."
        }
        "investments" if refusal == Refusal::LiveGoal => {
            "Investment cannot be permanently deleted while a live goal references it."
        }
        "investments" => {
            "Investment cannot be permanently deleted while deleted goals or live transfers still \
             reference it."
        }
        _ => "The record cannot be permanently deleted while other records still reference it.",
    }
}

fn resource_for(path: &str) -> &str {
    path.trim_start_matches("/api/")
        .split('/')
        .next()
        .unwrap_or("records")
}

fn child_resource(parent: &str, child: &str) -> String {
    match (parent, child) {
        ("transactions", "attachments") => "attachments".to_owned(),
        ("investments", "movements") => "investment-movements".to_owned(),
        ("investments", "valuations") => "investment-valuations".to_owned(),
        ("credit-cards", "statements") => "statements".to_owned(),
        _ => format!("{parent}-{child}"),
    }
}

fn parent_key(parent: &str) -> &str {
    match parent {
        "transactions" => "transactionId",
        "investments" => "investmentId",
        "credit-cards" => "creditCardId",
        _ => "parentId",
    }
}

/// The calendar day of a `yyyy-MM-dd` date or a wire timestamp field.
fn record_date(record: &Value, name: &str) -> Option<NaiveDate> {
    let value = record.get(name)?.as_str()?;
    NaiveDate::parse_from_str(value.get(..10)?, "%Y-%m-%d").ok()
}

fn decimal_field(body: &Value, name: &str) -> Option<Decimal> {
    body.get(name).and_then(value_decimal)
}

pub(crate) fn value_decimal(value: &Value) -> Option<Decimal> {
    Decimal::from_str(
        value
            .as_str()
            .unwrap_or_else(|| value.as_number().map_or("", |number| number.as_str())),
    )
    .ok()
}

pub(crate) fn decimal_number(value: Decimal) -> Number {
    Number::from_str(&value.normalize().to_string()).expect("decimal is a JSON number")
}

/// The currency the core falls back to where nothing names one: the display currency archived
/// for a profile without one, and a card's when an imported statement summary is checked.
pub(crate) const DEFAULT_CURRENCY: &str = "BRL";

pub(crate) fn currency_supported(code: &str) -> bool {
    supported_currencies()
        .iter()
        .any(|currency| currency["code"].as_str() == Some(code))
}

pub(crate) fn currency_minor_units(code: &str) -> u32 {
    supported_currencies()
        .iter()
        .find(|currency| currency["code"].as_str() == Some(code))
        .and_then(|currency| currency["minorUnitDigits"].as_u64())
        .unwrap_or(2) as u32
}

fn recovery_codes() -> Vec<String> {
    (0..10)
        .map(|_| {
            let value = Uuid::new_v4().simple().to_string().to_ascii_uppercase();
            format!(
                "{}-{}-{}-{}",
                &value[0..4],
                &value[4..8],
                &value[8..12],
                &value[12..16]
            )
        })
        .collect()
}

fn sha256_hex(value: &str) -> String {
    Sha256::digest(value.as_bytes())
        .iter()
        .map(|byte| format!("{byte:02X}"))
        .collect()
}

fn supported_currencies() -> &'static Vec<Value> {
    static CURRENCIES: OnceLock<Vec<Value>> = OnceLock::new();
    CURRENCIES.get_or_init(|| {
        let source: Value = serde_json::from_str(include_str!(
            "../../../src/Infrastructure/ArturRios.Fortuna.Data/Seeding/iso_4217.json"
        ))
        .expect("checked-in ISO 4217 reference data");
        let zero_minor_units = [
            "BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "PYG", "RWF", "UGX", "UYI",
            "VND", "VUV", "XAF", "XAU", "XBA", "XBB", "XBC", "XBD", "XDR", "XOF", "XPD", "XPF",
            "XPT", "XSU", "XTS", "XUA", "XXX",
        ];
        let three_minor_units = ["BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND"];
        source["4217"]
            .as_array()
            .expect("ISO 4217 array")
            .iter()
            .map(|currency| {
                let code = currency["alpha_3"].as_str().expect("currency code");
                let minor_unit_digits = if code == "CLF" {
                    4
                } else if three_minor_units.contains(&code) {
                    3
                } else if zero_minor_units.contains(&code) {
                    0
                } else {
                    2
                };
                serde_json::json!({
                    "code": code,
                    "name": currency["name"],
                    "minorUnitDigits": minor_unit_digits,
                })
            })
            .collect()
    })
}

fn zeroize_sensitive(value: &mut Value, key: Option<&str>) {
    let sensitive = key.is_some_and(|key| {
        let key = key.to_ascii_lowercase();
        key.contains("secret")
            || key.contains("password")
            || key.contains("token")
            || key.contains("recoverycode")
    });
    match value {
        Value::String(text) if sensitive => text.zeroize(),
        Value::Array(values) => values
            .iter_mut()
            .for_each(|value| zeroize_sensitive(value, key)),
        Value::Object(values) => values
            .iter_mut()
            .for_each(|(key, value)| zeroize_sensitive(value, Some(key))),
        _ => {}
    }
}

/// A validated page request: `number` is 1-based and `size` is within 1..=MAXIMUM_PAGE_SIZE.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Page {
    number: usize,
    size: usize,
}

impl Page {
    fn from_request(request: &OperationRequest) -> Result<Self, &'static str> {
        let number = match page_parameter(request, "PageNumber") {
            None => 1,
            Some(Some(number)) if number >= 1 => number,
            Some(_) => return Err(INVALID_PAGE_NUMBER),
        };
        let size = match page_parameter(request, "PageSize") {
            None => DEFAULT_PAGE_SIZE,
            Some(Some(size)) if size >= 1 => size.min(MAXIMUM_PAGE_SIZE),
            Some(_) => return Err(INVALID_PAGE_SIZE),
        };

        Ok(Self { number, size })
    }

    /// Keep only the items on this page; a page past the end is empty.
    fn slice<T>(self, items: Vec<T>) -> Vec<T> {
        let Some(skip) = (self.number - 1).checked_mul(self.size) else {
            return Vec::new();
        };

        items.into_iter().skip(skip).take(self.size).collect()
    }

    fn total_pages(self, total_items: usize) -> usize {
        total_items.div_ceil(self.size)
    }
}

/// `None` when the parameter is absent; `Some(None)` when it is present but not a
/// non-negative integer (HTTP query values may arrive as JSON numbers or strings).
fn page_parameter(request: &OperationRequest, name: &str) -> Option<Option<usize>> {
    let value = request
        .query
        .get(name)
        .or_else(|| request.query.get(&lower_first(name)))?;
    let parsed = match value {
        Value::Number(number) => number.as_u64(),
        Value::String(text) => text.trim().parse::<u64>().ok(),
        _ => None,
    };

    Some(parsed.and_then(|number| usize::try_from(number).ok()))
}

pub(crate) fn paginated<T: Serialize>(
    data: Vec<T>,
    request: &OperationRequest,
    message: &str,
) -> (c_int, String) {
    let page = match Page::from_request(request) {
        Ok(page) => page,
        Err(error) => return failure(FORTUNA_STATUS_BAD_REQUEST, error),
    };
    let total_items = data.len();

    (
        FORTUNA_STATUS_OK,
        serialize(&PaginatedOutput {
            data: page.slice(data),
            messages: vec![message.to_owned()],
            errors: Vec::new(),
            timestamp: wire_timestamp(Utc::now()),
            success: true,
            page_number: page.number,
            page_size: page.size,
            total_items,
            total_pages: page.total_pages(total_items),
        }),
    )
}

fn list_result(
    operation: OperationSpec,
    records: Vec<Value>,
    request: &OperationRequest,
) -> (c_int, String) {
    let message = format!("{} retrieved successfully.", operation.area);
    match operation.path {
        "/api/budgets" => success(
            FORTUNA_STATUS_OK,
            serde_json::json!({"budgets": records}),
            message,
        ),
        "/api/categories" => {
            let can_seed_defaults = records.is_empty();
            success(
                FORTUNA_STATUS_OK,
                serde_json::json!({
                    "categories": records,
                    "canSeedDefaults": can_seed_defaults,
                }),
                message,
            )
        }
        "/api/counterparties" => success(
            FORTUNA_STATUS_OK,
            serde_json::json!({"counterparties": records}),
            message,
        ),
        "/api/goals" => success(
            FORTUNA_STATUS_OK,
            serde_json::json!({"goals": records}),
            message,
        ),
        "/api/tags" => success(
            FORTUNA_STATUS_OK,
            serde_json::json!({"tags": records}),
            message,
        ),
        _ => paginated(records, request, &message),
    }
}

pub(crate) fn project_payload(response_schema: &str, value: &Value) -> Value {
    if response_schema.is_empty() {
        return value.clone();
    }
    let schemas = &openapi_document()["components"]["schemas"];
    let response = &schemas[response_schema];
    let payload = &response["properties"]["data"];
    if payload.is_null() {
        return project_schema(response, value, schemas);
    }
    project_schema(payload, value, schemas)
}

/// The schema that `schema` refers to: through a `$ref`, or through an `anyOf` over a single
/// reference and the null type, which is how the OpenAPI 3.1 document marks a reference nullable.
/// Both resolve alike, so marking a reference nullable changes no projection.
fn referenced<'a>(schema: &Value, schemas: &'a Value) -> Option<&'a Value> {
    let reference = match schema.get("anyOf").and_then(Value::as_array) {
        Some(any_of) => {
            let mut branches = any_of.iter().filter(|branch| !is_null_type(branch));
            match (branches.next(), branches.next()) {
                (Some(branch), None) => branch.get("$ref"),
                _ => None,
            }
        }
        None => schema.get("$ref"),
    }?;
    let name = reference.as_str()?.rsplit('/').next().unwrap_or_default();
    Some(&schemas[name])
}

/// `{"type": "null"}`, the branch of an `anyOf` that makes it nullable.
fn is_null_type(schema: &Value) -> bool {
    schema.get("type").and_then(Value::as_str) == Some("null")
}

/// The schema's `type` other than `"null"`, and whether `"null"` is one: OpenAPI 3.1 writes a
/// nullable string as `"type": ["null", "string"]` and a plain one as `"type": "string"`.
fn schema_type(schema: &Value) -> (Option<&str>, bool) {
    match schema.get("type") {
        Some(Value::Array(types)) => (
            types
                .iter()
                .filter_map(Value::as_str)
                .find(|name| *name != "null"),
            types.iter().any(|name| name.as_str() == Some("null")),
        ),
        Some(name) => (name.as_str(), false),
        None => (None, false),
    }
}

fn project_schema(schema: &Value, value: &Value, schemas: &Value) -> Value {
    // A null the schema allows stays null, as the HTTP host writes it.
    if value.is_null()
        && schema
            .get("anyOf")
            .and_then(Value::as_array)
            .is_some_and(|any_of| any_of.iter().any(is_null_type))
    {
        return Value::Null;
    }
    if let Some(target) = referenced(schema, schemas) {
        return project_schema(target, value, schemas);
    }
    if let Some(items) = schema.get("items")
        && let Some(values) = value.as_array()
    {
        return Value::Array(
            values
                .iter()
                .map(|value| project_schema(items, value, schemas))
                .collect(),
        );
    }
    if let Some(properties) = schema.get("properties").and_then(Value::as_object) {
        let input = value.as_object();
        let mut output = Map::new();
        for (name, property) in properties {
            let projected = input.and_then(|input| input.get(name)).map_or_else(
                || schema_default(property, schemas),
                |value| project_schema(property, value, schemas),
            );
            output.insert(name.clone(), projected);
        }
        return Value::Object(output);
    }
    value.clone()
}

fn normalize_decimal_response(
    operation: OperationSpec,
    response: (c_int, String),
) -> (c_int, String) {
    if operation.response_schema.is_empty() {
        return response;
    }
    let Ok(mut document) = serde_json::from_str::<Value>(&response.1) else {
        return response;
    };
    let schemas = &openapi_document()["components"]["schemas"];
    normalize_decimal_schema(&schemas[operation.response_schema], &mut document, schemas);
    (response.0, serialize(&document))
}

fn normalize_decimal_schema(schema: &Value, value: &mut Value, schemas: &Value) {
    if let Some(target) = referenced(schema, schemas) {
        normalize_decimal_schema(target, value, schemas);
        return;
    }
    if schema.get("format").and_then(Value::as_str) == Some("decimal") {
        if let Some(decimal) = value_decimal(value) {
            *value = Value::String(decimal.normalize().to_string());
        }
        return;
    }
    if let (Some(items), Some(values)) = (schema.get("items"), value.as_array_mut()) {
        for item in values {
            normalize_decimal_schema(items, item, schemas);
        }
    }
    if let (Some(properties), Some(values)) = (
        schema.get("properties").and_then(Value::as_object),
        value.as_object_mut(),
    ) {
        for (name, property) in properties {
            if let Some(field) = values.get_mut(name) {
                normalize_decimal_schema(property, field, schemas);
            }
        }
    }
}

fn schema_default(schema: &Value, schemas: &Value) -> Value {
    // A reference first: a missing field that refers to a schema defaults to that schema's
    // default whether or not the reference is marked nullable.
    if let Some(target) = referenced(schema, schemas) {
        return schema_default(target, schemas);
    }
    let (kind, nullable) = schema_type(schema);
    if nullable {
        return Value::Null;
    }
    match kind {
        Some("array") => Value::Array(Vec::new()),
        Some("boolean") => Value::Bool(false),
        Some("integer") | Some("number") => Value::Number(0.into()),
        Some("object") => project_schema(schema, &Value::Object(Map::new()), schemas),
        _ => Value::String(String::new()),
    }
}

fn openapi_document() -> &'static Value {
    static OPENAPI: OnceLock<Value> = OnceLock::new();
    OPENAPI.get_or_init(|| {
        serde_json::from_str(include_str!("../../../docs/openapi/fortuna.json"))
            .expect("checked-in OpenAPI contract")
    })
}

pub(crate) fn success<T: Serialize>(
    status: c_int,
    data: T,
    message: impl Into<String>,
) -> (c_int, String) {
    (status, serialize(&DataOutput::success(data, message)))
}

/// A refusal that lists every reason, as FluentValidation does over HTTP.
fn failures(status: c_int, errors: Vec<String>) -> (c_int, String) {
    (status, serialize(&DataOutput::<Value>::failures(errors)))
}

/// The HTTP host's `AttachDocumentCommandValidator`, rule by rule and in its order, with its
/// messages; the record that is kept has the name and type the handler stores and the size of
/// the file it holds. The allow-list is the server's default.
fn attachment_upload(body: Value) -> Result<Value, Vec<String>> {
    let Value::Object(mut fields) = body else {
        return Err(vec![INVALID_REQUEST.to_owned()]);
    };
    let text = |name: &str| {
        fields
            .get(name)
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_owned()
    };
    let mut errors = Vec::new();

    let encoded = text("content");
    let content = STANDARD.decode(&encoded).ok();
    if !encoded.is_empty() && content.is_none() {
        return Err(vec![INVALID_REQUEST.to_owned()]);
    }
    let content = content.unwrap_or_default();
    if content.is_empty() {
        errors.push(ATTACHMENT_FILE_REQUIRED.to_owned());
    } else if content.len() > ATTACHMENT_MAXIMUM_BYTES {
        errors.push(format!(
            "The document exceeds the configured maximum of {ATTACHMENT_MAXIMUM_BYTES} bytes."
        ));
    }

    // `Path.GetFileName`, as the controller applies it.
    let name_text = text("fileName");
    let name = name_text.rsplit('/').next().unwrap_or_default();
    if name.trim().is_empty() {
        errors.push("A document file name is required.".to_owned());
    } else if name.chars().count() > 300 {
        errors.push("A document file name cannot exceed 300 characters.".to_owned());
    }

    let content_type = text("contentType").trim().to_lowercase();
    if !ATTACHMENT_CONTENT_TYPES.contains(&content_type.as_str()) {
        errors.push(format!(
            "The document content type is not allowed. Allowed content types: {}.",
            ATTACHMENT_CONTENT_TYPES.join(", ")
        ));
    }
    if !content.is_empty() {
        let signature: Option<&[u8]> = match content_type.as_str() {
            "application/pdf" => Some(b"%PDF-"),
            "image/jpeg" | "image/jpg" => Some(&[0xFF, 0xD8, 0xFF]),
            "image/png" => Some(&[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
            _ => None,
        };
        if signature.is_some_and(|signature| !content.starts_with(signature)) {
            errors
                .push("The document content does not match its declared content type.".to_owned());
        }
    }
    if !errors.is_empty() {
        return Err(errors);
    }

    fields.insert("fileName".to_owned(), Value::String(name.trim().to_owned()));
    fields.insert("contentType".to_owned(), Value::String(content_type));
    fields.insert(
        "sizeInBytes".to_owned(),
        Value::Number(content.len().into()),
    );
    Ok(Value::Object(fields))
}

pub(crate) fn failure(status: c_int, error: impl Into<String>) -> (c_int, String) {
    (status, serialize(&DataOutput::<Value>::failure(error)))
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::{
        NATIVE_OPERATIONS, NOT_IMPLEMENTED_OPERATIONS, normalize_decimal_schema, openapi_document,
        project_schema, referenced, schema_default,
    };

    fn schemas() -> serde_json::Value {
        json!({
            "Money": {
                "properties": {
                    "amount": {"format": "decimal", "type": "string"},
                    "currencyCode": {"type": ["null", "string"]}
                },
                "type": "object"
            }
        })
    }

    fn reference() -> serde_json::Value {
        json!({"$ref": "#/components/schemas/Money"})
    }

    fn nullable_reference() -> serde_json::Value {
        json!({"anyOf": [{"$ref": "#/components/schemas/Money"}, {"type": "null"}]})
    }

    #[test]
    fn given_nullable_reference_when_projecting_then_it_resolves_like_the_plain_reference() {
        let schemas = schemas();
        let value = json!({"amount": "1.50", "currencyCode": "BRL", "extra": true});

        let projected = project_schema(&nullable_reference(), &value, &schemas);

        assert_eq!(project_schema(&reference(), &value, &schemas), projected);
        assert_eq!(json!({"amount": "1.50", "currencyCode": "BRL"}), projected);
    }

    #[test]
    fn given_null_branch_first_when_projecting_then_it_resolves_like_the_plain_reference() {
        let schemas = schemas();
        let value = json!({"amount": "1.50", "extra": true});
        let null_first =
            json!({"anyOf": [{"type": "null"}, {"$ref": "#/components/schemas/Money"}]});

        let projected = project_schema(&null_first, &value, &schemas);

        assert_eq!(project_schema(&reference(), &value, &schemas), projected);
        assert_eq!(json!({"amount": "1.50", "currencyCode": null}), projected);
    }

    #[test]
    fn given_null_value_when_projecting_a_nullable_reference_then_it_stays_null() {
        let schemas = schemas();

        assert_eq!(
            json!(null),
            project_schema(&nullable_reference(), &json!(null), &schemas)
        );
        assert_eq!(
            json!({"amount": "", "currencyCode": null}),
            project_schema(&reference(), &json!(null), &schemas)
        );
    }

    #[test]
    fn given_nullable_reference_when_defaulting_a_missing_field_then_its_default_is_kept() {
        let schemas = schemas();

        let default = schema_default(&nullable_reference(), &schemas);

        assert_eq!(schema_default(&reference(), &schemas), default);
        assert_eq!(json!({"amount": "", "currencyCode": null}), default);
    }

    #[test]
    fn given_null_in_a_type_array_when_defaulting_then_the_default_is_null() {
        let schemas = schemas();

        for nullable in [
            json!({"type": ["null", "string"]}),
            json!({"type": ["string", "null"]}),
            json!({"type": ["null", "array"], "items": {"type": "string"}}),
            json!({"type": ["null", "integer"], "format": "int32"}),
            json!({"type": ["null", "boolean"]}),
            json!({"type": ["null", "object"]}),
        ] {
            assert_eq!(serde_json::Value::Null, schema_default(&nullable, &schemas));
        }
    }

    #[test]
    fn given_a_type_without_null_when_defaulting_then_its_type_decides_the_default() {
        let schemas = schemas();

        assert_eq!(
            json!([]),
            schema_default(&json!({"type": "array"}), &schemas)
        );
        assert_eq!(
            json!([]),
            schema_default(&json!({"type": ["array"]}), &schemas)
        );
        assert_eq!(
            json!(false),
            schema_default(&json!({"type": "boolean"}), &schemas)
        );
        assert_eq!(
            json!(0),
            schema_default(&json!({"type": "integer"}), &schemas)
        );
        assert_eq!(
            json!(""),
            schema_default(&json!({"type": "string"}), &schemas)
        );
        assert_eq!(json!(""), schema_default(&json!({}), &schemas));
    }

    #[test]
    fn given_nullable_reference_when_normalizing_decimals_then_nested_amounts_are_normalized() {
        let schemas = schemas();
        let mut plain = json!({"amount": "1.500", "currencyCode": "BRL"});
        let mut nullable = plain.clone();

        normalize_decimal_schema(&reference(), &mut plain, &schemas);
        normalize_decimal_schema(&nullable_reference(), &mut nullable, &schemas);

        assert_eq!(plain, nullable);
        assert_eq!(json!({"amount": "1.5", "currencyCode": "BRL"}), nullable);
    }

    #[test]
    fn given_nullable_decimal_when_normalizing_then_a_value_is_normalized_and_null_is_kept() {
        let schemas = schemas();
        let decimal = json!({"format": "decimal", "type": ["null", "string"]});
        let mut value = json!("2.500");
        let mut null = serde_json::Value::Null;

        normalize_decimal_schema(&decimal, &mut value, &schemas);
        normalize_decimal_schema(&decimal, &mut null, &schemas);

        assert_eq!(json!("2.5"), value);
        assert_eq!(serde_json::Value::Null, null);
    }

    #[test]
    fn given_checked_in_envelope_when_resolving_its_data_then_the_payload_schema_is_found() {
        let schemas = &openapi_document()["components"]["schemas"];
        let data = &schemas["CreateFinancialAccountCommandOutputDataOutput"]["properties"]["data"];

        let resolved = referenced(data, schemas);

        assert!(data.get("anyOf").is_some(), "data is {data}");
        assert_eq!(
            Some(&schemas["CreateFinancialAccountCommandOutput"]),
            resolved
        );
    }

    #[test]
    fn given_file_routes_when_generated_then_each_projects_its_envelope_or_nothing() {
        // These routes answer a file, documented as its own media types beside the JSON envelope
        // or alone. build.rs keys an operation's projection on the first success status whose
        // first media type refers to a schema. A file's media types sort after application/json
        // and are listed after the envelope's, so that stays the envelope where the route also
        // answers one, and nothing for a bare file.
        let schema = |method: &str, path: &str| {
            NATIVE_OPERATIONS
                .iter()
                .chain(
                    NOT_IMPLEMENTED_OPERATIONS
                        .iter()
                        .map(|entry| &entry.operation),
                )
                .find(|operation| operation.method == method && operation.path == path)
                .map(|operation| operation.response_schema)
        };

        assert_eq!(
            Some("RequestDataExportCommandOutputDataOutput"),
            schema("POST", "/api/exports")
        );
        assert_eq!(
            Some("RetrieveDataExportQueryOutputDataOutput"),
            schema("GET", "/api/exports/{id}")
        );
        assert_eq!(
            Some("PersonalDataExportQueryOutputDataOutput"),
            schema("GET", "/api/me/data-export/{jobId}")
        );
        assert_eq!(Some(""), schema("GET", "/api/attachments/{id}"));
    }

    #[test]
    fn given_error_responses_when_generated_then_every_projection_is_a_success_schema() {
        // The document lists each operation's error responses (ProcessOutput, ProblemDetails, the
        // envelope with a null data) beside its success. build.rs reads only the success statuses, so
        // no operation may be projected through a schema only an error response uses.
        let operations = NATIVE_OPERATIONS.iter().chain(
            NOT_IMPLEMENTED_OPERATIONS
                .iter()
                .map(|entry| &entry.operation),
        );
        let schemas = &openapi_document()["components"]["schemas"];

        for operation in operations {
            assert!(
                !matches!(
                    operation.response_schema,
                    "ProcessOutput" | "ProblemDetails" | "ObjectDataOutput"
                ),
                "{} {} projects {}",
                operation.method,
                operation.path,
                operation.response_schema
            );
            assert!(
                operation.response_schema.is_empty()
                    || schemas.get(operation.response_schema).is_some(),
                "{} {} projects a missing schema",
                operation.method,
                operation.path
            );
        }
    }
}
