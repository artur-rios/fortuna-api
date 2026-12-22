//! The changes the server refused: an outbox entry it refused, moved with the later entries that
//! depend on it to `native_replica_conflict`, and the conflict list (contract section 4, refuse
//! and conflicts).

use std::collections::{BTreeMap, BTreeSet};

use rusqlite::{Connection, OptionalExtension, TransactionBehavior, params};
use serde_json::Value;
use uuid::Uuid;

use super::{
    Applied, ApplyOutcome, ENTRY_COLUMNS, NativeStore, OutboxEntry, SettleOutcome, StoreError,
    bring_in, derive_applied, entry_names_any, entry_of, outbox_on, recompute_statements,
    replica_user,
};
use crate::replica::{
    ConflictSettlement, DEPENDS_ON_REFUSED, DEPENDS_ON_REFUSED_MESSAGE, ServerRefusal,
};

/// A refused entry, as `native_replica_conflict` stores it.
struct Conflict {
    entry: OutboxEntry,
    id: String,
    refused_at: String,
    status: i64,
    code: Option<String>,
    message: String,
    depends_on: Option<i64>,
}

impl Conflict {
    /// The conflict as `fortuna_replica_conflicts` answers it (contract section 4, `Conflict`):
    /// its entry, `ifMatch` included, and why the server refused it.
    fn to_contract(&self) -> Result<Value, StoreError> {
        let mut contract = self.entry.to_contract()?;
        let fields = contract.as_object_mut().ok_or(StoreError)?;
        fields.insert("id".to_owned(), Value::from(self.id.as_str()));
        fields.insert(
            "refusedAt".to_owned(),
            Value::from(self.refused_at.as_str()),
        );
        fields.insert("status".to_owned(), Value::from(self.status));
        fields.insert("code".to_owned(), Value::from(self.code.as_deref()));
        fields.insert("message".to_owned(), Value::from(self.message.as_str()));
        fields.insert("dependsOn".to_owned(), Value::from(self.depends_on));
        Ok(contract)
    }
}

/// Every conflict, oldest first by sequence.
fn conflicts_on(connection: &Connection) -> rusqlite::Result<Vec<Conflict>> {
    let mut statement = connection.prepare(&format!(
        "SELECT {ENTRY_COLUMNS}, id, refused_at, status, code, message, depends_on
         FROM native_replica_conflict ORDER BY sequence"
    ))?;
    statement
        .query_map([], |row| {
            Ok(Conflict {
                entry: entry_of(row)?,
                id: row.get(12)?,
                refused_at: row.get(13)?,
                status: row.get(14)?,
                code: row.get(15)?,
                message: row.get(16)?,
                depends_on: row.get(17)?,
            })
        })?
        .collect()
}

/// The records `entry` touched or created: its touched ids and its assigned ids. A column that
/// does not parse is a [`StoreError`], never an entry with no records.
fn records_of(entry: &OutboxEntry) -> Result<BTreeSet<Uuid>, StoreError> {
    let assigned = serde_json::from_str::<BTreeMap<String, String>>(&entry.assigned_ids_json)
        .map_err(|_| StoreError)?;
    let touched =
        serde_json::from_str::<Vec<String>>(&entry.touched_json).map_err(|_| StoreError)?;
    assigned
        .into_values()
        .chain(touched)
        .map(|id| Uuid::parse_str(&id).map_err(|_| StoreError))
        .collect()
}

/// The records of the conflict `sequence` and of the conflicts that depend on it, transitively:
/// what its refusal answered. A dependant always comes after what it depends on, so one pass in
/// sequence order finds them all.
fn refused_records(conflicts: &[Conflict], sequence: i64) -> Result<Vec<Uuid>, StoreError> {
    let mut moved = BTreeSet::from([sequence]);
    let mut records = BTreeSet::new();
    for conflict in conflicts {
        let depends = conflict
            .depends_on
            .is_some_and(|depends_on| moved.contains(&depends_on));
        if conflict.entry.sequence == sequence || depends {
            moved.insert(conflict.entry.sequence);
            records.extend(records_of(&conflict.entry)?);
        }
    }
    Ok(records.into_iter().collect())
}

