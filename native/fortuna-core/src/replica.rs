//! The local copy: a replica of a server account, with an outbox that syncs. Every operation is
//! a core-only export (`fortuna_replica_*`), never a route of `fortuna_capabilities`; the
//! contract is `docs/superpowers/plans/2026-12-20-local-copy-contract.md`, section 4.

use std::collections::BTreeMap;
use std::ffi::{c_char, c_int};
use std::sync::Arc;

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use chrono::Utc;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use uuid::Uuid;
use zeroize::{Zeroize, Zeroizing};

use super::archive_import;
use super::operation::{
    self, IMPORT_ARCHIVE_NOT_BASE64, IMPORT_ARCHIVE_REQUIRED, archive_too_large,
};
use super::persistence::{
    ApplyOutcome, ContentOutcome, EndOutcome, Occupant, ReplicaMarker, ReplicaStart, RestoreMode,
    SettleOutcome, StoreError,
};
use super::{
    Core, DataOutput, FORTUNA_STATUS_ACCEPTED, FORTUNA_STATUS_BAD_REQUEST, FORTUNA_STATUS_CONFLICT,
    FORTUNA_STATUS_INTERNAL_ERROR, FORTUNA_STATUS_NO_CONTENT, FORTUNA_STATUS_NOT_FOUND,
    FORTUNA_STATUS_NOT_INITIALIZED, FORTUNA_STATUS_OK, FORTUNA_STATUS_PAYLOAD_TOO_LARGE,
    FORTUNA_STATUS_UNAUTHORIZED, INTERNAL_ERROR, INVALID_JSON, NOT_INITIALIZED, current_core,
    read_json, serialize, wire_timestamp,
};

/// The core holds no local copy (409).
pub(crate) const NOT_A_REPLICA: &str = "not-a-replica";
/// A start in a core whose vacancy is not `null`: a copy, a local account, a profile, records or
/// a copy's work rows (409).
pub(crate) const CORE_NOT_EMPTY: &str = "core-not-empty";

/// An attachment whose file this device has not downloaded, read in a copy (404).
pub(crate) const ATTACHMENT_NOT_DOWNLOADED: &str = "attachment-not-downloaded";

/// A route only the server answers, called in a local copy (409).
pub(crate) const REPLICA_SERVER_ONLY: &str = "replica-server-only";
/// The server's records, applied while a write they touch waits for the server (409).
pub(crate) const OUTBOX_NOT_EMPTY: &str = "outbox-not-empty";

const INVALID_TOKEN: &str = "The token is invalid or expired.";
const INVALID_DEVICE_KEY: &str = "The device key is invalid.";
const DEVICE_KEY_REQUIRED: &str = "The device key must be base64 of 32 bytes.";
const SERVER_ADDRESS_REQUIRED: &str =
    "The server address is required and must be at most 2000 characters.";
const SUBJECT_REQUIRED: &str = "The subject is required and must be at most 200 characters.";
const OUTBOX_LIMIT_OUT_OF_RANGE: &str = "Limit must be between 1 and 1000.";
/// The entries `GET /api/replica/outbox` answers without a `limit`, and the most it answers.
const OUTBOX_DEFAULT_LIMIT: usize = 100;
const OUTBOX_MAXIMUM_LIMIT: usize = 1_000;
const SERVER_ADDRESS_MAXIMUM_LENGTH: usize = 2_000;
const SUBJECT_MAXIMUM_LENGTH: usize = 200;
/// The bytes a device key decodes to.
const DEVICE_KEY_BYTES: usize = 32;

/// The refusal `code` answers with `status`, its message beside it: the envelope's `data` is
/// `{"code": code}` and `errors[0]` the human message.
pub(crate) fn refusal(status: c_int, code: &str) -> (c_int, String) {
    let message = match code {
        NOT_A_REPLICA => "This core does not hold a local copy.",
        CORE_NOT_EMPTY => {
            "A local copy starts only in a core with no local account and no records."
        }
        REPLICA_SERVER_ONLY => "In a local copy this route runs on the server.",
        OUTBOX_NOT_EMPTY => "The changes waiting to be sent must reach the server first.",
        ATTACHMENT_NOT_DOWNLOADED => "The attachment's file is not on this device yet.",
        _ => "The local copy refused the request.",
    };
    let output = DataOutput {
        data: Some(json!({"code": code})),
        messages: Vec::new(),
        errors: vec![message.to_owned()],
        timestamp: super::wire_timestamp(chrono::Utc::now()),
        success: false,
    };
    (status, serialize(&output))
}

/// Whether a local copy leaves `method path` to the server: the imports and their jobs, a
/// reconciliation, a manual rate, the account's data import and erasure, and the local
/// account's routes. `GET /api/me/data-import/{jobId}` stays, for polling the start's job.
pub(crate) fn server_only(method: &str, path: &str) -> bool {
    path.starts_with("/api/imports/")
        || path.starts_with("/api/import-jobs")
        || path.starts_with("/api/local-accounts")
        || matches!(
            (method, path),
            ("POST", "/api/transactions/{id}/reconcile")
                | ("POST", "/api/exchange-rates")
                | ("POST", "/api/me/data-import")
                | ("POST", "/api/me/erasure")
        )
}

