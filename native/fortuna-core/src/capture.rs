//! The call capture: while a local copy executes a write route, the request it executed and
//! what its committed transactions wrote, so the write's outbox entry is recorded in the write's
//! own transaction (`persistence::transact_on`). The capture is per thread: a route runs on the
//! thread that called its export, and the web core has one thread.

use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet};

use serde_json::Value;
use uuid::Uuid;

/// The role a created record plays in the write that created it (contract §2): the key of its
/// id in the entry's `assignedIds`, which the server uses for the record it creates.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Role {
    /// The write's main record.
    Id,
}

impl Role {
    /// The role as the contract spells it.
    pub(crate) fn key(&self) -> String {
        match self {
            Self::Id => "id".to_owned(),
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

impl WriteNotes {
    /// Adds what `other` wrote; a role `other` assigned again keeps its later id.
    pub(crate) fn merge(&mut self, other: &Self) {
        self.assigned
            .extend(other.assigned.iter().map(|(role, id)| (role.clone(), *id)));
        self.touched.extend(other.touched.iter().copied());
    }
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

/// A captured call: its request, its replay id, and what its committed transactions wrote.
#[derive(Debug)]
pub(crate) struct CallCapture {
    pub(crate) request: CapturedRequest,
    pub(crate) replay_id: Uuid,
    /// The call's outbox entry, once a transaction of the call committed one.
    pub(crate) sequence: Option<i64>,
    /// The target and its `sync_version` (0 without one), read before the call's first write.
    pub(crate) base: Option<(Uuid, i64)>,
    /// What the call's committed transactions wrote.
    pub(crate) notes: WriteNotes,
}

impl CallCapture {
    /// Takes in a transaction that committed the call's entry `sequence` with `notes`.
    pub(crate) fn committed(&mut self, sequence: i64, notes: &WriteNotes) {
        self.sequence = Some(sequence);
        self.notes.merge(notes);
    }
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
            sequence: None,
            base: None,
            notes: WriteNotes::default(),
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
    fn given_two_commits_when_taken_in_then_notes_merge_and_sequence_is_kept() {
        let _guard = begin(request());
        let (first, second) = (Uuid::new_v4(), Uuid::new_v4());
        let mut created = WriteNotes::default();
        created.assigned.insert(Role::Id.key(), first);
        created.touched.insert(first);
        let mut changed = WriteNotes::default();
        changed.touched.insert(second);

        with_call(|call| call.committed(7, &created));
        with_call(|call| call.committed(7, &changed));

        let (sequence, notes) = with_call(|call| (call.sequence, call.notes.clone())).unwrap();
        assert_eq!(Some(7), sequence);
        assert_eq!(BTreeMap::from([("id".to_owned(), first)]), notes.assigned);
        assert_eq!(BTreeSet::from([first, second]), notes.touched);
    }
}