/// See [`NativeStore::refuse_entry`], in `connection`'s transaction: `Ok(Some((ids, moved)))`,
/// where `moved` says whether anything was written for the caller to commit.
fn refuse_on(
    connection: &Connection,
    sequence: i64,
    refusal: &ServerRefusal,
    timestamp: &str,
) -> Result<Option<(Vec<Uuid>, bool)>, StoreError> {
    let conflicts = conflicts_on(connection).map_err(|_| StoreError)?;
    if conflicts
        .iter()
        .any(|conflict| conflict.entry.sequence == sequence)
    {
        return Ok(Some((refused_records(&conflicts, sequence)?, false)));
    }
    let pending = outbox_on(connection, None).map_err(|_| StoreError)?;
    let Some(start) = pending.iter().position(|entry| entry.sequence == sequence) else {
        return Ok(None);
    };
    // The refused entry, then each later entry naming a record of the ones moved before it,
    // with the sequence of the earliest of those it names.
    let mut records = records_of(&pending[start])?;
    let mut moved: Vec<(i64, BTreeSet<Uuid>, Option<i64>)> =
        vec![(sequence, records.clone(), None)];
    for entry in &pending[start + 1..] {
        if !entry_names_any(entry, &records)? {
            continue;
        }
        let mut depends_on = None;
        for (earlier, earlier_records, _) in &moved {
            if entry_names_any(entry, earlier_records)? {
                depends_on = Some(*earlier);
                break;
            }
        }
        // `records` is the union of the moved entries' records: one of them is named.
        let depends_on = depends_on.ok_or(StoreError)?;
        let own = records_of(entry)?;
        records.extend(&own);
        moved.push((entry.sequence, own, Some(depends_on)));
    }
    for (moved_sequence, _, depends_on) in &moved {
        let (code, message) = match depends_on {
            None => (refusal.code.as_deref(), refusal.message.as_str()),
            Some(_) => (Some(DEPENDS_ON_REFUSED), DEPENDS_ON_REFUSED_MESSAGE),
        };
        connection
            .execute(
                &format!(
                    "INSERT INTO native_replica_conflict({ENTRY_COLUMNS}, id, refused_at, status,
                         code, message, depends_on)
                     SELECT {ENTRY_COLUMNS}, ?1, ?2, ?3, ?4, ?5, ?6
                     FROM native_replica_outbox WHERE sequence = ?7"
                ),
                params![
                    Uuid::new_v4().to_string(),
                    timestamp,
                    refusal.status,
                    code,
                    message,
                    depends_on,
                    moved_sequence
                ],
            )
            .and_then(|_| {
                connection.execute(
                    "DELETE FROM native_replica_outbox WHERE sequence = ?1",
                    [moved_sequence],
                )
            })
            .map_err(|_| StoreError)?;
    }
    for record in &records {
        connection
            .execute(
                "INSERT OR IGNORE INTO native_replica_refresh(record_id) VALUES (?1)",
                [record.to_string()],
            )
            .map_err(|_| StoreError)?;
    }
    Ok(Some((records.into_iter().collect(), true)))
}

/// See [`NativeStore::settle_conflict`], in `connection`'s transaction, which the caller
/// commits only when it answers [`SettleOutcome::Settled`].
fn settle_conflict_on(
    connection: &Connection,
    id: &str,
    settlement: &ConflictSettlement,
) -> Result<SettleOutcome, StoreError> {
    let Some(sequence) = connection
        .query_row(
            "SELECT sequence FROM native_replica_conflict WHERE id = ?1",
            [id],
            |row| row.get::<_, i64>(0),
        )
        .optional()
        .map_err(|_| StoreError)?
    else {
        return Ok(SettleOutcome::NotFound);
    };
    let user = replica_user(connection)?;
    let mut applied = Applied::default();
    if let ApplyOutcome::Refused(reason) = bring_in(
        connection,
        &user,
        sequence,
        &settlement.superseded,
        &settlement.records,
        &mut applied,
    )? {
        return Ok(SettleOutcome::Refused(reason));
    }
    derive_applied(connection, &user, &applied)?;
    recompute_statements(connection, &user, &applied.statements)?;
    connection
        .execute("DELETE FROM native_replica_conflict WHERE id = ?1", [id])
        .map_err(|_| StoreError)?;
    Ok(SettleOutcome::Settled)
}