/// Whether a local copy records `method path` in its outbox: every write route the core answers
/// but the reads (a conversion, an export, a report table, the personal-data archive) and the
/// routes the server alone answers.
pub(crate) fn captured(method: &str, path: &str) -> bool {
    method != "GET"
        && !matches!(
            (method, path),
            ("POST", "/api/exchange-rates/convert")
                | ("POST", "/api/exports")
                | ("POST", "/api/reports/table")
                | ("POST", "/api/me/data-export")
        )
        && !server_only(method, path)
}

/// The 409 `replica-server-only` answer when this core holds a local copy and `method path` is
/// the server's; `None` when the call goes on. It does no work and reads no token.
pub(crate) fn refuse_server_only(core: &Core, method: &str, path: &str) -> Option<(c_int, String)> {
    if !server_only(method, path) {
        return None;
    }
    match core.store.replica_marker() {
        Ok(Some(_)) => Some(refusal(FORTUNA_STATUS_CONFLICT, REPLICA_SERVER_ONLY)),
        Ok(None) => None,
        Err(_) => Some((
            FORTUNA_STATUS_INTERNAL_ERROR,
            serialize(&DataOutput::<Value>::failure(INTERNAL_ERROR)),
        )),
    }
}

/// A replica request: the common `{token, route, query, body}` of the exports.
///
/// It is not `Debug`: the token and a body's `deviceKey` are never printed.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ReplicaRequest {
    #[serde(default)]
    pub(crate) token: String,
    #[serde(default)]
    pub(crate) route: BTreeMap<String, Value>,
    #[serde(default)]
    pub(crate) query: BTreeMap<String, Value>,
    #[serde(default)]
    pub(crate) body: Option<Value>,
}

impl Drop for ReplicaRequest {
    fn drop(&mut self) {
        self.token.zeroize();
        if let Some(Value::String(key)) = self
            .body
            .as_mut()
            .and_then(|body| body.get_mut("deviceKey"))
        {
            key.zeroize();
        }
    }
}

/// The checks every replica operation but `start` makes once the core is initialized: a copy
/// exists (409 `not-a-replica`) and the token is its owner's (401). Returns the marker and the
/// user.
pub(crate) fn copy_session(
    core: &Core,
    request: &mut ReplicaRequest,
) -> Result<(ReplicaMarker, Uuid), (c_int, String)> {
    let internal = || {
        (
            FORTUNA_STATUS_INTERNAL_ERROR,
            serialize(&DataOutput::<Value>::failure(INTERNAL_ERROR)),
        )
    };
    let Some(marker) = core.store.replica_marker().map_err(|_| internal())? else {
        return Err(refusal(FORTUNA_STATUS_CONFLICT, NOT_A_REPLICA));
    };
    let unauthorized = || {
        (
            FORTUNA_STATUS_UNAUTHORIZED,
            serialize(&DataOutput::<Value>::failure(INVALID_TOKEN)),
        )
    };
    let user_id = core
        .authorize(&mut request.token)
        .map_err(|_| unauthorized())?;
    if user_id != marker.user_id {
        return Err(unauthorized());
    }
    Ok((marker, user_id))
}

/// `GET /api/replica`: the copy's summary.
pub(crate) fn state(request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return (
            FORTUNA_STATUS_NOT_INITIALIZED,
            serialize(&DataOutput::<Value>::failure(NOT_INITIALIZED)),
        );
    };
    let Ok(mut request) = read_json::<ReplicaRequest>(request_json) else {
        return (
            super::FORTUNA_STATUS_BAD_REQUEST,
            serialize(&DataOutput::<Value>::failure(INVALID_JSON)),
        );
    };
    if let Err(refused) = copy_session(&core, &mut request) {
        return refused;
    }
    match core.store.replica_summary() {
        Ok(Some(summary)) => (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(
                summary,
                "Local copy retrieved successfully.",
            )),
        ),
        Ok(None) => refusal(FORTUNA_STATUS_CONFLICT, NOT_A_REPLICA),
        Err(_) => (
            FORTUNA_STATUS_INTERNAL_ERROR,
            serialize(&DataOutput::<Value>::failure(INTERNAL_ERROR)),
        ),
    }
}

