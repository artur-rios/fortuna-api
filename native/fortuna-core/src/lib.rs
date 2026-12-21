#![deny(unsafe_op_in_unsafe_fn)]

use std::collections::HashMap;
use std::ffi::{CStr, CString, c_char, c_int};
use std::path::PathBuf;
use std::ptr;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, OnceLock};
#[cfg(not(single_connection))]
use std::thread::JoinHandle;

use argon2::Argon2;
use argon2::password_hash::{PasswordHasher, PasswordVerifier, phc::PasswordHash};
use chrono::{DateTime, Duration, Timelike, Utc};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use uuid::Uuid;
use zeroize::{Zeroize, Zeroizing};

mod aggregation;
mod archive_format;
mod archive_import;
mod capture;
mod classification;
mod connection;
mod export;
mod hard_delete;
mod import;
mod installment;
mod invoice;
mod materialize;
mod operation;
mod persistence;
mod personal_archive;
mod planning;
mod projection;
mod reconcile;
mod recurrence;
mod replica;
mod search;
mod statement;
mod table;
mod transfer;
mod validation;
#[cfg(all(target_family = "wasm", target_os = "unknown"))]
mod web;

use operation::{NotImplementedOperation, OperationSpec};
use persistence::NativeStore;

#[cfg(test)]
type NativeOperationFunction = extern "C" fn(*const c_char, *mut *mut c_char) -> c_int;

/// Successful call. Operation functions use HTTP-compatible numeric statuses.
pub const FORTUNA_STATUS_OK: c_int = 200;
/// A resource was created successfully.
pub const FORTUNA_STATUS_CREATED: c_int = 201;
/// Long-running work was accepted and can be monitored through its job route.
pub const FORTUNA_STATUS_ACCEPTED: c_int = 202;
/// The operation succeeded and answers nothing: the envelope is a success with `data: null`.
pub const FORTUNA_STATUS_NO_CONTENT: c_int = 204;
/// The JSON request or initialization configuration is invalid.
pub const FORTUNA_STATUS_BAD_REQUEST: c_int = 400;
/// Authentication is absent, invalid, or expired.
pub const FORTUNA_STATUS_UNAUTHORIZED: c_int = 401;
/// The requested resource or disabled local-auth surface is unavailable.
pub const FORTUNA_STATUS_NOT_FOUND: c_int = 404;
/// Initialization was requested while the core was already initialized.
pub const FORTUNA_STATUS_CONFLICT: c_int = 409;
/// The upload is larger than the core accepts (a personal-data archive over this build's limit).
pub const FORTUNA_STATUS_PAYLOAD_TOO_LARGE: c_int = 413;
/// Persistence or another unexpected native-core operation failed.
pub const FORTUNA_STATUS_INTERNAL_ERROR: c_int = 500;
/// The route is exported for ABI stability but the native core does not implement it; the
/// failure envelope states why. `fortuna_capabilities` lists every such route under
/// `notImplemented`, so callers can present it as unavailable offline without calling it.
pub const FORTUNA_STATUS_NOT_IMPLEMENTED: c_int = 501;
/// An operation requiring initialized services was called before initialization.
pub const FORTUNA_STATUS_NOT_INITIALIZED: c_int = 503;

const INVALID_JSON: &str = "The request body is not valid JSON.";
const INVALID_CREDENTIALS: &str = "The local account name or secret is invalid.";
const INVALID_AUTHENTICATION_REQUEST: &str =
    "The local account name must be 1 to 200 characters and the secret 1 to 1024 characters.";
const AUTHENTICATED: &str = "Local account authenticated successfully.";
const LOCAL_AUTH_DISABLED: &str = "Local authentication is not available in this deployment.";
const NOT_INITIALIZED: &str = "The native core is not initialized.";
const INTERNAL_ERROR: &str = "The native core could not complete the operation.";
/// The code that starts the error of a call to a symbol the core does not export.
const UNKNOWN_SYMBOL: &str = "UNKNOWN_SYMBOL";
/// Upper bound for `tokenLifetimeSeconds`: 30 days. Anything longer is refused at
/// initialization so the expiry arithmetic can never overflow.
const MAXIMUM_TOKEN_LIFETIME_SECONDS: i64 = 30 * 24 * 60 * 60;

static CORE: OnceLock<Mutex<Option<Arc<Core>>>> = OnceLock::new();
static OUTSTANDING_STRINGS: AtomicUsize = AtomicUsize::new(0);

#[derive(Debug)]
struct Core {
    store: NativeStore,
    local_auth_enabled: bool,
    token_lifetime_seconds: i64,
    sessions: Mutex<HashMap<[u8; 32], Session>>,
    /// The background work this core started, joined at shutdown so none outlives it (#201).
    workers: Workers,
}

/// A core's background work. In single-connection mode (`cfg(single_connection)`, see build.rs)
/// there are no threads, as on the web: work runs inline and the job is complete when the call
/// that queued it returns, so there is nothing to join.
#[derive(Debug, Default)]
struct Workers {
    #[cfg(not(single_connection))]
    handles: Mutex<Vec<JoinHandle<()>>>,
}

impl Workers {
    /// Runs `work` on its own thread, kept to be joined.
    #[cfg(not(single_connection))]
    fn spawn(&self, work: impl FnOnce() + Send + 'static) {
        let mut handles = self
            .handles
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        handles.retain(|handle| !handle.is_finished());
        handles.push(std::thread::spawn(work));
    }

    /// Runs `work` now, on the caller's thread.
    #[cfg(single_connection)]
    fn spawn(&self, work: impl FnOnce() + Send + 'static) {
        work();
    }

    /// Waits for every worker, including one a call still in flight starts while the earlier
    /// ones are joined.
    #[cfg(not(single_connection))]
    fn join(&self) {
        loop {
            let handles: Vec<JoinHandle<()>> = std::mem::take(
                &mut *self
                    .handles
                    .lock()
                    .unwrap_or_else(|poisoned| poisoned.into_inner()),
            );
            if handles.is_empty() {
                return;
            }
            for handle in handles {
                let _ = handle.join();
            }
        }
    }

    /// Inline work has finished before it is joined.
    #[cfg(single_connection)]
    fn join(&self) {}
}

#[derive(Clone, Debug)]
struct Session {
    user_id: Uuid,
    expires_at: DateTime<Utc>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct InitializeRequest {
    database_path: PathBuf,
    #[serde(default = "default_true")]
    local_auth_enabled: bool,
    #[serde(default = "default_token_lifetime")]
    token_lifetime_seconds: i64,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct AuthenticateRequest {
    name: String,
    secret: String,
}

impl Drop for AuthenticateRequest {
    fn drop(&mut self) {
        self.secret.zeroize();
    }
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct AuthenticationOutput {
    token: String,
    expires_at: String,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct VersionOutput<'a> {
    version: &'a str,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct HealthOutput<'a> {
    status: &'a str,
    storage: &'a str,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct LifecycleOutput<'a> {
    status: &'a str,
}

#[derive(Debug, Serialize)]
struct DataOutput<T: Serialize> {
    data: Option<T>,
    messages: Vec<String>,
    errors: Vec<String>,
    timestamp: String,
    success: bool,
}

impl<T: Serialize> DataOutput<T> {
    pub(crate) fn success(data: T, message: impl Into<String>) -> Self {
        Self {
            data: Some(data),
            messages: vec![message.into()],
            errors: Vec::new(),
            timestamp: wire_timestamp(Utc::now()),
            success: true,
        }
    }

    pub(crate) fn failure(error: impl Into<String>) -> Self {
        Self::failures(vec![error.into()])
    }

    pub(crate) fn failures(errors: Vec<String>) -> Self {
        Self {
            data: None,
            messages: Vec::new(),
            errors,
            timestamp: wire_timestamp(Utc::now()),
            success: false,
        }
    }
}

impl Core {
    /// Runs `work` in the background (inline in single-connection mode), kept to be joined at
    /// shutdown.
    fn spawn_worker(&self, work: impl FnOnce() + Send + 'static) {
        self.workers.spawn(work);
    }

    /// Waits for every worker this core started.
    fn join_workers(&self) {
        self.workers.join();
    }

    fn authenticate(
        &self,
        request: &mut AuthenticateRequest,
    ) -> Result<AuthenticationOutput, AuthError> {
        if !self.local_auth_enabled {
            request.secret.zeroize();
            return Err(AuthError::Disabled);
        }
        // Mirrors the HTTP host: the name is trimmed and both inputs are bounded (in characters)
        // before anything reaches the store or Argon2.
        let name = request.name.trim();
        if name.is_empty()
            || name.chars().count() > 200
            || request.secret.is_empty()
            || request.secret.chars().count() > 1024
        {
            request.secret.zeroize();
            return Err(AuthError::InvalidRequest);
        }

        let credentials = self
            .store
            .find_credentials(name)
            .map_err(|_| AuthError::Internal)?;

        let dummy_hash = dummy_password_hash();
        let encoded_hash = credentials
            .as_ref()
            .map(|credentials| credentials.secret_hash.as_str())
            .unwrap_or(dummy_hash);
        let parsed_hash = PasswordHash::new(encoded_hash).map_err(|_| AuthError::Internal)?;
        let verified = Argon2::default()
            .verify_password(request.secret.as_bytes(), &parsed_hash)
            .is_ok();
        request.secret.zeroize();

        let Some(credentials) = credentials.filter(|_| verified) else {
            return Err(AuthError::InvalidCredentials);
        };
        let user_id = Uuid::parse_str(&credentials.user_id).map_err(|_| AuthError::Internal)?;
        let expires_at = self.session_expiry().ok_or(AuthError::Internal)?;

        Ok(self.issue_session(user_id, expires_at))
    }

    /// When a session issued now expires, or `None` when the configured lifetime cannot be
    /// represented. Callers compute this before any irreversible step (such as consuming a
    /// recovery code) so a failure here never leaves the account half-updated.
    fn session_expiry(&self) -> Option<DateTime<Utc>> {
        session_expiry(Utc::now(), self.token_lifetime_seconds)
    }

    fn authorize(&self, token: &mut String) -> Result<Uuid, AuthError> {
        let token_hash: [u8; 32] = Sha256::digest(token.as_bytes()).into();
        token.zeroize();
        let mut sessions = self
            .sessions
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        sessions.retain(|_, session| session.expires_at > Utc::now());
        sessions
            .get(&token_hash)
            .map(|session| session.user_id)
            .ok_or(AuthError::InvalidCredentials)
    }

    /// Ends every session of `user_id`: its tokens no longer authorize anything.
    fn drop_sessions_of(&self, user_id: Uuid) {
        self.sessions
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .retain(|_, session| session.user_id != user_id);
    }

    fn issue_session(&self, user_id: Uuid, expires_at: DateTime<Utc>) -> AuthenticationOutput {
        let token = format!("{}{}", Uuid::new_v4().simple(), Uuid::new_v4().simple());
        let token_hash = Sha256::digest(token.as_bytes()).into();
        let mut sessions = self
            .sessions
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        sessions.retain(|_, session| session.expires_at > Utc::now());
        sessions.insert(
            token_hash,
            Session {
                user_id,
                expires_at,
            },
        );
        AuthenticationOutput {
            token,
            expires_at: wire_timestamp(expires_at),
        }
    }
}

#[derive(Debug)]
enum AuthError {
    Disabled,
    InvalidRequest,
    InvalidCredentials,
    Internal,
}

fn default_true() -> bool {
    true
}

fn default_token_lifetime() -> i64 {
    3600
}

fn session_expiry(now: DateTime<Utc>, lifetime_seconds: i64) -> Option<DateTime<Utc>> {
    Duration::try_seconds(lifetime_seconds).and_then(|lifetime| now.checked_add_signed(lifetime))
}

fn is_valid_token_lifetime(lifetime_seconds: i64) -> bool {
    (1..=MAXIMUM_TOKEN_LIFETIME_SECONDS).contains(&lifetime_seconds)
}

fn core_slot() -> &'static Mutex<Option<Arc<Core>>> {
    CORE.get_or_init(|| Mutex::new(None))
}

fn current_core() -> Option<Arc<Core>> {
    core_slot()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .clone()
}

fn initialize_core(config: InitializeRequest) -> Result<(), c_int> {
    if config.database_path.as_os_str().is_empty()
        || !is_valid_token_lifetime(config.token_lifetime_seconds)
    {
        return Err(FORTUNA_STATUS_BAD_REQUEST);
    }

    let mut slot = core_slot()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if slot.is_some() {
        return Err(FORTUNA_STATUS_CONFLICT);
    }

    // Keep the first unknown-name authentication on the same one-Argon2-check path
    // as a wrong secret for an existing account.
    let _ = dummy_password_hash();
    let store =
        NativeStore::initialize(config.database_path).map_err(|_| FORTUNA_STATUS_INTERNAL_ERROR)?;
    *slot = Some(Arc::new(Core {
        store,
        local_auth_enabled: config.local_auth_enabled,
        token_lifetime_seconds: config.token_lifetime_seconds,
        sessions: Mutex::new(HashMap::new()),
        workers: Workers::default(),
    }));
    Ok(())
}

fn dummy_password_hash() -> &'static str {
    static DUMMY: OnceLock<String> = OnceLock::new();
    DUMMY.get_or_init(|| hash_secret("fortuna-native-dummy-credential").expect("dummy hash"))
}

fn hash_secret(secret: &str) -> Result<String, argon2::password_hash::Error> {
    Argon2::default()
        .hash_password(secret.as_bytes())
        .map(|hash| hash.to_string())
}

fn wire_timestamp(timestamp: DateTime<Utc>) -> String {
    format!(
        "{}.{:07}Z",
        timestamp.format("%Y-%m-%dT%H:%M:%S"),
        timestamp.nanosecond() / 100
    )
}

fn serialize<T: Serialize>(value: &T) -> String {
    serde_json::to_string(value).unwrap_or_else(|_| {
        "{\"data\":null,\"messages\":[],\"errors\":[\"The native core could not serialize its response.\"],\"timestamp\":\"1970-01-01T00:00:00.0000000Z\",\"success\":false}".to_owned()
    })
}

fn read_json<T: for<'de> Deserialize<'de>>(request_json: *const c_char) -> Result<T, ()> {
    if request_json.is_null() {
        return Err(());
    }
    // SAFETY: The C contract requires a valid, NUL-terminated UTF-8 string for every request.
    let raw = unsafe { CStr::from_ptr(request_json) }
        .to_str()
        .map_err(|_| ())?;
    let owned = Zeroizing::new(raw.to_owned());
    serde_json::from_str(&owned).map_err(|_| ())
}

fn write_response(response_json: *mut *mut c_char, body: String) -> c_int {
    let Ok(response) = CString::new(body) else {
        return FORTUNA_STATUS_INTERNAL_ERROR;
    };
    // SAFETY: guarded_call rejects NULL and initializes this caller-owned out pointer.
    unsafe { *response_json = response.into_raw() };
    OUTSTANDING_STRINGS.fetch_add(1, Ordering::SeqCst);
    FORTUNA_STATUS_OK
}

fn guarded_call(response_json: *mut *mut c_char, body: impl FnOnce() -> (c_int, String)) -> c_int {
    if response_json.is_null() {
        return FORTUNA_STATUS_BAD_REQUEST;
    }
    // SAFETY: The pointer was checked for NULL and belongs to the caller.
    unsafe { *response_json = ptr::null_mut() };

    let (status, response) = std::panic::catch_unwind(std::panic::AssertUnwindSafe(body))
        .unwrap_or_else(|_| {
            (
                FORTUNA_STATUS_INTERNAL_ERROR,
                serialize(&DataOutput::<Value>::failure(INTERNAL_ERROR)),
            )
        });
    if write_response(response_json, response) == FORTUNA_STATUS_OK {
        status
    } else {
        FORTUNA_STATUS_INTERNAL_ERROR
    }
}

fn operation_call(
    operation: OperationSpec,
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || {
        operation::execute(operation, request_json)
    })
}

/// Answer an export the native core does not implement. Neither initialization nor the request
/// matter: the route never does work, so it never reports success. The generated exports call it
/// for the routes build.rs lists as not implemented, none today.
#[cfg_attr(not(test), allow(dead_code))]
fn not_implemented_call(
    operation: NotImplementedOperation,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || operation::not_implemented(operation))
}

/// Describe every route available to offline callers, every exported route that is not
/// implemented offline, and every deliberately absent route.
/// Initialization is not required. The response is library-owned and must be released with
/// `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_capabilities(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || operation::capabilities(request_json))
}

include!(concat!(env!("OUT_DIR"), "/generated_operations.rs"));

/// A request export of the C ABI: request JSON in, a library-owned response JSON out.
type RequestExport = extern "C" fn(*const c_char, *mut *mut c_char) -> c_int;

include!(concat!(env!("OUT_DIR"), "/web_dispatch.rs"));

/// Panics: the browser smoke test's way to crash the web core on purpose (web/smoke, scenario
/// "panic"). Only in a build with the `smoke-panic` feature, which `ci/native-web.sh check` turns
/// on for its smoke build and no release build does. It is reached only through `dispatch_symbol`:
/// it is not a C export (no `no_mangle`), so the C header never has it.
#[cfg(feature = "smoke-panic")]
extern "C" fn fortuna_smoke_panic(
    _request_json: *const c_char,
    _response_json: *mut *mut c_char,
) -> c_int {
    panic!("smoke panic");
}

/// Calls the C export named `symbol` with `request_json` and returns its status and response
/// JSON, freeing the response string. The web core has no C ABI to link against, so its `call`
/// (src/web.rs) names each route by the symbol a native caller links. Every request export is
/// reachable: the hand-written ones and one per route (build.rs generates the lookup). A symbol
/// the core does not export answers 404 with an `UNKNOWN_SYMBOL` failure envelope.
#[cfg_attr(
    not(any(test, all(target_family = "wasm", target_os = "unknown"))),
    allow(dead_code)
)]
pub(crate) fn dispatch_symbol(symbol: &str, request_json: &str) -> (i32, String) {
    let Some(export) = export_by_symbol(symbol) else {
        return (
            FORTUNA_STATUS_NOT_FOUND,
            serialize(&DataOutput::<Value>::failure(format!(
                "{UNKNOWN_SYMBOL}: the native core has no export '{symbol}'."
            ))),
        );
    };
    let Ok(request) = CString::new(request_json) else {
        return (
            FORTUNA_STATUS_BAD_REQUEST,
            serialize(&DataOutput::<Value>::failure(INVALID_JSON)),
        );
    };
    // The request can hold a secret: its copy is wiped once the export has read it.
    let request = Zeroizing::new(request.into_bytes_with_nul());
    let mut response = ptr::null_mut();
    let status = export(request.as_ptr().cast::<c_char>(), &mut response);
    if response.is_null() {
        return (
            FORTUNA_STATUS_INTERNAL_ERROR,
            serialize(&DataOutput::<Value>::failure(INTERNAL_ERROR)),
        );
    }
    // SAFETY: a non-NULL response is a live NUL-terminated string this library returned.
    let body = unsafe { CStr::from_ptr(response) }
        .to_string_lossy()
        .into_owned();
    // SAFETY: released once, by the library that returned it.
    unsafe { fortuna_string_free(response) };
    (status, body)
}

/// Initialize the native core from a UTF-8 JSON object.
///
/// Request: `{"databasePath":"/absolute/path/fortuna.db","localAuthEnabled":true,
/// "tokenLifetimeSeconds":3600}`. `tokenLifetimeSeconds` must be between 1 and 2592000
/// (30 days). The database is created and migrated on demand.
/// Concurrent calls are supported; a second initialization returns 409.
/// The response is always library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_initialize(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || {
        let Ok(config) = read_json::<InitializeRequest>(request_json) else {
            return (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failure(INVALID_JSON)),
            );
        };
        match initialize_core(config) {
            Ok(()) => (
                FORTUNA_STATUS_OK,
                serialize(&DataOutput::success(
                    LifecycleOutput {
                        status: "initialized",
                    },
                    "Native core initialized successfully.",
                )),
            ),
            Err(FORTUNA_STATUS_BAD_REQUEST) => (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failure(
                    "DatabasePath and a TokenLifetimeSeconds between 1 and 2592000 are required.",
                )),
            ),
            Err(FORTUNA_STATUS_CONFLICT) => (
                FORTUNA_STATUS_CONFLICT,
                serialize(&DataOutput::<Value>::failure(
                    "The native core is already initialized.",
                )),
            ),
            Err(_) => (
                FORTUNA_STATUS_INTERNAL_ERROR,
                serialize(&DataOutput::<Value>::failure(INTERNAL_ERROR)),
            ),
        }
    })
}

/// Shut down the current native core and invalidate all in-memory sessions.
/// The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_shutdown(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || {
        if read_json::<Value>(request_json).is_err() {
            return (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failure(INVALID_JSON)),
            );
        }
        let core = core_slot()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .take();
        // The slot is released before waiting, so a call that arrives meanwhile is answered
        // "not initialized" at once rather than queued behind the workers.
        let Some(core) = core else {
            return (
                FORTUNA_STATUS_NOT_INITIALIZED,
                serialize(&DataOutput::<Value>::failure(NOT_INITIALIZED)),
            );
        };
        core.join_workers();
        (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(
                LifecycleOutput { status: "stopped" },
                "Native core shut down successfully.",
            )),
        )
    })
}

/// Return the native core package version. Initialization is not required.
/// The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_version(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || {
        if read_json::<Value>(request_json).is_err() {
            return (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failure(INVALID_JSON)),
            );
        }
        (
            FORTUNA_STATUS_OK,
            serialize(&DataOutput::success(
                VersionOutput {
                    version: env!("CARGO_PKG_VERSION"),
                },
                "Native core version retrieved successfully.",
            )),
        )
    })
}

/// Return 200 when SQLite can be opened, or 503 before initialization.
/// The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_health(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || {
        if read_json::<Value>(request_json).is_err() {
            return (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failure(INVALID_JSON)),
            );
        }
        let Some(core) = current_core() else {
            return (
                FORTUNA_STATUS_NOT_INITIALIZED,
                serialize(&DataOutput::<Value>::failure(NOT_INITIALIZED)),
            );
        };
        match core.store.health() {
            Ok(()) => (
                FORTUNA_STATUS_OK,
                serialize(&DataOutput::success(
                    HealthOutput {
                        status: "healthy",
                        storage: "sqlite",
                    },
                    "Native core is healthy.",
                )),
            ),
            Err(_) => (
                FORTUNA_STATUS_INTERNAL_ERROR,
                serialize(&DataOutput::<Value>::failure(INTERNAL_ERROR)),
            ),
        }
    })
}

/// Mirror `POST /api/local-accounts/authenticate` for the native local account.
///
/// Request body: `{"name":"Local User","secret":"..."}`. The response uses the
/// same `DataOutput<AuthenticateLocalAccountCommandOutput?>` JSON shape as HTTP.
/// The request is copied only into zeroizing memory and is never logged.
/// The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_api_local_accounts_authenticate(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || {
        let Some(core) = current_core() else {
            return (
                FORTUNA_STATUS_NOT_INITIALIZED,
                serialize(&DataOutput::<Value>::failure(NOT_INITIALIZED)),
            );
        };
        let Ok(mut request) = read_json::<AuthenticateRequest>(request_json) else {
            return (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failure(INVALID_JSON)),
            );
        };
        if let Some(refused) =
            replica::refuse_server_only(&core, "POST", "/api/local-accounts/authenticate")
        {
            return refused;
        }
        match core.authenticate(&mut request) {
            Ok(output) => (
                FORTUNA_STATUS_OK,
                serialize(&DataOutput::success(output, AUTHENTICATED)),
            ),
            Err(AuthError::Disabled) => (
                FORTUNA_STATUS_NOT_FOUND,
                serialize(&DataOutput::<Value>::failure(LOCAL_AUTH_DISABLED)),
            ),
            Err(AuthError::InvalidRequest) => (
                FORTUNA_STATUS_BAD_REQUEST,
                serialize(&DataOutput::<Value>::failure(
                    INVALID_AUTHENTICATION_REQUEST,
                )),
            ),
            Err(AuthError::InvalidCredentials) => (
                FORTUNA_STATUS_UNAUTHORIZED,
                serialize(&DataOutput::<Value>::failure(INVALID_CREDENTIALS)),
            ),
            Err(AuthError::Internal) => (
                FORTUNA_STATUS_INTERNAL_ERROR,
                serialize(&DataOutput::<Value>::failure(INTERNAL_ERROR)),
            ),
        }
    })
}

/// `GET /api/replica`, core-only (not in `fortuna_capabilities`): the local copy's summary,
/// `{serverAddress, subject, cursor, pending, conflicts, missingAttachments, toRefresh,
/// outboxTail}`.
///
/// Request: `{"token":"..."}`. Answers 409 `not-a-replica` in a core without a copy and 401 for a
/// token that is not the copy's owner's. The response is library-owned and must be released with
/// `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_state(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::state(request_json))
}

/// `POST /api/replica/start`, core-only (not in `fortuna_capabilities`): makes this core a local
/// copy of a server account, restored from the server's personal-data archive.
///
/// Request: `{"body":{"serverAddress":"...","subject":"...","deviceKey":"<base64 of 32 bytes>",
/// "archive":{"fileName":"...","contentType":"...","content":"<base64>"}}}`, no token. Answers 202
/// `{jobId, token}`: the token is the copy's session, which polls the import through
/// `fortuna_api_me_data_import_by_job_id_get`. Answers 400 listing every invalid field, 400 with
/// the reason for an archive whose ZIP directory or manifest is refused (one without the
/// manifest's `syncCursor` and `syncSequence` included), and 409 `core-not-empty` exactly when
/// `fortuna_replica_vacancy` would not answer `null`: in a core with a copy, a local account, a
/// profile, records, or a row a copy's outbox, conflicts, statements to recompute or ids to
/// refresh left behind. An archive over the size limit gets 413 and is not decoded.
/// A start whose import fails later is undone, leaving the core as it was (the job is gone: its
/// poll answers 404). Only the device key's SHA-256 is kept; the request is copied only into
/// zeroizing memory and is never logged. The response is library-owned and must be released with
/// `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_start(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::start(request_json))
}

/// `POST /api/replica/open`, core-only (not in `fortuna_capabilities`): a session for the local
/// copy, given the device key it was started with.
///
/// Request: `{"body":{"deviceKey":"<base64 of 32 bytes>"}}`, no token. Answers 200
/// `{token, expiresAt}`, 400 for a key that is not base64 of 32 bytes, 409 `not-a-replica` in a
/// core without a copy and 401 for another key. The request is copied only into zeroizing memory
/// and is never logged. The response is library-owned and must be released with
/// `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_open(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::open(request_json))
}

/// `GET /api/replica/outbox?limit={n}`, core-only (not in `fortuna_capabilities`): the local
/// copy's writes waiting for the server, oldest first, `{entries: [Entry]}`.
///
/// Request: `{"token":"...","query":{"limit":100}}`. An entry is `{sequence, replayId, method,
/// route, query, body, upload, assignedIds, baseVersions, ifMatch, madeAt}`: `route` is the
/// concrete path, `upload` an attachment's `{fileName, contentType, content}` or null, and
/// `ifMatch` the base version of the record the route targets, or null. `limit` defaults to 100;
/// one outside 1 to 1,000 answers 400. Answers 409 `not-a-replica` in a core without a copy and
/// 401 for a token that is not the copy's owner's. The response is library-owned and must be
/// released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_outbox(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::outbox(request_json))
}

/// `POST /api/replica/changes`, core-only (not in `fortuna_capabilities`): applies a page of the
/// server's feed to the local copy, verbatim, and stores its cursor, in one transaction.
///
/// Request: `{"token":"...","body":{"changes":[Change],"rates":[Rate],"cursor":"...",
/// "hasMore":false}}`, a page of `GET /api/sync/changes`. Each change upserts or purges one record
/// in the archive's format; rates are upserted by pair, date and source. On the last page
/// (`hasMore: false`) the statements whose records or charges a catch-up changed are reconciled
/// with the server's figures. Answers 200 with `data: null`; 400 naming the change at fault (and
/// applying nothing); 409 `outbox-not-empty` while a write waits for the server; 409
/// `not-a-replica` in a core without a ready copy; 401 for a token that is not the copy's owner's.
/// Nothing it writes is an outbox or audit entry. The response is library-owned and must be
/// released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_changes(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::changes(request_json))
}

/// `POST /api/replica/records`, core-only (not in `fortuna_capabilities`): applies records the
/// app read from the server by id, verbatim, in one transaction, and removes them from the ids to
/// refresh.
///
/// Request: `{"token":"...","body":{"records":[Change]}}`, the answer of `GET /api/sync/records`:
/// a `purge` without a `resource` removes the record of that id whatever its resource. The
/// statements they touch are reconciled at once; the cursor is untouched. Answers 200 with
/// `data: null`; 400 naming the record at fault (and applying nothing); 409 `outbox-not-empty`
/// when a waiting write names one of the ids, applying nothing and leaving the ids to refresh as
/// they were; 409 `not-a-replica` in a core without a ready copy;
/// 401 for a token that is not the copy's owner's. The response is library-owned and must be
/// released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_records(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::records(request_json))
}

/// `POST /api/replica/outbox/{sequence}/settle`, core-only (not in `fortuna_capabilities`):
/// settles the outbox entry the server accepted, in one transaction.
///
/// Request: `{"token":"...","route":{"sequence":3},"body":{"versions":{"<id>":42},
/// "purged":["<id>"],"superseded":{"<device id>":"<server id>"},"records":[Change]}}`: the
/// server's `Fortuna-Versions` and `Fortuna-Superseded` answers, and as `records` the bodies,
/// read through `GET /api/sync/records`, of the union of `observed` and (versions - {target,
/// unsuperseded assigned ids}) (R41): an observed id is sent with its body even when it is one
/// of the entry's assigned ids, since the body has no `observed` key and the core would
/// otherwise take it for a record this write created. In this order: each superseded device id
/// is rewritten to the server's in every record and every other entry and conflict (its record
/// removed when the server's is stored or carried in `records`, else re-keyed); `records` are
/// applied verbatim, at their own versions; the `versions` of the entry's target and of the
/// records it created that were not superseded are stored and substituted into later entries'
/// base versions, except for the ids in `records`, which are stored at their own version and
/// never substituted (R38a), and every other version is not taken (its record keeps the version
/// it has: never a version without its body); `purged` ids are removed; the entry's assigned
/// ids neither versioned nor superseded are dropped; the entry is removed. Answers 200 with
/// `data: null`; 400 for a body with an unknown key (a `range` included), an id that is not a
/// GUID, a version that is not a positive whole number, or a refused record, changing nothing;
/// 404 when no pending entry has that sequence; 409 `not-a-replica` in a core without a copy;
/// 401 for a token that is not the copy's owner's. Nothing it writes is an outbox or audit
/// entry. The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_settle(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::settle(request_json))
}

/// `POST /api/replica/outbox/{sequence}/refuse`, core-only (not in `fortuna_capabilities`): moves
/// the outbox entry the server refused, and every later entry that names or touched one of its
/// records (transitively), to the conflicts, in one transaction.
///
/// Request: `{"token":"...","route":{"sequence":3},"body":{"status":412,"code":"changed-since",
/// "message":"..."}}`: the server's status (400 to 599), its refusal code (or null) and its
/// message (required). The refused entry keeps the server's reason; each dependant gets the
/// same status, the code `depends-on-refused-change`, the message `depends on a refused change`
/// and, in `dependsOn`, the sequence of the earliest moved entry it names. Answers 200 `{ids}`:
/// every id the moved entries touched or created, sorted, which the app reads through
/// `GET /api/sync/records` and applies with `fortuna_replica_records`; they stay in the state's
/// `toRefresh` until then, across restarts. Refusing a sequence that is already a conflict
/// answers the same ids again and changes nothing. Answers 400 for an invalid body, 404 when no
/// entry or conflict has that sequence, 409 `not-a-replica` in a core without a copy and 401 for
/// a token that is not the copy's owner's. The records are left as they are. The response is
/// library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_refuse(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::refuse(request_json))
}

/// `GET /api/replica/conflicts`, core-only (not in `fortuna_capabilities`): the changes the server
/// refused, oldest first by sequence, `{conflicts: [Conflict]}`.
///
/// Request: `{"token":"..."}`. A conflict is an outbox entry (`fortuna_replica_outbox`'s `Entry`,
/// `ifMatch` included) plus `{id, refusedAt, status, code, message, dependsOn}`. Answers 409
/// `not-a-replica` in a core without a copy and 401 for a token that is not the copy's owner's.
/// The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_conflicts(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::conflicts(request_json))
}

/// `DELETE /api/replica/conflicts/{id}`, core-only (not in `fortuna_capabilities`): removes a
/// conflict, discarded by the user or redone successfully.
///
/// Request: `{"token":"...","route":{"id":"<conflict id>"}}`. Answers 204 with `data: null`, 404
/// for an unknown id, 409 `not-a-replica` in a core without a copy and 401 for a token that is
/// not the copy's owner's. It touches neither the records nor the outbox. The response is
/// library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_discard(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::discard(request_json))
}

/// `PUT /api/replica/conflicts/{id}`, core-only (not in `fortuna_capabilities`): records that the
/// server refused a conflict's Redo again.
///
/// Request: `{"token":"...","route":{"id":"<conflict id>"},"body":{"status":409,"code":"...",
/// "message":"..."}}`, validated as `fortuna_replica_refuse`'s. The conflict takes the new
/// status, code, message and refusal time, and no longer depends on another (the server refused
/// it on its own); it keeps its place in the list. Answers 204 with `data: null`, 400 for an
/// invalid body, 404 for an unknown id, 409 `not-a-replica` in a core without a copy and 401 for
/// a token that is not the copy's owner's. It touches neither the records nor the outbox. The
/// response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_conflict_refused(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::conflict_refused(request_json))
}

/// `GET /api/replica/attachments/missing?limit={n}`, core-only (not in `fortuna_capabilities`):
/// the attachments whose file is not on this device, newest first, `{ids: [string]}`.
///
/// Request: `{"token":"...","query":{"limit":100}}`; `limit` is the outbox's (default 100, 1 to
/// 1,000, else 400). Answers 409 `not-a-replica` in a core without a copy and 401 for a token
/// that is not the copy's owner's. The response is library-owned and must be released with
/// `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_attachments_missing(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::attachments_missing(request_json))
}

/// `PUT /api/replica/attachments/{id}/content`, core-only (not in `fortuna_capabilities`): stores
/// the file the server holds for an attachment of the local copy.
///
/// Request: `{"token":"...","route":{"id":"<attachment id>"},"body":{"content":"<base64>"}}`.
/// Answers 204 with `data: null`; 400 for content that is empty or not base64, or whose length is
/// not the attachment's `sizeInBytes`; 404 for an unknown or deleted attachment; 409
/// `not-a-replica` in a core without a copy and 401 for a token that is not the copy's owner's.
/// It stamps nothing and adds no outbox or audit entry. The response is library-owned and must
/// be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_attachment_content(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::attachment_content(request_json))
}

/// `POST /api/replica/end`, core-only (not in `fortuna_capabilities`): ends the local copy,
/// keeping or erasing its records.
///
/// Request: `{"token":"...","body":{"keep":true}}` (`keep: false` also takes
/// `"discardPending": true`). In one transaction the outbox, the conflicts,
/// the ids to refresh, the statements to recompute and the replica marker (with the device key's
/// hash) are removed. `keep: false` then erases the copy's owner as `POST /api/me/erasure` does:
/// every record, the profile and its jobs, leaving the audit trail and erasure's single
/// `EraseUserCommand` row. `keep: true` leaves the records, now without a version, the profile
/// and the audit trail as they are, for the local account `POST /api/local-accounts` creates next,
/// which then owns them. Every session of the copy's owner ends with it. `keep: false` with
/// entries still in the outbox answers 409 `outbox-not-empty` and changes nothing unless
/// `discardPending` is true (conflicts don't count). Answers 200 with
/// `data: null`; 400 when `keep` is missing or not a boolean, or `discardPending` is present and
/// not a boolean; 409 `core-not-empty` while the start's import is pending or running; 409
/// `not-a-replica` in a core without a copy and 401 for a token that is not the copy's owner's.
/// The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_end(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::end(request_json))
}

/// `POST /api/replica/forget`, core-only (not in `fortuna_capabilities`): erases the local
/// copy without its device key, for a copy whose key is lost.
///
/// Request: `{}` (no token; a body that is not JSON answers 400). Erases exactly as
/// `fortuna_replica_end` with `{"keep":false,"discardPending":true}` does: the records, the
/// outbox, the conflicts, the marker and the key's hash, leaving the audit trail and erasure's
/// single `EraseUserCommand` row. The owner is the marker's, and every session of it ends.
/// Answers 200 with `data: null`; 409 `core-not-empty` while the start's import is pending or
/// running. With no marker and no local account but leftovers (what `fortuna_replica_vacancy`
/// answers as `leftovers`: data no account here can open), it clears them instead and answers
/// 200 with `data: null`: every profile is erased as `POST /api/me/erasure` does (the audit
/// trail and erasure's row stay) and every other row a start counts goes. Answers 409
/// `not-a-replica`, touching nothing, for kept data (`keptData`, which the local account
/// created next adopts), a local account, or an empty core. The response is library-owned and
/// must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_forget(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::forget(request_json))
}

/// `GET /api/replica/vacancy`, core-only (not in `fortuna_capabilities`): what this core holds
/// before a start, by the very rule `fortuna_replica_start` refuses a core with.
///
/// Request: `{}` (no token; a body that is not JSON answers 400). Answers 200 with
/// `data: {"holds": null | "replica" | "localAccount" | "keptData" | "leftovers"}`, the first
/// that applies: `replica` when the core holds a copy (its marker); `localAccount` when it holds
/// a local account; `keptData` when it holds neither but exactly one profile, with or without
/// records, and no row of a copy's outbox, conflicts, statements to recompute or ids to refresh
/// (what `fortuna_replica_end` with `keep: true` leaves, and the local account created next
/// adopts); `leftovers` when it holds neither but such a row, more than one profile, or records
/// with no single profile to adopt them, which `fortuna_replica_forget` clears; `null` when it
/// holds no profile, record or such row, the only answer for which a start is not refused as
/// `core-not-empty`. Answers 409 `core-not-empty` while a start's import is pending or running.
/// The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_vacancy(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::vacancy(request_json))
}

/// `POST /api/replica/conflicts/{id}/settle`, core-only (not in `fortuna_capabilities`): brings a
/// conflict's Redo, accepted by the server, into the copy.
///
/// Request: `{"token":"...","route":{"id":"<conflict id>"},"body":{"superseded":{"<device id>":
/// "<server id>"},"records":[Change]}}`, either key optional. In one transaction: each superseded
/// device id is rewritten to the server's in every record, pending entry, other conflict and
/// statement to recompute, as `fortuna_replica_settle` does; `records` are applied verbatim at
/// their own versions, with no outbox guard, and leave the ids to refresh; the conflict is
/// removed. No version is substituted into any entry's base versions, and nothing written is an
/// outbox or audit entry. Answers 204 with `data: null`; 400 for any other key (`versions`,
/// `purged`, `range`, …), an id that is not a GUID or a record the core refuses, changing
/// nothing; 404 for an unknown id, as `fortuna_replica_discard` does; 409 `not-a-replica` in a
/// core without a copy and 401 for a token that is not the copy's owner's. The response is
/// library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_replica_conflict_settle(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    guarded_call(response_json, || replica::conflict_settle(request_json))
}

/// Mirror `GET /api/accounts/{id}` for the authenticated native local account.
///
/// Transport metadata and route values are carried in one JSON object:
/// `{"token":"...","id":"uuid","includeDeleted":false}`. The response is the
/// HTTP `DataOutput<FinancialAccountOutput?>` shape. Decimal fields are read from
/// SQLite TEXT and emitted as invariant decimal strings without a float conversion.
/// The response is library-owned and must be released with `fortuna_string_free`.
#[unsafe(no_mangle)]
pub extern "C" fn fortuna_api_accounts_get_by_id(
    request_json: *const c_char,
    response_json: *mut *mut c_char,
) -> c_int {
    operation_call(
        OperationSpec {
            symbol: "fortuna_api_accounts_get_by_id",
            method: "GET",
            path: "/api/accounts/{id}",
            area: "Accounts",
            long_running: false,
            response_schema: "FinancialAccountOutputDataOutput",
        },
        request_json,
        response_json,
    )
}

/// Release a response returned by any Fortuna native-core function.
///
/// Passing NULL is a no-op. A non-NULL pointer must be released exactly once by
/// the same loaded library instance; accessing it after this call is invalid.
///
/// # Safety
///
/// A non-NULL pointer must have been returned through a response out parameter by
/// this exact loaded library instance and must not have been freed previously.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fortuna_string_free(response_json: *mut c_char) {
    if response_json.is_null() {
        return;
    }
    // SAFETY: The contract requires a pointer returned by CString::into_raw in write_response.
    drop(unsafe { CString::from_raw(response_json) });
    OUTSTANDING_STRINGS.fetch_sub(1, Ordering::SeqCst);
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::NaiveDate;
    use std::ffi::CString;
    use std::io::{Cursor, Read};
    use std::path::Path;

    use base64::Engine;
    use base64::engine::general_purpose::STANDARD;
    use rusqlite::{Connection, params};
    use zip::ZipArchive;

    static TEST_LOCK: Mutex<()> = Mutex::new(());

    struct Response {
        status: c_int,
        body: String,
    }

    fn call(
        function: extern "C" fn(*const c_char, *mut *mut c_char) -> c_int,
        request: &str,
    ) -> Response {
        let request = CString::new(request).unwrap();
        let mut output = ptr::null_mut();
        let status = function(request.as_ptr(), &mut output);
        assert!(!output.is_null());
        // SAFETY: The ABI returned a live NUL-terminated response pointer.
        let body = unsafe { CStr::from_ptr(output) }
            .to_str()
            .unwrap()
            .to_owned();
        // SAFETY: `output` came from this loaded library and is released once here.
        unsafe { fortuna_string_free(output) };
        Response { status, body }
    }

    fn temp_database() -> PathBuf {
        std::env::temp_dir().join(format!("fortuna-native-{}.db", Uuid::new_v4()))
    }

    fn initialize(path: &Path, enabled: bool) -> Response {
        call(
            fortuna_initialize,
            &serde_json::json!({
                "databasePath": path,
                "localAuthEnabled": enabled,
                "tokenLifetimeSeconds": 3600
            })
            .to_string(),
        )
    }

    fn seed(path: &Path, secret: &str, opening_balance: &str) -> (Uuid, Uuid) {
        let user_id = Uuid::new_v4();
        let account_id = Uuid::new_v4();
        let now = "2026-09-09T12:34:56.1234567Z";
        let connection = Connection::open(path).unwrap();
        connection
            .execute(
                "INSERT INTO native_user_profile(public_id, display_name, created_at, updated_at)
             VALUES (?1, 'Local User', ?2, ?2)",
                params![user_id.to_string(), now],
            )
            .unwrap();
        connection.execute(
            "INSERT INTO native_local_account(public_id, user_id, name, secret_hash, created_at, updated_at)
             VALUES (?1, ?2, 'Local User', ?3, ?4, ?4)",
            params![Uuid::new_v4().to_string(), user_id.to_string(), hash_secret(secret).unwrap(), now],
        ).unwrap();
        connection
            .execute(
                "INSERT INTO native_offline_record(
                 public_id, user_id, resource, body_json, is_deleted, created_at, updated_at)
             VALUES (?1, ?2, 'accounts', ?3, 0, ?4, ?4)",
                params![
                    account_id.to_string(),
                    user_id.to_string(),
                    format!(
                        r#"{{"id":"{account_id}","name":"Exact account","institution":"Native bank","accountType":1,"currencyCode":"BRL","openingBalance":{opening_balance},"isDeleted":false,"createdAt":"{now}","updatedAt":"{now}"}}"#
                    ),
                    now
                ],
            )
            .unwrap();
        (user_id, account_id)
    }

    fn token_from(response: &Response) -> String {
        serde_json::from_str::<Value>(&response.body).unwrap()["data"]["token"]
            .as_str()
            .unwrap()
            .to_owned()
    }

    fn create_local_user(path: &Path) -> String {
        assert_eq!(FORTUNA_STATUS_OK, initialize(path, true).status);
        let created = call(
            fortuna_api_local_accounts_post,
            r#"{"displayName":"Local User","secret":"correct-horse-battery-staple","storageMode":1}"#,
        );
        assert_eq!(FORTUNA_STATUS_CREATED, created.status, "{}", created.body);
        let created_json: Value = serde_json::from_str(&created.body).unwrap();
        assert_eq!(
            10,
            created_json["data"]["recoveryCodes"]
                .as_array()
                .unwrap()
                .len()
        );
        let authenticated = call(
            fortuna_api_local_accounts_authenticate_post,
            r#"{"name":"Local User","secret":"correct-horse-battery-staple"}"#,
        );
        assert_eq!(
            FORTUNA_STATUS_OK, authenticated.status,
            "{}",
            authenticated.body
        );
        token_from(&authenticated)
    }

    fn stop() {
        if current_core().is_some() {
            let response = call(fortuna_shutdown, "{}");
            assert_eq!(FORTUNA_STATUS_OK, response.status);
        }
    }

    fn test_guard() -> std::sync::MutexGuard<'static, ()> {
        TEST_LOCK
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    #[test]
    fn given_native_lifecycle_when_called_then_initialization_version_health_and_shutdown_are_safe()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();

        assert_eq!(FORTUNA_STATUS_OK, call(fortuna_version, "{}").status);
        assert_eq!(
            FORTUNA_STATUS_NOT_INITIALIZED,
            call(fortuna_health, "{}").status
        );
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        assert_eq!(FORTUNA_STATUS_CONFLICT, initialize(&path, true).status);
        assert_eq!(FORTUNA_STATUS_OK, call(fortuna_health, "{}").status);
        assert_eq!(FORTUNA_STATUS_OK, call(fortuna_shutdown, "{}").status);
        assert_eq!(
            FORTUNA_STATUS_NOT_INITIALIZED,
            call(fortuna_shutdown, "{}").status
        );
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_version_one_native_database_when_initialized_then_accounts_migrate_to_the_shared_dispatcher()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let user_id = Uuid::new_v4();
        let account_id = Uuid::new_v4();
        let local_account_id = Uuid::new_v4();
        let now = "2026-09-09T12:34:56.1234567Z";
        let connection = Connection::open(&path).unwrap();
        connection
            .execute_batch(
                "PRAGMA foreign_keys = ON;
                 CREATE TABLE native_user_profile (
                     public_id TEXT PRIMARY KEY NOT NULL, display_name TEXT NOT NULL,
                     created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                 CREATE TABLE native_local_account (
                     public_id TEXT PRIMARY KEY NOT NULL, user_id TEXT NOT NULL UNIQUE,
                     name TEXT NOT NULL UNIQUE, secret_hash TEXT NOT NULL,
                     created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                 CREATE TABLE native_financial_account (
                     public_id TEXT PRIMARY KEY NOT NULL, user_id TEXT NOT NULL, name TEXT NOT NULL,
                     institution TEXT NULL, account_type INTEGER NOT NULL, currency_code TEXT NOT NULL,
                     opening_balance TEXT NOT NULL, is_deleted INTEGER NOT NULL,
                     created_at TEXT NOT NULL, updated_at TEXT NOT NULL);",
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_user_profile VALUES (?1, 'Local User', ?2, ?2)",
                params![user_id.to_string(), now],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_local_account VALUES (?1, ?2, 'Local User', ?3, ?4, ?4)",
                params![
                    local_account_id.to_string(),
                    user_id.to_string(),
                    hash_secret("migration-secret").unwrap(),
                    now
                ],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_financial_account VALUES (?1, ?2, 'Migrated', NULL, 1, 'BRL',
                 '123456789012345.6789', 0, ?3, ?3)",
                params![account_id.to_string(), user_id.to_string(), now],
            )
            .unwrap();
        drop(connection);

        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let authenticated = call(
            fortuna_api_local_accounts_authenticate,
            r#"{"name":"Local User","secret":"migration-secret"}"#,
        );
        let account = call(
            fortuna_api_accounts_get_by_id,
            &serde_json::json!({"token":token_from(&authenticated),"id":account_id}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, account.status, "{}", account.body);
        assert!(
            account
                .body
                .contains("\"openingBalance\":\"123456789012345.6789\"")
        );
        stop();
    }

    #[test]
    fn given_local_credentials_when_authenticating_and_reading_then_http_contract_and_decimal_are_preserved()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let (_, account_id) = seed(
            &path,
            "correct-horse-battery-staple",
            "123456789012345.6789",
        );

        let authentication = call(
            fortuna_api_local_accounts_authenticate,
            r#"{"name":"Local User","secret":"correct-horse-battery-staple"}"#,
        );
        assert_eq!(FORTUNA_STATUS_OK, authentication.status);
        let authentication_json: Value = serde_json::from_str(&authentication.body).unwrap();
        assert!(authentication.body.starts_with("{\"data\":"));
        let messages_index = authentication.body.find("\"messages\":").unwrap();
        let errors_index = authentication.body.find("\"errors\":").unwrap();
        let timestamp_index = authentication.body.find("\"timestamp\":").unwrap();
        let success_index = authentication.body.find("\"success\":").unwrap();
        assert!(messages_index < errors_index);
        assert!(errors_index < timestamp_index);
        assert!(timestamp_index < success_index);
        assert!(authentication.body.ends_with("Z\",\"success\":true}"));
        assert_eq!(Value::Bool(true), authentication_json["success"]);
        assert_eq!(AUTHENTICATED, authentication_json["messages"][0]);

        let account = call(
            fortuna_api_accounts_get_by_id,
            &serde_json::json!({
                "token": token_from(&authentication),
                "id": account_id,
                "includeDeleted": false
            })
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, account.status);
        assert!(
            account
                .body
                .contains("\"openingBalance\":\"123456789012345.6789\"")
        );
        let account_json: Value = serde_json::from_str(&account.body).unwrap();
        assert_eq!(account_id.to_string(), account_json["data"]["id"]);
        assert_eq!(
            "123456789012345.6789",
            account_json["data"]["openingBalance"].as_str().unwrap()
        );
        assert_eq!(
            "Accounts retrieved successfully.",
            account_json["messages"][0]
        );
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_version_two_native_audit_when_initialized_then_subject_is_rekeyed_opaquely() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let user_id = Uuid::new_v4();
        let entry_id = Uuid::new_v4();
        let now = "2026-09-09T12:34:56.1234567Z";
        let connection = Connection::open(&path).unwrap();
        connection
            .execute_batch(
                "PRAGMA foreign_keys = ON;
                 CREATE TABLE native_schema_migration (version INTEGER PRIMARY KEY NOT NULL);
                 INSERT INTO native_schema_migration(version) VALUES (1), (2);
                 CREATE TABLE native_user_profile (
                     public_id TEXT PRIMARY KEY NOT NULL, display_name TEXT NOT NULL,
                     display_currency TEXT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                 CREATE TABLE native_audit_entry (
                     public_id TEXT PRIMARY KEY NOT NULL, user_id TEXT NOT NULL,
                     entity_type TEXT NOT NULL, entity_id TEXT NOT NULL,
                     operation TEXT NOT NULL, outcome TEXT NOT NULL, occurred_at TEXT NOT NULL);",
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_user_profile VALUES (?1, 'Legacy User', 'BRL', ?2, ?2)",
                params![user_id.to_string(), now],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_audit_entry VALUES (?1, ?2, 'Account', ?3,
                 'CreateAccountCommand', 'Succeeded', ?4)",
                params![
                    entry_id.to_string(),
                    user_id.to_string(),
                    Uuid::new_v4().to_string(),
                    now
                ],
            )
            .unwrap();
        drop(connection);

        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let connection = Connection::open(&path).unwrap();
        let migrated: (String, String, i64) = connection
            .query_row(
                "SELECT subject.subject_reference, entry.subject_reference,
                        (SELECT count(*) FROM native_schema_migration WHERE version = 3)
                 FROM native_audit_subject AS subject
                 JOIN native_audit_entry AS entry
                   ON entry.subject_reference = subject.subject_reference
                 WHERE subject.user_id = ?1 AND entry.public_id = ?2",
                params![user_id.to_string(), entry_id.to_string()],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .unwrap();
        assert_eq!(migrated.0, migrated.1);
        assert_ne!(user_id.to_string(), migrated.0);
        assert_eq!(1, migrated.2);
        drop(connection);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_boundary_failures_when_called_then_every_status_has_json_and_no_allocation_leaks() {
        let _guard = test_guard();
        stop();
        let path = temp_database();

        let before_init = call(fortuna_api_local_accounts_authenticate, "{}");
        assert_eq!(FORTUNA_STATUS_NOT_INITIALIZED, before_init.status);
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST,
            call(fortuna_initialize, "not-json").status
        );
        let outstanding_before_null_call = OUTSTANDING_STRINGS.load(Ordering::SeqCst);
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST,
            fortuna_version(ptr::null(), ptr::null_mut())
        );
        assert_eq!(
            outstanding_before_null_call,
            OUTSTANDING_STRINGS.load(Ordering::SeqCst)
        );
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST,
            call(fortuna_api_local_accounts_authenticate, "not-json").status
        );
        assert_eq!(
            FORTUNA_STATUS_UNAUTHORIZED,
            call(
                fortuna_api_local_accounts_authenticate,
                r#"{"name":"unknown","secret":"wrong-secret"}"#,
            )
            .status
        );

        let (_, account_id) = seed(&path, "right-secret", "1.0000");
        assert_eq!(
            FORTUNA_STATUS_UNAUTHORIZED,
            call(
                fortuna_api_accounts_get_by_id,
                &serde_json::json!({"token":"invalid","id":account_id}).to_string(),
            )
            .status
        );
        let authenticated = call(
            fortuna_api_local_accounts_authenticate,
            r#"{"name":"Local User","secret":"right-secret"}"#,
        );
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            call(
                fortuna_api_accounts_get_by_id,
                &serde_json::json!({"token":token_from(&authenticated),"id":Uuid::new_v4()})
                    .to_string(),
            )
            .status
        );
        stop();

        let invalid_database =
            std::env::temp_dir().join(format!("fortuna-native-file-{}", Uuid::new_v4()));
        std::fs::write(&invalid_database, b"not sqlite").unwrap();
        assert_eq!(
            FORTUNA_STATUS_INTERNAL_ERROR,
            initialize(&invalid_database, true).status
        );
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_disabled_local_auth_when_authenticating_then_route_is_hidden() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, false).status);
        let response = call(
            fortuna_api_local_accounts_authenticate,
            r#"{"name":"Local User","secret":"never-retained"}"#,
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, response.status);
        assert!(response.body.contains(LOCAL_AUTH_DISABLED));
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_calls_from_multiple_threads_when_reading_version_then_allocations_remain_balanced() {
        let _guard = test_guard();
        stop();
        let calls = (0..16)
            .map(|_| std::thread::spawn(|| call(fortuna_version, "{}")))
            .collect::<Vec<_>>();
        for response in calls {
            assert_eq!(FORTUNA_STATUS_OK, response.join().unwrap().status);
        }
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_authenticated_session_when_accounts_are_read_concurrently_then_each_call_succeeds() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let (_, account_id) = seed(&path, "concurrent-secret", "42.1000");
        let authentication = call(
            fortuna_api_local_accounts_authenticate,
            r#"{"name":"Local User","secret":"concurrent-secret"}"#,
        );
        let token = token_from(&authentication);

        let calls = (0..8)
            .map(|_| {
                let token = token.clone();
                std::thread::spawn(move || {
                    call(
                        fortuna_api_accounts_get_by_id,
                        &serde_json::json!({"token":token,"id":account_id}).to_string(),
                    )
                })
            })
            .collect::<Vec<_>>();
        for response in calls {
            assert_eq!(FORTUNA_STATUS_OK, response.join().unwrap().status);
        }
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_checked_in_http_contract_when_discovering_capabilities_then_every_offline_route_is_listed()
     {
        let _guard = test_guard();
        stop();
        let response = call(fortuna_capabilities, "{}");
        assert_eq!(FORTUNA_STATUS_OK, response.status);
        let body: Value = serde_json::from_str(&response.body).unwrap();
        let operations = body["data"]["operations"].as_array().unwrap();
        let not_implemented = body["data"]["notImplemented"].as_array().unwrap();
        // Every eligible route is exported and implemented: none is reported as not implemented.
        assert_eq!(118, operations.len());
        assert!(not_implemented.is_empty());
        assert!(operations.iter().any(|operation| {
            operation["method"] == "POST"
                && operation["path"] == "/api/imports/pdf"
                && operation["longRunning"] == true
        }));
        assert!(operations.iter().any(|operation| {
            operation["method"] == "POST"
                && operation["path"] == "/api/transactions/{id}/reconcile"
                && operation["symbol"] == "fortuna_api_transactions_by_id_reconcile_post"
        }));
        assert!(operations.iter().any(|operation| {
            operation["method"] == "GET" && operation["path"] == "/api/recurring-transactions"
        }));
        assert!(operations.iter().any(|operation| {
            operation["method"] == "GET"
                && operation["path"] == "/api/transactions/{id}/attachments"
        }));
        assert!(!operations.iter().any(|operation| {
            operation["path"].as_str().is_some_and(|path| {
                path.starts_with("/api/auth")
                    || path.starts_with("/api/connections")
                    || path.starts_with("/api/me/consents")
                    || path.starts_with("/api/sync")
            })
        }));
        // The replica exports are core-only: no operation's path is theirs.
        assert!(!operations.iter().any(|operation| {
            operation["path"]
                .as_str()
                .is_some_and(|path| path.starts_with("/api/replica"))
        }));
        assert!(operations.iter().any(|operation| {
            operation["method"] == "POST" && operation["path"] == "/api/me/erasure"
        }));
        assert!(operations.iter().any(|operation| {
            operation["method"] == "POST" && operation["path"] == "/api/me/data-export"
        }));
        assert!(operations.iter().any(|operation| {
            operation["method"] == "POST"
                && operation["path"] == "/api/me/data-import"
                && operation["symbol"] == "fortuna_api_me_data_import_post"
                && operation["longRunning"] == true
        }));
        assert!(operations.iter().any(|operation| {
            operation["method"] == "GET"
                && operation["path"] == "/api/me/data-import/{jobId}"
                && operation["symbol"] == "fortuna_api_me_data_import_by_job_id_get"
                && operation["longRunning"] == false
        }));
        assert!(!operations.iter().any(|operation| {
            operation["method"] == "DELETE" && operation["path"] == "/api/users/{id}"
        }));
        let unavailable = body["data"]["unavailable"].as_array().unwrap();
        assert_eq!(8, unavailable.len());
        assert!(unavailable.iter().any(|entry| {
            entry["routes"] == "/api/sync/**"
                && entry["reason"]
                    .as_str()
                    .is_some_and(|reason| reason.contains("sync with the server"))
        }));
        assert!(unavailable.iter().any(|entry| {
            entry["routes"] == "/api/me/consents/**"
                && entry["reason"]
                    .as_str()
                    .is_some_and(|reason| reason.contains("hosted integrations"))
        }));
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_every_generated_route_when_called_before_initialization_then_each_symbol_is_safe() {
        let _guard = test_guard();
        stop();
        assert_eq!(
            118,
            NATIVE_OPERATION_FUNCTIONS.len() + NOT_IMPLEMENTED_OPERATION_FUNCTIONS.len()
        );
        for (functions, status) in [
            (NATIVE_OPERATION_FUNCTIONS, FORTUNA_STATUS_NOT_INITIALIZED),
            (
                NOT_IMPLEMENTED_OPERATION_FUNCTIONS,
                FORTUNA_STATUS_NOT_IMPLEMENTED,
            ),
        ] {
            for function in functions {
                let response = call(*function, "{}");
                assert_eq!(status, response.status, "{}", response.body);
                assert_eq!(
                    Value::Bool(false),
                    serde_json::from_str::<Value>(&response.body).unwrap()["success"]
                );
            }
        }
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    /// `dispatch_symbol`, the web core's way in: `cargo test dispatch_symbol` runs these.
    mod dispatch_symbol {
        use super::*;

        /// The C exports written by hand in this file; every other export is generated per route.
        const HAND_WRITTEN_EXPORTS: [&str; 24] = [
            "fortuna_capabilities",
            "fortuna_initialize",
            "fortuna_shutdown",
            "fortuna_version",
            "fortuna_health",
            "fortuna_api_local_accounts_authenticate",
            "fortuna_api_accounts_get_by_id",
            "fortuna_replica_state",
            "fortuna_replica_start",
            "fortuna_replica_open",
            "fortuna_replica_outbox",
            "fortuna_replica_changes",
            "fortuna_replica_records",
            "fortuna_replica_settle",
            "fortuna_replica_refuse",
            "fortuna_replica_conflicts",
            "fortuna_replica_discard",
            "fortuna_replica_conflict_refused",
            "fortuna_replica_attachments_missing",
            "fortuna_replica_attachment_content",
            "fortuna_replica_end",
            "fortuna_replica_forget",
            "fortuna_replica_conflict_settle",
            "fortuna_replica_vacancy",
        ];

        /// Asserts that `symbol` reached an export: the answer is the core's own JSON envelope,
        /// and not the 404 of an unknown symbol (no export answers 404 before initialization).
        fn assert_dispatched(symbol: &str) {
            let (status, body) = dispatch_symbol(symbol, "{}");
            assert_ne!(FORTUNA_STATUS_NOT_FOUND, status, "{symbol}: {body}");
            let envelope: Value = serde_json::from_str(&body).unwrap_or_else(|error| {
                panic!("{symbol} answered something that is not JSON ({error}): {body}")
            });
            assert!(envelope["success"].is_boolean(), "{symbol}: {body}");
        }

        #[test]
        fn given_every_exported_symbol_when_dispatched_then_it_reaches_its_operation() {
            let _guard = test_guard();
            stop();
            let symbols: Vec<&str> = NATIVE_OPERATIONS
                .iter()
                .map(|operation| operation.symbol)
                .chain(
                    NOT_IMPLEMENTED_OPERATIONS
                        .iter()
                        .map(|not_implemented| not_implemented.operation.symbol),
                )
                .chain(HAND_WRITTEN_EXPORTS)
                .collect();
            assert_eq!(118 + HAND_WRITTEN_EXPORTS.len(), symbols.len());
            for symbol in symbols {
                assert_dispatched(symbol);
            }
            // `fortuna_initialize` was dispatched with an empty configuration: refused, not started.
            assert!(current_core().is_none());
            assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
        }

        #[test]
        fn given_every_export_in_the_c_header_when_dispatched_then_none_is_unknown() {
            let _guard = test_guard();
            stop();
            let header = include_str!("../include/fortuna_core.h");
            let symbols: Vec<&str> = header
                .lines()
                .filter_map(|line| line.strip_prefix("int "))
                .filter_map(|line| {
                    line.split_once("(const char *request_json, char **response_json);")
                        .map(|(symbol, _)| symbol)
                })
                .collect();
            assert_eq!(118 + HAND_WRITTEN_EXPORTS.len(), symbols.len());
            for symbol in symbols {
                assert_dispatched(symbol);
            }
            assert!(current_core().is_none());
            assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
        }

        #[test]
        fn given_an_unknown_symbol_when_dispatched_then_it_is_a_404_unknown_symbol() {
            let _guard = test_guard();
            // `fortuna_string_free` is exported, but it is not a request: it is never dispatched.
            for symbol in ["fortuna_api_nothing_get", "fortuna_string_free", ""] {
                let (status, body) = dispatch_symbol(symbol, "{}");
                assert_eq!(FORTUNA_STATUS_NOT_FOUND, status, "{symbol:?}: {body}");
                let envelope: Value = serde_json::from_str(&body).unwrap();
                assert_eq!(Value::Bool(false), envelope["success"]);
                assert_eq!(Value::Null, envelope["data"]);
                let error = envelope["errors"][0].as_str().unwrap();
                assert!(error.starts_with("UNKNOWN_SYMBOL: "), "{error}");
                assert!(error.contains(&format!("'{symbol}'")), "{error}");
            }
            assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
        }

        /// The smoke test's panic (feature `smoke-panic`) is never in a build without that feature.
        #[cfg(not(feature = "smoke-panic"))]
        #[test]
        fn given_a_build_without_smoke_panic_when_fortuna_smoke_panic_is_dispatched_then_it_is_unknown()
         {
            let _guard = test_guard();
            let (status, body) = dispatch_symbol("fortuna_smoke_panic", "{}");
            assert_eq!(FORTUNA_STATUS_NOT_FOUND, status, "{body}");
            assert!(body.contains("UNKNOWN_SYMBOL: "), "{body}");
            assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
        }

        #[test]
        fn given_a_request_with_a_nul_byte_when_dispatched_then_it_is_a_400_invalid_json() {
            let _guard = test_guard();
            let (status, body) = dispatch_symbol("fortuna_version", "{}\0");
            assert_eq!(FORTUNA_STATUS_BAD_REQUEST, status, "{body}");
            let envelope: Value = serde_json::from_str(&body).unwrap();
            assert_eq!(Value::Bool(false), envelope["success"]);
            assert_eq!(
                Value::String(INVALID_JSON.to_owned()),
                envelope["errors"][0]
            );
            assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
        }
    }

    #[test]
    fn given_confirmed_local_owner_when_erased_then_identity_data_and_mapping_are_gone_but_audit_remains()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = call(
            fortuna_api_accounts_post,
            &serde_json::json!({
                "token": token,
                "body": {
                    "name": "Erased account",
                    "accountType": 1,
                    "currencyCode": "BRL",
                    "openingBalance": 1
                }
            })
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, account.status, "{}", account.body);
        let user_id: String = Connection::open(&path)
            .unwrap()
            .query_row("SELECT user_id FROM native_local_account", [], |row| {
                row.get(0)
            })
            .unwrap();

        let invalid = call(
            fortuna_api_me_erasure_post,
            &serde_json::json!({"token": token, "body": {"confirmation": "erase"}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, invalid.status);

        let erased = call(
            fortuna_api_me_erasure_post,
            &serde_json::json!({"token": token, "body": {"confirmation": "ERASE"}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, erased.status, "{}", erased.body);
        let body: Value = serde_json::from_str(&erased.body).unwrap();
        assert_eq!(Value::Bool(true), body["data"]["irreversible"]);
        assert_eq!(1, body["data"]["erased"]["profiles"]);
        assert_eq!(1, body["data"]["erased"]["credentials"]);
        assert_eq!(10, body["data"]["erased"]["recoveryCodes"]);
        assert_eq!(1, body["data"]["erased"]["financialRecords"]);

        let connection = Connection::open(&path).unwrap();
        for table in [
            "native_user_profile",
            "native_local_account",
            "native_local_recovery_code",
            "native_offline_record",
            "native_audit_subject",
        ] {
            let count: i64 = connection
                .query_row(&format!("SELECT count(*) FROM {table}"), [], |row| {
                    row.get(0)
                })
                .unwrap();
            assert_eq!(0, count, "{table}");
        }
        let retained: (i64, String, i64) = connection
            .query_row(
                "SELECT count(*), min(subject_reference),
                        count(DISTINCT subject_reference)
                 FROM native_audit_entry",
                [],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .unwrap();
        assert_eq!(2, retained.0);
        assert_eq!(1, retained.2);
        assert_ne!(user_id, retained.1);
        drop(connection);

        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            call(
                fortuna_api_me_erasure_post,
                &serde_json::json!({"token": token, "body": {"confirmation": "ERASE"}}).to_string(),
            )
            .status
        );
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_local_recovery_code_when_recovering_and_regenerating_then_one_time_credentials_match_http_behavior()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let created = call(
            fortuna_api_local_accounts_post,
            r#"{"displayName":"Local User","secret":"initial-secret","storageMode":1}"#,
        );
        let created_json: Value = serde_json::from_str(&created.body).unwrap();
        let code = created_json["data"]["recoveryCodes"][0]
            .as_str()
            .unwrap()
            .to_owned();

        let recovered = call(
            fortuna_api_local_accounts_recover_post,
            &serde_json::json!({
                "name":"Local User","recoveryCode":code,"newSecret":"recovered-secret"
            })
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, recovered.status, "{}", recovered.body);
        assert_eq!(
            9,
            serde_json::from_str::<Value>(&recovered.body).unwrap()["data"]["remainingRecoveryCodes"]
        );
        assert_eq!(
            FORTUNA_STATUS_UNAUTHORIZED,
            call(
                fortuna_api_local_accounts_authenticate_post,
                r#"{"name":"Local User","secret":"initial-secret"}"#,
            )
            .status
        );
        let authenticated = call(
            fortuna_api_local_accounts_authenticate_post,
            r#"{"name":"Local User","secret":"recovered-secret"}"#,
        );
        assert_eq!(FORTUNA_STATUS_OK, authenticated.status);
        let regenerated = call(
            fortuna_api_local_accounts_recovery_codes_regenerate_post,
            &serde_json::json!({
                "token":token_from(&authenticated),"body":{"secret":"recovered-secret"}
            })
            .to_string(),
        );
        assert_eq!(
            FORTUNA_STATUS_OK, regenerated.status,
            "{}",
            regenerated.body
        );
        assert_eq!(
            10,
            serde_json::from_str::<Value>(&regenerated.body).unwrap()["data"]["recoveryCodes"]
                .as_array()
                .unwrap()
                .len()
        );
        assert_eq!(
            FORTUNA_STATUS_UNAUTHORIZED,
            call(
                fortuna_api_local_accounts_recover_post,
                &serde_json::json!({
                    "name":"Local User","recoveryCode":code,"newSecret":"another-secret"
                })
                .to_string(),
            )
            .status
        );
        stop();
    }

    #[test]
    fn given_local_account_when_using_identity_reference_and_exact_money_then_http_wire_contract_is_preserved()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);

        let profile = call(
            fortuna_api_me_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, profile.status);
        let profile_json: Value = serde_json::from_str(&profile.body).unwrap();
        assert_eq!("Local User", profile_json["data"]["displayName"]);

        let currencies = call(
            fortuna_api_currencies_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, currencies.status);
        let currencies_json: Value = serde_json::from_str(&currencies.body).unwrap();
        assert!(
            currencies_json["data"]["currencies"]
                .as_array()
                .unwrap()
                .len()
                >= 170
        );
        assert_eq!("AED", currencies_json["data"]["currencies"][0]["code"]);

        let rate = call(
            fortuna_api_exchange_rates_post,
            &format!(
                r#"{{"token":"{token}","body":{{"baseCurrencyCode":"USD","quoteCurrencyCode":"BRL","rate":1.0001,"rateDate":"2026-09-08"}}}}"#
            ),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, rate.status, "{}", rate.body);
        assert!(rate.body.contains("\"rate\":\"1.0001\""));

        let converted = call(
            fortuna_api_exchange_rates_convert_post,
            &format!(
                r#"{{"token":"{token}","body":{{"amounts":[{{"amount":123456789012345.6789,"currencyCode":"USD"}}],"displayCurrencyCode":"BRL","figureDate":"2026-09-09"}}}}"#
            ),
        );
        assert_eq!(FORTUNA_STATUS_OK, converted.status, "{}", converted.body);
        assert!(converted.body.contains("123469134691246.91"));
        stop();
    }

    #[test]
    fn given_owned_records_when_using_each_offline_area_then_crud_lifecycle_jobs_and_reports_are_available()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);

        let account = call(
            fortuna_api_accounts_post,
            &format!(
                r#"{{"token":"{token}","body":{{"name":"Wallet","institution":null,"accountType":1,"currencyCode":"BRL","openingBalance":123456789012345.6789}}}}"#
            ),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, account.status, "{}", account.body);
        assert!(account.body.contains("123456789012345.6789"));
        let account_id = serde_json::from_str::<Value>(&account.body).unwrap()["data"]["id"]
            .as_str()
            .unwrap()
            .to_owned();

        let category_id = test_category(&token);
        let transaction = call(
            fortuna_api_transactions_post,
            &serde_json::json!({
                "token": token,
                "body": {"financialAccountId":account_id,"direction":2,"amount":19.90,
                    "description":"Offline purchase","occurredOn":"2026-09-09",
                    "categoryId":category_id}
            })
            .to_string(),
        );
        assert_eq!(
            FORTUNA_STATUS_CREATED, transaction.status,
            "{}",
            transaction.body
        );
        let transaction_id =
            serde_json::from_str::<Value>(&transaction.body).unwrap()["data"]["id"]
                .as_str()
                .unwrap()
                .to_owned();

        let category = call(
            fortuna_api_categories_post,
            &serde_json::json!({"token":token,"body":{"name":"Food","color":"#112233"}})
                .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, category.status);

        let attachment = call(
            fortuna_api_transactions_by_id_attachments_post,
            &serde_json::json!({
                "token":token,"route":{"id":transaction_id},
                "body":{"fileName":"receipt.pdf","contentType":"application/pdf","content":"JVBERi0xLjQ="}
            })
            .to_string(),
        );
        assert_eq!(
            FORTUNA_STATUS_CREATED, attachment.status,
            "{}",
            attachment.body
        );

        let deleted = call(
            fortuna_api_accounts_by_id_delete,
            &serde_json::json!({"token":token,"route":{"id":account_id}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, deleted.status);
        let restored = call(
            fortuna_api_accounts_by_id_restore_post,
            &serde_json::json!({"token":token,"route":{"id":account_id}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, restored.status);

        let audit = call(
            fortuna_api_audit_entries_get,
            &serde_json::json!({"token":token}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, audit.status);
        assert!(
            serde_json::from_str::<Value>(&audit.body).unwrap()["data"]
                .as_array()
                .unwrap()
                .len()
                >= 5
        );

        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_native_owner_data_when_personal_archive_completes_then_zip_is_complete_exact_and_secret_free()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);

        let account = call(
            fortuna_api_accounts_post,
            &format!(
                r#"{{"token":"{token}","body":{{"name":"Exact account","institution":"Native bank","accountType":1,"currencyCode":"BRL","openingBalance":123456789012345.6789}}}}"#
            ),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, account.status, "{}", account.body);
        let account_id = serde_json::from_str::<Value>(&account.body).unwrap()["data"]["id"]
            .as_str()
            .unwrap()
            .to_owned();
        let category_id = test_category(&token);
        let transaction = call(
            fortuna_api_transactions_post,
            &serde_json::json!({
                "token": token,
                "body": {"financialAccountId":account_id,"direction":2,"amount":0.0001,
                    "description":"Portable","occurredOn":"2026-09-10",
                    "categoryId":category_id}
            })
            .to_string(),
        );
        let transaction_id =
            serde_json::from_str::<Value>(&transaction.body).unwrap()["data"]["id"]
                .as_str()
                .unwrap()
                .to_owned();
        let attachment = call(
            fortuna_api_transactions_by_id_attachments_post,
            &serde_json::json!({
                "token":token,"route":{"id":transaction_id},
                "body":{"fileName":"receipt.pdf","contentType":"application/pdf",
                    "content":STANDARD.encode("%PDF-native attachment")}
            })
            .to_string(),
        );
        assert_eq!(
            FORTUNA_STATUS_CREATED, attachment.status,
            "{}",
            attachment.body
        );

        let connection = Connection::open(&path).unwrap();
        let user_id: String = connection
            .query_row(
                "SELECT public_id FROM native_user_profile LIMIT 1",
                [],
                |row| row.get(0),
            )
            .unwrap();
        let imported_id = Uuid::new_v4();
        let import_job_id = Uuid::new_v4();
        // The import job the record came from: an archive names only records it holds.
        connection
            .execute(
                "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                     request_json, created_at, updated_at)
                 VALUES (?1, ?2, '/api/imports/excel', 3, 100, '{}', ?3, ?3)",
                params![import_job_id.to_string(), user_id, "2026-09-10T01:00:00Z"],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_offline_record(
                 public_id, user_id, resource, body_json, is_deleted, created_at, updated_at)
             VALUES (?1, ?2, 'imported-records', ?3, 0, ?4, ?4)",
                params![
                    imported_id.to_string(),
                    user_id,
                    serde_json::json!({
                        "id": imported_id,
                        "number": 1,
                        "importJobId": import_job_id,
                        "rawPayload": serde_json::json!({"access_token":"NATIVE-ACCESS-TOKEN",
                            "nested":{"password":"NATIVE-PASSWORD"}}).to_string(),
                        "externalId": "row-1",
                        "outcome": 1,
                        "rejectionReason": null,
                        "amount": 0.0001,
                        "occurredOn": "2026-09-10",
                        "isDeleted": false,
                        "createdAt": "2026-09-10T01:00:00Z",
                        "updatedAt": "2026-09-10T01:00:00Z"
                    })
                    .to_string(),
                    "2026-09-10T01:00:00Z"
                ],
            )
            .unwrap();
        drop(connection);

        let queued = call(
            fortuna_api_me_data_export_post,
            &serde_json::json!({"token":token}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_ACCEPTED, queued.status, "{}", queued.body);
        let job_id = serde_json::from_str::<Value>(&queued.body).unwrap()["data"]["jobId"]
            .as_str()
            .unwrap()
            .to_owned();

        let completed = (0..200)
            .find_map(|_| {
                let response = call(
                    fortuna_api_me_data_export_by_job_id_get,
                    &serde_json::json!({"token":token,"route":{"jobId":job_id}}).to_string(),
                );
                let body = serde_json::from_str::<Value>(&response.body).unwrap();
                if body["data"]["status"] == 3 {
                    Some(body)
                } else {
                    std::thread::sleep(std::time::Duration::from_millis(10));
                    None
                }
            })
            .expect("personal archive did not complete");
        let content = STANDARD
            .decode(completed["data"]["contentBase64"].as_str().unwrap())
            .unwrap();
        let mut zip = ZipArchive::new(Cursor::new(content)).unwrap();
        let mut read_json = |name: &str| {
            let mut text = String::new();
            zip.by_name(name)
                .unwrap()
                .read_to_string(&mut text)
                .unwrap();
            (serde_json::from_str::<Value>(&text).unwrap(), text)
        };
        let (manifest, _) = read_json("manifest.json");
        assert_eq!(serde_json::json!([]), manifest["missingAttachments"]);
        let (_, profile_schema) = read_json("schemas/profile.schema.json");
        assert!(profile_schema.contains("Fortuna UserProfile portability records"));
        let (profile, _) = read_json("data/profile.json");
        assert_eq!("Local User", profile["records"][0]["displayName"]);
        assert_eq!(Value::Null, profile["records"][0]["email"]);
        let (accounts, accounts_text) = read_json("data/financial-accounts.json");
        assert!(accounts_text.contains(r#""openingBalance": "123456789012345.6789""#));
        let account = &accounts["records"][0];
        assert_eq!(account_id, account["publicId"]);
        assert_eq!("Checking", account["accountType"]);
        assert_eq!("EXACT ACCOUNT", account["normalizedName"]);
        assert_eq!(profile["records"][0]["publicId"], account["userId"]);
        assert!(account.get("id").is_none());
        let (transactions, _) = read_json("data/transactions.json");
        let transaction = &transactions["records"][0];
        assert_eq!(transaction_id, transaction["publicId"]);
        assert_eq!("0.0001", transaction["amount"]);
        assert_eq!("BRL", transaction["currencyCode"]);
        assert_eq!("Earning", transaction["direction"]);
        assert_eq!(serde_json::json!([]), transaction["tagsIds"]);
        let (imported, imported_text) = read_json("data/imported-records.json");
        assert!(!imported_text.contains("NATIVE-ACCESS-TOKEN"));
        assert!(!imported_text.contains("NATIVE-PASSWORD"));
        assert!(imported_text.contains("[redacted]"));
        assert_eq!(1, imported["records"][0]["id"]);
        let (local_account, local_account_text) = read_json("data/local-account.json");
        assert_eq!("Local User", local_account["records"][0]["name"]);
        assert!(!local_account_text.contains("argon2"));
        assert!(!local_account_text.to_lowercase().contains("secret"));
        let (attachments, _) = read_json("data/attachments.json");
        let attachment_path = attachments["records"][0]["archivePath"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_eq!(
            format!(
                "attachments/{}/receipt.pdf",
                attachments["records"][0]["publicId"]
                    .as_str()
                    .unwrap()
                    .replace('-', "")
            ),
            attachment_path
        );
        assert_eq!(
            serde_json::json!([attachment_path]),
            manifest["attachments"]
        );
        let mut attachment_bytes = Vec::new();
        zip.by_name(&attachment_path)
            .unwrap()
            .read_to_end(&mut attachment_bytes)
            .unwrap();
        assert_eq!(b"%PDF-native attachment", attachment_bytes.as_slice());
        let mut everything = String::new();
        for index in 0..zip.len() {
            let mut entry = zip.by_index(index).unwrap();
            let mut bytes = Vec::new();
            entry.read_to_end(&mut bytes).unwrap();
            everything.push_str(&String::from_utf8_lossy(&bytes));
        }
        assert!(!everything.contains("correct-horse-battery-staple"));
        assert!(!everything.contains("$argon2"));
        assert!(!everything.contains(&token));

        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_foreign_record_when_requested_through_native_route_then_it_is_indistinguishable_from_missing()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let foreign_user = Uuid::new_v4();
        let foreign_account = Uuid::new_v4();
        let now = "2026-09-09T12:34:56.1234567Z";
        let connection = Connection::open(&path).unwrap();
        connection
            .execute(
                "INSERT INTO native_user_profile(public_id, display_name, display_currency, created_at, updated_at)
                 VALUES (?1, 'Foreign User', 'BRL', ?2, ?2)",
                params![foreign_user.to_string(), now],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_offline_record(user_id, resource, public_id, body_json, is_deleted, created_at, updated_at)
                 VALUES (?1, 'accounts', ?2, ?3, 0, ?4, ?4)",
                params![
                    foreign_user.to_string(),
                    foreign_account.to_string(),
                    serde_json::json!({"id":foreign_account,"name":"Hidden","isDeleted":false}).to_string(),
                    now
                ],
            )
            .unwrap();

        let foreign = call(
            fortuna_api_accounts_by_id_get,
            &serde_json::json!({"token":token,"route":{"id":foreign_account}}).to_string(),
        );
        let missing = call(
            fortuna_api_accounts_by_id_get,
            &serde_json::json!({"token":token,"route":{"id":Uuid::new_v4()}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, foreign.status);
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, missing.status);
        let foreign_json: Value = serde_json::from_str(&foreign.body).unwrap();
        let missing_json: Value = serde_json::from_str(&missing.body).unwrap();
        assert_eq!(foreign_json["errors"], missing_json["errors"]);
        assert_eq!(foreign_json["messages"], missing_json["messages"]);
        assert_eq!(foreign_json["success"], missing_json["success"]);
        stop();
    }

    #[test]
    fn given_each_offline_area_when_authentication_is_invalid_then_the_http_failure_contract_is_shared()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let calls: [extern "C" fn(*const c_char, *mut *mut c_char) -> c_int; 8] = [
            fortuna_api_me_get,
            fortuna_api_currencies_get,
            fortuna_api_accounts_get,
            fortuna_api_transactions_get,
            fortuna_api_categories_get,
            fortuna_api_audit_entries_get,
            fortuna_api_import_jobs_get,
            fortuna_api_budgets_get,
        ];
        for function in calls {
            let response = call(function, r#"{"token":"invalid"}"#);
            assert_eq!(
                FORTUNA_STATUS_UNAUTHORIZED, response.status,
                "{}",
                response.body
            );
            let body: Value = serde_json::from_str(&response.body).unwrap();
            assert_eq!(Value::Bool(false), body["success"]);
            assert_eq!(
                "The local authentication token is invalid or expired.",
                body["errors"][0]
            );
        }
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_token_lifetime_outside_bounds_when_initializing_then_request_is_rejected() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        for lifetime in [0, -1, MAXIMUM_TOKEN_LIFETIME_SECONDS + 1, i64::MAX] {
            let response = call(
                fortuna_initialize,
                &serde_json::json!({
                    "databasePath": path,
                    "tokenLifetimeSeconds": lifetime
                })
                .to_string(),
            );
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, response.status,
                "{lifetime}: {}",
                response.body
            );
            assert!(current_core().is_none());
        }

        let accepted = call(
            fortuna_initialize,
            &serde_json::json!({
                "databasePath": path,
                "tokenLifetimeSeconds": MAXIMUM_TOKEN_LIFETIME_SECONDS
            })
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, accepted.status, "{}", accepted.body);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_unrepresentable_lifetime_when_computing_session_expiry_then_none_is_returned() {
        let now = Utc::now();

        assert_eq!(None, session_expiry(now, i64::MAX));
        assert_eq!(None, session_expiry(DateTime::<Utc>::MAX_UTC, 1));
        assert_eq!(Some(now + Duration::seconds(60)), session_expiry(now, 60));
    }

    #[test]
    fn given_session_cannot_be_issued_when_recovering_then_recovery_code_is_not_consumed() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let created = call(
            fortuna_api_local_accounts_post,
            r#"{"displayName":"Local User","secret":"initial-secret","storageMode":1}"#,
        );
        let code = serde_json::from_str::<Value>(&created.body).unwrap()["data"]["recoveryCodes"]
            [0]
        .as_str()
        .unwrap()
        .to_owned();
        let recover = serde_json::json!({
            "name":"Local User","recoveryCode":code,"newSecret":"recovered-secret"
        })
        .to_string();

        // Swap in a core whose lifetime cannot be added to "now"; initialization refuses such a
        // value, so this simulates any failure between validating and issuing the session.
        let original = current_core().unwrap();
        let broken = Arc::new(Core {
            store: original.store.clone(),
            local_auth_enabled: true,
            token_lifetime_seconds: i64::MAX,
            sessions: Mutex::new(HashMap::new()),
            workers: Workers::default(),
        });
        *core_slot().lock().unwrap() = Some(broken);
        let failed = call(fortuna_api_local_accounts_recover_post, &recover);
        assert_eq!(
            FORTUNA_STATUS_INTERNAL_ERROR, failed.status,
            "{}",
            failed.body
        );

        *core_slot().lock().unwrap() = Some(original);
        assert_eq!(
            FORTUNA_STATUS_UNAUTHORIZED,
            call(
                fortuna_api_local_accounts_authenticate_post,
                r#"{"name":"Local User","secret":"recovered-secret"}"#,
            )
            .status
        );
        let recovered = call(fortuna_api_local_accounts_recover_post, &recover);
        assert_eq!(FORTUNA_STATUS_OK, recovered.status, "{}", recovered.body);
        assert_eq!(
            9,
            serde_json::from_str::<Value>(&recovered.body).unwrap()["data"]["remainingRecoveryCodes"]
        );
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_paginated_route_when_page_is_requested_then_only_that_page_is_returned() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        for name in ["First", "Second", "Third"] {
            let account = call(
                fortuna_api_accounts_post,
                &serde_json::json!({
                    "token": token,
                    "body": {"name":name,"institution":null,"accountType":1,"currencyCode":"BRL","openingBalance":0}
                })
                .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, account.status, "{}", account.body);
        }
        let audit = |query: Value| {
            let response = call(
                fortuna_api_audit_entries_get,
                &serde_json::json!({"token": token, "query": query}).to_string(),
            );
            let body: Value = serde_json::from_str(&response.body).unwrap();
            (response.status, body)
        };

        let (status, everything) = audit(serde_json::json!({}));
        assert_eq!(FORTUNA_STATUS_OK, status);
        let total = everything["totalItems"].as_u64().unwrap();
        assert!(total >= 3);
        assert_eq!(100, everything["pageSize"]);
        assert_eq!(1, everything["pageNumber"]);

        let (status, second) = audit(serde_json::json!({"PageNumber": 2, "PageSize": 2}));
        assert_eq!(FORTUNA_STATUS_OK, status);
        assert_eq!(
            everything["data"].as_array().unwrap()[2..4.min(total as usize)],
            second["data"].as_array().unwrap()[..]
        );
        assert_eq!(total, second["totalItems"].as_u64().unwrap());
        assert_eq!(total.div_ceil(2), second["totalPages"].as_u64().unwrap());

        let (status, from_strings) = audit(serde_json::json!({"PageNumber": "2", "PageSize": "2"}));
        assert_eq!(FORTUNA_STATUS_OK, status);
        assert_eq!(second["data"], from_strings["data"]);

        let (status, past_end) = audit(serde_json::json!({"PageNumber": 1000, "PageSize": 2}));
        assert_eq!(FORTUNA_STATUS_OK, status);
        assert_eq!(0, past_end["data"].as_array().unwrap().len());

        let (status, clamped) = audit(serde_json::json!({"PageSize": 1000}));
        assert_eq!(FORTUNA_STATUS_OK, status);
        assert_eq!(100, clamped["pageSize"]);

        for (query, error) in [
            (
                serde_json::json!({"PageNumber": 0}),
                "PageNumber must be at least 1.",
            ),
            (
                serde_json::json!({"PageNumber": -1}),
                "PageNumber must be at least 1.",
            ),
            (
                serde_json::json!({"PageNumber": "x"}),
                "PageNumber must be at least 1.",
            ),
            (
                serde_json::json!({"PageSize": 0}),
                "PageSize must be at least 1.",
            ),
            (
                serde_json::json!({"PageSize": 1.5}),
                "PageSize must be at least 1.",
            ),
        ] {
            let (status, body) = audit(query.clone());
            assert_eq!(FORTUNA_STATUS_BAD_REQUEST, status, "{query}");
            assert_eq!(error, body["errors"][0], "{query}");
        }
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_transaction_list_when_page_is_requested_then_items_are_paged() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = call(
            fortuna_api_accounts_post,
            &serde_json::json!({
                "token": token,
                "body": {"name":"Wallet","institution":null,"accountType":1,"currencyCode":"BRL","openingBalance":0}
            })
            .to_string(),
        );
        let account_id = serde_json::from_str::<Value>(&account.body).unwrap()["data"]["id"]
            .as_str()
            .unwrap()
            .to_owned();
        let category_id = test_category(&token);
        for amount in [1, 2, 3] {
            let transaction = call(
                fortuna_api_transactions_post,
                &serde_json::json!({
                    "token": token,
                    "body": {"financialAccountId":account_id,"direction":2,"amount":amount,
                        "description":"Offline purchase","occurredOn":"2026-09-09",
                        "categoryId":category_id}
                })
                .to_string(),
            );
            assert_eq!(
                FORTUNA_STATUS_CREATED, transaction.status,
                "{}",
                transaction.body
            );
        }

        let page = call(
            fortuna_api_transactions_get,
            &serde_json::json!({"token": token, "query": {"PageNumber": 2, "PageSize": 2}})
                .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, page.status, "{}", page.body);
        let body: Value = serde_json::from_str(&page.body).unwrap();
        assert_eq!(1, body["data"]["items"].as_array().unwrap().len());
        assert_eq!(2, body["data"]["pageNumber"]);
        assert_eq!(2, body["data"]["pageSize"]);
        assert_eq!(3, body["data"]["totalItems"]);
        assert_eq!(2, body["data"]["totalPages"]);

        let invalid = call(
            fortuna_api_transactions_get,
            &serde_json::json!({"token": token, "query": {"PageNumber": 0}}).to_string(),
        );
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, invalid.status,
            "{}",
            invalid.body
        );
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_live_and_deleted_records_when_listed_deleted_only_then_only_the_deleted_are_returned()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let live = create_account(&token, "0");
        let deleted = create_account(&token, "0");
        let route = serde_json::json!({"token": token, "route": {"id": deleted}}).to_string();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_delete, &route).status
        );
        let category_id = test_category(&token);
        let record = |description: &str| {
            create_owned(
                fortuna_api_transactions_post,
                &token,
                serde_json::json!({"financialAccountId": live, "direction": 2, "amount": 1,
                    "description": description, "occurredOn": "2026-09-09",
                    "categoryId": category_id}),
            )
        };
        record("Kept");
        let removed = record("Removed");
        let route = serde_json::json!({"token": token, "route": {"id": removed}}).to_string();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_transactions_by_id_delete, &route).status
        );

        let accounts = call(
            fortuna_api_accounts_get,
            &serde_json::json!({"token": token, "query": {"DeletedOnly": true}}).to_string(),
        );
        let transactions = call(
            fortuna_api_transactions_get,
            &serde_json::json!({"token": token, "query": {"deletedOnly": true}}).to_string(),
        );

        assert_eq!(FORTUNA_STATUS_OK, accounts.status, "{}", accounts.body);
        let listed = body_of(&accounts)["data"].as_array().unwrap().clone();
        assert_eq!(1, listed.len(), "{}", accounts.body);
        assert_eq!(deleted, listed[0]["id"]);
        assert_ne!(live, listed[0]["id"]);
        assert_eq!(true, listed[0]["isDeleted"]);
        assert_eq!(
            FORTUNA_STATUS_OK, transactions.status,
            "{}",
            transactions.body
        );
        let page = body_of(&transactions)["data"].clone();
        assert_eq!(1, page["totalItems"], "{}", transactions.body);
        assert_eq!(removed, page["items"][0]["id"]);
        assert_eq!(true, page["items"][0]["isDeleted"]);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    fn body_of(response: &Response) -> Value {
        serde_json::from_str(&response.body).unwrap()
    }

    fn create_account(token: &str, opening_balance: &str) -> String {
        let account = call(
            fortuna_api_accounts_post,
            &format!(
                r#"{{"token":"{token}","body":{{"name":"Wallet","accountType":1,"currencyCode":"BRL","openingBalance":{opening_balance}}}}}"#
            ),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, account.status, "{}", account.body);
        body_of(&account)["data"]["id"].as_str().unwrap().to_owned()
    }

    #[test]
    fn given_disabled_local_auth_when_recovering_or_regenerating_then_routes_are_hidden() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let created = call(
            fortuna_api_local_accounts_post,
            r#"{"displayName":"Local User","secret":"initial-secret","storageMode":1}"#,
        );
        let code = body_of(&created)["data"]["recoveryCodes"][0]
            .as_str()
            .unwrap()
            .to_owned();
        stop();

        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, false).status);
        let recovered = call(
            fortuna_api_local_accounts_recover_post,
            &serde_json::json!({
                "body": {"name":"Local User","recoveryCode":code,"newSecret":"recovered-secret"}
            })
            .to_string(),
        );
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND, recovered.status,
            "{}",
            recovered.body
        );
        assert_eq!(LOCAL_AUTH_DISABLED, body_of(&recovered)["errors"][0]);
        let regenerated = call(
            fortuna_api_local_accounts_recovery_codes_regenerate_post,
            r#"{"token":"anything","body":{"secret":"initial-secret"}}"#,
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, regenerated.status);
        stop();

        // The code was not consumed while local authentication was disabled.
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let recovered = call(
            fortuna_api_local_accounts_recover_post,
            &serde_json::json!({
                "body": {"name":"Local User","recoveryCode":code,"newSecret":"recovered-secret"}
            })
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, recovered.status, "{}", recovered.body);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_recovery_code_in_lower_case_with_padding_when_recovering_then_it_matches_as_in_http() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let created = call(
            fortuna_api_local_accounts_post,
            r#"{"displayName":"Local User","secret":"initial-secret","storageMode":1}"#,
        );
        let code = body_of(&created)["data"]["recoveryCodes"][0]
            .as_str()
            .unwrap()
            .to_owned();

        let recovered = call(
            fortuna_api_local_accounts_recover_post,
            &serde_json::json!({
                "body": {
                    "name": "  Local User ",
                    "recoveryCode": format!(" {} ", code.to_lowercase()),
                    "newSecret": "recovered-secret"
                }
            })
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, recovered.status, "{}", recovered.body);
        let authenticated = call(
            fortuna_api_local_accounts_authenticate_post,
            r#"{"name":" Local User ","secret":"recovered-secret"}"#,
        );
        assert_eq!(
            FORTUNA_STATUS_OK, authenticated.status,
            "{}",
            authenticated.body
        );
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_local_accounts_when_status_is_asked_then_it_says_whether_one_exists_and_nothing_else()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);

        let before = call(fortuna_api_local_accounts_status_get, "{}");
        assert_eq!(FORTUNA_STATUS_OK, before.status, "{}", before.body);
        let before: Value = serde_json::from_str(&before.body).unwrap();
        assert_eq!(Value::Bool(false), before["data"]["exists"]);
        assert_eq!("Local account status retrieved.", before["messages"][0]);

        let created = call(
            fortuna_api_local_accounts_post,
            r#"{"body":{"displayName":"Local User","secret":"initial-secret"}}"#,
        );
        assert_eq!(FORTUNA_STATUS_CREATED, created.status, "{}", created.body);

        let after = call(fortuna_api_local_accounts_status_get, "{}");
        assert_eq!(FORTUNA_STATUS_OK, after.status, "{}", after.body);
        assert!(!after.body.contains("Local User"), "{}", after.body);
        let after: Value = serde_json::from_str(&after.body).unwrap();
        assert_eq!(Value::Bool(true), after["data"]["exists"]);
        stop();

        let disabled_path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&disabled_path, false).status);
        let hidden = call(fortuna_api_local_accounts_status_get, "{}");
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, hidden.status, "{}", hidden.body);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_out_of_bounds_local_account_input_when_creating_then_400_and_not_conflict() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let long_name = "n".repeat(201);
        for body in [
            serde_json::json!({"displayName": long_name, "secret": "long-enough-secret"}),
            // Eight bytes but four characters: too short, as the HTTP host counts characters.
            serde_json::json!({"displayName": "Local User", "secret": "çççç"}),
            serde_json::json!({"displayName": "Local User", "secret": "s".repeat(1025)}),
        ] {
            let created = call(
                fortuna_api_local_accounts_post,
                &serde_json::json!({ "body": body }).to_string(),
            );
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, created.status,
                "{}",
                created.body
            );
        }
        let authenticated = call(
            fortuna_api_local_accounts_authenticate_post,
            &serde_json::json!({"name": "Local User", "secret": "s".repeat(1025)}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, authenticated.status);

        let created = call(
            fortuna_api_local_accounts_post,
            r#"{"displayName":"Local User","secret":"initial-secret"}"#,
        );
        assert_eq!(FORTUNA_STATUS_CREATED, created.status, "{}", created.body);
        let duplicate = call(
            fortuna_api_local_accounts_post,
            r#"{"displayName":"Other User","secret":"initial-secret"}"#,
        );
        assert_eq!(FORTUNA_STATUS_CONFLICT, duplicate.status);
        assert_eq!(
            "A local account already exists on this installation.",
            body_of(&duplicate)["errors"][0]
        );
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_version_one_database_with_profile_reference_when_erased_and_reinitialized_then_both_succeed()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let user_id = Uuid::new_v4();
        let account_id = Uuid::new_v4();
        let now = "2026-09-09T12:34:56.1234567Z";
        let connection = Connection::open(&path).unwrap();
        connection
            .execute_batch(
                "PRAGMA foreign_keys = ON;
                 CREATE TABLE native_user_profile (
                     public_id TEXT PRIMARY KEY NOT NULL, display_name TEXT NOT NULL,
                     created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                 CREATE TABLE native_local_account (
                     public_id TEXT PRIMARY KEY NOT NULL,
                     user_id TEXT NOT NULL UNIQUE REFERENCES native_user_profile(public_id) ON DELETE CASCADE,
                     name TEXT NOT NULL UNIQUE, secret_hash TEXT NOT NULL,
                     created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                 CREATE TABLE native_financial_account (
                     public_id TEXT PRIMARY KEY NOT NULL,
                     user_id TEXT NOT NULL REFERENCES native_user_profile(public_id) ON DELETE RESTRICT,
                     name TEXT NOT NULL, institution TEXT NULL, account_type INTEGER NOT NULL,
                     currency_code TEXT NOT NULL, opening_balance TEXT NOT NULL,
                     is_deleted INTEGER NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);",
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_user_profile VALUES (?1, 'Local User', ?2, ?2)",
                params![user_id.to_string(), now],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_local_account VALUES (?1, ?2, 'Local User', ?3, ?4, ?4)",
                params![
                    Uuid::new_v4().to_string(),
                    user_id.to_string(),
                    hash_secret("migration-secret").unwrap(),
                    now
                ],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_financial_account VALUES (?1, ?2, 'Migrated', NULL, 1, 'BRL',
                 '10.00', 0, ?3, ?3)",
                params![account_id.to_string(), user_id.to_string(), now],
            )
            .unwrap();
        drop(connection);

        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let token = token_from(&call(
            fortuna_api_local_accounts_authenticate_post,
            r#"{"name":"Local User","secret":"migration-secret"}"#,
        ));
        let route = serde_json::json!({"token": token, "route": {"id": account_id}}).to_string();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_delete, &route).status
        );
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_hard_delete, &route).status
        );
        stop();

        // A hard-deleted migrated account is not copied back by a later initialization.
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let token = token_from(&call(
            fortuna_api_local_accounts_authenticate_post,
            r#"{"name":"Local User","secret":"migration-secret"}"#,
        ));
        let route = serde_json::json!({"token": token, "route": {"id": account_id}}).to_string();
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            call(fortuna_api_accounts_by_id_get, &route).status
        );

        let erased = call(
            fortuna_api_me_erasure_post,
            &serde_json::json!({"token": token, "body": {"confirmation": "ERASE"}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, erased.status, "{}", erased.body);
        stop();
        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_jobs_of_each_kind_when_read_through_job_routes_then_kinds_stay_apart_and_retry_needs_the_file()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let connection = Connection::open(&path).unwrap();
        let user_id: String = connection
            .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                row.get(0)
            })
            .unwrap();
        let (import_id, export_id) = (Uuid::new_v4(), Uuid::new_v4());
        for (id, kind) in [
            (import_id, "/api/imports/excel"),
            (export_id, "/api/exports"),
        ] {
            connection
                .execute(
                    "INSERT INTO native_operation_job(
                         public_id, user_id, kind, status, progress, request_json, created_at,
                         updated_at, failure_reason)
                     VALUES (?1, ?2, ?3, 4, 0, '{}', '2026-09-01T00:00:00.0000000Z',
                         '2026-09-01T00:00:00.0000000Z', 'Not processed.')",
                    params![id.to_string(), user_id, kind],
                )
                .unwrap();
        }

        let export_route =
            serde_json::json!({"token": token, "route": {"id": export_id}}).to_string();
        let import_route =
            serde_json::json!({"token": token, "route": {"id": import_id}}).to_string();
        // Import-job routes see only import jobs and the export route only export jobs.
        for (function, route) in [
            (
                fortuna_api_import_jobs_by_id_get as NativeOperationFunction,
                &export_route,
            ),
            (fortuna_api_import_jobs_by_id_records_get, &export_route),
            (fortuna_api_exports_by_id_get, &import_route),
        ] {
            assert_eq!(FORTUNA_STATUS_NOT_FOUND, call(function, route).status);
        }
        let records = call(fortuna_api_import_jobs_by_id_records_get, &import_route);
        assert_eq!(FORTUNA_STATUS_OK, records.status, "{}", records.body);
        assert_eq!(0, body_of(&records)["totalItems"]);
        let listed = call(
            fortuna_api_import_jobs_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        assert_eq!(1, body_of(&listed)["totalItems"], "{}", listed.body);
        assert_eq!(
            "Not processed.",
            body_of(&listed)["data"][0]["failureReason"]
        );

        // An import failed before files were kept has nothing to process again.
        let retried = call(fortuna_api_import_jobs_by_id_retry_post, &import_route);
        assert_eq!(FORTUNA_STATUS_CONFLICT, retried.status, "{}", retried.body);
        assert_eq!(
            "The source file is no longer retained. Upload the file again to create a new import job.",
            body_of(&retried)["errors"][0]
        );
        let status: i64 = connection
            .query_row(
                "SELECT status FROM native_operation_job WHERE public_id = ?1",
                params![import_id.to_string()],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(4, status);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_soft_deleted_record_when_updating_then_it_is_not_found_and_lifecycle_fields_stay_server_owned()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "1");

        let updated = call(
            fortuna_api_accounts_by_id_put,
            &serde_json::json!({
                "token": token, "route": {"id": account_id},
                "body": {"name": "Renamed", "isDeleted": true, "createdAt": "2000-01-01T00:00:00Z"}
            })
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
        let read = call(
            fortuna_api_accounts_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": account_id}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
        let data = body_of(&read)["data"].clone();
        assert_eq!("Renamed", data["name"]);
        assert_eq!(Value::Bool(false), data["isDeleted"]);
        assert_ne!("2000-01-01T00:00:00Z", data["createdAt"]);

        let route = serde_json::json!({"token": token, "route": {"id": account_id}}).to_string();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_delete, &route).status
        );
        let updated = call(
            fortuna_api_accounts_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": account_id}, "body": {"name": "Ghost"}})
                .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, updated.status, "{}", updated.body);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    /// An update route, its resource, a record's id, a change it may make, and each field it may
    /// not change with a value for it and the error that value is refused with.
    type ImmutableUpdateCase<'a> = (
        NativeOperationFunction,
        &'a str,
        &'a str,
        Value,
        &'a [(&'a str, Value, &'a str)],
    );

    fn stored_record(path: &Path, resource: &str, id: &str) -> Value {
        let connection = Connection::open(path).unwrap();
        let body: String = connection
            .query_row(
                "SELECT body_json FROM native_offline_record WHERE resource = ?1 AND public_id = ?2",
                params![resource, id],
                |row| row.get(0),
            )
            .unwrap();
        serde_json::from_str(&body).unwrap()
    }

    #[test]
    fn given_immutable_update_fields_when_updating_then_a_null_keeps_the_stored_value_and_a_value_is_rejected()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "12.5");
        let card_id = create_owned(
            fortuna_api_credit_cards_post,
            &token,
            serde_json::json!({"name": "Card", "issuer": "Bank", "currencyCode": "BRL",
                "creditLimit": "1000", "closingDay": 5, "dueDay": 15}),
        );
        let investment_id = create_owned(
            fortuna_api_investments_post,
            &token,
            serde_json::json!({"instrument": "Fund", "investmentType": 1, "currencyCode": "BRL"}),
        );
        let category_id = test_category(&token);
        let transaction_id = create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account_id, "direction": 1,
                "amount": "10", "occurredOn": "2026-03-01", "currencyCode": "BRL",
                "categoryId": category_id}),
        );
        let rule_id = create_owned(
            fortuna_api_recurring_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account_id, "direction": 1, "amount": "5",
                "frequency": 3, "startsOn": "2026-03-01"}),
        );
        let account_owner = "OwnerId cannot be changed after account creation.";
        let fixed_owner = "OwnerId cannot be supplied; ownership is fixed.";
        let fixed_target = "FinancialAccountId and CreditCardId cannot be supplied; the transaction target is fixed.";
        let cases: [ImmutableUpdateCase<'_>; 5] = [
            (
                fortuna_api_accounts_by_id_put,
                "accounts",
                &account_id,
                serde_json::json!({"name": "Renamed", "institution": null, "accountType": 1}),
                &[
                    (
                        "ownerId",
                        Value::String(Uuid::new_v4().to_string()),
                        account_owner,
                    ),
                    (
                        "currencyCode",
                        "USD".into(),
                        "CurrencyCode cannot be changed after account creation.",
                    ),
                    (
                        "openingBalance",
                        "99".into(),
                        "OpeningBalance cannot be changed after account creation.",
                    ),
                ],
            ),
            (
                fortuna_api_credit_cards_by_id_put,
                "credit-cards",
                &card_id,
                serde_json::json!({"name": "Renamed", "issuer": "Bank", "creditLimit": "1000",
                    "closingDay": 5, "dueDay": 15}),
                &[(
                    "currencyCode",
                    "USD".into(),
                    "CurrencyCode cannot be changed after card creation.",
                )],
            ),
            (
                fortuna_api_investments_by_id_put,
                "investments",
                &investment_id,
                serde_json::json!({"instrument": "Renamed", "institution": null, "investmentType": 1}),
                &[(
                    "currencyCode",
                    "USD".into(),
                    "CurrencyCode cannot be changed after investment creation.",
                )],
            ),
            (
                fortuna_api_transactions_by_id_put,
                "transactions",
                &transaction_id,
                serde_json::json!({"occurredOn": "2026-03-02", "amount": "11", "direction": 1,
                    "categoryId": category_id, "description": "Renamed"}),
                &[
                    (
                        "financialAccountId",
                        Value::String(account_id.clone()),
                        fixed_target,
                    ),
                    ("creditCardId", Value::String(card_id.clone()), fixed_target),
                    (
                        "currencyCode",
                        "BRL".into(),
                        "CurrencyCode cannot be supplied; the transaction currency is fixed by its target.",
                    ),
                    (
                        "ownerId",
                        Value::String(Uuid::new_v4().to_string()),
                        fixed_owner,
                    ),
                ],
            ),
            (
                fortuna_api_recurring_transactions_by_id_put,
                "recurring-transactions",
                &rule_id,
                serde_json::json!({"financialAccountId": account_id, "direction": 1, "amount": "6",
                    "frequency": 3, "startsOn": "2026-03-01", "description": "Renamed"}),
                &[(
                    "ownerId",
                    Value::String(Uuid::new_v4().to_string()),
                    fixed_owner,
                )],
            ),
        ];

        for (put, resource, id, change, immutable) in cases {
            let before = stored_record(&path, resource, id);
            let update = |body: Value| {
                call(
                    put,
                    &serde_json::json!({"token": token, "route": {"id": id}, "body": body})
                        .to_string(),
                )
            };

            // UC-13, BR-08, UC-32 AF-03: a field the update may not change is rejected with
            // the HTTP validator's message when it carries a value, and nothing is written.
            for (field, value, error) in immutable {
                let mut body = change.clone();
                body[*field] = value.clone();
                let refused = update(body);
                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{resource}.{field}: {}",
                    refused.body
                );
                assert_eq!(*error, body_of(&refused)["errors"][0], "{resource}.{field}");
                assert_eq!(
                    before,
                    stored_record(&path, resource, id),
                    "{resource}.{field}"
                );
            }

            // An explicit null, as a client writing every key sends it, is ignored as the HTTP
            // host ignores it: the stored value stays, and the rest of the update applies.
            let mut body = change.clone();
            for (field, _, _) in immutable {
                body[*field] = Value::Null;
            }
            let updated = update(body);
            assert_eq!(
                FORTUNA_STATUS_OK, updated.status,
                "{resource}: {}",
                updated.body
            );
            let after = stored_record(&path, resource, id);
            for (field, _, _) in immutable {
                assert_eq!(before.get(*field), after.get(*field), "{resource}.{field}");
            }
            for (field, value) in change.as_object().unwrap() {
                assert_eq!(Some(value), after.get(field), "{resource}.{field}");
            }
        }
        assert_eq!(
            "BRL",
            stored_record(&path, "accounts", &account_id)["currencyCode"]
        );
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_concurrent_tag_assignments_when_applied_then_no_update_is_lost() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "1");
        let transaction = call(
            fortuna_api_transactions_post,
            &serde_json::json!({
                "token": token,
                "body": {"financialAccountId": account_id, "direction": 1, "amount": "1.00",
                    "occurredOn": "2026-09-09", "categoryId": test_category(&token)}
            })
            .to_string(),
        );
        let transaction_id = body_of(&transaction)["data"]["id"]
            .as_str()
            .unwrap()
            .to_owned();
        let tags: Vec<Uuid> = (0..8).map(|_| Uuid::new_v4()).collect();
        std::thread::scope(|scope| {
            for tag in &tags {
                let request = serde_json::json!({
                    "token": token, "route": {"id": transaction_id, "tagId": tag}
                })
                .to_string();
                scope.spawn(move || {
                    let response =
                        call(fortuna_api_transactions_by_id_tags_by_tag_id_post, &request);
                    assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
                });
            }
        });
        let read = call(
            fortuna_api_transactions_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": transaction_id}}).to_string(),
        );
        let stored: Value = Connection::open(&path)
            .unwrap()
            .query_row(
                "SELECT body_json FROM native_offline_record WHERE public_id = ?1",
                params![transaction_id],
                |row| row.get::<_, String>(0),
            )
            .map(|json| serde_json::from_str(&json).unwrap())
            .unwrap();
        assert_eq!(FORTUNA_STATUS_OK, read.status);
        assert_eq!(tags.len(), stored["tagIds"].as_array().unwrap().len());
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_dated_movements_when_reading_balance_as_of_a_day_then_only_movements_up_to_it_count() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "100.00");
        let category_id = test_category(&token);
        // The latest a movement may be dated, as the HTTP host allows: tomorrow.
        let tomorrow = (Utc::now().date_naive() + Duration::days(1)).to_string();
        for (direction, amount, occurred_on) in [
            (2, "50.00", "2026-01-10"),
            (1, "20.00", "2026-02-10"),
            (2, "1000.00", tomorrow.as_str()),
        ] {
            let transaction = call(
                fortuna_api_transactions_post,
                &serde_json::json!({
                    "token": token,
                    "body": {"financialAccountId": account_id.to_uppercase(), "direction": direction,
                        "amount": amount, "occurredOn": occurred_on, "categoryId": category_id}
                })
                .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, transaction.status);
        }
        let balance = |as_of: &str| {
            call(
                fortuna_api_accounts_by_id_balance_get,
                &serde_json::json!({
                    "token": token, "route": {"id": account_id}, "query": {"asOf": as_of}
                })
                .to_string(),
            )
        };
        let today = Utc::now().date_naive();
        let as_of = today.to_string();
        let current = balance(&as_of);
        assert_eq!(FORTUNA_STATUS_OK, current.status, "{}", current.body);
        assert_eq!(as_of, body_of(&current)["data"]["asOf"]);
        assert_eq!("130", body_of(&current)["data"]["balance"]);
        let future = balance("2099-12-31");
        assert_eq!("1130", body_of(&future)["data"]["balance"]);
        // Before the account was opened the balance is the opening balance only.
        let before_opening = balance("2026-01-31");
        assert_eq!("100", body_of(&before_opening)["data"]["balance"]);
        for invalid in ["1899-12-31", "2026-13-01", "tomorrow"] {
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST,
                balance(invalid).status,
                "{invalid}"
            );
        }
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    /// A category to file test transactions under: the HTTP host requires one (#201).
    fn test_category(token: &str) -> String {
        create_owned(
            fortuna_api_categories_post,
            token,
            serde_json::json!({"name": "Everyday"}),
        )
    }

    fn create_owned(function: NativeOperationFunction, token: &str, body: Value) -> String {
        let created = call(
            function,
            &serde_json::json!({"token": token, "body": body}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, created.status, "{}", created.body);
        body_of(&created)["data"]["id"].as_str().unwrap().to_owned()
    }

    #[test]
    fn given_a_route_listed_as_not_implemented_when_called_then_501_names_it_without_any_work() {
        let _guard = test_guard();
        stop();
        // No route is listed today; the answer a listed one gets is still the contract.
        assert!(NOT_IMPLEMENTED_OPERATION_FUNCTIONS.is_empty());
        let listed = operation::NotImplementedOperation {
            operation: NATIVE_OPERATIONS
                .iter()
                .find(|operation| operation.path == "/api/imports/pdf")
                .copied()
                .unwrap(),
            reason: "The example reason.",
        };

        let mut output = ptr::null_mut();
        let status = not_implemented_call(listed, &mut output);

        // SAFETY: The call returned a live NUL-terminated response pointer.
        let body = unsafe { CStr::from_ptr(output) }
            .to_str()
            .unwrap()
            .to_owned();
        // SAFETY: `output` came from this library and is released once here.
        unsafe { fortuna_string_free(output) };
        let response = Response { status, body };
        assert_eq!(FORTUNA_STATUS_NOT_IMPLEMENTED, response.status);
        assert_eq!(
            serde_json::json!({"data": null, "messages": [], "success": false,
                "errors": ["POST /api/imports/pdf is not available offline. The example reason."]}),
            {
                let mut body = body_of(&response);
                body.as_object_mut().unwrap().remove("timestamp");
                body
            }
        );
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_jobs_reported_completed_without_processing_when_initialized_then_they_read_as_failed_with_the_reason()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        create_local_user(&path);
        stop();
        let connection = Connection::open(&path).unwrap();
        let user_id: String = connection
            .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                row.get(0)
            })
            .unwrap();
        let (import_id, pending_import_id, export_id, archive_id) = (
            Uuid::new_v4(),
            Uuid::new_v4(),
            Uuid::new_v4(),
            Uuid::new_v4(),
        );
        // What earlier versions stored: imports and exports reported done (or still queued)
        // although nothing was parsed or rendered.
        for (id, kind, status, progress) in [
            (import_id, "/api/imports/excel", 3, 100),
            (pending_import_id, "/api/imports/pdf", 1, 0),
            (export_id, "/api/exports", 3, 100),
            (archive_id, "/api/me/data-export", 3, 100),
        ] {
            connection
                .execute(
                    "INSERT INTO native_operation_job(
                         public_id, user_id, kind, status, progress, request_json, created_at, updated_at)
                     VALUES (?1, ?2, ?3, ?4, ?5, '{}', '2026-09-01T00:00:00.0000000Z',
                         '2026-09-01T00:00:00.0000000Z')",
                    params![id.to_string(), user_id, kind, status, progress],
                )
                .unwrap();
        }
        connection
            .execute("DELETE FROM native_schema_migration WHERE version >= 5", [])
            .unwrap();
        drop(connection);

        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let token = token_from(&call(
            fortuna_api_local_accounts_authenticate_post,
            r#"{"name":"Local User","secret":"correct-horse-battery-staple"}"#,
        ));
        for id in [import_id, pending_import_id] {
            let job = call(
                fortuna_api_import_jobs_by_id_get,
                &serde_json::json!({"token": token, "route": {"id": id}}).to_string(),
            );
            assert_eq!(FORTUNA_STATUS_OK, job.status, "{}", job.body);
            let data = &body_of(&job)["data"];
            assert_eq!(4, data["status"], "{}", job.body);
            assert_eq!(0, data["progress"]);
            assert!(
                data["failureReason"]
                    .as_str()
                    .is_some_and(|reason| reason.contains("not processed")),
                "{}",
                job.body
            );
        }
        let export = call(
            fortuna_api_exports_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": export_id}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, export.status, "{}", export.body);
        assert_eq!(4, body_of(&export)["data"]["status"]);
        assert!(body_of(&export)["data"]["failureReason"].is_string());
        let archive_status: i64 = Connection::open(&path)
            .unwrap()
            .query_row(
                "SELECT status FROM native_operation_job WHERE public_id = ?1",
                params![archive_id.to_string()],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(3, archive_status);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    fn reassign(token: &str, source: &str, body: Value) -> Response {
        call(
            fortuna_api_categories_by_id_reassign_post,
            &serde_json::json!({"token": token, "route": {"id": source}, "body": body}).to_string(),
        )
    }

    fn transaction_field(token: &str, id: &str, field: &str) -> Value {
        let transaction = call(
            fortuna_api_transactions_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": id},
                "query": {"includeDeleted": true}})
            .to_string(),
        );
        assert_eq!(
            FORTUNA_STATUS_OK, transaction.status,
            "{}",
            transaction.body
        );
        body_of(&transaction)["data"][field].clone()
    }

    #[test]
    fn given_categories_with_transactions_when_reassigning_then_live_transactions_move_as_in_http()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "0");
        let category = |name: &str, parent: Option<&str>| {
            create_owned(
                fortuna_api_categories_post,
                &token,
                serde_json::json!({"name": name, "parentId": parent}),
            )
        };
        let food = category("Food", None);
        let groceries = category("Groceries", Some(&food));
        let leisure = category("Leisure", None);
        let transaction = |category_id: &str| {
            create_owned(
                fortuna_api_transactions_post,
                &token,
                serde_json::json!({"financialAccountId": account_id, "direction": 1,
                    "amount": "1", "occurredOn": "2026-03-01", "categoryId": category_id}),
            )
        };
        let in_food = transaction(&food);
        let in_groceries = transaction(&groceries);
        let deleted_in_food = transaction(&food.to_uppercase());
        let in_leisure = transaction(&leisure);
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &serde_json::json!({"token": token, "route": {"id": deleted_in_food}}).to_string(),
            )
            .status
        );

        let moved = reassign(
            &token,
            &food,
            serde_json::json!({"targetCategoryId": leisure}),
        );
        assert_eq!(FORTUNA_STATUS_OK, moved.status, "{}", moved.body);
        let body = body_of(&moved);
        assert_eq!(
            "Category transactions reassigned successfully.",
            body["messages"][0]
        );
        assert_eq!(
            serde_json::json!({"id": food, "targetCategoryId": leisure,
                "includeDescendants": false, "reassignedCount": 1}),
            body["data"]
        );
        assert_eq!(leisure, transaction_field(&token, &in_food, "categoryId"));
        assert_eq!(
            groceries,
            transaction_field(&token, &in_groceries, "categoryId")
        );
        // A deleted transaction is not live and keeps its category (FR-CT-06).
        assert_eq!(
            food.to_uppercase(),
            transaction_field(&token, &deleted_in_food, "categoryId")
        );
        assert_eq!(
            leisure,
            transaction_field(&token, &in_leisure, "categoryId")
        );

        let with_descendants = reassign(
            &token,
            &food,
            serde_json::json!({"targetCategoryId": leisure, "includeDescendants": true}),
        );
        assert_eq!(FORTUNA_STATUS_OK, with_descendants.status);
        assert_eq!(1, body_of(&with_descendants)["data"]["reassignedCount"]);
        assert_eq!(
            true,
            body_of(&with_descendants)["data"]["includeDescendants"]
        );
        assert_eq!(
            leisure,
            transaction_field(&token, &in_groceries, "categoryId")
        );

        let refusals = [
            (
                food.clone(),
                serde_json::json!({"targetCategoryId": food}),
                FORTUNA_STATUS_BAD_REQUEST,
                "Source and target categories must be different.",
            ),
            (
                food.clone(),
                serde_json::json!({}),
                FORTUNA_STATUS_BAD_REQUEST,
                "TargetCategoryId cannot be empty.",
            ),
            (
                food.clone(),
                serde_json::json!({"targetCategoryId": Uuid::nil()}),
                FORTUNA_STATUS_BAD_REQUEST,
                "TargetCategoryId cannot be empty.",
            ),
            (
                food.clone(),
                serde_json::json!({"targetCategoryId": Uuid::new_v4()}),
                FORTUNA_STATUS_NOT_FOUND,
                "Category not found.",
            ),
            (
                Uuid::new_v4().to_string(),
                serde_json::json!({"targetCategoryId": leisure}),
                FORTUNA_STATUS_NOT_FOUND,
                "Category not found.",
            ),
        ];
        for (source, body, status, error) in refusals {
            let refused = reassign(&token, &source, body.clone());
            assert_eq!(status, refused.status, "{body}: {}", refused.body);
            assert_eq!(error, body_of(&refused)["errors"][0], "{body}");
        }
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_categories_by_id_delete,
                &serde_json::json!({"token": token, "route": {"id": groceries}}).to_string(),
            )
            .status
        );
        let from_deleted = reassign(
            &token,
            &groceries,
            serde_json::json!({"targetCategoryId": leisure}),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, from_deleted.status);
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    /// The HTTP host's `GivenDescendants_WhenIncluded_ThenEveryLiveSubtreeTransactionMoves`,
    /// over the native transport: a target inside the source's subtree is not itself a source.
    #[test]
    fn given_target_inside_source_subtree_when_reassigning_descendants_then_counts_match_http() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "0");
        let category = |name: &str, parent: Option<&str>| {
            create_owned(
                fortuna_api_categories_post,
                &token,
                serde_json::json!({"name": name, "parentId": parent}),
            )
        };
        let source = category("Tree Source", None);
        let child = category("Tree Child", Some(&source));
        let grandchild = category("Tree Grandchild", Some(&child));
        let target = category("Tree Target", Some(&child));
        let transactions = [&source, &child, &grandchild, &target].map(|category_id| {
            create_owned(
                fortuna_api_transactions_post,
                &token,
                serde_json::json!({"financialAccountId": account_id, "direction": 1,
                    "amount": "1", "occurredOn": "2026-09-04", "categoryId": category_id}),
            )
        });

        let response = reassign(
            &token,
            &source,
            serde_json::json!({"targetCategoryId": target, "includeDescendants": true}),
        );
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        assert_eq!(3, body_of(&response)["data"]["reassignedCount"]);
        assert_eq!(true, body_of(&response)["data"]["includeDescendants"]);
        for transaction in &transactions {
            assert_eq!(target, transaction_field(&token, transaction, "categoryId"));
        }
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_counterparty_names_on_transactions_when_merging_and_suggesting_then_http_rules_apply()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "0");
        let food = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Food"}),
        );
        let leisure = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Leisure"}),
        );
        let transaction = |counterparty: &str, category_id: &str, occurred_on: &str| {
            create_owned(
                fortuna_api_transactions_post,
                &token,
                serde_json::json!({"financialAccountId": account_id, "direction": 1,
                    "amount": "1", "occurredOn": occurred_on, "categoryId": category_id,
                    "counterparty": counterparty}),
            )
        };
        let first_market = transaction("Mercado Central", &food, "2026-03-01");
        let latest_market = transaction("  mercado central ", &leisure, "2026-03-05");
        let bakery = transaction("Padaria", &food, "2026-03-02");

        // FR-CT-10: a name is matched to an existing counterparty before one is created.
        let listed = call(
            fortuna_api_counterparties_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        let counterparties = body_of(&listed)["data"]["counterparties"].clone();
        assert_eq!(
            2,
            counterparties.as_array().unwrap().len(),
            "{}",
            listed.body
        );
        let market = transaction_field(&token, &first_market, "counterpartyId");
        let market = market.as_str().unwrap().to_owned();
        assert_eq!(
            market,
            transaction_field(&token, &latest_market, "counterpartyId")
        );
        let padaria = transaction_field(&token, &bakery, "counterpartyId");
        let padaria = padaria.as_str().unwrap().to_owned();
        assert_ne!(market, padaria);

        let suggest = |id: &str| {
            call(
                fortuna_api_counterparties_by_id_suggested_category_get,
                &serde_json::json!({"token": token, "route": {"id": id}}).to_string(),
            )
        };
        let suggestion = suggest(&market);
        assert_eq!(FORTUNA_STATUS_OK, suggestion.status, "{}", suggestion.body);
        assert_eq!(
            "Category suggestion retrieved successfully.",
            body_of(&suggestion)["messages"][0]
        );
        assert_eq!(
            serde_json::json!({"counterpartyId": market, "hasSuggestion": true,
                "categoryId": leisure, "categoryName": "Leisure"}),
            body_of(&suggestion)["data"]
        );
        // A deleted category is never suggested; the next most recent use is.
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_categories_by_id_delete,
                &serde_json::json!({"token": token, "route": {"id": leisure}}).to_string(),
            )
            .status
        );
        assert_eq!(food, body_of(&suggest(&market))["data"]["categoryId"]);

        let unused = create_owned(
            fortuna_api_counterparties_post,
            &token,
            serde_json::json!({"name": "Unused"}),
        );
        let none = suggest(&unused);
        assert_eq!(FORTUNA_STATUS_OK, none.status, "{}", none.body);
        assert_eq!(
            "No prior category was found for this counterparty.",
            body_of(&none)["messages"][0]
        );
        assert_eq!(
            serde_json::json!({"counterpartyId": unused, "hasSuggestion": false,
                "categoryId": null, "categoryName": null}),
            body_of(&none)["data"]
        );
        let missing = suggest(&Uuid::new_v4().to_string());
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, missing.status);
        assert_eq!("Counterparty not found.", body_of(&missing)["errors"][0]);

        let rule = create_owned(
            fortuna_api_recurring_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account_id, "direction": 1, "amount": "5",
                "categoryId": food, "counterparty": "PADARIA", "frequency": 3,
                "startsOn": "2026-03-01"}),
        );

        let merge = |source: &str, body: Value| {
            call(
                fortuna_api_counterparties_by_id_merge_post,
                &serde_json::json!({"token": token, "route": {"id": source}, "body": body})
                    .to_string(),
            )
        };
        let merged = merge(&padaria, serde_json::json!({"targetId": market}));
        assert_eq!(FORTUNA_STATUS_OK, merged.status, "{}", merged.body);
        assert_eq!(
            "Counterparties merged successfully.",
            body_of(&merged)["messages"][0]
        );
        assert_eq!(
            serde_json::json!({"id": padaria, "sourceId": padaria, "targetId": market,
                "reassignedTransactionCount": 1}),
            body_of(&merged)["data"]
        );
        assert_eq!(market, transaction_field(&token, &bakery, "counterpartyId"));
        let rule = call(
            fortuna_api_recurring_transactions_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": rule}}).to_string(),
        );
        assert_eq!(
            market,
            body_of(&rule)["data"]["counterpartyId"],
            "{}",
            rule.body
        );
        let listed = call(
            fortuna_api_counterparties_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        let names = body_of(&listed)["data"]["counterparties"]
            .as_array()
            .unwrap()
            .iter()
            .map(|counterparty| counterparty["name"].as_str().unwrap().to_owned())
            .collect::<Vec<_>>();
        assert_eq!(vec!["Mercado Central", "Unused"], names);

        for (source, body, status, error) in [
            (
                market.clone(),
                serde_json::json!({"targetId": market}),
                FORTUNA_STATUS_BAD_REQUEST,
                "A counterparty cannot be merged into itself.",
            ),
            (
                market.clone(),
                serde_json::json!({}),
                FORTUNA_STATUS_BAD_REQUEST,
                "TargetId cannot be empty.",
            ),
            (
                market.clone(),
                serde_json::json!({"targetId": padaria}),
                FORTUNA_STATUS_NOT_FOUND,
                "Counterparty not found.",
            ),
        ] {
            let refused = merge(&source, body.clone());
            assert_eq!(status, refused.status, "{body}: {}", refused.body);
            assert_eq!(error, body_of(&refused)["errors"][0], "{body}");
        }

        // An update relinks or clears the counterparty, as the HTTP update command does.
        let updated = call(
            fortuna_api_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": first_market},
                "body": {"direction": 1, "amount": "1", "occurredOn": "2026-03-01",
                    "categoryId": food, "counterparty": "Feira"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
        let feira = transaction_field(&token, &first_market, "counterpartyId");
        assert!(feira.is_string() && feira != market);
        let cleared = call(
            fortuna_api_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": first_market},
                "body": {"direction": 1, "amount": "1", "occurredOn": "2026-03-01",
                    "categoryId": food, "counterparty": " "}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, cleared.status, "{}", cleared.body);
        assert_eq!(
            Value::Null,
            transaction_field(&token, &first_market, "counterpartyId")
        );

        let too_long = call(
            fortuna_api_transactions_post,
            &serde_json::json!({"token": token, "body": {"financialAccountId": account_id,
                "direction": 1, "amount": "1", "occurredOn": "2026-03-01",
                "categoryId": food, "counterparty": "x".repeat(201)}})
            .to_string(),
        );
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, too_long.status,
            "{}",
            too_long.body
        );
        assert_eq!(
            "Counterparty cannot exceed 200 characters.",
            body_of(&too_long)["errors"][0]
        );
        stop();
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }

    #[test]
    fn given_transactions_named_counterparties_before_linking_when_initialized_then_they_are_linked_once()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        create_local_user(&path);
        stop();
        let connection = Connection::open(&path).unwrap();
        let user_id: String = connection
            .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                row.get(0)
            })
            .unwrap();
        let stored_at = "2026-09-01T00:00:00.0000000Z";
        // What earlier versions stored: the name only, with no counterparty record or link.
        for (resource, counterparty) in [
            ("transactions", Value::from("Mercado")),
            ("transactions", Value::from(" MERCADO ")),
            ("transactions", Value::from("Padaria")),
            ("transactions", Value::Null),
            ("recurring-transactions", Value::from("padaria")),
        ] {
            let id = Uuid::new_v4().to_string();
            connection
                .execute(
                    "INSERT INTO native_offline_record(
                         public_id, user_id, resource, body_json, is_deleted, created_at, updated_at)
                     VALUES (?1, ?2, ?3, ?4, 0, ?5, ?5)",
                    params![
                        id,
                        user_id,
                        resource,
                        serde_json::json!({"id": id, "counterparty": counterparty,
                            "isDeleted": false, "createdAt": stored_at, "updatedAt": stored_at})
                        .to_string(),
                        stored_at
                    ],
                )
                .unwrap();
        }
        connection
            .execute("DELETE FROM native_schema_migration WHERE version >= 6", [])
            .unwrap();

        let documents = |resource: &str| {
            let mut statement = connection
                .prepare(
                    "SELECT body_json FROM native_offline_record WHERE resource = ?1 ORDER BY rowid",
                )
                .unwrap();
            statement
                .query_map(params![resource], |row| row.get::<_, String>(0))
                .unwrap()
                .map(|json| serde_json::from_str::<Value>(&json.unwrap()).unwrap())
                .collect::<Vec<_>>()
        };
        for _ in 0..2 {
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            stop();
            let counterparties = documents("counterparties");
            let names = counterparties
                .iter()
                .map(|counterparty| counterparty["name"].as_str().unwrap())
                .collect::<Vec<_>>();
            assert_eq!(vec!["Mercado", "Padaria"], names);
            let transactions = documents("transactions");
            assert_eq!(counterparties[0]["id"], transactions[0]["counterpartyId"]);
            assert_eq!(counterparties[0]["id"], transactions[1]["counterpartyId"]);
            assert_eq!(counterparties[1]["id"], transactions[2]["counterpartyId"]);
            assert_eq!(Value::Null, transactions[3]["counterpartyId"]);
            assert!(
                transactions
                    .iter()
                    .all(|transaction| transaction["updatedAt"] == stored_at)
            );
            assert_eq!(
                counterparties[1]["id"],
                documents("recurring-transactions")[0]["counterpartyId"]
            );
        }
        assert_eq!(0, OUTSTANDING_STRINGS.load(Ordering::SeqCst));
    }
    #[test]
    fn given_live_records_when_restoring_or_hard_deleting_then_409_says_they_must_be_soft_deleted()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "0");
        let category_id = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Food"}),
        );
        let transaction_id = create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account_id, "direction": 1,
                "amount": "1", "occurredOn": "2026-03-01", "categoryId": category_id}),
        );
        let route = |id: &str| serde_json::json!({"token": token, "route": {"id": id}}).to_string();
        let refused = |response: Response, message: &str| {
            assert_eq!(
                FORTUNA_STATUS_CONFLICT, response.status,
                "{}",
                response.body
            );
            assert_eq!(message, body_of(&response)["errors"][0]);
        };

        // As the HTTP host answers: only a soft-deleted record is restored or erased.
        refused(
            call(fortuna_api_accounts_by_id_restore_post, &route(&account_id)),
            "Financial account must be soft-deleted before it can be restored.",
        );
        refused(
            call(fortuna_api_accounts_by_id_hard_delete, &route(&account_id)),
            "Financial account must be soft-deleted before permanent deletion.",
        );
        refused(
            call(
                fortuna_api_categories_by_id_restore_post,
                &route(&category_id),
            ),
            "Only a soft-deleted category can be restored.",
        );
        refused(
            call(
                fortuna_api_categories_by_id_hard_delete,
                &route(&category_id),
            ),
            "A category must be soft-deleted before it can be permanently deleted.",
        );
        refused(
            call(
                fortuna_api_transactions_by_id_restore_post,
                &route(&transaction_id),
            ),
            "Transaction must be soft-deleted before it can be restored.",
        );
        refused(
            call(
                fortuna_api_transactions_by_id_hard_delete,
                &route(&transaction_id),
            ),
            "Transaction must be soft-deleted before permanent deletion.",
        );
        // Nothing was changed by a refusal, and a missing record is still not found.
        assert_eq!(
            false,
            transaction_field(&token, &transaction_id, "isDeleted")
        );
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            call(
                fortuna_api_transactions_by_id_restore_post,
                &route(&Uuid::new_v4().to_string())
            )
            .status
        );

        // Once soft-deleted, both succeed as before.
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &route(&transaction_id)
            )
            .status
        );
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_restore_post,
                &route(&transaction_id)
            )
            .status
        );
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &route(&transaction_id)
            )
            .status
        );
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_hard_delete,
                &route(&transaction_id)
            )
            .status
        );
        stop();
        let _ = std::fs::remove_file(path);
    }
    #[test]
    fn given_a_category_named_by_a_live_transaction_when_hard_deleted_then_409_until_it_is_soft_deleted()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "0");
        let category_id = test_category(&token);
        let transaction_id = expense(&token, &account_id, &category_id, "1", "2026-03-01");
        let route = |id: &str| serde_json::json!({"token": token, "route": {"id": id}}).to_string();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_categories_by_id_delete, &route(&category_id)).status
        );

        // As `EfCategoryStore`: a live transaction keeps the category...
        let response = call(
            fortuna_api_categories_by_id_hard_delete,
            &route(&category_id),
        );
        assert_eq!(
            FORTUNA_STATUS_CONFLICT, response.status,
            "{}",
            response.body
        );
        assert_eq!(
            "The category cannot be permanently deleted while live transactions reference it. \
             Reassign them first.",
            body_of(&response)["errors"][0]
        );
        assert_eq!(
            true,
            stored_record(&path, "categories", &category_id)["isDeleted"]
        );

        // ...and a soft-deleted one goes with it.
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &route(&transaction_id)
            )
            .status
        );
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_categories_by_id_hard_delete,
                &route(&category_id)
            )
            .status
        );
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            call(
                fortuna_api_transactions_by_id_hard_delete,
                &route(&transaction_id)
            )
            .status
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_invalid_transactions_when_recorded_or_updated_then_400_lists_the_http_validation_errors()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "0");
        let category_id = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Food"}),
        );
        let valid = serde_json::json!({"financialAccountId": account_id, "direction": 1,
            "amount": "1", "occurredOn": "2026-03-01", "categoryId": category_id});
        let record = |changes: Value| {
            let mut body = valid.clone();
            for (name, value) in changes.as_object().unwrap() {
                // A null leaves the field out: the host binds it to its default.
                if value.is_null() {
                    body.as_object_mut().unwrap().remove(name);
                } else {
                    body[name] = value.clone();
                }
            }
            call(
                fortuna_api_transactions_post,
                &serde_json::json!({"token": token, "body": body}).to_string(),
            )
        };
        let errors = |response: &Response| -> Vec<String> {
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, response.status,
                "{}",
                response.body
            );
            serde_json::from_value(body_of(response)["errors"].clone()).unwrap()
        };

        // A value of the wrong shape is refused before any rule, naming the field (#201).
        for malformed in [
            serde_json::json!({"amount": "abc"}),
            serde_json::json!({"amount": true}),
            serde_json::json!({"occurredOn": "yesterday"}),
            serde_json::json!({"direction": "out"}),
            serde_json::json!({"categoryId": "not-a-uuid"}),
            serde_json::json!({"tags": "food"}),
        ] {
            let field = malformed
                .as_object()
                .unwrap()
                .keys()
                .next()
                .unwrap()
                .clone();
            assert_eq!(
                vec![format!("{field}: The request is invalid.")],
                errors(&record(malformed))
            );
        }

        // Every failing rule is listed, in the HTTP validator's words and order.
        let tomorrow_but_one = (Utc::now().date_naive() + Duration::days(2)).to_string();
        assert_eq!(
            vec![
                "OccurredOn cannot be more than one day in the future.",
                "Amount must be greater than zero.",
                "Direction must be Expense or Earning.",
                "Exactly one of FinancialAccountId or CreditCardId is required.",
                "CategoryId is required.",
                "CurrencyCode must contain three characters.",
                "Description cannot exceed 500 characters.",
                "Counterparty cannot exceed 200 characters.",
                "Tag names cannot be empty.",
                "OwnerId cannot be supplied; ownership is fixed.",
            ],
            errors(&record(serde_json::json!({
                "occurredOn": tomorrow_but_one, "amount": "-1", "direction": 3,
                "creditCardId": Uuid::new_v4(), "categoryId": null, "currencyCode": "EURO",
                "description": "d".repeat(501), "counterparty": format!(" {} ", "c".repeat(201)),
                "tags": ["  "], "ownerId": Uuid::new_v4()})))
        );
        assert_eq!(
            vec![
                "OccurredOn is required.",
                "Amount must contain at most 15 whole and 4 decimal digits."
            ],
            errors(&record(
                serde_json::json!({"occurredOn": null, "amount": "1.00001"})
            ))
        );
        let tags: Vec<String> = (0..51).map(|index| format!("tag {index}")).collect();
        assert_eq!(
            vec![
                "The configured maximum number of tags per transaction was exceeded.",
                "A transaction can have at most 50 tags.",
            ],
            errors(&record(serde_json::json!({"tags": tags})))
        );
        assert_eq!(
            vec!["Amount must contain at most 15 whole and 4 decimal digits."],
            errors(&record(serde_json::json!({"amount": "1000000000000000"})))
        );
        // Tomorrow is still accepted, and the boundary cases record as before.
        let tomorrow = (Utc::now().date_naive() + Duration::days(1)).to_string();
        let recorded = record(
            serde_json::json!({"occurredOn": tomorrow, "amount": "999999999999999.9999",
            "counterparty": format!(" {} ", "c".repeat(200)), "currencyCode": " brl "}),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, recorded.status, "{}", recorded.body);
        let id = body_of(&recorded)["data"]["id"]
            .as_str()
            .unwrap()
            .to_owned();

        // An update is held to the same rules, and nothing it refuses is stored.
        let update = |body: Value| {
            call(
                fortuna_api_transactions_by_id_put,
                &serde_json::json!({"token": token, "route": {"id": id}, "body": body}).to_string(),
            )
        };
        assert_eq!(
            vec![
                "Amount must be greater than zero.",
                "CategoryId is required."
            ],
            errors(&update(serde_json::json!({"direction": 2, "amount": "0",
                "occurredOn": "2026-03-02"})))
        );
        assert_eq!(
            vec!["amount: The request is invalid."],
            errors(&update(serde_json::json!({"direction": 2, "amount": "abc",
                "occurredOn": "2026-03-02", "categoryId": category_id})))
        );
        assert_eq!(
            serde_json::json!("999999999999999.9999"),
            transaction_field(&token, &id, "amount")
        );
        let updated = update(serde_json::json!({"direction": 2, "amount": "2",
            "occurredOn": "2026-03-02", "categoryId": category_id}));
        assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
        stop();
        let _ = std::fs::remove_file(path);
    }
    #[test]
    fn given_counterparty_names_when_creating_or_renaming_then_duplicates_are_reused_or_refused_as_in_http()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let create = |name: Value| {
            call(
                fortuna_api_counterparties_post,
                &serde_json::json!({"token": token, "body": {"name": name}}).to_string(),
            )
        };
        let rename = |id: &str, name: Value| {
            call(
                fortuna_api_counterparties_by_id_put,
                &serde_json::json!({"token": token, "route": {"id": id}, "body": {"name": name}})
                    .to_string(),
            )
        };

        let created = create(serde_json::json!("  Mercado Central "));
        assert_eq!(FORTUNA_STATUS_CREATED, created.status, "{}", created.body);
        assert_eq!("Mercado Central", body_of(&created)["data"]["name"]);
        let market = body_of(&created)["data"]["id"].as_str().unwrap().to_owned();

        // The same name, whatever its case and padding, reuses the live counterparty (#201).
        let reused = create(serde_json::json!("MERCADO central"));
        assert_eq!(FORTUNA_STATUS_OK, reused.status, "{}", reused.body);
        assert_eq!(
            "The existing counterparty was reused.",
            body_of(&reused)["messages"][0]
        );
        assert_eq!(market, body_of(&reused)["data"]["id"]);
        assert_eq!("Mercado Central", body_of(&reused)["data"]["name"]);

        // Renaming onto another live counterparty's name is refused; its own name is not.
        let bakery = create_owned(
            fortuna_api_counterparties_post,
            &token,
            serde_json::json!({"name": "Padaria"}),
        );
        let refused = rename(&bakery, serde_json::json!(" mercado CENTRAL"));
        assert_eq!(FORTUNA_STATUS_CONFLICT, refused.status, "{}", refused.body);
        assert_eq!(
            "A live counterparty already uses this name.",
            body_of(&refused)["errors"][0]
        );
        let recased = rename(&market, serde_json::json!("mercado central "));
        assert_eq!(FORTUNA_STATUS_OK, recased.status, "{}", recased.body);
        assert_eq!("mercado central", body_of(&recased)["data"]["name"]);

        // Names are required and bounded, as the HTTP validators say.
        for (name, error) in [
            (Value::Null, "Name is required."),
            (serde_json::json!("   "), "Name is required."),
            (
                serde_json::json!(format!(" {} ", "n".repeat(201))),
                "Name must not exceed 200 characters.",
            ),
        ] {
            for response in [create(name.clone()), rename(&bakery, name.clone())] {
                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, response.status,
                    "{}",
                    response.body
                );
                assert_eq!(
                    vec![error],
                    body_of(&response)["errors"].as_array().unwrap().clone()
                );
            }
        }

        // A deleted counterparty's name is free again.
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_counterparties_by_id_delete,
                &serde_json::json!({"token": token, "route": {"id": bakery}}).to_string(),
            )
            .status
        );
        let again = create(serde_json::json!("padaria"));
        assert_eq!(FORTUNA_STATUS_CREATED, again.status, "{}", again.body);
        assert_ne!(bakery, body_of(&again)["data"]["id"]);
        stop();
        let _ = std::fs::remove_file(path);
    }
    #[test]
    fn given_named_references_when_transactions_and_rules_are_answered_then_their_names_are_filled()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "0");
        let card_id = create_owned(
            fortuna_api_credit_cards_post,
            &token,
            serde_json::json!({"name": "Gold card", "currencyCode": "BRL", "creditLimit": "1000",
                "closingDay": 5, "dueDay": 15}),
        );
        let category_id = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Groceries"}),
        );
        let names = |data: &Value| {
            (
                data["categoryName"].clone(),
                data["counterpartyName"].clone(),
                data["financialAccountName"].clone(),
                data["creditCardName"].clone(),
            )
        };
        let expected = |account: Option<&str>, card: Option<&str>, counterparty: Option<&str>| {
            (
                serde_json::json!("Groceries"),
                serde_json::json!(counterparty),
                serde_json::json!(account),
                serde_json::json!(card),
            )
        };

        // Recorded: the response names the category and counterparty (#201).
        let recorded = call(
            fortuna_api_transactions_post,
            &serde_json::json!({"token": token, "body": {"financialAccountId": account_id,
                "direction": 1, "amount": "5", "occurredOn": "2026-03-01",
                "categoryId": category_id, "counterparty": "Mercado"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, recorded.status, "{}", recorded.body);
        let data = body_of(&recorded)["data"].clone();
        assert_eq!(serde_json::json!("Groceries"), data["categoryName"]);
        assert_eq!(serde_json::json!("Mercado"), data["counterpartyName"]);
        let on_account = data["id"].as_str().unwrap().to_owned();
        let on_card = create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"creditCardId": card_id, "direction": 1, "amount": "7",
                "occurredOn": "2026-03-02", "categoryId": category_id}),
        );

        // Read one by one and listed, each names everything it references.
        let read = |id: &str| {
            let response = call(
                fortuna_api_transactions_by_id_get,
                &serde_json::json!({"token": token, "route": {"id": id}}).to_string(),
            );
            assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
            body_of(&response)["data"].clone()
        };
        assert_eq!(
            expected(Some("Wallet"), None, Some("Mercado")),
            names(&read(&on_account))
        );
        assert_eq!(
            expected(None, Some("Gold card"), None),
            names(&read(&on_card))
        );
        let listed = call(
            fortuna_api_transactions_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        let items = body_of(&listed)["data"]["items"]
            .as_array()
            .unwrap()
            .clone();
        assert_eq!(2, items.len(), "{}", listed.body);
        for item in &items {
            let id = item["id"].as_str().unwrap();
            assert_eq!(names(&read(id)), names(item));
        }

        // Updated: the answer carries the names too, and a deleted category keeps its name.
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_categories_by_id_delete,
                &serde_json::json!({"token": token, "route": {"id": category_id}}).to_string(),
            )
            .status
        );
        let updated = call(
            fortuna_api_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": on_account}, "body": {
                "direction": 1, "amount": "6", "occurredOn": "2026-03-01",
                "categoryId": category_id, "counterparty": "Feira"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
        assert_eq!(
            expected(Some("Wallet"), None, Some("Feira")),
            names(&body_of(&updated)["data"])
        );

        // A recurring rule names its counterparty when defined, read and listed.
        let defined = call(
            fortuna_api_recurring_transactions_post,
            &serde_json::json!({"token": token, "body": {"financialAccountId": account_id,
                "direction": 1, "amount": "5", "categoryId": category_id,
                "counterparty": "Padaria", "frequency": 3, "startsOn": "2026-03-01"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, defined.status, "{}", defined.body);
        assert_eq!("Padaria", body_of(&defined)["data"]["counterpartyName"]);
        let rule_id = body_of(&defined)["data"]["id"].as_str().unwrap().to_owned();
        let rule = call(
            fortuna_api_recurring_transactions_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": rule_id}}).to_string(),
        );
        assert_eq!("Padaria", body_of(&rule)["data"]["counterpartyName"]);
        let rules = call(
            fortuna_api_recurring_transactions_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        assert_eq!(
            "Padaria",
            body_of(&rules)["data"][0]["counterpartyName"],
            "{}",
            rules.body
        );
        stop();
        let _ = std::fs::remove_file(path);
    }
    #[test]
    fn given_recurring_rules_when_answered_then_next_occurrences_follow_the_http_schedule() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account_id = create_account(&token, "0");
        let category_id = test_category(&token);
        let define = |frequency: i64, starts_on: &str, ends_on: Option<&str>| {
            let defined = call(
                fortuna_api_recurring_transactions_post,
                &serde_json::json!({"token": token, "body": {"financialAccountId": account_id,
                    "direction": 1, "amount": "5", "categoryId": category_id,
                    "frequency": frequency, "startsOn": starts_on, "endsOn": ends_on}})
                .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, defined.status, "{}", defined.body);
            body_of(&defined)["data"].clone()
        };
        let dates = |rule: &Value| -> Vec<String> {
            serde_json::from_value(rule["nextOccurrences"].clone()).unwrap()
        };

        // Monthly from the 31st: each date counts from the start, clamped to the month's end,
        // and none falls after the end (#201).
        let monthly = define(2, "2030-01-31", Some("2030-04-30"));
        assert_eq!(
            vec!["2030-01-31", "2030-02-28", "2030-03-31", "2030-04-30"],
            dates(&monthly)
        );
        assert_eq!(
            vec![
                "2030-01-31",
                "2031-01-31",
                "2032-01-31",
                "2033-01-31",
                "2034-01-31"
            ],
            dates(&define(4, "2030-01-31", None))
        );
        assert_eq!(
            vec!["2030-01-31", "2030-04-30", "2030-07-31"],
            dates(&define(3, "2030-01-31", Some("2030-08-01")))
        );

        // Started in the past: five dates from today on, a week apart and on the schedule.
        let weekly = define(1, "2026-01-01", None);
        let today = Utc::now().date_naive();
        let start = NaiveDate::from_ymd_opt(2026, 1, 1).unwrap();
        let next: Vec<NaiveDate> = dates(&weekly)
            .iter()
            .map(|date| NaiveDate::parse_from_str(date, "%Y-%m-%d").unwrap())
            .collect();
        assert_eq!(5, next.len());
        assert!(next[0] >= today && next[0] < today + Duration::days(7));
        for date in &next {
            assert_eq!(0, (*date - start).num_days() % 7);
        }
        assert!(
            next.windows(2)
                .all(|pair| (pair[1] - pair[0]).num_days() == 7)
        );

        // Ended in the past: nothing is due.
        assert!(dates(&define(2, "2026-01-01", Some("2026-02-01"))).is_empty());

        // Read, listed and updated, a rule answers the same dates.
        let id = monthly["id"].as_str().unwrap().to_owned();
        let read = call(
            fortuna_api_recurring_transactions_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": id}}).to_string(),
        );
        assert_eq!(dates(&monthly), dates(&body_of(&read)["data"]));
        let listed = call(
            fortuna_api_recurring_transactions_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        let listed_monthly = body_of(&listed)["data"]
            .as_array()
            .unwrap()
            .iter()
            .find(|rule| rule["id"] == monthly["id"])
            .cloned()
            .unwrap();
        assert_eq!(dates(&monthly), dates(&listed_monthly));
        let updated = call(
            fortuna_api_recurring_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": id}, "body": {
                "direction": 1, "amount": "6", "categoryId": category_id, "frequency": 2,
                "startsOn": "2030-01-31", "endsOn": "2030-02-28"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
        assert_eq!(
            vec!["2030-01-31", "2030-02-28"],
            dates(&body_of(&updated)["data"])
        );
        stop();
        let _ = std::fs::remove_file(path);
    }
    #[test]
    fn given_personal_archives_in_progress_when_shutting_down_then_shutdown_waits_for_them() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let category_id = test_category(&token);
        let account_id = create_account(&token, "0");
        for day in 1..=28 {
            create_owned(
                fortuna_api_transactions_post,
                &token,
                serde_json::json!({"financialAccountId": account_id, "direction": 1,
                    "amount": "1", "occurredOn": format!("2026-02-{day:02}"),
                    "categoryId": category_id, "description": "x".repeat(500)}),
            );
        }
        for _ in 0..4 {
            let queued = call(
                fortuna_api_me_data_export_post,
                &serde_json::json!({"token": token}).to_string(),
            );
            assert_eq!(FORTUNA_STATUS_ACCEPTED, queued.status, "{}", queued.body);
        }

        // Shutdown returns only once every archive it started is written (#201).
        assert_eq!(FORTUNA_STATUS_OK, call(fortuna_shutdown, "{}").status);
        let connection = Connection::open(&path).unwrap();
        let unfinished: i64 = connection
            .query_row(
                "SELECT count(*) FROM native_operation_job WHERE status NOT IN (3, 4)",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(0, unfinished);
        drop(connection);
        let _ = std::fs::remove_file(path);
    }

    #[cfg(single_connection)]
    #[test]
    fn given_single_connection_mode_when_a_personal_archive_is_queued_then_it_is_complete_when_first_polled()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);

        let queued = call(
            fortuna_api_me_data_export_post,
            &serde_json::json!({"token": token}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_ACCEPTED, queued.status, "{}", queued.body);
        let job_id = body_of(&queued)["data"]["jobId"]
            .as_str()
            .unwrap()
            .to_owned();
        let polled = call(
            fortuna_api_me_data_export_by_job_id_get,
            &serde_json::json!({"token": token, "route": {"jobId": job_id}}).to_string(),
        );

        // The job ran inline, on the one connection, before the request returned.
        assert_eq!(3, body_of(&polled)["data"]["status"], "{}", polled.body);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_transactions_when_searched_then_filters_sorting_and_totals_follow_http() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let wallet = create_account(&token, "0");
        let dollars = create_owned(
            fortuna_api_accounts_post,
            &token,
            serde_json::json!({"name": "Dollars", "accountType": 1, "currencyCode": "USD",
                "openingBalance": "0"}),
        );
        let food = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Food"}),
        );
        let fun = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Fun"}),
        );
        let record = |account: &str,
                      direction: i64,
                      amount: &str,
                      on: &str,
                      category: &str,
                      description: &str,
                      counterparty: Option<&str>| {
            create_owned(
                fortuna_api_transactions_post,
                &token,
                serde_json::json!({"financialAccountId": account, "direction": direction,
                    "amount": amount, "occurredOn": on, "categoryId": category,
                    "description": description, "counterparty": counterparty}),
            )
        };
        let market = record(
            &wallet,
            1,
            "10.00",
            "2026-03-01",
            &food,
            "Weekly MARKET",
            Some("Mercado"),
        );
        let salary = record(&wallet, 2, "100", "2026-03-05", &fun, "Salary", None);
        let coffee = record(&dollars, 1, "5", "2026-03-03", &food, "Coffee", None);
        let removed = record(&wallet, 1, "1", "2026-02-01", &food, "Removed", None);
        let route = |id: &str| serde_json::json!({"token": token, "route": {"id": id}}).to_string();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_transactions_by_id_delete, &route(&removed)).status
        );
        let tag = create_owned(
            fortuna_api_tags_post,
            &token,
            serde_json::json!({"name": "Weekly"}),
        );
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_tags_by_tag_id_post,
                &serde_json::json!({"token": token, "route": {"id": market, "tagId": tag}})
                    .to_string(),
            )
            .status
        );
        let mercado = transaction_field(&token, &market, "counterpartyId");

        let search = |query: Value| {
            call(
                fortuna_api_transactions_get,
                &serde_json::json!({"token": token, "query": query}).to_string(),
            )
        };
        let ids = |response: &Response| -> Vec<String> {
            assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
            body_of(response)["data"]["items"]
                .as_array()
                .unwrap()
                .iter()
                .map(|item| item["id"].as_str().unwrap().to_owned())
                .collect()
        };

        // No filter: the live transactions, latest first (#201).
        let all = search(serde_json::json!({}));
        assert_eq!(
            vec![&salary, &coffee, &market],
            ids(&all).iter().collect::<Vec<_>>()
        );
        assert_eq!(3, body_of(&all)["data"]["totalItems"]);
        // Each filter narrows as the HTTP store's does.
        for (query, expected) in [
            (
                serde_json::json!({"From": "2026-03-02", "To": "2026-03-04"}),
                vec![&coffee],
            ),
            (
                serde_json::json!({"FinancialAccountId": dollars}),
                vec![&coffee],
            ),
            (serde_json::json!({"CategoryId": fun}), vec![&salary]),
            (serde_json::json!({"TagId": tag}), vec![&market]),
            (
                serde_json::json!({"CounterpartyId": mercado}),
                vec![&market],
            ),
            (serde_json::json!({"Direction": 2}), vec![&salary]),
            (
                serde_json::json!({"MinimumAmount": "5", "MaximumAmount": "10"}),
                vec![&coffee, &market],
            ),
            (serde_json::json!({"Text": "  market "}), vec![&market]),
            (serde_json::json!({"DeletedOnly": "true"}), vec![&removed]),
            (
                serde_json::json!({"IncludeDeleted": true}),
                vec![&salary, &coffee, &market, &removed],
            ),
            (
                serde_json::json!({"SortBy": "amount", "Descending": "false"}),
                vec![&coffee, &market, &salary],
            ),
            (
                serde_json::json!({"SortBy": "Category", "Descending": false}),
                vec![&coffee, &market, &salary],
            ),
            (
                serde_json::json!({"PageSize": 2, "PageNumber": 2}),
                vec![&market],
            ),
        ] {
            let response = search(query.clone());
            let found = ids(&response);
            let mut found: Vec<&String> = found.iter().collect();
            let mut expected = expected;
            if query.get("SortBy") == Some(&serde_json::json!("Category")) {
                // Food holds two: only the category order is the HTTP host's to keep.
                found[..2].sort();
                expected[..2].sort();
            }
            assert_eq!(expected, found, "{query}");
        }

        // Totals: each currency's live expenses and earnings, and the display figure only once
        // every currency converts.
        let totals = body_of(&all)["data"]["totals"].clone();
        assert_eq!("BRL", totals["displayCurrencyCode"]);
        assert_eq!(false, totals["isFullyConverted"]);
        assert_eq!(
            serde_json::json!([{"baseCurrencyCode": "USD", "quoteCurrencyCode": "BRL"}]),
            totals["missingRates"]
        );
        assert_eq!(Value::Null, totals["displayExpense"]);
        let brl = &totals["byCurrency"][0];
        assert_eq!(
            ("BRL", "10", "100", "90", "10", "100", "90"),
            (
                brl["currencyCode"].as_str().unwrap(),
                brl["expense"].as_str().unwrap(),
                brl["earning"].as_str().unwrap(),
                brl["net"].as_str().unwrap(),
                brl["displayExpense"].as_str().unwrap(),
                brl["displayEarning"].as_str().unwrap(),
                brl["displayNet"].as_str().unwrap(),
            )
        );
        let usd = &totals["byCurrency"][1];
        assert_eq!("USD", usd["currencyCode"]);
        assert_eq!("5", usd["expense"]);
        assert_eq!(Value::Null, usd["displayExpense"]);
        assert_eq!(
            "No exchange rate has ever been stored for this currency pair.",
            usd["unconvertedReason"]
        );
        assert_eq!(
            vec![
                "Transactions retrieved successfully.",
                "Figure returned with unconverted currency groups."
            ],
            body_of(&all)["messages"].as_array().unwrap().clone()
        );

        let rate = call(
            fortuna_api_exchange_rates_post,
            &serde_json::json!({"token": token, "body": {"baseCurrencyCode": "USD",
                "quoteCurrencyCode": "BRL", "rate": "5.12345", "rateDate": "2026-03-01"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, rate.status, "{}", rate.body);
        let converted = search(serde_json::json!({"FigureDate": "2026-03-10"}));
        let totals = body_of(&converted)["data"]["totals"].clone();
        assert_eq!(true, totals["isFullyConverted"], "{}", converted.body);
        assert_eq!(serde_json::json!([]), totals["missingRates"]);
        // 5 USD at 5.12345 is 25.61725, rounded to BRL's cents only in the totals.
        assert_eq!("35.62", totals["displayExpense"]);
        assert_eq!("100", totals["displayEarning"]);
        assert_eq!("64.38", totals["displayNet"]);
        assert_eq!("25.62", totals["byCurrency"][1]["displayExpense"]);
        assert_eq!("5.12345", totals["byCurrency"][1]["appliedRate"]);
        assert_eq!("2026-03-01", totals["byCurrency"][1]["rateDate"]);
        assert_eq!(
            vec!["Transactions retrieved successfully."],
            body_of(&converted)["messages"].as_array().unwrap().clone()
        );
        // Before the rate's date nothing converts; in the display currency USD everything does.
        let early = search(serde_json::json!({"FigureDate": "2026-02-28"}));
        assert_eq!(false, body_of(&early)["data"]["totals"]["isFullyConverted"]);
        let in_dollars = search(serde_json::json!({"DisplayCurrencyCode": " usd ",
            "FinancialAccountId": dollars}));
        assert_eq!(
            "USD",
            body_of(&in_dollars)["data"]["totals"]["displayCurrencyCode"]
        );
        assert_eq!(
            "5",
            body_of(&in_dollars)["data"]["totals"]["displayExpense"]
        );

        // A transaction whose category is deleted is hidden with it, and left out of totals.
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_categories_by_id_delete, &route(&fun)).status
        );
        let without_fun = search(serde_json::json!({}));
        assert_eq!(
            vec![&coffee, &market],
            ids(&without_fun).iter().collect::<Vec<_>>()
        );
        let with_deleted = search(serde_json::json!({"IncludeDeleted": true}));
        assert_eq!(4, ids(&with_deleted).len());
        assert_eq!(
            "0",
            body_of(&with_deleted)["data"]["totals"]["byCurrency"][0]["earning"]
        );

        // Invalid searches are refused with the HTTP validator's messages, in its order.
        for (query, errors) in [
            (
                serde_json::json!({"From": "2026-03-02", "To": "2026-03-01", "SortBy": "Nope"}),
                vec!["From cannot be later than To.", "SortBy is not supported."],
            ),
            (
                serde_json::json!({"MinimumAmount": "-1", "MaximumAmount": "-2"}),
                vec![
                    "MinimumAmount cannot be negative.",
                    "MaximumAmount cannot be negative.",
                    "MinimumAmount cannot be greater than MaximumAmount.",
                ],
            ),
            (
                serde_json::json!({"MinimumAmount": "1.00001", "CategoryId": Uuid::nil()}),
                vec![
                    "CategoryId cannot be empty.",
                    "Amount must contain at most 15 whole and 4 decimal digits.",
                ],
            ),
            (
                serde_json::json!({"Text": "t".repeat(501), "DisplayCurrencyCode": "EURO",
                    "Direction": 3, "PageNumber": 0}),
                vec![
                    "PageNumber must be at least 1.",
                    "Direction must be Expense or Earning.",
                    "Text cannot exceed 500 characters.",
                    "DisplayCurrencyCode must contain three characters.",
                ],
            ),
            (
                serde_json::json!({"From": "yesterday"}),
                vec!["From: The request is invalid."],
            ),
            (
                serde_json::json!({"DisplayCurrencyCode": "XYZ"}),
                vec!["CurrencyCode is not supported."],
            ),
        ] {
            let response = search(query.clone());
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, response.status,
                "{query}: {}",
                response.body
            );
            assert_eq!(
                errors,
                body_of(&response)["errors"].as_array().unwrap().clone(),
                "{query}"
            );
        }
        stop();
        let _ = std::fs::remove_file(path);
    }

    // Transfers (UC-34, UC-35, #200).

    fn routed(token: &str, id: &str) -> String {
        serde_json::json!({"token": token, "route": {"id": id}}).to_string()
    }

    fn record_transfer(token: &str, body: Value) -> Response {
        call(
            fortuna_api_transfers_post,
            &serde_json::json!({"token": token, "body": body}).to_string(),
        )
    }

    fn balance_of(token: &str, account: &str) -> String {
        let response = call(
            fortuna_api_accounts_by_id_balance_get,
            &serde_json::json!({"token": token, "route": {"id": account},
                "query": {"asOf": "2026-12-31"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        body_of(&response)["data"]["balance"]
            .as_str()
            .unwrap()
            .to_owned()
    }

    fn transfer_of(token: &str, id: &str, include_deleted: bool) -> Response {
        call(
            fortuna_api_transfers_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": id},
                "query": {"includeDeleted": include_deleted}})
            .to_string(),
        )
    }

    fn transaction_of(token: &str, id: &str) -> Value {
        let response = call(
            fortuna_api_transactions_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": id},
                "query": {"includeDeleted": true}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        body_of(&response)["data"].clone()
    }

    #[test]
    fn given_two_accounts_when_a_transfer_is_recorded_then_both_legs_move_the_balances_and_stay_out_of_totals()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let origin = create_account(&token, "100");
        let destination = create_account(&token, "5");
        let groceries = test_category(&token);
        create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": origin, "direction": 1, "amount": "10",
                "occurredOn": "2026-03-01", "categoryId": groceries}),
        );

        let recorded = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": origin,
                "destinationFinancialAccountId": destination, "amount": "30.50",
                "occurredOn": "2026-03-02"}),
        );

        assert_eq!(FORTUNA_STATUS_CREATED, recorded.status, "{}", recorded.body);
        let body = body_of(&recorded);
        assert_eq!("Transfer recorded successfully.", body["messages"][0]);
        let data = &body["data"];
        assert_eq!(origin, data["originFinancialAccountId"]);
        assert_eq!(destination, data["destinationFinancialAccountId"]);
        assert_eq!(Value::Null, data["destinationStatementId"]);
        // Exact decimals, published normalized as the core publishes every amount.
        assert_eq!("30.5", data["outboundAmount"]);
        assert_eq!("30.5", data["inboundAmount"]);
        assert_eq!("BRL", data["outboundCurrencyCode"]);
        assert_eq!("BRL", data["inboundCurrencyCode"]);
        assert_eq!(Value::Null, data["appliedRate"]);
        assert_eq!("2026-03-02", data["occurredOn"]);

        let outbound = transaction_of(&token, data["outboundTransactionId"].as_str().unwrap());
        assert_eq!(1, outbound["direction"]);
        assert_eq!(Value::Bool(true), outbound["isTransfer"]);
        assert_eq!("Transfers", outbound["categoryName"]);
        assert_eq!(origin, outbound["financialAccountId"]);
        let inbound = transaction_of(&token, data["inboundTransactionId"].as_str().unwrap());
        assert_eq!(2, inbound["direction"]);
        assert_eq!(Value::Bool(true), inbound["isTransfer"]);
        assert_eq!(destination, inbound["financialAccountId"]);
        assert_eq!(outbound["categoryId"], inbound["categoryId"]);

        // Both balances move (UC-35 step 3 in reverse) ...
        assert_eq!("59.5", balance_of(&token, &origin));
        assert_eq!("35.5", balance_of(&token, &destination));
        // ... but a transfer is neither income nor expense (UC-34 step 4).
        let search = call(
            fortuna_api_transactions_get,
            &serde_json::json!({"token": token, "query": {}}).to_string(),
        );
        let totals = &body_of(&search)["data"]["totals"]["byCurrency"][0];
        assert_eq!("10", totals["expense"]);
        assert_eq!("0", totals["earning"]);

        let read = transfer_of(&token, data["id"].as_str().unwrap(), false);
        assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
        let read = body_of(&read);
        assert_eq!("Transfer retrieved successfully.", read["messages"][0]);
        assert_eq!(
            data["outboundTransactionId"],
            read["data"]["outboundTransactionId"]
        );
        assert_eq!(
            data["inboundTransactionId"],
            read["data"]["inboundTransactionId"]
        );
        assert_eq!(destination, read["data"]["destinationFinancialAccountId"]);
        assert_eq!(Value::Bool(false), read["data"]["isDeleted"]);
        assert_eq!(Value::Bool(false), read["data"]["inboundIsDeleted"]);

        // A second transfer reuses the Transfers category instead of making another.
        let again = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": destination,
                "destinationFinancialAccountId": origin, "amount": "1",
                "occurredOn": "2026-03-03"}),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, again.status, "{}", again.body);
        let transfers_categories: i64 = Connection::open(&path)
            .unwrap()
            .query_row(
                "SELECT count(*) FROM native_offline_record
                 WHERE resource = 'categories' AND json_extract(body_json, '$.name') = 'Transfers'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(1, transfers_categories);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_accounts_in_different_currencies_when_transferring_then_the_applicable_rate_converts_the_inbound_leg()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let reais = create_account(&token, "0");
        let dollars = create_owned(
            fortuna_api_accounts_post,
            &token,
            serde_json::json!({"name": "Dollars", "accountType": 1, "currencyCode": "USD",
                "openingBalance": "0"}),
        );
        let body = serde_json::json!({"originFinancialAccountId": reais,
            "destinationFinancialAccountId": dollars, "amount": "100",
            "occurredOn": "2026-03-10"});

        // UC-34 AF-04: no rate, no transfer.
        let refused = record_transfer(&token, body.clone());
        assert_eq!(FORTUNA_STATUS_CONFLICT, refused.status, "{}", refused.body);
        assert_eq!(
            "No exchange rate is available for the transfer date.",
            body_of(&refused)["errors"][0]
        );
        let connection = Connection::open(&path).unwrap();
        let stored = |resource: &str| -> i64 {
            connection
                .query_row(
                    "SELECT count(*) FROM native_offline_record WHERE resource = ?1",
                    [resource],
                    |row| row.get(0),
                )
                .unwrap()
        };
        assert_eq!(0, stored("transfers"));
        assert_eq!(0, stored("transactions"));

        for (rate, date) in [
            ("0.1", "2026-03-01"),
            ("0.19", "2026-03-09"),
            ("0.5", "2026-03-11"),
        ] {
            let response = call(
                fortuna_api_exchange_rates_post,
                &serde_json::json!({"token": token, "body": {"baseCurrencyCode": "BRL",
                    "quoteCurrencyCode": "USD", "rate": rate, "rateDate": date}})
                .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, response.status, "{}", response.body);
        }

        // UC-34 AF-03: the latest rate on or before the date, rounded to the destination's cents.
        let recorded = record_transfer(&token, body);
        assert_eq!(FORTUNA_STATUS_CREATED, recorded.status, "{}", recorded.body);
        let data = &body_of(&recorded)["data"];
        assert_eq!("100", data["outboundAmount"]);
        assert_eq!("BRL", data["outboundCurrencyCode"]);
        assert_eq!("19", data["inboundAmount"]);
        assert_eq!("USD", data["inboundCurrencyCode"]);
        assert_eq!("0.19", data["appliedRate"]);
        assert_eq!("2026-03-09", data["rateDate"]);
        let inbound = transaction_of(&token, data["inboundTransactionId"].as_str().unwrap());
        assert_eq!("USD", inbound["currencyCode"]);
        assert_eq!("100", inbound["originalAmount"]);
        assert_eq!("BRL", inbound["originalCurrencyCode"]);
        assert_eq!("0.19", inbound["appliedRate"]);
        assert_eq!("2026-03-09", inbound["rateDate"]);

        // A conversion that rounds to nothing is refused.
        let tiny = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": reais,
                "destinationFinancialAccountId": dollars, "amount": "0.01",
                "occurredOn": "2026-03-01"}),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, tiny.status, "{}", tiny.body);
        assert_eq!(
            "The converted amount is too small for the destination currency.",
            body_of(&tiny)["errors"][0]
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_an_invalid_transfer_when_recorded_then_the_http_validation_messages_and_statuses_apply()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = create_account(&token, "0");
        let other = create_account(&token, "0");

        let empty = record_transfer(&token, serde_json::json!({}));
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, empty.status, "{}", empty.body);
        assert_eq!(
            serde_json::json!([
                "OriginFinancialAccountId is required.",
                "Exactly one of DestinationFinancialAccountId or DestinationStatementId is required.",
                "Amount must be greater than zero.",
                "OccurredOn is required."
            ]),
            body_of(&empty)["errors"]
        );

        let invalid = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": account,
                "destinationFinancialAccountId": account, "amount": "1.00001",
                "occurredOn": "2099-01-01", "ownerId": Uuid::new_v4()}),
        );
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, invalid.status,
            "{}",
            invalid.body
        );
        assert_eq!(
            serde_json::json!([
                "Origin and destination financial accounts must be different.",
                "Amount must contain at most 15 whole and 4 decimal digits.",
                "OccurredOn cannot be more than one day in the future.",
                "OwnerId cannot be supplied; ownership is fixed."
            ]),
            body_of(&invalid)["errors"]
        );

        let malformed = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": "nope",
                "destinationFinancialAccountId": other, "amount": "abc",
                "occurredOn": "2026-03-01"}),
        );
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, malformed.status,
            "{}",
            malformed.body
        );

        let both = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": account,
                "destinationFinancialAccountId": other,
                "destinationStatementId": Uuid::new_v4(), "amount": "1",
                "occurredOn": "2026-03-01"}),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, both.status, "{}", both.body);

        // UC-34 AF-02: an account that is not the owner's, or is deleted, is not found.
        let unknown = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": account,
                "destinationFinancialAccountId": Uuid::new_v4(), "amount": "1",
                "occurredOn": "2026-03-01"}),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, unknown.status, "{}", unknown.body);
        assert_eq!(
            "Destination financial account not found.",
            body_of(&unknown)["errors"][0]
        );
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_delete, &routed(&token, &other)).status
        );
        let deleted_origin = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": other,
                "destinationFinancialAccountId": account, "amount": "1",
                "occurredOn": "2026-03-01"}),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, deleted_origin.status);
        assert_eq!(
            "Origin financial account not found.",
            body_of(&deleted_origin)["errors"][0]
        );

        // A statement that is not the owner's is not found either.
        let statement = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": account,
                "destinationStatementId": Uuid::new_v4(), "amount": "1",
                "occurredOn": "2026-03-01"}),
        );
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND, statement.status,
            "{}",
            statement.body
        );
        assert_eq!(
            "Credit card statement not found.",
            body_of(&statement)["errors"][0]
        );

        let connection = Connection::open(&path).unwrap();
        let transfers: i64 = connection
            .query_row(
                "SELECT count(*) FROM native_offline_record WHERE resource IN ('transfers', 'transactions')",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(0, transfers);
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            transfer_of(&token, &Uuid::new_v4().to_string(), true).status
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_a_transfer_when_deleted_and_restored_then_both_legs_follow_together() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let origin = create_account(&token, "100");
        let destination = create_account(&token, "0");
        let recorded = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": origin,
                "destinationFinancialAccountId": destination, "amount": "40",
                "occurredOn": "2026-03-02"}),
        );
        let data = body_of(&recorded)["data"].clone();
        let id = data["id"].as_str().unwrap();
        let outbound = data["outboundTransactionId"].as_str().unwrap();
        let inbound = data["inboundTransactionId"].as_str().unwrap();

        let restore_live = call(
            fortuna_api_transfers_by_id_restore_post,
            &routed(&token, id),
        );
        assert_eq!(
            FORTUNA_STATUS_CONFLICT, restore_live.status,
            "{}",
            restore_live.body
        );
        assert_eq!(
            "Transfer must be soft-deleted before it can be restored.",
            body_of(&restore_live)["errors"][0]
        );

        let deleted = call(fortuna_api_transfers_by_id_delete, &routed(&token, id));
        assert_eq!(FORTUNA_STATUS_OK, deleted.status, "{}", deleted.body);
        let deleted = body_of(&deleted);
        assert_eq!("Transfer deleted successfully.", deleted["messages"][0]);
        assert_eq!(serde_json::json!({"id": id}), deleted["data"]);
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            transfer_of(&token, id, false).status
        );
        let read = body_of(&transfer_of(&token, id, true));
        assert_eq!(Value::Bool(true), read["data"]["isDeleted"]);
        assert_eq!(Value::Bool(true), read["data"]["outboundIsDeleted"]);
        assert_eq!(Value::Bool(true), read["data"]["inboundIsDeleted"]);
        assert_eq!(
            Value::Bool(true),
            transaction_of(&token, outbound)["isDeleted"]
        );
        assert_eq!(
            Value::Bool(true),
            transaction_of(&token, inbound)["isDeleted"]
        );
        assert_eq!("100", balance_of(&token, &origin));
        assert_eq!("0", balance_of(&token, &destination));

        let restored = call(
            fortuna_api_transfers_by_id_restore_post,
            &routed(&token, id),
        );
        assert_eq!(FORTUNA_STATUS_OK, restored.status, "{}", restored.body);
        assert_eq!(
            "Transfer restored successfully.",
            body_of(&restored)["messages"][0]
        );
        let read = body_of(&transfer_of(&token, id, false));
        assert_eq!(Value::Bool(false), read["data"]["isDeleted"]);
        assert_eq!(
            Value::Bool(false),
            transaction_of(&token, outbound)["isDeleted"]
        );
        assert_eq!(
            Value::Bool(false),
            transaction_of(&token, inbound)["isDeleted"]
        );
        assert_eq!("60", balance_of(&token, &origin));

        let missing = call(
            fortuna_api_transfers_by_id_delete,
            &routed(&token, &Uuid::new_v4().to_string()),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, missing.status);
        assert_eq!("Transfer not found.", body_of(&missing)["errors"][0]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_a_transfer_leg_when_changed_or_deleted_directly_then_the_whole_transfer_follows_http()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let origin = create_account(&token, "100");
        let destination = create_account(&token, "0");
        let recorded = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": origin,
                "destinationFinancialAccountId": destination, "amount": "40",
                "occurredOn": "2026-03-02"}),
        );
        let data = body_of(&recorded)["data"].clone();
        let id = data["id"].as_str().unwrap();
        let outbound = data["outboundTransactionId"].as_str().unwrap();
        let inbound = data["inboundTransactionId"].as_str().unwrap();
        let leg = transaction_of(&token, inbound);
        let update = |changes: Value| {
            let mut body = serde_json::json!({"amount": leg["amount"], "direction": 2,
                "occurredOn": "2026-03-02", "categoryId": leg["categoryId"],
                "description": null, "counterparty": null, "tags": []});
            for (key, value) in changes.as_object().unwrap() {
                body[key] = value.clone();
            }
            call(
                fortuna_api_transactions_by_id_put,
                &serde_json::json!({"token": token, "route": {"id": inbound}, "body": body})
                    .to_string(),
            )
        };

        // Only the description, category and tags of a leg may change.
        for change in [
            serde_json::json!({"amount": "41"}),
            serde_json::json!({"direction": 1}),
            serde_json::json!({"occurredOn": "2026-03-03"}),
            serde_json::json!({"counterparty": "Someone"}),
        ] {
            let refused = update(change.clone());
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, refused.status,
                "{change}: {}",
                refused.body
            );
            assert_eq!(
                "A transfer leg permits changes only to Description, CategoryId, and Tags.",
                body_of(&refused)["errors"][0]
            );
        }
        let described = update(serde_json::json!({"amount": "40.00", "description": "Savings"}));
        assert_eq!(FORTUNA_STATUS_OK, described.status, "{}", described.body);
        assert_eq!("Savings", body_of(&described)["data"]["description"]);
        assert_eq!(Value::Bool(true), body_of(&described)["data"]["isTransfer"]);

        // UC-35 AF-01: deleting one leg deletes the other and the transfer.
        let hard_live = call(
            fortuna_api_transactions_by_id_hard_delete,
            &routed(&token, outbound),
        );
        assert_eq!(
            FORTUNA_STATUS_CONFLICT, hard_live.status,
            "{}",
            hard_live.body
        );
        let deleted = call(
            fortuna_api_transactions_by_id_delete,
            &routed(&token, inbound),
        );
        assert_eq!(FORTUNA_STATUS_OK, deleted.status, "{}", deleted.body);
        assert_eq!(
            Value::Bool(true),
            transaction_of(&token, outbound)["isDeleted"]
        );
        assert_eq!(
            Value::Bool(true),
            body_of(&transfer_of(&token, id, true))["data"]["isDeleted"]
        );

        // Restoring one leg restores both, and the transfer.
        let restored = call(
            fortuna_api_transactions_by_id_restore_post,
            &routed(&token, outbound),
        );
        assert_eq!(FORTUNA_STATUS_OK, restored.status, "{}", restored.body);
        assert_eq!(
            Value::Bool(false),
            transaction_of(&token, inbound)["isDeleted"]
        );
        assert_eq!(FORTUNA_STATUS_OK, transfer_of(&token, id, false).status);

        // UC-35 AF-03: a transfer left half-deleted by an earlier version is deleted whole.
        let connection = Connection::open(&path).unwrap();
        connection
            .execute(
                "UPDATE native_offline_record SET is_deleted = 1,
                     body_json = json_set(body_json, '$.isDeleted', json('true'))
                 WHERE public_id = ?1",
                [inbound],
            )
            .unwrap();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_transfers_by_id_delete, &routed(&token, id)).status
        );
        assert_eq!(
            Value::Bool(true),
            transaction_of(&token, outbound)["isDeleted"]
        );

        // Erasing a leg for good erases the transfer and both legs.
        let erased = call(
            fortuna_api_transactions_by_id_hard_delete,
            &routed(&token, outbound),
        );
        assert_eq!(FORTUNA_STATUS_OK, erased.status, "{}", erased.body);
        let remaining: i64 = connection
            .query_row(
                "SELECT count(*) FROM native_offline_record WHERE resource IN ('transfers', 'transactions')",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(0, remaining);
        stop();
        let _ = std::fs::remove_file(path);
    }

    // Credit-card statements (UC-20 … UC-23, #200).

    fn create_card(token: &str, currency: &str) -> String {
        create_owned(
            fortuna_api_credit_cards_post,
            token,
            serde_json::json!({"name": format!("Card {currency}"), "currencyCode": currency,
                "creditLimit": "5000", "closingDay": 5, "dueDay": 15}),
        )
    }

    fn charge(
        token: &str,
        card: &str,
        category: &str,
        direction: i64,
        amount: &str,
        on: &str,
    ) -> String {
        create_owned(
            fortuna_api_transactions_post,
            token,
            serde_json::json!({"creditCardId": card, "direction": direction, "amount": amount,
                "occurredOn": on, "categoryId": category}),
        )
    }

    fn statements_of(token: &str, card: &str, query: Value) -> Response {
        call(
            fortuna_api_credit_cards_by_id_statements_get,
            &serde_json::json!({"token": token, "route": {"id": card}, "query": query}).to_string(),
        )
    }

    fn statement_of(token: &str, id: &str) -> Value {
        let response = call(fortuna_api_statements_by_id_get, &routed(token, id));
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        body_of(&response)["data"].clone()
    }

    fn settle(token: &str, statement: &str, body: Value) -> Response {
        call(
            fortuna_api_statements_by_id_settle_post,
            &serde_json::json!({"token": token, "route": {"id": statement}, "body": body})
                .to_string(),
        )
    }

    #[test]
    fn given_card_charges_when_recorded_then_each_belongs_to_its_billing_cycle_statement() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let early = charge(&token, &card, &category, 1, "100", "2026-03-01");
        let refund = charge(&token, &card, &category, 2, "20", "2026-03-02");
        let later = charge(&token, &card, &category, 1, "7.5", "2026-03-06");

        let early_record = transaction_of(&token, &early);
        let statement = early_record["statementId"].as_str().unwrap().to_owned();
        assert_eq!(Value::Bool(false), early_record["isLateArriving"]);
        assert_eq!(statement, transaction_of(&token, &refund)["statementId"]);
        let next = transaction_of(&token, &later)["statementId"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_ne!(statement, next);

        // Newest period first, by default.
        let listed = statements_of(&token, &card, serde_json::json!({}));
        assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
        let listed = body_of(&listed);
        assert_eq!(
            "Credit card statements listed successfully.",
            listed["messages"][0]
        );
        assert_eq!(2, listed["totalItems"]);
        assert_eq!(next, listed["data"][0]["id"]);
        let first = &listed["data"][1];
        assert_eq!(statement, first["id"]);
        assert_eq!(card, first["creditCardId"]);
        assert_eq!("BRL", first["currencyCode"]);
        assert_eq!("2026-02-06", first["periodStart"]);
        assert_eq!("2026-03-05", first["periodEnd"]);
        assert_eq!("2026-03-05", first["closingDate"]);
        assert_eq!("2026-03-15", first["dueDate"]);
        assert_eq!("Open", first["status"]);
        assert_eq!("80", first["purchaseTotal"]);
        assert_eq!("80", first["amountDue"]);
        assert_eq!("0", first["previousBalance"]);
        assert_eq!(Value::Null, first["settlementTransactionId"]);
        assert_eq!("Expense", first["transactions"][0]["direction"]);
        assert_eq!("Earning", first["transactions"][1]["direction"]);
        assert_eq!(refund, first["transactions"][1]["id"]);

        let read = call(
            fortuna_api_statements_by_id_get,
            &routed(&token, &statement),
        );
        assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
        assert_eq!(
            "Credit card statement retrieved successfully.",
            body_of(&read)["messages"][0]
        );

        // Filtering and sorting as the HTTP list does.
        let ascending = body_of(&statements_of(
            &token,
            &card,
            serde_json::json!({"SortBy": "periodEnd", "Descending": false}),
        ));
        assert_eq!(statement, ascending["data"][0]["id"]);
        let overlapping = body_of(&statements_of(
            &token,
            &card,
            serde_json::json!({"From": "2026-03-10", "To": "2026-03-31", "Status": "Open"}),
        ));
        assert_eq!(1, overlapping["totalItems"]);
        assert_eq!(next, overlapping["data"][0]["id"]);
        let invalid = statements_of(
            &token,
            &card,
            serde_json::json!({"PageNumber": 0, "Status": 9, "From": "2026-04-01",
                "To": "2026-03-01", "SortBy": "nope"}),
        );
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, invalid.status,
            "{}",
            invalid.body
        );
        assert_eq!(
            serde_json::json!([
                "PageNumber must be at least 1.",
                "Status must be Open, Closed or Settled.",
                "From must be on or before To.",
                "SortBy is not supported."
            ]),
            body_of(&invalid)["errors"]
        );
        let unknown_card =
            statements_of(&token, &Uuid::new_v4().to_string(), serde_json::json!({}));
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, unknown_card.status);
        assert_eq!(
            "Credit card not found.",
            body_of(&unknown_card)["errors"][0]
        );
        let unknown = call(
            fortuna_api_statements_by_id_get,
            &routed(&token, &Uuid::new_v4().to_string()),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, unknown.status);
        assert_eq!(
            "Credit card statement not found.",
            body_of(&unknown)["errors"][0]
        );

        // Moving a charge to another cycle moves it to that cycle's statement.
        let moved = call(
            fortuna_api_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": early}, "body": {
                "amount": "100", "direction": 1, "occurredOn": "2026-03-10",
                "categoryId": category, "tags": []}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, moved.status, "{}", moved.body);
        assert_eq!(next, body_of(&moved)["data"]["statementId"]);
        assert_eq!("-20", statement_of(&token, &statement)["purchaseTotal"]);
        assert_eq!("107.5", statement_of(&token, &next)["purchaseTotal"]);
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &routed(&token, &later)
            )
            .status
        );
        assert_eq!("100", statement_of(&token, &next)["purchaseTotal"]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_a_closed_statement_when_settled_then_the_rest_carries_over_and_it_is_frozen() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = create_account(&token, "500");
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let purchase = charge(&token, &card, &category, 1, "80", "2026-03-01");
        charge(&token, &card, &category, 1, "10", "2026-03-06");
        let statement = transaction_of(&token, &purchase)["statementId"]
            .as_str()
            .unwrap()
            .to_owned();
        let payment = serde_json::json!({"financialAccountId": account, "amount": "50",
            "paymentDate": "2026-03-12"});

        let open = settle(&token, &statement, payment.clone());
        assert_eq!(FORTUNA_STATUS_CONFLICT, open.status, "{}", open.body);
        assert_eq!(
            "An open credit card statement must be closed before it can be settled.",
            body_of(&open)["errors"][0]
        );

        let closed = call(
            fortuna_api_statements_by_id_close_post,
            &routed(&token, &statement),
        );
        assert_eq!(FORTUNA_STATUS_OK, closed.status, "{}", closed.body);
        let closed = body_of(&closed);
        assert_eq!(
            "Credit card statement closed successfully.",
            closed["messages"][0]
        );
        assert_eq!("Closed", closed["data"]["status"]);
        assert_eq!("80", closed["data"]["purchaseTotal"]);
        assert_eq!("80", closed["data"]["amountDue"]);
        assert_eq!("2026-03-15", closed["data"]["dueDate"]);

        let invalid = settle(&token, &statement, serde_json::json!({}));
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, invalid.status,
            "{}",
            invalid.body
        );
        assert_eq!(
            serde_json::json!([
                "FinancialAccountId is required.",
                "Amount must be greater than zero.",
                "PaymentDate is required."
            ]),
            body_of(&invalid)["errors"]
        );

        let settled = settle(&token, &statement, payment.clone());
        assert_eq!(FORTUNA_STATUS_OK, settled.status, "{}", settled.body);
        let settled = body_of(&settled);
        assert_eq!(
            "Credit card statement settled successfully.",
            settled["messages"][0]
        );
        let data = &settled["data"];
        assert_eq!(statement, data["id"]);
        assert_eq!("Settled", data["status"]);
        assert_eq!(account, data["financialAccountId"]);
        assert_eq!("50", data["paymentAmount"]);
        assert_eq!("BRL", data["paymentCurrencyCode"]);
        assert_eq!("50", data["appliedAmount"]);
        assert_eq!("BRL", data["creditCardCurrencyCode"]);
        assert_eq!("80", data["statementAmountDue"]);
        assert_eq!("30", data["remainingBalance"]);
        assert_eq!("0", data["creditAmount"]);
        assert_eq!("2026-03-12", data["paymentDate"]);
        let carry = data["carryStatementId"].as_str().unwrap().to_owned();

        // The unpaid rest is the next statement's previous balance.
        let next = statement_of(&token, &carry);
        assert_eq!("2026-03-06", next["periodStart"]);
        assert_eq!("30", next["previousBalance"]);
        assert_eq!("40", next["amountDue"]);
        let read = statement_of(&token, &statement);
        assert_eq!("Settled", read["status"]);
        assert_eq!(
            data["inboundTransactionId"],
            read["settlementTransactionId"]
        );
        assert_eq!("450", balance_of(&token, &account));
        let inbound = transaction_of(&token, data["inboundTransactionId"].as_str().unwrap());
        assert_eq!(card, inbound["creditCardId"]);
        assert_eq!(Value::Bool(true), inbound["isTransfer"]);
        assert_eq!(Value::Null, inbound["statementId"]);
        let transfer = body_of(&transfer_of(
            &token,
            data["transferId"].as_str().unwrap(),
            false,
        ));
        assert_eq!(statement, transfer["data"]["destinationStatementId"]);
        assert_eq!(card, transfer["data"]["destinationCreditCardId"]);
        assert_eq!(
            Value::Null,
            transfer["data"]["destinationFinancialAccountId"]
        );

        let again = settle(&token, &statement, payment);
        assert_eq!(FORTUNA_STATUS_CONFLICT, again.status);
        assert_eq!(
            "The credit card statement is already settled.",
            body_of(&again)["errors"][0]
        );
        let reclosed = call(
            fortuna_api_statements_by_id_close_post,
            &routed(&token, &statement),
        );
        assert_eq!(FORTUNA_STATUS_CONFLICT, reclosed.status);
        assert_eq!(
            "A settled credit card statement is frozen and cannot be recomputed.",
            body_of(&reclosed)["errors"][0]
        );

        // A settled statement's composition is frozen.
        let frozen = "The transaction belongs to a settled statement whose composition is frozen.";
        let deleted = call(
            fortuna_api_transactions_by_id_delete,
            &routed(&token, &purchase),
        );
        assert_eq!(FORTUNA_STATUS_CONFLICT, deleted.status, "{}", deleted.body);
        assert_eq!(frozen, body_of(&deleted)["errors"][0]);
        let update = |amount: &str, description: &str| {
            call(
                fortuna_api_transactions_by_id_put,
                &serde_json::json!({"token": token, "route": {"id": purchase}, "body": {
                    "amount": amount, "direction": 1, "occurredOn": "2026-03-01",
                    "categoryId": category, "description": description, "tags": []}})
                .to_string(),
            )
        };
        let repriced = update("81", "Groceries");
        assert_eq!(
            FORTUNA_STATUS_CONFLICT, repriced.status,
            "{}",
            repriced.body
        );
        assert_eq!(frozen, body_of(&repriced)["errors"][0]);
        assert_eq!(FORTUNA_STATUS_OK, update("80", "Groceries").status);

        // A charge that arrives for a settled cycle goes to the next open statement.
        let late = charge(&token, &card, &category, 1, "5", "2026-03-04");
        let late = transaction_of(&token, &late);
        assert_eq!(carry, late["statementId"]);
        assert_eq!(Value::Bool(true), late["isLateArriving"]);

        // UC-35 AF-02: the payment cannot be deleted while the statement stays settled.
        let transfer_id = data["transferId"].as_str().unwrap();
        let refused = call(
            fortuna_api_transfers_by_id_delete,
            &routed(&token, transfer_id),
        );
        assert_eq!(FORTUNA_STATUS_CONFLICT, refused.status, "{}", refused.body);
        assert_eq!(
            "The transfer settled a statement whose composition is frozen.",
            body_of(&refused)["errors"][0]
        );
        let leg = call(
            fortuna_api_transactions_by_id_delete,
            &routed(&token, data["outboundTransactionId"].as_str().unwrap()),
        );
        assert_eq!(FORTUNA_STATUS_CONFLICT, leg.status);
        assert_eq!(frozen, body_of(&leg)["errors"][0]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_a_transfer_to_a_statement_when_recorded_then_it_pays_the_statement_as_settling_does() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = create_account(&token, "500");
        let dollars = create_owned(
            fortuna_api_accounts_post,
            &token,
            serde_json::json!({"name": "Dollars", "accountType": 1, "currencyCode": "USD",
                "openingBalance": "100"}),
        );
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let purchase = charge(&token, &card, &category, 1, "80", "2026-03-01");
        let statement = transaction_of(&token, &purchase)["statementId"]
            .as_str()
            .unwrap()
            .to_owned();
        let pay = |from: &str, amount: &str, to: &str| {
            record_transfer(
                &token,
                serde_json::json!({"originFinancialAccountId": from,
                    "destinationStatementId": to, "amount": amount,
                    "occurredOn": "2026-03-12"}),
            )
        };

        let open = pay(&account, "80", &statement);
        assert_eq!(FORTUNA_STATUS_CONFLICT, open.status, "{}", open.body);
        assert_eq!(
            "An open credit card statement must be closed before it can be settled.",
            body_of(&open)["errors"][0]
        );
        let unknown = pay(&account, "80", &Uuid::new_v4().to_string());
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, unknown.status);
        assert_eq!(
            "Credit card statement not found.",
            body_of(&unknown)["errors"][0]
        );

        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_statements_by_id_close_post,
                &routed(&token, &statement)
            )
            .status
        );
        let no_rate = pay(&dollars, "20", &statement);
        assert_eq!(FORTUNA_STATUS_CONFLICT, no_rate.status, "{}", no_rate.body);
        assert_eq!(
            "No exchange rate is available for the statement payment date.",
            body_of(&no_rate)["errors"][0]
        );

        // Paying more than is due leaves a credit and carries nothing.
        let paid = pay(&account, "100", &statement);
        assert_eq!(FORTUNA_STATUS_CREATED, paid.status, "{}", paid.body);
        let paid = body_of(&paid);
        assert_eq!("Transfer recorded successfully.", paid["messages"][0]);
        assert_eq!(statement, paid["data"]["destinationStatementId"]);
        assert_eq!(Value::Null, paid["data"]["destinationFinancialAccountId"]);
        assert_eq!(account, paid["data"]["originFinancialAccountId"]);
        assert_eq!("100", paid["data"]["outboundAmount"]);
        assert_eq!("100", paid["data"]["inboundAmount"]);
        let read = statement_of(&token, &statement);
        assert_eq!("Settled", read["status"]);
        assert_eq!(
            paid["data"]["inboundTransactionId"],
            read["settlementTransactionId"]
        );
        assert_eq!(
            1,
            body_of(&statements_of(&token, &card, serde_json::json!({})))["totalItems"]
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_card_charges_stored_by_an_earlier_version_when_initialized_then_they_are_assigned_once()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let purchase = charge(&token, &card, &category, 1, "12", "2026-03-01");
        stop();
        // What earlier versions stored: a card charge with no statement, and no statements.
        let connection = Connection::open(&path).unwrap();
        connection
            .execute_batch(
                "DELETE FROM native_offline_record WHERE resource = 'statements';
                 UPDATE native_offline_record
                    SET body_json = json_remove(body_json, '$.statementId', '$.isLateArriving')
                  WHERE resource = 'transactions';
                 DELETE FROM native_schema_migration WHERE version = 7;",
            )
            .unwrap();

        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
        let token = token_from(&call(
            fortuna_api_local_accounts_authenticate_post,
            r#"{"name":"Local User","secret":"correct-horse-battery-staple"}"#,
        ));
        let assigned = transaction_of(&token, &purchase);
        let statement = assigned["statementId"].as_str().unwrap();
        assert_eq!("12", statement_of(&token, statement)["purchaseTotal"]);
        let migrated: bool = connection
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = 7)",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert!(migrated);
        stop();
        let _ = std::fs::remove_file(path);
    }

    // Installment plans (UC-36, #200).

    fn record_plan(token: &str, body: Value) -> Response {
        call(
            fortuna_api_installment_plans_post,
            &serde_json::json!({"token": token, "body": body}).to_string(),
        )
    }

    fn plan_of(token: &str, id: &str, include_deleted: bool) -> Response {
        call(
            fortuna_api_installment_plans_by_id_get,
            &serde_json::json!({"token": token, "route": {"id": id},
                "query": {"includeDeleted": include_deleted}})
            .to_string(),
        )
    }

    #[test]
    fn given_a_purchase_when_split_into_installments_then_each_goes_to_the_next_billing_cycle() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let category = test_category(&token);

        let recorded = record_plan(
            &token,
            serde_json::json!({"creditCardId": card, "categoryId": category,
                "totalAmount": "100", "installmentCount": 3, "purchasedOn": "2026-01-31",
                "counterparty": "Appliance store"}),
        );

        assert_eq!(FORTUNA_STATUS_CREATED, recorded.status, "{}", recorded.body);
        let body = body_of(&recorded);
        assert_eq!(
            "Installment plan recorded successfully.",
            body["messages"][0]
        );
        let data = &body["data"];
        assert_eq!(card, data["creditCardId"]);
        assert_eq!("100", data["totalAmount"]);
        assert_eq!(3, data["installmentCount"]);
        assert_eq!("BRL", data["currencyCode"]);
        assert_eq!("2026-01-31", data["purchasedOn"]);
        assert_eq!(Value::Null, data["originalTotalAmount"]);
        let installments = data["installments"].as_array().unwrap();
        // The first installment takes the rounding remainder.
        let amounts: Vec<&str> = installments
            .iter()
            .map(|installment| installment["amount"].as_str().unwrap())
            .collect();
        assert_eq!(vec!["33.34", "33.33", "33.33"], amounts);
        let dates: Vec<&str> = installments
            .iter()
            .map(|installment| installment["occurredOn"].as_str().unwrap())
            .collect();
        // Each one month on, clamped to a short month.
        assert_eq!(vec!["2026-01-31", "2026-02-28", "2026-03-31"], dates);
        let statements: std::collections::HashSet<&str> = installments
            .iter()
            .map(|installment| installment["statementId"].as_str().unwrap())
            .collect();
        assert_eq!(3, statements.len());
        assert_eq!(1, installments[0]["number"]);
        assert_eq!(Value::Bool(false), installments[0]["isLateArriving"]);

        let first = transaction_of(&token, installments[0]["transactionId"].as_str().unwrap());
        assert_eq!(data["id"], first["installmentPlanId"]);
        assert_eq!(1, first["installmentNumber"]);
        assert_eq!("Appliance store", first["counterpartyName"]);
        assert_eq!(1, first["direction"]);
        assert_eq!(
            "33.34",
            statement_of(&token, installments[0]["statementId"].as_str().unwrap())["purchaseTotal"]
        );

        let read = plan_of(&token, data["id"].as_str().unwrap(), false);
        assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
        let read = body_of(&read);
        assert_eq!(
            "Installment plan retrieved successfully.",
            read["messages"][0]
        );
        assert_eq!(Value::Bool(false), read["data"]["isDeleted"]);
        assert_eq!(
            Value::Bool(false),
            read["data"]["installments"][2]["isDeleted"]
        );

        // A purchase late in a cycle whose next month is short stays one cycle on: closing on
        // the 28th, the 30 January purchase closes on 28 February, so the next installment
        // falls on 1 March rather than 28 February.
        let late_closing = create_owned(
            fortuna_api_credit_cards_post,
            &token,
            serde_json::json!({"name": "Late closing", "currencyCode": "BRL",
                "creditLimit": "5000", "closingDay": 28, "dueDay": 10}),
        );
        let clamped = record_plan(
            &token,
            serde_json::json!({"creditCardId": late_closing, "categoryId": category,
                "totalAmount": "20", "installmentCount": 2, "purchasedOn": "2026-01-30"}),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, clamped.status, "{}", clamped.body);
        assert_eq!(
            "2026-03-01",
            body_of(&clamped)["data"]["installments"][1]["occurredOn"]
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_an_installment_plan_request_when_refused_then_the_http_messages_and_statuses_apply() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let plan = |changes: Value| {
            let mut body = serde_json::json!({"creditCardId": card, "categoryId": category,
                "totalAmount": "10", "installmentCount": 3, "purchasedOn": "2026-01-10"});
            for (key, value) in changes.as_object().unwrap() {
                body[key] = value.clone();
            }
            record_plan(&token, body)
        };

        let empty = record_plan(&token, serde_json::json!({}));
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, empty.status, "{}", empty.body);
        assert_eq!(
            serde_json::json!([
                "CreditCardId is required.",
                "CategoryId is required.",
                "TotalAmount must be greater than zero.",
                "InstallmentCount must be at least two.",
                "PurchasedOn is required."
            ]),
            body_of(&empty)["errors"]
        );
        let invalid = plan(serde_json::json!({"totalAmount": "1.00001",
            "purchasedOn": "2099-01-01", "currencyCode": "US",
            "counterparty": "x".repeat(201), "ownerId": Uuid::new_v4()}));
        assert_eq!(
            serde_json::json!([
                "TotalAmount must contain at most 15 whole and 4 decimal digits.",
                "PurchasedOn cannot be more than one day in the future.",
                "CurrencyCode must contain three letters.",
                "Counterparty cannot exceed 200 characters.",
                "OwnerId cannot be supplied; ownership is fixed."
            ]),
            body_of(&invalid)["errors"]
        );

        let refusals = [
            (
                serde_json::json!({"creditCardId": Uuid::new_v4()}),
                FORTUNA_STATUS_NOT_FOUND,
                "Credit card not found.",
            ),
            (
                serde_json::json!({"categoryId": Uuid::new_v4()}),
                FORTUNA_STATUS_NOT_FOUND,
                "Category not found.",
            ),
            (
                serde_json::json!({"currencyCode": "XYZ"}),
                FORTUNA_STATUS_BAD_REQUEST,
                "Currency is not supported.",
            ),
            (
                serde_json::json!({"currencyCode": "usd"}),
                FORTUNA_STATUS_CONFLICT,
                "No exchange rate is available for the purchase date.",
            ),
            (
                serde_json::json!({"totalAmount": "0.02"}),
                FORTUNA_STATUS_BAD_REQUEST,
                "The total is too small to create positive installments.",
            ),
        ];
        for (changes, status, error) in refusals {
            let refused = plan(changes.clone());
            assert_eq!(status, refused.status, "{changes}: {}", refused.body);
            assert_eq!(error, body_of(&refused)["errors"][0], "{changes}");
        }
        let connection = Connection::open(&path).unwrap();
        let stored: i64 = connection
            .query_row(
                "SELECT count(*) FROM native_offline_record
                 WHERE resource IN ('installment-plans', 'transactions')",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(0, stored);

        // In another currency each installment is converted at the purchase date's rate.
        let rate = call(
            fortuna_api_exchange_rates_post,
            &serde_json::json!({"token": token, "body": {"baseCurrencyCode": "USD",
                "quoteCurrencyCode": "BRL", "rate": "5", "rateDate": "2026-01-01"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, rate.status, "{}", rate.body);
        let converted = plan(serde_json::json!({"currencyCode": "USD"}));
        assert_eq!(
            FORTUNA_STATUS_CREATED, converted.status,
            "{}",
            converted.body
        );
        let data = &body_of(&converted)["data"];
        assert_eq!("50", data["totalAmount"]);
        assert_eq!("BRL", data["currencyCode"]);
        assert_eq!("10", data["originalTotalAmount"]);
        assert_eq!("USD", data["originalCurrencyCode"]);
        assert_eq!("5", data["appliedRate"]);
        assert_eq!("2026-01-01", data["rateDate"]);
        assert_eq!("16.68", data["installments"][0]["amount"]);
        assert_eq!("3.34", data["installments"][0]["originalAmount"]);
        assert_eq!("3.33", data["installments"][2]["originalAmount"]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_an_installment_plan_when_deleted_or_changed_then_its_installments_follow_together() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = create_account(&token, "1000");
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let recorded = record_plan(
            &token,
            serde_json::json!({"creditCardId": card, "categoryId": category,
                "totalAmount": "90", "installmentCount": 3, "purchasedOn": "2026-01-10"}),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, recorded.status, "{}", recorded.body);
        let data = body_of(&recorded)["data"].clone();
        let id = data["id"].as_str().unwrap();
        let installment = |index: usize| {
            data["installments"][index]["transactionId"]
                .as_str()
                .unwrap()
                .to_owned()
        };
        let first_statement = data["installments"][0]["statementId"]
            .as_str()
            .unwrap()
            .to_owned();

        let restore_live = call(
            fortuna_api_installment_plans_by_id_restore_post,
            &routed(&token, id),
        );
        assert_eq!(
            FORTUNA_STATUS_CONFLICT, restore_live.status,
            "{}",
            restore_live.body
        );
        assert_eq!(
            "Installment plan must be soft-deleted before it can be restored.",
            body_of(&restore_live)["errors"][0]
        );

        let deleted = call(
            fortuna_api_installment_plans_by_id_delete,
            &routed(&token, id),
        );
        assert_eq!(FORTUNA_STATUS_OK, deleted.status, "{}", deleted.body);
        let deleted = body_of(&deleted);
        assert_eq!(
            "Installment plan deleted successfully.",
            deleted["messages"][0]
        );
        assert_eq!(serde_json::json!({"id": id}), deleted["data"]);
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, plan_of(&token, id, false).status);
        let read = body_of(&plan_of(&token, id, true));
        assert_eq!(Value::Bool(true), read["data"]["isDeleted"]);
        assert_eq!(
            Value::Bool(true),
            read["data"]["installments"][1]["isDeleted"]
        );
        assert_eq!("0", statement_of(&token, &first_statement)["purchaseTotal"]);

        let restored = call(
            fortuna_api_installment_plans_by_id_restore_post,
            &routed(&token, id),
        );
        assert_eq!(FORTUNA_STATUS_OK, restored.status, "{}", restored.body);
        assert_eq!(
            "Installment plan restored successfully.",
            body_of(&restored)["messages"][0]
        );
        assert_eq!(
            Value::Bool(false),
            transaction_of(&token, &installment(2))["isDeleted"]
        );

        // An installment keeps its amount, direction and date.
        let update = |changes: Value| {
            let mut body = serde_json::json!({"amount": "30", "direction": 1,
                "occurredOn": data["installments"][1]["occurredOn"], "categoryId": category,
                "tags": []});
            for (key, value) in changes.as_object().unwrap() {
                body[key] = value.clone();
            }
            call(
                fortuna_api_transactions_by_id_put,
                &serde_json::json!({"token": token, "route": {"id": installment(1)},
                    "body": body})
                .to_string(),
            )
        };
        let repriced = update(serde_json::json!({"amount": "31"}));
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, repriced.status,
            "{}",
            repriced.body
        );
        assert_eq!(
            "An installment permits changes only to Description, CategoryId, Counterparty, and Tags.",
            body_of(&repriced)["errors"][0]
        );
        for change in [
            serde_json::json!({"direction": 2}),
            serde_json::json!({"occurredOn": "2026-02-01"}),
        ] {
            let refused = update(change.clone());
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, refused.status,
                "{change}: {}",
                refused.body
            );
        }
        let renamed = update(serde_json::json!({"counterparty": "Store", "description": "TV"}));
        assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
        assert_eq!("TV", body_of(&renamed)["data"]["description"]);
        let kept = transaction_of(&token, &installment(1));
        assert_eq!(id, kept["installmentPlanId"]);
        assert_eq!(2, kept["installmentNumber"]);

        // Deleting one installment deletes the plan with all of them.
        let one = call(
            fortuna_api_transactions_by_id_delete,
            &routed(&token, &installment(1)),
        );
        assert_eq!(FORTUNA_STATUS_OK, one.status, "{}", one.body);
        assert_eq!(
            Value::Bool(true),
            transaction_of(&token, &installment(0))["isDeleted"]
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, plan_of(&token, id, false).status);
        let back = call(
            fortuna_api_transactions_by_id_restore_post,
            &routed(&token, &installment(2)),
        );
        assert_eq!(FORTUNA_STATUS_OK, back.status, "{}", back.body);
        assert_eq!(FORTUNA_STATUS_OK, plan_of(&token, id, false).status);

        // Once a statement holding an installment is settled, the plan is frozen.
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_statements_by_id_close_post,
                &routed(&token, &first_statement)
            )
            .status
        );
        let settled = settle(
            &token,
            &first_statement,
            serde_json::json!({"financialAccountId": account, "amount": "30",
                "paymentDate": "2026-02-10"}),
        );
        assert_eq!(FORTUNA_STATUS_OK, settled.status, "{}", settled.body);
        let frozen = call(
            fortuna_api_installment_plans_by_id_delete,
            &routed(&token, id),
        );
        assert_eq!(FORTUNA_STATUS_CONFLICT, frozen.status, "{}", frozen.body);
        assert_eq!(
            "An installment belongs to a settled statement whose composition is frozen.",
            body_of(&frozen)["errors"][0]
        );
        let frozen_leg = call(
            fortuna_api_transactions_by_id_delete,
            &routed(&token, &installment(2)),
        );
        assert_eq!(FORTUNA_STATUS_CONFLICT, frozen_leg.status);
        assert_eq!(
            "The transaction belongs to a settled statement whose composition is frozen.",
            body_of(&frozen_leg)["errors"][0]
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_a_deleted_installment_plan_when_an_installment_is_erased_then_the_plan_goes_with_it() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let recorded = record_plan(
            &token,
            serde_json::json!({"creditCardId": card, "categoryId": category,
                "totalAmount": "10", "installmentCount": 2, "purchasedOn": "2026-01-10"}),
        );
        let data = body_of(&recorded)["data"].clone();
        let id = data["id"].as_str().unwrap();
        let installment = data["installments"][1]["transactionId"].as_str().unwrap();

        let live = call(
            fortuna_api_transactions_by_id_hard_delete,
            &routed(&token, installment),
        );
        assert_eq!(FORTUNA_STATUS_CONFLICT, live.status, "{}", live.body);
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_installment_plans_by_id_delete,
                &routed(&token, id)
            )
            .status
        );
        let erased = call(
            fortuna_api_transactions_by_id_hard_delete,
            &routed(&token, installment),
        );
        assert_eq!(FORTUNA_STATUS_OK, erased.status, "{}", erased.body);
        let remaining: i64 = Connection::open(&path)
            .unwrap()
            .query_row(
                "SELECT count(*) FROM native_offline_record
                 WHERE resource IN ('installment-plans', 'transactions')",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(0, remaining);
        stop();
        let _ = std::fs::remove_file(path);
    }

    // Recurring materialization (UC-38, #200).

    fn materialize(token: &str, body: Value) -> Response {
        call(
            fortuna_api_recurring_transactions_materialize_post,
            &serde_json::json!({"token": token, "body": body}).to_string(),
        )
    }

    fn rule_result<'a>(run: &'a Value, rule: &str) -> &'a Value {
        run["data"]["rules"]
            .as_array()
            .unwrap()
            .iter()
            .find(|result| result["ruleId"] == rule)
            .unwrap()
    }

    #[test]
    fn given_due_recurring_rules_when_materialized_then_each_occurrence_is_recorded_once() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let today = chrono::Utc::now().date_naive();
        let day = |offset: i64| (today + chrono::Duration::days(offset)).to_string();
        let account = create_account(&token, "1000");
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let rule = |body: Value| {
            let mut rule = serde_json::json!({"categoryId": category, "direction": 1,
                "amount": "50", "frequency": 1});
            for (key, value) in body.as_object().unwrap() {
                rule[key] = value.clone();
            }
            create_owned(fortuna_api_recurring_transactions_post, &token, rule)
        };
        let weekly = rule(
            serde_json::json!({"financialAccountId": account, "startsOn": day(-14),
            "description": "Membership", "counterparty": "Gym"}),
        );
        let once = rule(
            serde_json::json!({"creditCardId": card, "startsOn": day(-7),
            "endsOn": day(-7)}),
        );
        let future = rule(serde_json::json!({"financialAccountId": account,
            "startsOn": day(10)}));
        let other_account = create_account(&token, "0");
        let orphaned = rule(serde_json::json!({"financialAccountId": other_account,
            "startsOn": day(-7)}));
        let deleted = call(
            fortuna_api_accounts_by_id_delete,
            &routed(&token, &other_account),
        );
        assert_eq!(FORTUNA_STATUS_OK, deleted.status, "{}", deleted.body);

        let owned = materialize(&token, serde_json::json!({"ownerId": Uuid::new_v4()}));
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, owned.status, "{}", owned.body);
        assert_eq!(
            "OwnerId cannot be supplied; ownership is fixed.",
            body_of(&owned)["errors"][0]
        );

        let run = materialize(&token, serde_json::json!({}));
        assert_eq!(FORTUNA_STATUS_OK, run.status, "{}", run.body);
        let run = body_of(&run);
        assert_eq!(
            "Recurring transactions materialized successfully.",
            run["messages"][0]
        );
        assert_eq!(today.to_string(), run["data"]["materializedThrough"]);
        assert_eq!(4, run["data"]["createdCount"]);
        assert_eq!(0, run["data"]["possibleDuplicateCount"]);
        // A rule that has not started yet is not part of the run.
        assert_eq!(3, run["data"]["rules"].as_array().unwrap().len());
        assert!(
            run["data"]["rules"]
                .as_array()
                .unwrap()
                .iter()
                .all(|result| result["ruleId"] != future.as_str())
        );

        let weekly_result = rule_result(&run, &weekly);
        assert_eq!(3, weekly_result["createdCount"]);
        assert_eq!(Value::Bool(false), weekly_result["isComplete"]);
        assert_eq!(Value::Null, weekly_result["skipReason"]);
        let dates: Vec<&str> = weekly_result["occurrences"]
            .as_array()
            .unwrap()
            .iter()
            .map(|occurrence| occurrence["occurredOn"].as_str().unwrap())
            .collect();
        assert_eq!(vec![day(-14), day(-7), day(0)], dates);
        let first = &weekly_result["occurrences"][0];
        assert_eq!(Value::Bool(false), first["isPossibleDuplicate"]);
        assert_eq!(Value::Null, first["error"]);
        let transaction = transaction_of(&token, first["transactionId"].as_str().unwrap());
        assert_eq!(weekly, transaction["recurringTransactionId"]);
        assert_eq!("50", transaction["amount"]);
        assert_eq!("BRL", transaction["currencyCode"]);
        assert_eq!("Membership", transaction["description"]);
        assert_eq!("Gym", transaction["counterpartyName"]);
        assert_eq!(category, transaction["categoryId"]);
        assert_eq!(account, transaction["financialAccountId"]);
        assert_eq!(Value::Bool(false), transaction["isPossibleDuplicate"]);

        let once_result = rule_result(&run, &once);
        assert_eq!(1, once_result["createdCount"]);
        assert_eq!(Value::Bool(true), once_result["isComplete"]);
        let card_charge = transaction_of(
            &token,
            once_result["occurrences"][0]["transactionId"]
                .as_str()
                .unwrap(),
        );
        assert!(card_charge["statementId"].is_string(), "{card_charge}");

        let orphaned_result = rule_result(&run, &orphaned);
        assert_eq!("FinancialAccountDeleted", orphaned_result["skipReason"]);
        assert_eq!(0, orphaned_result["createdCount"]);
        assert_eq!(serde_json::json!([]), orphaned_result["occurrences"]);

        let read = call(
            fortuna_api_recurring_transactions_by_id_get,
            &routed(&token, &weekly),
        );
        let read = body_of(&read);
        assert_eq!(today.to_string(), read["data"]["lastMaterializedOn"]);
        assert_eq!(day(7), read["data"]["nextOccurrences"][0]);

        // A deleted occurrence is not recreated, and a second run records nothing new.
        let removed = call(
            fortuna_api_transactions_by_id_delete,
            &routed(&token, first["transactionId"].as_str().unwrap()),
        );
        assert_eq!(FORTUNA_STATUS_OK, removed.status, "{}", removed.body);
        let again = body_of(&materialize(&token, serde_json::json!({})));
        assert_eq!(0, again["data"]["createdCount"]);
        assert_eq!(
            serde_json::json!([]),
            rule_result(&again, &weekly)["occurrences"]
        );

        // Clients cannot set what only materialization sets.
        let forged = call(
            fortuna_api_recurring_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": weekly},
                "body": {"financialAccountId": account, "categoryId": category,
                    "direction": 1, "amount": "50", "frequency": 1, "startsOn": day(-14),
                    "lastMaterializedOn": day(-14)}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, forged.status, "{}", forged.body);
        assert_eq!(
            today.to_string(),
            body_of(&forged)["data"]["lastMaterializedOn"]
        );
        let manual = create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account, "direction": 1, "amount": "1",
                "occurredOn": day(0), "currencyCode": "BRL", "categoryId": category,
                "recurringTransactionId": weekly, "isPossibleDuplicate": true}),
        );
        let manual = transaction_of(&token, &manual);
        assert_eq!(Value::Null, manual["recurringTransactionId"]);
        assert_eq!(Value::Bool(false), manual["isPossibleDuplicate"]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_an_imported_twin_when_an_occurrence_is_materialized_then_it_is_flagged_as_a_possible_duplicate()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let today = chrono::Utc::now().date_naive().to_string();
        let account = create_account(&token, "1000");
        let category = test_category(&token);
        let twin = create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account, "direction": 1, "amount": "50",
                "occurredOn": today, "currencyCode": "BRL", "categoryId": category}),
        );
        // The native core imports nothing yet: the twin is marked as imported from a workbook.
        Connection::open(&path)
            .unwrap()
            .execute(
                "UPDATE native_offline_record SET body_json = json_set(body_json, '$.sourceType', 3)
                 WHERE public_id = ?1",
                [&twin],
            )
            .unwrap();
        let rule = create_owned(
            fortuna_api_recurring_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account, "categoryId": category,
                "direction": 1, "amount": "50", "frequency": 2, "startsOn": today}),
        );

        // A manual twin is not a duplicate; this rule also has occurrences left before it ends.
        let in_month = chrono::Utc::now().date_naive() + chrono::Duration::days(40);
        let manual = create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account, "direction": 1, "amount": "60",
                "occurredOn": today, "currencyCode": "BRL", "categoryId": category}),
        );
        // Marked manual explicitly, as the HTTP host stores one.
        Connection::open(&path)
            .unwrap()
            .execute(
                "UPDATE native_offline_record SET body_json = json_set(body_json, '$.sourceType', 1)
                 WHERE public_id = ?1",
                [&manual],
            )
            .unwrap();
        let ending = create_owned(
            fortuna_api_recurring_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": account, "categoryId": category,
                "direction": 1, "amount": "60", "frequency": 2, "startsOn": today,
                "endsOn": in_month.to_string()}),
        );

        let run = body_of(&materialize(&token, serde_json::json!({})));

        assert_eq!(1, run["data"]["possibleDuplicateCount"]);
        let ending_result = rule_result(&run, &ending);
        assert_eq!(Value::Bool(false), ending_result["isComplete"]);
        assert_eq!(
            Value::Bool(false),
            ending_result["occurrences"][0]["isPossibleDuplicate"]
        );
        let occurrence = &rule_result(&run, &rule)["occurrences"][0];
        assert_eq!(Value::Bool(true), occurrence["isPossibleDuplicate"]);
        assert_eq!(
            Value::Bool(true),
            transaction_of(&token, occurrence["transactionId"].as_str().unwrap())["isPossibleDuplicate"]
        );

        // A run stopped before its marker moved does not record an occurrence twice.
        Connection::open(&path)
            .unwrap()
            .execute(
                "UPDATE native_offline_record
                 SET body_json = json_remove(body_json, '$.lastMaterializedOn')
                 WHERE public_id = ?1",
                [&rule],
            )
            .unwrap();
        let rerun = body_of(&materialize(&token, serde_json::json!({})));
        assert_eq!(0, rerun["data"]["createdCount"]);
        assert_eq!(
            serde_json::json!([]),
            rule_result(&rerun, &rule)["occurrences"]
        );
        let read = call(
            fortuna_api_recurring_transactions_by_id_get,
            &routed(&token, &rule),
        );
        assert_eq!(today, body_of(&read)["data"]["lastMaterializedOn"]);
        stop();
        let _ = std::fs::remove_file(path);
    }
    // Budget consumption and goal progress (UC-49, UC-51, #200).

    fn consumption(token: &str, budget: &str, period_start: Option<&str>) -> Response {
        let mut request = serde_json::json!({"token": token, "route": {"id": budget}});
        if let Some(period_start) = period_start {
            request["query"] = serde_json::json!({"periodStart": period_start});
        }
        call(
            fortuna_api_budgets_by_id_consumption_get,
            &request.to_string(),
        )
    }

    fn expense(token: &str, account: &str, category: &str, amount: &str, on: &str) -> String {
        create_owned(
            fortuna_api_transactions_post,
            token,
            serde_json::json!({"financialAccountId": account, "direction": 1, "amount": amount,
                "occurredOn": on, "categoryId": category, "tags": []}),
        )
    }

    fn account_in(token: &str, name: &str, currency: &str, opening: &str) -> String {
        create_owned(
            fortuna_api_accounts_post,
            token,
            serde_json::json!({"name": name, "accountType": 1, "currencyCode": currency,
                "openingBalance": opening}),
        )
    }

    fn rate(token: &str, base: &str, quote: &str, rate: &str, on: &str) {
        let stored = call(
            fortuna_api_exchange_rates_post,
            &serde_json::json!({"token": token, "body": {"baseCurrencyCode": base,
                "quoteCurrencyCode": quote, "rate": rate, "rateDate": on}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, stored.status, "{}", stored.body);
    }

    #[test]
    fn given_a_budget_when_its_consumption_is_asked_then_covered_expenses_of_the_period_are_converted_and_summed()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let wallet = account_in(&token, "Wallet", "BRL", "1000");
        let dollars = account_in(&token, "Dollars", "USD", "1000");
        let food = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Food"}),
        );
        let groceries = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Groceries", "parentId": food}),
        );
        let other = test_category(&token);
        rate(&token, "USD", "BRL", "5", "2026-02-01");
        let budget = create_owned(
            fortuna_api_budgets_post,
            &token,
            serde_json::json!({"amount": "100", "currencyCode": "BRL", "periodType": 1,
                "periodStart": "2026-01-31", "includeDescendants": true,
                "categoryIds": [food]}),
        );
        // The period containing 10 March counts from the anchor: 28 February to 30 March.
        expense(&token, &wallet, &groceries, "30", "2026-03-05");
        expense(&token, &wallet, &food, "50", "2026-02-28");
        expense(&token, &dollars, &food, "10", "2026-03-01");
        expense(&token, &wallet, &food, "1000", "2026-03-31");
        expense(&token, &wallet, &food, "1000", "2026-02-27");
        expense(&token, &wallet, &other, "1000", "2026-03-05");
        create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": wallet, "direction": 2, "amount": "1000",
                "occurredOn": "2026-03-05", "categoryId": food, "tags": []}),
        );
        let deleted = expense(&token, &wallet, &food, "1000", "2026-03-05");
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &routed(&token, &deleted)
            )
            .status
        );
        // A transfer leg moved to a covered category is still no expense.
        let transfer = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": wallet,
                "destinationFinancialAccountId": account_in(&token, "Savings", "BRL", "0"),
                "amount": "1000", "occurredOn": "2026-03-05"}),
        );
        let leg = body_of(&transfer)["data"]["outboundTransactionId"]
            .as_str()
            .unwrap()
            .to_owned();
        let moved = call(
            fortuna_api_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": leg}, "body": {"amount": "1000",
                "direction": 1, "occurredOn": "2026-03-05", "categoryId": food, "tags": []}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, moved.status, "{}", moved.body);

        let answered = consumption(&token, &budget, Some("2026-03-10"));

        assert_eq!(FORTUNA_STATUS_OK, answered.status, "{}", answered.body);
        let answered = body_of(&answered);
        assert_eq!(
            serde_json::json!(["Budget consumption retrieved successfully."]),
            answered["messages"]
        );
        let data = &answered["data"];
        assert_eq!(budget, data["budgetId"]);
        assert_eq!("100", data["budgetAmount"]);
        assert_eq!("BRL", data["currencyCode"]);
        assert_eq!("2026-03-10", data["requestedDate"]);
        assert_eq!("2026-02-28", data["periodStart"]);
        assert_eq!("2026-03-30", data["periodEnd"]);
        assert_eq!("130", data["spent"]);
        assert_eq!("0", data["remaining"]);
        assert_eq!(Value::Bool(true), data["isExceeded"]);
        assert_eq!("30", data["overage"]);
        assert_eq!(Value::Bool(true), data["isCovered"]);
        assert_eq!(Value::Bool(true), data["isFullyConverted"]);
        assert_eq!(Value::Null, data["reason"]);
        assert_eq!(
            serde_json::json!([
                {"sourceCurrencyCode": "BRL", "sourceAmount": "80", "convertedAmount": "80",
                    "appliedRate": null, "rateDate": null, "rateSource": null,
                    "unconvertedReason": null},
                {"sourceCurrencyCode": "USD", "sourceAmount": "10", "convertedAmount": "50",
                    "appliedRate": "5", "rateDate": "2026-02-01", "rateSource": 2,
                    "unconvertedReason": null}
            ]),
            data["conversions"]
        );

        // Without descendants only the budget's own categories count.
        let own = create_owned(
            fortuna_api_budgets_post,
            &token,
            serde_json::json!({"amount": "500", "currencyCode": "BRL", "periodType": 2,
                "periodStart": "2026-01-01", "includeDescendants": false,
                "categoryIds": [food]}),
        );
        let quarter = body_of(&consumption(&token, &own, Some("2026-03-10")));
        assert_eq!("2026-01-01", quarter["data"]["periodStart"]);
        assert_eq!("2026-03-31", quarter["data"]["periodEnd"]);
        assert_eq!("2100", quarter["data"]["spent"]);
        assert_eq!("0", quarter["data"]["remaining"]);
        assert_eq!("1600", quarter["data"]["overage"]);

        let early = consumption(&token, &budget, Some("2026-01-30"));
        assert_eq!(FORTUNA_STATUS_OK, early.status, "{}", early.body);
        let early = body_of(&early);
        assert_eq!(
            serde_json::json!(["The requested period precedes the budget's start."]),
            early["messages"]
        );
        assert_eq!(Value::Bool(false), early["data"]["isCovered"]);
        assert_eq!(Value::Bool(true), early["data"]["isFullyConverted"]);
        assert_eq!(
            "The requested period precedes the budget's start.",
            early["data"]["reason"]
        );
        assert_eq!(Value::Null, early["data"]["periodStart"]);
        assert_eq!(Value::Null, early["data"]["spent"]);
        assert_eq!(serde_json::json!([]), early["data"]["conversions"]);

        // Without a period it is today's; with no rate the figure is left unconverted.
        let euros = account_in(&token, "Euros", "EUR", "0");
        let today = chrono::Utc::now().date_naive().to_string();
        expense(&token, &euros, &other, "7", &today);
        let travel = create_owned(
            fortuna_api_budgets_post,
            &token,
            serde_json::json!({"amount": "100", "currencyCode": "BRL", "periodType": 3,
                "periodStart": "2026-01-01", "includeDescendants": false,
                "categoryIds": [other]}),
        );
        let partial = body_of(&consumption(&token, &travel, None));
        assert_eq!(
            serde_json::json!([
                "Budget consumption retrieved successfully.",
                "Figure returned with unconverted currency groups."
            ]),
            partial["messages"]
        );
        assert_eq!(today, partial["data"]["requestedDate"]);
        assert_eq!(Value::Null, partial["data"]["spent"]);
        assert_eq!(Value::Null, partial["data"]["isExceeded"]);
        assert_eq!(Value::Bool(false), partial["data"]["isFullyConverted"]);
        let unconverted = partial["data"]["conversions"]
            .as_array()
            .unwrap()
            .iter()
            .find(|group| group["sourceCurrencyCode"] == "EUR")
            .unwrap();
        assert_eq!(Value::Null, unconverted["convertedAmount"]);
        assert_eq!(
            "No exchange rate has ever been stored for this currency pair.",
            unconverted["unconvertedReason"]
        );

        let invalid = consumption(&token, &budget, Some("March"));
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, invalid.status,
            "{}",
            invalid.body
        );
        let unknown = consumption(&token, &Uuid::new_v4().to_string(), None);
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, unknown.status);
        assert_eq!("Budget not found.", body_of(&unknown)["errors"][0]);
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_budgets_by_id_delete, &routed(&token, &budget)).status
        );
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            consumption(&token, &budget, None).status
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_a_goal_when_its_progress_is_asked_then_linked_balances_and_positions_are_converted_and_summed()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let today = chrono::Utc::now().date_naive();
        let day = |offset: i64| (today + chrono::Duration::days(offset)).to_string();
        let category = test_category(&token);
        let alpha = account_in(&token, "Alpha", "BRL", "300");
        create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": alpha, "direction": 2, "amount": "100",
                "occurredOn": day(-1), "categoryId": category, "tags": []}),
        );
        expense(&token, &alpha, &category, "999", &day(1));
        let beta = account_in(&token, "Beta", "USD", "50");
        rate(&token, "USD", "BRL", "5", "2026-01-01");
        let closed = account_in(&token, "Closed", "BRL", "5000");
        let fund = create_owned(
            fortuna_api_investments_post,
            &token,
            serde_json::json!({"instrument": "Fund", "investmentType": 1, "currencyCode": "BRL"}),
        );
        let child = |kind: &str, body: Value| {
            let function = if kind == "valuations" {
                fortuna_api_investments_by_id_valuations_post
            } else {
                fortuna_api_investments_by_id_movements_post
            };
            let stored = call(
                function,
                &serde_json::json!({"token": token, "route": {"id": fund}, "body": body})
                    .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, stored.status, "{}", stored.body);
        };
        // The latest valuation, then the movements after it up to today.
        child(
            "movements",
            serde_json::json!({"movementType": 1, "amount": "999",
            "occurredOn": day(-20)}),
        );
        child(
            "valuations",
            serde_json::json!({"value": "100", "valuedOn": day(-15)}),
        );
        child(
            "valuations",
            serde_json::json!({"value": "200", "valuedOn": day(-10)}),
        );
        child(
            "movements",
            serde_json::json!({"movementType": 1, "amount": "50",
            "occurredOn": day(-5)}),
        );
        child(
            "movements",
            serde_json::json!({"movementType": 2, "amount": "20",
            "occurredOn": day(-3)}),
        );
        child(
            "movements",
            serde_json::json!({"movementType": 3, "amount": "4",
            "occurredOn": day(-2)}),
        );
        child(
            "movements",
            serde_json::json!({"movementType": 4, "amount": "2",
            "occurredOn": day(-1)}),
        );
        child(
            "movements",
            serde_json::json!({"movementType": 1, "amount": "999",
            "occurredOn": day(1)}),
        );
        let goal = create_owned(
            fortuna_api_goals_post,
            &token,
            serde_json::json!({"name": "House", "targetAmount": "1000", "currencyCode": "BRL",
                "targetDate": day(10), "accountIds": [beta, closed, alpha],
                "investmentIds": [fund]}),
        );
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_delete, &routed(&token, &closed)).status
        );

        let progress = call(fortuna_api_goals_by_id_progress_get, &routed(&token, &goal));

        assert_eq!(FORTUNA_STATUS_OK, progress.status, "{}", progress.body);
        let progress = body_of(&progress);
        assert_eq!(
            serde_json::json!(["Goal progress retrieved successfully."]),
            progress["messages"]
        );
        let data = &progress["data"];
        assert_eq!(goal, data["goalId"]);
        assert_eq!("1000", data["targetAmount"]);
        assert_eq!("BRL", data["currencyCode"]);
        assert_eq!(day(10), data["targetDate"]);
        assert_eq!(today.to_string(), data["asOf"]);
        // 400 + 50 USD at 5 + (200 + 50 - 20 + 4 - 2).
        assert_eq!("882", data["currentAmount"]);
        assert_eq!("118", data["shortfall"]);
        assert_eq!("0.882", data["proportionReached"]);
        assert_eq!(Value::Bool(false), data["isReached"]);
        assert_eq!(10, data["daysRemaining"]);
        assert_eq!(Value::Bool(false), data["isPastDue"]);
        assert_eq!(Value::Bool(true), data["isFullyConverted"]);
        let resources = data["resources"].as_array().unwrap();
        let names: Vec<&str> = resources
            .iter()
            .map(|resource| resource["name"].as_str().unwrap())
            .collect();
        assert_eq!(vec!["Alpha", "Beta", "Closed", "Fund"], names);
        assert_eq!(
            serde_json::json!({"id": alpha, "name": "Alpha", "resourceType": 1,
                "sourceCurrencyCode": "BRL", "sourceAmount": "400", "convertedAmount": "400",
                "appliedRate": null, "rateDate": null, "rateSource": null, "isIncluded": true,
                "exclusionReason": null, "unconvertedReason": null}),
            resources[0]
        );
        assert_eq!("250", resources[1]["convertedAmount"]);
        assert_eq!("5", resources[1]["appliedRate"]);
        assert_eq!("2026-01-01", resources[1]["rateDate"]);
        assert_eq!(2, resources[1]["rateSource"]);
        assert_eq!(Value::Bool(false), resources[2]["isIncluded"]);
        assert_eq!(
            "The linked resource is soft-deleted.",
            resources[2]["exclusionReason"]
        );
        assert_eq!(Value::Null, resources[2]["sourceAmount"]);
        assert_eq!(2, resources[3]["resourceType"]);
        assert_eq!("232", resources[3]["sourceAmount"]);

        // A past goal not reached is past due; an unconverted resource leaves no total.
        let euros = account_in(&token, "Euros", "EUR", "10");
        let late = create_owned(
            fortuna_api_goals_post,
            &token,
            serde_json::json!({"name": "Late", "targetAmount": "100", "currencyCode": "BRL",
                "targetDate": day(-1), "accountIds": [alpha], "investmentIds": []}),
        );
        let late = body_of(&call(
            fortuna_api_goals_by_id_progress_get,
            &routed(&token, &late),
        ));
        assert_eq!(-1, late["data"]["daysRemaining"]);
        assert_eq!(Value::Bool(true), late["data"]["isReached"]);
        assert_eq!(Value::Bool(false), late["data"]["isPastDue"]);
        assert_eq!("4", late["data"]["proportionReached"]);
        let unconverted = create_owned(
            fortuna_api_goals_post,
            &token,
            serde_json::json!({"name": "Trip", "targetAmount": "100000", "currencyCode": "BRL",
                "targetDate": day(-1), "accountIds": [euros, alpha], "investmentIds": []}),
        );
        let partial = body_of(&call(
            fortuna_api_goals_by_id_progress_get,
            &routed(&token, &unconverted),
        ));
        assert_eq!(
            serde_json::json!([
                "Goal progress retrieved successfully.",
                "Figure returned with unconverted currency groups."
            ]),
            partial["messages"]
        );
        assert_eq!(Value::Null, partial["data"]["currentAmount"]);
        assert_eq!(Value::Null, partial["data"]["isPastDue"]);
        assert_eq!(Value::Bool(false), partial["data"]["isFullyConverted"]);
        assert_eq!(
            "No exchange rate has ever been stored for this currency pair.",
            partial["data"]["resources"][1]["unconvertedReason"]
        );
        let behind = create_owned(
            fortuna_api_goals_post,
            &token,
            serde_json::json!({"name": "Behind", "targetAmount": "100000", "currencyCode": "BRL",
                "targetDate": day(-1), "accountIds": [alpha], "investmentIds": []}),
        );
        let behind = body_of(&call(
            fortuna_api_goals_by_id_progress_get,
            &routed(&token, &behind),
        ));
        assert_eq!(Value::Bool(true), behind["data"]["isPastDue"]);
        assert_eq!("0.004", behind["data"]["proportionReached"]);

        let unknown = call(
            fortuna_api_goals_by_id_progress_get,
            &routed(&token, &Uuid::new_v4().to_string()),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, unknown.status);
        assert_eq!("Goal not found.", body_of(&unknown)["errors"][0]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    // Aggregation and drill-down (UC-68, UC-69, #200)

    /// Food > Groceries and Rent; a BRL wallet and a USD account; four live expenses, plus a
    /// deleted one and a transfer that no aggregation counts, from January to February 2026.
    struct Ledger {
        food: String,
        wallet: String,
        groceries_at_market: String,
        food_in_january: String,
        rent: String,
        food_in_dollars: String,
    }

    fn aggregation_ledger(token: &str) -> Ledger {
        let food = create_owned(
            fortuna_api_categories_post,
            token,
            serde_json::json!({"name": "Food"}),
        );
        let groceries = create_owned(
            fortuna_api_categories_post,
            token,
            serde_json::json!({"name": "Groceries", "parentId": food}),
        );
        let rent_category = create_owned(
            fortuna_api_categories_post,
            token,
            serde_json::json!({"name": "Rent"}),
        );
        let wallet = account_in(token, "Wallet", "BRL", "0");
        let dollars = account_in(token, "Dollars", "USD", "0");
        let savings = account_in(token, "Savings", "BRL", "0");
        rate(token, "USD", "BRL", "5", "2026-01-01");
        let spend = |account: &str, category: &str, amount: &str, on: &str, extra: Value| {
            let mut body = serde_json::json!({"financialAccountId": account, "direction": 1,
                "amount": amount, "occurredOn": on, "categoryId": category, "tags": []});
            for (field, value) in extra.as_object().unwrap() {
                body[field] = value.clone();
            }
            create_owned(fortuna_api_transactions_post, token, body)
        };
        let groceries_at_market = spend(
            &wallet,
            &groceries,
            "100",
            "2026-01-10",
            serde_json::json!({"counterparty": "Market"}),
        );
        let rent = spend(
            &wallet,
            &rent_category,
            "300",
            "2026-02-05",
            serde_json::json!({}),
        );
        let fixed = create_owned(
            fortuna_api_tags_post,
            token,
            serde_json::json!({"name": "Fixed"}),
        );
        for tagged in [&groceries_at_market, &rent] {
            assert_eq!(
                FORTUNA_STATUS_OK,
                call(
                    fortuna_api_transactions_by_id_tags_by_tag_id_post,
                    &serde_json::json!({"token": token, "route": {"id": tagged, "tagId": fixed}})
                        .to_string(),
                )
                .status
            );
        }
        // Recorded before the older expense, so date order and creation order differ.
        let food_in_dollars = spend(&dollars, &food, "10", "2026-02-10", serde_json::json!({}));
        let food_in_january = spend(&wallet, &food, "50", "2026-01-20", serde_json::json!({}));
        let deleted = spend(&wallet, &food, "999", "2026-01-15", serde_json::json!({}));
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &routed(token, &deleted)
            )
            .status
        );
        let moved = record_transfer(
            token,
            serde_json::json!({"originFinancialAccountId": wallet,
                "destinationFinancialAccountId": savings, "amount": "7",
                "occurredOn": "2026-01-12"}),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, moved.status, "{}", moved.body);
        Ledger {
            food,
            wallet,
            groceries_at_market,
            food_in_january,
            rent,
            food_in_dollars,
        }
    }

    fn aggregate(token: &str, query: Value) -> Value {
        let response = queried(fortuna_api_reports_aggregate_get, token, query);
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        body_of(&response)
    }

    fn bucket_figures(aggregation: &Value) -> Vec<(String, Value)> {
        aggregation["data"]["buckets"]
            .as_array()
            .unwrap()
            .iter()
            .map(|bucket| {
                (
                    bucket["label"].as_str().unwrap().to_owned(),
                    bucket["total"].clone(),
                )
            })
            .collect()
    }

    fn figures(pairs: &[(&str, &str)]) -> Vec<(String, Value)> {
        pairs
            .iter()
            .map(|(label, total)| ((*label).to_owned(), Value::from(*total)))
            .collect()
    }

    fn key_of(aggregation: &Value, label: &str) -> String {
        aggregation["data"]["buckets"]
            .as_array()
            .unwrap()
            .iter()
            .find(|bucket| bucket["label"] == label)
            .unwrap()["drillDownKey"]
            .as_str()
            .unwrap()
            .to_owned()
    }

    fn drill(token: &str, query: Value) -> Response {
        queried(fortuna_api_reports_drill_down_get, token, query)
    }

    fn drilled(token: &str, query: Value) -> Value {
        let response = drill(token, query);
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        body_of(&response)
    }

    #[test]
    fn given_live_expenses_when_aggregated_by_each_dimension_then_buckets_sum_convert_and_share() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        aggregation_ledger(&token);
        let range = |dimension: &str, extra: Value| {
            let mut query = serde_json::json!({"dimension": dimension, "from": "2026-01-01",
                "to": "2026-03-31"});
            for (field, value) in extra.as_object().unwrap() {
                query[field] = value.clone();
            }
            aggregate(&token, query)
        };

        // By month: every month in the range, the empty one included, converted at each
        // figure's date; shares of the absolute totals.
        let months = range("period", serde_json::json!({"granularity": "Month"}));
        assert_eq!(
            "The transaction aggregation was retrieved successfully.",
            months["messages"][0]
        );
        let data = &months["data"];
        assert_eq!(
            ("period", "month", "2026-01-01", "2026-03-31", "BRL", true),
            (
                data["dimension"].as_str().unwrap(),
                data["granularity"].as_str().unwrap(),
                data["from"].as_str().unwrap(),
                data["to"].as_str().unwrap(),
                data["displayCurrencyCode"].as_str().unwrap(),
                data["isFullyConverted"].as_bool().unwrap()
            )
        );
        assert_eq!(serde_json::json!([]), data["missingRates"]);
        assert_eq!(
            figures(&[("2026-01", "-150"), ("2026-02", "-350"), ("2026-03", "0")]),
            bucket_figures(&months)
        );
        let buckets = data["buckets"].as_array().unwrap();
        assert_eq!(
            vec!["0.3", "0.7", "0"],
            buckets
                .iter()
                .map(|bucket| bucket["share"].as_str().unwrap())
                .collect::<Vec<_>>()
        );
        assert_eq!(
            ("2026-02-01", "2026-02-28"),
            (
                buckets[1]["periodStart"].as_str().unwrap(),
                buckets[1]["periodEnd"].as_str().unwrap()
            )
        );
        let february = &buckets[1]["conversions"];
        assert_eq!(2, february.as_array().unwrap().len());
        assert_eq!(
            ("BRL", "-300", "2026-02-05", "-300"),
            (
                february[0]["sourceCurrencyCode"].as_str().unwrap(),
                february[0]["sourceAmount"].as_str().unwrap(),
                february[0]["figureDate"].as_str().unwrap(),
                february[0]["displayAmount"].as_str().unwrap()
            )
        );
        assert_eq!(
            ("USD", "-10", "2026-02-10", "-50", "5", "2026-01-01"),
            (
                february[1]["sourceCurrencyCode"].as_str().unwrap(),
                february[1]["sourceAmount"].as_str().unwrap(),
                february[1]["figureDate"].as_str().unwrap(),
                february[1]["displayAmount"].as_str().unwrap(),
                february[1]["appliedRate"].as_str().unwrap(),
                february[1]["rateDate"].as_str().unwrap()
            )
        );
        assert_eq!(serde_json::json!([]), buckets[2]["conversions"]);
        assert!(buckets[2]["drillDownKey"].is_string());

        // Weeks start on Monday, the first and last cut at the range.
        let weeks = aggregate(
            &token,
            serde_json::json!({"dimension": "period", "granularity": "week",
                "from": "2026-01-15", "to": "2026-02-07"}),
        );
        assert_eq!(
            figures(&[
                ("2026-01-12 - 2026-01-18", "0"),
                ("2026-01-19 - 2026-01-25", "-50"),
                ("2026-01-26 - 2026-02-01", "0"),
                ("2026-02-02 - 2026-02-08", "-300"),
            ]),
            bucket_figures(&weeks)
        );
        let weeks = weeks["data"]["buckets"].as_array().unwrap();
        assert_eq!("2026-01-15", weeks[0]["periodStart"]);
        assert_eq!("2026-02-07", weeks[3]["periodEnd"]);
        let quarters = aggregate(
            &token,
            serde_json::json!({"dimension": "period", "granularity": "quarter",
                "from": "2025-12-01", "to": "2026-03-31"}),
        );
        assert_eq!(
            figures(&[("2025-Q4", "0"), ("2026-Q1", "-500")]),
            bucket_figures(&quarters)
        );

        // Categories, rolled up to their root or not; accounts; counterparties; tags.
        assert_eq!(
            figures(&[("Food", "-200"), ("Rent", "-300")]),
            bucket_figures(&range(
                "category",
                serde_json::json!({"rollupCategories": true})
            ))
        );
        assert_eq!(
            figures(&[("Food", "-100"), ("Groceries", "-100"), ("Rent", "-300")]),
            bucket_figures(&range("category", serde_json::json!({})))
        );
        assert_eq!(
            figures(&[("Dollars", "-50"), ("Wallet", "-450")]),
            bucket_figures(&range("account", serde_json::json!({})))
        );
        assert_eq!(
            figures(&[("Market", "-100"), ("No counterparty", "-400")]),
            bucket_figures(&range("counterparty", serde_json::json!({})))
        );
        assert_eq!(
            figures(&[("Fixed", "-400")]),
            bucket_figures(&range("tag", serde_json::json!({})))
        );
        assert_eq!(
            Vec::<(String, Value)>::new(),
            bucket_figures(&range("card", serde_json::json!({})))
        );

        // Filters narrow the figures first.
        assert_eq!(
            figures(&[("Groceries", "-100"), ("Rent", "-300")]),
            bucket_figures(&range(
                "category",
                serde_json::json!({"minimumAmount": "60"})
            ))
        );
        assert_eq!(
            Vec::<(String, Value)>::new(),
            bucket_figures(&range("category", serde_json::json!({"direction": 2})))
        );

        // Without a rate to the display currency, totals and shares stay empty.
        let euros = range(
            "period",
            serde_json::json!({"granularity": "month", "displayCurrencyCode": "eur"}),
        );
        let data = &euros["data"];
        assert_eq!(false, data["isFullyConverted"]);
        assert_eq!(
            serde_json::json!([
                {"baseCurrencyCode": "BRL", "quoteCurrencyCode": "EUR"},
                {"baseCurrencyCode": "USD", "quoteCurrencyCode": "EUR"}
            ]),
            data["missingRates"]
        );
        assert_eq!(Value::Null, data["buckets"][0]["total"]);
        assert_eq!(Value::Null, data["buckets"][0]["share"]);
        assert_eq!(Value::Null, data["buckets"][2]["share"]);
        assert_eq!(
            "No exchange rate has ever been stored for this currency pair.",
            data["buckets"][0]["conversions"][0]["unconvertedReason"]
        );

        // The HTTP validator's messages, in its order.
        let refusal = |query: Value| {
            let response = queried(fortuna_api_reports_aggregate_get, &token, query);
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, response.status,
                "{}",
                response.body
            );
            body_of(&response)["errors"].clone()
        };
        assert_eq!(
            serde_json::json!([
                "Dimension is required.",
                "Dimension '' is not supported. Supported dimensions: account, card, category, counterparty, period, tag.",
                "From is required.",
                "To is required."
            ]),
            refusal(serde_json::json!({}))
        );
        assert_eq!(
            serde_json::json!([
                "Granularity is required when aggregating by period.",
                "The maximum aggregation range is 366 days."
            ]),
            refusal(
                serde_json::json!({"dimension": "period", "from": "2026-01-01",
                "to": "2027-01-02"})
            )
        );
        assert_eq!(
            serde_json::json!([
                "Dimension 'shop' is not supported. Supported dimensions: account, card, category, counterparty, period, tag.",
                "Granularity 'hour' is not supported. Supported granularities: day, month, quarter, week, year.",
                "From must be on or before To.",
                "Direction is not supported.",
                "MinimumAmount cannot be negative.",
                "Amounts must fit numeric(19,4).",
                "DisplayCurrencyCode must be a three-letter currency code."
            ]),
            refusal(
                serde_json::json!({"dimension": "shop", "granularity": "hour",
                "from": "2026-02-01", "to": "2026-01-01", "direction": 3,
                "minimumAmount": "-1", "maximumAmount": "0.00001",
                "displayCurrencyCode": "EURO"})
            )
        );
        let unsupported = queried(
            fortuna_api_reports_aggregate_get,
            &token,
            serde_json::json!({"dimension": "tag", "from": "2026-01-01", "to": "2026-01-31",
                "displayCurrencyCode": "XYZ"}),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, unsupported.status);
        let unsupported = body_of(&unsupported);
        assert_eq!(
            serde_json::json!(["The display currency is not supported."]),
            unsupported["errors"]
        );
        assert_eq!(
            "Currency 'XYZ' is not present in the reference set.",
            unsupported["messages"][0]
        );

        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_a_bucket_key_when_drilled_then_the_next_level_or_its_transactions_are_returned() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let ledger = aggregation_ledger(&token);
        let months = aggregate(
            &token,
            serde_json::json!({"dimension": "period", "granularity": "month",
                "from": "2026-01-01", "to": "2026-03-31"}),
        );
        let january = key_of(&months, "2026-01");

        // A month opens into its days, or into another dimension.
        let days = drilled(&token, serde_json::json!({"key": january}));
        assert_eq!(
            serde_json::json!(["The next aggregation level was retrieved successfully."]),
            days["messages"]
        );
        let data = &days["data"];
        assert_eq!(
            ("aggregation", "period", "period", false),
            (
                data["mode"].as_str().unwrap(),
                data["sourceDimension"].as_str().unwrap(),
                data["dimension"].as_str().unwrap(),
                data["mayDifferFromChart"].as_bool().unwrap()
            )
        );
        assert_eq!(31, data["buckets"].as_array().unwrap().len());
        assert_eq!(
            ("2026-01-10", "-100"),
            (
                data["buckets"][9]["label"].as_str().unwrap(),
                data["buckets"][9]["total"].as_str().unwrap()
            )
        );
        assert_eq!(
            figures(&[("Food", "-50"), ("Groceries", "-100")]),
            bucket_figures(&drilled(
                &token,
                serde_json::json!({"key": january, "dimension": "Category"})
            ))
        );

        // An empty month has nothing to open: an empty list.
        let march = drilled(
            &token,
            serde_json::json!({"key": key_of(&months, "2026-03")}),
        );
        assert_eq!(
            ("transactions", 0),
            (
                march["data"]["mode"].as_str().unwrap(),
                march["data"]["totalItems"].as_i64().unwrap()
            )
        );

        // A bucket of one transaction opens into it.
        let tenth = key_of(&days, "2026-01-10");
        let single = drilled(&token, serde_json::json!({"key": tenth}));
        assert_eq!(
            "The transaction behind the aggregation was retrieved successfully.",
            single["messages"][0]
        );
        assert_eq!("transaction", single["data"]["mode"]);
        assert_eq!(
            ledger.groceries_at_market,
            single["data"]["transaction"]["id"]
        );
        assert_eq!(
            (1, 1, 1),
            (
                single["data"]["totalItems"].as_i64().unwrap(),
                single["data"]["pageNumber"].as_i64().unwrap(),
                single["data"]["pageSize"].as_i64().unwrap()
            )
        );

        // A category bucket has no finer level: its transactions, newest first, by page.
        let categories = aggregate(
            &token,
            serde_json::json!({"dimension": "category", "from": "2026-01-01",
                "to": "2026-03-31"}),
        );
        let food = key_of(&categories, "Food");
        let first = drilled(&token, serde_json::json!({"key": food, "pageSize": 1}));
        assert_eq!(
            "The transactions behind the aggregation were retrieved successfully.",
            first["messages"][0]
        );
        let data = &first["data"];
        assert_eq!("transactions", data["mode"]);
        assert_eq!(ledger.food_in_dollars, data["transactions"][0]["id"]);
        assert_eq!(
            (2, 2, 1, 1),
            (
                data["totalItems"].as_i64().unwrap(),
                data["totalPages"].as_i64().unwrap(),
                data["pageNumber"].as_i64().unwrap(),
                data["pageSize"].as_i64().unwrap()
            )
        );
        let second = drilled(
            &token,
            serde_json::json!({"key": food, "pageSize": 1, "pageNumber": 2}),
        );
        assert_eq!(
            ledger.food_in_january,
            second["data"]["transactions"][0]["id"]
        );
        let again = drill(
            &token,
            serde_json::json!({"key": food, "dimension": "category"}),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, again.status);
        assert_eq!(
            serde_json::json!([
                "The requested dimension is already present in the drill-down path."
            ]),
            body_of(&again)["errors"]
        );

        // Selections accumulate: a rolled-up category, then no counterparty, then by account;
        // a tag keeps only its tagged transactions.
        let rolled = aggregate(
            &token,
            serde_json::json!({"dimension": "category", "rollupCategories": true,
                "from": "2026-01-01", "to": "2026-03-31"}),
        );
        let by_counterparty = drilled(
            &token,
            serde_json::json!({"key": key_of(&rolled, "Food"), "dimension": "counterparty"}),
        );
        assert_eq!(
            figures(&[("Market", "-100"), ("No counterparty", "-100")]),
            bucket_figures(&by_counterparty)
        );
        assert_eq!(
            figures(&[("Dollars", "-50"), ("Wallet", "-50")]),
            bucket_figures(&drilled(
                &token,
                serde_json::json!({"key": key_of(&by_counterparty, "No counterparty"),
                    "dimension": "account"})
            ))
        );
        let tags = aggregate(
            &token,
            serde_json::json!({"dimension": "tag", "from": "2026-01-01", "to": "2026-03-31"}),
        );
        let tagged = drilled(
            &token,
            serde_json::json!({"key": key_of(&tags, "Fixed"), "dimension": "category"}),
        );
        assert_eq!(
            figures(&[("Groceries", "-100"), ("Rent", "-300")]),
            bucket_figures(&tagged)
        );
        assert_eq!(false, tagged["data"]["mayDifferFromChart"]);

        // Records added or changed since the chart are flagged.
        expense(&token, &ledger.wallet, &ledger.food, "5", "2026-01-25");
        let added = drilled(&token, serde_json::json!({"key": january}));
        assert_eq!(true, added["data"]["mayDifferFromChart"]);
        assert_eq!(
            "Records changed after the chart was produced; totals may differ from the chart.",
            added["messages"][1]
        );
        let february = key_of(&months, "2026-02");
        assert_eq!(
            false,
            drilled(&token, serde_json::json!({"key": february}))["data"]["mayDifferFromChart"]
        );
        let updated = call(
            fortuna_api_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": ledger.rent},
                "body": {"direction": 1, "amount": "300", "occurredOn": "2026-02-05",
                    "categoryId": transaction_of(&token, &ledger.rent)["categoryId"],
                    "description": "Renamed"}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
        assert_eq!(
            true,
            drilled(&token, serde_json::json!({"key": february}))["data"]["mayDifferFromChart"]
        );

        // A key that is not one the core issued, or was altered, is refused.
        let refused = |key: &str| {
            let response = drill(&token, serde_json::json!({"key": key}));
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, response.status,
                "{}",
                response.body
            );
            body_of(&response)["errors"].clone()
        };
        let invalid = serde_json::json!([
            "The drill-down key is malformed or expired; request the aggregation again."
        ]);
        assert_eq!(invalid, refused("garbage"));
        let (payload, mac) = january.split_once('.').unwrap();
        let engine = base64::engine::general_purpose::URL_SAFE_NO_PAD;
        let mut forged: Value =
            serde_json::from_slice(&base64::Engine::decode(&engine, payload).unwrap()).unwrap();
        forged["recordCount"] = Value::from(3);
        let forged = format!(
            "{}.{mac}",
            base64::Engine::encode(&engine, forged.to_string())
        );
        assert_eq!(invalid, refused(&forged));

        // The HTTP validator's messages.
        assert_eq!(serde_json::json!(["Key is required."]), refused(""));
        assert_eq!(
            serde_json::json!(["Key cannot exceed 8192 characters."]),
            refused(&"k".repeat(8193))
        );
        let checked = drill(
            &token,
            serde_json::json!({"key": january, "dimension": "hour", "pageNumber": 0,
                "pageSize": 0}),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, checked.status);
        assert_eq!(
            serde_json::json!([
                "Dimension 'hour' is not supported. Supported dimensions: account, card, category, counterparty, period, tag.",
                "PageNumber must be at least 1.",
                "PageSize must be at least 1."
            ]),
            body_of(&checked)["errors"]
        );

        stop();
        let _ = std::fs::remove_file(path);
    }

    // Excel imports and import jobs (UC-59, UC-61 … UC-63, #200)

    enum Sheet {
        Text(&'static str),
        Owned(String),
        Number(f64),
        Date(f64),
        Bool(bool),
        Empty,
    }

    /// An xlsx workbook of one sheet, its cells typed as Excel stores them: text inline, numbers
    /// and booleans as values, dates as serial numbers in a date format.
    fn workbook(rows: Vec<Vec<Sheet>>) -> Vec<u8> {
        let mut sheet = String::from(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet \
             xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>",
        );
        for (index, cells) in rows.iter().enumerate() {
            let row = index + 1;
            sheet.push_str(&format!("<row r=\"{row}\">"));
            for (column, cell) in cells.iter().enumerate() {
                let reference =
                    format!("{}{row}", char::from(b'A' + u8::try_from(column).unwrap()));
                let escape = |text: &str| text.replace('&', "&amp;").replace('<', "&lt;");
                sheet.push_str(&match cell {
                    Sheet::Text(text) => format!(
                        "<c r=\"{reference}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{}</t></is></c>",
                        escape(text)
                    ),
                    Sheet::Owned(text) => format!(
                        "<c r=\"{reference}\" t=\"inlineStr\"><is><t>{}</t></is></c>",
                        escape(text)
                    ),
                    Sheet::Number(value) => format!("<c r=\"{reference}\"><v>{value}</v></c>"),
                    Sheet::Date(serial) => {
                        format!("<c r=\"{reference}\" s=\"1\"><v>{serial}</v></c>")
                    }
                    Sheet::Bool(flag) => {
                        format!("<c r=\"{reference}\" t=\"b\"><v>{}</v></c>", u8::from(*flag))
                    }
                    Sheet::Empty => String::new(),
                });
            }
            sheet.push_str("</row>");
        }
        sheet.push_str("</sheetData></worksheet>");
        let parts = [
            ("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/></Types>".to_owned()),
            ("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>".to_owned()),
            ("xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Transactions\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>".to_owned()),
            ("xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>".to_owned()),
            ("xl/styles.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><fonts count=\"1\"><font/></fonts><fills count=\"1\"><fill/></fills><borders count=\"1\"><border/></borders><cellStyleXfs count=\"1\"><xf/></cellStyleXfs><cellXfs count=\"2\"><xf numFmtId=\"0\"/><xf numFmtId=\"14\" applyNumberFormat=\"1\"/></cellXfs></styleSheet>".to_owned()),
            ("xl/worksheets/sheet1.xml", sheet),
        ];
        let mut zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
        for (name, content) in parts {
            zip.start_file(name, zip::write::SimpleFileOptions::default())
                .unwrap();
            std::io::Write::write_all(&mut zip, content.as_bytes()).unwrap();
        }
        zip.finish().unwrap().into_inner()
    }

    fn headers() -> Vec<Sheet> {
        [
            "Date",
            "Amount",
            "Direction",
            "Memo",
            "Category",
            "Id",
            "Extra",
        ]
        .map(Sheet::Text)
        .into_iter()
        .collect()
    }

    fn import_body(target: &str, target_type: Value, content: &[u8], extra: Value) -> Value {
        let mut body = serde_json::json!({"targetId": target, "targetType": target_type,
            "fileName": "bank.xlsx", "content": STANDARD.encode(content),
            "dateColumn": "Date", "amountColumn": "Amount", "directionColumn": "Direction",
            "descriptionColumn": "Memo", "categoryColumn": "Category",
            "externalIdColumn": "Id", "createMissingCategories": true});
        for (field, value) in extra.as_object().unwrap() {
            body[field] = value.clone();
        }
        body
    }

    fn import(token: &str, body: Value) -> Response {
        call(
            fortuna_api_imports_excel_post,
            &serde_json::json!({"token": token, "body": body}).to_string(),
        )
    }

    /// Waits for an import job to finish and answers it.
    fn finished_job(token: &str, id: &str) -> Value {
        (0..500)
            .find_map(|_| {
                let response = call(
                    fortuna_api_import_jobs_by_id_get,
                    &serde_json::json!({"token": token, "route": {"id": id}}).to_string(),
                );
                assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
                let job = body_of(&response);
                if matches!(job["data"]["status"].as_i64(), Some(3 | 4)) {
                    Some(job)
                } else {
                    std::thread::sleep(std::time::Duration::from_millis(10));
                    None
                }
            })
            .expect("the import did not finish")
    }

    fn imported(token: &str, body: Value) -> Value {
        let response = import(token, body);
        assert_eq!(
            FORTUNA_STATUS_ACCEPTED, response.status,
            "{}",
            response.body
        );
        let queued = body_of(&response);
        assert_eq!("Excel import queued successfully.", queued["messages"][0]);
        assert_eq!(1, queued["data"]["status"]);
        finished_job(token, queued["data"]["importJobId"].as_str().unwrap())["data"].clone()
    }

    fn counts(job: &Value) -> (i64, i64, i64, i64, i64) {
        (
            job["status"].as_i64().unwrap(),
            job["processedCount"].as_i64().unwrap(),
            job["importedCount"].as_i64().unwrap(),
            job["duplicateCount"].as_i64().unwrap(),
            job["rejectedCount"].as_i64().unwrap(),
        )
    }

    fn records_of(token: &str, job: &Value) -> Vec<Value> {
        let response = call(
            fortuna_api_import_jobs_by_id_records_get,
            &serde_json::json!({"token": token, "route": {"id": job["id"]}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        let body = body_of(&response);
        assert_eq!(
            "Import job records listed successfully.",
            body["messages"][0]
        );
        body["data"].as_array().unwrap().clone()
    }

    #[test]
    fn given_a_workbook_when_imported_then_rows_become_transactions_duplicates_and_rejections() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let wallet = account_in(&token, "Wallet", "BRL", "0");
        let food = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Food"}),
        );
        let mut rows = vec![headers()];
        rows.extend([
            // Typed date and amount; the category matches an existing one ignoring case.
            vec![
                Sheet::Date(46032.0),
                Sheet::Number(10.0),
                Sheet::Text("expense"),
                Sheet::Text("Lunch & <tea>"),
                Sheet::Text("food"),
                Sheet::Text("A1"),
                Sheet::Text("é"),
            ],
            // Text date and amount the pt-BR way; a missing category is created.
            vec![
                Sheet::Text("15/01/2026"),
                Sheet::Text("12,50"),
                Sheet::Text("Entrada"),
                Sheet::Text("  Pay  "),
                Sheet::Text("Salary"),
                Sheet::Text("A2"),
                Sheet::Empty,
            ],
            // The first row again: a duplicate within the file.
            vec![
                Sheet::Date(46032.0),
                Sheet::Number(10.0),
                Sheet::Text("DEBIT"),
                Sheet::Text("Lunch"),
                Sheet::Text("Food"),
                Sheet::Text("A1"),
                Sheet::Empty,
            ],
            vec![
                Sheet::Text("nope"),
                Sheet::Number(3.0),
                Sheet::Text("expense"),
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
            ],
            vec![
                Sheet::Text("2026-01-11"),
                Sheet::Text("-5"),
                Sheet::Text("expense"),
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
            ],
            vec![
                Sheet::Text("2026-01-11"),
                Sheet::Number(5.0),
                Sheet::Text("sideways"),
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
            ],
            // A cell only under no header: skipped, not rejected.
            vec![
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Text("note"),
            ],
            vec![
                Sheet::Text("1/13/2026"),
                Sheet::Number(4.0),
                Sheet::Number(1.0),
                Sheet::Empty,
                Sheet::Owned("c".repeat(201)),
                Sheet::Empty,
                Sheet::Empty,
            ],
            // A date serial in a plain number cell; an amount finer than stored; no category.
            vec![
                Sheet::Number(46033.0),
                Sheet::Number(7.123_456),
                Sheet::Number(2.0),
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Bool(true),
            ],
            vec![
                Sheet::Text("2026-01-12"),
                Sheet::Number(0.000_04),
                Sheet::Text("expense"),
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
                Sheet::Empty,
            ],
        ]);
        let content = workbook(rows);

        let job = imported(
            &token,
            import_body(
                &wallet,
                serde_json::json!(1),
                &content,
                serde_json::json!({}),
            ),
        );
        assert_eq!((3, 9, 3, 1, 5), counts(&job), "{job}");
        assert_eq!(3, job["sourceType"]);
        assert!(job["failureReason"].is_null());
        let records = records_of(&token, &job);
        let outcomes: Vec<(i64, Value, Value, Value)> = records
            .iter()
            .map(|record| {
                (
                    record["outcome"].as_i64().unwrap(),
                    record["amount"].clone(),
                    record["occurredOn"].clone(),
                    record["rejectionReason"].clone(),
                )
            })
            .collect();
        let rejected = |reason: &str| Value::String(reason.to_owned());
        assert_eq!(
            vec![
                (
                    1,
                    serde_json::json!("10"),
                    serde_json::json!("2026-01-10"),
                    Value::Null
                ),
                (
                    1,
                    serde_json::json!("12.5"),
                    serde_json::json!("2026-01-15"),
                    Value::Null
                ),
                (
                    2,
                    serde_json::json!("10"),
                    serde_json::json!("2026-01-10"),
                    Value::Null
                ),
                (
                    3,
                    serde_json::json!("3"),
                    Value::Null,
                    rejected("The row date could not be parsed.")
                ),
                (
                    3,
                    Value::Null,
                    serde_json::json!("2026-01-11"),
                    rejected("The row amount could not be parsed.")
                ),
                (
                    3,
                    serde_json::json!("5"),
                    serde_json::json!("2026-01-11"),
                    rejected("The row direction could not be parsed.")
                ),
                (
                    3,
                    serde_json::json!("4"),
                    serde_json::json!("2026-01-13"),
                    rejected("The row category cannot exceed 200 characters.")
                ),
                (
                    1,
                    serde_json::json!("7.1235"),
                    serde_json::json!("2026-01-11"),
                    Value::Null
                ),
                (
                    3,
                    Value::Null,
                    serde_json::json!("2026-01-12"),
                    rejected("The row amount could not be parsed.")
                ),
            ],
            outcomes
        );
        // Every header column's text, escaped as System.Text.Json escapes it.
        assert_eq!(
            "{\"Date\":\"1/10/2026\",\"Amount\":\"10\",\"Direction\":\"expense\",\"Memo\":\"Lunch \\u0026 \\u003Ctea\\u003E\",\"Category\":\"food\",\"Id\":\"A1\",\"Extra\":\"\\u00E9\"}",
            records[0]["rawPayload"]
        );
        assert_eq!(
            "TRUE",
            serde_json::from_str::<Value>(records[7]["rawPayload"].as_str().unwrap()).unwrap()["Extra"]
        );
        assert_eq!(
            ("A1", true),
            (
                records[0]["externalId"].as_str().unwrap(),
                records[0]["hasLiveTransaction"].as_bool().unwrap()
            )
        );
        assert!(records[2]["transactionId"].is_null());

        let lunch = transaction_of(&token, records[0]["transactionId"].as_str().unwrap());
        assert_eq!(
            (food.as_str(), "Lunch & <tea>", 3, true, 1, "BRL"),
            (
                lunch["categoryId"].as_str().unwrap(),
                lunch["description"].as_str().unwrap(),
                lunch["sourceType"].as_i64().unwrap(),
                lunch["isReconciled"].as_bool().unwrap(),
                lunch["direction"].as_i64().unwrap(),
                lunch["currencyCode"].as_str().unwrap()
            )
        );
        assert_eq!(job["id"], lunch["importJobId"]);
        assert_eq!("10", lunch["importedAmount"]);
        assert_eq!("2026-01-10", lunch["importedOccurredOn"]);
        let pay = transaction_of(&token, records[1]["transactionId"].as_str().unwrap());
        assert_eq!(
            ("Pay", "Salary", 2),
            (
                pay["description"].as_str().unwrap(),
                pay["categoryName"].as_str().unwrap(),
                pay["direction"].as_i64().unwrap()
            )
        );
        let third = transaction_of(&token, records[7]["transactionId"].as_str().unwrap());
        assert_eq!(
            ("Uncategorized", Value::Null),
            (
                third["categoryName"].as_str().unwrap(),
                third["description"].clone()
            )
        );
        assert_ne!(lunch["importedRecordId"], third["importedRecordId"]);

        // Imported again, every stored row is a duplicate; deleting one transaction frees it.
        let again = imported(
            &token,
            import_body(
                &wallet,
                serde_json::json!("Account"),
                &content,
                serde_json::json!({}),
            ),
        );
        assert_eq!((3, 9, 0, 4, 5), counts(&again));
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &serde_json::json!({"token": token, "route": {"id": records[1]["transactionId"]}})
                    .to_string()
            )
            .status
        );
        assert!(
            !records_of(&token, &job)[1]["hasLiveTransaction"]
                .as_bool()
                .unwrap()
        );
        // Without category creation:
        let third_time = imported(
            &token,
            import_body(
                &wallet,
                serde_json::json!(1),
                &content,
                serde_json::json!({"createMissingCategories": "false"}),
            ),
        );
        // The over-long category now rejects nothing: its row goes to Uncategorized too.
        assert_eq!((3, 9, 2, 3, 4), counts(&third_time));
        // An existing category is still used; an unknown one goes to Uncategorized.
        let third_records = records_of(&token, &third_time);
        let category_of = |index: usize| {
            transaction_of(
                &token,
                third_records[index]["transactionId"].as_str().unwrap(),
            )["categoryName"]
                .clone()
        };
        assert_eq!(
            ("Salary", "Uncategorized"),
            (
                category_of(1).as_str().unwrap(),
                category_of(6).as_str().unwrap()
            )
        );

        // On a card, each charge joins its billing cycle's statement.
        let card = create_card(&token, "BRL");
        let charged = imported(
            &token,
            import_body(
                &card,
                serde_json::json!("creditCard"),
                &workbook(vec![
                    headers(),
                    vec![
                        Sheet::Text("2026-01-10"),
                        Sheet::Number(30.0),
                        Sheet::Text("expense"),
                    ],
                ]),
                serde_json::json!({}),
            ),
        );
        assert_eq!((3, 1, 1, 0, 0), counts(&charged));
        let charge = transaction_of(
            &token,
            records_of(&token, &charged)[0]["transactionId"]
                .as_str()
                .unwrap(),
        );
        assert!(charge["statementId"].is_string(), "{charge}");
        assert_eq!(card, charge["creditCardId"].as_str().unwrap());

        // The same charge on another card is no duplicate.
        let other_card = create_owned(
            fortuna_api_credit_cards_post,
            &token,
            serde_json::json!({"name": "Other", "currencyCode": "BRL", "creditLimit": "100",
                "closingDay": 5, "dueDay": 15}),
        );
        let elsewhere = imported(
            &token,
            import_body(
                &other_card,
                serde_json::json!(2),
                &workbook(vec![
                    headers(),
                    vec![
                        Sheet::Text("2026-01-10"),
                        Sheet::Number(30.0),
                        Sheet::Text("expense"),
                    ],
                ]),
                serde_json::json!({}),
            ),
        );
        assert_eq!((3, 1, 1, 0, 0), counts(&elsewhere));
        // A duplicate needs the same amount, and the same external id when the row has one; a
        // category is matched among root categories only; an over-long external id is dropped.
        let groceries = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Groceries", "parentId": food}),
        );
        let distinct = imported(
            &token,
            import_body(
                &wallet,
                serde_json::json!(1),
                &workbook(vec![
                    headers(),
                    vec![
                        Sheet::Text("2026-01-10"),
                        Sheet::Number(11.0),
                        Sheet::Text("expense"),
                    ],
                    vec![
                        Sheet::Text("2026-01-10"),
                        Sheet::Number(10.0),
                        Sheet::Text("expense"),
                        Sheet::Empty,
                        Sheet::Text("Groceries"),
                        Sheet::Text("A9"),
                    ],
                    vec![
                        Sheet::Text("2026-01-12"),
                        Sheet::Number(1.0),
                        Sheet::Text("expense"),
                        Sheet::Empty,
                        Sheet::Empty,
                        Sheet::Owned("x".repeat(201)),
                    ],
                ]),
                serde_json::json!({}),
            ),
        );
        assert_eq!((3, 3, 3, 0, 0), counts(&distinct));
        let distinct_records = records_of(&token, &distinct);
        assert!(distinct_records[2]["externalId"].is_null());
        let filed = transaction_of(
            &token,
            distinct_records[1]["transactionId"].as_str().unwrap(),
        );
        assert_eq!("Groceries", filed["categoryName"]);
        assert_ne!(groceries.as_str(), filed["categoryId"].as_str().unwrap());

        // An amount the store cannot hold fails the whole import and keeps nothing.
        let overflow = imported(
            &token,
            import_body(
                &wallet,
                serde_json::json!(1),
                &workbook(vec![
                    headers(),
                    vec![
                        Sheet::Text("2026-02-01"),
                        Sheet::Number(1.0),
                        Sheet::Text("expense"),
                        Sheet::Empty,
                        Sheet::Text("Brand new"),
                    ],
                    vec![
                        Sheet::Text("2026-02-02"),
                        Sheet::Number(1e15),
                        Sheet::Text("expense"),
                    ],
                ]),
                serde_json::json!({}),
            ),
        );
        assert_eq!((4, 0, 0, 0, 0), counts(&overflow));
        assert_eq!(
            "The import could not be processed.",
            overflow["failureReason"]
        );
        assert!(records_of(&token, &overflow).is_empty());
        let categories = call(
            fortuna_api_categories_get,
            &serde_json::json!({"token": token}).to_string(),
        );
        assert!(!categories.body.contains("Brand new"));

        // The list filters, sorts and pages as the HTTP host does.
        let listed = |query: Value| {
            let response = call(
                fortuna_api_import_jobs_get,
                &serde_json::json!({"token": token, "query": query}).to_string(),
            );
            (response.status, body_of(&response))
        };
        let (status, all) = listed(serde_json::json!({}));
        assert_eq!(
            (FORTUNA_STATUS_OK, 7),
            (status, all["totalItems"].as_i64().unwrap())
        );
        assert_eq!("Import jobs listed successfully.", all["messages"][0]);
        assert_eq!(overflow["id"], all["data"][0]["id"]);
        let (_, failed) = listed(
            serde_json::json!({"status": "Failed", "sortBy": "createdAt", "descending": false}),
        );
        assert_eq!(1, failed["totalItems"]);
        let (_, oldest) = listed(
            serde_json::json!({"sourceType": 3, "sortBy": "updatedAt", "descending": "false", "pageSize": 1}),
        );
        assert_eq!(job["id"], oldest["data"][0]["id"]);
        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!([
                    "SourceType is invalid.",
                    "Status is invalid.",
                    "SortBy is not supported."
                ])
            ),
            {
                let (status, body) = listed(
                    serde_json::json!({"sourceType": 9, "status": "done", "sortBy": "amount"}),
                );
                (status, body["errors"].clone())
            }
        );
        let foreign = call(
            fortuna_api_import_jobs_by_id_records_get,
            &serde_json::json!({"token": token, "route": {"id": Uuid::new_v4()}}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_NOT_FOUND, foreign.status);
        assert_eq!(
            "The import job was not found.",
            body_of(&foreign)["errors"][0]
        );

        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_invalid_imports_when_requested_then_they_are_refused_and_failed_jobs_retry() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let wallet = account_in(&token, "Wallet", "BRL", "0");
        let content = workbook(vec![
            headers(),
            vec![
                Sheet::Text("2026-03-01"),
                Sheet::Number(9.0),
                Sheet::Text("expense"),
            ],
        ]);
        let refused = |body: Value| {
            let response = import(&token, body);
            (response.status, body_of(&response)["errors"].clone())
        };
        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!([
                    "TargetId is required.",
                    "TargetType must be 'account' or 'creditCard'.",
                    "A workbook file is required.",
                    "DateColumn is required.",
                    "AmountColumn is required.",
                    "DirectionColumn is required."
                ])
            ),
            refused(serde_json::json!({}))
        );
        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!([
                    "TargetType must be 'account' or 'creditCard'.",
                    "The file is not a readable Excel workbook.",
                    "The workbook file name cannot exceed 300 characters.",
                    "Mapped columns must be distinct."
                ])
            ),
            refused(import_body(
                &wallet,
                serde_json::json!(3),
                b"%PDF-1.4",
                serde_json::json!({"fileName": "x".repeat(301), "amountColumn": " date "})
            ))
        );
        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!(["The workbook exceeds the configured size limit."])
            ),
            refused(import_body(
                &wallet,
                serde_json::json!(1),
                &[b'P', b'K', 3, 4].repeat(2_621_441),
                serde_json::json!({})
            ))
        );
        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!(["The mapped column 'Reference' was not found in the workbook."])
            ),
            refused(import_body(
                &wallet,
                serde_json::json!(1),
                &content,
                serde_json::json!({"externalIdColumn": "Reference"})
            ))
        );
        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!(["The file is not a readable Excel workbook."])
            ),
            refused(import_body(
                &wallet,
                serde_json::json!(1),
                &workbook(vec![vec![Sheet::Text("Date"), Sheet::Text("date")]]),
                serde_json::json!({})
            ))
        );
        assert_eq!(
            (
                FORTUNA_STATUS_NOT_FOUND,
                serde_json::json!(["The import target was not found."])
            ),
            refused(import_body(
                &Uuid::new_v4().to_string(),
                serde_json::json!(1),
                &content,
                serde_json::json!({})
            ))
        );
        let route = serde_json::json!({"token": token, "route": {"id": wallet}}).to_string();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_delete, &route).status
        );
        assert_eq!(
            (
                FORTUNA_STATUS_CONFLICT,
                serde_json::json!(["The import target is deleted."])
            ),
            refused(import_body(
                &wallet,
                serde_json::json!(1),
                &content,
                serde_json::json!({})
            ))
        );

        // A job whose target went away while it waited fails with the reason, and a retry
        // processes the kept file once the target is back.
        let connection = Connection::open(&path).unwrap();
        let user_id: String = connection
            .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                row.get(0)
            })
            .unwrap();
        let job_id = Uuid::new_v4();
        connection
            .execute(
                "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                     request_json, created_at, updated_at)
                 VALUES (?1, ?2, '/api/imports/excel', 1, 0, ?3, '2026-03-01T00:00:00.0000000Z',
                     '2026-03-01T00:00:00.0000000Z')",
                params![
                    job_id.to_string(),
                    user_id,
                    serde_json::json!({"targetId": wallet, "targetType": 1,
                        "fileName": "bank.xlsx", "createMissingCategories": false,
                        "mapping": {"dateColumn": "Date", "amountColumn": "Amount",
                            "directionColumn": "Direction"}})
                    .to_string()
                ],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_import_file(job_id, content) VALUES (?1, ?2)",
                params![job_id.to_string(), content],
            )
            .unwrap();
        import::process(
            &current_core().unwrap().store,
            Uuid::parse_str(&user_id).unwrap(),
            job_id,
        );
        let failed = finished_job(&token, &job_id.to_string())["data"].clone();
        assert_eq!(
            (4, 0),
            (
                failed["status"].as_i64().unwrap(),
                failed["processedCount"].as_i64().unwrap()
            )
        );
        assert_eq!(
            "The import target was deleted or removed while the import ran.",
            failed["failureReason"]
        );

        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_restore_post, &route).status
        );
        let job_route = serde_json::json!({"token": token, "route": {"id": job_id}}).to_string();
        let retried = call(fortuna_api_import_jobs_by_id_retry_post, &job_route);
        assert_eq!(FORTUNA_STATUS_ACCEPTED, retried.status, "{}", retried.body);
        let retried = body_of(&retried);
        assert_eq!(
            "Import job retry queued successfully.",
            retried["messages"][0]
        );
        assert_eq!(
            (1, 3),
            (
                retried["data"]["status"].as_i64().unwrap(),
                retried["data"]["sourceType"].as_i64().unwrap()
            )
        );
        let completed = finished_job(&token, &job_id.to_string())["data"].clone();
        assert_eq!((3, 1, 1, 0, 0), counts(&completed));
        // A finished job is not run again.
        import::process(
            &current_core().unwrap().store,
            Uuid::parse_str(&user_id).unwrap(),
            job_id,
        );
        assert_eq!(
            (3, 1, 1, 0, 0),
            counts(&finished_job(&token, &job_id.to_string())["data"])
        );
        let again = call(fortuna_api_import_jobs_by_id_retry_post, &job_route);
        assert_eq!(FORTUNA_STATUS_CONFLICT, again.status);
        assert_eq!(
            "Only a failed import job can be retried.",
            body_of(&again)["errors"][0]
        );
        let missing = call(
            fortuna_api_import_jobs_by_id_retry_post,
            &serde_json::json!({"token": token, "route": {"id": Uuid::new_v4()}}).to_string(),
        );
        assert_eq!(
            (FORTUNA_STATUS_NOT_FOUND, "The import job was not found."),
            (
                missing.status,
                body_of(&missing)["errors"][0].as_str().unwrap()
            )
        );

        stop();
        let _ = std::fs::remove_file(path);
    }

    // Data-set exports (UC-73, #200)

    fn exported(token: &str, body: Value) -> (Value, Vec<u8>) {
        let response = call(
            fortuna_api_exports_post,
            &serde_json::json!({"token": token, "body": body}).to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        let body = body_of(&response);
        let content = STANDARD
            .decode(body["data"]["content"].as_str().unwrap())
            .unwrap();
        (body, content)
    }

    #[test]
    fn given_records_when_exported_then_csv_xlsx_and_pdf_carry_rows_and_totals() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let ledger = aggregation_ledger(&token);
        let request = |format: &str, extra: Value| {
            let mut body = serde_json::json!({"recordSet": " Transactions ",
                "columns": ["categoryName", "amount", "occurredOn"],
                "filters": [{"field": "direction", "operator": "eq", "value": "Expense"},
                    {"field": "amount", "operator": "gte", "value": "50"}],
                "sorts": [{"field": "amount"}], "format": format});
            for (field, value) in extra.as_object().unwrap() {
                body[field] = value.clone();
            }
            body
        };

        // CSV in the locale asked for: its separator, numbers and dates; the currency column
        // added for the money column; totals by currency without a display currency.
        let (csv, content) = exported(
            &token,
            request("CSV", serde_json::json!({"locale": "en-us"})),
        );
        assert_eq!("The export was created successfully.", csv["messages"][0]);
        let data = &csv["data"];
        assert_eq!(
            (1, 1, 3, "text/csv; charset=utf-8"),
            (
                data["delivery"].as_i64().unwrap(),
                data["format"].as_i64().unwrap(),
                data["rowCount"].as_i64().unwrap(),
                data["contentType"].as_str().unwrap()
            )
        );
        let file_name = data["fileName"].as_str().unwrap();
        assert!(
            file_name.starts_with("fortuna-transactions-") && file_name.ends_with(".csv"),
            "{file_name}"
        );
        assert_eq!("fortuna-transactions-.csv".len() + 14, file_name.len());
        assert_eq!(&[0xEF, 0xBB, 0xBF], &content[..3]);
        assert_eq!(
            "categoryName,amount,occurredOn,currencyCode\n\
             Food,50,1/20/2026,BRL\n\
             Groceries,100,1/10/2026,BRL\n\
             Rent,300,2/5/2026,BRL\n\
             \n\
             Totals\n\
             Column,Currency,Value\n\
             amount,BRL,450\n",
            String::from_utf8(content[3..].to_vec()).unwrap()
        );

        // The default locale is pt-BR; text that could run as a formula is neutralized and
        // text holding the separator is quoted; a display currency converts the totals.
        expense(&token, &ledger.wallet, &ledger.food, "12.5", "2026-03-01");
        let formula = create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": ledger.wallet, "direction": 1,
                "amount": "1", "occurredOn": "2026-03-02", "categoryId": ledger.food,
                "description": "=SUM(A1);x"}),
        );
        let (_, content) = exported(
            &token,
            serde_json::json!({"recordSet": "transactions",
                "columns": ["description", "amount", "occurredOn", "currencyCode"],
                "filters": [{"field": "occurredOn", "operator": "gte", "value": "2026-02-10"}],
                "sorts": [{"field": "occurredOn"}], "format": "csv",
                "displayCurrencyCode": "brl"}),
        );
        assert_eq!(
            "description;amount;occurredOn;currencyCode\n\
             ;10;10/02/2026;USD\n\
             ;12,5;01/03/2026;BRL\n\
             \"'=SUM(A1);x\";1;02/03/2026;BRL\n\
             \n\
             Totals\n\
             Column;Currency;Value\n\
             amount;BRL;63,5\n",
            String::from_utf8(content[3..].to_vec()).unwrap()
        );
        assert!(!formula.is_empty());

        // A workbook: one sheet of the same cells, the totals below a blank row.
        let (xlsx, content) = exported(&token, request(" Excel ", serde_json::json!({})));
        assert_eq!(
            (
                2,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            ),
            (
                xlsx["data"]["format"].as_i64().unwrap(),
                xlsx["data"]["contentType"].as_str().unwrap()
            )
        );
        assert!(
            xlsx["data"]["fileName"]
                .as_str()
                .unwrap()
                .ends_with(".xlsx")
        );
        let mut workbook = ZipArchive::new(Cursor::new(content)).unwrap();
        let mut sheet = String::new();
        workbook
            .by_name("xl/worksheets/sheet1.xml")
            .unwrap()
            .read_to_string(&mut sheet)
            .unwrap();
        let cells: Vec<(String, String)> = sheet
            .split("<c r=\"")
            .skip(1)
            .map(|cell| {
                let reference = cell.split('"').next().unwrap().to_owned();
                let text = cell
                    .split("<t>")
                    .nth(1)
                    .unwrap()
                    .split("</t>")
                    .next()
                    .unwrap();
                (reference, text.to_owned())
            })
            .collect();
        let expected: Vec<(String, String)> = [
            ("A1", "categoryName"),
            ("B1", "amount"),
            ("C1", "occurredOn"),
            ("D1", "currencyCode"),
            ("A2", "Food"),
            ("B2", "50"),
            ("C2", "20/01/2026"),
            ("D2", "BRL"),
            ("A3", "Groceries"),
            ("B3", "100"),
            ("C3", "10/01/2026"),
            ("D3", "BRL"),
            ("A4", "Rent"),
            ("B4", "300"),
            ("C4", "05/02/2026"),
            ("D4", "BRL"),
            ("A6", "Totals"),
            ("A7", "Column"),
            ("B7", "Currency"),
            ("C7", "Value"),
            ("A8", "amount"),
            ("B8", "BRL"),
            ("C8", "450"),
        ]
        .iter()
        .map(|(reference, text)| ((*reference).to_owned(), (*text).to_owned()))
        .collect();
        assert_eq!(expected, cells);
        assert!(!sheet.contains("<row r=\"5\""), "{sheet}");
        for part in [
            "[Content_Types].xml",
            "_rels/.rels",
            "xl/workbook.xml",
            "xl/_rels/workbook.xml.rels",
        ] {
            assert!(workbook.by_name(part).is_ok(), "{part}");
        }

        // A PDF: a title, the header, one line per row and the totals, with a valid xref.
        let (pdf, content) = exported(
            &token,
            request("pdf", serde_json::json!({"locale": "en-US"})),
        );
        assert_eq!("application/pdf", pdf["data"]["contentType"]);
        let text = content
            .iter()
            .map(|byte| char::from(*byte))
            .collect::<String>();
        assert!(text.starts_with("%PDF-1.4\n") && text.ends_with("%%EOF"));
        for line in [
            "(Fortuna export: transactions) Tj T*",
            "(categoryName | amount | occurredOn | currencyCode) Tj T*",
            "(Food | 50 | 1/20/2026 | BRL) Tj T*",
            "(Totals) Tj T*",
            "(amount | BRL | 450) Tj T*",
        ] {
            assert!(text.contains(line), "{line}");
        }
        let start: usize = text
            .rsplit("startxref\n")
            .next()
            .unwrap()
            .trim_end_matches("\n%%EOF")
            .parse()
            .unwrap();
        assert!(text[start..].starts_with("xref\n0 6\n"));
        let second = text[start..].lines().nth(4).unwrap();
        let offset: usize = second[..10].parse().unwrap();
        assert!(text[offset..].starts_with("2 0 obj\n<< /Type /Pages /Count 1"));

        // The validator's and the reader's refusals.
        let refusal = |body: Value| {
            let response = call(
                fortuna_api_exports_post,
                &serde_json::json!({"token": token, "body": body}).to_string(),
            );
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, response.status,
                "{}",
                response.body
            );
            body_of(&response)["errors"].clone()
        };
        assert_eq!(
            serde_json::json!([
                "RecordSet is required.",
                "At least one column is required.",
                "Format must be one of: csv, xlsx, pdf."
            ]),
            refusal(serde_json::json!({}))
        );
        assert_eq!(
            serde_json::json!([
                "Columns must not contain duplicates.",
                "Locale must be a specific culture name.",
                "DisplayCurrencyCode must be a three-letter currency code.",
                "Every filter value is required.",
                "Every sort field is required."
            ]),
            refusal(
                serde_json::json!({"recordSet": "tags", "columns": ["name", "Name"],
                "format": "pdf", "locale": "xx-YY", "displayCurrencyCode": "EURO",
                "filters": [{"field": "name", "value": null}], "sorts": [{"field": " "}]})
            )
        );
        assert_eq!(
            serde_json::json!(["The display currency is not supported."]),
            refusal(request(
                "csv",
                serde_json::json!({"displayCurrencyCode": "XYZ"})
            ))
        );
        assert_eq!(
            serde_json::json!(["Column 'colour' is not supported by record set 'tags'."]),
            refusal(
                serde_json::json!({"recordSet": "tags", "columns": ["colour"],
                "format": "csv"})
            )
        );

        stop();
        let _ = std::fs::remove_file(path);
    }

    // Table report (UC-67, #200)

    fn table(token: &str, body: Value) -> Response {
        call(
            fortuna_api_reports_table_post,
            &serde_json::json!({"token": token, "body": body}).to_string(),
        )
    }

    fn tabled(token: &str, body: Value) -> Value {
        let response = table(token, body);
        assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        body_of(&response)
    }

    fn column_of(report: &Value, column: &str) -> Vec<Value> {
        report["data"]["rows"]
            .as_array()
            .unwrap()
            .iter()
            .map(|row| row[column].clone())
            .collect()
    }

    #[test]
    fn given_records_when_queried_as_a_table_then_rows_filter_sort_page_and_total() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let ledger = aggregation_ledger(&token);
        let expenses = |extra: Value| {
            let mut body = serde_json::json!({"recordSet": "Transactions",
                "columns": ["categoryName", "amount", "direction", "occurredOn", "currencyCode"],
                "filters": [{"field": "direction", "operator": "eq", "value": "expense"},
                    {"field": "amount", "operator": "gte", "value": "50"}],
                "sorts": []});
            for (field, value) in extra.as_object().unwrap() {
                body[field] = value.clone();
            }
            tabled(&token, body)
        };

        // Live rows, newest first by default, with every selected column, and a money total
        // converted per currency and date.
        let report = expenses(serde_json::json!({}));
        assert_eq!(
            "The table was retrieved successfully.",
            report["messages"][0]
        );
        let data = &report["data"];
        assert_eq!("transactions", data["recordSet"]);
        assert_eq!(
            serde_json::json!([
                {"name": "categoryName", "type": 2, "isNumeric": false, "currencyColumn": null},
                {"name": "amount", "type": 4, "isNumeric": true, "currencyColumn": "currencyCode"},
                {"name": "direction", "type": 8, "isNumeric": false, "currencyColumn": null},
                {"name": "occurredOn", "type": 6, "isNumeric": false, "currencyColumn": null},
                {"name": "currencyCode", "type": 2, "isNumeric": false, "currencyColumn": null}
            ]),
            data["columns"]
        );
        assert_eq!(
            serde_json::json!({"categoryName": "Rent", "amount": "300", "direction": "Expense",
                "occurredOn": "2026-02-05", "currencyCode": "BRL"}),
            data["rows"][0]
        );
        assert_eq!(
            vec!["Rent", "Food", "Groceries"],
            column_of(&report, "categoryName")
        );
        assert_eq!(
            (3, 1, 100),
            (
                data["totalCount"].as_i64().unwrap(),
                data["pageNumber"].as_i64().unwrap(),
                data["pageSize"].as_i64().unwrap()
            )
        );
        let total = &data["totals"][0];
        assert_eq!(
            ("amount", "BRL", "450", true),
            (
                total["column"].as_str().unwrap(),
                total["currencyCode"].as_str().unwrap(),
                total["value"].as_str().unwrap(),
                total["isFullyConverted"].as_bool().unwrap()
            )
        );
        assert_eq!(
            vec!["2026-01-10", "2026-01-20", "2026-02-05"],
            total["conversions"]
                .as_array()
                .unwrap()
                .iter()
                .map(|conversion| conversion["figureDate"].as_str().unwrap())
                .collect::<Vec<_>>()
        );

        // Sorts, then pages.
        let first = expenses(serde_json::json!({"sorts": [{"field": "AMOUNT"}], "pageSize": 2}));
        assert_eq!(vec!["50", "100"], column_of(&first, "amount"));
        assert_eq!(3, first["data"]["totalCount"]);
        let second = expenses(
            serde_json::json!({"sorts": [{"field": "amount"}], "pageSize": 2,
            "pageNumber": 2}),
        );
        assert_eq!(vec!["300"], column_of(&second, "amount"));
        let descending = expenses(serde_json::json!({"sorts":
            [{"field": "categoryName", "descending": true}]}));
        assert_eq!(
            vec!["Rent", "Groceries", "Food"],
            column_of(&descending, "categoryName")
        );

        // Nulls sort last ascending and first descending; ties fall back to the id; a null
        // matches no filter, not even "not equal".
        let by_counterparty = |descending: bool| {
            column_of(
                &expenses(
                    serde_json::json!({"columns": ["categoryName", "counterpartyName"],
                    "sorts": [{"field": "counterpartyName", "descending": descending}]}),
                ),
                "counterpartyName",
            )
        };
        assert_eq!(
            vec![Value::from("Market"), Value::Null, Value::Null],
            by_counterparty(false)
        );
        assert_eq!(
            vec![Value::Null, Value::Null, Value::from("Market")],
            by_counterparty(true)
        );
        let tied = column_of(
            &expenses(serde_json::json!({"columns": ["id"],
                "sorts": [{"field": "direction"}]})),
            "id",
        );
        let mut ascending = tied.clone();
        ascending.sort_by(|left, right| left.as_str().cmp(&right.as_str()));
        assert_eq!(ascending, tied);
        assert_eq!(
            0,
            expenses(serde_json::json!({"filters": [
                {"field": "counterpartyName", "operator": "ne", "value": "Market"}]}))["data"]["totalCount"]
        );
        assert_eq!(
            1,
            expenses(serde_json::json!({"filters": [
                {"field": "counterpartyName", "operator": "contains", "value": ""}]}))["data"]["totalCount"]
        );

        // Text filters: case-insensitive patterns, exact equality.
        let names = |operator: &str, value: &str| {
            column_of(
                &expenses(serde_json::json!({"filters": [
                    {"field": "direction", "operator": "eq", "value": "Expense"},
                    {"field": "amount", "operator": "gte", "value": "50"},
                    {"field": "categoryName", "operator": operator, "value": value}]})),
                "categoryName",
            )
        };
        assert_eq!(vec!["Groceries"], names("contains", "OCER"));
        assert_eq!(vec!["Rent"], names("startsWith", "re"));
        assert_eq!(vec!["Food"], names("endswith", "OD"));
        assert_eq!(Vec::<Value>::new(), names("eq", "food"));
        assert_eq!(vec!["Food", "Groceries"], names("ne", "Rent"));

        // Other currencies convert at the figure's date; without a rate, the total is empty.
        let dollars = tabled(
            &token,
            serde_json::json!({"recordSet": "transactions", "columns": ["amount"],
                "filters": [{"field": "currencyCode", "operator": "eq", "value": "USD"}],
                "sorts": []}),
        );
        assert_eq!(
            serde_json::json!([{"amount": "10"}]),
            dollars["data"]["rows"]
        );
        let conversion = &dollars["data"]["totals"][0]["conversions"][0];
        assert_eq!(
            ("USD", "10", "50", "5"),
            (
                conversion["sourceCurrencyCode"].as_str().unwrap(),
                conversion["sourceValue"].as_str().unwrap(),
                conversion["convertedValue"].as_str().unwrap(),
                conversion["appliedRate"].as_str().unwrap()
            )
        );
        let euros = expenses(serde_json::json!({"displayCurrencyCode": "eur"}));
        assert_eq!(Value::Null, euros["data"]["totals"][0]["value"]);
        assert_eq!(false, euros["data"]["totals"][0]["isFullyConverted"]);
        assert_eq!(
            serde_json::json!([{"baseCurrencyCode": "BRL", "quoteCurrencyCode": "EUR"}]),
            euros["data"]["missingRates"]
        );

        // Other record sets: their joins, default orders and non-monetary totals.
        let card = create_card(&token, "BRL");
        charge(&token, &card, &ledger.food, 1, "20", "2026-03-02");
        let accounts = tabled(
            &token,
            serde_json::json!({"recordSet": "accounts",
                "columns": ["name", "openingBalance", "accountType"], "filters": [], "sorts": []}),
        );
        assert_eq!(
            vec!["Dollars", "Savings", "Wallet"],
            column_of(&accounts, "name")
        );
        assert_eq!(
            Value::from("0"),
            accounts["data"]["rows"][0]["openingBalance"]
        );
        let today = chrono::Utc::now().date_naive().to_string();
        assert_eq!(
            vec![today.as_str(), today.as_str()],
            accounts["data"]["totals"][0]["conversions"]
                .as_array()
                .unwrap()
                .iter()
                .map(|conversion| conversion["figureDate"].as_str().unwrap())
                .collect::<Vec<_>>()
        );

        // A closed account's transactions and a deleted transaction's attachments are gone.
        let old = account_in(&token, "Old", "BRL", "0");
        let receipt_holder = expense(&token, &old, &ledger.food, "70", "2026-03-03");
        let attached = call(
            fortuna_api_transactions_by_id_attachments_post,
            &serde_json::json!({"token": token, "route": {"id": receipt_holder},
                "body": {"fileName": "receipt.pdf", "contentType": "application/pdf",
                    "content": "JVBERi0xLjQ="}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, attached.status, "{}", attached.body);
        let seventy = serde_json::json!({"recordSet": "transactions",
            "columns": ["attachmentNames"],
            "filters": [{"field": "amount", "operator": "eq", "value": "70"}], "sorts": []});
        assert_eq!(
            serde_json::json!([{"attachmentNames": "receipt.pdf"}]),
            tabled(&token, seventy.clone())["data"]["rows"]
        );
        let attachments = serde_json::json!({"recordSet": "attachments",
            "columns": ["fileName", "sizeInBytes"], "filters": [], "sorts": []});
        assert_eq!(1, tabled(&token, attachments.clone())["data"]["totalCount"]);
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_delete, &routed(&token, &old)).status
        );
        assert_eq!(0, tabled(&token, seventy)["data"]["totalCount"]);
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &routed(&token, &receipt_holder)
            )
            .status
        );
        assert_eq!(0, tabled(&token, attachments)["data"]["totalCount"]);

        let cards = tabled(
            &token,
            serde_json::json!({"recordSet": "creditcards", "columns": ["name", "closingDay"],
                "filters": [], "sorts": []}),
        );
        assert_eq!(
            serde_json::json!([5]),
            serde_json::json!(column_of(&cards, "closingDay"))
        );
        assert_eq!(
            serde_json::json!([{"column": "closingDay", "currencyCode": null, "value": "5",
                "isFullyConverted": false, "conversions": [{"sourceCurrencyCode": null,
                    "sourceValue": "5", "figureDate": null, "convertedValue": "5",
                    "appliedRate": null, "rateDate": null, "rateSource": null,
                    "unconvertedReason": null}]}]),
            cards["data"]["totals"]
        );
        let categories = tabled(
            &token,
            serde_json::json!({"recordSet": "categories", "columns": ["name", "parentName"],
                "filters": [{"field": "parentName", "operator": "eq", "value": "Food"}],
                "sorts": []}),
        );
        assert_eq!(
            serde_json::json!([{"name": "Groceries", "parentName": "Food"}]),
            categories["data"]["rows"]
        );
        let statements = tabled(
            &token,
            serde_json::json!({"recordSet": "creditCardStatements",
                "columns": ["creditCardName", "purchaseTotal", "amountDue", "status"],
                "filters": [], "sorts": []}),
        );
        assert_eq!(
            serde_json::json!({"creditCardName": "Card BRL", "purchaseTotal": "20",
                "amountDue": "20", "status": "Open"}),
            statements["data"]["rows"][0]
        );
        let transfers = tabled(
            &token,
            serde_json::json!({"recordSet": "transfers",
                "columns": ["occurredOn", "appliedRate"], "filters": [], "sorts": []}),
        );
        assert_eq!(
            serde_json::json!([{"occurredOn": "2026-01-12", "appliedRate": null}]),
            transfers["data"]["rows"]
        );
        assert_eq!("0", transfers["data"]["totals"][0]["value"]);
        let deleted_only = tabled(
            &token,
            serde_json::json!({"recordSet": "transactions", "columns": ["amount"],
                "filters": [{"field": "amount", "operator": "eq", "value": "999"}],
                "sorts": []}),
        );
        assert_eq!(0, deleted_only["data"]["totalCount"]);
        assert_eq!(serde_json::json!([]), deleted_only["data"]["totals"]);

        // The reader's refusals name what it does not support.
        let refusal = |body: Value| {
            let response = table(&token, body);
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, response.status,
                "{}",
                response.body
            );
            body_of(&response)["errors"].clone()
        };
        let query = |record_set: &str, columns: Value, filters: Value, sorts: Value| {
            serde_json::json!({"recordSet": record_set, "columns": columns,
                "filters": filters, "sorts": sorts})
        };
        assert_eq!(
            serde_json::json!([
                "Record set 'nope' is not supported. Supported record sets: accounts, attachments, budgets, categories, connections, counterparties, creditCards, creditCardStatements, goals, importJobs, installmentPlans, investmentMovements, investments, investmentValuations, recurringTransactions, tags, transactions, transfers."
            ]),
            refusal(query(
                "nope",
                serde_json::json!(["id"]),
                serde_json::json!([]),
                serde_json::json!([])
            ))
        );
        assert_eq!(
            serde_json::json!(["Column 'colour' is not supported by record set 'tags'."]),
            refusal(query(
                "tags",
                serde_json::json!(["name", "colour"]),
                serde_json::json!([]),
                serde_json::json!([])
            ))
        );
        assert_eq!(
            serde_json::json!(["Filter field 'colour' is not supported by record set 'tags'."]),
            refusal(query(
                "tags",
                serde_json::json!(["name"]),
                serde_json::json!([{"field": "colour", "operator": "eq", "value": "x"}]),
                serde_json::json!([])
            ))
        );
        assert_eq!(
            serde_json::json!(["Filter operator 'gt' is not supported for field 'name'."]),
            refusal(query(
                "tags",
                serde_json::json!(["name"]),
                serde_json::json!([{"field": "NAME", "operator": "gt", "value": "x"}]),
                serde_json::json!([])
            ))
        );
        assert_eq!(
            serde_json::json!(["Filter operator 'gte' is not supported for field 'id'."]),
            refusal(query(
                "tags",
                serde_json::json!(["name"]),
                serde_json::json!([{"field": "id", "operator": "gte", "value": Uuid::new_v4()}]),
                serde_json::json!([])
            ))
        );
        assert_eq!(
            serde_json::json!(["Filter value 'abc' is invalid for field 'amount'."]),
            refusal(query(
                "transactions",
                serde_json::json!(["amount"]),
                serde_json::json!([{"field": "amount", "operator": "lt", "value": "abc"}]),
                serde_json::json!([])
            ))
        );
        assert_eq!(
            serde_json::json!(["Sort field 'colour' is not supported by record set 'tags'."]),
            refusal(query(
                "tags",
                serde_json::json!(["name"]),
                serde_json::json!([]),
                serde_json::json!([{"field": "colour"}])
            ))
        );

        // The HTTP validator's messages, in its order.
        assert_eq!(
            serde_json::json!(["RecordSet is required.", "At least one column is required."]),
            refusal(serde_json::json!({}))
        );
        assert_eq!(
            serde_json::json!([
                "Columns must not contain duplicates.",
                "PageNumber must be at least 1.",
                "PageSize must be at least 1.",
                "Filters must be a list; send an empty list for none.",
                "Every sort field is required.",
                "DisplayCurrencyCode must be a three-letter currency code."
            ]),
            refusal(
                serde_json::json!({"recordSet": "tags", "columns": ["name", " NAME "],
                "pageNumber": 0, "pageSize": 0, "filters": null, "sorts": [{"field": ""}],
                "displayCurrencyCode": "EURO"})
            )
        );
        assert_eq!(
            serde_json::json!([
                "Every filter operator is required.",
                "Every filter value is required."
            ]),
            refusal(query(
                "tags",
                serde_json::json!(["name"]),
                serde_json::json!([{"field": "name", "operator": "", "value": null}]),
                serde_json::json!([])
            ))
        );
        let unsupported = table(
            &token,
            serde_json::json!({"recordSet": "tags", "columns": ["name"],
                "displayCurrencyCode": "XYZ"}),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, unsupported.status);
        let unsupported = body_of(&unsupported);
        assert_eq!(
            serde_json::json!(["The display currency is not supported."]),
            unsupported["errors"]
        );
        assert_eq!(
            "Currency 'XYZ' is not present in the reference set.",
            unsupported["messages"][0]
        );

        stop();
        let _ = std::fs::remove_file(path);
    }

    // Net position and projections (UC-70, UC-71, UC-72, #200).

    fn queried(function: NativeOperationFunction, token: &str, query: Value) -> Response {
        call(
            function,
            &serde_json::json!({"token": token, "query": query}).to_string(),
        )
    }

    #[test]
    fn given_accounts_cards_and_investments_when_the_net_position_is_asked_then_each_currency_nets_and_converts()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let today = chrono::Utc::now().date_naive();
        let day = |offset: i64| (today + chrono::Duration::days(offset)).to_string();
        let category = test_category(&token);
        let wallet = account_in(&token, "Wallet", "BRL", "1000");
        create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": wallet, "direction": 2, "amount": "200",
                "occurredOn": day(-1), "categoryId": category, "tags": []}),
        );
        expense(&token, &wallet, &category, "50", &day(0));
        expense(&token, &wallet, &category, "999", &day(1));
        account_in(&token, "Dollars", "USD", "100");
        rate(&token, "USD", "BRL", "5", "2026-01-01");
        let closed = account_in(&token, "Closed", "BRL", "5000");
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_accounts_by_id_delete, &routed(&token, &closed)).status
        );
        let card = create_card(&token, "BRL");
        charge(&token, &card, &category, 1, "300", &day(0));
        let fund = create_owned(
            fortuna_api_investments_post,
            &token,
            serde_json::json!({"instrument": "Fund", "investmentType": 1, "currencyCode": "BRL"}),
        );
        let valued = call(
            fortuna_api_investments_by_id_valuations_post,
            &serde_json::json!({"token": token, "route": {"id": fund},
                "body": {"value": "500", "valuedOn": day(-1)}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, valued.status, "{}", valued.body);

        let position = queried(
            fortuna_api_reports_net_position_get,
            &token,
            serde_json::json!({}),
        );

        assert_eq!(FORTUNA_STATUS_OK, position.status, "{}", position.body);
        let position = body_of(&position);
        assert_eq!(
            serde_json::json!(["The net position was retrieved successfully."]),
            position["messages"]
        );
        let data = &position["data"];
        assert_eq!(today.to_string(), data["asOf"]);
        assert_eq!("BRL", data["displayCurrencyCode"]);
        // 1150 + 500 - 300, plus 100 USD at 5.
        assert_eq!("1850", data["total"]);
        assert_eq!(Value::Bool(true), data["isFullyConverted"]);
        assert_eq!(serde_json::json!([]), data["missingRates"]);
        assert_eq!(
            serde_json::json!([
                {"sourceCurrencyCode": "BRL", "financialAccounts": "1150", "investments": "500",
                    "creditCards": "300", "sourceNet": "1350", "displayNet": "1350",
                    "appliedRate": null, "rateDate": null, "rateSource": null,
                    "unconvertedReason": null},
                {"sourceCurrencyCode": "USD", "financialAccounts": "100", "investments": "0",
                    "creditCards": "0", "sourceNet": "100", "displayNet": "500",
                    "appliedRate": "5", "rateDate": "2026-01-01", "rateSource": 2,
                    "unconvertedReason": null}
            ]),
            data["currencyGroups"]
        );

        // Before the records were created only the accounts' opening balances count.
        let yesterday = body_of(&queried(
            fortuna_api_reports_net_position_get,
            &token,
            serde_json::json!({"asOf": day(-1), "displayCurrencyCode": "brl"}),
        ));
        assert_eq!("1500", yesterday["data"]["total"]);
        assert_eq!(
            "1000",
            yesterday["data"]["currencyGroups"][0]["financialAccounts"]
        );
        assert_eq!("0", yesterday["data"]["currencyGroups"][0]["creditCards"]);
        assert_eq!("0", yesterday["data"]["currencyGroups"][0]["investments"]);

        let euros = create_card(&token, "EUR");
        charge(&token, &euros, &category, 1, "10", &day(0));
        let partial = body_of(&queried(
            fortuna_api_reports_net_position_get,
            &token,
            serde_json::json!({}),
        ));
        assert_eq!(
            serde_json::json!([
                "The net position was returned by source currency because one or more rates were unavailable."
            ]),
            partial["messages"]
        );
        assert_eq!(Value::Null, partial["data"]["total"]);
        assert_eq!(Value::Bool(false), partial["data"]["isFullyConverted"]);
        assert_eq!(
            serde_json::json!([{"baseCurrencyCode": "EUR", "quoteCurrencyCode": "BRL"}]),
            partial["data"]["missingRates"]
        );
        let eur = &partial["data"]["currencyGroups"][1];
        assert_eq!("EUR", eur["sourceCurrencyCode"]);
        assert_eq!("-10", eur["sourceNet"]);
        assert_eq!(Value::Null, eur["displayNet"]);
        assert_eq!(
            "No exchange rate has ever been stored for this currency pair.",
            eur["unconvertedReason"]
        );

        let invalid = queried(
            fortuna_api_reports_net_position_get,
            &token,
            serde_json::json!({"displayCurrencyCode": "US", "asOf": "1800-01-01"}),
        );
        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, invalid.status,
            "{}",
            invalid.body
        );
        assert_eq!(
            serde_json::json!([
                "DisplayCurrencyCode must be a three-letter currency code.",
                "AsOf must be between 1900-01-01 and 2100-12-31."
            ]),
            body_of(&invalid)["errors"]
        );
        let unsupported = queried(
            fortuna_api_reports_net_position_get,
            &token,
            serde_json::json!({"displayCurrencyCode": "XYZ"}),
        );
        assert_eq!(FORTUNA_STATUS_BAD_REQUEST, unsupported.status);
        let unsupported = body_of(&unsupported);
        assert_eq!(
            "The display currency is not supported.",
            unsupported["errors"][0]
        );
        assert_eq!(
            "Currency 'XYZ' is not present in the reference set.",
            unsupported["messages"][0]
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_installments_and_closed_statements_when_commitments_are_listed_then_each_is_due_converted_and_ordered()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let today = chrono::Utc::now().date_naive();
        let category = test_category(&token);
        let card = create_card(&token, "BRL");
        charge(&token, &card, &category, 1, "120", "2026-01-10");
        let past = body_of(&statements_of(&token, &card, serde_json::json!({})))["data"][0]["id"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_statements_by_id_close_post,
                &routed(&token, &past)
            )
            .status
        );
        let plan = record_plan(
            &token,
            serde_json::json!({"creditCardId": card, "categoryId": category,
                "totalAmount": "90", "installmentCount": 3,
                "purchasedOn": today.to_string()}),
        );
        let installments = body_of(&plan)["data"]["installments"].clone();

        let listed = queried(
            fortuna_api_projections_commitments_get,
            &token,
            serde_json::json!({"horizonDays": 366}),
        );

        assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
        let listed = body_of(&listed);
        assert_eq!(
            serde_json::json!(["The committed obligations were retrieved successfully."]),
            listed["messages"]
        );
        let data = &listed["data"];
        assert_eq!(today.to_string(), data["asOf"]);
        assert_eq!(
            (today + chrono::Duration::days(366)).to_string(),
            data["through"]
        );
        // The installment dated today is not future; the two others are, due with their
        // statements; the overdue statement comes first.
        assert_eq!("180", data["total"]);
        let items = data["items"].as_array().unwrap();
        assert_eq!(3, items.len());
        assert_eq!(past, items[0]["id"]);
        assert_eq!(2, items[0]["kind"]);
        assert_eq!(Value::Bool(true), items[0]["isOverdue"]);
        let past_statement = statement_of(&token, &past);
        let due =
            NaiveDate::parse_from_str(past_statement["dueDate"].as_str().unwrap(), "%Y-%m-%d")
                .unwrap();
        assert_eq!((today - due).num_days(), items[0]["daysOverdue"]);
        assert_eq!(past_statement["periodStart"], items[0]["cycleStart"]);
        assert_eq!("120", items[0]["amount"]);
        assert_eq!("120", items[0]["displayAmount"]);
        for (item, installment) in items[1..]
            .iter()
            .zip(installments.as_array().unwrap()[1..].iter())
        {
            assert_eq!(installment["transactionId"], item["id"]);
            assert_eq!(1, item["kind"]);
            assert_eq!(Value::Bool(false), item["isOverdue"]);
            assert_eq!(0, item["daysOverdue"]);
            assert_eq!("30", item["amount"]);
            let statement = statement_of(&token, installment["statementId"].as_str().unwrap());
            assert_eq!(statement["dueDate"], item["dueDate"]);
            assert_eq!(statement["periodEnd"], item["cycleEnd"]);
        }
        let period_totals: Vec<&str> = data["periods"]
            .as_array()
            .unwrap()
            .iter()
            .map(|period| period["total"].as_str().unwrap())
            .collect();
        assert_eq!(vec!["120", "30", "30"], period_totals);
        assert!(
            data["periods"][0]["periodStart"]
                .as_str()
                .unwrap()
                .ends_with("-01")
        );

        let short = body_of(&queried(
            fortuna_api_projections_commitments_get,
            &token,
            serde_json::json!({"horizonDays": 1}),
        ));
        assert_eq!("120", short["data"]["total"]);

        let euros = create_card(&token, "EUR");
        charge(&token, &euros, &category, 1, "10", "2026-01-10");
        let euro_statement = body_of(&statements_of(&token, &euros, serde_json::json!({})))["data"]
            [0]["id"]
            .as_str()
            .unwrap()
            .to_owned();
        call(
            fortuna_api_statements_by_id_close_post,
            &routed(&token, &euro_statement),
        );
        let partial = body_of(&queried(
            fortuna_api_projections_commitments_get,
            &token,
            serde_json::json!({"horizonDays": 30}),
        ));
        assert_eq!(
            serde_json::json!([
                "The committed obligations include source amounts because one or more rates were unavailable."
            ]),
            partial["messages"]
        );
        assert_eq!(Value::Null, partial["data"]["total"]);
        assert_eq!(
            serde_json::json!([{"baseCurrencyCode": "EUR", "quoteCurrencyCode": "BRL"}]),
            partial["data"]["missingRates"]
        );

        for (horizon, error) in [
            (0, "HorizonDays must be greater than zero."),
            (
                367,
                "HorizonDays cannot exceed the configured maximum of 366 days.",
            ),
        ] {
            let refused = queried(
                fortuna_api_projections_commitments_get,
                &token,
                serde_json::json!({"horizonDays": horizon}),
            );
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, refused.status,
                "{}",
                refused.body
            );
            assert_eq!(error, body_of(&refused)["errors"][0]);
        }
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_rules_obligations_and_history_when_cash_flow_is_projected_then_each_period_rolls_the_balance_forward()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let today = chrono::Utc::now().date_naive();
        let day = |offset: i64| (today + chrono::Duration::days(offset)).to_string();
        let category = test_category(&token);
        let wallet = account_in(&token, "Wallet", "BRL", "1000");
        expense(&token, &wallet, &category, "100", &day(0));
        account_in(&token, "Dollars", "USD", "10");
        rate(&token, "USD", "BRL", "5", "2026-01-01");
        let project = |query: Value| queried(fortuna_api_projections_cash_flow_get, &token, query);

        let flat = project(serde_json::json!({"horizonDays": 14, "periodicity": 1,
            "includeEstimate": true}));
        assert_eq!(FORTUNA_STATUS_OK, flat.status, "{}", flat.body);
        let flat = body_of(&flat);
        assert_eq!(
            serde_json::json!(["The cash-flow projection was retrieved successfully."]),
            flat["messages"]
        );
        assert_eq!("950", flat["data"]["startingBalance"]);
        assert_eq!(
            "No recurring transactions or committed obligations fall within the horizon.",
            flat["data"]["flatReason"]
        );
        assert_eq!(
            "The estimated component was omitted because fewer than 30 days of history are available.",
            flat["data"]["estimateOmittedReason"]
        );
        assert_eq!(14, flat["data"]["periods"].as_array().unwrap().len());
        assert_eq!(
            serde_json::json!([{"baseCurrencyCode": "USD", "quoteCurrencyCode": "BRL",
                "rate": "5", "rateDate": "2026-01-01", "source": 2}]),
            flat["data"]["rates"]
        );

        // A weekly earning from tomorrow, an overdue statement and older history.
        let rule = create_owned(
            fortuna_api_recurring_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": wallet, "categoryId": category,
                "direction": 2, "amount": "10", "frequency": 1, "startsOn": day(1)}),
        );
        let card = create_card(&token, "BRL");
        charge(&token, &card, &category, 1, "300", "2026-01-10");
        let statement =
            body_of(&statements_of(&token, &card, serde_json::json!({})))["data"][0]["id"]
                .as_str()
                .unwrap()
                .to_owned();
        call(
            fortuna_api_statements_by_id_close_post,
            &routed(&token, &statement),
        );
        let old = expense(&token, &wallet, &category, "90", &day(-40));

        let daily = body_of(&project(serde_json::json!({"horizonDays": 14,
            "periodicity": "Daily", "includeEstimate": true})));

        let data = &daily["data"];
        assert_eq!(Value::Null, data["flatReason"]);
        assert_eq!(Value::Null, data["estimateOmittedReason"]);
        assert_eq!(1, data["periodicity"]);
        assert_eq!("860", data["startingBalance"]);
        let periods = data["periods"].as_array().unwrap();
        assert_eq!(day(1), periods[0]["periodStart"]);
        assert_eq!(day(1), periods[0]["periodEnd"]);
        assert_eq!(day(14), periods[13]["periodEnd"]);
        // 190 spent over the 41 days observed.
        assert_eq!(
            serde_json::json!([
                {"kind": 1, "amount": "860"},
                {"kind": 2, "amount": "10"},
                {"kind": 3, "amount": "-300"},
                {"kind": 4, "amount": "-4.63"}
            ]),
            periods[0]["figures"]
        );
        assert_eq!("860", periods[0]["openingBalance"]);
        assert_eq!("565.37", periods[0]["closingBalance"]);
        assert_eq!(
            serde_json::json!([{"kind": 4, "amount": "-4.63"}]),
            periods[1]["figures"]
        );
        assert_eq!(periods[0]["closingBalance"], periods[1]["openingBalance"]);
        assert_eq!("10", periods[7]["figures"][0]["amount"]);

        let monthly = body_of(&project(serde_json::json!({"horizonDays": 60})));
        let periods = monthly["data"]["periods"].as_array().unwrap();
        assert_eq!(3, monthly["data"]["periodicity"]);
        let last = periods.last().unwrap();
        assert_eq!(day(60), last["periodEnd"]);
        let first_end =
            NaiveDate::parse_from_str(periods[0]["periodEnd"].as_str().unwrap(), "%Y-%m-%d")
                .unwrap();
        assert_eq!(1, chrono::Datelike::day(&first_end.succ_opt().unwrap()));
        let projected: rust_decimal::Decimal = periods
            .iter()
            .flat_map(|period| period["figures"].as_array().unwrap().iter())
            .filter(|figure| figure["kind"] == 2)
            .map(|figure| {
                figure["amount"]
                    .as_str()
                    .unwrap()
                    .parse::<rust_decimal::Decimal>()
                    .unwrap()
            })
            .sum();
        assert_eq!(rust_decimal::Decimal::from(90), projected);
        assert_eq!("650", last["closingBalance"]);

        // A rule's occurrences already materialized are not projected again, and materialized
        // occurrences only date the history the estimate averages.
        let connection = Connection::open(&path).unwrap();
        connection
            .execute(
                "UPDATE native_offline_record
                 SET body_json = json_set(body_json, '$.lastMaterializedOn', ?2)
                 WHERE public_id = ?1",
                [&rule, &day(1)],
            )
            .unwrap();
        connection
            .execute(
                "UPDATE native_offline_record
                 SET body_json = json_set(body_json, '$.recurringTransactionId', ?2)
                 WHERE public_id = ?1",
                [&old, &rule],
            )
            .unwrap();
        let later = body_of(&project(serde_json::json!({"horizonDays": 14,
            "periodicity": 1, "includeEstimate": true})));
        let periods = later["data"]["periods"].as_array().unwrap();
        assert_eq!(
            serde_json::json!([
                {"kind": 1, "amount": "860"},
                {"kind": 3, "amount": "-300"},
                {"kind": 4, "amount": "-2.44"}
            ]),
            periods[0]["figures"]
        );
        assert_eq!("10", periods[7]["figures"][0]["amount"]);

        for (query, error) in [
            (
                serde_json::json!({}),
                "HorizonDays must be greater than zero.",
            ),
            (
                serde_json::json!({"horizonDays": 400}),
                "HorizonDays cannot exceed the configured maximum of 366 days.",
            ),
            (
                serde_json::json!({"horizonDays": 10, "periodicity": 9}),
                "Periodicity is not supported.",
            ),
        ] {
            let refused = project(query.clone());
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, refused.status,
                "{query}: {}",
                refused.body
            );
            assert_eq!(error, body_of(&refused)["errors"][0], "{query}");
        }
        stop();
        let _ = std::fs::remove_file(path);
    }

    // PDF invoice imports (UC-60, #200)

    /// A one-page PDF of the invoice `lines`, as the host's tests draw them.
    fn invoice_pdf(lines: &[&str]) -> Vec<u8> {
        let lines: Vec<String> = lines
            .iter()
            .map(|line| invoice::tests::ascii(line))
            .collect();
        let page = lines
            .iter()
            .enumerate()
            .map(|(index, line)| (25.0, 800.0 - 22.0 * index as f64, line.as_str()))
            .collect();
        invoice::tests::pdf(&[page])
    }

    fn pdf_import(token: &str, body: Value) -> Response {
        call(
            fortuna_api_imports_pdf_post,
            &serde_json::json!({"token": token, "body": body}).to_string(),
        )
    }

    fn pdf_body(card: &str, content: &[u8]) -> Value {
        serde_json::json!({"creditCardId": card, "fileName": "fatura.pdf",
            "content": STANDARD.encode(content)})
    }

    /// Imports `lines` onto `card` and answers the finished job.
    fn invoice_imported(token: &str, card: &str, lines: &[&str]) -> Value {
        let response = pdf_import(token, pdf_body(card, &invoice_pdf(lines)));
        assert_eq!(
            FORTUNA_STATUS_ACCEPTED, response.status,
            "{}",
            response.body
        );
        let queued = body_of(&response);
        assert_eq!(
            "PDF invoice import queued successfully.",
            queued["messages"][0]
        );
        assert_eq!(1, queued["data"]["status"]);
        finished_job(token, queued["data"]["importJobId"].as_str().unwrap())["data"].clone()
    }

    #[test]
    fn given_an_invoice_when_imported_then_its_lines_become_card_transactions_on_its_statement() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let wallet = account_in(&token, "Wallet", "BRL", "1000");
        // The cycle before the invoice's, closed for 100: the invoice's payment settles it.
        let category = test_category(&token);
        let earlier = charge(&token, &card, &category, 1, "100", "2026-12-01");
        let previous = transaction_of(&token, &earlier)["statementId"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_statements_by_id_close_post,
                &routed(&token, &previous)
            )
            .status
        );
        // A cycle after the invoice's, closed for as much: the payment does not settle it, and
        // a late line skips it. A plan's last installment reaches it.
        let plan = record_plan(
            &token,
            serde_json::json!({"creditCardId": card, "categoryId": category,
                "totalAmount": "300", "installmentCount": 3, "purchasedOn": "2026-12-17"}),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, plan.status, "{}", plan.body);
        let later = body_of(&plan)["data"]["installments"][2]["statementId"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_eq!("2027-02-06", statement_of(&token, &later)["periodStart"]);
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_statements_by_id_close_post,
                &routed(&token, &later)
            )
            .status
        );

        let job = invoice_imported(&token, &card, &invoice::tests::fixture());

        assert_eq!((3, 8, 8, 0, 0), counts(&job), "{job}");
        assert_eq!(
            (4, "2026-12-14", "2027-01-12", Value::Null),
            (
                job["sourceType"].as_i64().unwrap(),
                job["periodStart"].as_str().unwrap(),
                job["periodEnd"].as_str().unwrap(),
                job["failureReason"].clone()
            )
        );
        let records = records_of(&token, &job);
        assert_eq!(
            "nubank:20270112:0001:B2B6BF4B51DCACD46A5F3E20935F9386",
            records[0]["externalId"]
        );
        assert_eq!(
            "nubank:20270112:0008:E1B048FE8B9DDEDB09B9A7CBD55D20C2",
            records[7]["externalId"]
        );
        let raw: Value = serde_json::from_str(records[0]["rawPayload"].as_str().unwrap()).unwrap();
        assert_eq!(
            ("Nubank credit card invoice", "1234", "Purchase"),
            (
                raw["layout"].as_str().unwrap(),
                raw["maskedCardNumber"].as_str().unwrap(),
                raw["kind"].as_str().unwrap()
            )
        );
        let transactions: Vec<Value> = records
            .iter()
            .map(|record| transaction_of(&token, record["transactionId"].as_str().unwrap()))
            .collect();
        let shape = |transaction: &Value| {
            (
                transaction["direction"].as_i64().unwrap(),
                transaction["amount"].as_str().unwrap().to_owned(),
                transaction["occurredOn"].as_str().unwrap().to_owned(),
                transaction["description"]
                    .as_str()
                    .unwrap_or_default()
                    .to_owned(),
            )
        };
        assert_eq!(
            vec![
                (
                    1,
                    "100".to_owned(),
                    "2026-12-20".to_owned(),
                    "Mercado exemplo".to_owned()
                ),
                (
                    1,
                    "50".to_owned(),
                    "2026-12-28".to_owned(),
                    "Curso exemplo".to_owned()
                ),
                (
                    1,
                    "20".to_owned(),
                    "2027-01-03".to_owned(),
                    "Loja exterior".to_owned()
                ),
                (
                    1,
                    "6".to_owned(),
                    "2027-01-03".to_owned(),
                    "IOF de \"Loja exterior\"".to_owned()
                ),
                (
                    2,
                    "1".to_owned(),
                    "2027-01-04".to_owned(),
                    "IOF de volta de \"Loja exterior\"".to_owned()
                ),
                (
                    2,
                    "5".to_owned(),
                    "2027-01-04".to_owned(),
                    "Estorno de \"Mercado exemplo\"".to_owned()
                ),
                (
                    2,
                    "10".to_owned(),
                    "2027-01-05".to_owned(),
                    "Credito de confianca".to_owned()
                ),
                (
                    2,
                    "100".to_owned(),
                    "2027-01-05".to_owned(),
                    "Pagamento em 05 JAN".to_owned()
                ),
            ],
            transactions.iter().map(shape).collect::<Vec<_>>()
        );
        for transaction in &transactions {
            assert_eq!(
                (4, true, "Uncategorized"),
                (
                    transaction["sourceType"].as_i64().unwrap(),
                    transaction["isReconciled"].as_bool().unwrap(),
                    transaction["categoryName"].as_str().unwrap()
                ),
                "{transaction}"
            );
        }
        let statement = transactions[0]["statementId"].as_str().unwrap().to_owned();
        assert_ne!(previous, statement);
        for transaction in &transactions[..7] {
            assert_eq!(
                (statement.as_str(), false),
                (
                    transaction["statementId"].as_str().unwrap(),
                    transaction["isLateArriving"].as_bool().unwrap_or(false)
                )
            );
        }
        // The payment is on the card but on no statement: it settles the previous one.
        assert!(transactions[7]["statementId"].is_null());
        let settled = statement_of(&token, &previous);
        assert_eq!(
            ("Settled", transactions[7]["id"].clone()),
            (
                settled["status"].as_str().unwrap(),
                settled["settlementTransactionId"].clone()
            )
        );
        assert_eq!("Closed", statement_of(&token, &later)["status"]);
        let invoice = statement_of(&token, &statement);
        assert_eq!(
            serde_json::json!([
                "2026-12-14",
                "2027-01-12",
                "2027-01-12",
                "2027-02-10",
                "100",
                "100",
                "5",
                "-10",
                "Closed"
            ]),
            serde_json::json!([
                invoice["periodStart"],
                invoice["periodEnd"],
                invoice["closingDate"],
                invoice["dueDate"],
                invoice["previousBalance"],
                invoice["paymentsReceived"],
                invoice["foreignTaxTotal"],
                invoice["otherEntries"],
                invoice["status"]
            ])
        );
        // The foreign purchase keeps its original amount and rate.
        assert_eq!(
            serde_json::json!(["4", "USD", "5", "2027-01-03"]),
            serde_json::json!([
                transactions[2]["originalAmount"],
                transactions[2]["originalCurrencyCode"],
                transactions[2]["appliedRate"],
                transactions[2]["rateDate"]
            ])
        );
        // The second installment of six starts a plan bought a month before it.
        assert_eq!(2, transactions[1]["installmentNumber"]);
        let plan = call(
            fortuna_api_installment_plans_by_id_get,
            &routed(
                &token,
                transactions[1]["installmentPlanId"].as_str().unwrap(),
            ),
        );
        assert_eq!(FORTUNA_STATUS_OK, plan.status, "{}", plan.body);
        let plan = body_of(&plan)["data"].clone();
        assert_eq!(
            serde_json::json!(["300", 6, "2026-11-28"]),
            serde_json::json!([
                plan["totalAmount"],
                plan["installmentCount"],
                plan["purchasedOn"]
            ])
        );

        // The same invoice again: every line is a duplicate.
        let again = invoice_imported(&token, &card, &invoice::tests::fixture());
        assert_eq!((3, 8, 0, 8, 0), counts(&again));
        assert!(
            records_of(&token, &again)
                .iter()
                .all(|record| record["transactionId"].is_null())
        );

        // Once its statement is settled, a new line of the invoice arrives late on the card's
        // next open cycle that has no statement yet, which the summary leaves alone.
        assert_eq!(
            FORTUNA_STATUS_OK,
            settle(
                &token,
                &statement,
                serde_json::json!({"financialAccountId": wallet, "amount": "155",
                    "paymentDate": "2026-12-18"})
            )
            .status
        );
        let mut late = invoice::tests::fixture();
        late.insert(13, "29 DEZ Padaria R$ 7,00");
        late[10] = "Total a pagar R$ 167,00";
        late[5] = "Total de compras de todos os cartões, 14 DEZ a 12 JAN R$ 172,00";
        let late_job = invoice_imported(&token, &card, &late);
        // The lines before the new one keep their sequence, so they are duplicates; the ones
        // after it are numbered anew.
        assert_eq!((3, 9, 7, 2, 0), counts(&late_job), "{late_job}");
        let bakery = records_of(&token, &late_job)
            .iter()
            .filter_map(|record| record["transactionId"].as_str())
            .map(|id| transaction_of(&token, id))
            .find(|transaction| transaction["description"] == "Padaria")
            .unwrap();
        assert_eq!(true, bakery["isLateArriving"]);
        let next = statement_of(&token, bakery["statementId"].as_str().unwrap());
        assert_eq!(
            serde_json::json!(["2027-03-06", "Open", "0"]),
            serde_json::json!([next["periodStart"], next["status"], next["previousBalance"]])
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_statements_that_do_not_match_the_payment_when_imported_then_they_are_left_alone() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let everyday = test_category(&token);
        // A sub-category named alike is not where unknown lines go.
        let nested = create_owned(
            fortuna_api_categories_post,
            &token,
            serde_json::json!({"name": "Uncategorized", "parentId": everyday}),
        );
        let mut lines = invoice::tests::fixture();
        lines[19] = "05 JAN Crédito de confiança Parcela 1/3 −R$ 10,00";
        // One card's previous statement is still open; the other's owes less than was paid.
        for (amount, close) in [("100", false), ("90", true)] {
            let card = create_card(&token, "BRL");
            let earlier = charge(&token, &card, &everyday, 1, amount, "2026-12-01");
            let previous = transaction_of(&token, &earlier)["statementId"]
                .as_str()
                .unwrap()
                .to_owned();
            if close {
                assert_eq!(
                    FORTUNA_STATUS_OK,
                    call(
                        fortuna_api_statements_by_id_close_post,
                        &routed(&token, &previous)
                    )
                    .status
                );
            }

            // The other card's lines are no duplicates of these.
            let job = invoice_imported(&token, &card, &lines);

            assert_eq!((3, 8, 8, 0, 0), counts(&job), "{job}");
            assert_eq!(
                (if close { "Closed" } else { "Open" }, Value::Null),
                (
                    statement_of(&token, &previous)["status"].as_str().unwrap(),
                    statement_of(&token, &previous)["settlementTransactionId"].clone()
                )
            );
            let transactions: Vec<Value> = records_of(&token, &job)
                .iter()
                .map(|record| transaction_of(&token, record["transactionId"].as_str().unwrap()))
                .collect();
            assert!(transactions.iter().all(|transaction| {
                transaction["categoryId"] != nested.as_str()
                    && transaction["categoryName"] == "Uncategorized"
            }));
            // An earning in installments is no installment purchase.
            assert_eq!(
                ("Credito de confianca", Value::Null, Value::Null),
                (
                    transactions[6]["description"].as_str().unwrap(),
                    transactions[6]["installmentPlanId"].clone(),
                    transactions[6]["installmentNumber"].clone()
                )
            );
        }
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_invalid_or_unusable_invoices_when_imported_then_they_are_refused_or_fail_keeping_nothing()
     {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let refused = |body: Value| {
            let response = pdf_import(&token, body);
            (response.status, body_of(&response)["errors"].clone())
        };
        let content = invoice_pdf(&invoice::tests::fixture());
        let too_large = [b"%PDF-".as_slice(), &vec![b' '; 20 * 1024 * 1024]].concat();
        for (body, errors) in [
            (
                serde_json::json!({}),
                serde_json::json!([
                    "CreditCardId is required.",
                    "A PDF invoice file is required."
                ]),
            ),
            (
                pdf_body(&card, &too_large),
                serde_json::json!(["The PDF invoice exceeds the configured size limit."]),
            ),
            (
                pdf_body(&card, b"PK\x03\x04 not a pdf"),
                serde_json::json!(["The file is not a readable PDF."]),
            ),
            (
                serde_json::json!({"creditCardId": card, "content": "%%%"}),
                serde_json::json!(["The file is not a readable PDF."]),
            ),
            (
                serde_json::json!({"creditCardId": card, "fileName": "f".repeat(301),
                    "content": STANDARD.encode(&content)}),
                serde_json::json!(["The PDF invoice file name cannot exceed 300 characters."]),
            ),
            (
                pdf_body(&Uuid::new_v4().to_string(), &content),
                serde_json::json!(["The target credit card was not found."]),
            ),
        ] {
            let (status, found) = refused(body);
            assert_eq!(errors, found);
            assert!(
                matches!(
                    status,
                    FORTUNA_STATUS_BAD_REQUEST | FORTUNA_STATUS_NOT_FOUND
                ),
                "{status}"
            );
        }

        // An invoice that cannot be used fails its job with the reason and keeps nothing.
        let failure = |lines: &[&str]| {
            let job = invoice_imported(&token, &card, lines);
            assert_eq!((4, 0, 0, 0, 0), counts(&job), "{job}");
            job["failureReason"].as_str().unwrap().to_owned()
        };
        let edited = |edit: &dyn Fn(&mut Vec<&'static str>)| {
            let mut lines = invoice::tests::fixture();
            edit(&mut lines);
            lines
        };
        assert_eq!(
            "The PDF layout was not recognized. Supported layouts: Nubank credit card invoice.",
            failure(&["Another bank", "STATEMENT"])
        );
        assert_eq!(
            "The invoice summary does not reconcile with its previous balance, payments and charges.",
            failure(&edited(&|lines| {
                lines[5] = "Total de compras de todos os cartões, 14 DEZ a 12 JAN R$ 166,00";
            }))
        );
        assert_eq!(
            "The invoice due date must fall after the end of its billing period.",
            failure(&edited(&|lines| {
                lines[1] = "FATURA 12 JAN 2027 EMISSÃO E ENVIO 01 FEV 2027";
            }))
        );
        assert_eq!(
            "The invoice contains an unsupported currency 'XYZ'.",
            failure(&edited(&|lines| {
                lines[14] = "BRL 20,00 = XYZ 4,00";
                lines[15] = "Conversão: BRL 5,00 = XYZ 1 = R$ 5,00";
            }))
        );
        assert_eq!(
            "The invoice contains a line with a zero amount.",
            failure(&edited(&|lines| lines.insert(13, "29 DEZ Brinde R$ 0,00")))
        );
        let blank = invoice::tests::pdf(&[Vec::new()]);
        let response = pdf_import(&token, pdf_body(&card, &blank));
        let job = finished_job(
            &token,
            body_of(&response)["data"]["importJobId"].as_str().unwrap(),
        )["data"]
            .clone();
        assert_eq!(
            "The PDF has no text layer; OCR is not supported.",
            job["failureReason"]
        );
        let kept = |resource: &str| {
            let connection = Connection::open(&path).unwrap();
            connection
                .query_row(
                    "SELECT COUNT(*) FROM native_offline_record WHERE resource = ?1",
                    params![resource],
                    |row| row.get::<_, i64>(0),
                )
                .unwrap()
        };
        assert_eq!(
            (0, 0, 0),
            (
                kept("transactions"),
                kept("statements"),
                kept("imported-records")
            )
        );

        // A failed import retries with its kept file, and fails again for the same reason.
        let job_route = serde_json::json!({"token": token, "route": {"id": job["id"]}}).to_string();
        let retried = call(fortuna_api_import_jobs_by_id_retry_post, &job_route);
        assert_eq!(FORTUNA_STATUS_ACCEPTED, retried.status, "{}", retried.body);
        assert_eq!(4, body_of(&retried)["data"]["sourceType"]);
        let again = finished_job(&token, job["id"].as_str().unwrap())["data"].clone();
        assert_eq!(
            (4, "The PDF has no text layer; OCR is not supported."),
            (
                again["status"].as_i64().unwrap(),
                again["failureReason"].as_str().unwrap()
            )
        );

        // A card deleted while the job waited fails it with the reason.
        let connection = Connection::open(&path).unwrap();
        let user_id: String = connection
            .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                row.get(0)
            })
            .unwrap();
        let job_id = Uuid::new_v4();
        connection
            .execute(
                "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                     request_json, created_at, updated_at)
                 VALUES (?1, ?2, '/api/imports/pdf', 1, 0, ?3, '2026-03-01T00:00:00.0000000Z',
                     '2026-03-01T00:00:00.0000000Z')",
                params![
                    job_id.to_string(),
                    user_id,
                    serde_json::json!({"creditCardId": card, "fileName": "fatura.pdf"}).to_string()
                ],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_import_file(job_id, content) VALUES (?1, ?2)",
                params![job_id.to_string(), content],
            )
            .unwrap();
        let card_route = routed(&token, &card);
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(fortuna_api_credit_cards_by_id_delete, &card_route).status
        );
        import::process(
            &current_core().unwrap().store,
            Uuid::parse_str(&user_id).unwrap(),
            job_id,
        );
        assert_eq!(
            "The target credit card was deleted or removed while the import ran.",
            finished_job(&token, &job_id.to_string())["data"]["failureReason"]
        );
        assert_eq!(
            (
                FORTUNA_STATUS_CONFLICT,
                serde_json::json!(["The target credit card is deleted."])
            ),
            refused(pdf_body(&card, &content))
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    // Reconciliation with imported records (UC-40, #200)

    fn reconcile(token: &str, transaction: &str, body: Value) -> Response {
        call(
            fortuna_api_transactions_by_id_reconcile_post,
            &serde_json::json!({"token": token, "route": {"id": transaction}, "body": body})
                .to_string(),
        )
    }

    fn refusal(response: &Response) -> (c_int, Value, Value) {
        let body = body_of(response);
        (
            response.status,
            body["errors"].clone(),
            body["messages"].clone(),
        )
    }

    #[test]
    fn given_imported_records_when_transactions_are_reconciled_then_they_link_as_over_http() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        // The first import's lines are records 1 … 8 and its transactions; the second's are
        // duplicates, records 9 … 16, matched to no transaction.
        let first = invoice_imported(&token, &card, &invoice::tests::fixture());
        let second = invoice_imported(&token, &card, &invoice::tests::fixture());
        assert_eq!((3, 8, 0, 8, 0), counts(&second));
        let second_id = second["id"].as_str().unwrap().to_owned();
        let manual = charge(&token, &card, &category, 1, "100", "2026-12-19");
        let before = transaction_of(&token, &manual);
        assert_eq!(false, before["isReconciled"]);

        let reconciled = reconcile(
            &token,
            &manual,
            serde_json::json!({"importJobId": second_id, "importedRecordId": 9}),
        );

        assert_eq!(FORTUNA_STATUS_OK, reconciled.status, "{}", reconciled.body);
        let body = body_of(&reconciled);
        assert_eq!("Transaction reconciled successfully.", body["messages"][0]);
        // A day apart is within the default tolerance.
        assert_eq!(
            serde_json::json!({"id": manual, "amount": "100", "currencyCode": "BRL",
                "occurredOn": "2026-12-19", "isReconciled": true,
                "reconciliation": {"importJobId": second_id, "importedRecordId": 9,
                    "hasDiscrepancy": false, "transactionAmount": "100",
                    "importedAmount": "100", "transactionOccurredOn": "2026-12-19",
                    "importedOccurredOn": "2026-12-20"},
                "updatedAt": body["data"]["updatedAt"]}),
            body["data"]
        );
        let read = transaction_of(&token, &manual);
        assert_eq!(
            serde_json::json!([
                true,
                second_id,
                9,
                "100",
                "2026-12-20",
                before["sourceType"]
            ]),
            serde_json::json!([
                read["isReconciled"],
                read["importJobId"],
                read["importedRecordId"],
                read["importedAmount"],
                read["importedOccurredOn"],
                read["sourceType"]
            ])
        );
        let record = records_of(&token, &second)[0].clone();
        assert_eq!(
            (Value::String(manual.clone()), Value::Bool(true)),
            (
                record["transactionId"].clone(),
                record["hasLiveTransaction"].clone()
            )
        );

        // A reconciled transaction, or a record matched elsewhere, is not reconciled again.
        assert_eq!(
            (
                FORTUNA_STATUS_CONFLICT,
                serde_json::json!(["Transaction is already reconciled; unreconcile it first."]),
                serde_json::json!([])
            ),
            refusal(&reconcile(
                &token,
                &manual,
                serde_json::json!({"importJobId": second_id, "importedRecordId": 10}),
            ))
        );
        let other = charge(&token, &card, &category, 1, "99", "2026-12-19");
        assert_eq!(
            (
                FORTUNA_STATUS_CONFLICT,
                serde_json::json!(["Imported record is already matched to another transaction."]),
                serde_json::json!([format!("Conflicting transaction: '{manual}'.")])
            ),
            refusal(&reconcile(
                &token,
                &other,
                serde_json::json!({"importJobId": second_id, "importedRecordId": 9}),
            ))
        );

        // Unreconciling frees the record.
        let unreconciled = reconcile(&token, &manual, serde_json::json!({"unreconcile": true}));
        assert_eq!(
            FORTUNA_STATUS_OK, unreconciled.status,
            "{}",
            unreconciled.body
        );
        let body = body_of(&unreconciled);
        assert_eq!(
            "Transaction unreconciled successfully.",
            body["messages"][0]
        );
        assert_eq!(
            (Value::Bool(false), Value::Null),
            (
                body["data"]["isReconciled"].clone(),
                body["data"]["reconciliation"].clone()
            )
        );
        let read = transaction_of(&token, &manual);
        assert_eq!(
            serde_json::json!([false, null, null, null, null]),
            serde_json::json!([
                read["isReconciled"],
                read["importJobId"],
                read["importedRecordId"],
                read["importedAmount"],
                read["importedOccurredOn"]
            ])
        );
        assert_eq!(Value::Null, records_of(&token, &second)[0]["transactionId"]);
        assert_eq!(
            (
                FORTUNA_STATUS_CONFLICT,
                serde_json::json!(["Transaction is not reconciled."]),
                serde_json::json!([])
            ),
            refusal(&reconcile(
                &token,
                &manual,
                serde_json::json!({"unreconcile": true})
            ))
        );

        // A record that disagrees with the transaction is matched, with the discrepancy shown.
        let reconciled = reconcile(
            &token,
            &other,
            serde_json::json!({"importJobId": second_id, "importedRecordId": 9}),
        );
        assert_eq!(FORTUNA_STATUS_OK, reconciled.status, "{}", reconciled.body);
        assert_eq!(
            true,
            body_of(&reconciled)["data"]["reconciliation"]["hasDiscrepancy"]
        );
        // Within the tolerances, a cent and a day, there is none.
        reconcile(&token, &other, serde_json::json!({"unreconcile": true}));
        for (amount, on, discrepancy) in
            [("100", "2026-12-18", true), ("100.01", "2026-12-19", false)]
        {
            let candidate = charge(&token, &card, &category, 1, amount, on);
            let response = reconcile(
                &token,
                &candidate,
                serde_json::json!({"importJobId": second_id, "importedRecordId": 9}),
            );
            assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
            assert_eq!(
                discrepancy,
                body_of(&response)["data"]["reconciliation"]["hasDiscrepancy"],
                "{amount} {on}"
            );
            reconcile(&token, &candidate, serde_json::json!({"unreconcile": true}));
        }

        // An imported transaction unreconciled leaves its record unmatched.
        let imported = records_of(&token, &first)[1]["transactionId"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_eq!(
            FORTUNA_STATUS_OK,
            reconcile(&token, &imported, serde_json::json!({"unreconcile": true})).status
        );
        let freed = records_of(&token, &first)[1].clone();
        assert_eq!(
            (Value::Null, Value::Bool(false)),
            (
                freed["transactionId"].clone(),
                freed["hasLiveTransaction"].clone()
            )
        );
        assert_eq!(4, transaction_of(&token, &imported)["sourceType"]);

        // A deleted transaction still holds its record.
        let first_id = first["id"].as_str().unwrap().to_owned();
        let deleted = records_of(&token, &first)[2]["transactionId"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &routed(&token, &deleted)
            )
            .status
        );
        assert_eq!(false, records_of(&token, &first)[2]["hasLiveTransaction"]);
        let candidate = charge(&token, &card, &category, 1, "20", "2026-12-19");
        assert_eq!(
            (
                FORTUNA_STATUS_CONFLICT,
                serde_json::json!(["Imported record is already matched to another transaction."]),
                serde_json::json!([format!("Conflicting transaction: '{deleted}'.")])
            ),
            refusal(&reconcile(
                &token,
                &candidate,
                serde_json::json!({"importJobId": first_id, "importedRecordId": 3}),
            ))
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_invalid_reconciliations_when_requested_then_they_are_refused_as_over_http() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let card = create_card(&token, "BRL");
        let category = test_category(&token);
        let job = invoice_imported(&token, &card, &invoice::tests::fixture());
        let job_id = job["id"].as_str().unwrap().to_owned();
        let manual = charge(&token, &card, &category, 1, "100", "2026-12-19");

        let reference_errors = serde_json::json!([
            "ImportJobId and ImportedRecordId must be omitted when unreconciling.",
            "ImportJobId and ImportedRecordId must be omitted when unreconciling."
        ]);
        for (body, errors) in [
            (
                serde_json::json!({}),
                serde_json::json!([
                    "ImportJobId is required when reconciling.",
                    "ImportedRecordId must be greater than zero when reconciling."
                ]),
            ),
            (
                serde_json::json!({"importJobId": Uuid::nil(), "importedRecordId": 0}),
                serde_json::json!([
                    "ImportJobId is required when reconciling.",
                    "ImportedRecordId must be greater than zero when reconciling."
                ]),
            ),
            (
                serde_json::json!({"unreconcile": true, "importJobId": job_id,
                    "importedRecordId": 1}),
                reference_errors,
            ),
            (
                serde_json::json!({"unreconcile": true, "importedRecordId": 1}),
                serde_json::json!([
                    "ImportJobId and ImportedRecordId must be omitted when unreconciling."
                ]),
            ),
        ] {
            assert_eq!(
                (FORTUNA_STATUS_BAD_REQUEST, errors, serde_json::json!([])),
                refusal(&reconcile(&token, &manual, body))
            );
        }

        // Records that are not there, belong to another job, were rejected or have no amount.
        let connection = Connection::open(&path).unwrap();
        let user_id: String = connection
            .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                row.get(0)
            })
            .unwrap();
        for (number, outcome, amount) in [(100, 3, Value::from("1")), (101, 2, Value::Null)] {
            let id = Uuid::new_v4();
            connection
                .execute(
                    "INSERT INTO native_offline_record(
                     public_id, user_id, resource, body_json, is_deleted, created_at, updated_at)
                 VALUES (?1, ?2, 'imported-records', ?3, 0, ?4, ?4)",
                    params![
                        id.to_string(),
                        user_id,
                        serde_json::json!({"id": id, "number": number, "importJobId": job_id,
                            "rawPayload": "{}", "externalId": null, "outcome": outcome,
                            "rejectionReason": null, "amount": amount,
                            "occurredOn": "2026-12-20"})
                        .to_string(),
                        "2026-12-18T00:00:00.0000000Z"
                    ],
                )
                .unwrap();
        }
        for (job, number) in [
            (job_id.clone(), 99),
            (Uuid::new_v4().to_string(), 1),
            (job_id.clone(), 100),
            (job_id.clone(), 101),
        ] {
            assert_eq!(
                (
                    FORTUNA_STATUS_NOT_FOUND,
                    serde_json::json!(["Imported record not found."]),
                    serde_json::json!([])
                ),
                refusal(&reconcile(
                    &token,
                    &manual,
                    serde_json::json!({"importJobId": job, "importedRecordId": number}),
                )),
                "{job} {number}"
            );
        }

        // A transaction that is not there, or is deleted.
        let missing = serde_json::json!({"importJobId": job_id, "importedRecordId": 1});
        for id in [Uuid::new_v4().to_string(), "not-a-uuid".to_owned()] {
            assert_eq!(
                (
                    FORTUNA_STATUS_NOT_FOUND,
                    serde_json::json!(["Transaction not found."]),
                    serde_json::json!([])
                ),
                refusal(&reconcile(&token, &id, missing.clone()))
            );
        }
        let removed = charge(&token, &card, &category, 1, "5", "2026-12-19");
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &routed(&token, &removed)
            )
            .status
        );
        assert_eq!(
            FORTUNA_STATUS_NOT_FOUND,
            reconcile(&token, &removed, serde_json::json!({"unreconcile": true})).status
        );

        // A settled statement's transactions are frozen either way.
        let imported = records_of(&token, &job)[0]["transactionId"]
            .as_str()
            .unwrap()
            .to_owned();
        let statement = transaction_of(&token, &imported)["statementId"]
            .as_str()
            .unwrap()
            .to_owned();
        let wallet = account_in(&token, "Wallet", "BRL", "1000");
        assert_eq!(
            FORTUNA_STATUS_OK,
            settle(
                &token,
                &statement,
                serde_json::json!({"financialAccountId": wallet, "amount": "155",
                    "paymentDate": "2026-12-18"})
            )
            .status
        );
        let frozen = (
            FORTUNA_STATUS_CONFLICT,
            serde_json::json!([
                "The transaction belongs to a settled statement whose composition is frozen."
            ]),
            serde_json::json!([]),
        );
        assert_eq!(
            frozen,
            refusal(&reconcile(
                &token,
                &imported,
                serde_json::json!({"unreconcile": true})
            ))
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    // Transaction sources (#200 follow-up)

    #[test]
    fn given_transactions_from_every_write_path_when_read_then_they_are_manual_unless_imported() {
        let _guard = test_guard();
        let path = temp_database();
        let token = create_local_user(&path);
        let category = test_category(&token);
        let wallet = account_in(&token, "Wallet", "BRL", "100");
        let savings = account_in(&token, "Savings", "BRL", "0");
        let card = create_card(&token, "BRL");
        // A client cannot claim an import's source, match or figures: the API binds none.
        let manual = create_owned(
            fortuna_api_transactions_post,
            &token,
            serde_json::json!({"financialAccountId": wallet, "direction": 1, "amount": "5",
                "occurredOn": "2026-12-01", "categoryId": category, "sourceType": 3,
                "isReconciled": true, "importJobId": Uuid::new_v4(), "importedRecordId": 7,
                "importedAmount": "5", "importedOccurredOn": "2026-12-01"}),
        );
        let updated = call(
            fortuna_api_transactions_by_id_put,
            &serde_json::json!({"token": token, "route": {"id": manual},
                "body": {"occurredOn": "2026-12-02", "amount": "6", "direction": 1,
                    "categoryId": category, "sourceType": 4, "isReconciled": true,
                    "importedRecordId": 8}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
        let transfer = record_transfer(
            &token,
            serde_json::json!({"originFinancialAccountId": wallet,
                "destinationFinancialAccountId": savings, "amount": "10",
                "occurredOn": "2026-12-03"}),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, transfer.status, "{}", transfer.body);
        let plan = record_plan(
            &token,
            serde_json::json!({"creditCardId": card, "categoryId": category,
                "totalAmount": "30", "installmentCount": 3, "purchasedOn": "2026-12-04"}),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, plan.status, "{}", plan.body);
        let transfer = body_of(&transfer)["data"].clone();
        let plan = body_of(&plan)["data"].clone();

        for id in [
            manual.clone(),
            transfer["outboundTransactionId"]
                .as_str()
                .unwrap()
                .to_owned(),
            transfer["inboundTransactionId"]
                .as_str()
                .unwrap()
                .to_owned(),
            plan["installments"][0]["transactionId"]
                .as_str()
                .unwrap()
                .to_owned(),
        ] {
            let read = transaction_of(&token, &id);
            assert_eq!(
                serde_json::json!([1, false, null, null, null, null]),
                serde_json::json!([
                    read["sourceType"],
                    read["isReconciled"],
                    read["importJobId"],
                    read["importedRecordId"],
                    read["importedAmount"],
                    read["importedOccurredOn"]
                ]),
                "{read}"
            );
        }
        // An imported transaction keeps its own source.
        let job = invoice_imported(&token, &card, &invoice::tests::fixture());
        let imported = records_of(&token, &job)[0]["transactionId"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_eq!(4, transaction_of(&token, &imported)["sourceType"]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_transactions_stored_without_a_source_when_initialized_then_they_are_manual_once() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let category = test_category(&token);
        let wallet = account_in(&token, "Wallet", "BRL", "100");
        let kept = expense(&token, &wallet, &category, "5", "2026-12-01");
        let gone = expense(&token, &wallet, &category, "6", "2026-12-01");
        assert_eq!(
            FORTUNA_STATUS_OK,
            call(
                fortuna_api_transactions_by_id_delete,
                &routed(&token, &gone)
            )
            .status
        );
        stop();
        // What earlier versions stored: transactions without a source.
        let connection = Connection::open(&path).unwrap();
        let updated_at = |id: &str| {
            connection
                .query_row(
                    "SELECT updated_at FROM native_offline_record WHERE public_id = ?1",
                    params![id],
                    |row| row.get::<_, String>(0),
                )
                .unwrap()
        };
        connection
            .execute_batch(
                "UPDATE native_offline_record SET body_json = json_remove(body_json, '$.sourceType')
                  WHERE resource = 'transactions';
                 DELETE FROM native_schema_migration WHERE version = 9;",
            )
            .unwrap();
        let before = (updated_at(&kept), updated_at(&gone));

        assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);

        let token = token_from(&call(
            fortuna_api_local_accounts_authenticate_post,
            r#"{"name":"Local User","secret":"correct-horse-battery-staple"}"#,
        ));
        for id in [&kept, &gone] {
            let stored: i64 = connection
                .query_row(
                    "SELECT json_extract(body_json, '$.sourceType') FROM native_offline_record
                      WHERE public_id = ?1",
                    params![id],
                    |row| row.get(0),
                )
                .unwrap();
            assert_eq!(1, stored);
        }
        assert_eq!(1, transaction_of(&token, &kept)["sourceType"]);
        assert_eq!(before, (updated_at(&kept), updated_at(&gone)));
        let migrated: bool = connection
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = 9)",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert!(migrated);
        stop();
        let _ = std::fs::remove_file(path);
    }
    #[test]
    fn given_an_attachment_when_read_then_it_carries_its_name_type_and_content() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = account_in(&token, "Wallet", "BRL", "0");
        let transaction = expense(&token, &account, &test_category(&token), "5", "2026-03-03");
        let attached = call(
            fortuna_api_transactions_by_id_attachments_post,
            &serde_json::json!({"token": token, "route": {"id": transaction},
                "body": {"fileName": "a.pdf", "contentType": "application/pdf",
                    "content": STANDARD.encode(b"%PDF-1.4 body")}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, attached.status, "{}", attached.body);
        let id = body_of(&attached)["data"]["id"]
            .as_str()
            .unwrap()
            .to_owned();
        assert_eq!(13, body_of(&attached)["data"]["sizeInBytes"]);

        let read = call(fortuna_api_attachments_by_id_get, &routed(&token, &id));

        assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
        let data = &body_of(&read)["data"];
        assert_eq!("a.pdf", data["fileName"]);
        assert_eq!("application/pdf", data["contentType"]);
        assert_eq!(STANDARD.encode(b"%PDF-1.4 body"), data["content"]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_an_attachment_over_the_size_limit_when_attached_then_it_is_refused_as_the_server_does()
    {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = account_in(&token, "Wallet", "BRL", "0");
        let transaction = expense(&token, &account, &test_category(&token), "5", "2026-03-03");
        let attach = |size: usize| {
            call(
                fortuna_api_transactions_by_id_attachments_post,
                &serde_json::json!({"token": token, "route": {"id": transaction},
                    "body": {"fileName": "a.pdf", "contentType": "application/pdf",
                        "content": STANDARD.encode([b"%PDF-".to_vec(), vec![b'x'; size - 5]].concat())}})
                .to_string(),
            )
        };

        let too_large = attach(10 * 1024 * 1024 + 1);
        let at_limit = attach(10 * 1024 * 1024);

        assert_eq!(
            FORTUNA_STATUS_BAD_REQUEST, too_large.status,
            "{}",
            too_large.body
        );
        assert_eq!(
            "The document exceeds the configured maximum of 10485760 bytes.",
            body_of(&too_large)["errors"][0]
        );
        assert_eq!(FORTUNA_STATUS_CREATED, at_limit.status);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_an_invalid_attachment_when_attached_then_400_lists_the_servers_errors_before_the_transaction_is_looked_up()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let attach = |transaction: &str, body: Value| {
            let response = call(
                fortuna_api_transactions_by_id_attachments_post,
                &serde_json::json!({"token": token, "route": {"id": transaction}, "body": body})
                    .to_string(),
            );
            let errors = body_of(&response)["errors"].clone();
            (response.status, errors)
        };
        let missing = Uuid::new_v4().to_string();

        let renamed = attach(
            &missing,
            serde_json::json!({"fileName": "a.pdf", "contentType": "application/pdf",
                "content": STANDARD.encode(b"not a pdf")}),
        );
        let everything = attach(
            &missing,
            serde_json::json!({"fileName": " ", "contentType": "text/plain",
                "content": ""}),
        );
        let long_name = attach(
            &missing,
            serde_json::json!({"fileName": "n".repeat(301), "contentType": "image/png",
                "content": STANDARD.encode([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])}),
        );

        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!([
                    "The document content does not match its declared content type."
                ])
            ),
            renamed
        );
        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!([
                    "A document file is required.",
                    "A document file name is required.",
                    "The document content type is not allowed. Allowed content types: application/pdf, image/jpeg, image/png."
                ])
            ),
            everything
        );
        assert_eq!(
            (
                FORTUNA_STATUS_BAD_REQUEST,
                serde_json::json!(["A document file name cannot exceed 300 characters."])
            ),
            long_name
        );
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_a_valid_attachment_when_attached_then_its_name_and_type_are_stored_as_the_server_stores_them()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = account_in(&token, "Wallet", "BRL", "0");
        let transaction = expense(&token, &account, &test_category(&token), "5", "2026-03-03");

        let attached = call(
            fortuna_api_transactions_by_id_attachments_post,
            &serde_json::json!({"token": token, "route": {"id": transaction},
                "body": {"fileName": "  C:/docs/Receipt.PDF ", "contentType": " Application/PDF ",
                    "content": STANDARD.encode(b"%PDF-1")}})
            .to_string(),
        );

        assert_eq!(FORTUNA_STATUS_CREATED, attached.status, "{}", attached.body);
        assert_eq!("Receipt.PDF", body_of(&attached)["data"]["fileName"]);
        assert_eq!("application/pdf", body_of(&attached)["data"]["contentType"]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_attachments_when_listed_then_rows_carry_the_output_fields_and_no_content() {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = account_in(&token, "Wallet", "BRL", "0");
        let transaction = expense(&token, &account, &test_category(&token), "5", "2026-03-03");
        let attached = call(
            fortuna_api_transactions_by_id_attachments_post,
            &serde_json::json!({"token": token, "route": {"id": transaction},
                "body": {"fileName": "a.pdf", "contentType": "application/pdf",
                    "content": STANDARD.encode(b"%PDF-1")}})
            .to_string(),
        );
        assert_eq!(FORTUNA_STATUS_CREATED, attached.status, "{}", attached.body);

        let listed = call(
            fortuna_api_transactions_by_id_attachments_get,
            &routed(&token, &transaction),
        );

        assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
        let row = &body_of(&listed)["data"][0];
        assert!(row.get("content").is_none(), "{row}");
        assert_eq!("a.pdf", row["fileName"]);
        assert_eq!("application/pdf", row["contentType"]);
        assert_eq!(6, row["sizeInBytes"]);
        assert_eq!(body_of(&attached)["data"]["id"], row["id"]);
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_attachments_on_several_transactions_when_one_is_listed_then_only_its_rows_are_returned_without_content()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = account_in(&token, "Wallet", "BRL", "0");
        let category = test_category(&token);
        let listed_one = expense(&token, &account, &category, "5", "2026-03-03");
        let other = expense(&token, &account, &category, "7", "2026-03-04");
        let attach = |transaction: &str, name: &str| {
            let attached = call(
                fortuna_api_transactions_by_id_attachments_post,
                &serde_json::json!({"token": token, "route": {"id": transaction},
                    "body": {"fileName": name, "contentType": "application/pdf",
                        "content": STANDARD.encode(b"%PDF-1")}})
                .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, attached.status, "{}", attached.body);
        };
        attach(&other, "other-1.pdf");
        attach(&listed_one, "mine-1.pdf");
        attach(&other, "other-2.pdf");
        attach(&listed_one, "mine-2.pdf");

        let listed = call(
            fortuna_api_transactions_by_id_attachments_get,
            &routed(&token, &listed_one),
        );

        assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
        let body = body_of(&listed);
        let rows = body["data"].as_array().unwrap();
        let names: Vec<&str> = rows
            .iter()
            .map(|row| row["fileName"].as_str().unwrap())
            .collect();
        assert_eq!(vec!["mine-1.pdf", "mine-2.pdf"], names);
        assert!(
            rows.iter().all(|row| row.get("content").is_none()),
            "{body}"
        );
        assert!(
            rows.iter()
                .all(|row| row["transactionId"] == listed_one.as_str()),
            "{body}"
        );
        assert_eq!(2, body["totalItems"], "{body}");
        stop();
        let _ = std::fs::remove_file(path);
    }

    #[test]
    fn given_attachments_of_several_parents_when_the_store_lists_one_parents_children_then_the_query_returns_only_its_rows_without_the_omitted_field()
     {
        let _guard = test_guard();
        stop();
        let path = temp_database();
        let token = create_local_user(&path);
        let account = account_in(&token, "Wallet", "BRL", "0");
        let category = test_category(&token);
        let listed_one = expense(&token, &account, &category, "5", "2026-03-03");
        let other = expense(&token, &account, &category, "7", "2026-03-04");
        for transaction in [&listed_one, &other, &listed_one] {
            let attached = call(
                fortuna_api_transactions_by_id_attachments_post,
                &serde_json::json!({"token": token, "route": {"id": transaction},
                    "body": {"fileName": "a.pdf", "contentType": "application/pdf",
                        "content": STANDARD.encode(b"%PDF-1")}})
                .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, attached.status, "{}", attached.body);
        }
        let user_id: String = Connection::open(&path)
            .unwrap()
            .query_row(
                "SELECT user_id FROM native_offline_record WHERE public_id = ?1",
                params![listed_one],
                |row| row.get(0),
            )
            .unwrap();

        // The rows straight from the store, before any projection: the parent filter and
        // the omission of the file happen in SQL, so no other parent's attachment and no
        // file content ever reaches Rust.
        let rows = current_core()
            .unwrap()
            .store
            .list_children(
                Uuid::parse_str(&user_id).unwrap(),
                "attachments",
                "transactionId",
                Uuid::parse_str(&listed_one).unwrap(),
                Some("content"),
                false,
            )
            .unwrap();

        assert_eq!(2, rows.len());
        assert!(
            rows.iter()
                .all(|row| row["transactionId"] == listed_one.as_str())
        );
        assert!(rows.iter().all(|row| row.get("content").is_none()));
        assert!(rows.iter().all(|row| row["fileName"] == "a.pdf"));
        stop();
        let _ = std::fs::remove_file(path);
    }

    /// The personal-data archive import (UC-92, FR-EX-16…22): `cargo test data_import` runs these.
    mod data_import {
        use super::*;
        use std::collections::BTreeMap;
        use std::io::Write;

        use rust_decimal::Decimal;
        use std::str::FromStr;
        use zip::ZipWriter;
        use zip::write::SimpleFileOptions;

        const API_FIXTURE: &str = "tests/fixtures/archives/api-v1.zip";
        /// The parts a restore never reads (`docs/archive-format.md`).
        const NEVER_RESTORED: [&str; 6] = [
            "local-account",
            "connections",
            "connection-resources",
            "processing-consents",
            "audit-entries",
            "export-history",
        ];

        pub(super) fn fixture() -> Vec<u8> {
            std::fs::read(API_FIXTURE).unwrap()
        }

        pub(super) fn entries(content: &[u8]) -> BTreeMap<String, Vec<u8>> {
            let mut zip = ZipArchive::new(Cursor::new(content)).unwrap();
            (0..zip.len())
                .map(|index| {
                    let mut entry = zip.by_index(index).unwrap();
                    let mut bytes = Vec::new();
                    entry.read_to_end(&mut bytes).unwrap();
                    (entry.name().unwrap().into_owned(), bytes)
                })
                .collect()
        }

        pub(super) fn zip_of(entries: &BTreeMap<String, Vec<u8>>) -> Vec<u8> {
            let mut zip = ZipWriter::new(Cursor::new(Vec::new()));
            for (name, bytes) in entries {
                zip.start_file(name.as_str(), SimpleFileOptions::default())
                    .unwrap();
                zip.write_all(bytes).unwrap();
            }
            zip.finish().unwrap().into_inner()
        }

        pub(super) fn json_of(entries: &BTreeMap<String, Vec<u8>>, name: &str) -> Value {
            serde_json::from_slice(
                entries
                    .get(name)
                    .unwrap_or_else(|| panic!("{name} missing")),
            )
            .unwrap()
        }

        /// The API's fixture with `change` applied to the records of `part`.
        fn fixture_with(part: &str, change: impl FnOnce(&mut Vec<Value>)) -> Vec<u8> {
            let mut files = entries(&fixture());
            let name = format!("data/{part}.json");
            let mut document = json_of(&files, &name);
            change(document["records"].as_array_mut().unwrap());
            files.insert(name, serde_json::to_vec_pretty(&document).unwrap());
            zip_of(&files)
        }

        fn import(token: &str, mode: &str, content: &[u8]) -> Response {
            call(
                fortuna_api_me_data_import_post,
                &serde_json::json!({"token": token,
                    "body": {"mode": mode, "content": STANDARD.encode(content)}})
                .to_string(),
            )
        }

        fn read_import(token: &str, job: &str) -> Response {
            call(
                fortuna_api_me_data_import_by_job_id_get,
                &serde_json::json!({"token": token, "route": {"jobId": job}}).to_string(),
            )
        }

        /// Imports `content` and waits for the import to finish: its job's answer.
        fn imported(token: &str, mode: &str, content: &[u8]) -> Value {
            let queued = import(token, mode, content);
            assert_eq!(FORTUNA_STATUS_ACCEPTED, queued.status, "{}", queued.body);
            let job = body_of(&queued)["data"]["jobId"]
                .as_str()
                .unwrap()
                .to_owned();
            assert_eq!(mode, body_of(&queued)["data"]["mode"]);
            (0..500)
                .find_map(|_| {
                    let response = read_import(token, &job);
                    assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
                    let body = body_of(&response);
                    if matches!(body["data"]["status"].as_i64(), Some(3 | 4)) {
                        Some(body["data"].clone())
                    } else {
                        std::thread::sleep(std::time::Duration::from_millis(10));
                        None
                    }
                })
                .expect("the import did not finish")
        }

        /// The owner's archive, as the core writes it now.
        fn archive(token: &str) -> Vec<u8> {
            let queued = call(
                fortuna_api_me_data_export_post,
                &serde_json::json!({"token": token}).to_string(),
            );
            assert_eq!(FORTUNA_STATUS_ACCEPTED, queued.status, "{}", queued.body);
            let job = body_of(&queued)["data"]["jobId"]
                .as_str()
                .unwrap()
                .to_owned();
            let completed = (0..500)
                .find_map(|_| {
                    let response = call(
                        fortuna_api_me_data_export_by_job_id_get,
                        &serde_json::json!({"token": token, "route": {"jobId": job}}).to_string(),
                    );
                    let body = body_of(&response);
                    match body["data"]["status"].as_i64() {
                        Some(3) => Some(body),
                        Some(4) => panic!("the archive failed: {body}"),
                        _ => {
                            std::thread::sleep(std::time::Duration::from_millis(10));
                            None
                        }
                    }
                })
                .expect("the archive did not complete");
            STANDARD
                .decode(completed["data"]["contentBase64"].as_str().unwrap())
                .unwrap()
        }

        /// `ArchiveComparer`'s rules (`docs/archive-format.md`, "Comparing archives"): the
        /// account two archives hold, part by part and file by file.
        fn account_of(content: &[u8]) -> BTreeMap<String, Value> {
            let files = entries(content);
            let manifest = json_of(&files, "manifest.json");
            let mut account = BTreeMap::new();
            let mut parts: Vec<Value> = manifest["parts"]
                .as_array()
                .unwrap()
                .iter()
                .filter(|part| !NEVER_RESTORED.contains(&part["name"].as_str().unwrap()))
                .cloned()
                .collect();
            parts.sort_by_key(|part| part["name"].as_str().unwrap().to_owned());
            let sorted = |name: &str| {
                let mut values: Vec<String> = manifest[name]
                    .as_array()
                    .unwrap_or_else(|| panic!("manifest.json has no {name}"))
                    .iter()
                    .map(|value| value.as_str().unwrap().to_owned())
                    .collect();
                values.sort();
                serde_json::json!(values)
            };
            account.insert(
                "manifest.json".to_owned(),
                serde_json::json!({
                    "schemaVersion": manifest["schemaVersion"],
                    "archiveType": manifest["archiveType"],
                    "parts": parts,
                    "attachments": sorted("attachments"),
                    "missingAttachments": sorted("missingAttachments"),
                }),
            );
            for part in &parts {
                let name = part["name"].as_str().unwrap();
                let schema = part["schema"].as_str().unwrap();
                account.insert(schema.to_owned(), json_of(&files, schema));
                let mut records: Vec<Value> =
                    json_of(&files, part["path"].as_str().unwrap())["records"]
                        .as_array()
                        .unwrap()
                        .iter()
                        .map(|record| canonical_record(name, record))
                        .collect();
                records.sort_by_key(|record| {
                    record
                        .get("publicId")
                        .or_else(|| record.get("id"))
                        .map(Value::to_string)
                        .unwrap_or_default()
                });
                account.insert(name.to_owned(), serde_json::json!(records));
            }
            for path in manifest["attachments"].as_array().unwrap() {
                let path = path.as_str().unwrap();
                account.insert(
                    path.to_owned(),
                    serde_json::json!(STANDARD.encode(&files[path])),
                );
            }
            account
        }

        fn canonical_record(part: &str, record: &Value) -> Value {
            let mut object = record.as_object().unwrap().clone();
            object.remove("userId");
            object.remove("storageKey");
            if part == "profile" {
                object.retain(|name, _| name == "displayName" || name == "displayCurrencyCode");
            }
            // Connections are never restored: a null connection matches any.
            if part == "import-jobs" {
                object.remove("connectionId");
            }
            Value::Object(
                object
                    .into_iter()
                    .map(|(name, value)| (name, canonical_value(value)))
                    .collect(),
            )
        }

        fn canonical_value(value: Value) -> Value {
            match value {
                Value::String(text) => {
                    let money = !text.is_empty()
                        && text.trim_start_matches('-').split('.').count() <= 2
                        && text.trim_start_matches('-').split('.').all(|part| {
                            !part.is_empty() && part.bytes().all(|b| b.is_ascii_digit())
                        });
                    if money {
                        let number = Decimal::from_str(&text).unwrap().normalize();
                        return Value::String(format!("money:{number}"));
                    }
                    if let Ok(instant) = chrono::DateTime::parse_from_rfc3339(&text) {
                        return Value::String(format!(
                            "instant:{}",
                            instant.with_timezone(&Utc).to_rfc3339()
                        ));
                    }
                    Value::String(text)
                }
                Value::Array(items) => {
                    Value::Array(items.into_iter().map(canonical_value).collect())
                }
                other => other,
            }
        }

        fn assert_same_account(expected: &[u8], actual: &[u8]) {
            let (expected, actual) = (account_of(expected), account_of(actual));
            assert_eq!(
                expected.keys().collect::<Vec<_>>(),
                actual.keys().collect::<Vec<_>>()
            );
            for (name, value) in &expected {
                assert_eq!(value, &actual[name], "{name} differs");
            }
        }

        fn counts_of(path: &Path) -> (i64, i64) {
            let connection = Connection::open(path).unwrap();
            let count = |sql: &str| connection.query_row(sql, [], |row| row.get(0)).unwrap();
            (
                count("SELECT count(*) FROM native_offline_record"),
                count("SELECT count(*) FROM native_operation_job WHERE kind LIKE '/api/imports/%'"),
            )
        }

        #[test]
        fn given_api_fixture_when_imported_into_empty_core_then_archiving_again_matches_fixture() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            let job = imported(&token, "empty", &fixture());

            assert_eq!(3, job["status"], "{job}");
            assert_eq!("empty", job["mode"]);
            assert_eq!(Value::Null, job["reason"]);
            assert_eq!(18, job["counts"]["transactions"], "{job}");
            assert_eq!(3, job["counts"]["attachments"], "{job}");
            assert_eq!(1, job["counts"]["profile"], "{job}");
            assert!(job["expiresAt"].is_string(), "{job}");
            assert_same_account(&fixture(), &archive(&token));
            // The import is audited once, as one operation.
            let audit = call(
                fortuna_api_audit_entries_get,
                &serde_json::json!({"token": token}).to_string(),
            );
            let imports = body_of(&audit)["data"]
                .as_array()
                .unwrap()
                .iter()
                .filter(|entry| entry["entityType"] == "DataImport")
                .count();
            assert_eq!(1, imports, "{}", audit.body);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_core_with_records_when_imported_empty_then_409_account_not_empty() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            create_account(&token, "10");

            let refused = import(&token, "empty", &fixture());

            assert_eq!(FORTUNA_STATUS_CONFLICT, refused.status, "{}", refused.body);
            assert_eq!(
                serde_json::json!(["account-not-empty"]),
                body_of(&refused)["errors"]
            );
            assert_eq!((1, 0), counts_of(&path));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_manual_exchange_rates_when_imported_then_they_neither_block_nor_are_replaced() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let rate = call(
                fortuna_api_exchange_rates_post,
                &format!(
                    r#"{{"token":"{token}","body":{{"baseCurrencyCode":"USD","quoteCurrencyCode":"BRL","rate":5.25,"rateDate":"2026-09-08"}}}}"#
                ),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, rate.status, "{}", rate.body);
            let rates = || {
                Connection::open(&path)
                    .unwrap()
                    .query_row(
                        "SELECT count(*) FROM native_offline_record WHERE resource = 'exchange-rates'",
                        [],
                        |row| row.get::<_, i64>(0),
                    )
                    .unwrap()
            };

            // Rates are reference data the archive has no part for, as in the API: they are
            // not the account's records.
            assert_eq!(3, imported(&token, "empty", &fixture())["status"]);
            assert_eq!(3, imported(&token, "replace", &fixture())["status"]);

            assert_eq!(1, rates());
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_replace_twice_when_imported_then_same_records() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let replaced = create_account(&token, "10");

            assert_eq!(3, imported(&token, "replace", &fixture())["status"]);
            let first = archive(&token);
            assert_eq!(3, imported(&token, "replace", &fixture())["status"]);
            let second = archive(&token);

            assert_same_account(&first, &second);
            assert_same_account(&fixture(), &second);
            let gone = call(fortuna_api_accounts_by_id_get, &routed(&token, &replaced));
            assert_eq!(FORTUNA_STATUS_NOT_FOUND, gone.status, "{}", gone.body);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_two_receipts_same_name_when_imported_then_both_kept() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            assert_eq!(3, imported(&token, "empty", &fixture())["status"]);

            let listed = call(
                fortuna_api_transactions_by_id_attachments_get,
                &routed(&token, "00000011-0000-4000-8000-000000000001"),
            );
            assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
            let mut ids: Vec<String> = body_of(&listed)["data"]
                .as_array()
                .unwrap()
                .iter()
                .inspect(|attachment| assert_eq!("receipt.pdf", attachment["fileName"]))
                .map(|attachment| attachment["id"].as_str().unwrap().to_owned())
                .collect();
            ids.sort();
            assert_eq!(
                vec![
                    "00000019-0000-4000-8000-000000000001",
                    "00000019-0000-4000-8000-000000000002"
                ],
                ids
            );
            let files = entries(&fixture());
            for id in ids {
                let read = call(fortuna_api_attachments_by_id_get, &routed(&token, &id));
                assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
                let path = format!("attachments/{}/receipt.pdf", id.replace('-', ""));
                assert_eq!(
                    STANDARD.encode(&files[&path]),
                    body_of(&read)["data"]["content"],
                    "{id}"
                );
            }
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_dangling_reference_when_imported_then_failed_and_core_unchanged() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let kept = create_account(&token, "10");
            let before = archive(&token);
            let dangling = fixture_with("transactions", |records| {
                records[0]["categoryId"] =
                    Value::String("0000000f-0000-4000-8000-00000000dead".to_owned());
            });

            let job = imported(&token, "replace", &dangling);

            assert_eq!(4, job["status"], "{job}");
            assert_eq!(Value::Null, job["counts"]);
            let reason = job["reason"].as_str().unwrap();
            assert!(reason.contains("transactions"), "{reason}");
            assert!(reason.contains("categoryId"), "{reason}");
            assert!(!reason.contains("dead"), "{reason}");
            let still = call(fortuna_api_accounts_by_id_get, &routed(&token, &kept));
            assert_eq!(FORTUNA_STATUS_OK, still.status, "{}", still.body);
            assert_same_account(&before, &archive(&token));
            stop();
            let _ = std::fs::remove_file(path);
        }

        /// Changes the stored body of record `id` by SQL, as data already on a device may be:
        /// `set` is a `json_set` path and value list.
        fn set_by_sql(path: &Path, id: &str, set: &str) {
            let changed = Connection::open(path)
                .unwrap()
                .execute(
                    &format!(
                        "UPDATE native_offline_record SET body_json = json_set(body_json, {set})
                         WHERE public_id = ?1"
                    ),
                    [id],
                )
                .unwrap();
            assert_eq!(1, changed, "{id}");
        }

        /// Every reference of the archive names a record it holds, as the API's reader
        /// (`ReferenceUnknown`) and the core's require.
        fn assert_references_resolve(content: &[u8]) {
            let files = entries(content);
            let ids = |part: &str| -> Vec<String> {
                json_of(&files, &format!("data/{part}.json"))["records"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .map(|record| {
                        record
                            .get("publicId")
                            .or_else(|| record.get("id"))
                            .unwrap()
                            .to_string()
                            .trim_matches('"')
                            .to_owned()
                    })
                    .collect()
            };
            for (part, field, target) in archive_format::REFERENCES {
                let held = ids(target);
                for record in json_of(&files, &format!("data/{part}.json"))["records"]
                    .as_array()
                    .unwrap()
                {
                    let named: Vec<&str> = match &record[field] {
                        Value::Null => Vec::new(),
                        Value::String(id) => vec![id.as_str()],
                        Value::Array(list) => list.iter().map(|id| id.as_str().unwrap()).collect(),
                        other => panic!("{part}.{field} is {other}"),
                    };
                    for id in named {
                        assert!(held.iter().any(|held| held == id), "{part}.{field}: {id}");
                    }
                }
            }
        }

        #[test]
        fn given_dangling_nullable_references_made_by_sql_when_archived_then_dropped_and_imported_into_a_fresh_core()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let account = create_account(&token, "10");
            let parent = test_category(&token);
            let child = create_owned(
                fortuna_api_categories_post,
                &token,
                serde_json::json!({"name": "Child", "parentId": parent}),
            );
            let transaction = expense(&token, &account, &child, "3", "2026-03-01");
            let gone = "0000000f-0000-4000-8000-00000000dead";
            // Records the core no longer holds, named as a device's older data may name them.
            set_by_sql(&path, &child, &format!("'$.parentId', '{gone}'"));
            set_by_sql(
                &path,
                &transaction,
                &format!("'$.counterpartyId', '{gone}', '$.tagIds', json_array('{gone}')"),
            );

            let content = archive(&token);

            let files = entries(&content);
            let record = |part: &str, id: &str| {
                json_of(&files, &format!("data/{part}.json"))["records"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .find(|record| record["publicId"] == id)
                    .unwrap()
                    .clone()
            };
            assert_eq!(Value::Null, record("categories", &child)["parentId"]);
            let archived = record("transactions", &transaction);
            assert_eq!(Value::Null, archived["counterpartyId"], "{archived}");
            assert_eq!(serde_json::json!([]), archived["tagsIds"], "{archived}");
            assert_references_resolve(&content);
            stop();
            let _ = std::fs::remove_file(path);

            let fresh = temp_database();
            let token = create_local_user(&fresh);
            let job = imported(&token, "empty", &content);
            assert_eq!(3, job["status"], "{job}");
            assert_eq!(1, job["counts"]["transactions"], "{job}");
            stop();
            let _ = std::fs::remove_file(fresh);
        }

        #[test]
        fn given_dangling_required_reference_made_by_sql_when_archived_then_export_fails_naming_it()
        {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let account = create_account(&token, "10");
            let category = test_category(&token);
            let transaction = expense(&token, &account, &category, "3", "2026-03-01");
            let gone = "0000000f-0000-4000-8000-00000000dead";
            set_by_sql(&path, &transaction, &format!("'$.categoryId', '{gone}'"));

            let queued = call(
                fortuna_api_me_data_export_post,
                &serde_json::json!({"token": token}).to_string(),
            );
            let job = body_of(&queued)["data"]["jobId"]
                .as_str()
                .unwrap()
                .to_owned();
            let failed = (0..500)
                .find_map(|_| {
                    let response = call(
                        fortuna_api_me_data_export_by_job_id_get,
                        &serde_json::json!({"token": token, "route": {"jobId": job}}).to_string(),
                    );
                    let body = body_of(&response);
                    match body["data"]["status"].as_i64() {
                        Some(3) => panic!("the archive completed: {body}"),
                        Some(4) => Some(body["data"].clone()),
                        _ => {
                            std::thread::sleep(std::time::Duration::from_millis(10));
                            None
                        }
                    }
                })
                .expect("the archive did not finish");

            let reason = failed["failureReason"].as_str().unwrap();
            assert!(reason.contains("transactions"), "{reason}");
            assert!(reason.contains(&transaction), "{reason}");
            assert!(reason.contains("categoryId"), "{reason}");
            assert!(!reason.contains("dead"), "{reason}");
            stop();
            let _ = std::fs::remove_file(path);
        }

        // Hard deletes take what the HTTP host's lifecycle stores take with them, so nothing
        // left names a record that is gone (`docs/archive-format.md`, rule 11).

        fn hard_deleted(function: NativeOperationFunction, token: &str, id: &str) -> Response {
            call(function, &routed(token, id))
        }

        fn soft_deleted(function: NativeOperationFunction, token: &str, id: &str) {
            let response = call(function, &routed(token, id));
            assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
        }

        fn attach(token: &str, transaction: &str) -> String {
            let attached = call(
                fortuna_api_transactions_by_id_attachments_post,
                &serde_json::json!({"token": token, "route": {"id": transaction},
                    "body": {"fileName": "receipt.pdf", "contentType": "application/pdf",
                        "content": STANDARD.encode(b"%PDF-1.4 receipt")}})
                .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, attached.status, "{}", attached.body);
            body_of(&attached)["data"]["id"]
                .as_str()
                .unwrap()
                .to_owned()
        }

        fn held(path: &Path, id: &str) -> bool {
            Connection::open(path)
                .unwrap()
                .query_row(
                    "SELECT EXISTS(SELECT 1 FROM native_offline_record WHERE public_id = ?1)",
                    [id],
                    |row| row.get(0),
                )
                .unwrap()
        }

        fn assert_refused(response: &Response, message: &str) {
            assert_eq!(
                FORTUNA_STATUS_CONFLICT, response.status,
                "{}",
                response.body
            );
            assert_eq!(message, body_of(response)["errors"][0]);
        }

        /// Archives the owner's records, checks that every reference resolves, and imports the
        /// archive into a fresh core; ends the core at `path`.
        fn assert_imports_into_a_fresh_core(path: &Path, token: &str) {
            let content = archive(token);
            assert_references_resolve(&content);
            stop();
            let _ = std::fs::remove_file(path);
            let fresh = temp_database();
            let token = create_local_user(&fresh);
            let job = imported(&token, "empty", &content);
            assert_eq!(3, job["status"], "{job}");
            stop();
            let _ = std::fs::remove_file(fresh);
        }

        #[test]
        fn given_a_soft_deleted_transaction_with_a_receipt_when_hard_deleted_then_both_go() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let account = create_account(&token, "10");
            let category = test_category(&token);
            let transaction = expense(&token, &account, &category, "3", "2026-03-01");
            let receipt = attach(&token, &transaction);
            soft_deleted(fortuna_api_transactions_by_id_delete, &token, &transaction);

            let response = hard_deleted(
                fortuna_api_transactions_by_id_hard_delete,
                &token,
                &transaction,
            );

            assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
            assert!(!held(&path, &transaction));
            assert!(!held(&path, &receipt));
            assert_imports_into_a_fresh_core(&path, &token);
        }

        #[test]
        fn given_a_category_named_only_by_soft_deleted_records_when_hard_deleted_then_they_go() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let account = create_account(&token, "10");
            let parent = test_category(&token);
            let child = create_owned(
                fortuna_api_categories_post,
                &token,
                serde_json::json!({"name": "Child", "parentId": parent}),
            );
            let named = expense(&token, &account, &parent, "3", "2026-03-01");
            let receipt = attach(&token, &named);
            let in_child = expense(&token, &account, &child, "4", "2026-03-02");
            let rule = create_owned(
                fortuna_api_recurring_transactions_post,
                &token,
                serde_json::json!({"financialAccountId": account, "direction": 1,
                    "amount": "5", "frequency": 3, "startsOn": "2030-01-01",
                    "categoryId": parent}),
            );
            let kept = expense(&token, &account, &test_category(&token), "6", "2026-03-03");
            for transaction in [&named, &in_child] {
                soft_deleted(fortuna_api_transactions_by_id_delete, &token, transaction);
            }
            soft_deleted(
                fortuna_api_recurring_transactions_by_id_delete,
                &token,
                &rule,
            );
            soft_deleted(fortuna_api_categories_by_id_delete, &token, &child);
            soft_deleted(fortuna_api_categories_by_id_delete, &token, &parent);

            let response = hard_deleted(fortuna_api_categories_by_id_hard_delete, &token, &parent);

            assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
            for gone in [&parent, &child, &named, &receipt, &in_child, &rule] {
                assert!(!held(&path, gone), "{gone}");
            }
            assert!(held(&path, &kept));
            assert_imports_into_a_fresh_core(&path, &token);
        }

        #[test]
        fn given_a_category_with_a_live_child_or_a_budget_when_hard_deleted_then_409_as_the_api() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let parent = test_category(&token);
            let child = create_owned(
                fortuna_api_categories_post,
                &token,
                serde_json::json!({"name": "Child", "parentId": parent}),
            );
            let budgeted = test_category(&token);
            let budget = create_owned(
                fortuna_api_budgets_post,
                &token,
                serde_json::json!({"amount": "100", "currencyCode": "BRL", "periodType": 1,
                    "periodStart": "2026-01-01", "includeDescendants": false,
                    "categoryIds": [budgeted]}),
            );
            soft_deleted(fortuna_api_categories_by_id_delete, &token, &parent);
            soft_deleted(fortuna_api_budgets_by_id_delete, &token, &budget);
            soft_deleted(fortuna_api_categories_by_id_delete, &token, &budgeted);

            // As `EfCategoryStore`: every category of the subtree must be soft-deleted...
            assert_refused(
                &hard_deleted(fortuna_api_categories_by_id_hard_delete, &token, &parent),
                "A category must be soft-deleted before it can be permanently deleted.",
            );
            // ...and a budget, even a soft-deleted one, keeps the categories it names.
            assert_refused(
                &hard_deleted(fortuna_api_categories_by_id_hard_delete, &token, &budgeted),
                "The category cannot be permanently deleted while budgets, live transfers, \
                 installment plans or statement settlements still reference it.",
            );
            assert!(held(&path, &parent));
            assert!(held(&path, &child));
            assert!(held(&path, &budgeted));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_an_account_with_soft_deleted_transactions_when_hard_deleted_then_they_go() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let account = create_account(&token, "10");
            let other = create_account(&token, "20");
            let category = test_category(&token);
            let spent = expense(&token, &account, &category, "3", "2026-03-01");
            let receipt = attach(&token, &spent);
            let live = expense(&token, &account, &category, "4", "2026-03-02");
            let goal = create_owned(
                fortuna_api_goals_post,
                &token,
                serde_json::json!({"name": "House", "targetAmount": "1000",
                    "currencyCode": "BRL", "targetDate": "2030-01-01",
                    "accountIds": [other]}),
            );
            soft_deleted(fortuna_api_transactions_by_id_delete, &token, &spent);
            soft_deleted(fortuna_api_accounts_by_id_delete, &token, &account);
            soft_deleted(fortuna_api_goals_by_id_delete, &token, &goal);
            soft_deleted(fortuna_api_accounts_by_id_delete, &token, &other);

            // A live transaction keeps the account...
            assert_refused(
                &hard_deleted(fortuna_api_accounts_by_id_hard_delete, &token, &account),
                "Financial account cannot be permanently deleted while live transactions \
                 reference it.",
            );
            // ...and a goal, even a soft-deleted one, keeps the accounts it names.
            assert_refused(
                &hard_deleted(fortuna_api_accounts_by_id_hard_delete, &token, &other),
                "Financial account cannot be permanently deleted while goals, recurring \
                 transactions, connections, live transfers or statement settlements still \
                 reference it.",
            );
            soft_deleted(fortuna_api_transactions_by_id_delete, &token, &live);

            let response = hard_deleted(fortuna_api_accounts_by_id_hard_delete, &token, &account);

            assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
            for gone in [&account, &spent, &receipt, &live] {
                assert!(!held(&path, gone), "{gone}");
            }
            assert!(held(&path, &other));
            assert_imports_into_a_fresh_core(&path, &token);
        }

        #[test]
        fn given_an_investment_with_movements_when_hard_deleted_then_they_go() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let investment = |name: &str| {
                create_owned(
                    fortuna_api_investments_post,
                    &token,
                    serde_json::json!({"instrument": name, "investmentType": 1,
                        "currencyCode": "BRL"}),
                )
            };
            let fund = investment("Fund");
            let aimed = investment("Aimed");
            let child = |function: NativeOperationFunction, body: Value| {
                let stored = call(
                    function,
                    &serde_json::json!({"token": token, "route": {"id": fund}, "body": body})
                        .to_string(),
                );
                assert_eq!(FORTUNA_STATUS_CREATED, stored.status, "{}", stored.body);
                body_of(&stored)["data"]["id"].as_str().unwrap().to_owned()
            };
            let movement = child(
                fortuna_api_investments_by_id_movements_post,
                serde_json::json!({"movementType": 1, "amount": "50",
                    "occurredOn": "2026-03-01"}),
            );
            let valuation = child(
                fortuna_api_investments_by_id_valuations_post,
                serde_json::json!({"value": "60", "valuedOn": "2026-03-02"}),
            );
            create_owned(
                fortuna_api_goals_post,
                &token,
                serde_json::json!({"name": "Retire", "targetAmount": "1000",
                    "currencyCode": "BRL", "targetDate": "2030-01-01",
                    "investmentIds": [aimed]}),
            );
            soft_deleted(fortuna_api_investments_by_id_delete, &token, &fund);
            soft_deleted(fortuna_api_investments_by_id_delete, &token, &aimed);

            assert_refused(
                &hard_deleted(fortuna_api_investments_by_id_hard_delete, &token, &aimed),
                "Investment cannot be permanently deleted while a live goal references it.",
            );
            let response = hard_deleted(fortuna_api_investments_by_id_hard_delete, &token, &fund);

            assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
            for gone in [&fund, &movement, &valuation] {
                assert!(!held(&path, gone), "{gone}");
            }
            assert!(held(&path, &aimed));
            assert_imports_into_a_fresh_core(&path, &token);
        }

        #[test]
        fn given_soft_deleted_transfer_and_installments_with_receipts_when_hard_deleted_then_they_go()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let origin = create_account(&token, "100");
            let destination = create_account(&token, "0");
            let transfer = record_transfer(
                &token,
                serde_json::json!({"originFinancialAccountId": origin,
                    "destinationFinancialAccountId": destination, "amount": "30",
                    "occurredOn": "2026-03-02"}),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, transfer.status, "{}", transfer.body);
            let transfer = body_of(&transfer)["data"].clone();
            let outbound = transfer["outboundTransactionId"]
                .as_str()
                .unwrap()
                .to_owned();
            let inbound = transfer["inboundTransactionId"]
                .as_str()
                .unwrap()
                .to_owned();
            let transfer = transfer["id"].as_str().unwrap().to_owned();
            let leg_receipt = attach(&token, &inbound);
            let plan = record_plan(
                &token,
                serde_json::json!({"creditCardId": create_owned(
                        fortuna_api_credit_cards_post,
                        &token,
                        serde_json::json!({"name": "Card", "issuer": "Bank",
                            "currencyCode": "BRL", "creditLimit": "5000", "closingDay": 5,
                            "dueDay": 15}),
                    ),
                    "categoryId": test_category(&token), "totalAmount": "100",
                    "installmentCount": 2, "purchasedOn": "2026-01-31"}),
            );
            assert_eq!(FORTUNA_STATUS_CREATED, plan.status, "{}", plan.body);
            let plan = body_of(&plan)["data"].clone();
            let installments: Vec<String> = plan["installments"]
                .as_array()
                .unwrap()
                .iter()
                .map(|installment| installment["transactionId"].as_str().unwrap().to_owned())
                .collect();
            let plan = plan["id"].as_str().unwrap().to_owned();
            let plan_receipt = attach(&token, &installments[1]);
            soft_deleted(fortuna_api_transfers_by_id_delete, &token, &transfer);
            soft_deleted(fortuna_api_installment_plans_by_id_delete, &token, &plan);

            for transaction in [&outbound, &installments[0]] {
                let response = hard_deleted(
                    fortuna_api_transactions_by_id_hard_delete,
                    &token,
                    transaction,
                );
                assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
            }

            let mut gone = vec![
                &transfer,
                &outbound,
                &inbound,
                &leg_receipt,
                &plan,
                &plan_receipt,
            ];
            gone.extend(installments.iter());
            for gone in gone {
                assert!(!held(&path, gone), "{gone}");
            }
            assert_imports_into_a_fresh_core(&path, &token);
        }

        #[test]
        fn given_archive_over_limit_when_imported_then_refused_with_reason() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let content = fixture();
            archive_import::set_import_archive_limit_for_test(content.len() - 1);

            let refused = import(&token, "empty", &content);
            archive_import::set_import_archive_limit_for_test(archive_import::IMPORT_ARCHIVE_LIMIT);

            assert_eq!(
                FORTUNA_STATUS_PAYLOAD_TOO_LARGE, refused.status,
                "{}",
                refused.body
            );
            let reason = body_of(&refused)["errors"][0].as_str().unwrap().to_owned();
            assert!(reason.contains("size limit"), "{reason}");
            assert_eq!(Value::Null, body_of(&refused)["data"]);
            assert_eq!((0, 0), counts_of(&path));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_import_job_when_read_by_another_token_then_404() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let job = imported(&token, "empty", &fixture());
            let job_id = job["jobId"].as_str().unwrap().to_owned();
            let now = "2026-09-09T12:34:56.1234567Z";
            let other = Uuid::new_v4();
            let connection = Connection::open(&path).unwrap();
            connection
                .execute(
                    "INSERT INTO native_user_profile(public_id, display_name, created_at, updated_at)
                     VALUES (?1, 'Other User', ?2, ?2)",
                    params![other.to_string(), now],
                )
                .unwrap();
            connection
                .execute(
                    "INSERT INTO native_local_account(public_id, user_id, name, secret_hash, created_at, updated_at)
                     VALUES (?1, ?2, 'Other User', ?3, ?4, ?4)",
                    params![Uuid::new_v4().to_string(), other.to_string(),
                        hash_secret("another-horse-battery").unwrap(), now],
                )
                .unwrap();
            drop(connection);
            let other_token = token_from(&call(
                fortuna_api_local_accounts_authenticate_post,
                r#"{"name":"Other User","secret":"another-horse-battery"}"#,
            ));

            let foreign = read_import(&other_token, &job_id);
            let unknown = read_import(&token, &Uuid::new_v4().to_string());

            assert_eq!(FORTUNA_STATUS_NOT_FOUND, foreign.status, "{}", foreign.body);
            assert_eq!(FORTUNA_STATUS_NOT_FOUND, unknown.status, "{}", unknown.body);
            assert_eq!(
                serde_json::json!(["The personal data archive import was not found."]),
                body_of(&foreign)["errors"]
            );
            assert_eq!(FORTUNA_STATUS_OK, read_import(&token, &job_id).status);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_statement_totals_apart_from_charges_when_imported_then_kept_and_charges_still_count()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let statement = "00000007-0000-4000-8000-000000000002";
            let content = fixture_with("credit-card-statements", |records| {
                let record = records
                    .iter_mut()
                    .find(|record| record["publicId"] == statement)
                    .unwrap();
                record["purchaseTotal"] = Value::String("25.5".to_owned());
                record["amountDue"] = Value::String("30.5".to_owned());
            });

            assert_eq!(3, imported(&token, "empty", &content)["status"]);
            assert_same_account(&content, &archive(&token));
            let card = statement_of(&token, statement)["creditCardId"]
                .as_str()
                .unwrap()
                .to_owned();
            let charged = charge(
                &token,
                &card,
                "00000002-0000-4000-8000-000000000001",
                1,
                "10",
                "2026-08-20",
            );
            let assigned = call(
                fortuna_api_transactions_by_id_get,
                &routed(&token, &charged),
            );
            assert_eq!(
                statement,
                body_of(&assigned)["data"]["statementId"],
                "{}",
                assigned.body
            );

            let files = entries(&archive(&token));
            let record = json_of(&files, "data/credit-card-statements.json")["records"]
                .as_array()
                .unwrap()
                .iter()
                .find(|record| record["publicId"] == statement)
                .unwrap()
                .clone();
            assert_eq!("35.5", record["purchaseTotal"], "{record}");
            assert_eq!("40.5", record["amountDue"], "{record}");
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_statement_totals_apart_from_charges_when_imported_then_served_and_settled_as_archived()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let statement = "00000007-0000-4000-8000-000000000002";
            let content = fixture_with("credit-card-statements", |records| {
                let record = records
                    .iter_mut()
                    .find(|record| record["publicId"] == statement)
                    .unwrap();
                record["purchaseTotal"] = Value::String("25.5".to_owned());
                record["amountDue"] = Value::String("30.5".to_owned());
            });
            assert_eq!(3, imported(&token, "empty", &content)["status"]);

            // Served as the archive states them, so the statement and its archive agree.
            let served = statement_of(&token, statement);
            assert_eq!("25.5", served["purchaseTotal"], "{served}");
            assert_eq!("30.5", served["amountDue"], "{served}");

            let card = served["creditCardId"].as_str().unwrap().to_owned();
            charge(
                &token,
                &card,
                "00000002-0000-4000-8000-000000000001",
                1,
                "10",
                "2026-08-20",
            );
            let served = statement_of(&token, statement);
            assert_eq!("35.5", served["purchaseTotal"], "{served}");
            assert_eq!("40.5", served["amountDue"], "{served}");

            let closed = call(
                fortuna_api_statements_by_id_close_post,
                &routed(&token, statement),
            );
            assert_eq!(FORTUNA_STATUS_OK, closed.status, "{}", closed.body);
            let settled = settle(
                &token,
                statement,
                serde_json::json!({"financialAccountId": "00000005-0000-4000-8000-000000000001",
                    "amount": "5", "paymentDate": "2026-09-10"}),
            );
            assert_eq!(FORTUNA_STATUS_OK, settled.status, "{}", settled.body);
            let data = &body_of(&settled)["data"];
            assert_eq!("40.5", data["statementAmountDue"], "{data}");
            assert_eq!("35.5", data["remainingBalance"], "{data}");
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_a_job_id_another_account_holds_when_replaced_then_refused_and_nothing_purged() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let account = create_account(&token, "10");
            // A finished export: replace refuses while one is still running.
            archive(&token);
            // Job ids are unique on the installation: another local user's job already holds
            // the id of one of the archive's import jobs, so its insert fails after the purge.
            let other = Uuid::new_v4().to_string();
            let connection = Connection::open(&path).unwrap();
            connection
                .execute(
                    "INSERT INTO native_user_profile(public_id, display_name, display_currency, created_at, updated_at)
                     VALUES (?1, 'Other User', 'BRL', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
                    [&other],
                )
                .unwrap();
            connection
                .execute(
                    "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress, request_json, created_at, updated_at)
                     VALUES ('00000018-0000-4000-8000-000000000002', ?1, '/api/imports/excel', 3, 100, '{}',
                             '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
                    [&other],
                )
                .unwrap();
            let jobs = |connection: &Connection| -> i64 {
                connection
                    .query_row(
                        "SELECT count(*) FROM native_operation_job
                         WHERE user_id = ?1 OR kind = '/api/me/data-export'",
                        [&other],
                        |row| row.get(0),
                    )
                    .unwrap()
            };
            let before = jobs(&connection);
            drop(connection);

            let job = imported(&token, "replace", &fixture());

            assert_eq!(4, job["status"], "{job}");
            assert_eq!(
                "Records in this archive already belong to another account on this server.",
                job["reason"]
            );
            let kept = call(fortuna_api_accounts_by_id_get, &routed(&token, &account));
            assert_eq!(FORTUNA_STATUS_OK, kept.status, "{}", kept.body);
            assert_eq!((1, 1), counts_of(&path));
            assert_eq!(before, jobs(&Connection::open(&path).unwrap()));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_upper_case_attachment_id_when_imported_then_canonical_and_its_file_kept() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let content = fixture_with("attachments", |records| {
                for record in records.iter_mut() {
                    let id = record["publicId"].as_str().unwrap().to_uppercase();
                    record["publicId"] = Value::String(id);
                }
            });

            assert_eq!(3, imported(&token, "empty", &content)["status"]);

            let files = entries(&archive(&token));
            let manifest = json_of(&files, "manifest.json");
            assert_eq!(serde_json::json!([]), manifest["missingAttachments"]);
            assert_eq!(3, manifest["attachments"].as_array().unwrap().len());
            let read = call(
                fortuna_api_attachments_by_id_get,
                &routed(&token, "00000019-0000-4000-8000-000000000003"),
            );
            assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_running_and_pluggy_jobs_when_imported_and_restarted_then_restored_as_given() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let content = fixture_with("import-jobs", |records| {
                records[0]["status"] = Value::String("Running".to_owned());
            });
            assert_eq!(3, imported(&token, "empty", &content)["status"]);

            stop();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            let token = token_from(&call(
                fortuna_api_local_accounts_authenticate_post,
                r#"{"name":"Local User","secret":"correct-horse-battery-staple"}"#,
            ));

            let files = entries(&archive(&token));
            let jobs = json_of(&files, "data/import-jobs.json")["records"].clone();
            let job = |id: &str| {
                jobs.as_array()
                    .unwrap()
                    .iter()
                    .find(|job| job["publicId"] == id)
                    .unwrap()
                    .clone()
            };
            let excel = job("00000018-0000-4000-8000-000000000001");
            assert_eq!("Running", excel["status"], "{excel}");
            assert_eq!(Value::Null, excel["failureReason"], "{excel}");
            let pluggy = job("00000018-0000-4000-8000-000000000002");
            assert_eq!("Pluggy", pluggy["sourceType"], "{pluggy}");
            assert_eq!(
                "00000017-0000-4000-8000-000000000001",
                pluggy["connectionId"]
            );
            assert_eq!(1, pluggy["importedCount"], "{pluggy}");
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_bad_mode_or_no_archive_when_imported_then_400() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            let mode = import(&token, "merge", &fixture());
            let missing = call(
                fortuna_api_me_data_import_post,
                &serde_json::json!({"token": token, "body": {"mode": "empty"}}).to_string(),
            );

            assert_eq!(FORTUNA_STATUS_BAD_REQUEST, mode.status, "{}", mode.body);
            assert_eq!(
                serde_json::json!(["The mode must be empty or replace."]),
                body_of(&mode)["errors"]
            );
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, missing.status,
                "{}",
                missing.body
            );
            assert_eq!(
                serde_json::json!(["An archive file is required."]),
                body_of(&missing)["errors"]
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_content_that_is_not_base64_when_imported_then_400_naming_it() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            let refused = call(
                fortuna_api_me_data_import_post,
                &serde_json::json!({"token": token,
                    "body": {"mode": "empty", "content": "not base64 at all!"}})
                .to_string(),
            );

            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, refused.status,
                "{}",
                refused.body
            );
            assert_eq!(
                serde_json::json!(["The archive is not valid base64."]),
                body_of(&refused)["errors"]
            );
            assert_eq!((0, 0), counts_of(&path));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_another_job_pending_when_a_replace_is_requested_then_409_and_nothing_changes() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);
            let kept = create_account(&token, "10");
            let connection = Connection::open(&path).unwrap();
            let user: String = connection
                .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                    row.get(0)
                })
                .unwrap();
            // An Excel import whose worker has not finished: replace would delete its job
            // under it.
            connection
                .execute(
                    "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                         request_json, created_at, updated_at)
                     VALUES (?1, ?2, '/api/imports/excel', 2, 10, '{}', ?3, ?3)",
                    params![Uuid::new_v4().to_string(), user, "2026-12-19T10:00:00Z"],
                )
                .unwrap();
            drop(connection);

            let refused = import(&token, "replace", &fixture());

            assert_eq!(FORTUNA_STATUS_CONFLICT, refused.status, "{}", refused.body);
            assert_eq!(
                serde_json::json!([persistence::JOBS_RUNNING]),
                body_of(&refused)["errors"]
            );
            let still = call(fortuna_api_accounts_by_id_get, &routed(&token, &kept));
            assert_eq!(FORTUNA_STATUS_OK, still.status, "{}", still.body);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_not_a_zip_when_imported_then_failed_naming_it() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            let job = imported(&token, "empty", b"not a zip at all");

            assert_eq!(4, job["status"], "{job}");
            assert_eq!("The archive is not a ZIP file.", job["reason"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[cfg(single_connection)]
        #[test]
        fn given_single_connection_mode_when_an_archive_is_imported_then_it_is_complete_when_first_polled()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            let queued = import(&token, "empty", &fixture());
            assert_eq!(FORTUNA_STATUS_ACCEPTED, queued.status, "{}", queued.body);
            let job = body_of(&queued)["data"]["jobId"]
                .as_str()
                .unwrap()
                .to_owned();
            let polled = read_import(&token, &job);

            // The job ran inline, on the one connection, before the request returned.
            assert_eq!(3, body_of(&polled)["data"]["status"], "{}", polled.body);
            stop();
            let _ = std::fs::remove_file(path);
        }
    }
    mod replica {
        use super::*;

        fn state(token: &str) -> Response {
            call(
                fortuna_replica_state,
                &serde_json::json!({"token": token}).to_string(),
            )
        }

        fn body_of(response: &Response) -> Value {
            serde_json::from_str(&response.body).unwrap()
        }

        #[test]
        fn given_core_without_copy_when_state_is_read_then_409_not_a_replica() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            let refused = state(&token);

            assert_eq!(FORTUNA_STATUS_CONFLICT, refused.status, "{}", refused.body);
            let body = body_of(&refused);
            assert_eq!(serde_json::json!({"code": "not-a-replica"}), body["data"]);
            assert_eq!(false, body["success"]);
            assert_eq!(
                serde_json::json!(["This core does not hold a local copy."]),
                body["errors"]
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_uninitialized_core_when_state_is_read_then_503() {
            let _guard = test_guard();
            stop();

            let refused = state("any");

            assert_eq!(
                FORTUNA_STATUS_NOT_INITIALIZED, refused.status,
                "{}",
                refused.body
            );
        }

        #[test]
        fn given_core_with_copy_when_state_is_read_with_a_foreign_token_then_401() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            // Without a marker, even a token nobody holds answers 409 first.
            assert_eq!(FORTUNA_STATUS_CONFLICT, state("nobody").status);
            let connection = Connection::open(&path).unwrap();
            let user: String = connection
                .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                    row.get(0)
                })
                .unwrap();
            connection
                .execute(
                    "INSERT INTO native_replica(singleton, user_id, server_address, subject,
                         cursor, device_key_hash, import_job_id, ready, started_at)
                     VALUES (1, ?1, 'https://fortuna.example', 'sub-1', NULL, zeroblob(32),
                         ?2, 1, 't')",
                    params![user, Uuid::new_v4().to_string()],
                )
                .unwrap();
            drop(connection);

            assert_eq!(FORTUNA_STATUS_UNAUTHORIZED, state("nobody").status);
            let summary = state(&token);
            assert_eq!(FORTUNA_STATUS_OK, summary.status, "{}", summary.body);
            assert_eq!(
                serde_json::json!({
                    "serverAddress": "https://fortuna.example", "subject": "sub-1",
                    "cursor": null, "pending": 0, "conflicts": 0,
                    "missingAttachments": 0, "toRefresh": [], "outboxTail": 0
                }),
                body_of(&summary)["data"]
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        // Starting a copy from the server's archive, and opening it with the device key (Task 2).

        use super::data_import::{entries, fixture, json_of, zip_of};

        const SERVER: &str = "https://fortuna.example";
        const SUBJECT: &str = "sub-1";
        /// The parts a replica start never writes: the profile updates the start's own, and a
        /// copy skips the imports.
        const NOT_RECORDS: [&str; 3] = ["profile", "import-jobs", "imported-records"];

        /// A started copy: the start's token, its device key and its import job.
        struct LocalCopy {
            token: String,
            key: String,
            job: String,
        }

        /// Base64 of 32 random bytes: a device key.
        fn key() -> String {
            let mut bytes = [0_u8; 32];
            bytes[..16].copy_from_slice(Uuid::new_v4().as_bytes());
            bytes[16..].copy_from_slice(Uuid::new_v4().as_bytes());
            STANDARD.encode(bytes)
        }

        /// The API's fixture with its manifest changed by `change`.
        fn archive_with_manifest(change: impl FnOnce(&mut Value)) -> Vec<u8> {
            let mut files = entries(&fixture());
            let mut manifest = json_of(&files, "manifest.json");
            change(&mut manifest);
            files.insert(
                "manifest.json".to_owned(),
                serde_json::to_vec_pretty(&manifest).unwrap(),
            );
            zip_of(&files)
        }

        /// The API's fixture, as an instance with local copies writes it.
        fn archive_with_cursor(cursor: &str, sequence: i64) -> Vec<u8> {
            archive_with_manifest(|manifest| {
                manifest["syncCursor"] = Value::from(cursor);
                manifest["syncSequence"] = Value::from(sequence);
            })
        }

        fn start_body(key: &str, content: &str) -> String {
            serde_json::json!({"body": {
                "serverAddress": SERVER,
                "subject": SUBJECT,
                "deviceKey": key,
                "archive": {
                    "fileName": "fortuna-personal-data.zip",
                    "contentType": "application/zip",
                    "content": content
                }
            }})
            .to_string()
        }

        fn start(key: &str, content: &[u8]) -> Response {
            call(
                fortuna_replica_start,
                &start_body(key, &STANDARD.encode(content)),
            )
        }

        fn open(key: &str) -> Response {
            call(
                fortuna_replica_open,
                &serde_json::json!({"body": {"deviceKey": key}}).to_string(),
            )
        }

        fn poll(token: &str, job: &str) -> Response {
            call(
                fortuna_api_me_data_import_by_job_id_get,
                &serde_json::json!({"token": token, "route": {"jobId": job}}).to_string(),
            )
        }

        /// Polls the start's job until `done` accepts the answer.
        fn poll_until(token: &str, job: &str, done: impl Fn(&Response) -> bool) -> Response {
            (0..500)
                .find_map(|_| {
                    let response = poll(token, job);
                    if done(&response) {
                        Some(response)
                    } else {
                        std::thread::sleep(std::time::Duration::from_millis(10));
                        None
                    }
                })
                .expect("the start's job did not finish")
        }

        /// Starts a copy of `content` in the initialized core and waits for its import.
        fn start_copy_of(content: &[u8]) -> LocalCopy {
            let key = key();
            let started = start(&key, content);
            assert_eq!(FORTUNA_STATUS_ACCEPTED, started.status, "{}", started.body);
            let data = body_of(&started)["data"].clone();
            let token = data["token"].as_str().unwrap().to_owned();
            let job = data["jobId"].as_str().unwrap().to_owned();
            let completed = poll_until(&token, &job, |response| {
                response.status == FORTUNA_STATUS_OK
                    && matches!(body_of(response)["data"]["status"].as_i64(), Some(3 | 4))
            });
            assert_eq!(
                3,
                body_of(&completed)["data"]["status"],
                "{}",
                completed.body
            );
            LocalCopy { token, key, job }
        }

        /// Initializes a core at `path` and starts a copy of the fixture in it (cursor `c-1`,
        /// sequence 77).
        fn start_copy(path: &Path) -> LocalCopy {
            assert_eq!(FORTUNA_STATUS_OK, initialize(path, true).status);
            start_copy_of(&archive_with_cursor("c-1", 77))
        }

        fn rows(path: &Path, sql: &str) -> i64 {
            Connection::open(path)
                .unwrap()
                .query_row(sql, [], |row| row.get(0))
                .unwrap()
        }

        /// A row in each table a copy keeps beside its marker: an entry, a conflict, a
        /// statement to recompute and an id to refresh.
        const REPLICA_WORK_ROWS: [&str; 4] = [
            "INSERT INTO native_replica_outbox(replay_id, method, route, query_json,
                 assigned_ids_json, base_versions_json, touched_json, made_at)
             VALUES ('r-1', 'POST', '/api/tags', '{}', '{}', '{}', '[]', 't')",
            "INSERT INTO native_replica_conflict(id, sequence, replay_id, method, route,
                 query_json, assigned_ids_json, base_versions_json, touched_json, made_at,
                 refused_at, status, message)
             VALUES ('c-1', 900, 'r-2', 'POST', '/api/tags', '{}', '{}', '{}', '[]', 't', 't',
                 412, 'changed')",
            "INSERT INTO native_replica_dirty_statement(statement_id) VALUES ('s-1')",
            "INSERT INTO native_replica_refresh(record_id) VALUES ('x-1')",
        ];

        /// The raw tables hold nothing a start writes, nor anything a copy keeps.
        fn assert_core_is_empty(path: &Path) {
            for table in [
                "native_user_profile",
                "native_replica",
                "native_operation_job",
                "native_offline_record",
                "native_audit_subject",
                "native_audit_entry",
                "native_replica_outbox",
                "native_replica_conflict",
                "native_replica_dirty_statement",
                "native_replica_refresh",
            ] {
                assert_eq!(
                    0,
                    rows(path, &format!("SELECT COUNT(*) FROM {table}")),
                    "{table}"
                );
            }
        }

        fn assert_refused(response: &Response, status: c_int, code: &str, message: &str) {
            assert_eq!(status, response.status, "{}", response.body);
            let body = body_of(response);
            assert_eq!(serde_json::json!({"code": code}), body["data"]);
            assert_eq!(false, body["success"]);
            assert_eq!(serde_json::json!([message]), body["errors"]);
        }

        const CORE_NOT_EMPTY_MESSAGE: &str =
            "A local copy starts only in a core with no local account and no records.";

        #[test]
        fn given_empty_core_when_started_and_polled_then_copy_is_ready_with_the_manifest_cursor() {
            let _guard = test_guard();
            stop();
            let path = temp_database();

            let copy = start_copy(&path);

            let summary = state(&copy.token);
            assert_eq!(FORTUNA_STATUS_OK, summary.status, "{}", summary.body);
            let data = body_of(&summary)["data"].clone();
            assert_eq!(SERVER, data["serverAddress"]);
            assert_eq!(SUBJECT, data["subject"]);
            assert_eq!("c-1", data["cursor"]);
            assert_eq!(0, data["pending"]);
            assert_eq!(0, data["conflicts"]);
            let manifest = json_of(&entries(&fixture()), "manifest.json");
            let expected: i64 = manifest["parts"]
                .as_array()
                .unwrap()
                .iter()
                .filter(|part| {
                    let name = part["name"].as_str().unwrap();
                    archive_format::RESTORED_PARTS.contains(&name) && !NOT_RECORDS.contains(&name)
                })
                .map(|part| part["count"].as_i64().unwrap())
                .sum();
            assert!(expected > 0);
            assert_eq!(
                expected,
                rows(&path, "SELECT COUNT(*) FROM native_offline_record")
            );
            assert_eq!(
                0,
                rows(
                    &path,
                    "SELECT COUNT(*) FROM native_offline_record
                     WHERE resource IN ('import-jobs', 'imported-records')"
                )
            );
            assert_eq!(
                0,
                rows(
                    &path,
                    "SELECT COUNT(*) FROM native_offline_record WHERE sync_version IS NOT 77"
                )
            );
            let jobs: Vec<String> = {
                let connection = Connection::open(&path).unwrap();
                let mut statement = connection
                    .prepare("SELECT public_id FROM native_operation_job")
                    .unwrap();
                statement
                    .query_map([], |row| row.get(0))
                    .unwrap()
                    .collect::<rusqlite::Result<_>>()
                    .unwrap()
            };
            assert_eq!(vec![copy.job.clone()], jobs);
            assert_eq!(
                1,
                rows(
                    &path,
                    "SELECT COUNT(*) FROM native_replica WHERE ready = 1 AND cursor = 'c-1'"
                )
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_archive_statements_when_started_then_their_totals_are_kept_as_synced_figures() {
            let _guard = test_guard();
            stop();
            let path = temp_database();

            start_copy(&path);

            let statements = json_of(&entries(&fixture()), "data/credit-card-statements.json");
            let connection = Connection::open(&path).unwrap();
            for statement in statements["records"].as_array().unwrap() {
                let extra: String = connection
                    .query_row(
                        "SELECT archive_extra_json FROM native_offline_record
                         WHERE resource = 'statements' AND public_id = ?1",
                        [statement["publicId"].as_str().unwrap()],
                        |row| row.get(0),
                    )
                    .unwrap();
                let extra: Value = serde_json::from_str(&extra).unwrap();
                for (synced, archived) in [
                    ("syncedPurchaseTotal", "purchaseTotal"),
                    ("syncedAmountDue", "amountDue"),
                ] {
                    let decimal = |value: &Value| {
                        rust_decimal::Decimal::from_str_exact(
                            value
                                .as_str()
                                .map_or_else(|| value.to_string(), str::to_owned)
                                .as_str(),
                        )
                        .unwrap()
                    };
                    assert_eq!(
                        decimal(&statement[archived]),
                        decimal(&extra[synced]),
                        "{extra}"
                    );
                }
            }
            drop(connection);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_core_with_a_local_account_when_started_then_409_core_not_empty_and_nothing_written()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            create_local_user(&path);

            let refused = start(&key(), &archive_with_cursor("c-1", 77));

            assert_refused(
                &refused,
                FORTUNA_STATUS_CONFLICT,
                "core-not-empty",
                CORE_NOT_EMPTY_MESSAGE,
            );
            assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_user_profile"));
            assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_replica"));
            assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_operation_job"));
            assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_offline_record"));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_core_with_records_when_started_then_409_core_not_empty() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            let user = Uuid::new_v4().to_string();
            let connection = Connection::open(&path).unwrap();
            connection
                .execute(
                    "INSERT INTO native_user_profile(public_id, display_name, created_at, updated_at)
                     VALUES (?1, 'Owner', 't', 't')",
                    [&user],
                )
                .unwrap();
            connection
                .execute(
                    "INSERT INTO native_offline_record(public_id, user_id, resource, body_json,
                         is_deleted, created_at, updated_at)
                     VALUES (?1, ?2, 'categories', '{}', 0, 't', 't')",
                    params![Uuid::new_v4().to_string(), user],
                )
                .unwrap();
            drop(connection);

            let refused = start(&key(), &archive_with_cursor("c-1", 77));

            assert_refused(
                &refused,
                FORTUNA_STATUS_CONFLICT,
                "core-not-empty",
                CORE_NOT_EMPTY_MESSAGE,
            );
            assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_replica"));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_rows_left_without_a_copy_when_started_then_409_core_not_empty() {
            let _guard = test_guard();
            for sql in REPLICA_WORK_ROWS {
                stop();
                let path = temp_database();
                assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
                Connection::open(&path).unwrap().execute(sql, []).unwrap();

                let refused = start(&key(), &archive_with_cursor("c-1", 77));

                assert_refused(
                    &refused,
                    FORTUNA_STATUS_CONFLICT,
                    "core-not-empty",
                    CORE_NOT_EMPTY_MESSAGE,
                );
                assert_eq!(
                    0,
                    rows(&path, "SELECT COUNT(*) FROM native_replica"),
                    "{sql}"
                );
                stop();
                let _ = std::fs::remove_file(path);
            }
        }

        const SYNC_POSITION_MISSING: &str = "manifest.json has no syncCursor or syncSequence: the archive was not made for a local copy.";

        /// Starting with `content` is refused at the call with 400 `reason`, nothing written.
        fn assert_start_refused_at_once(path: &Path, content: &[u8], reason: &str) {
            let refused = start(&key(), content);

            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, refused.status,
                "{}",
                refused.body
            );
            assert_eq!(serde_json::json!([reason]), body_of(&refused)["errors"]);
            assert_core_is_empty(path);
        }

        #[test]
        fn given_archive_without_sync_cursor_when_started_then_400_and_nothing_written() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            let without_cursor = archive_with_manifest(|manifest| {
                manifest["syncSequence"] = Value::from(77);
            });

            assert_start_refused_at_once(&path, &without_cursor, SYNC_POSITION_MISSING);

            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_archive_with_negative_sync_sequence_when_started_then_400_and_nothing_written() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);

            assert_start_refused_at_once(
                &path,
                &archive_with_cursor("c-1", -1),
                SYNC_POSITION_MISSING,
            );

            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_archive_that_is_not_a_zip_when_started_then_400_naming_it_and_nothing_written() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);

            assert_start_refused_at_once(
                &path,
                b"not a zip at all",
                "The archive is not a ZIP file.",
            );

            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_archive_with_a_refused_record_when_started_then_core_is_as_before_and_can_start_again()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            let mut files = entries(&archive_with_cursor("c-1", 77));
            let mut transactions = json_of(&files, "data/transactions.json");
            let named = transactions["records"]
                .as_array_mut()
                .unwrap()
                .iter_mut()
                .find(|record| record["financialAccountId"].is_string())
                .unwrap();
            named["financialAccountId"] = Value::from(Uuid::new_v4().to_string());
            files.insert(
                "data/transactions.json".to_owned(),
                serde_json::to_vec_pretty(&transactions).unwrap(),
            );
            let key = key();

            let started = start(&key, &zip_of(&files));

            // The manifest is a local copy's: the record is refused by the import, which undoes
            // the start.
            assert_eq!(FORTUNA_STATUS_ACCEPTED, started.status, "{}", started.body);
            let data = body_of(&started)["data"].clone();
            let token = data["token"].as_str().unwrap();
            let job = data["jobId"].as_str().unwrap();
            let gone = poll_until(token, job, |response| {
                response.status == FORTUNA_STATUS_NOT_FOUND
            });
            assert_eq!(FORTUNA_STATUS_NOT_FOUND, gone.status, "{}", gone.body);
            assert_core_is_empty(&path);
            assert_refused(
                &open(&key),
                FORTUNA_STATUS_CONFLICT,
                "not-a-replica",
                "This core does not hold a local copy.",
            );
            let copy = start_copy_of(&archive_with_cursor("c-2", 5));
            assert_eq!("c-2", body_of(&state(&copy.token))["data"]["cursor"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_start_interrupted_when_the_core_is_initialized_again_then_core_is_as_before() {
            let _guard = test_guard();
            stop();
            // The start's job is pending until its worker begins, then running.
            for (status, progress) in [(1, 0), (2, 50)] {
                let path = temp_database();
                assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
                let user = Uuid::new_v4().to_string();
                let job = Uuid::new_v4().to_string();
                let connection = Connection::open(&path).unwrap();
                connection
                    .execute_batch(&format!(
                        "INSERT INTO native_user_profile(public_id, display_name, created_at, updated_at)
                         VALUES ('{user}', 'Fortuna', 't', 't');
                         INSERT INTO native_replica(singleton, user_id, server_address, subject,
                             cursor, device_key_hash, import_job_id, ready, started_at)
                         VALUES (1, '{user}', '{SERVER}', '{SUBJECT}', NULL, zeroblob(32), '{job}',
                             0, 't');
                         INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                             request_json, created_at, updated_at)
                         VALUES ('{job}', '{user}', '/api/me/data-import', {status}, {progress},
                             '{{\"mode\":\"replica\"}}', 't', 't');
                         INSERT INTO native_audit_subject(user_id, subject_reference)
                         VALUES ('{user}', '{}');",
                        Uuid::new_v4()
                    ))
                    .unwrap();
                // What a write that raced the start's end could have left beside it.
                for sql in REPLICA_WORK_ROWS {
                    connection.execute(sql, []).unwrap();
                }
                drop(connection);
                stop();

                assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);

                assert_core_is_empty(&path);
                assert_refused(
                    &open(&key()),
                    FORTUNA_STATUS_CONFLICT,
                    "not-a-replica",
                    "This core does not hold a local copy.",
                );
                stop();
                let _ = std::fs::remove_file(path);
            }
        }

        #[test]
        fn given_start_in_progress_when_started_again_then_409_core_not_empty() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            let user = Uuid::new_v4().to_string();
            let connection = Connection::open(&path).unwrap();
            connection
                .execute_batch(&format!(
                    "INSERT INTO native_user_profile(public_id, display_name, created_at, updated_at)
                     VALUES ('{user}', 'Fortuna', 't', 't');
                     INSERT INTO native_replica(singleton, user_id, server_address, subject,
                         cursor, device_key_hash, import_job_id, ready, started_at)
                     VALUES (1, '{user}', '{SERVER}', '{SUBJECT}', NULL, zeroblob(32), '{}',
                         0, 't');",
                    Uuid::new_v4()
                ))
                .unwrap();
            drop(connection);

            let refused = start(&key(), &archive_with_cursor("c-1", 77));

            assert_refused(
                &refused,
                FORTUNA_STATUS_CONFLICT,
                "core-not-empty",
                CORE_NOT_EMPTY_MESSAGE,
            );
            assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_user_profile"));
            assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_operation_job"));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_start_when_its_token_polls_then_it_is_accepted() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);

            let started = start(&key(), &archive_with_cursor("c-1", 77));

            assert_eq!(FORTUNA_STATUS_ACCEPTED, started.status, "{}", started.body);
            let data = body_of(&started)["data"].clone();
            let polled = poll(
                data["token"].as_str().unwrap(),
                data["jobId"].as_str().unwrap(),
            );
            assert_eq!(FORTUNA_STATUS_OK, polled.status, "{}", polled.body);
            assert_eq!("replica", body_of(&polled)["data"]["mode"]);
            assert_eq!(data["jobId"], body_of(&polled)["data"]["jobId"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_bad_start_body_when_started_then_400_listing_each_field() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            let short_key = STANDARD.encode([7_u8; 31]);

            let refused = call(
                fortuna_replica_start,
                &serde_json::json!({"body": {
                    "serverAddress": SERVER,
                    "subject": "  ",
                    "deviceKey": short_key,
                    "archive": {"content": "not base64!"}
                }})
                .to_string(),
            );

            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, refused.status,
                "{}",
                refused.body
            );
            assert_eq!(
                serde_json::json!([
                    "The subject is required and must be at most 200 characters.",
                    "The device key must be base64 of 32 bytes.",
                    "The archive is not valid base64."
                ]),
                body_of(&refused)["errors"]
            );
            let missing = call(
                fortuna_replica_start,
                &serde_json::json!({"body": {}}).to_string(),
            );
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, missing.status,
                "{}",
                missing.body
            );
            assert_eq!(
                serde_json::json!([
                    "The server address is required and must be at most 2000 characters.",
                    "The subject is required and must be at most 200 characters.",
                    "The device key must be base64 of 32 bytes.",
                    "An archive file is required."
                ]),
                body_of(&missing)["errors"]
            );
            assert_core_is_empty(&path);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_archive_over_the_limit_when_started_then_413() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            let content = archive_with_cursor("c-1", 77);
            archive_import::set_import_archive_limit_for_test(content.len() - 1);

            let refused = start(&key(), &content);

            archive_import::set_import_archive_limit_for_test(archive_import::IMPORT_ARCHIVE_LIMIT);
            assert_eq!(
                FORTUNA_STATUS_PAYLOAD_TOO_LARGE, refused.status,
                "{}",
                refused.body
            );
            assert_eq!(
                serde_json::json!([format!(
                    "The archive exceeds the configured size limit of {} bytes.",
                    content.len() - 1
                )]),
                body_of(&refused)["errors"]
            );
            assert_core_is_empty(&path);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_opened_with_its_key_then_token_reads_records() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);

            let opened = open(&copy.key);

            assert_eq!(FORTUNA_STATUS_OK, opened.status, "{}", opened.body);
            let data = body_of(&opened)["data"].clone();
            assert!(data["expiresAt"].is_string(), "{data}");
            let token = data["token"].as_str().unwrap();
            assert_ne!(copy.token, token);
            let account = call(
                fortuna_api_accounts_get_by_id,
                &routed(token, "00000005-0000-4000-8000-000000000001"),
            );
            assert_eq!(FORTUNA_STATUS_OK, account.status, "{}", account.body);
            assert_eq!("Checking", body_of(&account)["data"]["name"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_opened_with_another_key_then_401() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            start_copy(&path);

            let refused = open(&key());

            assert_eq!(
                FORTUNA_STATUS_UNAUTHORIZED, refused.status,
                "{}",
                refused.body
            );
            assert_eq!(
                serde_json::json!(["The device key is invalid."]),
                body_of(&refused)["errors"]
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_bad_device_key_when_opened_then_400() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);

            for bad in [
                Value::from("not base64!"),
                Value::from(STANDARD.encode([1_u8; 33])),
                Value::Null,
            ] {
                let refused = call(
                    fortuna_replica_open,
                    &serde_json::json!({"body": {"deviceKey": bad}}).to_string(),
                );
                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{}",
                    refused.body
                );
                assert_eq!(
                    serde_json::json!(["The device key must be base64 of 32 bytes."]),
                    body_of(&refused)["errors"]
                );
            }
            assert_eq!(FORTUNA_STATUS_OK, open(&copy.key).status);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_core_without_copy_when_opened_then_409_not_a_replica() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);

            let refused = open(&key());

            assert_refused(
                &refused,
                FORTUNA_STATUS_CONFLICT,
                "not-a-replica",
                "This core does not hold a local copy.",
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_uninitialized_core_when_started_or_opened_then_503() {
            let _guard = test_guard();
            stop();

            assert_eq!(FORTUNA_STATUS_NOT_INITIALIZED, start(&key(), b"zip").status);
            assert_eq!(FORTUNA_STATUS_NOT_INITIALIZED, open(&key()).status);
        }

        #[test]
        fn given_restarted_core_when_opened_with_its_key_then_a_new_token_works() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            stop();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
            assert_eq!(FORTUNA_STATUS_UNAUTHORIZED, state(&copy.token).status);

            let opened = open(&copy.key);

            assert_eq!(FORTUNA_STATUS_OK, opened.status, "{}", opened.body);
            let token = body_of(&opened)["data"]["token"]
                .as_str()
                .unwrap()
                .to_owned();
            let summary = state(&token);
            assert_eq!(FORTUNA_STATUS_OK, summary.status, "{}", summary.body);
            assert_eq!("c-1", body_of(&summary)["data"]["cursor"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[cfg(single_connection)]
        #[test]
        fn given_single_connection_mode_when_started_then_copy_is_ready_when_first_polled() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);

            let started = start(&key(), &archive_with_cursor("c-1", 77));

            assert_eq!(FORTUNA_STATUS_ACCEPTED, started.status, "{}", started.body);
            let data = body_of(&started)["data"].clone();
            let polled = poll(
                data["token"].as_str().unwrap(),
                data["jobId"].as_str().unwrap(),
            );
            // The job ran inline, on the one connection, before the request returned.
            assert_eq!(3, body_of(&polled)["data"]["status"], "{}", polled.body);
            assert_eq!(
                "c-1",
                body_of(&state(data["token"].as_str().unwrap()))["data"]["cursor"]
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        // The routes only the server answers (Task 3).

        /// Contract §4 expanded over the generated routes, written out: not computed.
        const SERVER_ONLY_ROUTES: [(&str, &str); 15] = [
            ("POST", "/api/imports/excel"),
            ("POST", "/api/imports/pdf"),
            ("GET", "/api/import-jobs"),
            ("GET", "/api/import-jobs/{id}"),
            ("GET", "/api/import-jobs/{id}/records"),
            ("POST", "/api/import-jobs/{id}/retry"),
            ("POST", "/api/transactions/{id}/reconcile"),
            ("POST", "/api/exchange-rates"),
            ("POST", "/api/me/data-import"),
            ("POST", "/api/me/erasure"),
            ("POST", "/api/local-accounts"),
            ("GET", "/api/local-accounts/status"),
            ("POST", "/api/local-accounts/authenticate"),
            ("POST", "/api/local-accounts/recover"),
            ("POST", "/api/local-accounts/recovery-codes/regenerate"),
        ];

        const SERVER_ONLY_MESSAGE: &str = "In a local copy this route runs on the server.";
        const WORK_TABLES: [&str; 4] = [
            "native_offline_record",
            "native_operation_job",
            "native_local_account",
            "native_audit_entry",
        ];

        fn counts(path: &Path) -> Vec<i64> {
            WORK_TABLES
                .iter()
                .map(|table| rows(path, &format!("SELECT COUNT(*) FROM {table}")))
                .collect()
        }

        #[test]
        fn given_copy_when_each_server_only_route_is_called_then_409_and_nothing_changes() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            let before = counts(&path);
            let id = Uuid::new_v4().to_string();
            let mut called = std::collections::BTreeSet::new();

            for operation in NATIVE_OPERATIONS.iter().filter(|operation| {
                SERVER_ONLY_ROUTES.contains(&(operation.method, operation.path))
            }) {
                called.insert((operation.method, operation.path));
                let request = serde_json::json!({
                    "token": copy.token,
                    "route": {"id": id, "jobId": id},
                    "body": {
                        "confirmation": "ERASE", "displayName": "Other", "name": "Other",
                        "secret": "correct-horse-battery-staple", "storageMode": 1,
                        "baseCurrencyCode": "USD", "quoteCurrencyCode": "BRL",
                        "rateDate": "2026-01-02", "rate": "5.1", "source": "manual"
                    }
                });
                let (status, body) = dispatch_symbol(operation.symbol, &request.to_string());
                let response = Response { status, body };
                assert_refused(
                    &response,
                    FORTUNA_STATUS_CONFLICT,
                    "replica-server-only",
                    SERVER_ONLY_MESSAGE,
                );
            }

            let expected: std::collections::BTreeSet<(&str, &str)> =
                SERVER_ONLY_ROUTES.into_iter().collect();
            assert_eq!(expected, called);
            assert_eq!(before, counts(&path));
            // The copy stays usable: its owner's token still works.
            assert_eq!(FORTUNA_STATUS_OK, state(&copy.token).status);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_hand_written_authenticate_is_called_then_409_replica_server_only() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            start_copy(&path);
            let before = counts(&path);

            let refused = call(
                fortuna_api_local_accounts_authenticate,
                r#"{"name":"Local User","secret":"correct-horse-battery-staple"}"#,
            );

            assert_refused(
                &refused,
                FORTUNA_STATUS_CONFLICT,
                "replica-server-only",
                SERVER_ONLY_MESSAGE,
            );
            assert_eq!(before, counts(&path));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_just_ready_when_the_start_job_is_polled_then_completed_with_counts() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);

            let polled = poll(&copy.token, &copy.job);

            assert_eq!(FORTUNA_STATUS_OK, polled.status, "{}", polled.body);
            let data = body_of(&polled)["data"].clone();
            assert_eq!(3, data["status"], "{}", polled.body);
            assert_eq!("replica", data["mode"], "{}", polled.body);
            assert_eq!(18, data["counts"]["transactions"], "{}", polled.body);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_no_copy_when_a_server_only_route_is_called_then_it_works_as_before() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            let status = call(fortuna_api_local_accounts_status_get, "{}");
            let erased_without_confirmation = call(
                fortuna_api_me_erasure_post,
                &serde_json::json!({"token": token, "body": {}}).to_string(),
            );

            assert_eq!(FORTUNA_STATUS_OK, status.status, "{}", status.body);
            assert_eq!(
                FORTUNA_STATUS_BAD_REQUEST, erased_without_confirmation.status,
                "{}",
                erased_without_confirmation.body
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_every_route_outside_the_server_only_list_then_server_only_is_false() {
            for operation in NATIVE_OPERATIONS.iter().filter(|operation| {
                !SERVER_ONLY_ROUTES.contains(&(operation.method, operation.path))
            }) {
                assert!(
                    !crate::replica::server_only(operation.method, operation.path),
                    "{} {}",
                    operation.method,
                    operation.path
                );
            }
        }

        // The outbox: every write a copy executes, recorded in the write's own transaction
        // (Task 4).

        /// The reads among the core's non-`GET` routes: never recorded.
        const READS: [(&str, &str); 4] = [
            ("POST", "/api/exchange-rates/convert"),
            ("POST", "/api/exports"),
            ("POST", "/api/reports/table"),
            ("POST", "/api/me/data-export"),
        ];
        /// Records the API's fixture holds (`tests/fixtures/archives/api-v1.zip`).
        const FIXTURE_ACCOUNT: &str = "00000005-0000-4000-8000-000000000001";
        const FIXTURE_TRANSACTION: &str = "00000011-0000-4000-8000-000000000001";
        const FIXTURE_CATEGORY: &str = "00000002-0000-4000-8000-000000000002";
        /// The `syncSequence` [`start_copy`] gives every restored record.
        const START_SEQUENCE: i64 = 77;
        const LIMIT_OUT_OF_RANGE: &str = "Limit must be between 1 and 1000.";

        fn new_account() -> Value {
            serde_json::json!({"name": "Travel", "accountType": 1, "currencyCode": "BRL",
                "openingBalance": 1})
        }

        fn outbox(token: &str, query: Value) -> Response {
            call(
                fortuna_replica_outbox,
                &serde_json::json!({"token": token, "query": query}).to_string(),
            )
        }

        /// The copy's pending entries, oldest first.
        fn entries_of(token: &str) -> Vec<Value> {
            let listed = outbox(token, serde_json::json!({}));
            assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
            body_of(&listed)["data"]["entries"]
                .as_array()
                .unwrap()
                .clone()
        }

        fn write_as(
            function: NativeOperationFunction,
            token: &str,
            route: Value,
            body: Value,
        ) -> Response {
            call(
                function,
                &serde_json::json!({"token": token, "route": route, "body": body}).to_string(),
            )
        }

        fn created_id(response: &Response) -> String {
            assert_eq!(FORTUNA_STATUS_CREATED, response.status, "{}", response.body);
            body_of(response)["data"]["id"].as_str().unwrap().to_owned()
        }

        fn rename_account(token: &str, id: &str) -> Response {
            write_as(
                fortuna_api_accounts_by_id_put,
                token,
                serde_json::json!({"id": id}),
                serde_json::json!({"name": "Renamed", "accountType": 1}),
            )
        }

        fn outbox_rows(path: &Path) -> i64 {
            rows(path, "SELECT COUNT(*) FROM native_replica_outbox")
        }

        #[test]
        fn given_native_operations_then_every_write_but_reads_and_server_only_ones_is_captured() {
            let captured: Vec<(&str, &str)> = NATIVE_OPERATIONS
                .iter()
                .map(|operation| (operation.method, operation.path))
                .filter(|(method, path)| crate::replica::captured(method, path))
                .collect();

            assert_eq!(58, captured.len(), "{captured:?}");
            for (method, path) in &captured {
                assert_ne!("GET", *method, "{path}");
                assert!(!READS.contains(&(method, path)), "{method} {path}");
                assert!(
                    !SERVER_ONLY_ROUTES.contains(&(method, path)),
                    "{method} {path}"
                );
            }
        }

        #[test]
        fn given_copy_when_an_account_is_created_then_one_entry_with_request_and_id_role() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);

            let id = created_id(&write_as(
                fortuna_api_accounts_post,
                &copy.token,
                serde_json::json!({}),
                new_account(),
            ));

            let entries = entries_of(&copy.token);
            assert_eq!(1, entries.len(), "{entries:?}");
            let entry = &entries[0];
            let keys: Vec<&str> = entry
                .as_object()
                .unwrap()
                .keys()
                .map(String::as_str)
                .collect();
            let mut expected = vec![
                "sequence",
                "replayId",
                "method",
                "route",
                "query",
                "body",
                "upload",
                "assignedIds",
                "baseVersions",
                "ifMatch",
                "madeAt",
            ];
            expected.sort_unstable();
            let mut keys = keys;
            keys.sort_unstable();
            assert_eq!(expected, keys);
            assert!(entry["sequence"].as_i64().unwrap() > 0, "{entry}");
            let replay = Uuid::parse_str(entry["replayId"].as_str().unwrap()).unwrap();
            assert_eq!(replay.to_string(), entry["replayId"]);
            assert_eq!("POST", entry["method"]);
            assert_eq!("/api/accounts", entry["route"]);
            assert_eq!(serde_json::json!({}), entry["query"]);
            assert_eq!(new_account(), entry["body"]);
            assert_eq!(Value::Null, entry["upload"]);
            assert_eq!(serde_json::json!({"id": id}), entry["assignedIds"]);
            assert_eq!(serde_json::json!({}), entry["baseVersions"]);
            assert!(
                chrono::DateTime::parse_from_rfc3339(entry["madeAt"].as_str().unwrap()).is_ok(),
                "{entry}"
            );
            assert_eq!(1, body_of(&state(&copy.token))["data"]["pending"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_an_account_is_created_then_if_match_is_null() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);

            created_id(&write_as(
                fortuna_api_accounts_post,
                &copy.token,
                serde_json::json!({}),
                new_account(),
            ));

            let entries = entries_of(&copy.token);
            assert_eq!(Value::Null, entries[0]["ifMatch"], "{entries:?}");
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_a_write_sends_its_body_and_route_at_the_top_level_then_entry_carries_them()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            // The core reads a missing `body` and `route` from the request's top level.
            let mut top_level = new_account();
            top_level["token"] = Value::from(copy.token.clone());
            let created = call(fortuna_api_accounts_post, &top_level.to_string());
            let id = created_id(&created);
            let renamed = call(
                fortuna_api_accounts_by_id_put,
                &serde_json::json!({"token": copy.token, "id": id.to_uppercase(),
                    "name": "Renamed", "accountType": 1})
                .to_string(),
            );
            assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);

            let entries = entries_of(&copy.token);

            assert_eq!(2, entries.len(), "{entries:?}");
            assert_eq!(new_account(), entries[0]["body"]);
            assert_eq!(format!("/api/accounts/{id}"), entries[1]["route"]);
            assert_eq!(
                serde_json::json!({"id": id.to_uppercase(), "name": "Renamed", "accountType": 1}),
                entries[1]["body"]
            );
            assert_eq!(
                serde_json::json!({id.clone(): 0}),
                entries[1]["baseVersions"]
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_a_write_is_refused_then_no_entry() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);

            // An account that is not an object fails inside the store's write; a transaction
            // without its fields is refused before one.
            let refused = [
                write_as(
                    fortuna_api_accounts_post,
                    &copy.token,
                    serde_json::json!({}),
                    serde_json::json!(["Travel"]),
                ),
                write_as(
                    fortuna_api_transactions_post,
                    &copy.token,
                    serde_json::json!({}),
                    serde_json::json!({"financialAccountId": FIXTURE_ACCOUNT}),
                ),
            ];

            for refused in &refused {
                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{}",
                    refused.body
                );
            }
            assert!(entries_of(&copy.token).is_empty());
            assert_eq!(0, outbox_rows(&path));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_reads_exports_and_reports_are_called_then_no_entry() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            let query = serde_json::json!({"recordSet": "Transactions",
                "columns": ["description", "amount", "occurredOn"]});
            let mut export = query.clone();
            export["format"] = Value::from("csv");

            let answers = [
                call(
                    fortuna_api_accounts_get,
                    &serde_json::json!({"token": copy.token}).to_string(),
                ),
                write_as(
                    fortuna_api_reports_table_post,
                    &copy.token,
                    serde_json::json!({}),
                    query,
                ),
                write_as(
                    fortuna_api_exports_post,
                    &copy.token,
                    serde_json::json!({}),
                    export,
                ),
                write_as(
                    fortuna_api_exchange_rates_convert_post,
                    &copy.token,
                    serde_json::json!({}),
                    serde_json::json!({"amounts": [{"amount": "10", "currencyCode": "BRL"}],
                        "displayCurrencyCode": "BRL", "figureDate": "2026-09-09"}),
                ),
            ];

            for answer in &answers {
                assert_eq!(FORTUNA_STATUS_OK, answer.status, "{}", answer.body);
            }
            assert!(entries_of(&copy.token).is_empty());
            assert_eq!(0, outbox_rows(&path));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_a_transaction_is_updated_then_route_names_it_and_base_version_is_its_sync_version()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            Connection::open(&path)
                .unwrap()
                .execute(
                    "UPDATE native_offline_record SET sync_version = 42 WHERE public_id = ?1",
                    [FIXTURE_TRANSACTION],
                )
                .unwrap();

            let updated = write_as(
                fortuna_api_transactions_by_id_put,
                &copy.token,
                serde_json::json!({"id": FIXTURE_TRANSACTION}),
                serde_json::json!({"direction": 1, "amount": "43", "occurredOn": "2026-07-28",
                    "categoryId": FIXTURE_CATEGORY, "description": "Weekly market, edited"}),
            );
            assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);

            let entries = entries_of(&copy.token);
            assert_eq!(1, entries.len(), "{entries:?}");
            let entry = &entries[0];
            assert_eq!("PUT", entry["method"]);
            assert_eq!(
                format!("/api/transactions/{FIXTURE_TRANSACTION}"),
                entry["route"]
            );
            assert_eq!(serde_json::json!({}), entry["assignedIds"]);
            assert_eq!(
                serde_json::json!({FIXTURE_TRANSACTION: 42}),
                entry["baseVersions"]
            );
            assert_eq!(42, entry["ifMatch"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_record_created_in_the_copy_when_updated_before_settling_then_base_version_is_zero()
        {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            let id = created_id(&write_as(
                fortuna_api_accounts_post,
                &copy.token,
                serde_json::json!({}),
                new_account(),
            ));

            let renamed = rename_account(&copy.token, &id);

            assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
            let entries = entries_of(&copy.token);
            assert_eq!(2, entries.len(), "{entries:?}");
            assert_eq!(format!("/api/accounts/{id}"), entries[1]["route"]);
            assert_eq!(
                serde_json::json!({id.clone(): 0}),
                entries[1]["baseVersions"]
            );
            assert_eq!(0, entries[1]["ifMatch"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_record_from_the_start_archive_when_updated_then_base_version_is_the_sync_sequence()
        {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);

            let renamed = rename_account(&copy.token, FIXTURE_ACCOUNT);

            assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
            let entries = entries_of(&copy.token);
            assert_eq!(1, entries.len(), "{entries:?}");
            assert_eq!(
                serde_json::json!({FIXTURE_ACCOUNT: START_SEQUENCE}),
                entries[0]["baseVersions"]
            );
            assert_eq!(START_SEQUENCE, entries[0]["ifMatch"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_a_record_is_hard_deleted_then_entry_keeps_the_base_version_read_before_removal()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            let route = serde_json::json!({"id": FIXTURE_TRANSACTION});
            let deleted = write_as(
                fortuna_api_transactions_by_id_delete,
                &copy.token,
                route.clone(),
                Value::Null,
            );
            assert_eq!(FORTUNA_STATUS_OK, deleted.status, "{}", deleted.body);

            let removed = write_as(
                fortuna_api_transactions_by_id_hard_delete,
                &copy.token,
                route,
                Value::Null,
            );

            assert_eq!(FORTUNA_STATUS_OK, removed.status, "{}", removed.body);
            assert_eq!(
                0,
                rows(
                    &path,
                    &format!(
                        "SELECT COUNT(*) FROM native_offline_record
                         WHERE public_id = '{FIXTURE_TRANSACTION}'"
                    )
                )
            );
            let entries = entries_of(&copy.token);
            assert_eq!(2, entries.len(), "{entries:?}");
            let entry = &entries[1];
            assert_eq!("DELETE", entry["method"]);
            assert_eq!(
                format!("/api/transactions/{FIXTURE_TRANSACTION}/hard"),
                entry["route"]
            );
            assert_eq!(Value::Null, entry["body"]);
            assert_eq!(
                serde_json::json!({FIXTURE_TRANSACTION: START_SEQUENCE}),
                entry["baseVersions"]
            );
            assert_eq!(START_SEQUENCE, entry["ifMatch"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_soft_deleted_and_restored_then_two_entries() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            let route = serde_json::json!({"id": FIXTURE_ACCOUNT});

            let deleted = write_as(
                fortuna_api_accounts_by_id_delete,
                &copy.token,
                route.clone(),
                Value::Null,
            );
            let restored = write_as(
                fortuna_api_accounts_by_id_restore_post,
                &copy.token,
                route,
                Value::Null,
            );

            assert_eq!(FORTUNA_STATUS_OK, deleted.status, "{}", deleted.body);
            assert_eq!(FORTUNA_STATUS_OK, restored.status, "{}", restored.body);
            let entries = entries_of(&copy.token);
            assert_eq!(2, entries.len(), "{entries:?}");
            assert_eq!(
                (
                    "DELETE",
                    format!("/api/accounts/{FIXTURE_ACCOUNT}").as_str()
                ),
                (
                    entries[0]["method"].as_str().unwrap(),
                    entries[0]["route"].as_str().unwrap()
                )
            );
            assert_eq!(
                (
                    "POST",
                    format!("/api/accounts/{FIXTURE_ACCOUNT}/restore").as_str()
                ),
                (
                    entries[1]["method"].as_str().unwrap(),
                    entries[1]["route"].as_str().unwrap()
                )
            );
            for entry in &entries {
                assert_eq!(
                    serde_json::json!({FIXTURE_ACCOUNT: START_SEQUENCE}),
                    entry["baseVersions"]
                );
                assert_eq!(serde_json::json!({}), entry["assignedIds"]);
            }
            // The audit trail is the one a soft delete and a restore always wrote.
            let connection = Connection::open(&path).unwrap();
            let mut statement = connection
                .prepare(
                    "SELECT operation FROM native_audit_entry WHERE entity_id = ?1
                     ORDER BY rowid",
                )
                .unwrap();
            let operations: Vec<String> = statement
                .query_map([FIXTURE_ACCOUNT], |row| row.get(0))
                .unwrap()
                .collect::<rusqlite::Result<_>>()
                .unwrap();
            assert_eq!(vec!["Delete", "Restore"], operations);
            drop(statement);
            drop(connection);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_copy_when_an_attachment_is_uploaded_then_entry_has_upload_and_body_without_content()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            let file = serde_json::json!({"fileName": "receipt.pdf",
                "contentType": "application/pdf",
                "content": STANDARD.encode(b"%PDF-1.4 receipt")});

            let attachment = created_id(&write_as(
                fortuna_api_transactions_by_id_attachments_post,
                &copy.token,
                serde_json::json!({"id": FIXTURE_TRANSACTION}),
                file.clone(),
            ));

            let entries = entries_of(&copy.token);
            assert_eq!(1, entries.len(), "{entries:?}");
            let entry = &entries[0];
            assert_eq!(
                format!("/api/transactions/{FIXTURE_TRANSACTION}/attachments"),
                entry["route"]
            );
            assert_eq!(file, entry["upload"]);
            assert_eq!(Value::Null, entry["body"]);
            assert_eq!(serde_json::json!({"id": attachment}), entry["assignedIds"]);
            // An attachment's route names its transaction, which the upload does not change.
            assert_eq!(serde_json::json!({}), entry["baseVersions"]);
            assert_eq!(Value::Null, entry["ifMatch"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_card_transaction_update_moving_it_to_a_new_cycle_then_one_entry_assigns_the_new_statement()
         {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            let card = create_card(&copy.token, "BRL");
            let purchase = charge(&copy.token, &card, FIXTURE_CATEGORY, 1, "100", "2026-03-01");
            let first_statement = transaction_of(&copy.token, &purchase)["statementId"].clone();

            // The statement plan opens the next cycle's statement in the update's transaction.
            let moved = write_as(
                fortuna_api_transactions_by_id_put,
                &copy.token,
                serde_json::json!({"id": purchase}),
                serde_json::json!({"direction": 1, "amount": "100", "occurredOn": "2026-03-20",
                    "categoryId": FIXTURE_CATEGORY}),
            );

            assert_eq!(FORTUNA_STATUS_OK, moved.status, "{}", moved.body);
            let next_statement = transaction_of(&copy.token, &purchase)["statementId"]
                .as_str()
                .unwrap()
                .to_owned();
            assert_ne!(first_statement, next_statement);
            let entries = entries_of(&copy.token);
            assert_eq!(3, entries.len(), "{entries:?}");
            let entry = &entries[2];
            assert_eq!("PUT", entry["method"]);
            assert_eq!(format!("/api/transactions/{purchase}"), entry["route"]);
            assert_eq!(
                serde_json::json!({purchase.clone(): 0}),
                entry["baseVersions"]
            );
            // The statement the plan opened plays its cycle's role; the PUT creates no `id`.
            assert_eq!(
                serde_json::json!({format!("statement:{card}:2026-04-05"): next_statement}),
                entry["assignedIds"]
            );
            let touched: Vec<String> = serde_json::from_str(
                &Connection::open(&path)
                    .unwrap()
                    .query_row(
                        "SELECT touched_json FROM native_replica_outbox WHERE sequence = ?1",
                        [entry["sequence"].as_i64().unwrap()],
                        |row| row.get::<_, String>(0),
                    )
                    .unwrap(),
            )
            .unwrap();
            assert!(touched.contains(&purchase), "{touched:?}");
            assert!(touched.contains(&next_statement), "{touched:?}");
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_card_transaction_update_whose_update_fails_then_no_statement_and_no_entry() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            let card = create_card(&copy.token, "BRL");
            let purchase = charge(&copy.token, &card, FIXTURE_CATEGORY, 1, "100", "2026-03-01");
            let statements =
                "SELECT COUNT(*) FROM native_offline_record WHERE resource = 'statements'";
            let statements_before = rows(&path, statements);
            let entries_before = entries_of(&copy.token);
            // The store refuses to rewrite the purchase, after the plan opened the next cycle.
            Connection::open(&path)
                .unwrap()
                .execute_batch(&format!(
                    "CREATE TRIGGER refuse_purchase_update BEFORE UPDATE ON native_offline_record
                     WHEN OLD.public_id = '{purchase}'
                     BEGIN SELECT RAISE(ABORT, 'refused'); END;"
                ))
                .unwrap();

            let moved = write_as(
                fortuna_api_transactions_by_id_put,
                &copy.token,
                serde_json::json!({"id": purchase}),
                serde_json::json!({"direction": 1, "amount": "100", "occurredOn": "2026-03-20",
                    "categoryId": FIXTURE_CATEGORY}),
            );

            assert_eq!(FORTUNA_STATUS_BAD_REQUEST, moved.status, "{}", moved.body);
            assert_eq!(statements_before, rows(&path, statements));
            assert_eq!(entries_before, entries_of(&copy.token));
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_no_copy_when_writes_run_then_outbox_stays_empty() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let token = create_local_user(&path);

            let id = created_id(&write_as(
                fortuna_api_accounts_post,
                &token,
                serde_json::json!({}),
                new_account(),
            ));
            let renamed = rename_account(&token, &id);
            let deleted = write_as(
                fortuna_api_accounts_by_id_delete,
                &token,
                serde_json::json!({"id": id}),
                Value::Null,
            );

            assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
            assert_eq!(FORTUNA_STATUS_OK, deleted.status, "{}", deleted.body);
            assert_eq!(0, outbox_rows(&path));
            assert_refused(
                &outbox(&token, serde_json::json!({})),
                FORTUNA_STATUS_CONFLICT,
                "not-a-replica",
                "This core does not hold a local copy.",
            );
            stop();
            let _ = std::fs::remove_file(path);
        }

        #[test]
        fn given_outbox_limit_out_of_range_then_400() {
            let _guard = test_guard();
            stop();
            let path = temp_database();
            let copy = start_copy(&path);
            for _ in 0..2 {
                created_id(&write_as(
                    fortuna_api_accounts_post,
                    &copy.token,
                    serde_json::json!({}),
                    new_account(),
                ));
            }

            for limit in [
                Value::from(0),
                Value::from(1001),
                Value::from(-1),
                Value::from(1.5),
                Value::from("many"),
            ] {
                let refused = outbox(&copy.token, serde_json::json!({"limit": limit}));
                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{limit}: {}",
                    refused.body
                );
                assert_eq!(
                    serde_json::json!([LIMIT_OUT_OF_RANGE]),
                    body_of(&refused)["errors"]
                );
            }
            let first = outbox(&copy.token, serde_json::json!({"limit": 1}));
            assert_eq!(FORTUNA_STATUS_OK, first.status, "{}", first.body);
            let first = body_of(&first)["data"]["entries"].clone();
            let all = entries_of(&copy.token);
            assert_eq!(serde_json::json!([all[0].clone()]), first);
            assert_eq!(2, all.len());
            assert!(all[0]["sequence"].as_i64() < all[1]["sequence"].as_i64());
            let widest = outbox(&copy.token, serde_json::json!({"limit": "1000"}));
            assert_eq!(FORTUNA_STATUS_OK, widest.status, "{}", widest.body);
            assert_eq!(Value::Array(all), body_of(&widest)["data"]["entries"]);
            stop();
            let _ = std::fs::remove_file(path);
        }

        /// An account with nothing in it, as an instance with local copies archives it: the
        /// fixture's profile, every other part empty, and the sync fields (F5: the cases
        /// assume a fresh account).
        fn empty_archive_with_cursor(cursor: &str, sequence: i64) -> Vec<u8> {
            let mut files = entries(&fixture());
            let mut manifest = json_of(&files, "manifest.json");
            manifest["syncCursor"] = Value::from(cursor);
            manifest["syncSequence"] = Value::from(sequence);
            for part in manifest["parts"].as_array_mut().unwrap() {
                if part["name"] == "profile" {
                    continue;
                }
                part["count"] = Value::from(0);
                let path = part["path"].as_str().unwrap().to_owned();
                let mut document = json_of(&files, &path);
                document["records"] = serde_json::json!([]);
                files.insert(path, serde_json::to_vec_pretty(&document).unwrap());
            }
            manifest["attachments"] = serde_json::json!([]);
            files.retain(|name, _| !name.starts_with("attachments/"));
            files.insert(
                "manifest.json".to_owned(),
                serde_json::to_vec_pretty(&manifest).unwrap(),
            );
            zip_of(&files)
        }

        // Assigned ids by role, pinned by the fixture the server's tests pass too (Task 5).

        mod roles {
            use super::*;
            use std::collections::{BTreeMap, BTreeSet};

            use regex::Regex;
            use serde_json::json;

            /// The core's copy of the shared fixture, and the server's (contract §2).
            const FIXTURE: &str = "tests/fixtures/sync-roles.json";
            const SERVER_FIXTURE: &str = "../../tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Sync/Fixtures/sync-roles.json";

            fn read(relative: &str) -> Vec<u8> {
                std::fs::read(Path::new(env!("CARGO_MANIFEST_DIR")).join(relative))
                    .unwrap_or_else(|error| panic!("{relative}: {error}"))
            }

            fn cases() -> Vec<Value> {
                let fixture: Value = serde_json::from_slice(&read(FIXTURE)).unwrap();
                assert_eq!(1, fixture["schemaVersion"]);
                fixture["cases"].as_array().unwrap().clone()
            }

            /// One case on a fresh copy: the answers of its `given` steps, by their `as`.
            struct CaseRun {
                token: String,
                answers: BTreeMap<String, Value>,
                placeholder: Regex,
            }

            impl CaseRun {
                fn new(token: String) -> Self {
                    Self {
                        token,
                        answers: BTreeMap::new(),
                        // The server's placeholder (`SyncRolesFixtureTests.Placeholder`).
                        placeholder: Regex::new(r"\{[A-Za-z][A-Za-z0-9]*(\.[A-Za-z0-9]+)*\}")
                            .unwrap(),
                    }
                }

                /// `text` with each `{name}` replaced by the `data.id` of the step kept as
                /// `name`, and each `{name.a.b}` by that path of its answer; a placeholder no
                /// step answered stays as it is.
                fn substitute(&self, text: &str) -> String {
                    self.placeholder
                        .replace_all(text, |found: &regex::Captures<'_>| {
                            let whole = &found[0];
                            let parts: Vec<&str> = whole[1..whole.len() - 1].split('.').collect();
                            let Some(answer) = self.answers.get(parts[0]) else {
                                return whole.to_owned();
                            };
                            let path = if parts.len() == 1 {
                                vec!["data", "id"]
                            } else {
                                parts[1..].to_vec()
                            };
                            let value = path.iter().fold(answer, |value, part| &value[*part]);
                            value
                                .as_str()
                                .unwrap_or_else(|| panic!("{whole}: {value}"))
                                .to_owned()
                        })
                        .into_owned()
                }

                fn substitute_value(&self, value: &Value) -> Value {
                    match value {
                        Value::String(text) => Value::String(self.substitute(text)),
                        Value::Array(items) => Value::Array(
                            items
                                .iter()
                                .map(|item| self.substitute_value(item))
                                .collect(),
                        ),
                        Value::Object(members) => Value::Object(
                            members
                                .iter()
                                .map(|(name, member)| (name.clone(), self.substitute_value(member)))
                                .collect(),
                        ),
                        other => other.clone(),
                    }
                }

                /// The route values: `path`'s placeholders matched against the substituted
                /// `route`'s segments.
                fn route_values(&self, step: &Value) -> Value {
                    let path = step["path"].as_str().unwrap();
                    let route = self.substitute(step["route"].as_str().unwrap());
                    let (templates, values): (Vec<&str>, Vec<&str>) =
                        (path.split('/').collect(), route.split('/').collect());
                    assert_eq!(templates.len(), values.len(), "{path} against {route}");
                    let mut matched = serde_json::Map::new();
                    for (template, value) in templates.iter().zip(&values) {
                        match template
                            .strip_prefix('{')
                            .and_then(|name| name.strip_suffix('}'))
                        {
                            Some(name) => {
                                matched.insert(name.to_owned(), Value::from(*value));
                            }
                            None => assert_eq!(template, value, "{path} against {route}"),
                        }
                    }
                    Value::Object(matched)
                }

                /// Sends `step` through the export of its `(method, path)`.
                fn send(&self, step: &Value) -> Response {
                    let (method, path) = (
                        step["method"].as_str().unwrap(),
                        step["path"].as_str().unwrap(),
                    );
                    let operation = NATIVE_OPERATIONS
                        .iter()
                        .find(|operation| operation.method == method && operation.path == path)
                        .unwrap_or_else(|| panic!("no export for {method} {path}"));
                    let request = serde_json::json!({
                        "token": self.token,
                        "route": self.route_values(step),
                        "body": self.substitute_value(&step["body"]),
                    });
                    let (status, body) = dispatch_symbol(operation.symbol, &request.to_string());
                    Response { status, body }
                }

                fn strings(&self, list: &Value) -> BTreeSet<String> {
                    list.as_array()
                        .unwrap()
                        .iter()
                        .map(|role| self.substitute(role.as_str().unwrap()))
                        .collect()
                }
            }

            fn succeeded(response: &Response) -> bool {
                (200..300).contains(&response.status)
            }

            /// The resource a record created under `role` by a request to `path` belongs to,
            /// and the body fields that say which record of it the role names.
            fn expected_record(role: &str, path: &str) -> (String, Vec<(&'static str, Value)>) {
                let parts: Vec<&str> = role.split(':').collect();
                let resource = |name: &str| name.to_owned();
                match parts.as_slice() {
                    ["id"] => {
                        let collection = match path {
                            "/api/investments/{id}/movements" => "investment-movements",
                            "/api/investments/{id}/valuations" => "investment-valuations",
                            "/api/transactions/{id}/attachments" => "attachments",
                            _ => path.split('/').nth(2).unwrap(),
                        };
                        (resource(collection), vec![])
                    }
                    ["outbound"] => (resource("transactions"), vec![("direction", json!(1))]),
                    ["inbound"] => (resource("transactions"), vec![("direction", json!(2))]),
                    ["transfer"] => (resource("transfers"), vec![]),
                    ["charge", number] => (
                        resource("transactions"),
                        vec![("installmentNumber", json!(number.parse::<i64>().unwrap()))],
                    ),
                    ["statement", card, closing] => (
                        resource("statements"),
                        vec![
                            ("creditCardId", json!(card)),
                            ("closingDate", json!(closing)),
                        ],
                    ),
                    ["occurrence", rule, date] => (
                        resource("transactions"),
                        vec![
                            ("recurringTransactionId", json!(rule)),
                            ("occurredOn", json!(date)),
                        ],
                    ),
                    ["counterparty", _] => (resource("counterparties"), vec![]),
                    ["tag", _] => (resource("tags"), vec![]),
                    ["category", _] => (resource("categories"), vec![]),
                    _ => panic!("unknown role {role}"),
                }
            }

            /// Runs `case` in the copy whose database is `path`: its `given` steps, then its
            /// request, whose entry must assign exactly `roles` + `deviceOnly`, each to a
            /// stored record.
            fn run_case(path: &Path, token: String, case: &Value) -> Result<(), String> {
                let mut run = CaseRun::new(token);
                for step in case["given"].as_array().unwrap() {
                    let answer = run.send(step);
                    if !succeeded(&answer) {
                        return Err(format!("given {step}: {} {}", answer.status, answer.body));
                    }
                    if let Some(name) = step["as"].as_str() {
                        run.answers.insert(name.to_owned(), body_of(&answer));
                    }
                }
                let before = entries_of(&run.token).len();
                let answer = run.send(&case["request"]);
                if !succeeded(&answer) {
                    return Err(format!("request: {} {}", answer.status, answer.body));
                }
                let entries = entries_of(&run.token);
                if entries.len() != before + 1 {
                    return Err(format!(
                        "{} new entries: {entries:?}",
                        entries.len() - before
                    ));
                }
                let assigned = entries[before]["assignedIds"].as_object().unwrap().clone();
                let roles: BTreeSet<String> = assigned.keys().cloned().collect();
                let mut expected = run.strings(&case["roles"]);
                expected.extend(run.strings(&case["deviceOnly"]));
                if roles != expected {
                    return Err(format!("assigned {roles:?}, expected {expected:?}"));
                }
                let route_path = case["request"]["path"].as_str().unwrap();
                let connection = Connection::open(path).unwrap();
                for (role, id) in &assigned {
                    let stored: Vec<(String, String)> = {
                        let mut statement = connection
                            .prepare(
                                "SELECT resource, body_json FROM native_offline_record
                                 WHERE public_id = ?1",
                            )
                            .unwrap();
                        statement
                            .query_map([id.as_str().unwrap()], |row| Ok((row.get(0)?, row.get(1)?)))
                            .unwrap()
                            .collect::<rusqlite::Result<_>>()
                            .unwrap()
                    };
                    let [(resource, body)] = stored.as_slice() else {
                        return Err(format!("{role}: {id} is not a stored record"));
                    };
                    let (expected, fields) = expected_record(role, route_path);
                    if *resource != expected {
                        return Err(format!(
                            "{role}: {id} is a record of {resource}, not {expected}"
                        ));
                    }
                    let body: Value = serde_json::from_str(body).unwrap();
                    for (field, value) in fields {
                        if body[field] != value {
                            return Err(format!(
                                "{role}: {id} has {field} {}, not {value}",
                                body[field]
                            ));
                        }
                    }
                }
                Ok(())
            }

            #[test]
            fn given_each_fixture_case_when_run_in_a_copy_then_assigned_roles_match() {
                let _guard = test_guard();
                let mut failures = Vec::new();
                let mut run = 0;
                for case in cases() {
                    let request = &case["request"];
                    let (method, route_path) = (
                        request["method"].as_str().unwrap(),
                        request["path"].as_str().unwrap(),
                    );
                    if crate::replica::server_only(method, route_path) {
                        continue;
                    }
                    stop();
                    let path = temp_database();
                    assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
                    let copy = start_copy_of(&empty_archive_with_cursor("c-1", START_SEQUENCE));
                    if let Err(failure) = run_case(&path, copy.token, &case) {
                        failures.push(format!("{}: {failure}", case["name"]));
                    }
                    run += 1;
                    stop();
                    let _ = std::fs::remove_file(path);
                }
                assert!(run > 0);
                assert!(failures.is_empty(), "{}", failures.join("\n"));
            }

            #[test]
            fn given_server_and_core_roles_fixtures_when_compared_then_identical() {
                assert!(
                    read(SERVER_FIXTURE) == read(FIXTURE),
                    "{FIXTURE} differs from the server's {SERVER_FIXTURE}"
                );
            }

            #[test]
            fn given_every_captured_route_then_the_fixture_has_a_case_for_it() {
                let requested: BTreeSet<(String, String)> = cases()
                    .iter()
                    .map(|case| {
                        let request = &case["request"];
                        (
                            request["method"].as_str().unwrap().to_owned(),
                            request["path"].as_str().unwrap().to_owned(),
                        )
                    })
                    .collect();
                let missing: Vec<(&str, &str)> = NATIVE_OPERATIONS
                    .iter()
                    .filter(|operation| crate::replica::captured(operation.method, operation.path))
                    .map(|operation| (operation.method, operation.path))
                    .filter(|(method, path)| {
                        !requested.contains(&((*method).to_owned(), (*path).to_owned()))
                    })
                    .collect();
                assert!(missing.is_empty(), "no case for {missing:?}");
            }
        }

        // The server's changes and records, applied verbatim (Task 6).

        mod feed {
            use super::*;

            use serde_json::json;

            use crate::archive_import::{self, ReadLimits, ReadMode};

            /// Records the API's fixture holds (`tests/fixtures/archives/api-v1.zip`).
            const ACCOUNT: &str = "00000005-0000-4000-8000-000000000001";
            const TRANSACTION: &str = "00000011-0000-4000-8000-000000000001";
            const TAG: &str = "00000003-0000-4000-8000-000000000001";
            const OTHER_TAG: &str = "00000003-0000-4000-8000-000000000002";
            const CARD: &str = "00000006-0000-4000-8000-000000000001";
            const STATEMENT: &str = "00000007-0000-4000-8000-000000000001";
            const CHARGE: &str = "00000011-0000-4000-8000-000000000010";
            const LATER_CHARGE: &str = "00000011-0000-4000-8000-000000000011";
            const TRANSFER: &str = "00000012-0000-4000-8000-000000000001";
            const OUTBOUND: &str = "00000011-0000-4000-8000-000000000007";
            const INBOUND: &str = "00000011-0000-4000-8000-000000000008";
            const ATTACHMENT: &str = "00000019-0000-4000-8000-000000000001";
            const OUTBOX_NOT_EMPTY_MESSAGE: &str =
                "The changes waiting to be sent must reach the server first.";
            const NOT_A_REPLICA_MESSAGE: &str = "This core does not hold a local copy.";

            /// The record `id` of the fixture's `part`, in the archive's format.
            fn record_of(part: &str, id: &str) -> Value {
                json_of(&entries(&fixture()), &format!("data/{part}.json"))["records"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .find(|record| record["publicId"] == id)
                    .unwrap_or_else(|| panic!("{part} has no {id}"))
                    .clone()
            }

            /// A change upserting `record` of `part`; the feed's version is its sequence.
            fn upsert(part: &str, record: Value, version: i64) -> Value {
                json!({"sequence": version, "resource": part, "id": record["publicId"].clone(),
                    "kind": "upsert", "version": version, "record": record})
            }

            /// A change purging the record `id` of `part`.
            fn purge(part: &str, id: &str, version: i64) -> Value {
                json!({"sequence": version, "resource": part, "id": id, "kind": "purge",
                    "version": version, "record": null})
            }

            fn page(changes: Vec<Value>, cursor: &str, has_more: bool) -> Value {
                json!({"changes": changes, "rates": [], "cursor": cursor, "hasMore": has_more})
            }

            fn apply(token: &str, page: Value) -> Response {
                call(
                    fortuna_replica_changes,
                    &json!({"token": token, "body": page}).to_string(),
                )
            }

            fn apply_records(token: &str, records: Vec<Value>) -> Response {
                call(
                    fortuna_replica_records,
                    &json!({"token": token, "body": {"records": records}}).to_string(),
                )
            }

            fn assert_applied(response: &Response) {
                assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
                let body = body_of(response);
                assert_eq!(Value::Null, body["data"], "{}", response.body);
                assert_eq!(true, body["success"]);
            }

            /// A stored row, every column but the owner's.
            #[derive(Debug, Clone, PartialEq)]
            struct Row {
                rowid: i64,
                resource: String,
                body: Value,
                deleted: bool,
                created_at: String,
                updated_at: String,
                extra: Option<Value>,
                version: Option<i64>,
            }

            fn rows_where(path: &Path, filter: &str, id: Option<&str>) -> Vec<Row> {
                let connection = Connection::open(path).unwrap();
                let mut statement = connection
                    .prepare(&format!(
                        "SELECT rowid, resource, body_json, is_deleted, created_at, updated_at,
                                archive_extra_json, sync_version
                         FROM native_offline_record WHERE {filter} ORDER BY rowid"
                    ))
                    .unwrap();
                let read = |row: &rusqlite::Row<'_>| {
                    Ok(Row {
                        rowid: row.get(0)?,
                        resource: row.get(1)?,
                        body: serde_json::from_str(&row.get::<_, String>(2)?).unwrap(),
                        deleted: row.get(3)?,
                        created_at: row.get(4)?,
                        updated_at: row.get(5)?,
                        extra: row
                            .get::<_, Option<String>>(6)?
                            .map(|extra| serde_json::from_str(&extra).unwrap()),
                        version: row.get(7)?,
                    })
                };
                match id {
                    Some(id) => statement.query_map([id], read),
                    None => statement.query_map([], read),
                }
                .unwrap()
                .collect::<rusqlite::Result<_>>()
                .unwrap()
            }

            /// The stored row of `id`, if any.
            fn row(path: &Path, id: &str) -> Option<Row> {
                rows_where(path, "public_id = ?1", Some(id)).pop()
            }

            fn all_rows(path: &Path) -> Vec<Row> {
                rows_where(path, "1 = 1", None)
            }

            /// Starts a copy of an account with nothing in it (cursor `c-1`, sequence 77).
            fn start_empty_copy(path: &Path) -> LocalCopy {
                assert_eq!(FORTUNA_STATUS_OK, initialize(path, true).status);
                start_copy_of(&empty_archive_with_cursor("c-1", 77))
            }

            fn cursor_of(token: &str) -> Value {
                let summary = state(token);
                assert_eq!(FORTUNA_STATUS_OK, summary.status, "{}", summary.body);
                body_of(&summary)["data"]["cursor"].clone()
            }

            /// Records a pending write: the fixture transaction's description edited.
            fn edit_transaction(token: &str) {
                let updated = call(
                    fortuna_api_transactions_by_id_put,
                    &json!({"token": token, "route": {"id": TRANSACTION},
                        "body": {"direction": 1, "amount": "43", "occurredOn": "2026-07-28",
                            "categoryId": "00000002-0000-4000-8000-000000000002",
                            "description": "Weekly market, edited"}})
                    .to_string(),
                );
                assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
            }

            /// The fixture as a local copy's archive, its record `id` of `part` changed by
            /// `change`.
            fn fixture_changed(part: &str, id: &str, change: impl FnOnce(&mut Value)) -> Vec<u8> {
                let mut files = entries(&archive_with_cursor("c-1", 77));
                let name = format!("data/{part}.json");
                let mut document = json_of(&files, &name);
                change(
                    document["records"]
                        .as_array_mut()
                        .unwrap()
                        .iter_mut()
                        .find(|record| record["publicId"] == id)
                        .unwrap(),
                );
                files.insert(name, serde_json::to_vec_pretty(&document).unwrap());
                zip_of(&files)
            }

            /// The body, extra, deleted state and times the archive import derives for `id`
            /// from the archive `content`.
            fn archive_import_in(
                content: &[u8],
                id: &str,
            ) -> (Value, Option<Value>, bool, String, String) {
                let plan =
                    archive_import::read(content, &ReadLimits::DEFAULT, ReadMode::Replica).unwrap();
                let record = plan
                    .records
                    .iter()
                    .find(|record| record.body["id"] == id)
                    .unwrap_or_else(|| panic!("the plan has no {id}"));
                let body = &record.body;
                (
                    serde_json::from_str(&record.stored_body().unwrap()).unwrap(),
                    record.extra.clone(),
                    body["isDeleted"].as_bool().unwrap(),
                    body["createdAt"].as_str().unwrap().to_owned(),
                    body["updatedAt"].as_str().unwrap().to_owned(),
                )
            }

            fn assert_as_the_archive_import(path: &Path, ids: &[&str]) {
                assert_as_the_import_of(&archive_with_cursor("c-1", 77), path, ids);
            }

            fn assert_as_the_import_of(content: &[u8], path: &Path, ids: &[&str]) {
                for id in ids {
                    let stored = row(path, id).unwrap_or_else(|| panic!("{id} is not stored"));
                    assert_eq!(
                        archive_import_in(content, id),
                        (
                            stored.body,
                            stored.extra,
                            stored.deleted,
                            stored.created_at,
                            stored.updated_at
                        ),
                        "{id}"
                    );
                }
            }

            #[test]
            fn given_copy_when_a_page_upserts_a_changed_transaction_then_body_version_and_cursor_are_stored()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let before = row(&path, TRANSACTION).unwrap();
                let audited = rows(&path, "SELECT COUNT(*) FROM native_audit_entry");
                let mut changed = record_of("transactions", TRANSACTION);
                changed["description"] = json!("Weekly market, on the server");
                changed["amount"] = json!("44.5");
                changed["updatedAt"] = json!("2026-12-01T10:00:00+00:00");

                let applied = apply(
                    &copy.token,
                    page(vec![upsert("transactions", changed, 90)], "c-2", false),
                );

                assert_applied(&applied);
                let after = row(&path, TRANSACTION).unwrap();
                assert_eq!("Weekly market, on the server", after.body["description"]);
                assert_eq!(json!(44.5), after.body["amount"]);
                assert_eq!("2026-12-01T10:00:00+00:00", after.updated_at);
                assert_eq!("2026-12-01T10:00:00+00:00", after.body["updatedAt"]);
                assert_eq!(Some(90), after.version);
                // Re-inserted in its place: the listing order is the copy's own.
                assert_eq!(before.rowid, after.rowid);
                assert_eq!(json!("c-2"), cursor_of(&copy.token));
                // Nothing a feed writes is a write of the owner's.
                assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_replica_outbox"));
                assert_eq!(
                    audited,
                    rows(&path, "SELECT COUNT(*) FROM native_audit_entry")
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_copy_when_a_page_purges_a_record_then_it_is_gone() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                assert!(row(&path, OTHER_TAG).is_some());

                let applied = apply(
                    &copy.token,
                    page(vec![purge("tags", OTHER_TAG, 91)], "c-2", false),
                );

                assert_applied(&applied);
                assert_eq!(None, row(&path, OTHER_TAG));
                assert!(row(&path, TAG).is_some());
                assert_eq!(json!("c-2"), cursor_of(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_soft_deleted_record_in_page_then_it_reads_as_deleted_with_the_server_updated_at()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let mut deleted = record_of("financial-accounts", ACCOUNT);
                deleted["isDeleted"] = json!(true);
                deleted["deletionCascadeId"] = json!("00000090-0000-4000-8000-000000000009");
                deleted["updatedAt"] = json!("2026-12-02T08:30:00+00:00");

                let applied = apply(
                    &copy.token,
                    page(
                        vec![upsert("financial-accounts", deleted, 92)],
                        "c-2",
                        false,
                    ),
                );

                assert_applied(&applied);
                let live = call(
                    fortuna_api_accounts_by_id_get,
                    &routed(&copy.token, ACCOUNT),
                );
                assert_eq!(FORTUNA_STATUS_NOT_FOUND, live.status, "{}", live.body);
                let read = call(
                    fortuna_api_accounts_by_id_get,
                    &json!({"token": copy.token, "route": {"id": ACCOUNT},
                        "query": {"includeDeleted": true}})
                    .to_string(),
                );
                assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
                let account = body_of(&read)["data"].clone();
                assert_eq!(true, account["isDeleted"]);
                assert_eq!("2026-12-02T08:30:00+00:00", account["updatedAt"]);
                let stored = row(&path, ACCOUNT).unwrap();
                assert!(stored.deleted);
                assert_eq!("2026-12-02T08:30:00+00:00", stored.updated_at);
                // The deletion the server recorded is kept, as a restore keeps it.
                assert_eq!(
                    "00000090-0000-4000-8000-000000000009",
                    stored.extra.unwrap()["deletionCascadeId"]
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_same_page_applied_twice_then_copy_is_unchanged() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let mut changed = record_of("transactions", TRANSACTION);
                changed["description"] = json!("Twice");
                let mut statement = record_of("credit-card-statements", STATEMENT);
                statement["purchaseTotal"] = json!("140.0");
                statement["amountDue"] = json!("140.0");
                let mut repeated = page(
                    vec![
                        upsert("transactions", changed, 93),
                        upsert("credit-card-statements", statement, 94),
                        purge("tags", OTHER_TAG, 95),
                    ],
                    "c-2",
                    false,
                );
                repeated["rates"] = json!([{"baseCurrency": "USD", "quoteCurrency": "BRL",
                    "rateDate": "2026-09-01", "source": "published", "rate": "5.25"}]);
                assert_applied(&apply(&copy.token, repeated.clone()));
                let once = all_rows(&path);

                assert_applied(&apply(&copy.token, repeated));

                assert_eq!(once, all_rows(&path));
                assert_eq!(json!("c-2"), cursor_of(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_pending_entry_when_a_page_is_applied_then_409_outbox_not_empty_and_nothing_applied()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                edit_transaction(&copy.token);
                let before = all_rows(&path);

                let refused = apply(
                    &copy.token,
                    page(vec![purge("tags", OTHER_TAG, 96)], "c-2", false),
                );

                assert_refused(
                    &refused,
                    FORTUNA_STATUS_CONFLICT,
                    "outbox-not-empty",
                    OUTBOX_NOT_EMPTY_MESSAGE,
                );
                assert_eq!(before, all_rows(&path));
                assert_eq!(json!("c-1"), cursor_of(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_page_with_an_import_job_change_then_400_naming_its_sequence_and_nothing_applied()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let before = all_rows(&path);
                let job =
                    json_of(&entries(&fixture()), "data/import-jobs.json")["records"][0].clone();

                let refused = apply(
                    &copy.token,
                    page(
                        vec![purge("tags", OTHER_TAG, 97), upsert("import-jobs", job, 98)],
                        "c-2",
                        false,
                    ),
                );

                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{}",
                    refused.body
                );
                let error = body_of(&refused)["errors"][0].as_str().unwrap().to_owned();
                assert!(error.contains("98"), "{error}");
                assert!(error.contains("import-jobs"), "{error}");
                assert_eq!(before, all_rows(&path));
                assert_eq!(json!("c-1"), cursor_of(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_page_with_a_malformed_change_then_400_naming_its_sequence_and_nothing_applied()
            {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let before = all_rows(&path);
                let mut unknown_field = record_of("tags", TAG);
                unknown_field["colour"] = json!("red");
                let mut other_id = upsert("tags", record_of("tags", TAG), 104);
                other_id["id"] = json!(OTHER_TAG);
                let mut unknown_kind = purge("tags", TAG, 105);
                unknown_kind["kind"] = json!("delete");
                let refusals = [
                    (upsert("tags", unknown_field, 103), "103"),
                    (other_id, "104"),
                    (unknown_kind, "105"),
                    (purge("audit-entries", TAG, 106), "106"),
                ];

                for (change, sequence) in refusals {
                    let refused = apply(
                        &copy.token,
                        page(vec![purge("tags", OTHER_TAG, 102), change], "c-2", false),
                    );
                    assert_eq!(
                        FORTUNA_STATUS_BAD_REQUEST, refused.status,
                        "{}",
                        refused.body
                    );
                    let error = body_of(&refused)["errors"][0].as_str().unwrap().to_owned();
                    assert!(error.contains(sequence), "{error}");
                }
                assert_eq!(before, all_rows(&path));
                assert_eq!(json!("c-1"), cursor_of(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_profile_change_then_display_name_and_currency_are_the_servers() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let profile = |version: i64, record: Value| {
                    json!({"sequence": version, "resource": "profile",
                        "id": "00000001-0000-4000-8000-000000000001", "kind": "upsert",
                        "version": version, "record": record})
                };
                let me = || {
                    let read = call(
                        fortuna_api_me_get,
                        &json!({"token": copy.token}).to_string(),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
                    body_of(&read)["data"].clone()
                };
                let updated_at = me()["updatedAt"].clone();

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![profile(
                            99,
                            json!({"displayName": "Ana on the server", "displayCurrency": "USD"}),
                        )],
                        "c-2",
                        false,
                    ),
                ));
                let renamed = me();
                assert_eq!("Ana on the server", renamed["displayName"]);
                assert_eq!("USD", renamed["displayCurrency"]);
                assert_eq!(updated_at, renamed["updatedAt"]);

                // A null or blank name keeps the copy's.
                for name in [Value::Null, json!("  ")] {
                    assert_applied(&apply(
                        &copy.token,
                        page(
                            vec![profile(
                                100,
                                json!({"displayName": name, "displayCurrency": "EUR"}),
                            )],
                            "c-3",
                            false,
                        ),
                    ));
                    let kept = me();
                    assert_eq!("Ana on the server", kept["displayName"]);
                    assert_eq!("EUR", kept["displayCurrency"]);
                }

                // A currency the core doesn't know is refused, naming the change.
                let refused = apply(
                    &copy.token,
                    page(
                        vec![profile(
                            101,
                            json!({"displayName": "Other", "displayCurrency": "QQQ"}),
                        )],
                        "c-4",
                        false,
                    ),
                );
                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{}",
                    refused.body
                );
                assert!(
                    body_of(&refused)["errors"][0]
                        .as_str()
                        .unwrap()
                        .contains("101")
                );
                assert_eq!("EUR", me()["displayCurrency"]);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_rates_in_page_then_published_and_manual_rates_are_stored_and_used_by_convert()
            {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let rate = |base: &str, date: &str, source: &str, rate: &str| {
                    json!({"baseCurrency": base, "quoteCurrency": "BRL", "rateDate": date,
                        "source": source, "rate": rate})
                };
                let mut rates = page(Vec::new(), "c-2", false);
                rates["rates"] = json!([
                    rate("USD", "2026-09-01", "published", "5.1"),
                    rate("EUR", "2026-09-02", "manual", "6.5"),
                ]);
                assert_applied(&apply(&copy.token, rates));
                // The same keys again replace their rates.
                let mut replaced = page(Vec::new(), "c-3", false);
                replaced["rates"] = json!([
                    rate("USD", "2026-09-01", "published", "5.12345678"),
                    rate("EUR", "2026-09-02", "manual", "6.25"),
                ]);

                assert_applied(&apply(&copy.token, replaced));

                let stored = rows_where(&path, "resource = 'exchange-rates'", None);
                assert_eq!(2, stored.len(), "{stored:?}");
                let converted = call(
                    fortuna_api_exchange_rates_convert_post,
                    &json!({"token": copy.token, "body": {
                        "amounts": [{"amount": "10", "currencyCode": "USD"},
                            {"amount": "2", "currencyCode": "EUR"}],
                        "displayCurrencyCode": "BRL", "figureDate": "2026-09-09"}})
                    .to_string(),
                );
                assert_eq!(FORTUNA_STATUS_OK, converted.status, "{}", converted.body);
                let data = body_of(&converted)["data"].clone();
                assert_eq!(true, data["isFullyConverted"], "{data}");
                let group = |code: &str| {
                    data["groups"]
                        .as_array()
                        .unwrap()
                        .iter()
                        .find(|group| group["sourceCurrencyCode"] == code)
                        .unwrap()
                        .clone()
                };
                let decimal = |value: &Value| crate::operation::value_decimal(value).unwrap();
                let exact = |text: &str| rust_decimal::Decimal::from_str_exact(text).unwrap();
                assert_eq!(exact("5.12345678"), decimal(&group("USD")["appliedRate"]));
                assert_eq!(1, group("USD")["rateSource"]);
                assert_eq!("2026-09-01", group("USD")["rateDate"]);
                assert_eq!(exact("6.25"), decimal(&group("EUR")["appliedRate"]));
                assert_eq!(2, group("EUR")["rateSource"]);
                assert_eq!(exact("63.73"), decimal(&data["total"]));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_transfer_before_its_legs_across_two_pages_then_figures_and_leg_markers_match_the_archive_import()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_empty_copy(&path);

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![upsert("transfers", record_of("transfers", TRANSFER), 80)],
                        "c-2",
                        true,
                    ),
                ));
                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("transactions", record_of("transactions", OUTBOUND), 81),
                            upsert("transactions", record_of("transactions", INBOUND), 82),
                        ],
                        "c-3",
                        false,
                    ),
                ));

                assert_as_the_archive_import(&path, &[TRANSFER, OUTBOUND, INBOUND]);
                let transfer = row(&path, TRANSFER).unwrap().body;
                assert_eq!(ACCOUNT, transfer["originFinancialAccountId"]);
                assert_eq!(true, row(&path, OUTBOUND).unwrap().body["isTransfer"]);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_legs_before_their_transfer_across_two_pages_then_leg_markers_match_the_archive_import()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_empty_copy(&path);

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("transactions", record_of("transactions", OUTBOUND), 81),
                            upsert("transactions", record_of("transactions", INBOUND), 82),
                        ],
                        "c-2",
                        true,
                    ),
                ));
                assert_eq!(None, row(&path, OUTBOUND).unwrap().body.get("isTransfer"));
                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![upsert("transfers", record_of("transfers", TRANSFER), 83)],
                        "c-3",
                        false,
                    ),
                ));

                assert_as_the_archive_import(&path, &[TRANSFER, OUTBOUND, INBOUND]);
                assert_eq!(TRANSFER, row(&path, INBOUND).unwrap().body["transferId"]);

                // Its transfer purged, a leg is no transfer's any more.
                assert_applied(&apply(
                    &copy.token,
                    page(vec![purge("transfers", TRANSFER, 84)], "c-4", false),
                ));
                let leg = row(&path, OUTBOUND).unwrap().body;
                assert_eq!(None, leg.get("isTransfer"), "{leg}");
                assert_eq!(None, leg.get("transferId"), "{leg}");
                stop();
                let _ = std::fs::remove_file(path);
            }

            /// The fixture's transfer from the checking account into an investment, funded
            /// by a movement, its outbound leg, the movement and its investment.
            const FUNDING: &str = "00000012-0000-4000-8000-000000000003";
            const FUNDING_LEG: &str = "00000011-0000-4000-8000-000000000009";
            const MOVEMENT: &str = "00000009-0000-4000-8000-000000000005";
            const INVESTMENT: &str = "00000008-0000-4000-8000-000000000002";

            #[test]
            fn given_transfer_before_the_movement_it_funds_across_two_pages_then_figures_match_the_archive_import()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_empty_copy(&path);

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("transactions", record_of("transactions", FUNDING_LEG), 81),
                            upsert("transfers", record_of("transfers", FUNDING), 82),
                        ],
                        "c-2",
                        true,
                    ),
                ));
                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("investments", record_of("investments", INVESTMENT), 83),
                            upsert(
                                "investment-movements",
                                record_of("investment-movements", MOVEMENT),
                                84,
                            ),
                        ],
                        "c-3",
                        false,
                    ),
                ));

                assert_as_the_archive_import(&path, &[FUNDING]);
                assert_eq!(
                    INVESTMENT,
                    row(&path, FUNDING).unwrap().body["destinationInvestmentId"]
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_movement_before_its_investment_across_two_pages_then_the_transfer_takes_its_currency()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_empty_copy(&path);

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("transactions", record_of("transactions", FUNDING_LEG), 81),
                            upsert(
                                "investment-movements",
                                record_of("investment-movements", MOVEMENT),
                                82,
                            ),
                            upsert("transfers", record_of("transfers", FUNDING), 83),
                        ],
                        "c-2",
                        true,
                    ),
                ));
                assert_eq!(
                    None,
                    row(&path, FUNDING).unwrap().body.get("inboundCurrencyCode")
                );
                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![upsert(
                            "investments",
                            record_of("investments", INVESTMENT),
                            84,
                        )],
                        "c-3",
                        false,
                    ),
                ));

                assert_as_the_archive_import(&path, &[FUNDING]);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_transfer_before_the_statement_it_settles_across_two_pages_then_figures_match_the_archive_import()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_empty_copy(&path);
                let settle = |statement: &mut Value| {
                    statement["settlementTransactionId"] = json!(OUTBOUND);
                    statement["status"] = json!("Settled");
                };
                let settled = fixture_changed("credit-card-statements", STATEMENT, settle);
                let mut statement = record_of("credit-card-statements", STATEMENT);
                settle(&mut statement);

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("transactions", record_of("transactions", OUTBOUND), 81),
                            upsert("transactions", record_of("transactions", INBOUND), 82),
                            upsert("transfers", record_of("transfers", TRANSFER), 83),
                        ],
                        "c-2",
                        true,
                    ),
                ));
                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("credit-cards", record_of("credit-cards", CARD), 84),
                            upsert("credit-card-statements", statement, 85),
                        ],
                        "c-3",
                        false,
                    ),
                ));

                assert_as_the_import_of(&settled, &path, &[TRANSFER]);
                assert_eq!(
                    STATEMENT,
                    row(&path, TRANSFER).unwrap().body["destinationStatementId"]
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_statement_whose_settlement_moves_away_from_a_transfer_then_the_transfer_no_longer_names_it()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_empty_copy(&path);
                let mut statement = record_of("credit-card-statements", STATEMENT);
                statement["settlementTransactionId"] = json!(OUTBOUND);
                statement["status"] = json!("Settled");
                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("transactions", record_of("transactions", OUTBOUND), 81),
                            upsert("transactions", record_of("transactions", INBOUND), 82),
                            upsert("transfers", record_of("transfers", TRANSFER), 83),
                            upsert("credit-cards", record_of("credit-cards", CARD), 84),
                            upsert("credit-card-statements", statement, 85),
                        ],
                        "c-2",
                        false,
                    ),
                ));
                assert_eq!(
                    STATEMENT,
                    row(&path, TRANSFER).unwrap().body["destinationStatementId"]
                );

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![upsert(
                            "credit-card-statements",
                            record_of("credit-card-statements", STATEMENT),
                            86,
                        )],
                        "c-3",
                        false,
                    ),
                ));

                assert_as_the_archive_import(&path, &[TRANSFER]);
                let transfer = row(&path, TRANSFER).unwrap().body;
                assert_eq!(None, transfer.get("destinationStatementId"), "{transfer}");
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_statement_and_its_charges_across_pages_when_the_last_page_arrives_then_totals_equal_the_server_figures()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_empty_copy(&path);
                // The server's figures: purchases it knows of beyond the two charges, and an
                // entry of its own.
                let mut statement = record_of("credit-card-statements", STATEMENT);
                statement["purchaseTotal"] = json!("300.0");
                statement["otherEntries"] = json!("20.0");
                statement["amountDue"] = json!("320.0");
                let mut later = record_of("transactions", LATER_CHARGE);
                later["statementId"] = json!(STATEMENT);

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("credit-cards", record_of("credit-cards", CARD), 85),
                            upsert("credit-card-statements", statement, 86),
                        ],
                        "c-2",
                        true,
                    ),
                ));
                assert_eq!(
                    1,
                    rows(&path, "SELECT COUNT(*) FROM native_replica_dirty_statement")
                );
                let updated_at = row(&path, STATEMENT).unwrap().updated_at;
                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert("transactions", record_of("transactions", CHARGE), 87),
                            upsert("transactions", later, 88),
                        ],
                        "c-3",
                        false,
                    ),
                ));

                let served = statement_of(&copy.token, STATEMENT);
                let figure = |name: &str| crate::operation::value_decimal(&served[name]).unwrap();
                assert_eq!(rust_decimal::Decimal::from(300), figure("purchaseTotal"));
                assert_eq!(rust_decimal::Decimal::from(320), figure("amountDue"));
                assert_eq!(updated_at, row(&path, STATEMENT).unwrap().updated_at);
                assert_eq!(
                    0,
                    rows(&path, "SELECT COUNT(*) FROM native_replica_dirty_statement")
                );

                // A charge purged later moves the derived figures, not the server's.
                assert_applied(&apply(
                    &copy.token,
                    page(vec![purge("transactions", LATER_CHARGE, 89)], "c-4", false),
                ));
                let served = statement_of(&copy.token, STATEMENT);
                assert_eq!(
                    rust_decimal::Decimal::from(300),
                    crate::operation::value_decimal(&served["purchaseTotal"]).unwrap()
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_attachment_redelivered_then_its_file_is_kept_unless_its_size_changed() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let content = row(&path, ATTACHMENT).unwrap().body["content"].clone();
                assert!(content.is_string());
                let mut renamed = record_of("attachments", ATTACHMENT);
                renamed["fileName"] = json!("renamed.pdf");
                renamed["archivePath"] = Value::Null;

                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![upsert("attachments", renamed.clone(), 107)],
                        "c-2",
                        false,
                    ),
                ));
                let kept = row(&path, ATTACHMENT).unwrap().body;
                assert_eq!("renamed.pdf", kept["fileName"]);
                assert_eq!(content, kept["content"]);

                renamed["sizeInBytes"] = json!(99);
                assert_applied(&apply(
                    &copy.token,
                    page(vec![upsert("attachments", renamed, 108)], "c-3", false),
                ));
                assert_eq!(None, row(&path, ATTACHMENT).unwrap().body.get("content"));
                stop();
                let _ = std::fs::remove_file(path);
            }

            const DOWNLOAD_REFUSAL: &str = "The attachment's file is not on this device yet.";
            const OTHER_SIZE_MESSAGE: &str =
                "The file does not hold the number of bytes its attachment states.";

            /// A feed record of a new attachment of the fixture transaction: the feed's body
            /// never carries the file.
            fn feed_attachment(id: &str, created_at: &str, size: i64) -> Value {
                let mut record = record_of("attachments", ATTACHMENT);
                record["publicId"] = json!(id);
                record["createdAt"] = json!(created_at);
                record["updatedAt"] = json!(created_at);
                record["sizeInBytes"] = json!(size);
                record["archivePath"] = Value::Null;
                record
            }

            fn missing(token: &str, query: Value) -> Response {
                call(
                    fortuna_replica_attachments_missing,
                    &json!({"token": token, "query": query}).to_string(),
                )
            }

            fn missing_ids(token: &str) -> Vec<String> {
                let listed = missing(token, json!({}));
                assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
                body_of(&listed)["data"]["ids"]
                    .as_array()
                    .unwrap_or_else(|| panic!("{}", listed.body))
                    .iter()
                    .map(|id| id.as_str().unwrap().to_owned())
                    .collect()
            }

            fn missing_count(token: &str) -> Value {
                let summary = state(token);
                assert_eq!(FORTUNA_STATUS_OK, summary.status, "{}", summary.body);
                body_of(&summary)["data"]["missingAttachments"].clone()
            }

            fn put_content(token: &str, id: &str, content: &str) -> Response {
                call(
                    fortuna_replica_attachment_content,
                    &json!({"token": token, "route": {"id": id}, "body": {"content": content}})
                        .to_string(),
                )
            }

            fn read_attachment(token: &str, id: &str) -> Response {
                call(fortuna_api_attachments_by_id_get, &routed(token, id))
            }

            const FIRST: &str = "00000019-0000-4000-8000-0000000000a1";
            const SECOND: &str = "00000019-0000-4000-8000-0000000000a2";

            /// A copy whose feed delivered two attachments without their files (5 and 6 bytes).
            fn copy_with_two_missing_files(path: &Path) -> LocalCopy {
                let copy = start_copy(path);
                assert_applied(&apply(
                    &copy.token,
                    page(
                        vec![
                            upsert(
                                "attachments",
                                feed_attachment(FIRST, "2026-09-01T12:00:00+00:00", 5),
                                201,
                            ),
                            upsert(
                                "attachments",
                                feed_attachment(SECOND, "2026-09-02T12:00:00+00:00", 6),
                                202,
                            ),
                        ],
                        "c-2",
                        false,
                    ),
                ));
                copy
            }

            #[test]
            fn given_feed_attachment_without_file_then_listed_missing_newest_first() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = copy_with_two_missing_files(&path);

                assert_eq!(vec![SECOND, FIRST], missing_ids(&copy.token));
                let limited = missing(&copy.token, json!({"limit": 1}));
                assert_eq!(json!([SECOND]), body_of(&limited)["data"]["ids"]);
                let refused = missing(&copy.token, json!({"limit": 0}));
                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{}",
                    refused.body
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_attachment_without_content_then_the_summary_counts_it_missing() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = copy_with_two_missing_files(&path);

                assert_eq!(2, missing_count(&copy.token));

                let stored = put_content(&copy.token, FIRST, &STANDARD.encode(b"hello"));
                assert_eq!(FORTUNA_STATUS_NO_CONTENT, stored.status, "{}", stored.body);
                assert_eq!(1, missing_count(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_attachment_without_file_when_read_then_404_attachment_not_downloaded() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = copy_with_two_missing_files(&path);

                let refused = read_attachment(&copy.token, FIRST);

                assert_eq!(FORTUNA_STATUS_NOT_FOUND, refused.status, "{}", refused.body);
                let body = body_of(&refused);
                assert_eq!(json!({"code": "attachment-not-downloaded"}), body["data"]);
                assert_eq!(json!([DOWNLOAD_REFUSAL]), body["errors"]);
                assert_eq!(false, body["success"]);
                // An attachment whose file the archive held is served.
                let served = read_attachment(&copy.token, ATTACHMENT);
                assert_eq!(FORTUNA_STATUS_OK, served.status, "{}", served.body);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_no_copy_when_an_attachment_is_read_then_served_as_before() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let token = create_local_user(&path);
                let account = account_in(&token, "Wallet", "BRL", "0");
                let transaction =
                    expense(&token, &account, &test_category(&token), "5", "2026-03-03");
                let attached = call(
                    fortuna_api_transactions_by_id_attachments_post,
                    &json!({"token": token, "route": {"id": transaction},
                        "body": {"fileName": "a.pdf", "contentType": "application/pdf",
                            "content": STANDARD.encode(b"%PDF-1.4 body")}})
                    .to_string(),
                );
                let id = body_of(&attached)["data"]["id"]
                    .as_str()
                    .unwrap()
                    .to_owned();

                let read = read_attachment(&token, &id);

                assert_eq!(FORTUNA_STATUS_OK, read.status, "{}", read.body);
                assert_eq!(
                    STANDARD.encode(b"%PDF-1.4 body"),
                    body_of(&read)["data"]["content"]
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_its_content_put_then_204_no_longer_missing_and_get_attachment_serves_it() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = copy_with_two_missing_files(&path);

                let stored = put_content(&copy.token, FIRST, &STANDARD.encode(b"hello"));

                assert_eq!(FORTUNA_STATUS_NO_CONTENT, stored.status, "{}", stored.body);
                assert_eq!(Value::Null, body_of(&stored)["data"]);
                assert_eq!(vec![SECOND], missing_ids(&copy.token));
                let served = read_attachment(&copy.token, FIRST);
                assert_eq!(FORTUNA_STATUS_OK, served.status, "{}", served.body);
                assert_eq!(
                    STANDARD.encode(b"hello"),
                    body_of(&served)["data"]["content"]
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_content_of_another_size_then_400_and_still_missing() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = copy_with_two_missing_files(&path);

                let refused = put_content(&copy.token, FIRST, &STANDARD.encode(b"hello!"));

                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{}",
                    refused.body
                );
                assert_eq!(json!([OTHER_SIZE_MESSAGE]), body_of(&refused)["errors"]);
                assert_eq!(vec![SECOND, FIRST], missing_ids(&copy.token));
                for content in ["", "not base64!"] {
                    let refused = put_content(&copy.token, FIRST, content);
                    assert_eq!(
                        FORTUNA_STATUS_BAD_REQUEST, refused.status,
                        "{}",
                        refused.body
                    );
                }
                let unknown = put_content(
                    &copy.token,
                    "00000019-0000-4000-8000-0000000000ff",
                    &STANDARD.encode(b"hello"),
                );
                assert_eq!(FORTUNA_STATUS_NOT_FOUND, unknown.status, "{}", unknown.body);
                assert_eq!(vec![SECOND, FIRST], missing_ids(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_soft_deleted_attachment_when_its_content_is_put_then_404_and_nothing_stored() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = copy_with_two_missing_files(&path);
                let mut deleted = feed_attachment(FIRST, "2026-09-01T12:00:00+00:00", 5);
                deleted["isDeleted"] = json!(true);
                assert_applied(&apply(
                    &copy.token,
                    page(vec![upsert("attachments", deleted, 203)], "c-3", false),
                ));
                let before = row(&path, FIRST).unwrap();

                let refused = put_content(&copy.token, FIRST, &STANDARD.encode(b"hello"));

                assert_eq!(FORTUNA_STATUS_NOT_FOUND, refused.status, "{}", refused.body);
                assert_eq!(before, row(&path, FIRST).unwrap());
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_downloaded_attachment_redelivered_by_the_feed_then_its_file_is_kept() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = copy_with_two_missing_files(&path);
                assert_eq!(
                    FORTUNA_STATUS_NO_CONTENT,
                    put_content(&copy.token, FIRST, &STANDARD.encode(b"hello")).status
                );
                let mut renamed = feed_attachment(FIRST, "2026-09-01T12:00:00+00:00", 5);
                renamed["fileName"] = json!("renamed.pdf");

                assert_applied(&apply(
                    &copy.token,
                    page(vec![upsert("attachments", renamed, 203)], "c-3", false),
                ));

                let kept = row(&path, FIRST).unwrap().body;
                assert_eq!("renamed.pdf", kept["fileName"]);
                assert_eq!(STANDARD.encode(b"hello"), kept["content"]);
                assert_eq!(vec![SECOND], missing_ids(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_content_put_then_outbox_and_updated_at_unchanged() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = copy_with_two_missing_files(&path);
                let audit = |path: &Path| -> i64 {
                    Connection::open(path)
                        .unwrap()
                        .query_row("SELECT COUNT(*) FROM native_audit_entry", [], |row| {
                            row.get(0)
                        })
                        .unwrap()
                };
                let before = row(&path, FIRST).unwrap();
                let audited = audit(&path);

                let stored = put_content(&copy.token, FIRST, &STANDARD.encode(b"hello"));

                assert_eq!(FORTUNA_STATUS_NO_CONTENT, stored.status, "{}", stored.body);
                let after = row(&path, FIRST).unwrap();
                assert_eq!(before.updated_at, after.updated_at);
                assert_eq!(before.version, after.version);
                assert_eq!(before.rowid, after.rowid);
                assert_eq!(0, outbox_rows(&path));
                assert_eq!(audited, audit(&path));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_copy_not_ready_when_changes_or_records_are_applied_then_409_not_a_replica() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let token = create_local_user(&path);
                let connection = Connection::open(&path).unwrap();
                let user: String = connection
                    .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                        row.get(0)
                    })
                    .unwrap();
                connection
                    .execute(
                        "INSERT INTO native_replica(singleton, user_id, server_address, subject,
                             cursor, device_key_hash, import_job_id, ready, started_at)
                         VALUES (1, ?1, 'https://fortuna.example', 'sub-1', NULL, zeroblob(32),
                             ?2, 0, 't')",
                        params![user, Uuid::new_v4().to_string()],
                    )
                    .unwrap();
                drop(connection);

                for refused in [
                    apply(&token, page(Vec::new(), "c-2", false)),
                    apply_records(&token, Vec::new()),
                ] {
                    assert_refused(
                        &refused,
                        FORTUNA_STATUS_CONFLICT,
                        "not-a-replica",
                        NOT_A_REPLICA_MESSAGE,
                    );
                }
                assert_eq!(
                    0,
                    rows(
                        &path,
                        "SELECT COUNT(*) FROM native_replica WHERE cursor IS NOT NULL"
                    )
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_records_named_by_a_pending_entry_then_409_outbox_not_empty() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                edit_transaction(&copy.token);
                let before = all_rows(&path);
                let mut server = record_of("transactions", TRANSACTION);
                server["description"] = json!("The server's");

                let refused = apply_records(
                    &copy.token,
                    vec![
                        purge("tags", OTHER_TAG, 0),
                        upsert("transactions", server, 120),
                    ],
                );

                assert_refused(
                    &refused,
                    FORTUNA_STATUS_CONFLICT,
                    "outbox-not-empty",
                    OUTBOX_NOT_EMPTY_MESSAGE,
                );
                assert_eq!(before, all_rows(&path));
                // A record no entry names is applied, the entry pending.
                assert_applied(&apply_records(
                    &copy.token,
                    vec![purge("tags", OTHER_TAG, 0)],
                ));
                assert_eq!(None, row(&path, OTHER_TAG));
                assert_eq!(json!("c-1"), cursor_of(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_ids_to_refresh_named_by_a_pending_entry_when_records_apply_them_then_409_and_they_stay_to_refresh()
             {
                // A refresh at the cycle's start, or after a refusal, while a later entry
                // still names a record: the app goes on to send and retries the refresh once
                // that entry settled or became a conflict (R39).
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let connection = Connection::open(&path).unwrap();
                for id in [TRANSACTION, OTHER_TAG] {
                    connection
                        .execute(
                            "INSERT INTO native_replica_refresh(record_id) VALUES (?1)",
                            [id],
                        )
                        .unwrap();
                }
                drop(connection);
                edit_transaction(&copy.token);
                let mut server = record_of("transactions", TRANSACTION);
                server["description"] = json!("The server's");

                let refused = apply_records(
                    &copy.token,
                    vec![
                        upsert("transactions", server, 120),
                        purge("tags", OTHER_TAG, 0),
                    ],
                );

                assert_refused(
                    &refused,
                    FORTUNA_STATUS_CONFLICT,
                    "outbox-not-empty",
                    OUTBOX_NOT_EMPTY_MESSAGE,
                );
                let summary = state(&copy.token);
                assert_eq!(
                    json!([OTHER_TAG, TRANSACTION]),
                    body_of(&summary)["data"]["toRefresh"],
                    "{}",
                    summary.body
                );
                assert_eq!(1, body_of(&summary)["data"]["pending"]);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_purge_with_null_resource_in_records_then_the_record_is_removed() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let mut unknown = purge("tags", OTHER_TAG, 0);
                unknown["resource"] = Value::Null;
                let mut charge = purge("transactions", CHARGE, 0);
                charge["resource"] = Value::Null;
                let due_before = crate::operation::value_decimal(
                    &statement_of(&copy.token, STATEMENT)["amountDue"],
                )
                .unwrap();

                let applied = apply_records(&copy.token, vec![unknown, charge]);

                assert_applied(&applied);
                assert_eq!(None, row(&path, OTHER_TAG));
                assert_eq!(None, row(&path, CHARGE));
                // The statement it was a charge of is recomputed at once: the server's
                // figures stand.
                assert_eq!(
                    due_before,
                    crate::operation::value_decimal(
                        &statement_of(&copy.token, STATEMENT)["amountDue"]
                    )
                    .unwrap()
                );
                assert_eq!(
                    0,
                    rows(&path, "SELECT COUNT(*) FROM native_replica_dirty_statement")
                );
                // An upsert without a resource names no part: refused.
                let mut nameless = upsert("tags", record_of("tags", TAG), 121);
                nameless["resource"] = Value::Null;
                let refused = apply_records(&copy.token, vec![nameless]);
                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, refused.status,
                    "{}",
                    refused.body
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_ids_to_refresh_when_records_apply_some_then_only_those_leave_to_refresh() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let connection = Connection::open(&path).unwrap();
                for id in [TRANSACTION, OTHER_TAG, ACCOUNT] {
                    connection
                        .execute(
                            "INSERT INTO native_replica_refresh(record_id) VALUES (?1)",
                            [id],
                        )
                        .unwrap();
                }
                drop(connection);
                let mut server = record_of("transactions", TRANSACTION);
                server["description"] = json!("The server's");

                let applied = apply_records(
                    &copy.token,
                    vec![
                        upsert("transactions", server, 122),
                        purge("tags", OTHER_TAG, 0),
                    ],
                );

                assert_applied(&applied);
                let summary = state(&copy.token);
                assert_eq!(
                    json!([ACCOUNT]),
                    body_of(&summary)["data"]["toRefresh"],
                    "{}",
                    summary.body
                );
                let stored = row(&path, TRANSACTION).unwrap();
                assert_eq!("The server's", stored.body["description"]);
                assert_eq!(Some(122), stored.version);
                assert_eq!(json!("c-1"), cursor_of(&copy.token));
                stop();
                let _ = std::fs::remove_file(path);
            }

            // Settling an entry the server accepted (Task 7).

            mod settlement {
                use super::*;

                const BUDGET: &str = "00000015-0000-4000-8000-000000000001";
                /// The fixture's counterparty `Corner Market`.
                const STORED_COUNTERPARTY: &str = "00000004-0000-4000-8000-000000000001";
                /// The fixture's counterparty `Employer Inc`.
                const OTHER_COUNTERPARTY: &str = "00000004-0000-4000-8000-000000000002";
                const ENTRY_NOT_FOUND: &str = "The outbox entry was not found.";

                fn settle_outbox(token: &str, sequence: Value, settlement: Value) -> Response {
                    call(
                        fortuna_replica_settle,
                        &json!({"token": token, "route": {"sequence": sequence},
                            "body": settlement})
                        .to_string(),
                    )
                }

                fn sequence_of(entry: &Value) -> Value {
                    entry["sequence"].clone()
                }

                fn version_of(path: &Path, id: &str) -> Option<i64> {
                    row(path, id).and_then(|row| row.version)
                }

                /// The raw outbox, every column, oldest first.
                fn outbox_table(path: &Path) -> Vec<Vec<Option<String>>> {
                    table(path, "native_replica_outbox", 12)
                }

                fn table(path: &Path, name: &str, columns: usize) -> Vec<Vec<Option<String>>> {
                    let connection = Connection::open(path).unwrap();
                    let mut statement = connection
                        .prepare(&format!("SELECT * FROM {name} ORDER BY 1"))
                        .unwrap();
                    statement
                        .query_map([], |row| {
                            (0..columns)
                                .map(|index| {
                                    Ok(match row.get_ref(index)? {
                                        rusqlite::types::ValueRef::Null => None,
                                        rusqlite::types::ValueRef::Integer(value) => {
                                            Some(value.to_string())
                                        }
                                        value => Some(value.as_str()?.to_owned()),
                                    })
                                })
                                .collect::<rusqlite::Result<Vec<_>>>()
                        })
                        .unwrap()
                        .collect::<rusqlite::Result<_>>()
                        .unwrap()
                }

                /// Records a transaction in the fixture's account naming the new counterparty
                /// `Corner Shop`: answers the transaction's id and the counterparty's, assigned
                /// under `counterparty:CORNER SHOP`.
                fn record_naming_a_new_counterparty(token: &str) -> (String, String) {
                    let transaction = created_id(&write_as(
                        fortuna_api_transactions_post,
                        token,
                        json!({}),
                        json!({"occurredOn": "2026-01-10", "amount": "50.00", "direction": 1,
                            "financialAccountId": FIXTURE_ACCOUNT,
                            "categoryId": FIXTURE_CATEGORY, "description": "Groceries",
                            "counterparty": "Corner Shop"}),
                    ));
                    let entries = entries_of(token);
                    let counterparty =
                        entries.last().unwrap()["assignedIds"]["counterparty:CORNER SHOP"]
                            .as_str()
                            .unwrap_or_else(|| panic!("{entries:?}"))
                            .to_owned();
                    assert_eq!(
                        json!(counterparty),
                        transaction_of(token, &transaction)["counterpartyId"]
                    );
                    (transaction, counterparty)
                }

                fn rename_counterparty(token: &str, id: &str) {
                    let renamed = write_as(
                        fortuna_api_counterparties_by_id_put,
                        token,
                        json!({"id": id}),
                        json!({"name": "Corner Shop Ltd"}),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
                }

                /// The server's counterparty `id`, named `Corner Shop`, in the archive's format.
                fn server_counterparty(id: &str) -> Value {
                    let mut record = record_of("counterparties", STORED_COUNTERPARTY);
                    record["publicId"] = json!(id);
                    record["name"] = json!("Corner Shop");
                    record["normalizedName"] = json!("CORNER SHOP");
                    record
                }

                /// Every stored row's body and kept-aside fields, and every outbox and conflict
                /// row, as text.
                fn everything(path: &Path) -> String {
                    format!(
                        "{:?}\n{:?}\n{:?}\n{:?}",
                        all_rows(path),
                        outbox_table(path),
                        table(path, "native_replica_conflict", 18),
                        table(path, "native_replica_dirty_statement", 1)
                    )
                }

                #[test]
                fn given_settled_create_then_version_stored_and_entry_gone() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = created_id(&write_as(
                        fortuna_api_accounts_post,
                        &copy.token,
                        json!({}),
                        new_account(),
                    ));
                    let entries = entries_of(&copy.token);
                    let before = row(&path, &account).unwrap();
                    let audited = rows(&path, "SELECT COUNT(*) FROM native_audit_entry");

                    let settled = settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {account.clone(): 101}, "purged": [],
                            "superseded": {}, "records": []}),
                    );

                    assert_applied(&settled);
                    let after = row(&path, &account).unwrap();
                    assert_eq!(Some(101), after.version);
                    assert_eq!(before.body, after.body);
                    assert_eq!(before.updated_at, after.updated_at);
                    assert_eq!(0, outbox_rows(&path));
                    assert_eq!(
                        audited,
                        rows(&path, "SELECT COUNT(*) FROM native_audit_entry")
                    );
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_later_update_of_a_record_created_offline_when_its_create_settles_then_the_update_gets_that_base_version_and_if_match()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = created_id(&write_as(
                        fortuna_api_accounts_post,
                        &copy.token,
                        json!({}),
                        new_account(),
                    ));
                    let renamed = rename_account(&copy.token, &account);
                    assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
                    let entries = entries_of(&copy.token);
                    assert_eq!(json!({account.clone(): 0}), entries[1]["baseVersions"]);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {account.clone(): 101}}),
                    ));

                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(json!({account.clone(): 101}), entries[0]["baseVersions"]);
                    assert_eq!(101, entries[0]["ifMatch"]);
                    assert_eq!(Some(101), version_of(&path, &account));
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_two_updates_of_one_record_when_the_first_settles_then_the_second_base_version_is_substituted()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    for _ in 0..2 {
                        let renamed = rename_account(&copy.token, FIXTURE_ACCOUNT);
                        assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
                    }
                    let entries = entries_of(&copy.token);
                    assert_eq!(
                        json!({FIXTURE_ACCOUNT: START_SEQUENCE}),
                        entries[1]["baseVersions"]
                    );

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {FIXTURE_ACCOUNT: 150}}),
                    ));

                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(json!({FIXTURE_ACCOUNT: 150}), entries[0]["baseVersions"]);
                    assert_eq!(150, entries[0]["ifMatch"]);
                    assert_eq!(Some(150), version_of(&path, FIXTURE_ACCOUNT));
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_superseded_counterparty_named_in_tag_lists_budgets_and_a_later_entry_body_then_every_reference_is_rewritten()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (transaction, device) = record_naming_a_new_counterparty(&copy.token);
                    // A later entry targets it (route, target, base version) ...
                    rename_counterparty(&copy.token, &device);
                    // ... and another names it in its body.
                    let merged = write_as(
                        fortuna_api_counterparties_by_id_merge_post,
                        &copy.token,
                        json!({"id": OTHER_COUNTERPARTY}),
                        json!({"targetId": device}),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, merged.status, "{}", merged.body);
                    // The id inside lists, at any depth, in a record's kept-aside fields, in a
                    // conflict and among the statements to recompute.
                    let connection = Connection::open(&path).unwrap();
                    connection
                        .execute(
                            "UPDATE native_offline_record
                             SET body_json = json_set(body_json, '$.tagIds',
                                     json_array(?1, ?2)),
                                 archive_extra_json = json_object('nested',
                                     json_object('ids', json_array(?2)))
                             WHERE public_id = ?3",
                            params![TAG, device.to_uppercase(), FIXTURE_TRANSACTION],
                        )
                        .unwrap();
                    connection
                        .execute(
                            "UPDATE native_offline_record
                             SET body_json = json_set(body_json, '$.categoryIds',
                                 json_array(?1, ?2))
                             WHERE public_id = ?3",
                            params![FIXTURE_CATEGORY, device, BUDGET],
                        )
                        .unwrap();
                    connection
                        .execute(
                            "INSERT INTO native_replica_conflict(id, sequence, replay_id, method,
                                 route, query_json, body_json, upload_json, assigned_ids_json,
                                 base_versions_json, target_id, touched_json, made_at,
                                 refused_at, status, message)
                             VALUES (?1, 900, ?2, 'PUT', ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10,
                                 't', 't', 412, 'changed')",
                            params![
                                Uuid::new_v4().to_string(),
                                Uuid::new_v4().to_string(),
                                format!("/api/counterparties/{device}"),
                                json!({"counterpartyId": device}).to_string(),
                                json!({"ids": [device]}).to_string(),
                                json!({"fileName": "f.pdf", "contentType": "application/pdf",
                                    "content": "AAAA", "owner": device})
                                .to_string(),
                                json!({"id": device}).to_string(),
                                json!({device.clone(): 0}).to_string(),
                                device,
                                json!([device]).to_string(),
                            ],
                        )
                        .unwrap();
                    connection
                        .execute(
                            "INSERT INTO native_replica_dirty_statement(statement_id)
                             VALUES (?1)",
                            [&device],
                        )
                        .unwrap();
                    drop(connection);
                    let server = Uuid::new_v4().to_string();
                    let entries = entries_of(&copy.token);
                    assert_eq!(3, entries.len(), "{entries:?}");

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {transaction.clone(): 101, server.clone(): 60},
                            "superseded": {device.clone(): server.clone()}}),
                    ));

                    let stored = everything(&path);
                    assert!(!stored.contains(&device), "{stored}");
                    assert!(!stored.contains(&device.to_uppercase()), "{stored}");
                    assert_eq!(
                        json!(server),
                        row(&path, &transaction).unwrap().body["counterpartyId"]
                    );
                    let tagged = row(&path, FIXTURE_TRANSACTION).unwrap();
                    assert_eq!(json!([TAG, server]), tagged.body["tagIds"]);
                    assert_eq!(Some(json!({"nested": {"ids": [server]}})), tagged.extra);
                    assert_eq!(
                        json!([FIXTURE_CATEGORY, server]),
                        row(&path, BUDGET).unwrap().body["categoryIds"]
                    );
                    let entries = entries_of(&copy.token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    assert_eq!(format!("/api/counterparties/{server}"), entries[0]["route"]);
                    assert_eq!(json!({"targetId": server}), entries[1]["body"]);
                    assert_eq!(
                        format!("/api/counterparties/{OTHER_COUNTERPARTY}/merge"),
                        entries[1]["route"]
                    );
                    let conflict = &table(&path, "native_replica_conflict", 18)[0];
                    assert_eq!(
                        vec![
                            Some(format!("/api/counterparties/{server}")),
                            Some(json!({"counterpartyId": server}).to_string()),
                            Some(json!({"ids": [server]}).to_string()),
                            Some(
                                json!({"fileName": "f.pdf", "contentType": "application/pdf",
                                    "content": "AAAA", "owner": server})
                                .to_string()
                            ),
                            Some(json!({"id": server}).to_string()),
                            Some(json!({server.clone(): 0}).to_string()),
                            Some(server.clone()),
                            Some(json!([server]).to_string()),
                        ],
                        conflict[4..12].to_vec()
                    );
                    assert_eq!(
                        vec![vec![Some(server.clone())]],
                        table(&path, "native_replica_dirty_statement", 1)
                    );
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_superseded_id_whose_server_record_is_absent_then_device_record_is_re_keyed()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (transaction, device) = record_naming_a_new_counterparty(&copy.token);
                    let before = row(&path, &device).unwrap();
                    let server = Uuid::new_v4().to_string();
                    let entries = entries_of(&copy.token);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {transaction.clone(): 101, server.clone(): 60},
                            "superseded": {device.clone(): server.clone()}}),
                    ));

                    assert_eq!(None, row(&path, &device));
                    let rekeyed = row(&path, &server).unwrap();
                    let mut expected = before.body.clone();
                    expected["id"] = json!(server);
                    assert_eq!(expected, rekeyed.body);
                    assert_eq!("counterparties", rekeyed.resource);
                    assert_eq!(before.rowid, rekeyed.rowid);
                    // Without the server's body, its version is not taken (R38).
                    assert_eq!(None, rekeyed.version);
                    assert_eq!(
                        json!(server),
                        transaction_of(&copy.token, &transaction)["counterpartyId"]
                    );
                    assert_eq!(0, outbox_rows(&path));
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_superseded_id_whose_server_record_is_present_then_device_record_is_removed()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (transaction, device) = record_naming_a_new_counterparty(&copy.token);
                    let server = row(&path, STORED_COUNTERPARTY).unwrap();
                    let entries = entries_of(&copy.token);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {transaction.clone(): 101, STORED_COUNTERPARTY: 80},
                            "superseded": {device.clone(): STORED_COUNTERPARTY}}),
                    ));

                    assert_eq!(None, row(&path, &device));
                    let kept = row(&path, STORED_COUNTERPARTY).unwrap();
                    assert_eq!(server.body, kept.body);
                    // Without the server's body at 80, the stored one keeps its version (R38).
                    assert_eq!(Some(START_SEQUENCE), kept.version);
                    assert_eq!(
                        json!(STORED_COUNTERPARTY),
                        transaction_of(&copy.token, &transaction)["counterpartyId"]
                    );
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_observed_superseded_counterparty_when_a_later_entry_updates_it_then_its_base_version_is_not_substituted()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (transaction, device) = record_naming_a_new_counterparty(&copy.token);
                    rename_counterparty(&copy.token, &device);
                    let server = Uuid::new_v4().to_string();
                    let entries = entries_of(&copy.token);
                    let device_row = row(&path, &device).unwrap();

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {transaction.clone(): 101, server.clone(): 55},
                            "superseded": {device.clone(): server.clone()},
                            "records": [upsert("counterparties", server_counterparty(&server),
                                55)]}),
                    ));

                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(format!("/api/counterparties/{server}"), entries[0]["route"]);
                    assert_eq!(json!({server.clone(): 0}), entries[0]["baseVersions"]);
                    assert_eq!(0, entries[0]["ifMatch"]);
                    assert_eq!(None, row(&path, &device));
                    let observed = row(&path, &server).unwrap();
                    assert_eq!("Corner Shop", observed.body["name"]);
                    assert_eq!(Some(55), observed.version);
                    // The body was carried: the device's row was removed and the server's
                    // stored as a new row, not the device's re-keyed.
                    assert_ne!(device_row.rowid, observed.rowid);
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_superseded_record_the_request_changed_without_its_body_when_a_later_entry_updates_it_then_its_version_is_neither_stored_nor_substituted()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (transaction, device) = record_naming_a_new_counterparty(&copy.token);
                    rename_counterparty(&copy.token, &device);
                    let server = Uuid::new_v4().to_string();
                    let entries = entries_of(&copy.token);
                    assert_eq!(json!({device.clone(): 0}), entries[1]["baseVersions"]);
                    let device_row = row(&path, &device).unwrap();

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {transaction.clone(): 101, server.clone(): 55},
                            "superseded": {device.clone(): server.clone()}}),
                    ));

                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(format!("/api/counterparties/{server}"), entries[0]["route"]);
                    // The device never held the server's body at 55: a version without its
                    // body is never taken, so the rename is refused rather than applied over
                    // a body this device has not seen.
                    assert_eq!(json!({server.clone(): 0}), entries[0]["baseVersions"]);
                    assert_eq!(0, entries[0]["ifMatch"]);
                    let rekeyed = row(&path, &server).unwrap();
                    assert_eq!(device_row.rowid, rekeyed.rowid);
                    assert_eq!(None, rekeyed.version);
                    // The write's own records still take theirs.
                    assert_eq!(Some(101), version_of(&path, &transaction));
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                /// The fixture's open statement of its `Mastercard` (cycle 2026-08-06 to
                /// 2026-09-05).
                const OPEN_STATEMENT: &str = "00000007-0000-4000-8000-000000000002";
                const MASTERCARD: &str = "00000006-0000-4000-8000-000000000002";
                /// The fixture's category `Salary`.
                const SALARY: &str = "00000002-0000-4000-8000-000000000003";
                /// A fixture transaction in `Groceries` besides [`FIXTURE_TRANSACTION`].
                const OTHER_GROCERIES: &str = "00000011-0000-4000-8000-000000000005";

                /// Charges the fixture's `Mastercard` in its open statement's cycle, then
                /// closes that statement: answers the charge's id. The charge's entry writes
                /// the statement without targeting it; the close targets it.
                fn charge_then_close_the_open_statement(token: &str) -> String {
                    let purchase =
                        charge(token, MASTERCARD, FIXTURE_CATEGORY, 1, "80", "2026-08-20");
                    assert_eq!(
                        json!(OPEN_STATEMENT),
                        transaction_of(token, &purchase)["statementId"]
                    );
                    let closed = call(
                        fortuna_api_statements_by_id_close_post,
                        &routed(token, OPEN_STATEMENT),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, closed.status, "{}", closed.body);
                    let entries = entries_of(token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    assert_eq!(START_SEQUENCE, entries[1]["ifMatch"]);
                    purchase
                }

                /// The server's open statement after the charge: its totals moved.
                fn server_open_statement() -> Value {
                    let mut statement = record_of("credit-card-statements", OPEN_STATEMENT);
                    statement["purchaseTotal"] = json!("80.0");
                    statement["amountDue"] = json!("80.0");
                    statement["updatedAt"] = json!("2026-12-20T10:00:00+00:00");
                    statement
                }

                #[test]
                fn given_card_charge_whose_statement_version_comes_without_its_body_when_settled_then_the_statement_keeps_its_version_and_a_queued_close_its_base()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let purchase = charge_then_close_the_open_statement(&copy.token);
                    let entries = entries_of(&copy.token);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {purchase.clone(): 101, OPEN_STATEMENT: 102}}),
                    ));

                    assert_eq!(Some(101), version_of(&path, &purchase));
                    assert_eq!(Some(START_SEQUENCE), version_of(&path, OPEN_STATEMENT));
                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(
                        json!({OPEN_STATEMENT: START_SEQUENCE}),
                        entries[0]["baseVersions"]
                    );
                    assert_eq!(START_SEQUENCE, entries[0]["ifMatch"]);
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_card_charge_whose_statement_body_comes_in_records_when_settled_then_the_statement_takes_that_body_and_version_and_a_queued_close_keeps_its_base()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let purchase = charge_then_close_the_open_statement(&copy.token);
                    let entries = entries_of(&copy.token);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {purchase.clone(): 101, OPEN_STATEMENT: 102},
                            "records": [upsert("credit-card-statements",
                                server_open_statement(), 102)]}),
                    ));

                    assert_eq!(Some(101), version_of(&path, &purchase));
                    let statement = row(&path, OPEN_STATEMENT).unwrap();
                    assert_eq!(Some(102), statement.version);
                    assert_eq!("2026-12-20T10:00:00+00:00", statement.updated_at);
                    // The close was made against the device's statement, not the server's:
                    // records are never substituted (R37), so the server judges it.
                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(
                        json!({OPEN_STATEMENT: START_SEQUENCE}),
                        entries[0]["baseVersions"]
                    );
                    assert_eq!(START_SEQUENCE, entries[0]["ifMatch"]);
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                /// Reassigns `Groceries` to `Salary`, then edits [`FIXTURE_TRANSACTION`], which
                /// the reassignment moved. The reassignment targets the category.
                fn reassign_then_edit_a_moved_transaction(token: &str) {
                    let moved = call(
                        fortuna_api_categories_by_id_reassign_post,
                        &json!({"token": token, "route": {"id": FIXTURE_CATEGORY},
                            "body": {"targetCategoryId": SALARY}})
                        .to_string(),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, moved.status, "{}", moved.body);
                    assert_eq!(
                        json!(SALARY),
                        transaction_of(token, FIXTURE_TRANSACTION)["categoryId"]
                    );
                    let edited = write_as(
                        fortuna_api_transactions_by_id_put,
                        token,
                        json!({"id": FIXTURE_TRANSACTION}),
                        json!({"direction": 1, "amount": "43", "occurredOn": "2026-07-28",
                            "categoryId": SALARY, "description": "Weekly market, edited"}),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, edited.status, "{}", edited.body);
                    let entries = entries_of(token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    assert_eq!(START_SEQUENCE, entries[1]["ifMatch"]);
                }

                /// The server's `id` after the reassignment: in `Salary`.
                fn server_moved(id: &str) -> Value {
                    let mut transaction = record_of("transactions", id);
                    transaction["categoryId"] = json!(SALARY);
                    transaction["updatedAt"] = json!("2026-12-20T10:00:00+00:00");
                    transaction
                }

                #[test]
                fn given_reassignment_reporting_moved_versions_without_bodies_when_settled_then_none_is_taken_and_a_queued_edit_keeps_its_if_match()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    reassign_then_edit_a_moved_transaction(&copy.token);
                    let entries = entries_of(&copy.token);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {FIXTURE_CATEGORY: 109, FIXTURE_TRANSACTION: 110,
                            OTHER_GROCERIES: 111}}),
                    ));

                    // The target takes its version; the moved records keep theirs.
                    assert_eq!(Some(109), version_of(&path, FIXTURE_CATEGORY));
                    assert_eq!(Some(START_SEQUENCE), version_of(&path, FIXTURE_TRANSACTION));
                    assert_eq!(Some(START_SEQUENCE), version_of(&path, OTHER_GROCERIES));
                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(
                        json!({FIXTURE_TRANSACTION: START_SEQUENCE}),
                        entries[0]["baseVersions"]
                    );
                    assert_eq!(START_SEQUENCE, entries[0]["ifMatch"]);
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_reassignment_with_the_moved_bodies_in_records_when_settled_then_they_take_those_bodies_and_versions_and_a_queued_edit_keeps_its_if_match()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    reassign_then_edit_a_moved_transaction(&copy.token);
                    let entries = entries_of(&copy.token);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {FIXTURE_CATEGORY: 109, FIXTURE_TRANSACTION: 110,
                            OTHER_GROCERIES: 111},
                            "records": [
                                upsert("transactions", server_moved(FIXTURE_TRANSACTION), 110),
                                upsert("transactions", server_moved(OTHER_GROCERIES), 111)]}),
                    ));

                    assert_eq!(Some(109), version_of(&path, FIXTURE_CATEGORY));
                    for (id, version) in [(FIXTURE_TRANSACTION, 110), (OTHER_GROCERIES, 111)] {
                        let moved = row(&path, id).unwrap();
                        assert_eq!(Some(version), moved.version, "{id}");
                        assert_eq!(json!(SALARY), moved.body["categoryId"], "{id}");
                        assert_eq!("2026-12-20T10:00:00+00:00", moved.updated_at, "{id}");
                    }
                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(
                        json!({FIXTURE_TRANSACTION: START_SEQUENCE}),
                        entries[0]["baseVersions"]
                    );
                    assert_eq!(START_SEQUENCE, entries[0]["ifMatch"]);
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                /// Creates an account offline and renames it: answers the account's id and the
                /// entries, the rename queued against the device's own creation body (base 0).
                fn create_then_rename_an_account(token: &str) -> (String, Vec<Value>) {
                    let account = created_id(&write_as(
                        fortuna_api_accounts_post,
                        token,
                        json!({}),
                        new_account(),
                    ));
                    let renamed = rename_account(token, &account);
                    assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
                    let entries = entries_of(token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    assert_eq!(json!({account.clone(): 0}), entries[1]["baseVersions"]);
                    assert_eq!(0, entries[1]["ifMatch"]);
                    (account, entries)
                }

                /// The server's account `id`, which another write has changed since this
                /// device created it.
                fn server_account(id: &str) -> Value {
                    let mut account = record_of("financial-accounts", FIXTURE_ACCOUNT);
                    account["publicId"] = json!(id);
                    account["name"] = json!("Changed elsewhere");
                    account["updatedAt"] = json!("2026-12-20T10:00:00+00:00");
                    account
                }

                #[test]
                fn given_observed_assigned_id_with_its_body_when_settled_then_stored_but_not_substituted()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (account, entries) = create_then_rename_an_account(&copy.token);

                    // The server reports the created id as observed (a repeat, or a crash-rule
                    // answer whose record a later write took): the app read its body (R41).
                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {account.clone(): 90},
                            "records": [upsert("financial-accounts",
                                server_account(&account), 90)]}),
                    ));

                    let stored = row(&path, &account).unwrap();
                    assert_eq!(Some(90), stored.version);
                    assert_eq!("Changed elsewhere", stored.body["name"]);
                    assert_eq!("2026-12-20T10:00:00+00:00", stored.updated_at);
                    // The rename was made against the device's creation body, not the
                    // server's: records are never substituted (R38a), so the server judges it.
                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(json!({account.clone(): 0}), entries[0]["baseVersions"]);
                    assert_eq!(0, entries[0]["ifMatch"]);
                    stop();
                    let _ = std::fs::remove_file(path);

                    // The contrast: without its body the core takes the id as created by this
                    // write and substitutes its version, which for an observed id would put
                    // the rename over a body this device has not seen.
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (account, entries) = create_then_rename_an_account(&copy.token);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {account.clone(): 90}}),
                    ));

                    assert_eq!(Some(90), version_of(&path, &account));
                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(json!({account.clone(): 90}), entries[0]["baseVersions"]);
                    assert_eq!(90, entries[0]["ifMatch"]);
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_entry_whose_assigned_id_the_settlement_neither_versions_nor_supersedes_then_that_id_is_dropped()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (transaction, device) = record_naming_a_new_counterparty(&copy.token);
                    let entries = entries_of(&copy.token);

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {transaction.clone(): 101}}),
                    ));

                    assert_eq!(None, row(&path, &device));
                    assert_eq!(Some(101), version_of(&path, &transaction));
                    assert_eq!(0, outbox_rows(&path));
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_statement_settle_leaving_a_carry_when_versions_name_the_carry_statement_then_it_is_kept()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let card = create_card(&copy.token, "BRL");
                    let purchase =
                        charge(&copy.token, &card, FIXTURE_CATEGORY, 1, "300", "2026-01-01");
                    let statement = transaction_of(&copy.token, &purchase)["statementId"]
                        .as_str()
                        .unwrap()
                        .to_owned();
                    let closed = call(
                        fortuna_api_statements_by_id_close_post,
                        &routed(&copy.token, &statement),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, closed.status, "{}", closed.body);
                    let settled = settle(
                        &copy.token,
                        &statement,
                        json!({"financialAccountId": FIXTURE_ACCOUNT, "amount": "100",
                            "paymentDate": "2026-01-10"}),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, settled.status, "{}", settled.body);
                    let entries = entries_of(&copy.token);
                    let entry = entries.last().unwrap();
                    let assigned = entry["assignedIds"].as_object().unwrap();
                    let (_, carry) = assigned
                        .iter()
                        .find(|(role, _)| role.starts_with(&format!("statement:{card}:")))
                        .unwrap_or_else(|| panic!("{entry}"));
                    let carry = carry.as_str().unwrap().to_owned();
                    assert!(row(&path, &carry).is_some());
                    let versions: serde_json::Map<String, Value> = assigned
                        .values()
                        .map(|id| (id.as_str().unwrap().to_owned(), json!(130)))
                        .collect();

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(entry),
                        json!({"versions": versions}),
                    ));

                    let kept = row(&path, &carry).unwrap();
                    assert_eq!("statements", kept.resource);
                    assert_eq!(Some(130), kept.version);
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_settlement_with_a_range_or_unknown_key_then_400_and_nothing_changes() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = created_id(&write_as(
                        fortuna_api_accounts_post,
                        &copy.token,
                        json!({}),
                        new_account(),
                    ));
                    let entries = entries_of(&copy.token);
                    let before = everything(&path);

                    for settlement in [
                        json!({"versions": {account.clone(): 101},
                            "range": {"after": "c-1", "through": 120}}),
                        json!({"versions": {account.clone(): 101}, "observed": []}),
                    ] {
                        let refused =
                            settle_outbox(&copy.token, sequence_of(&entries[0]), settlement);

                        assert_eq!(
                            FORTUNA_STATUS_BAD_REQUEST, refused.status,
                            "{}",
                            refused.body
                        );
                        assert_eq!(false, body_of(&refused)["success"]);
                        assert_eq!(before, everything(&path));
                    }
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_malformed_versions_then_400_and_nothing_changes() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = created_id(&write_as(
                        fortuna_api_accounts_post,
                        &copy.token,
                        json!({}),
                        new_account(),
                    ));
                    let entries = entries_of(&copy.token);
                    let before = everything(&path);

                    for settlement in [
                        json!({"versions": {"not-a-guid": 101}}),
                        json!({"versions": {account.clone(): "101"}}),
                        json!({"versions": {account.clone(): 0}}),
                        json!({"versions": {account.clone(): -4}}),
                        json!({"versions": {account.clone(): 1.5}}),
                        json!({"versions": [account.clone()]}),
                        json!({"versions": {account.clone(): 101}, "purged": ["nope"]}),
                        json!({"versions": {account.clone(): 101},
                            "superseded": {account.clone(): 7}}),
                        json!(null),
                    ] {
                        let refused =
                            settle_outbox(&copy.token, sequence_of(&entries[0]), settlement);

                        assert_eq!(
                            FORTUNA_STATUS_BAD_REQUEST, refused.status,
                            "{}",
                            refused.body
                        );
                        assert_eq!(before, everything(&path));
                    }
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_settlement_whose_record_is_refused_then_400_naming_it_and_nothing_changes()
                {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (transaction, device) = record_naming_a_new_counterparty(&copy.token);
                    let entries = entries_of(&copy.token);
                    let before = everything(&path);
                    let mut refused_record = upsert("tags", record_of("tags", TAG), 140);
                    refused_record["resource"] = json!("import-jobs");

                    let refused = settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {transaction.clone(): 101},
                            "superseded": {device.clone(): Uuid::new_v4().to_string()},
                            "purged": [OTHER_TAG],
                            "records": [refused_record]}),
                    );

                    assert_eq!(
                        FORTUNA_STATUS_BAD_REQUEST, refused.status,
                        "{}",
                        refused.body
                    );
                    assert!(
                        body_of(&refused)["errors"][0]
                            .as_str()
                            .unwrap()
                            .contains("Change 140"),
                        "{}",
                        refused.body
                    );
                    assert_eq!(before, everything(&path));
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_purged_ids_then_rows_are_removed() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = created_id(&write_as(
                        fortuna_api_accounts_post,
                        &copy.token,
                        json!({}),
                        new_account(),
                    ));
                    let entries = entries_of(&copy.token);
                    let due_before = crate::operation::value_decimal(
                        &statement_of(&copy.token, STATEMENT)["amountDue"],
                    )
                    .unwrap();

                    assert_applied(&settle_outbox(
                        &copy.token,
                        sequence_of(&entries[0]),
                        json!({"versions": {account.clone(): 101},
                            "purged": [OTHER_TAG, CHARGE.to_uppercase()]}),
                    ));

                    assert_eq!(None, row(&path, OTHER_TAG));
                    assert_eq!(None, row(&path, CHARGE));
                    assert_eq!(Some(101), version_of(&path, &account));
                    // The statement the purged charge belonged to keeps the server's figures.
                    assert_eq!(
                        due_before,
                        crate::operation::value_decimal(
                            &statement_of(&copy.token, STATEMENT)["amountDue"]
                        )
                        .unwrap()
                    );
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_unknown_sequence_then_404() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = created_id(&write_as(
                        fortuna_api_accounts_post,
                        &copy.token,
                        json!({}),
                        new_account(),
                    ));
                    let before = everything(&path);

                    for sequence in [json!(999), json!("999"), json!("first"), Value::Null] {
                        let missing = settle_outbox(
                            &copy.token,
                            sequence,
                            json!({"versions": {account.clone(): 101}}),
                        );

                        assert_eq!(FORTUNA_STATUS_NOT_FOUND, missing.status, "{}", missing.body);
                        assert_eq!(json!([ENTRY_NOT_FOUND]), body_of(&missing)["errors"]);
                        assert_eq!(before, everything(&path));
                    }
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_core_without_copy_or_foreign_token_when_settled_then_409_or_401() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let token = create_local_user(&path);

                    assert_refused(
                        &settle_outbox(&token, json!(1), json!({})),
                        FORTUNA_STATUS_CONFLICT,
                        "not-a-replica",
                        NOT_A_REPLICA_MESSAGE,
                    );
                    stop();
                    let _ = std::fs::remove_file(&path);
                    let path = temp_database();
                    start_copy(&path);
                    assert_eq!(
                        FORTUNA_STATUS_UNAUTHORIZED,
                        settle_outbox("nobody", json!(1), json!({})).status
                    );
                    stop();
                    let _ = std::fs::remove_file(path);
                }
            }

            // Refusing an entry and its dependants, and the conflict list (Task 8).

            mod refusal {
                use std::collections::{BTreeMap, BTreeSet};

                use super::*;

                const ENTRY_NOT_FOUND: &str = "The outbox entry was not found.";
                const CONFLICT_NOT_FOUND: &str = "The conflict was not found.";
                const DEPENDS_ON_REFUSED: &str = "depends-on-refused-change";
                const DEPENDS_ON_REFUSED_MESSAGE: &str = "depends on a refused change";
                /// The fixture's counterparties `Corner Market` and `Employer Inc`.
                const CORNER_MARKET: &str = "00000004-0000-4000-8000-000000000001";
                const EMPLOYER: &str = "00000004-0000-4000-8000-000000000002";
                /// The fixture's transaction `September rent`: no tags, not reconciled.
                const RENT_PAYMENT: &str = "00000011-0000-4000-8000-000000000006";
                /// The fixture's monthly rule `Rent` and an occurrence it recorded.
                const RENT_RULE: &str = "00000014-0000-4000-8000-000000000001";
                const RENT_OCCURRENCE: &str = "00000011-0000-4000-8000-000000000016";
                /// The keys every listed entry carries (contract section 4, `Entry`).
                const ENTRY_KEYS: [&str; 11] = [
                    "sequence",
                    "replayId",
                    "method",
                    "route",
                    "query",
                    "body",
                    "upload",
                    "assignedIds",
                    "baseVersions",
                    "ifMatch",
                    "madeAt",
                ];

                fn changed_since() -> Value {
                    json!({"status": 412, "code": "changed-since",
                        "message": "The record changed on the server."})
                }

                fn outbox_tail(token: &str) -> Value {
                    let summary = state(token);
                    assert_eq!(FORTUNA_STATUS_OK, summary.status, "{}", summary.body);
                    body_of(&summary)["data"]["outboxTail"].clone()
                }

                #[test]
                fn given_a_new_copy_when_state_is_read_then_outbox_tail_is_zero() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);

                    assert_eq!(json!(0), outbox_tail(&copy.token));
                    end(path);
                }

                #[test]
                fn given_two_writes_one_settled_when_state_is_read_then_outbox_tail_is_the_second_sequence()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = created_id(&write_as(
                        fortuna_api_accounts_post,
                        &copy.token,
                        json!({}),
                        new_account(),
                    ));
                    edit(&copy.token, RENT_PAYMENT);
                    let entries = entries_of(&copy.token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    let settled = call(
                        fortuna_replica_settle,
                        &json!({"token": copy.token, "route": {"sequence": entries[0]["sequence"]},
                            "body": {"versions": {account.clone(): 101}, "purged": [],
                                "superseded": {}, "records": []}})
                        .to_string(),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, settled.status, "{}", settled.body);

                    assert_eq!(entries[1]["sequence"], outbox_tail(&copy.token));
                    assert_eq!(1, entries_of(&copy.token).len());
                    end(path);
                }

                #[test]
                fn given_an_entry_refused_into_the_conflicts_when_state_is_read_then_outbox_tail_is_unchanged()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit(&copy.token, RENT_PAYMENT);
                    let entries = entries_of(&copy.token);
                    let before = outbox_tail(&copy.token);
                    assert_eq!(entries[0]["sequence"], before);

                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));

                    assert!(entries_of(&copy.token).is_empty());
                    assert_eq!(before, outbox_tail(&copy.token));
                    end(path);
                }

                fn refuse(token: &str, sequence: &Value, refusal: Value) -> Response {
                    call(
                        fortuna_replica_refuse,
                        &json!({"token": token, "route": {"sequence": sequence},
                            "body": refusal})
                        .to_string(),
                    )
                }

                /// The ids a successful refusal answered, in its order.
                fn refused_ids(response: &Response) -> Vec<String> {
                    assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
                    let body = body_of(response);
                    assert_eq!(true, body["success"], "{}", response.body);
                    body["data"]["ids"]
                        .as_array()
                        .unwrap_or_else(|| panic!("{}", response.body))
                        .iter()
                        .map(|id| id.as_str().unwrap().to_owned())
                        .collect()
                }

                fn list_conflicts(token: &str) -> Response {
                    call(
                        fortuna_replica_conflicts,
                        &json!({"token": token}).to_string(),
                    )
                }

                fn conflicts_of(token: &str) -> Vec<Value> {
                    let listed = list_conflicts(token);
                    assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
                    body_of(&listed)["data"]["conflicts"]
                        .as_array()
                        .unwrap_or_else(|| panic!("{}", listed.body))
                        .clone()
                }

                fn discard(token: &str, id: &str) -> Response {
                    call(
                        fortuna_replica_discard,
                        &json!({"token": token, "route": {"id": id}}).to_string(),
                    )
                }

                fn refused_again(token: &str, id: &str, refusal: Value) -> Response {
                    call(
                        fortuna_replica_conflict_refused,
                        &json!({"token": token, "route": {"id": id}, "body": refusal}).to_string(),
                    )
                }

                fn assert_no_content(response: &Response) {
                    assert_eq!(
                        FORTUNA_STATUS_NO_CONTENT, response.status,
                        "{}",
                        response.body
                    );
                    let body = body_of(response);
                    assert_eq!(Value::Null, body["data"], "{}", response.body);
                    assert_eq!(true, body["success"]);
                }

                fn assert_not_found(response: &Response, message: &str) {
                    assert_eq!(
                        FORTUNA_STATUS_NOT_FOUND, response.status,
                        "{}",
                        response.body
                    );
                    assert_eq!(json!([message]), body_of(response)["errors"]);
                }

                fn summary_of(token: &str) -> Value {
                    let summary = state(token);
                    assert_eq!(FORTUNA_STATUS_OK, summary.status, "{}", summary.body);
                    body_of(&summary)["data"].clone()
                }

                /// What `entry` touched and assigned, read from its raw outbox row: the ids its
                /// refusal answers.
                fn ids_of(path: &Path, entry: &Value) -> BTreeSet<String> {
                    let (touched, assigned): (String, String) = Connection::open(path)
                        .unwrap()
                        .query_row(
                            "SELECT touched_json, assigned_ids_json FROM native_replica_outbox
                             WHERE sequence = ?1",
                            [entry["sequence"].as_i64().unwrap()],
                            |row| Ok((row.get(0)?, row.get(1)?)),
                        )
                        .unwrap();
                    serde_json::from_str::<Vec<String>>(&touched)
                        .unwrap()
                        .into_iter()
                        .chain(
                            serde_json::from_str::<BTreeMap<String, String>>(&assigned)
                                .unwrap()
                                .into_values(),
                        )
                        .collect()
                }

                fn sorted(ids: BTreeSet<String>) -> Vec<String> {
                    ids.into_iter().collect()
                }

                /// Every raw row of `table`, each column as written.
                fn dump(path: &Path, table: &str) -> Vec<Vec<String>> {
                    let connection = Connection::open(path).unwrap();
                    let mut statement = connection
                        .prepare(&format!("SELECT * FROM {table} ORDER BY 1"))
                        .unwrap();
                    let columns = statement.column_count();
                    statement
                        .query_map([], |row| {
                            (0..columns)
                                .map(|index| Ok(format!("{:?}", row.get_ref(index)?)))
                                .collect::<rusqlite::Result<Vec<_>>>()
                        })
                        .unwrap()
                        .collect::<rusqlite::Result<_>>()
                        .unwrap()
                }

                /// The records, the outbox, the conflicts, the ids to refresh and the audit
                /// trail, every raw row.
                fn everything(path: &Path) -> Vec<Vec<Vec<String>>> {
                    [
                        "native_offline_record",
                        "native_replica_outbox",
                        "native_replica_conflict",
                        "native_replica_refresh",
                        "native_audit_entry",
                    ]
                    .iter()
                    .map(|table| dump(path, table))
                    .collect()
                }

                /// The records and the outbox, every raw row.
                fn records_and_outbox(path: &Path) -> Vec<Vec<Vec<String>>> {
                    ["native_offline_record", "native_replica_outbox"]
                        .iter()
                        .map(|table| dump(path, table))
                        .collect()
                }

                fn create_account(token: &str) -> String {
                    created_id(&write_as(
                        fortuna_api_accounts_post,
                        token,
                        json!({}),
                        new_account(),
                    ))
                }

                fn create_transaction_in(token: &str, account: &str) -> String {
                    created_id(&write_as(
                        fortuna_api_transactions_post,
                        token,
                        json!({}),
                        json!({"occurredOn": "2026-01-10", "amount": "50.00", "direction": 1,
                            "financialAccountId": account, "categoryId": FIXTURE_CATEGORY,
                            "description": "Groceries"}),
                    ))
                }

                /// Edits the transaction `id`'s amount and description; the body names no
                /// account.
                fn edit(token: &str, id: &str) {
                    let updated = write_as(
                        fortuna_api_transactions_by_id_put,
                        token,
                        json!({"id": id}),
                        json!({"direction": 1, "amount": "43", "occurredOn": "2026-07-28",
                            "categoryId": FIXTURE_CATEGORY, "description": "Edited"}),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, updated.status, "{}", updated.body);
                }

                /// Merges `Corner Market` into `Employer Inc`: it reassigns the fixture's
                /// transaction and the rule `Rent`, which neither its route nor its body names.
                fn merge_corner_market(token: &str) {
                    let merged = write_as(
                        fortuna_api_counterparties_by_id_merge_post,
                        token,
                        json!({"id": CORNER_MARKET}),
                        json!({"targetId": EMPLOYER}),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, merged.status, "{}", merged.body);
                }

                fn end(path: PathBuf) {
                    stop();
                    let _ = std::fs::remove_file(path);
                }

                #[test]
                fn given_refused_account_create_then_it_and_a_later_transaction_in_it_move_and_ids_cover_both()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = create_account(&copy.token);
                    let transaction = create_transaction_in(&copy.token, &account);
                    let entries = entries_of(&copy.token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    let expected: BTreeSet<String> = ids_of(&path, &entries[0])
                        .union(&ids_of(&path, &entries[1]))
                        .cloned()
                        .collect();
                    let records_before = dump(&path, "native_offline_record");

                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        json!({"status": 422, "code": "account-invalid",
                            "message": "The account is invalid."}),
                    ));

                    assert!(ids.contains(&account), "{ids:?}");
                    assert!(ids.contains(&transaction), "{ids:?}");
                    assert_eq!(sorted(expected), ids);
                    assert!(entries_of(&copy.token).is_empty());
                    let conflicts = conflicts_of(&copy.token);
                    assert_eq!(2, conflicts.len(), "{conflicts:?}");
                    assert_eq!(
                        (
                            &entries[0]["sequence"],
                            &json!(422),
                            &json!("account-invalid"),
                            &json!("The account is invalid."),
                            &Value::Null
                        ),
                        (
                            &conflicts[0]["sequence"],
                            &conflicts[0]["status"],
                            &conflicts[0]["code"],
                            &conflicts[0]["message"],
                            &conflicts[0]["dependsOn"]
                        )
                    );
                    assert_eq!(
                        (
                            &entries[1]["sequence"],
                            &json!(422),
                            &json!(DEPENDS_ON_REFUSED),
                            &json!(DEPENDS_ON_REFUSED_MESSAGE),
                            &entries[0]["sequence"]
                        ),
                        (
                            &conflicts[1]["sequence"],
                            &conflicts[1]["status"],
                            &conflicts[1]["code"],
                            &conflicts[1]["message"],
                            &conflicts[1]["dependsOn"]
                        )
                    );
                    assert_eq!(json!(ids), summary_of(&copy.token)["toRefresh"]);
                    // Refusing moves entries: the records stay as they are until `records`.
                    assert_eq!(records_before, dump(&path, "native_offline_record"));
                    end(path);
                }

                #[test]
                fn given_refused_update_then_a_later_tag_add_on_the_same_transaction_moves_by_route()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit(&copy.token, RENT_PAYMENT);
                    let tagged = write_as(
                        fortuna_api_transactions_by_id_tags_by_tag_id_post,
                        &copy.token,
                        json!({"id": RENT_PAYMENT, "tagId": TAG}),
                        Value::Null,
                    );
                    assert_eq!(true, body_of(&tagged)["success"], "{}", tagged.body);
                    let entries = entries_of(&copy.token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    assert!(
                        entries[1]["route"].as_str().unwrap().contains(RENT_PAYMENT),
                        "{entries:?}"
                    );

                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));

                    assert!(ids.contains(&RENT_PAYMENT.to_owned()), "{ids:?}");
                    assert!(entries_of(&copy.token).is_empty());
                    let conflicts = conflicts_of(&copy.token);
                    assert_eq!(2, conflicts.len(), "{conflicts:?}");
                    assert_eq!(entries[1]["route"], conflicts[1]["route"]);
                    assert_eq!(entries[0]["sequence"], conflicts[1]["dependsOn"]);
                    assert_eq!(json!(DEPENDS_ON_REFUSED), conflicts[1]["code"]);
                    assert_eq!(json!(412), conflicts[1]["status"]);
                    end(path);
                }

                #[test]
                fn given_chain_a_b_c_where_c_names_only_b_then_all_three_move_and_c_depends_on_b() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = create_account(&copy.token);
                    let transaction = create_transaction_in(&copy.token, &account);
                    edit(&copy.token, &transaction);
                    let entries = entries_of(&copy.token);
                    assert_eq!(3, entries.len(), "{entries:?}");
                    // c names b's transaction, never a's account.
                    assert!(
                        !entries[2].to_string().contains(&account),
                        "{:?}",
                        entries[2]
                    );
                    assert!(!ids_of(&path, &entries[2]).contains(&account));
                    let expected: BTreeSet<String> = entries
                        .iter()
                        .flat_map(|entry| ids_of(&path, entry))
                        .collect();

                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));

                    assert_eq!(sorted(expected), ids);
                    assert!(entries_of(&copy.token).is_empty());
                    let conflicts = conflicts_of(&copy.token);
                    let depends_on: Vec<&Value> = conflicts
                        .iter()
                        .map(|conflict| &conflict["dependsOn"])
                        .collect();
                    assert_eq!(
                        vec![
                            &Value::Null,
                            &entries[0]["sequence"],
                            &entries[1]["sequence"]
                        ],
                        depends_on
                    );
                    end(path);
                }

                #[test]
                fn given_unrelated_later_entry_then_it_stays_pending() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = create_account(&copy.token);
                    edit_transaction(&copy.token);
                    let entries = entries_of(&copy.token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    let expected = ids_of(&path, &entries[0]);

                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));

                    assert_eq!(vec![account], ids);
                    assert_eq!(sorted(expected), ids);
                    assert_eq!(vec![entries[1].clone()], entries_of(&copy.token));
                    assert_eq!(1, conflicts_of(&copy.token).len());
                    end(path);
                }

                #[test]
                fn given_later_entry_that_only_touched_a_refused_record_then_it_moves() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit_transaction(&copy.token);
                    merge_corner_market(&copy.token);
                    let entries = entries_of(&copy.token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    // The merge names only the counterparties; it touched the transaction.
                    assert!(
                        !entries[1].to_string().contains(TRANSACTION),
                        "{:?}",
                        entries[1]
                    );
                    assert!(ids_of(&path, &entries[1]).contains(TRANSACTION));
                    let expected: BTreeSet<String> = entries
                        .iter()
                        .flat_map(|entry| ids_of(&path, entry))
                        .collect();

                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));

                    assert_eq!(sorted(expected), ids);
                    assert!(ids.contains(&RENT_RULE.to_owned()), "{ids:?}");
                    assert!(entries_of(&copy.token).is_empty());
                    let conflicts = conflicts_of(&copy.token);
                    assert_eq!(2, conflicts.len(), "{conflicts:?}");
                    assert_eq!(entries[0]["sequence"], conflicts[1]["dependsOn"]);
                    end(path);
                }

                #[test]
                fn given_refuse_repeated_for_a_moved_sequence_then_same_ids_and_nothing_changes() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = create_account(&copy.token);
                    create_transaction_in(&copy.token, &account);
                    let renamed = rename_account(&copy.token, FIXTURE_ACCOUNT);
                    assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
                    let entries = entries_of(&copy.token);
                    assert_eq!(3, entries.len(), "{entries:?}");
                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    let before = everything(&path);

                    let again = refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        json!({"status": 500, "code": null, "message": "Another answer."}),
                    );

                    assert_eq!(ids, refused_ids(&again));
                    assert_eq!(before, everything(&path));
                    // The unrelated entry is still pending, and still refusable on its own.
                    assert_eq!(vec![entries[2].clone()], entries_of(&copy.token));
                    end(path);
                }

                #[test]
                fn given_unknown_sequence_when_refused_then_404_and_nothing_changes() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    create_account(&copy.token);
                    let before = everything(&path);

                    for sequence in [json!(999), json!("999"), json!("first"), Value::Null] {
                        let missing = refuse(&copy.token, &sequence, changed_since());

                        assert_not_found(&missing, ENTRY_NOT_FOUND);
                        assert_eq!(before, everything(&path));
                    }
                    end(path);
                }

                #[test]
                fn given_refusal_interrupted_before_records_when_the_core_restarts_then_to_refresh_still_lists_its_ids()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let account = create_account(&copy.token);
                    let transaction = create_transaction_in(&copy.token, &account);
                    let entries = entries_of(&copy.token);
                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));

                    stop();
                    assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
                    let opened = open(&copy.key);
                    assert_eq!(FORTUNA_STATUS_OK, opened.status, "{}", opened.body);
                    let token = token_from(&opened);

                    assert_eq!(json!(ids), summary_of(&token)["toRefresh"]);
                    // The server never kept them: `GET /api/sync/records` answers each as a
                    // purge without a resource.
                    let purges = ids
                        .iter()
                        .map(|id| {
                            json!({"sequence": 0, "resource": null, "id": id, "kind": "purge",
                                "version": 0, "record": null})
                        })
                        .collect();
                    assert_applied(&apply_records(&token, purges));
                    assert_eq!(json!([]), summary_of(&token)["toRefresh"]);
                    assert_eq!(None, row(&path, &account));
                    assert_eq!(None, row(&path, &transaction));
                    end(path);
                }

                #[test]
                fn given_refused_then_records_applied_then_local_state_is_the_servers_and_outbox_has_the_rest()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit_transaction(&copy.token);
                    create_account(&copy.token);
                    let entries = entries_of(&copy.token);
                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    assert_eq!(vec![TRANSACTION.to_owned()], ids);
                    let mut server = record_of("transactions", TRANSACTION);
                    server["description"] = json!("The server's");

                    let applied =
                        apply_records(&copy.token, vec![upsert("transactions", server, 130)]);

                    assert_applied(&applied);
                    let stored = row(&path, TRANSACTION).unwrap();
                    assert_eq!("The server's", stored.body["description"]);
                    assert_eq!(Some(130), stored.version);
                    assert_eq!(vec![entries[1].clone()], entries_of(&copy.token));
                    assert_eq!(json!([]), summary_of(&copy.token)["toRefresh"]);
                    end(path);
                }

                /// The fixture as a local copy's archive with one rule that materializes: `Rent`,
                /// monthly from 2026-07-27 (recorded), ending on 2026-09-30, so it records
                /// 2026-08-27 and 2026-09-27; the card's yearly rule is deleted.
                fn rent_archive() -> Vec<u8> {
                    let mut files = entries(&archive_with_cursor("c-1", 77));
                    let name = "data/recurring-transactions.json";
                    let mut document = json_of(&files, name);
                    for rule in document["records"].as_array_mut().unwrap() {
                        if rule["publicId"] == RENT_RULE {
                            rule["endsOn"] = json!("2026-09-30");
                        } else {
                            rule["isDeleted"] = json!(true);
                        }
                    }
                    files.insert(
                        name.to_owned(),
                        serde_json::to_vec_pretty(&document).unwrap(),
                    );
                    zip_of(&files)
                }

                #[test]
                fn given_refused_materialize_entry_then_ids_cover_every_occurrence_and_records_restore_the_servers()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    assert_eq!(FORTUNA_STATUS_OK, initialize(&path, true).status);
                    let copy = start_copy_of(&rent_archive());
                    let materialized = write_as(
                        fortuna_api_recurring_transactions_materialize_post,
                        &copy.token,
                        json!({}),
                        json!({}),
                    );
                    assert_eq!(
                        FORTUNA_STATUS_OK, materialized.status,
                        "{}",
                        materialized.body
                    );
                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    let occurrence = |date: &str| {
                        entries[0]["assignedIds"][format!("occurrence:{RENT_RULE}:{date}")]
                            .as_str()
                            .unwrap_or_else(|| panic!("{entries:?}"))
                            .to_owned()
                    };
                    let (committed, uncommitted) =
                        (occurrence("2026-08-27"), occurrence("2026-09-27"));
                    let expected = ids_of(&path, &entries[0]);

                    let ids = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        json!({"status": 409, "code": null,
                            "message": "The materialization was interrupted."}),
                    ));

                    assert_eq!(sorted(expected), ids);
                    for id in [&committed, &uncommitted, &RENT_RULE.to_owned()] {
                        assert!(ids.contains(id), "{id} not in {ids:?}");
                    }
                    // The server committed the first occurrence before it stopped: the app's
                    // `GET /api/sync/records` answers it and the rule's marker, and the second
                    // occurrence as a purge without a resource.
                    let mut rule = record_of("recurring-transactions", RENT_RULE);
                    rule["endsOn"] = json!("2026-09-30");
                    rule["lastMaterializedOn"] = json!("2026-08-27");
                    let mut first = record_of("transactions", RENT_OCCURRENCE);
                    first["publicId"] = json!(committed);
                    first["occurredOn"] = json!("2026-08-27");
                    let records = ids
                        .iter()
                        .map(|id| {
                            if id == RENT_RULE {
                                upsert("recurring-transactions", rule.clone(), 130)
                            } else if *id == committed {
                                upsert("transactions", first.clone(), 131)
                            } else {
                                json!({"sequence": 0, "resource": null, "id": id,
                                    "kind": "purge", "version": 0, "record": null})
                            }
                        })
                        .collect();

                    assert_applied(&apply_records(&copy.token, records));

                    let stored = row(&path, &committed).unwrap();
                    assert_eq!(Some(131), stored.version);
                    assert_eq!("2026-08-27", stored.body["occurredOn"]);
                    assert_eq!(None, row(&path, &uncommitted));
                    let stored_rule = row(&path, RENT_RULE).unwrap();
                    assert_eq!(Some(130), stored_rule.version);
                    assert_eq!("2026-08-27", stored_rule.body["lastMaterializedOn"]);
                    let occurrences: BTreeSet<String> = rows_where(
                        &path,
                        "json_extract(body_json, '$.recurringTransactionId') = ?1",
                        Some(RENT_RULE),
                    )
                    .into_iter()
                    .map(|row| row.body["id"].as_str().unwrap().to_owned())
                    .collect();
                    assert_eq!(
                        BTreeSet::from([RENT_OCCURRENCE.to_owned(), committed]),
                        occurrences
                    );
                    assert_eq!(json!([]), summary_of(&copy.token)["toRefresh"]);
                    assert!(entries_of(&copy.token).is_empty());
                    end(path);
                }

                #[test]
                fn given_conflicts_then_listed_oldest_first_with_entry_fields_and_reasons() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit_transaction(&copy.token);
                    merge_corner_market(&copy.token);
                    create_account(&copy.token);
                    let entries = entries_of(&copy.token);
                    assert_eq!(3, entries.len(), "{entries:?}");
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[2]["sequence"],
                        json!({"status": 422, "message": "The account is invalid."}),
                    ));

                    let conflicts = conflicts_of(&copy.token);

                    assert_eq!(3, conflicts.len(), "{conflicts:?}");
                    for (entry, conflict) in entries.iter().zip(&conflicts) {
                        for key in ENTRY_KEYS {
                            assert_eq!(entry[key], conflict[key], "{key} of {conflict}");
                        }
                        let id = conflict["id"].as_str().unwrap();
                        assert_eq!(Uuid::parse_str(id).unwrap().to_string(), id);
                        assert!(conflict["refusedAt"].is_string(), "{conflict}");
                        assert_eq!(ENTRY_KEYS.len() + 6, conflict.as_object().unwrap().len());
                    }
                    assert_eq!(json!(START_SEQUENCE), conflicts[0]["ifMatch"]);
                    let reasons: Vec<Value> = conflicts
                        .iter()
                        .map(|conflict| {
                            json!([
                                conflict["status"],
                                conflict["code"],
                                conflict["message"],
                                conflict["dependsOn"]
                            ])
                        })
                        .collect();
                    assert_eq!(
                        vec![
                            json!([
                                412,
                                "changed-since",
                                "The record changed on the server.",
                                null
                            ]),
                            json!([
                                412,
                                DEPENDS_ON_REFUSED,
                                DEPENDS_ON_REFUSED_MESSAGE,
                                entries[0]["sequence"]
                            ]),
                            json!([422, null, "The account is invalid.", null]),
                        ],
                        reasons
                    );
                    let ids: BTreeSet<&str> = conflicts
                        .iter()
                        .map(|conflict| conflict["id"].as_str().unwrap())
                        .collect();
                    assert_eq!(3, ids.len());
                    let summary = summary_of(&copy.token);
                    assert_eq!(
                        (json!(0), json!(3)),
                        (summary["pending"].clone(), summary["conflicts"].clone())
                    );
                    end(path);
                }

                #[test]
                fn given_discarded_conflict_then_204_and_gone() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit_transaction(&copy.token);
                    create_account(&copy.token);
                    let entries = entries_of(&copy.token);
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    let conflict = conflicts_of(&copy.token).remove(0);
                    let before = records_and_outbox(&path);

                    let discarded = discard(&copy.token, conflict["id"].as_str().unwrap());

                    assert_no_content(&discarded);
                    assert!(conflicts_of(&copy.token).is_empty());
                    assert_eq!(before, records_and_outbox(&path));
                    // Gone: discarding it again finds nothing.
                    assert_not_found(
                        &discard(&copy.token, conflict["id"].as_str().unwrap()),
                        CONFLICT_NOT_FOUND,
                    );
                    end(path);
                }

                #[test]
                fn given_unknown_conflict_then_404() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit_transaction(&copy.token);
                    let entries = entries_of(&copy.token);
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    let before = everything(&path);

                    for id in [Uuid::new_v4().to_string(), "nope".to_owned(), String::new()] {
                        assert_not_found(&discard(&copy.token, &id), CONFLICT_NOT_FOUND);
                        assert_eq!(before, everything(&path));
                    }
                    end(path);
                }

                #[test]
                fn given_dependent_conflict_redone_and_refused_again_then_new_reason_no_depends_on_same_place()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit_transaction(&copy.token);
                    merge_corner_market(&copy.token);
                    create_account(&copy.token);
                    let entries = entries_of(&copy.token);
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[2]["sequence"],
                        changed_since(),
                    ));
                    let before = conflicts_of(&copy.token);
                    assert_eq!(entries[0]["sequence"], before[1]["dependsOn"]);
                    let records_before = records_and_outbox(&path);

                    let again = refused_again(
                        &copy.token,
                        &before[1]["id"].as_str().unwrap().to_uppercase(),
                        json!({"status": 409, "code": "counterparty-merged",
                            "message": "The counterparty was merged already."}),
                    );

                    assert_no_content(&again);
                    let after = conflicts_of(&copy.token);
                    assert_eq!(3, after.len(), "{after:?}");
                    assert_eq!((&before[0], &before[2]), (&after[0], &after[2]));
                    let mut expected = before[1].clone();
                    expected["status"] = json!(409);
                    expected["code"] = json!("counterparty-merged");
                    expected["message"] = json!("The counterparty was merged already.");
                    expected["dependsOn"] = Value::Null;
                    expected["refusedAt"] = after[1]["refusedAt"].clone();
                    assert_eq!(expected, after[1]);
                    assert!(
                        after[1]["refusedAt"].as_str().unwrap()
                            >= before[1]["refusedAt"].as_str().unwrap()
                    );
                    assert_eq!(records_before, records_and_outbox(&path));
                    end(path);
                }

                #[test]
                fn given_unknown_conflict_refused_again_then_404() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit_transaction(&copy.token);
                    let entries = entries_of(&copy.token);
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    let before = everything(&path);

                    for id in [Uuid::new_v4().to_string(), "nope".to_owned()] {
                        assert_not_found(
                            &refused_again(&copy.token, &id, changed_since()),
                            CONFLICT_NOT_FOUND,
                        );
                        assert_eq!(before, everything(&path));
                    }
                    end(path);
                }

                #[test]
                fn given_refusal_without_message_then_400() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit_transaction(&copy.token);
                    create_account(&copy.token);
                    let entries = entries_of(&copy.token);
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    let conflict = conflicts_of(&copy.token).remove(0);
                    let before = everything(&path);

                    for refusal in [
                        json!({"status": 412, "code": "changed-since"}),
                        json!({"status": 412, "message": "  "}),
                        json!({"status": 412, "message": 5}),
                        json!({"status": 399, "message": "Too low."}),
                        json!({"status": 600, "message": "Too high."}),
                        json!({"status": "412", "message": "Text."}),
                        json!({"status": 412.5, "message": "Fraction."}),
                        json!({"message": "No status."}),
                        json!({"status": 412, "code": 7, "message": "Numeric code."}),
                        Value::Null,
                    ] {
                        for refused in [
                            refuse(&copy.token, &entries[1]["sequence"], refusal.clone()),
                            refused_again(
                                &copy.token,
                                conflict["id"].as_str().unwrap(),
                                refusal.clone(),
                            ),
                        ] {
                            assert_eq!(
                                FORTUNA_STATUS_BAD_REQUEST, refused.status,
                                "{refusal}: {}",
                                refused.body
                            );
                            assert_eq!(false, body_of(&refused)["success"]);
                            assert_eq!(before, everything(&path), "{refusal}");
                        }
                    }
                    end(path);
                }

                fn conflict_settle(token: &str, id: &str, settlement: Value) -> Response {
                    call(
                        fortuna_replica_conflict_settle,
                        &json!({"token": token, "route": {"id": id}, "body": settlement})
                            .to_string(),
                    )
                }

                /// Records a transaction in the fixture's account naming the new counterparty
                /// `Corner Shop`: answers the transaction's id and the counterparty's, assigned
                /// under `counterparty:CORNER SHOP`.
                fn record_naming_corner_shop(token: &str) -> (String, String) {
                    let transaction = created_id(&write_as(
                        fortuna_api_transactions_post,
                        token,
                        json!({}),
                        json!({"occurredOn": "2026-01-10", "amount": "50.00", "direction": 1,
                            "financialAccountId": FIXTURE_ACCOUNT,
                            "categoryId": FIXTURE_CATEGORY, "description": "Groceries",
                            "counterparty": "Corner Shop"}),
                    ));
                    let entries = entries_of(token);
                    let counterparty =
                        entries.last().unwrap()["assignedIds"]["counterparty:CORNER SHOP"]
                            .as_str()
                            .unwrap_or_else(|| panic!("{entries:?}"))
                            .to_owned();
                    (transaction, counterparty)
                }

                fn rename_counterparty(token: &str, id: &str, name: &str) {
                    let renamed = write_as(
                        fortuna_api_counterparties_by_id_put,
                        token,
                        json!({"id": id}),
                        json!({"name": name}),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
                }

                /// The server's counterparty `id`, named `Corner Shop`, in the archive's format.
                fn server_corner_shop(id: &str) -> Value {
                    let mut record = record_of("counterparties", CORNER_MARKET);
                    record["publicId"] = json!(id);
                    record["name"] = json!("Corner Shop");
                    record["normalizedName"] = json!("CORNER SHOP");
                    record
                }

                /// The records, the entries, the conflicts and the statements to recompute,
                /// every raw row, as text.
                fn stored_text(path: &Path) -> String {
                    format!(
                        "{:?}",
                        [
                            "native_offline_record",
                            "native_replica_outbox",
                            "native_replica_conflict",
                            "native_replica_dirty_statement",
                        ]
                        .iter()
                        .map(|table| dump(path, table))
                        .collect::<Vec<_>>()
                    )
                }

                #[test]
                fn given_a_redone_create_the_server_superseded_when_conflict_settled_then_its_dependants_name_the_server_id()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (transaction, device) = record_naming_corner_shop(&copy.token);
                    rename_counterparty(&copy.token, &device, "Corner Shop Ltd");
                    let entries = entries_of(&copy.token);
                    assert_eq!(2, entries.len(), "{entries:?}");
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    // A pending entry made after the refusal names it too, as does a statement
                    // to recompute.
                    rename_counterparty(&copy.token, &device, "Corner Shop Co");
                    Connection::open(&path)
                        .unwrap()
                        .execute(
                            "INSERT INTO native_replica_dirty_statement(statement_id)
                             VALUES (?1)",
                            [&device],
                        )
                        .unwrap();
                    let conflicts = conflicts_of(&copy.token);
                    assert_eq!(2, conflicts.len(), "{conflicts:?}");
                    assert_eq!(entries[0]["sequence"], conflicts[1]["dependsOn"]);
                    let pending = entries_of(&copy.token);
                    assert_eq!(1, pending.len(), "{pending:?}");
                    let audited = rows(&path, "SELECT COUNT(*) FROM native_audit_entry");
                    let tail = summary_of(&copy.token)["outboxTail"].clone();
                    let server = Uuid::new_v4().to_string();

                    let settled = conflict_settle(
                        &copy.token,
                        conflicts[0]["id"].as_str().unwrap(),
                        json!({"superseded": {device.clone(): server.clone()},
                            "records": [upsert("counterparties", server_corner_shop(&server),
                                60)]}),
                    );

                    assert_no_content(&settled);
                    let stored = stored_text(&path);
                    assert!(!stored.contains(&device), "{stored}");
                    assert!(!stored.contains(&device.to_uppercase()), "{stored}");
                    let route = json!(format!("/api/counterparties/{server}"));
                    let after = conflicts_of(&copy.token);
                    assert_eq!(1, after.len(), "{after:?}");
                    assert_eq!(conflicts[1]["id"], after[0]["id"]);
                    assert_eq!(route, after[0]["route"]);
                    assert_eq!(json!({server.clone(): 0}), after[0]["baseVersions"]);
                    let entries = entries_of(&copy.token);
                    assert_eq!(1, entries.len(), "{entries:?}");
                    assert_eq!(pending[0]["sequence"], entries[0]["sequence"]);
                    assert_eq!(route, entries[0]["route"]);
                    assert_eq!(json!({server.clone(): 0}), entries[0]["baseVersions"]);
                    assert_eq!(None, row(&path, &device));
                    let counterparty = row(&path, &server).unwrap();
                    assert_eq!(Some(60), counterparty.version);
                    assert_eq!(json!("Corner Shop"), counterparty.body["name"]);
                    assert_eq!(
                        json!(server),
                        row(&path, &transaction).unwrap().body["counterpartyId"]
                    );
                    assert_eq!(
                        audited,
                        rows(&path, "SELECT COUNT(*) FROM native_audit_entry")
                    );
                    assert_eq!(tail, summary_of(&copy.token)["outboxTail"]);
                    end(path);
                }

                #[test]
                fn given_records_when_conflict_settled_then_they_are_stored_at_their_versions_and_no_base_version_moves()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit(&copy.token, RENT_PAYMENT);
                    let entries = entries_of(&copy.token);
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    // An edit made after the refusal, against the copy's body: no outbox guard
                    // keeps the records from applying, and its base version stays.
                    edit(&copy.token, RENT_PAYMENT);
                    let pending = entries_of(&copy.token);
                    assert_eq!(
                        json!({RENT_PAYMENT: START_SEQUENCE}),
                        pending[0]["baseVersions"]
                    );
                    assert_eq!(json!(START_SEQUENCE), pending[0]["ifMatch"]);
                    let conflict = conflicts_of(&copy.token).remove(0);
                    let mut redone = record_of("transactions", RENT_PAYMENT);
                    redone["description"] = json!("Rent, redone");
                    let audited = rows(&path, "SELECT COUNT(*) FROM native_audit_entry");

                    let settled = conflict_settle(
                        &copy.token,
                        conflict["id"].as_str().unwrap(),
                        json!({"records": [upsert("transactions", redone, 150)]}),
                    );

                    assert_no_content(&settled);
                    let stored = row(&path, RENT_PAYMENT).unwrap();
                    assert_eq!(Some(150), stored.version);
                    assert_eq!(json!("Rent, redone"), stored.body["description"]);
                    assert_eq!(pending, entries_of(&copy.token));
                    assert!(conflicts_of(&copy.token).is_empty());
                    assert_eq!(
                        audited,
                        rows(&path, "SELECT COUNT(*) FROM native_audit_entry")
                    );
                    end(path);
                }

                #[test]
                fn given_a_record_in_to_refresh_when_conflict_settled_with_it_then_it_leaves_to_refresh()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (_, device) = record_naming_corner_shop(&copy.token);
                    let entries = entries_of(&copy.token);
                    let refused = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    assert!(refused.contains(&device), "{refused:?}");
                    let before = summary_of(&copy.token)["toRefresh"].clone();
                    assert!(before.as_array().unwrap().len() > 1, "{before}");
                    let conflict = conflicts_of(&copy.token).remove(0);
                    let mut served = server_corner_shop(&device);
                    served["name"] = json!("Corner Shop, served");

                    let settled = conflict_settle(
                        &copy.token,
                        conflict["id"].as_str().unwrap(),
                        json!({"superseded": {},
                            "records": [upsert("counterparties", served, 61)]}),
                    );

                    assert_no_content(&settled);
                    let expected: Vec<Value> = before
                        .as_array()
                        .unwrap()
                        .iter()
                        .filter(|id| **id != json!(device))
                        .cloned()
                        .collect();
                    assert_eq!(json!(expected), summary_of(&copy.token)["toRefresh"]);
                    assert_eq!(Some(61), row(&path, &device).unwrap().version);
                    end(path);
                }

                #[test]
                fn given_an_unknown_key_when_conflict_settled_then_400_and_nothing_changes() {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (_, device) = record_naming_corner_shop(&copy.token);
                    let entries = entries_of(&copy.token);
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    let conflict = conflicts_of(&copy.token).remove(0);
                    let id = conflict["id"].as_str().unwrap();
                    let server = Uuid::new_v4().to_string();
                    let before = everything(&path);

                    for settlement in [
                        json!({"superseded": {}, "records": [], "versions": {}}),
                        json!({"superseded": {}, "records": [], "purged": []}),
                        json!({"superseded": {}, "records": [],
                            "range": {"after": "c-1", "through": 90}}),
                        json!({"superseded": {}, "records": [], "observed": []}),
                        json!({"superseded": {device.clone(): "nope"}}),
                        json!({"records": {}}),
                        Value::Null,
                        // A record the core refuses: the superseded rewrite before it is undone.
                        json!({"superseded": {device.clone(): server.clone()},
                            "records": [{"sequence": 1, "resource": "nope", "id": server,
                                "kind": "upsert", "version": 5, "record": {}}]}),
                    ] {
                        let settled = conflict_settle(&copy.token, id, settlement.clone());

                        assert_eq!(
                            FORTUNA_STATUS_BAD_REQUEST, settled.status,
                            "{settlement}: {}",
                            settled.body
                        );
                        assert_eq!(false, body_of(&settled)["success"]);
                        assert_eq!(before, everything(&path), "{settlement}");
                    }
                    assert_eq!(vec![conflict], conflicts_of(&copy.token)[..1].to_vec());
                    end(path);
                }

                #[test]
                fn given_an_unknown_conflict_when_conflict_settled_then_it_answers_as_discard_does()
                {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    edit(&copy.token, RENT_PAYMENT);
                    let entries = entries_of(&copy.token);
                    refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    let before = everything(&path);

                    for id in [Uuid::new_v4().to_string(), "nope".to_owned(), String::new()] {
                        let settled = conflict_settle(
                            &copy.token,
                            &id,
                            json!({"superseded": {}, "records": []}),
                        );
                        let discarded = discard(&copy.token, &id);

                        assert_not_found(&settled, CONFLICT_NOT_FOUND);
                        // The same envelope but for when it was answered.
                        let untimed = |response: &Response| {
                            let mut body = body_of(response);
                            body.as_object_mut().unwrap().remove("timestamp");
                            (response.status, body)
                        };
                        assert_eq!(untimed(&discarded), untimed(&settled));
                        assert_eq!(before, everything(&path));
                    }
                    end(path);
                }

                #[test]
                fn given_an_unknown_conflict_when_conflict_settled_with_an_invalid_body_then_404_as_discard_does()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let before = everything(&path);

                    for body in [Value::Null, json!({"records": {}}), json!({"nope": 1})] {
                        let settled =
                            conflict_settle(&copy.token, &Uuid::new_v4().to_string(), body.clone());

                        assert_not_found(&settled, CONFLICT_NOT_FOUND);
                        assert_eq!(before, everything(&path), "{body}");
                    }
                    end(path);
                }

                #[test]
                fn given_a_superseded_device_id_in_to_refresh_when_conflict_settled_then_to_refresh_names_the_server_id()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let (_, device) = record_naming_corner_shop(&copy.token);
                    let entries = entries_of(&copy.token);
                    let refused = refused_ids(&refuse(
                        &copy.token,
                        &entries[0]["sequence"],
                        changed_since(),
                    ));
                    assert!(refused.contains(&device), "{refused:?}");
                    let conflict = conflicts_of(&copy.token).remove(0);
                    let server = Uuid::new_v4().to_string();

                    let settled = conflict_settle(
                        &copy.token,
                        conflict["id"].as_str().unwrap(),
                        json!({"superseded": {device.clone(): server.clone()}, "records": []}),
                    );

                    assert_no_content(&settled);
                    let to_refresh = summary_of(&copy.token)["toRefresh"].clone();
                    let to_refresh = to_refresh.as_array().unwrap();
                    assert!(!to_refresh.contains(&json!(device)), "{to_refresh:?}");
                    assert!(to_refresh.contains(&json!(server)), "{to_refresh:?}");
                    end(path);
                }

                #[test]
                fn given_core_without_copy_or_foreign_token_when_refusing_or_listing_then_409_or_401()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let token = create_local_user(&path);
                    let id = Uuid::new_v4().to_string();
                    let calls = |token: &str| {
                        vec![
                            refuse(token, &json!(1), changed_since()),
                            list_conflicts(token),
                            discard(token, &id),
                            refused_again(token, &id, changed_since()),
                            conflict_settle(token, &id, json!({})),
                        ]
                    };

                    for refused in calls(&token) {
                        assert_refused(
                            &refused,
                            FORTUNA_STATUS_CONFLICT,
                            "not-a-replica",
                            NOT_A_REPLICA_MESSAGE,
                        );
                    }
                    stop();
                    let _ = std::fs::remove_file(&path);
                    let path = temp_database();
                    start_copy(&path);
                    for refused in calls("nobody") {
                        assert_eq!(
                            FORTUNA_STATUS_UNAUTHORIZED, refused.status,
                            "{}",
                            refused.body
                        );
                    }
                    end(path);
                }
            }

            // A copy's whole life: offline writes, settled, refused, refreshed, caught up and
            // ended (final review M-5).

            mod lifecycle {
                use std::collections::BTreeMap;

                use super::*;

                /// The fixture's counterparty `Corner Market`.
                const STORED_COUNTERPARTY: &str = "00000004-0000-4000-8000-000000000001";
                const MASTERCARD: &str = "00000006-0000-4000-8000-000000000002";
                /// The fixture's open statement of its `Mastercard` (cycle 2026-08-06 to
                /// 2026-09-05).
                const OPEN_STATEMENT: &str = "00000007-0000-4000-8000-000000000002";
                const HOUSING: &str = "00000002-0000-4000-8000-000000000001";
                const GROCERIES: &str = "00000002-0000-4000-8000-000000000002";
                const SALARY: &str = "00000002-0000-4000-8000-000000000003";
                /// The fixture's live transactions in `Groceries`, which a reassignment moves.
                const MOVED: [&str; 8] = [
                    "00000011-0000-4000-8000-000000000001",
                    "00000011-0000-4000-8000-000000000005",
                    "00000011-0000-4000-8000-000000000010",
                    "00000011-0000-4000-8000-000000000011",
                    "00000011-0000-4000-8000-000000000012",
                    "00000011-0000-4000-8000-000000000013",
                    "00000011-0000-4000-8000-000000000014",
                    "00000011-0000-4000-8000-000000000015",
                ];
                const SERVER_TIME: &str = "2026-12-20T10:00:00+00:00";
                /// The closing date of the `Mastercard` cycle after the open statement's next.
                const NEXT_CLOSING: &str = "2026-11-05";

                fn settle_entry(token: &str, entry: &Value, settlement: Value) {
                    assert_applied(&call(
                        fortuna_replica_settle,
                        &json!({"token": token, "route": {"sequence": entry["sequence"]},
                            "body": settlement})
                        .to_string(),
                    ));
                }

                /// The server's state, as the copy should end: each record changed since the
                /// copy started, in the archive's format, by id, with its part and version.
                struct Server {
                    records: BTreeMap<String, (&'static str, Value, i64)>,
                }

                impl Server {
                    fn put(&mut self, part: &'static str, record: Value, version: i64) {
                        let id = record["publicId"].as_str().unwrap().to_owned();
                        self.records.insert(id, (part, record, version));
                    }

                    fn change(&self, id: &str) -> Value {
                        let (part, record, version) = &self.records[id];
                        upsert(part, record.clone(), *version)
                    }

                    /// The feed since the copy's cursor, in sequence order.
                    fn feed(&self) -> Vec<Value> {
                        let mut changes: Vec<Value> =
                            self.records.keys().map(|id| self.change(id)).collect();
                        changes.sort_by_key(|change| change["sequence"].as_i64().unwrap());
                        changes
                    }

                    /// The account's personal-data archive: the fixture with these records.
                    fn archive(&self) -> Vec<u8> {
                        let mut files = entries(&archive_with_cursor("c-1", 77));
                        let mut manifest = json_of(&files, "manifest.json");
                        for (part, record, _) in self.records.values() {
                            let name = format!("data/{part}.json");
                            let mut document = json_of(&files, &name);
                            let list = document["records"].as_array_mut().unwrap();
                            match list
                                .iter_mut()
                                .find(|stored| stored["publicId"] == record["publicId"])
                            {
                                Some(stored) => *stored = record.clone(),
                                None => {
                                    list.push(record.clone());
                                    let counted = manifest["parts"]
                                        .as_array_mut()
                                        .unwrap()
                                        .iter_mut()
                                        .find(|counted| counted["name"] == *part)
                                        .unwrap();
                                    counted["count"] =
                                        json!(counted["count"].as_i64().unwrap() + 1);
                                }
                            }
                            files.insert(name, serde_json::to_vec_pretty(&document).unwrap());
                        }
                        files.insert(
                            "manifest.json".to_owned(),
                            serde_json::to_vec_pretty(&manifest).unwrap(),
                        );
                        zip_of(&files)
                    }
                }

                /// Every stored record's body, kept-aside fields, deleted state and times, by
                /// id: the copy's, or what restoring `archive` writes.
                type Records = BTreeMap<String, (Value, Option<Value>, bool, String, String)>;

                fn stored_records(path: &Path) -> Records {
                    rows_where(path, "1 = 1", None)
                        .into_iter()
                        .map(|row| {
                            (
                                row.body["id"].as_str().unwrap().to_owned(),
                                (
                                    row.body,
                                    row.extra,
                                    row.deleted,
                                    row.created_at,
                                    row.updated_at,
                                ),
                            )
                        })
                        .collect()
                }

                fn restored_records(archive: &[u8]) -> Records {
                    let plan =
                        archive_import::read(archive, &ReadLimits::DEFAULT, ReadMode::Replica)
                            .unwrap();
                    plan.records
                        .iter()
                        .filter(|record| !NOT_RECORDS.contains(&record.resource.as_str()))
                        .map(|record| {
                            let body = &record.body;
                            (
                                body["id"].as_str().unwrap().to_owned(),
                                (
                                    serde_json::from_str(&record.stored_body().unwrap()).unwrap(),
                                    record.extra.clone(),
                                    body["isDeleted"].as_bool().unwrap(),
                                    body["createdAt"].as_str().unwrap().to_owned(),
                                    body["updatedAt"].as_str().unwrap().to_owned(),
                                ),
                            )
                        })
                        .collect()
                }

                #[test]
                fn given_offline_writes_when_settled_refused_refreshed_and_caught_up_then_the_copy_is_the_servers_and_ends_kept()
                 {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let token = copy.token.clone();

                    // 1. Offline: a counterparty, a card charge into a statement the copy
                    // holds, one that opens the next cycle's statement, a reassignment, then an
                    // edit of a transaction the reassignment moved.
                    let device_counterparty = created_id(&write_as(
                        fortuna_api_counterparties_post,
                        &token,
                        json!({}),
                        json!({"name": "Corner Shop"}),
                    ));
                    let purchase = charge(&token, MASTERCARD, HOUSING, 1, "80", "2026-08-20");
                    assert_eq!(
                        json!(OPEN_STATEMENT),
                        transaction_of(&token, &purchase)["statementId"]
                    );
                    let later = charge(&token, MASTERCARD, HOUSING, 1, "30", "2026-10-20");
                    let entry = entries_of(&token).pop().unwrap();
                    let opened = entry["assignedIds"]
                        [format!("statement:{MASTERCARD}:{NEXT_CLOSING}")]
                    .as_str()
                    .unwrap_or_else(|| panic!("{entry}"))
                    .to_owned();
                    assert_eq!(json!(opened), transaction_of(&token, &later)["statementId"]);
                    let moved = call(
                        fortuna_api_categories_by_id_reassign_post,
                        &json!({"token": token, "route": {"id": GROCERIES},
                            "body": {"targetCategoryId": SALARY}})
                        .to_string(),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, moved.status, "{}", moved.body);
                    assert_eq!(
                        MOVED.len() as i64,
                        body_of(&moved)["data"]["reassignedCount"]
                    );
                    let edited = write_as(
                        fortuna_api_transactions_by_id_put,
                        &token,
                        json!({"id": MOVED[0]}),
                        json!({"direction": 1, "amount": "43", "occurredOn": "2026-07-28",
                            "categoryId": SALARY, "description": "Weekly market, edited"}),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, edited.status, "{}", edited.body);
                    let entries = entries_of(&token);
                    assert_eq!(5, entries.len(), "{entries:?}");
                    assert_eq!(START_SEQUENCE, entries[4]["ifMatch"]);

                    // What the server holds after the first four writes: another device
                    // made `Corner Shop` first, and charged the card in the next cycle first,
                    // so the device's counterparty and statement are superseded by the
                    // server's.
                    let server_counterparty = Uuid::new_v4().to_string();
                    let mut server = Server {
                        records: BTreeMap::new(),
                    };
                    let mut counterparty = record_of("counterparties", STORED_COUNTERPARTY);
                    counterparty["publicId"] = json!(server_counterparty);
                    counterparty["name"] = json!("Corner Shop");
                    counterparty["normalizedName"] = json!("CORNER SHOP");
                    counterparty["createdAt"] = json!(SERVER_TIME);
                    counterparty["updatedAt"] = json!(SERVER_TIME);
                    server.put("counterparties", counterparty, 201);
                    let mut charged = record_of("transactions", MOVED[5]);
                    for (field, value) in [
                        ("publicId", json!(purchase)),
                        ("amount", json!("80.0")),
                        ("occurredOn", json!("2026-08-20")),
                        ("categoryId", json!(HOUSING)),
                        ("statementId", json!(OPEN_STATEMENT)),
                        ("description", Value::Null),
                        ("installmentNumber", Value::Null),
                        ("installmentPlanId", Value::Null),
                        ("createdAt", json!(SERVER_TIME)),
                        ("updatedAt", json!(SERVER_TIME)),
                    ] {
                        charged[field] = value;
                    }
                    server.put("transactions", charged, 202);
                    let mut statement = record_of("credit-card-statements", OPEN_STATEMENT);
                    statement["purchaseTotal"] = json!("80.0");
                    statement["amountDue"] = json!("80.0");
                    statement["updatedAt"] = json!(SERVER_TIME);
                    server.put("credit-card-statements", statement, 203);
                    let server_statement = Uuid::new_v4().to_string();
                    let mut statement = record_of("credit-card-statements", OPEN_STATEMENT);
                    for (field, value) in [
                        ("publicId", json!(server_statement)),
                        ("periodStart", json!("2026-10-06")),
                        ("periodEnd", json!(NEXT_CLOSING)),
                        ("closingDate", json!(NEXT_CLOSING)),
                        ("dueDate", json!("2026-11-15")),
                        ("purchaseTotal", json!("45.0")),
                        ("amountDue", json!("45.0")),
                        ("createdAt", json!(SERVER_TIME)),
                        ("updatedAt", json!(SERVER_TIME)),
                    ] {
                        statement[field] = value;
                    }
                    server.put("credit-card-statements", statement, 205);
                    let mut charged = server.records[&purchase].1.clone();
                    for (field, value) in [
                        ("publicId", json!(later)),
                        ("amount", json!("30.0")),
                        ("occurredOn", json!("2026-10-20")),
                        ("statementId", json!(server_statement)),
                    ] {
                        charged[field] = value;
                    }
                    server.put("transactions", charged, 206);
                    for (index, id) in MOVED.iter().enumerate() {
                        let mut transaction = record_of("transactions", id);
                        transaction["categoryId"] = json!(SALARY);
                        transaction["updatedAt"] = json!(SERVER_TIME);
                        server.put("transactions", transaction, 210 + index as i64);
                    }
                    let moved_versions: serde_json::Map<String, Value> = MOVED
                        .iter()
                        .map(|id| ((*id).to_owned(), json!(server.records[*id].2)))
                        .collect();

                    // 2. The first four settle, with the bodies of every versioned record
                    // but the target's and the ones each write created (R38).
                    settle_entry(
                        &token,
                        &entries[0],
                        json!({"versions": {server_counterparty.clone(): 201},
                            "superseded": {device_counterparty.clone(): server_counterparty},
                            "records": [server.change(&server_counterparty)]}),
                    );
                    settle_entry(
                        &token,
                        &entries[1],
                        json!({"versions": {purchase.clone(): 202, OPEN_STATEMENT: 203},
                            "records": [server.change(OPEN_STATEMENT)]}),
                    );
                    settle_entry(
                        &token,
                        &entries[2],
                        json!({"versions": {later.clone(): 206, server_statement.clone(): 205},
                            "superseded": {opened.clone(): server_statement.clone()},
                            "records": [server.change(&server_statement)]}),
                    );
                    assert_eq!(None, row(&path, &opened));
                    assert_eq!(
                        json!(server_statement),
                        transaction_of(&token, &later)["statementId"]
                    );
                    settle_entry(
                        &token,
                        &entries[3],
                        json!({"versions": moved_versions,
                            "records": MOVED.iter().map(|id| server.change(id))
                                .collect::<Vec<_>>()}),
                    );
                    assert_eq!(None, row(&path, &device_counterparty));
                    assert_eq!(Some(202), row(&path, &purchase).unwrap().version);
                    let pending = entries_of(&token);
                    assert_eq!(1, pending.len(), "{pending:?}");
                    // The edit was made against the device's body: its base stays.
                    assert_eq!(START_SEQUENCE, pending[0]["ifMatch"]);

                    // 3. The server refuses the edit: its record moved since.
                    let refused = call(
                        fortuna_replica_refuse,
                        &json!({"token": token, "route": {"sequence": pending[0]["sequence"]},
                            "body": {"status": 412, "code": "changed-since",
                                "message": "The record changed since."}})
                        .to_string(),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, refused.status, "{}", refused.body);
                    let summary = body_of(&state(&token))["data"].clone();
                    let to_refresh: Vec<String> = summary["toRefresh"]
                        .as_array()
                        .unwrap()
                        .iter()
                        .map(|id| id.as_str().unwrap().to_owned())
                        .collect();
                    assert_eq!(vec![MOVED[0].to_owned()], to_refresh);

                    // 4. The refused entry's records, read by id and applied.
                    assert_applied(&apply_records(
                        &token,
                        to_refresh.iter().map(|id| server.change(id)).collect(),
                    ));

                    // 5. The catch-up: one page, the last.
                    assert_applied(&apply(&token, page(server.feed(), "c-2", false)));

                    let summary = body_of(&state(&token))["data"].clone();
                    assert_eq!(0, summary["pending"], "{summary}");
                    assert_eq!(json!([]), summary["toRefresh"], "{summary}");
                    assert_eq!("c-2", summary["cursor"], "{summary}");
                    assert_eq!(
                        0,
                        rows(&path, "SELECT COUNT(*) FROM native_replica_dirty_statement")
                    );
                    let conflicts = call(
                        fortuna_replica_conflicts,
                        &json!({"token": token}).to_string(),
                    );
                    let conflicts = body_of(&conflicts)["data"]["conflicts"].clone();
                    assert_eq!(1, conflicts.as_array().unwrap().len(), "{conflicts}");
                    assert_eq!(
                        format!("/api/transactions/{}", MOVED[0]),
                        conflicts[0]["route"]
                    );
                    assert_eq!(412, conflicts[0]["status"]);
                    assert_eq!("changed-since", conflicts[0]["code"]);
                    // The copy is the server's account, record for record, each at its
                    // version.
                    assert_eq!(restored_records(&server.archive()), stored_records(&path));
                    for (id, (_, _, version)) in &server.records {
                        assert_eq!(Some(*version), row(&path, id).unwrap().version, "{id}");
                    }

                    // 6. Ended, keeping the records for a local account.
                    let ended = call(
                        fortuna_replica_end,
                        &json!({"token": token, "body": {"keep": true}}).to_string(),
                    );
                    assert_eq!(FORTUNA_STATUS_OK, ended.status, "{}", ended.body);
                    for table in [
                        "native_replica",
                        "native_replica_outbox",
                        "native_replica_conflict",
                        "native_replica_refresh",
                        "native_replica_dirty_statement",
                    ] {
                        assert_eq!(0, rows(&path, &format!("SELECT COUNT(*) FROM {table}")));
                    }
                    assert_eq!(restored_records(&server.archive()), stored_records(&path));
                    assert_eq!(
                        0,
                        rows(
                            &path,
                            "SELECT COUNT(*) FROM native_offline_record
                             WHERE sync_version IS NOT NULL"
                        )
                    );
                    stop();
                    let _ = std::fs::remove_file(path);
                }
            }
        }

        // Ending a copy, keeping or erasing its data (Task 10).
        mod ending {
            use std::collections::BTreeSet;

            use super::*;

            const KEEP_REQUIRED: &str =
                "The body must say whether the copy's records are kept: {keep: true|false}.";
            const NOT_A_REPLICA_MESSAGE: &str = "This core does not hold a local copy.";
            /// The audit row a copy's start writes: start restores as an empty import (C26).
            const START_AUDIT: &str = "ImportPersonalDataArchive";
            /// The audit row an erasure writes, an erasing end's included (C18).
            const ERASE_AUDIT: &str = "EraseUserCommand";
            const KEPT_NAME: &str = "Kept User";
            const KEPT_SECRET: &str = "correct-horse-battery-staple";

            fn end_copy(token: &str, body: Value) -> Response {
                call(
                    fortuna_replica_end,
                    &serde_json::json!({"token": token, "body": body}).to_string(),
                )
            }

            fn assert_ended(response: &Response) {
                assert_eq!(FORTUNA_STATUS_OK, response.status, "{}", response.body);
                let body = body_of(response);
                assert_eq!(true, body["success"], "{}", response.body);
                assert_eq!(Value::Null, body["data"], "{}", response.body);
            }

            /// Every row of `sql`'s single text column, in its order.
            fn texts(path: &Path, sql: &str) -> Vec<String> {
                let connection = Connection::open(path).unwrap();
                let mut statement = connection.prepare(sql).unwrap();
                statement
                    .query_map([], |row| row.get(0))
                    .unwrap()
                    .collect::<rusqlite::Result<_>>()
                    .unwrap()
            }

            /// Every raw row of `sql`, each column as written.
            fn dump(path: &Path, sql: &str) -> Vec<Vec<String>> {
                let connection = Connection::open(path).unwrap();
                let mut statement = connection.prepare(sql).unwrap();
                let columns = statement.column_count();
                statement
                    .query_map([], |row| {
                        (0..columns)
                            .map(|index| Ok(format!("{:?}", row.get_ref(index)?)))
                            .collect::<rusqlite::Result<Vec<_>>>()
                    })
                    .unwrap()
                    .collect::<rusqlite::Result<_>>()
                    .unwrap()
            }

            /// The records, every column but their version.
            fn records(path: &Path) -> Vec<Vec<String>> {
                dump(
                    path,
                    "SELECT public_id, user_id, resource, body_json, is_deleted, created_at,
                         updated_at, archive_extra_json
                     FROM native_offline_record ORDER BY user_id, resource, public_id",
                )
            }

            fn audit_ids(path: &Path) -> BTreeSet<String> {
                texts(path, "SELECT public_id FROM native_audit_entry")
                    .into_iter()
                    .collect()
            }

            fn copy_user(path: &Path) -> String {
                texts(path, "SELECT user_id FROM native_replica").remove(0)
            }

            /// The copy's pending entry for a new account, refused by the server: one
            /// conflict, and its ids to refresh.
            fn refused_account(token: &str) {
                created_id(&write_as(
                    fortuna_api_accounts_post,
                    token,
                    serde_json::json!({}),
                    new_account(),
                ));
                let sequence = entries_of(token)[0]["sequence"].clone();
                let refused = call(
                    fortuna_replica_refuse,
                    &serde_json::json!({"token": token, "route": {"sequence": sequence},
                        "body": {"status": 422, "code": "account-invalid",
                            "message": "The account is invalid."}})
                    .to_string(),
                );
                assert_eq!(FORTUNA_STATUS_OK, refused.status, "{}", refused.body);
            }

            /// A copy with a conflict, ids to refresh, a pending entry and a statement to
            /// recompute.
            fn busy_copy(path: &Path) -> LocalCopy {
                let copy = start_copy(path);
                refused_account(&copy.token);
                let renamed = rename_account(&copy.token, FIXTURE_ACCOUNT);
                assert_eq!(FORTUNA_STATUS_OK, renamed.status, "{}", renamed.body);
                Connection::open(path)
                    .unwrap()
                    .execute(
                        "INSERT INTO native_replica_dirty_statement(statement_id)
                         VALUES ('00000007-0000-4000-8000-000000000001')",
                        [],
                    )
                    .unwrap();
                for table in [
                    "native_replica_outbox",
                    "native_replica_conflict",
                    "native_replica_refresh",
                    "native_replica_dirty_statement",
                ] {
                    assert!(
                        rows(path, &format!("SELECT COUNT(*) FROM {table}")) > 0,
                        "{table}"
                    );
                }
                copy
            }

            const REPLICA_TABLES: [&str; 5] = [
                "native_replica",
                "native_replica_outbox",
                "native_replica_conflict",
                "native_replica_dirty_statement",
                "native_replica_refresh",
            ];

            fn assert_no_copy_left(path: &Path) {
                for table in REPLICA_TABLES {
                    assert_eq!(
                        0,
                        rows(path, &format!("SELECT COUNT(*) FROM {table}")),
                        "{table}"
                    );
                }
            }

            fn create_kept_account() -> Response {
                call(
                    fortuna_api_local_accounts_post,
                    &serde_json::json!({"displayName": KEPT_NAME, "secret": KEPT_SECRET,
                        "storageMode": 1})
                    .to_string(),
                )
            }

            fn authenticate_kept() -> String {
                let authenticated = call(
                    fortuna_api_local_accounts_authenticate_post,
                    &serde_json::json!({"name": KEPT_NAME, "secret": KEPT_SECRET}).to_string(),
                );
                assert_eq!(
                    FORTUNA_STATUS_OK, authenticated.status,
                    "{}",
                    authenticated.body
                );
                token_from(&authenticated)
            }

            fn list_accounts(token: &str) -> Response {
                call(
                    fortuna_api_accounts_get,
                    &serde_json::json!({"token": token}).to_string(),
                )
            }

            #[test]
            fn given_copy_when_ended_erasing_then_core_is_empty_and_a_new_start_is_accepted() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = busy_copy(&path);
                let audited = audit_ids(&path);

                assert_ended(&end_copy(
                    &copy.token,
                    serde_json::json!({"keep": false, "discardPending": true}),
                ));

                assert_no_copy_left(&path);
                for table in [
                    "native_user_profile",
                    "native_local_account",
                    "native_operation_job",
                    "native_offline_record",
                    "native_audit_subject",
                ] {
                    assert_eq!(
                        0,
                        rows(&path, &format!("SELECT COUNT(*) FROM {table}")),
                        "{table}"
                    );
                }
                // The audit trail stays, as an erasure leaves it: the start's import row, the
                // copy's own writes, and the erasure's single row, the only one the end added.
                let after = audit_ids(&path);
                assert!(after.is_superset(&audited));
                let added: Vec<String> = texts(
                    &path,
                    "SELECT public_id || ' ' || operation FROM native_audit_entry",
                )
                .into_iter()
                .filter(|row| !audited.contains(row.split(' ').next().unwrap()))
                .map(|row| row.split(' ').nth(1).unwrap().to_owned())
                .collect();
                assert_eq!(vec![ERASE_AUDIT.to_owned()], added);
                assert_eq!(
                    1,
                    rows(
                        &path,
                        &format!(
                            "SELECT COUNT(*) FROM native_audit_entry WHERE operation = '{START_AUDIT}'"
                        )
                    )
                );

                let again = start_copy_of(&archive_with_cursor("c-2", 80));
                let summary = state(&again.token);
                assert_eq!(FORTUNA_STATUS_OK, summary.status, "{}", summary.body);
                assert_eq!("c-2", body_of(&summary)["data"]["cursor"]);
                assert_eq!(0, body_of(&summary)["data"]["pending"]);
                assert_eq!(0, body_of(&summary)["data"]["conflicts"]);
                stop();
                let _ = std::fs::remove_file(path);
            }

            const OUTBOX_NOT_EMPTY_MESSAGE: &str =
                "The changes waiting to be sent must reach the server first.";

            fn pending_copy(path: &Path) -> LocalCopy {
                let copy = start_copy(path);
                created_id(&write_as(
                    fortuna_api_accounts_post,
                    &copy.token,
                    serde_json::json!({}),
                    new_account(),
                ));
                assert_eq!(1, rows(path, "SELECT COUNT(*) FROM native_replica_outbox"));
                copy
            }

            #[test]
            fn given_a_pending_entry_when_ended_without_keep_then_outbox_not_empty_and_nothing_changes()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = pending_copy(&path);
                let records_before = records(&path);
                let outbox_before = dump(&path, "SELECT * FROM native_replica_outbox ORDER BY 1");

                for body in [
                    serde_json::json!({"keep": false}),
                    serde_json::json!({"keep": false, "discardPending": false}),
                ] {
                    assert_refused(
                        &end_copy(&copy.token, body),
                        FORTUNA_STATUS_CONFLICT,
                        "outbox-not-empty",
                        OUTBOX_NOT_EMPTY_MESSAGE,
                    );
                }

                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_replica"));
                assert_eq!(records_before, records(&path));
                assert_eq!(
                    outbox_before,
                    dump(&path, "SELECT * FROM native_replica_outbox ORDER BY 1")
                );
                assert_eq!(FORTUNA_STATUS_OK, state(&copy.token).status);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_a_pending_entry_when_ended_without_keep_discarding_pending_then_the_copy_is_erased()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = pending_copy(&path);

                assert_ended(&end_copy(
                    &copy.token,
                    serde_json::json!({"keep": false, "discardPending": true}),
                ));

                assert_no_copy_left(&path);
                assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_offline_record"));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_only_conflicts_when_ended_without_keep_then_the_copy_is_erased() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                refused_account(&copy.token);
                assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_replica_outbox"));
                assert_eq!(
                    1,
                    rows(&path, "SELECT COUNT(*) FROM native_replica_conflict")
                );

                assert_ended(&end_copy(&copy.token, serde_json::json!({"keep": false})));

                assert_no_copy_left(&path);
                stop();
                let _ = std::fs::remove_file(path);
            }

            fn forget() -> Response {
                call(fortuna_replica_forget, "{}")
            }

            #[test]
            fn given_a_non_boolean_discard_pending_when_ended_then_400_and_nothing_changes() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = pending_copy(&path);
                let records_before = records(&path);

                for value in [
                    serde_json::json!("true"),
                    serde_json::json!(1),
                    serde_json::json!(null),
                    serde_json::json!([]),
                ] {
                    let ended = end_copy(
                        &copy.token,
                        serde_json::json!({"keep": false, "discardPending": value}),
                    );

                    assert_eq!(FORTUNA_STATUS_BAD_REQUEST, ended.status, "{}", ended.body);
                    assert_eq!(
                        serde_json::json!(["discardPending, when present, must be true or false."]),
                        body_of(&ended)["errors"]
                    );
                }

                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_replica"));
                assert_eq!(records_before, records(&path));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_an_invalid_json_request_when_forgotten_then_400_and_nothing_changes() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let _copy = busy_copy(&path);
                let records_before = records(&path);

                let forgotten = call(fortuna_replica_forget, "not json");

                assert_eq!(
                    FORTUNA_STATUS_BAD_REQUEST, forgotten.status,
                    "{}",
                    forgotten.body
                );
                assert_eq!(
                    serde_json::json!([INVALID_JSON]),
                    body_of(&forgotten)["errors"]
                );
                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_replica"));
                assert_eq!(records_before, records(&path));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_a_ready_copy_when_forgotten_then_records_outbox_conflicts_marker_and_key_are_gone_and_start_is_accepted()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = busy_copy(&path);
                let audited = audit_ids(&path);

                assert_ended(&forget());

                assert_no_copy_left(&path);
                for table in [
                    "native_user_profile",
                    "native_operation_job",
                    "native_offline_record",
                    "native_audit_subject",
                ] {
                    assert_eq!(
                        0,
                        rows(&path, &format!("SELECT COUNT(*) FROM {table}")),
                        "{table}"
                    );
                }
                // The audit trail stays, with the erasure's single row added.
                assert!(audit_ids(&path).is_superset(&audited));
                assert_eq!(
                    1,
                    rows(
                        &path,
                        &format!(
                            "SELECT COUNT(*) FROM native_audit_entry WHERE operation = '{ERASE_AUDIT}'"
                        )
                    )
                );
                assert_refused(
                    &open(&copy.key),
                    FORTUNA_STATUS_CONFLICT,
                    "not-a-replica",
                    NOT_A_REPLICA_MESSAGE,
                );

                let again = start_copy_of(&archive_with_cursor("c-2", 80));
                assert_eq!(FORTUNA_STATUS_OK, state(&again.token).status);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_no_marker_and_a_local_account_when_forgotten_then_not_a_replica_and_the_account_stays()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let token = create_local_user(&path);

                assert_refused(
                    &forget(),
                    FORTUNA_STATUS_CONFLICT,
                    "not-a-replica",
                    NOT_A_REPLICA_MESSAGE,
                );

                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_local_account"));
                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_user_profile"));
                assert_eq!(FORTUNA_STATUS_OK, list_accounts(&token).status);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_a_start_still_importing_when_forgotten_then_core_not_empty() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let token = create_local_user(&path);
                let user = texts(&path, "SELECT public_id FROM native_user_profile").remove(0);
                let job = Uuid::new_v4().to_string();
                let connection = Connection::open(&path).unwrap();
                connection
                    .execute(
                        "INSERT INTO native_operation_job(public_id, user_id, kind, status,
                             progress, request_json, created_at, updated_at)
                         VALUES (?1, ?2, '/api/me/data-import', 1, 0, '{\"mode\":\"replica\"}',
                             't', 't')",
                        params![job, user],
                    )
                    .unwrap();
                connection
                    .execute(
                        "INSERT INTO native_replica(singleton, user_id, server_address, subject,
                             cursor, device_key_hash, import_job_id, ready, started_at)
                         VALUES (1, ?1, 'https://fortuna.example', 'sub-1', NULL,
                             zeroblob(32), ?2, 0, 't')",
                        params![user, job],
                    )
                    .unwrap();
                drop(connection);

                assert_refused(
                    &forget(),
                    FORTUNA_STATUS_CONFLICT,
                    "core-not-empty",
                    CORE_NOT_EMPTY_MESSAGE,
                );

                assert_eq!(
                    1,
                    rows(&path, "SELECT COUNT(*) FROM native_replica WHERE ready = 0")
                );
                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_operation_job"));
                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_user_profile"));
                assert_eq!(FORTUNA_STATUS_OK, list_accounts(&token).status);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_a_forgotten_copy_when_its_old_token_is_used_then_not_a_replica() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);

                assert_ended(&forget());

                assert_refused(
                    &state(&copy.token),
                    FORTUNA_STATUS_CONFLICT,
                    "not-a-replica",
                    NOT_A_REPLICA_MESSAGE,
                );
                assert_eq!(
                    FORTUNA_STATUS_UNAUTHORIZED,
                    list_accounts(&copy.token).status
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_copy_with_pending_and_conflicts_when_ended_keeping_then_records_stay_outbox_and_conflicts_go()
             {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = busy_copy(&path);
                let records_before = records(&path);
                let profiles_before = dump(&path, "SELECT * FROM native_user_profile");
                let jobs_before = dump(&path, "SELECT * FROM native_operation_job ORDER BY 1");
                let audit_before = dump(&path, "SELECT * FROM native_audit_entry ORDER BY 1");
                let subjects_before = dump(&path, "SELECT * FROM native_audit_subject ORDER BY 1");
                assert!(
                    rows(
                        &path,
                        "SELECT COUNT(*) FROM native_offline_record WHERE sync_version IS NOT NULL"
                    ) > 0
                );

                assert_ended(&end_copy(&copy.token, serde_json::json!({"keep": true})));

                assert_no_copy_left(&path);
                assert_eq!(records_before, records(&path));
                assert_eq!(
                    0,
                    rows(
                        &path,
                        "SELECT COUNT(*) FROM native_offline_record WHERE sync_version IS NOT NULL"
                    )
                );
                assert_eq!(
                    profiles_before,
                    dump(&path, "SELECT * FROM native_user_profile")
                );
                assert_eq!(
                    jobs_before,
                    dump(&path, "SELECT * FROM native_operation_job ORDER BY 1")
                );
                // Keeping adds no audit row at all: the start's import row and the copy's
                // writes are the trail as it was.
                assert_eq!(
                    audit_before,
                    dump(&path, "SELECT * FROM native_audit_entry ORDER BY 1")
                );
                assert_eq!(
                    subjects_before,
                    dump(&path, "SELECT * FROM native_audit_subject ORDER BY 1")
                );
                assert_eq!(0, rows(&path, "SELECT COUNT(*) FROM native_local_account"));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_kept_copy_when_a_local_account_is_created_then_it_owns_the_records() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let user = copy_user(&path);
                assert_ended(&end_copy(&copy.token, serde_json::json!({"keep": true})));

                let created = create_kept_account();

                assert_eq!(FORTUNA_STATUS_CREATED, created.status, "{}", created.body);
                assert_eq!(user, body_of(&created)["data"]["userId"]);
                assert_eq!(KEPT_NAME, body_of(&created)["data"]["displayName"]);
                assert_eq!(
                    vec![user.clone()],
                    texts(&path, "SELECT public_id FROM native_user_profile")
                );
                assert_eq!(
                    vec![KEPT_NAME.to_owned()],
                    texts(&path, "SELECT display_name FROM native_user_profile")
                );
                assert_eq!(
                    vec![user.clone()],
                    texts(&path, "SELECT user_id FROM native_local_account")
                );
                let token = authenticate_kept();
                let listed = list_accounts(&token);
                assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
                let mut ids: Vec<String> = body_of(&listed)["data"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .map(|account| account["id"].as_str().unwrap().to_owned())
                    .collect();
                ids.sort();
                let stored = texts(
                    &path,
                    "SELECT public_id FROM native_offline_record
                     WHERE resource = 'accounts' AND is_deleted = 0 ORDER BY public_id",
                );
                assert!(ids.contains(&FIXTURE_ACCOUNT.to_owned()), "{ids:?}");
                assert_eq!(stored, ids);
                created_id(&write_as(
                    fortuna_api_accounts_post,
                    &token,
                    serde_json::json!({}),
                    new_account(),
                ));
                assert_eq!(0, outbox_rows(&path));
                assert_refused(
                    &state(&token),
                    FORTUNA_STATUS_CONFLICT,
                    "not-a-replica",
                    NOT_A_REPLICA_MESSAGE,
                );
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_ended_copy_then_open_answers_409_not_a_replica_and_the_old_token_is_401() {
                for keep in [true, false] {
                    let _guard = test_guard();
                    stop();
                    let path = temp_database();
                    let copy = start_copy(&path);
                    let opened = open(&copy.key);
                    assert_eq!(FORTUNA_STATUS_OK, opened.status, "{}", opened.body);
                    let reopened = token_from(&opened);

                    assert_ended(&end_copy(&copy.token, serde_json::json!({"keep": keep})));

                    assert_refused(
                        &open(&copy.key),
                        FORTUNA_STATUS_CONFLICT,
                        "not-a-replica",
                        NOT_A_REPLICA_MESSAGE,
                    );
                    for token in [&copy.token, &reopened] {
                        let refused = list_accounts(token);
                        assert_eq!(
                            FORTUNA_STATUS_UNAUTHORIZED, refused.status,
                            "keep {keep}: {}",
                            refused.body
                        );
                    }
                    assert_refused(
                        &end_copy(&copy.token, serde_json::json!({"keep": keep})),
                        FORTUNA_STATUS_CONFLICT,
                        "not-a-replica",
                        NOT_A_REPLICA_MESSAGE,
                    );
                    stop();
                    let _ = std::fs::remove_file(path);
                }
            }

            #[test]
            fn given_end_without_keep_then_400() {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                let copy = start_copy(&path);
                let records_before =
                    dump(&path, "SELECT * FROM native_offline_record ORDER BY 1, 3");

                for body in [
                    Value::Null,
                    serde_json::json!({}),
                    serde_json::json!({"keep": null}),
                    serde_json::json!({"keep": "true"}),
                    serde_json::json!({"keep": 1}),
                    serde_json::json!([true]),
                ] {
                    let refused = end_copy(&copy.token, body.clone());
                    assert_eq!(
                        FORTUNA_STATUS_BAD_REQUEST, refused.status,
                        "{body}: {}",
                        refused.body
                    );
                    assert_eq!(
                        serde_json::json!([KEEP_REQUIRED]),
                        body_of(&refused)["errors"]
                    );
                }

                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_replica"));
                assert_eq!(
                    records_before,
                    dump(&path, "SELECT * FROM native_offline_record ORDER BY 1, 3")
                );
                assert_eq!(FORTUNA_STATUS_OK, state(&copy.token).status);
                assert_eq!(
                    FORTUNA_STATUS_UNAUTHORIZED,
                    end_copy("nobody", serde_json::json!({"keep": false})).status
                );
                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_replica"));
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_start_still_importing_when_ended_then_409_core_not_empty_and_nothing_changes()
            {
                let _guard = test_guard();
                stop();
                let path = temp_database();
                // A start whose import is pending: its marker not ready, its job queued. Both
                // are written by hand, as the inline import of a single-connection build is
                // done before the start answers.
                let token = create_local_user(&path);
                let user = texts(&path, "SELECT public_id FROM native_user_profile").remove(0);
                let job = Uuid::new_v4().to_string();
                let connection = Connection::open(&path).unwrap();
                connection
                    .execute(
                        "INSERT INTO native_operation_job(public_id, user_id, kind, status,
                             progress, request_json, created_at, updated_at)
                         VALUES (?1, ?2, '/api/me/data-import', 1, 0, '{\"mode\":\"replica\"}',
                             't', 't')",
                        params![job, user],
                    )
                    .unwrap();
                connection
                    .execute(
                        "INSERT INTO native_replica(singleton, user_id, server_address, subject,
                             cursor, device_key_hash, import_job_id, ready, started_at)
                         VALUES (1, ?1, 'https://fortuna.example', 'sub-1', NULL,
                             zeroblob(32), ?2, 0, 't')",
                        params![user, job],
                    )
                    .unwrap();
                drop(connection);

                for keep in [false, true] {
                    assert_refused(
                        &end_copy(&token, serde_json::json!({"keep": keep})),
                        FORTUNA_STATUS_CONFLICT,
                        "core-not-empty",
                        CORE_NOT_EMPTY_MESSAGE,
                    );
                }

                assert_eq!(
                    1,
                    rows(&path, "SELECT COUNT(*) FROM native_replica WHERE ready = 0")
                );
                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_operation_job"));
                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_user_profile"));
                let listed = list_accounts(&token);
                assert_eq!(FORTUNA_STATUS_OK, listed.status, "{}", listed.body);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_core_without_copy_when_ended_then_409_not_a_replica_and_uninitialized_503() {
                let _guard = test_guard();
                stop();
                assert_eq!(
                    FORTUNA_STATUS_NOT_INITIALIZED,
                    end_copy("any", serde_json::json!({"keep": false})).status
                );
                let path = temp_database();
                let token = create_local_user(&path);

                assert_refused(
                    &end_copy(&token, serde_json::json!({"keep": false})),
                    FORTUNA_STATUS_CONFLICT,
                    "not-a-replica",
                    NOT_A_REPLICA_MESSAGE,
                );

                assert_eq!(1, rows(&path, "SELECT COUNT(*) FROM native_local_account"));
                stop();
                let _ = std::fs::remove_file(path);
            }
        }

        // What a core holds before a start (`fortuna_replica_vacancy`), by the start's own rule,
        // and forgetting the rows no account here can open.
        mod vacancy {
            use super::*;

            const NOT_A_REPLICA_MESSAGE: &str = "This core does not hold a local copy.";

            /// The tables whose rows a forget of leftovers clears, beside the profiles. Written
            /// out here on purpose, apart from the store's own list: an independent oracle, so a
            /// table dropped from the store's rule fails these tests.
            const LEFTOVER_TABLES: [&str; 5] = [
                "native_offline_record",
                "native_replica_outbox",
                "native_replica_conflict",
                "native_replica_dirty_statement",
                "native_replica_refresh",
            ];

            fn vacancy() -> Response {
                call(fortuna_replica_vacancy, "{}")
            }

            fn forget() -> Response {
                call(fortuna_replica_forget, "{}")
            }

            fn assert_holds(expected: Value) {
                let answered = vacancy();
                assert_eq!(FORTUNA_STATUS_OK, answered.status, "{}", answered.body);
                let body = body_of(&answered);
                assert_eq!(true, body["success"], "{}", answered.body);
                assert_eq!(
                    serde_json::json!({"holds": expected}),
                    body["data"],
                    "{}",
                    answered.body
                );
            }

            fn empty(path: &Path) {
                assert_eq!(FORTUNA_STATUS_OK, initialize(path, true).status);
            }

            fn replica(path: &Path) {
                start_copy(path);
            }

            fn local_account(path: &Path) {
                create_local_user(path);
            }

            /// A profile with no local account and no copy; answers its id.
            fn insert_profile(path: &Path) -> String {
                let user = Uuid::new_v4().to_string();
                Connection::open(path)
                    .unwrap()
                    .execute(
                        "INSERT INTO native_user_profile(public_id, display_name, created_at,
                             updated_at)
                         VALUES (?1, 'Owner', 't', 't')",
                        [&user],
                    )
                    .unwrap();
                user
            }

            /// A record of `user`, who may have no profile (as a hand-edited database may hold):
            /// this connection does not enforce foreign keys.
            fn insert_record(path: &Path, user: &str) {
                let connection = Connection::open(path).unwrap();
                connection
                    .execute_batch("PRAGMA foreign_keys = OFF")
                    .unwrap();
                connection
                    .execute(
                        "INSERT INTO native_offline_record(public_id, user_id, resource,
                             body_json, is_deleted, created_at, updated_at)
                         VALUES (?1, ?2, 'categories', '{}', 0, 't', 't')",
                        params![Uuid::new_v4().to_string(), user],
                    )
                    .unwrap();
            }

            /// One profile, no records.
            fn profile_only(path: &Path) {
                empty(path);
                insert_profile(path);
            }

            /// One profile and its record, with no local account and no copy.
            fn profile_with_records(path: &Path) {
                empty(path);
                let user = insert_profile(path);
                insert_record(path, &user);
            }

            /// A copy ended keeping its records, and no local account created for them.
            fn kept_copy(path: &Path) {
                let copy = start_copy(path);
                let ended = call(
                    fortuna_replica_end,
                    &serde_json::json!({"token": copy.token, "body": {"keep": true}}).to_string(),
                );
                assert_eq!(FORTUNA_STATUS_OK, ended.status, "{}", ended.body);
            }

            /// One of a copy's work rows (`REPLICA_WORK_ROWS[index]`), left with no copy.
            fn work_row(path: &Path, index: usize) {
                Connection::open(path)
                    .unwrap()
                    .execute(REPLICA_WORK_ROWS[index], [])
                    .unwrap();
            }

            fn outbox_row(path: &Path) {
                empty(path);
                work_row(path, 0);
            }

            fn conflict_row(path: &Path) {
                empty(path);
                work_row(path, 1);
            }

            fn statement_to_recompute(path: &Path) {
                empty(path);
                work_row(path, 2);
            }

            fn id_to_refresh(path: &Path) {
                empty(path);
                work_row(path, 3);
            }

            /// Two profiles, each with a record: a local account created next adopts neither.
            fn two_profiles(path: &Path) {
                empty(path);
                for _ in 0..2 {
                    let user = insert_profile(path);
                    insert_record(path, &user);
                }
            }

            /// A kept copy's data with a row of its outbox left beside it.
            fn kept_copy_and_work_row(path: &Path) {
                kept_copy(path);
                work_row(path, 0);
            }

            /// A record whose owner has no profile.
            fn record_without_profile(path: &Path) {
                empty(path);
                insert_record(path, &Uuid::new_v4().to_string());
            }

            /// A start whose import is pending: its marker not ready, its job queued, written
            /// by hand as the inline import of a single-connection build is done before the
            /// start answers.
            fn importing(path: &Path) {
                empty(path);
                let user = insert_profile(path);
                let job = Uuid::new_v4().to_string();
                let connection = Connection::open(path).unwrap();
                connection
                    .execute(
                        "INSERT INTO native_operation_job(public_id, user_id, kind, status,
                             progress, request_json, created_at, updated_at)
                         VALUES (?1, ?2, '/api/me/data-import', 1, 0, '{\"mode\":\"replica\"}',
                             't', 't')",
                        params![job, user],
                    )
                    .unwrap();
                connection
                    .execute(
                        "INSERT INTO native_replica(singleton, user_id, server_address, subject,
                             cursor, device_key_hash, import_job_id, ready, started_at)
                         VALUES (1, ?1, 'https://fortuna.example', 'sub-1', NULL,
                             zeroblob(32), ?2, 0, 't')",
                        params![user, job],
                    )
                    .unwrap();
            }

            type Fixture = fn(&Path);

            /// The data a local account created next adopts: kept, never "nothing owns".
            const KEPT_DATA: [(&str, Fixture); 3] = [
                ("kept copy", kept_copy),
                ("profile with records", profile_with_records),
                ("profile only", profile_only),
            ];

            /// Every kind of row a start counts that no account here can open.
            const LEFTOVERS: [(&str, Fixture); 7] = [
                ("outbox row", outbox_row),
                ("conflict row", conflict_row),
                ("statement to recompute", statement_to_recompute),
                ("id to refresh", id_to_refresh),
                ("two profiles", two_profiles),
                ("kept copy and a work row", kept_copy_and_work_row),
                ("record without profile", record_without_profile),
            ];

            /// Every state a core can be in before a start.
            fn states() -> Vec<(&'static str, Fixture)> {
                let mut states: Vec<(&str, Fixture)> = vec![
                    ("empty", empty),
                    ("replica", replica),
                    ("local account", local_account),
                    ("importing", importing),
                ];
                states.extend(KEPT_DATA);
                states.extend(LEFTOVERS);
                states
            }

            /// Runs `test` in a fresh core set up by `fixture`, and removes it after.
            fn in_core(fixture: Fixture, test: impl FnOnce(&Path)) {
                stop();
                let path = temp_database();
                fixture(&path);
                test(&path);
                stop();
                let _ = std::fs::remove_file(path);
            }

            #[test]
            fn given_empty_core_when_vacancy_then_holds_null() {
                let _guard = test_guard();
                in_core(empty, |_| assert_holds(Value::Null));
            }

            #[test]
            fn given_replica_when_vacancy_then_holds_replica() {
                let _guard = test_guard();
                in_core(replica, |_| assert_holds(Value::from("replica")));
            }

            #[test]
            fn given_local_account_when_vacancy_then_holds_local_account() {
                let _guard = test_guard();
                in_core(local_account, |_| assert_holds(Value::from("localAccount")));
            }

            #[test]
            fn given_kept_copy_without_account_when_vacancy_then_holds_kept_data() {
                let _guard = test_guard();
                in_core(kept_copy, |_| assert_holds(Value::from("keptData")));
            }

            #[test]
            fn given_profile_with_records_when_vacancy_then_holds_kept_data() {
                let _guard = test_guard();
                in_core(profile_with_records, |_| {
                    assert_holds(Value::from("keptData"));
                });
            }

            #[test]
            fn given_profile_only_when_vacancy_then_holds_kept_data() {
                let _guard = test_guard();
                in_core(profile_only, |_| assert_holds(Value::from("keptData")));
            }

            #[test]
            fn given_leftover_outbox_row_when_vacancy_then_holds_leftovers() {
                let _guard = test_guard();
                in_core(outbox_row, |_| assert_holds(Value::from("leftovers")));
            }

            #[test]
            fn given_leftover_conflict_row_when_vacancy_then_holds_leftovers() {
                let _guard = test_guard();
                in_core(conflict_row, |_| assert_holds(Value::from("leftovers")));
            }

            #[test]
            fn given_leftover_statement_to_recompute_when_vacancy_then_holds_leftovers() {
                let _guard = test_guard();
                in_core(statement_to_recompute, |_| {
                    assert_holds(Value::from("leftovers"));
                });
            }

            #[test]
            fn given_leftover_id_to_refresh_when_vacancy_then_holds_leftovers() {
                let _guard = test_guard();
                in_core(id_to_refresh, |_| assert_holds(Value::from("leftovers")));
            }

            #[test]
            fn given_more_than_one_profile_when_vacancy_then_holds_leftovers() {
                let _guard = test_guard();
                in_core(two_profiles, |_| assert_holds(Value::from("leftovers")));
            }

            #[test]
            fn given_profile_and_a_work_row_when_vacancy_then_holds_leftovers() {
                let _guard = test_guard();
                in_core(kept_copy_and_work_row, |_| {
                    assert_holds(Value::from("leftovers"));
                });
            }

            #[test]
            fn given_record_without_profile_when_vacancy_then_holds_leftovers() {
                let _guard = test_guard();
                in_core(record_without_profile, |_| {
                    assert_holds(Value::from("leftovers"));
                });
            }

            #[test]
            fn given_import_running_when_vacancy_then_409_core_not_empty() {
                let _guard = test_guard();
                in_core(importing, |_| {
                    assert_refused(
                        &vacancy(),
                        FORTUNA_STATUS_CONFLICT,
                        "core-not-empty",
                        CORE_NOT_EMPTY_MESSAGE,
                    );
                });
            }

            #[test]
            fn given_non_json_when_vacancy_then_400() {
                let _guard = test_guard();
                in_core(empty, |_| {
                    let refused = call(fortuna_replica_vacancy, "not json");

                    assert_eq!(
                        FORTUNA_STATUS_BAD_REQUEST, refused.status,
                        "{}",
                        refused.body
                    );
                    assert_eq!(
                        serde_json::json!([INVALID_JSON]),
                        body_of(&refused)["errors"]
                    );
                });
            }

            #[test]
            fn given_uninitialized_core_when_vacancy_then_503() {
                let _guard = test_guard();
                stop();

                let refused = vacancy();

                assert_eq!(
                    FORTUNA_STATUS_NOT_INITIALIZED, refused.status,
                    "{}",
                    refused.body
                );
            }

            /// Every row the core holds, table by table, as written.
            fn snapshot(path: &Path) -> Vec<(String, Vec<String>)> {
                let connection = Connection::open(path).unwrap();
                let tables: Vec<String> = {
                    let mut statement = connection
                        .prepare(
                            "SELECT name FROM sqlite_master
                             WHERE type = 'table' AND name LIKE 'native_%' ORDER BY name",
                        )
                        .unwrap();
                    statement
                        .query_map([], |row| row.get(0))
                        .unwrap()
                        .collect::<rusqlite::Result<_>>()
                        .unwrap()
                };
                tables
                    .into_iter()
                    .map(|table| {
                        let mut statement = connection
                            .prepare(&format!("SELECT * FROM {table} ORDER BY 1"))
                            .unwrap();
                        let columns = statement.column_count();
                        let rows = statement
                            .query_map([], |row| {
                                Ok((0..columns)
                                    .map(|index| format!("{:?}", row.get_ref(index).unwrap()))
                                    .collect::<Vec<_>>()
                                    .join("|"))
                            })
                            .unwrap()
                            .collect::<rusqlite::Result<_>>()
                            .unwrap();
                        (table, rows)
                    })
                    .collect()
            }

            #[test]
            fn given_leftovers_when_forget_then_cleared_and_vacancy_null() {
                let _guard = test_guard();
                for (name, fixture) in LEFTOVERS {
                    in_core(fixture, |path| {
                        assert_holds(Value::from("leftovers"));

                        let forgotten = forget();

                        assert_eq!(
                            FORTUNA_STATUS_OK, forgotten.status,
                            "{name}: {}",
                            forgotten.body
                        );
                        assert_eq!(Value::Null, body_of(&forgotten)["data"], "{name}");
                        assert_eq!(
                            serde_json::json!(["The data no account here can open was cleared."]),
                            body_of(&forgotten)["messages"],
                            "{name}"
                        );
                        assert_holds(Value::Null);
                        for table in LEFTOVER_TABLES
                            .into_iter()
                            .chain(["native_user_profile", "native_operation_job"])
                        {
                            assert_eq!(
                                0,
                                rows(path, &format!("SELECT COUNT(*) FROM {table}")),
                                "{name}: {table}"
                            );
                        }
                        let again = start_copy_of(&archive_with_cursor("c-2", 80));
                        assert_eq!(FORTUNA_STATUS_OK, state(&again.token).status, "{name}");
                    });
                }
            }

            #[test]
            fn given_kept_copy_and_a_work_row_when_forget_then_the_audit_trail_stays_with_the_erasure_row()
             {
                let _guard = test_guard();
                in_core(kept_copy_and_work_row, |path| {
                    let audited = rows(path, "SELECT COUNT(*) FROM native_audit_entry");
                    assert!(audited > 0);

                    assert_eq!(FORTUNA_STATUS_OK, forget().status);

                    assert_eq!(
                        audited + 1,
                        rows(path, "SELECT COUNT(*) FROM native_audit_entry")
                    );
                    assert_eq!(
                        1,
                        rows(
                            path,
                            "SELECT COUNT(*) FROM native_audit_entry
                             WHERE operation = 'EraseUserCommand'"
                        )
                    );
                });
            }

            #[test]
            fn given_kept_data_when_forget_then_409_not_a_replica_and_untouched() {
                let _guard = test_guard();
                for (name, fixture) in KEPT_DATA {
                    in_core(fixture, |path| {
                        let before = snapshot(path);

                        assert_refused(
                            &forget(),
                            FORTUNA_STATUS_CONFLICT,
                            "not-a-replica",
                            NOT_A_REPLICA_MESSAGE,
                        );

                        assert_eq!(before, snapshot(path), "{name}");
                        assert_holds(Value::from("keptData"));
                    });
                }
            }

            #[test]
            fn given_local_account_when_forget_then_409_not_a_replica_and_untouched() {
                let _guard = test_guard();
                in_core(local_account, |path| {
                    // Rows a start counts beside the account do not make it leftovers.
                    let connection = Connection::open(path).unwrap();
                    for sql in REPLICA_WORK_ROWS {
                        connection.execute(sql, []).unwrap();
                    }
                    drop(connection);
                    let before = snapshot(path);

                    assert_refused(
                        &forget(),
                        FORTUNA_STATUS_CONFLICT,
                        "not-a-replica",
                        NOT_A_REPLICA_MESSAGE,
                    );

                    assert_eq!(before, snapshot(path));
                    assert_holds(Value::from("localAccount"));
                });
            }

            #[test]
            fn given_empty_core_when_forget_then_409_not_a_replica() {
                let _guard = test_guard();
                in_core(empty, |path| {
                    let before = snapshot(path);

                    assert_refused(
                        &forget(),
                        FORTUNA_STATUS_CONFLICT,
                        "not-a-replica",
                        NOT_A_REPLICA_MESSAGE,
                    );

                    assert_eq!(before, snapshot(path));
                    assert_holds(Value::Null);
                });
            }

            #[test]
            fn given_every_state_when_vacancy_and_start_then_holds_null_exactly_when_start_is_not_refused_core_not_empty()
             {
                let _guard = test_guard();
                for (name, fixture) in states() {
                    in_core(fixture, |_| {
                        let answered = vacancy();
                        let vacant = match answered.status {
                            FORTUNA_STATUS_OK => body_of(&answered)["data"]["holds"].is_null(),
                            FORTUNA_STATUS_CONFLICT => {
                                assert_eq!(
                                    "core-not-empty",
                                    body_of(&answered)["data"]["code"],
                                    "{name}"
                                );
                                false
                            }
                            status => panic!("{name}: {status} {}", answered.body),
                        };

                        let started = start(&key(), &archive_with_cursor("c-2", 80));

                        let refused_not_empty = started.status == FORTUNA_STATUS_CONFLICT
                            && body_of(&started)["data"]["code"] == "core-not-empty";
                        assert_eq!(vacant, !refused_not_empty, "{name}: {}", started.body);
                        if started.status == FORTUNA_STATUS_ACCEPTED {
                            let data = body_of(&started)["data"].clone();
                            poll_until(
                                data["token"].as_str().unwrap(),
                                data["jobId"].as_str().unwrap(),
                                |response| {
                                    response.status == FORTUNA_STATUS_OK
                                        && matches!(
                                            body_of(response)["data"]["status"].as_i64(),
                                            Some(3 | 4)
                                        )
                                },
                            );
                        } else {
                            assert_eq!(FORTUNA_STATUS_CONFLICT, started.status, "{name}");
                        }
                    });
                }
            }
        }
    }
}