impl NativeStore {
    /// Moves the pending entry `sequence`, which the server refused for `refusal`, to the
    /// conflicts, in one transaction, with every later pending entry that names one of the
    /// records the moved entries touched or created (transitively: a moved entry's records join
    /// the set), as [`entry_names_any`] reads it. The refused entry keeps the server's reason; a
    /// dependant gets its status, the code [`DEPENDS_ON_REFUSED`] and the sequence of the
    /// earliest moved entry it names. Every record of the moved entries waits in
    /// `native_replica_refresh` until the server's versions are applied. Answers those records,
    /// sorted; for a sequence that is a conflict already, the records its refusal answered,
    /// read from the conflicts, changing nothing; `None` when no entry or conflict has it. The
    /// records themselves are left as they are.
    pub(crate) fn refuse_entry(
        &self,
        sequence: i64,
        refusal: &ServerRefusal,
        timestamp: &str,
    ) -> Result<Option<Vec<Uuid>>, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let Some((records, moved)) = refuse_on(&transaction, sequence, refusal, timestamp)? else {
            return Ok(None);
        };
        if moved {
            transaction.commit().map_err(|_| StoreError)?;
        }
        Ok(Some(records))
    }

    /// The conflicts as `GET /api/replica/conflicts` answers them, oldest first.
    pub(crate) fn conflicts(&self) -> Result<Vec<Value>, StoreError> {
        self.with_connection(conflicts_on)?
            .iter()
            .map(Conflict::to_contract)
            .collect()
    }

    /// Whether there is a conflict `id`.
    pub(crate) fn conflict_exists(&self, id: &str) -> Result<bool, StoreError> {
        self.with_connection(|connection| {
            connection.query_row(
                "SELECT EXISTS(SELECT 1 FROM native_replica_conflict WHERE id = ?1)",
                [id],
                |row| row.get::<_, bool>(0),
            )
        })
    }

    /// Removes the conflict `id` (a lowercase GUID): whether there was one.
    pub(crate) fn discard_conflict(&self, id: &str) -> Result<bool, StoreError> {
        self.with_connection(|connection| {
            connection.execute("DELETE FROM native_replica_conflict WHERE id = ?1", [id])
        })
        .map(|removed| removed > 0)
    }

    /// Brings the conflict `id`'s (a lowercase GUID) Redo, which the server accepted, into the
    /// copy (contract section 4, conflict settle), in one transaction, all or nothing: (1) each
    /// superseded device id is rewritten to the server's in every record, every pending entry
    /// and other conflict and every statement to recompute, as a settle does; (2) `records`
    /// are applied verbatim at their own versions, with no outbox guard, and leave the ids to
    /// refresh; (3) the conflict is removed. Nothing is substituted into any entry's base
    /// versions, and nothing it writes is an outbox or audit entry. [`SettleOutcome::NotFound`]
    /// when there is no such conflict, [`SettleOutcome::Refused`] when a record is refused:
    /// then nothing changed.
    pub(crate) fn settle_conflict(
        &self,
        id: &str,
        settlement: &ConflictSettlement,
    ) -> Result<SettleOutcome, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let outcome = settle_conflict_on(&transaction, id, settlement)?;
        if outcome == SettleOutcome::Settled {
            transaction.commit().map_err(|_| StoreError)?;
        }
        Ok(outcome)
    }

    /// Records that the server refused the conflict `id`'s Redo for `refusal`, at `timestamp`:
    /// it takes the new reason and depends on nothing (the server refused it on its own), keeping
    /// its sequence and so its place. Whether there was one.
    pub(crate) fn refuse_conflict_again(
        &self,
        id: &str,
        refusal: &ServerRefusal,
        timestamp: &str,
    ) -> Result<bool, StoreError> {
        self.with_connection(|connection| {
            connection.execute(
                "UPDATE native_replica_conflict
                 SET status = ?1, code = ?2, message = ?3, refused_at = ?4, depends_on = NULL
                 WHERE id = ?5",
                params![refusal.status, refusal.code, refusal.message, timestamp, id],
            )
        })
        .map(|changed| changed > 0)
    }
}