/// `GET /api/replica/outbox?limit={n}`: the writes waiting for the server, oldest first.
pub(crate) fn outbox(request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED);
    };
    let Ok(mut request) = read_json::<ReplicaRequest>(request_json) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    };
    if let Err(refused) = copy_session(&core, &mut request) {
        return refused;
    }
    let Some(limit) = outbox_limit(request.query.get("limit")) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, OUTBOX_LIMIT_OUT_OF_RANGE);
    };
    match core.store.outbox_entries(limit) {
        Ok(entries) => (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(
                json!({"entries": entries}),
                "Pending changes retrieved successfully.",
            )),
        ),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// The outbox's `limit`: absent (or null) is the default; a whole number from 1 to 1,000, as a
/// JSON number or text (a query value may arrive as either), is itself; anything else `None`.
fn outbox_limit(value: Option<&Value>) -> Option<usize> {
    let limit = match value {
        None | Some(Value::Null) => return Some(OUTBOX_DEFAULT_LIMIT),
        Some(Value::Number(number)) => number.as_u64()?,
        Some(Value::String(text)) => text.trim().parse::<u64>().ok()?,
        Some(_) => return None,
    };
    usize::try_from(limit)
        .ok()
        .filter(|limit| (1..=OUTBOX_MAXIMUM_LIMIT).contains(limit))
}

fn failure(status: c_int, error: &str) -> (c_int, String) {
    (status, serialize(&DataOutput::<Value>::failure(error)))
}

/// The device key `encoded` names: base64 (standard alphabet) of exactly 32 bytes, or `None`.
/// The decoded key is wiped when it is dropped.
fn device_key(encoded: Option<&Value>) -> Option<Zeroizing<Vec<u8>>> {
    let key = Zeroizing::new(STANDARD.decode(encoded?.as_str()?).ok()?);
    (key.len() == DEVICE_KEY_BYTES).then_some(key)
}

fn device_key_hash(key: &[u8]) -> [u8; 32] {
    Sha256::digest(key).into()
}

/// Whether two hashes are equal, every byte compared whatever the first difference.
fn same_hash(left: &[u8; 32], right: &[u8; 32]) -> bool {
    let difference = left
        .iter()
        .zip(right)
        .fold(0_u8, |difference, (left, right)| {
            difference | (left ^ right)
        });
    std::hint::black_box(difference) == 0
}

/// The non-blank `name` of `body`, trimmed, if it has at most `maximum` characters.
fn bounded_text<'a>(body: &'a Value, name: &str, maximum: usize) -> Option<&'a str> {
    body.get(name)
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|text| !text.is_empty() && text.chars().count() <= maximum)
}

/// `POST /api/replica/start`: makes this empty core a local copy of `subject`'s account on
/// `serverAddress`, restored from the server's archive by an import job. Answers 202
/// `{jobId, token}` at once: the token is the copy's session, which polls the job through
/// `GET /api/me/data-import/{jobId}`. A start that fails is undone by its job.
pub(crate) fn start(request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED);
    };
    let Ok(mut request) = read_json::<ReplicaRequest>(request_json) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    };
    // The archive's base64 text is a third larger than the archive: it is taken out of the
    // request, and dropped once decoded, rather than held through an inline worker's restore.
    let encoded = request
        .body
        .as_mut()
        .and_then(|body| body.get_mut("archive"))
        .and_then(|archive| archive.get_mut("content"))
        .map(Value::take);
    let body = request.body.as_ref().unwrap_or(&Value::Null);
    let mut errors = Vec::new();
    let server_address = bounded_text(body, "serverAddress", SERVER_ADDRESS_MAXIMUM_LENGTH);
    if server_address.is_none() {
        errors.push(SERVER_ADDRESS_REQUIRED);
    }
    let subject = bounded_text(body, "subject", SUBJECT_MAXIMUM_LENGTH);
    if subject.is_none() {
        errors.push(SUBJECT_REQUIRED);
    }
    let key = device_key(body.get("deviceKey"));
    if key.is_none() {
        errors.push(DEVICE_KEY_REQUIRED);
    }
    let limit = archive_import::archive_limit();
    let content = {
        let encoded = encoded
            .as_ref()
            .and_then(Value::as_str)
            .map(str::trim)
            .unwrap_or_default();
        if encoded.is_empty() {
            errors.push(IMPORT_ARCHIVE_REQUIRED);
            Vec::new()
        } else if encoded.len() / 4 * 3 > limit.saturating_add(2) {
            // The size is known before the archive is decoded, so an oversized one never is.
            if errors.is_empty() {
                return failure(FORTUNA_STATUS_PAYLOAD_TOO_LARGE, &archive_too_large(limit));
            }
            Vec::new()
        } else {
            match STANDARD.decode(encoded) {
                Ok(content) if !content.is_empty() => content,
                Ok(_) => {
                    errors.push(IMPORT_ARCHIVE_REQUIRED);
                    Vec::new()
                }
                Err(_) => {
                    errors.push(IMPORT_ARCHIVE_NOT_BASE64);
                    Vec::new()
                }
            }
        }
    };
    drop(encoded);
    let (Some(server_address), Some(subject), Some(key), true) =
        (server_address, subject, key, errors.is_empty())
    else {
        return (
            FORTUNA_STATUS_BAD_REQUEST,
            serialize(&DataOutput::<Value>::failures(
                errors.into_iter().map(str::to_owned).collect(),
            )),
        );
    };
    if content.len() > limit {
        return failure(FORTUNA_STATUS_PAYLOAD_TOO_LARGE, &archive_too_large(limit));
    }
    // An archive not made for a local copy (or not an archive) is refused at the call, its
    // reason answered, before anything is written: only its directory and manifest are read.
    // What the import refuses later undoes the start instead.
    if let Err(reason) =
        archive_import::check_replica_manifest(&content, &archive_import::ReadLimits::DEFAULT)
    {
        return failure(FORTUNA_STATUS_BAD_REQUEST, &reason);
    }
    let hash = device_key_hash(&key);
    drop(key);
    // Computed before anything is written, so a failure here never leaves a start behind.
    let Some(expires_at) = core.session_expiry() else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let timestamp = wire_timestamp(Utc::now());
    let (user_id, job_id) =
        match core
            .store
            .begin_replica(server_address, subject, &hash, &timestamp)
        {
            Ok(ReplicaStart::Started { user_id, job_id }) => (user_id, job_id),
            Ok(ReplicaStart::NotEmpty) => return refusal(FORTUNA_STATUS_CONFLICT, CORE_NOT_EMPTY),
            Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    drop(request);
    let session = core.issue_session(user_id, expires_at);
    let store = core.store.clone();
    core.spawn_worker(move || {
        operation::run_data_import(&store, user_id, job_id, RestoreMode::Replica, content);
    });
    (
        FORTUNA_STATUS_ACCEPTED,
        serialize(&DataOutput::success(
            json!({"jobId": job_id, "token": session.token}),
            "The local copy was started.",
        )),
    )
}

