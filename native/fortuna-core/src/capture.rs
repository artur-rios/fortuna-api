//! The call capture: while a local copy executes a write route, the request it executed and
//! what its committed transactions wrote, so the write's outbox entry is recorded in the write's
//! own transaction (`persistence::transact_on`). The capture is per thread: a route runs on the
//! thread that called its export, and the web core has one thread.

use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet};

use chrono::NaiveDate;
use serde_json::Value;
use uuid::Uuid;

/// The role a created record plays in the write that created it (contract §2): the key of its
/// id in the entry's `assignedIds`, which the server uses for the record it creates.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Role<'a> {
    /// The write's main record.
    Id,
    /// A transfer's leg out of its origin.
    Outbound,
    /// A transfer's leg into its destination.
    Inbound,
    /// The transfer a statement settle records.
    Transfer,
    /// An installment plan's installment `n`, 1-based.
    Charge(usize),
    /// A card's statement for the cycle closing on `closing`.
    Statement { card: Uuid, closing: NaiveDate },
    /// A recurring rule's occurrence due on `date`.
    Occurrence { rule: Uuid, date: NaiveDate },
    /// A counterparty created by name, by its normalized name.
    Counterparty(&'a str),
    /// A category created by name, by its normalized path.
    Category(&'a str),
    /// The root `Transfers` category, created on first use.
    CategoryTransfers,
}

impl Role<'_> {
    /// The role as the contract spells it.
    pub(crate) fn key(&self) -> String {
        match self {
            Self::Id => "id".to_owned(),
            Self::Outbound => "outbound".to_owned(),
            Self::Inbound => "inbound".to_owned(),
            Self::Transfer => "transfer".to_owned(),
            Self::Charge(number) => format!("charge:{number}"),
            Self::Statement { card, closing } => format!("statement:{card}:{closing}"),
            Self::Occurrence { rule, date } => format!("occurrence:{rule}:{date}"),
            Self::Counterparty(name) => format!("counterparty:{name}"),
            Self::Category(path) => format!("category:{path}"),
            Self::CategoryTransfers => "category:transfers".to_owned(),
        }
    }
}

/// What one transaction wrote: the records it created, by role, and every record it created,
/// changed or removed.
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub(crate) struct WriteNotes {
    pub(crate) assigned: BTreeMap<String, Uuid>,
    pub(crate) touched: BTreeSet<Uuid>,
}

/// The request a captured call executed, as its outbox entry replays it.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct CapturedRequest {
    pub(crate) method: &'static str,
    /// The concrete path: the route's template with its values filled in.
    pub(crate) route: String,
    pub(crate) query: Value,
    pub(crate) body: Option<Value>,
    /// An attachment's file, `{fileName, contentType, content}`, taken out of the body.
    pub(crate) upload: Option<Value>,
    /// The record the route updates, deletes or restores, whose base version the entry keeps.
    pub(crate) target: Option<Uuid>,
}

/// A captured call: its request and its replay id. The call's one write that touches records
/// records its entry (`replica_store::record_entry`).
#[derive(Debug)]
pub(crate) struct CallCapture {
    pub(crate) request: CapturedRequest,
    pub(crate) replay_id: Uuid,
    /// The target and its `sync_version` (0 without one), read before the call's first write.
    pub(crate) base: Option<(Uuid, i64)>,
}

thread_local! {
    static CALL: RefCell<Option<CallCapture>> = const { RefCell::new(None) };
}

/// Ends the capture [`begin`] started when it is dropped, a panic's unwinding included.
#[must_use = "the capture ends when the guard is dropped"]
pub(crate) struct CaptureGuard(());

impl Drop for CaptureGuard {
    fn drop(&mut self) {
        CALL.with(|call| call.borrow_mut().take());
    }
}

/// Captures the writes this thread commits until the guard is dropped, as `request`'s, under a
/// new replay id.
pub(crate) fn begin(request: CapturedRequest) -> CaptureGuard {
    CALL.with(|call| {
        *call.borrow_mut() = Some(CallCapture {
            request,
            replay_id: Uuid::new_v4(),
            base: None,
        });
    });
    CaptureGuard(())
}

/// Runs `work` on this thread's captured call, if one is being captured.
pub(crate) fn with_call<T>(work: impl FnOnce(&mut CallCapture) -> T) -> Option<T> {
    CALL.with(|call| call.borrow_mut().as_mut().map(work))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn request() -> CapturedRequest {
        CapturedRequest {
            method: "POST",
            route: "/api/tags".to_owned(),
            query: Value::Object(serde_json::Map::new()),
            body: None,
            upload: None,
            target: None,
        }
    }

    #[test]
    fn given_no_capture_when_a_call_is_asked_for_then_none() {
        assert_eq!(None, with_call(|call| call.replay_id));
    }

    #[test]
    fn given_a_capture_when_its_guard_is_dropped_then_it_ends() {
        let guard = begin(request());
        assert_eq!(
            Some("/api/tags".to_owned()),
            with_call(|call| call.request.route.clone())
        );

        drop(guard);

        assert_eq!(None, with_call(|call| call.replay_id));
    }

    #[test]
    fn given_a_capture_when_its_call_panics_then_it_ends() {
        let unwound = std::panic::catch_unwind(|| {
            let _guard = begin(request());
            panic!("the route failed");
        });

        assert!(unwound.is_err());
        assert_eq!(None, with_call(|call| call.replay_id));
    }

    #[test]
    fn given_each_role_when_keyed_then_it_is_spelled_as_the_contract_says() {
        let (card, rule) = (Uuid::new_v4(), Uuid::new_v4());
        let day = NaiveDate::from_ymd_opt(2026, 2, 20).unwrap();
        let roles = [
            (Role::Id, "id".to_owned()),
            (Role::Outbound, "outbound".to_owned()),
            (Role::Inbound, "inbound".to_owned()),
            (Role::Transfer, "transfer".to_owned()),
            (Role::Charge(3), "charge:3".to_owned()),
            (
                Role::Statement { card, closing: day },
                format!("statement:{card}:2026-02-20"),
            ),
            (
                Role::Occurrence { rule, date: day },
                format!("occurrence:{rule}:2026-02-20"),
            ),
            (
                Role::Counterparty("CORNER SHOP"),
                "counterparty:CORNER SHOP".to_owned(),
            ),
            (Role::Category("GROCERIES"), "category:GROCERIES".to_owned()),
            (Role::CategoryTransfers, "category:transfers".to_owned()),
        ];

        for (role, key) in roles {
            assert_eq!(key, role.key());
        }
    }
}
