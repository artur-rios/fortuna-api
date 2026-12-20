//! The local copy: a replica of a server account, with an outbox that syncs. Every operation is
//! a core-only export (`fortuna_replica_*`), never a route of `fortuna_capabilities`; the
//! contract is `docs/superpowers/plans/2026-12-20-local-copy-contract.md`, section 4.

use std::collections::BTreeMap;
use std::ffi::{c_char, c_int};

use serde_json::{Value, json};
use uuid::Uuid;
use zeroize::Zeroize;

use super::persistence::ReplicaMarker;
use super::{
    Core, DataOutput, FORTUNA_STATUS_CONFLICT, FORTUNA_STATUS_INTERNAL_ERROR,
    FORTUNA_STATUS_NOT_INITIALIZED, FORTUNA_STATUS_OK, FORTUNA_STATUS_UNAUTHORIZED, INTERNAL_ERROR,
    INVALID_JSON, NOT_INITIALIZED, current_core, read_json, serialize,
};

/// The core holds no local copy (409).
pub(crate) const NOT_A_REPLICA: &str = "not-a-replica";

const INVALID_TOKEN: &str = "The token is invalid or expired.";

/// The refusal `code` answers with `status`, its message beside it: the envelope's `data` is
/// `{"code": code}` and `errors[0]` the human message.
pub(crate) fn refusal(status: c_int, code: &str) -> (c_int, String) {
    let message = match code {
        NOT_A_REPLICA => "This core does not hold a local copy.",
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

/// A replica request: the common `{token, route, query, body}` of the exports.
///
/// `route` and `query` are read by the operations the next tasks add.
#[derive(Debug, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
#[allow(dead_code)]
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