/// `POST /api/replica/open`: a session for the copy's owner, given the device key the copy was
/// started with. Needs no token, and works while the start's import runs.
pub(crate) fn open(request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED);
    };
    let Ok(request) = read_json::<ReplicaRequest>(request_json) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    };
    let Some(key) = device_key(request.body.as_ref().and_then(|body| body.get("deviceKey"))) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, DEVICE_KEY_REQUIRED);
    };
    drop(request);
    let hash = device_key_hash(&key);
    drop(key);
    let marker = match core.store.replica_marker() {
        Ok(Some(marker)) => marker,
        Ok(None) => return refusal(FORTUNA_STATUS_CONFLICT, NOT_A_REPLICA),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    if !same_hash(&hash, &marker.device_key_hash) {
        return failure(FORTUNA_STATUS_UNAUTHORIZED, INVALID_DEVICE_KEY);
    }
    let Some(expires_at) = core.session_expiry() else {
        return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR);
    };
    let session = core.issue_session(marker.user_id, expires_at);
    (
        FORTUNA_STATUS_OK,
        serialize(&DataOutput::success(
            json!({"token": session.token, "expiresAt": session.expires_at}),
            "The local copy was opened.",
        )),
    )
}

/// One record the server changed (contract section 3, `Change`): an `upsert` carries the record
/// in the archive's format for its part (`resource`), a `purge` none. `GET /api/sync/records`
/// answers an id the account doesn't have as a purge without a resource, at version 0.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Change {
    pub(crate) sequence: i64,
    pub(crate) resource: Option<String>,
    pub(crate) id: String,
    pub(crate) kind: String,
    pub(crate) version: i64,
    #[serde(default)]
    pub(crate) record: Option<Value>,
}

/// An exchange rate of the feed (contract section 3, `Rate`): `rate` is an exact decimal
/// string.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Rate {
    pub(crate) base_currency: String,
    pub(crate) quote_currency: String,
    pub(crate) rate_date: String,
    pub(crate) source: String,
    pub(crate) rate: String,
}

/// A page of `GET /api/sync/changes`.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct FeedPage {
    pub(crate) changes: Vec<Change>,
    #[serde(default)]
    pub(crate) rates: Vec<Rate>,
    pub(crate) cursor: String,
    pub(crate) has_more: bool,
}

/// The body of `POST /api/replica/records`.
#[derive(serde::Deserialize)]
struct Records {
    records: Vec<Change>,
}

const PAGE_INVALID: &str =
    "The body must be a page of the server's changes: {changes, rates, cursor, hasMore}.";
const RECORDS_INVALID: &str = "The body must be the server's records: {records}.";

/// The session of a replica operation that applies the server's records: the request read, the
/// copy's owner checked, and the copy ready (its start's import completed), else 409
/// `not-a-replica`. Answers the request's body.
fn ready_copy_body(request_json: *const c_char) -> Result<(Arc<Core>, Value), (c_int, String)> {
    let Some(core) = current_core() else {
        return Err(failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED));
    };
    let Ok(mut request) = read_json::<ReplicaRequest>(request_json) else {
        return Err(failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON));
    };
    let (marker, _) = copy_session(&core, &mut request)?;
    if !marker.ready {
        return Err(refusal(FORTUNA_STATUS_CONFLICT, NOT_A_REPLICA));
    }
    let body = request.body.take().unwrap_or(Value::Null);
    Ok((core, body))
}

/// What an apply answers: 200 with no data, 409 `outbox-not-empty`, or 400 with the refusal.
fn applied(outcome: Result<ApplyOutcome, StoreError>, message: &str) -> (c_int, String) {
    match outcome {
        Ok(ApplyOutcome::Applied) => (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(Value::Null, message)),
        ),
        Ok(ApplyOutcome::OutboxNotEmpty) => refusal(FORTUNA_STATUS_CONFLICT, OUTBOX_NOT_EMPTY),
        Ok(ApplyOutcome::Refused(reason)) => failure(FORTUNA_STATUS_BAD_REQUEST, &reason),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `POST /api/replica/changes`: a page of the server's feed, applied verbatim with its cursor.
pub(crate) fn changes(request_json: *const c_char) -> (c_int, String) {
    let (core, body) = match ready_copy_body(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Ok(page) = serde_json::from_value::<FeedPage>(body) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, PAGE_INVALID);
    };
    applied(
        core.store.apply_changes(&page),
        "The server's changes were applied.",
    )
}

/// `POST /api/replica/records`: records read from the server by id, applied verbatim.
pub(crate) fn records(request_json: *const c_char) -> (c_int, String) {
    let (core, body) = match ready_copy_body(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Ok(Records { records }) = serde_json::from_value::<Records>(body) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, RECORDS_INVALID);
    };
    applied(
        core.store.apply_records(&records),
        "The server's records were applied.",
    )
}

/// What the server answered for an outbox entry it accepted (contract section 4, settle): the
/// `Fortuna-Versions` lists, the `Fortuna-Superseded` map, and as `records` the bodies the app
/// read before settling: the union of `observed` and (versions - {target, unsuperseded
/// assigned ids}) (R41). `observed` itself is not sent, so an observed assigned id comes with
/// its body, which is stored at its own version and never substituted (R38a). Every field may
/// be left out; any other key (a `range` among them: the app turns a range into lists before it
/// settles) is refused.
#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Settlement {
    #[serde(default)]
    pub(crate) versions: BTreeMap<Uuid, i64>,
    #[serde(default)]
    pub(crate) purged: Vec<Uuid>,
    #[serde(default)]
    pub(crate) superseded: BTreeMap<Uuid, Uuid>,
    #[serde(default)]
    pub(crate) records: Vec<Change>,
}

const SETTLEMENT_INVALID: &str = "The body must be the server's settlement: {versions, purged, \
     superseded, records}, with GUID ids and positive whole versions.";
const ENTRY_NOT_FOUND: &str = "The outbox entry was not found.";

impl Settlement {
    /// The settlement `body` holds, or `None` when it is not one: an unknown key, an id that is
    /// not a GUID, or a version that is not a positive whole number.
    fn of(body: Value) -> Option<Self> {
        serde_json::from_value::<Self>(body)
            .ok()
            .filter(|settlement| settlement.versions.values().all(|version| *version > 0))
    }
}

/// The route's `{sequence}`: a whole number, as a JSON number or text.
fn route_sequence(value: Option<&Value>) -> Option<i64> {
    match value? {
        Value::Number(number) => number.as_i64(),
        Value::String(text) => text.trim().parse().ok(),
        _ => None,
    }
}

/// `POST /api/replica/outbox/{sequence}/settle`: the pending entry the server accepted, settled
/// with what it answered (see [`Settlement`]), in one transaction.
pub(crate) fn settle(request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED);
    };
    let Ok(mut request) = read_json::<ReplicaRequest>(request_json) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    };
    if let Err(refused) = copy_session(&core, &mut request) {
        return refused;
    }
    let Some(settlement) = Settlement::of(request.body.take().unwrap_or(Value::Null)) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, SETTLEMENT_INVALID);
    };
    let Some(sequence) = route_sequence(request.route.get("sequence")) else {
        return failure(FORTUNA_STATUS_NOT_FOUND, ENTRY_NOT_FOUND);
    };
    match core.store.settle_entry(sequence, &settlement) {
        Ok(SettleOutcome::Settled) => (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(Value::Null, "The change was settled.")),
        ),
        Ok(SettleOutcome::NotFound) => failure(FORTUNA_STATUS_NOT_FOUND, ENTRY_NOT_FOUND),
        Ok(SettleOutcome::Refused(reason)) => failure(FORTUNA_STATUS_BAD_REQUEST, &reason),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// A dependant's refusal code: the server refused an earlier change it names.
pub(crate) const DEPENDS_ON_REFUSED: &str = "depends-on-refused-change";
/// A dependant's refusal message.
pub(crate) const DEPENDS_ON_REFUSED_MESSAGE: &str = "depends on a refused change";

const REFUSAL_INVALID: &str = "The body must be the server's refusal: {status, code, message}, \
     with a status from 400 to 599 and a message.";
const CONFLICT_NOT_FOUND: &str = "The conflict was not found.";

/// Why the server refused a change (contract section 4, refuse): its status, its refusal code
/// (`data.code`) or none, and its message (`errors[0]`).
#[derive(serde::Deserialize)]
pub(crate) struct ServerRefusal {
    pub(crate) status: i64,
    #[serde(default)]
    pub(crate) code: Option<String>,
    pub(crate) message: String,
}

impl ServerRefusal {
    /// The refusal `body` holds, or `None` when it is not one: a status that is not a whole
    /// number from 400 to 599, a code that is not text, or a message that is blank or absent.
    fn of(body: Value) -> Option<Self> {
        serde_json::from_value::<Self>(body).ok().filter(|refusal| {
            (400..=599).contains(&refusal.status) && !refusal.message.trim().is_empty()
        })
    }
}

/// The request of a replica operation and its core, once the copy's owner is checked (see
/// [`copy_session`]).
fn copy_request(
    request_json: *const c_char,
) -> Result<(Arc<Core>, ReplicaRequest), (c_int, String)> {
    let Some(core) = current_core() else {
        return Err(failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED));
    };
    let Ok(mut request) = read_json::<ReplicaRequest>(request_json) else {
        return Err(failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON));
    };
    copy_session(&core, &mut request)?;
    Ok((core, request))
}

/// The route's conflict `{id}`, as the conflicts store it (a lowercase GUID), or `None`.
fn route_conflict(value: Option<&Value>) -> Option<String> {
    Uuid::parse_str(value?.as_str()?.trim())
        .ok()
        .map(|id| id.to_string())
}

fn no_content(message: &str) -> (c_int, String) {
    (
        FORTUNA_STATUS_NO_CONTENT,
        serialize(&DataOutput::success(Value::Null, message)),
    )
}

/// `POST /api/replica/outbox/{sequence}/refuse`: the pending entry the server refused, and the
/// later entries that depend on it, moved to the conflicts; answers the ids of the records
/// they touched or created, for the app to read from the server and apply with `records`.
pub(crate) fn refuse(request_json: *const c_char) -> (c_int, String) {
    let (core, mut request) = match copy_request(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Some(refusal) = ServerRefusal::of(request.body.take().unwrap_or(Value::Null)) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, REFUSAL_INVALID);
    };
    let Some(sequence) = route_sequence(request.route.get("sequence")) else {
        return failure(FORTUNA_STATUS_NOT_FOUND, ENTRY_NOT_FOUND);
    };
    let timestamp = wire_timestamp(Utc::now());
    match core.store.refuse_entry(sequence, &refusal, &timestamp) {
        Ok(Some(ids)) => (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(
                json!({"ids": ids}),
                "The refused change was moved to the conflicts.",
            )),
        ),
        Ok(None) => failure(FORTUNA_STATUS_NOT_FOUND, ENTRY_NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `GET /api/replica/conflicts`: the changes the server refused, oldest first.
pub(crate) fn conflicts(request_json: *const c_char) -> (c_int, String) {
    let (core, _) = match copy_request(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    match core.store.conflicts() {
        Ok(conflicts) => (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(
                json!({"conflicts": conflicts}),
                "Conflicts retrieved successfully.",
            )),
        ),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `DELETE /api/replica/conflicts/{id}`: a conflict discarded, or redone successfully.
pub(crate) fn discard(request_json: *const c_char) -> (c_int, String) {
    let (core, request) = match copy_request(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Some(id) = route_conflict(request.route.get("id")) else {
        return failure(FORTUNA_STATUS_NOT_FOUND, CONFLICT_NOT_FOUND);
    };
    match core.store.discard_conflict(&id) {
        Ok(true) => no_content("The conflict was discarded."),
        Ok(false) => failure(FORTUNA_STATUS_NOT_FOUND, CONFLICT_NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// What the server answered for a conflict's Redo it accepted (contract section 4, conflict
/// settle): the `Fortuna-Superseded` map, and as `records` the bodies the app read before
/// settling. Either may be left out; any other key (`versions`, `purged` and `range` among
/// them: no version is substituted here) is refused.
#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ConflictSettlement {
    #[serde(default)]
    pub(crate) superseded: BTreeMap<Uuid, Uuid>,
    #[serde(default)]
    pub(crate) records: Vec<Change>,
}

const CONFLICT_SETTLEMENT_INVALID: &str =
    "The body must be the server's answer to the Redo: {superseded, records}, with GUID ids.";

/// `POST /api/replica/conflicts/{id}/settle`: a conflict's Redo, accepted by the server, brought
/// into the copy (see [`ConflictSettlement`]) in one transaction, and the conflict removed.
pub(crate) fn conflict_settle(request_json: *const c_char) -> (c_int, String) {
    let (core, mut request) = match copy_request(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Some(id) = route_conflict(request.route.get("id")) else {
        return failure(FORTUNA_STATUS_NOT_FOUND, CONFLICT_NOT_FOUND);
    };
    let Ok(settlement) =
        serde_json::from_value::<ConflictSettlement>(request.body.take().unwrap_or(Value::Null))
    else {
        // The conflict is checked first, as discard does: an unknown one answers 404 whatever
        // the body.
        return match core.store.conflict_exists(&id) {
            Ok(true) => failure(FORTUNA_STATUS_BAD_REQUEST, CONFLICT_SETTLEMENT_INVALID),
            Ok(false) => failure(FORTUNA_STATUS_NOT_FOUND, CONFLICT_NOT_FOUND),
            Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
        };
    };
    match core.store.settle_conflict(&id, &settlement) {
        Ok(SettleOutcome::Settled) => no_content("The conflict was settled."),
        Ok(SettleOutcome::NotFound) => failure(FORTUNA_STATUS_NOT_FOUND, CONFLICT_NOT_FOUND),
        Ok(SettleOutcome::Refused(reason)) => failure(FORTUNA_STATUS_BAD_REQUEST, &reason),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `PUT /api/replica/conflicts/{id}`: a conflict's Redo, refused again by the server, keeps its
/// place with the new reason.
pub(crate) fn conflict_refused(request_json: *const c_char) -> (c_int, String) {
    let (core, mut request) = match copy_request(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Some(refusal) = ServerRefusal::of(request.body.take().unwrap_or(Value::Null)) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, REFUSAL_INVALID);
    };
    let Some(id) = route_conflict(request.route.get("id")) else {
        return failure(FORTUNA_STATUS_NOT_FOUND, CONFLICT_NOT_FOUND);
    };
    let timestamp = wire_timestamp(Utc::now());
    match core.store.refuse_conflict_again(&id, &refusal, &timestamp) {
        Ok(true) => no_content("The conflict's new refusal was recorded."),
        Ok(false) => failure(FORTUNA_STATUS_NOT_FOUND, CONFLICT_NOT_FOUND),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

const ATTACHMENT_NOT_FOUND: &str = "The attachment was not found.";
const CONTENT_NOT_BASE64: &str = "The content must be the attachment's file as base64.";
const CONTENT_OTHER_SIZE: &str =
    "The file does not hold the number of bytes its attachment states.";

/// `GET /api/replica/attachments/missing?limit={n}`: the attachments whose file is not on this
/// device, newest first.
pub(crate) fn attachments_missing(request_json: *const c_char) -> (c_int, String) {
    let (core, request) = match copy_request(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Some(limit) = outbox_limit(request.query.get("limit")) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, OUTBOX_LIMIT_OUT_OF_RANGE);
    };
    match core.store.missing_attachments(limit) {
        Ok(ids) => (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(
                json!({"ids": ids}),
                "Missing attachments retrieved successfully.",
            )),
        ),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `PUT /api/replica/attachments/{id}/content`: the file the server holds for an attachment,
/// stored in the copy.
pub(crate) fn attachment_content(request_json: *const c_char) -> (c_int, String) {
    let (core, request) = match copy_request(request_json) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Some(content) = request
        .body
        .as_ref()
        .and_then(|body| body.get("content"))
        .and_then(Value::as_str)
        .and_then(|encoded| STANDARD.decode(encoded).ok())
        .filter(|content| !content.is_empty())
    else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, CONTENT_NOT_BASE64);
    };
    let Some(id) = request
        .route
        .get("id")
        .and_then(Value::as_str)
        .and_then(|id| Uuid::parse_str(id.trim()).ok())
    else {
        return failure(FORTUNA_STATUS_NOT_FOUND, ATTACHMENT_NOT_FOUND);
    };
    match core.store.store_attachment_content(id, &content) {
        Ok(ContentOutcome::Stored) => no_content("The attachment's file was stored."),
        Ok(ContentOutcome::NotFound) => failure(FORTUNA_STATUS_NOT_FOUND, ATTACHMENT_NOT_FOUND),
        Ok(ContentOutcome::SizeMismatch) => failure(FORTUNA_STATUS_BAD_REQUEST, CONTENT_OTHER_SIZE),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

const DISCARD_PENDING_INVALID: &str = "discardPending, when present, must be true or false.";
const KEEP_REQUIRED: &str =
    "The body must say whether the copy's records are kept: {keep: true|false}.";

/// `POST /api/replica/end`: the copy ends, its records kept for the local account created next
/// or erased (`NativeStore::end_replica`), and every session of its owner with it. A start
/// whose import is still pending or running is not ended: 409 `core-not-empty`. `keep: false`
/// with entries in the outbox answers 409 `outbox-not-empty` unless `discardPending` is true; a
/// `discardPending` that is present and not a boolean answers 400.
pub(crate) fn end(request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED);
    };
    let Ok(mut request) = read_json::<ReplicaRequest>(request_json) else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    };
    let (marker, user_id) = match copy_session(&core, &mut request) {
        Ok(session) => session,
        Err(refused) => return refused,
    };
    let Some(keep) = request
        .body
        .as_ref()
        .and_then(|body| body.get("keep"))
        .and_then(Value::as_bool)
    else {
        return failure(FORTUNA_STATUS_BAD_REQUEST, KEEP_REQUIRED);
    };
    if !marker.ready {
        return refusal(FORTUNA_STATUS_CONFLICT, CORE_NOT_EMPTY);
    }
    let timestamp = wire_timestamp(Utc::now());
    let discard_pending = match request
        .body
        .as_ref()
        .and_then(|body| body.get("discardPending"))
    {
        None => false,
        Some(value) => match value.as_bool() {
            Some(discard) => discard,
            None => return failure(FORTUNA_STATUS_BAD_REQUEST, DISCARD_PENDING_INVALID),
        },
    };
    ended(
        core.store
            .end_replica(user_id, keep, discard_pending, &timestamp),
        &core,
    )
}

/// `POST /api/replica/forget`: the copy erased without its device key, as `end` with
/// `keep: false, discardPending: true` does, its owner taken from the marker. No token: the
/// key is lost. No marker and no local account but leftovers (`vacancy`'s `leftovers`): they
/// are cleared (`NativeStore::forget_replica`). Kept data a local account would adopt, a local
/// account, or an empty core: 409 `not-a-replica` and nothing is touched; a start whose import
/// is pending or running: 409 `core-not-empty`.
pub(crate) fn forget(request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED);
    };
    if read_json::<Value>(request_json).is_err() {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    }
    let timestamp = wire_timestamp(Utc::now());
    ended(core.store.forget_replica(&timestamp), &core)
}

/// The answer to an end or a forget, dropping the owner's sessions when the copy ended.
fn ended(outcome: Result<EndOutcome, StoreError>, core: &Core) -> (c_int, String) {
    match outcome {
        Ok(EndOutcome::LeftoversCleared(erased)) => {
            for user_id in erased {
                core.drop_sessions_of(user_id);
            }
            (
                FORTUNA_STATUS_OK,
                serialize(&DataOutput::success(
                    Value::Null,
                    "The data no account here can open was cleared.",
                )),
            )
        }
        Ok(EndOutcome::Ended(user_id)) => {
            core.drop_sessions_of(user_id);
            (
                FORTUNA_STATUS_OK,
                serialize(&DataOutput::success(
                    Value::Null,
                    "The local copy was ended.",
                )),
            )
        }
        // Another call ended the copy since its session was checked (and maybe started
        // another, another user's).
        Ok(EndOutcome::NotReplica) => refusal(FORTUNA_STATUS_CONFLICT, NOT_A_REPLICA),
        Ok(EndOutcome::NotReady) => refusal(FORTUNA_STATUS_CONFLICT, CORE_NOT_EMPTY),
        Ok(EndOutcome::OutboxNotEmpty) => refusal(FORTUNA_STATUS_CONFLICT, OUTBOX_NOT_EMPTY),
        Err(_) => failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    }
}

/// `GET /api/replica/vacancy`: what this core holds before a start, by the very rule the start
/// refuses a core with (`NativeStore::occupant`). Needs no token: it is asked before there is a
/// copy. A start whose import is pending or running: 409 `core-not-empty`.
pub(crate) fn vacancy(request_json: *const c_char) -> (c_int, String) {
    let Some(core) = current_core() else {
        return failure(FORTUNA_STATUS_NOT_INITIALIZED, NOT_INITIALIZED);
    };
    if read_json::<Value>(request_json).is_err() {
        return failure(FORTUNA_STATUS_BAD_REQUEST, INVALID_JSON);
    }
    let holds = match core.store.occupant() {
        Ok(None) => Value::Null,
        Ok(Some(Occupant::Replica { ready: true })) => Value::from("replica"),
        Ok(Some(Occupant::Replica { ready: false })) => {
            return refusal(FORTUNA_STATUS_CONFLICT, CORE_NOT_EMPTY);
        }
        Ok(Some(Occupant::LocalAccount)) => Value::from("localAccount"),
        Ok(Some(Occupant::KeptData)) => Value::from("keptData"),
        Ok(Some(Occupant::Leftovers)) => Value::from("leftovers"),
        Err(_) => return failure(FORTUNA_STATUS_INTERNAL_ERROR, INTERNAL_ERROR),
    };
    (
        FORTUNA_STATUS_OK,
        serialize(&DataOutput::success(
            json!({"holds": holds}),
            "What the core holds was retrieved.",
        )),
    )
}
