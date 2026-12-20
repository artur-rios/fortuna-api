//! The local copy's marker, summary and outbox (`native_replica` and its outbox, conflict and
//! refresh tables, schema version 11).

use std::collections::{BTreeMap, BTreeSet};

use rusqlite::{Connection, OptionalExtension, TransactionBehavior, params};
use serde_json::{Value, json};
use uuid::Uuid;

use super::{DATA_IMPORT, NativeStore, StoreError};
use crate::capture::{CallCapture, WriteNotes};
use crate::operation::DEFAULT_CURRENCY;

/// The display name a copy's profile has until its archive's profile is restored.
const STARTING_DISPLAY_NAME: &str = "Fortuna";

/// The live `attachments` records whose body has no `content`: files this device has not
/// downloaded. The count in the replica summary and the attachment route's
/// `attachment-not-downloaded` refusal read it, so both say the same thing.
pub(crate) const MISSING_ATTACHMENT_PREDICATE: &str = "resource = 'attachments' AND is_deleted = 0
     AND json_extract(body_json, '$.content') IS NULL";

/// A pending write, as `native_replica_outbox` stores it: the JSON columns are kept as their
/// text.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct OutboxEntry {
    pub(crate) sequence: i64,
    pub(crate) replay_id: String,
    pub(crate) method: String,
    pub(crate) route: String,
    pub(crate) query_json: String,
    pub(crate) body_json: Option<String>,
    pub(crate) upload_json: Option<String>,
    pub(crate) assigned_ids_json: String,
    pub(crate) base_versions_json: String,
    pub(crate) target_id: Option<String>,
    pub(crate) touched_json: String,
    pub(crate) made_at: String,
}

impl OutboxEntry {
    /// The entry as `fortuna_replica_outbox` answers it (contract §4, `Entry`). `ifMatch` is the
    /// target's base version, read now, so a settle that substitutes it moves it too.
    fn to_contract(&self) -> Result<Value, StoreError> {
        let parse = |text: &str| serde_json::from_str::<Value>(text).map_err(|_| StoreError);
        let optional = |text: &Option<String>| text.as_deref().map_or(Ok(Value::Null), parse);
        let base_versions = parse(&self.base_versions_json)?;
        let if_match = self
            .target_id
            .as_deref()
            .and_then(|target| base_versions.get(target))
            .cloned()
            .unwrap_or(Value::Null);
        Ok(json!({
            "sequence": self.sequence,
            "replayId": self.replay_id,
            "method": self.method,
            "route": self.route,
            "query": parse(&self.query_json)?,
            "body": optional(&self.body_json)?,
            "upload": optional(&self.upload_json)?,
            "assignedIds": parse(&self.assigned_ids_json)?,
            "baseVersions": base_versions,
            "ifMatch": if_match,
            "madeAt": self.made_at,
        }))
    }
}

/// Whether `entry` names one of `ids`: its route, query or body text holds one (any case), or
/// one is among the ids it assigned, the records it touched, or its target. The upload is not
/// read: base64 has no `-`, so it never holds a hyphenated id. `records` refuses to apply what a
/// pending entry names, and a refused entry takes the later entries naming its records with it.
#[cfg_attr(
    not(test),
    expect(
        dead_code,
        reason = "`records` (outbox-not-empty) and `refuse` (its dependants) call it next"
    )
)]
pub(crate) fn entry_names_any(entry: &OutboxEntry, ids: &BTreeSet<Uuid>) -> bool {
    let text = [
        Some(entry.route.as_str()),
        Some(entry.query_json.as_str()),
        entry.body_json.as_deref(),
    ]
    .into_iter()
    .flatten()
    .collect::<Vec<_>>()
    .join("\n")
    .to_lowercase();
    let parsed = |text: &str| Uuid::parse_str(text).ok();
    let assigned = serde_json::from_str::<BTreeMap<String, String>>(&entry.assigned_ids_json)
        .unwrap_or_default();
    let touched = serde_json::from_str::<Vec<String>>(&entry.touched_json).unwrap_or_default();
    ids.iter().any(|id| text.contains(&id.to_string()))
        || assigned
            .values()
            .chain(&touched)
            .chain(&entry.target_id)
            .filter_map(|id| parsed(id))
            .any(|id| ids.contains(&id))
}

/// The owner's version of record `id` on the server: its `sync_version`, or 0 when it has none
/// (a record this device created, not settled yet) or is not stored.
pub(crate) fn sync_version(
    connection: &Connection,
    user_id: Uuid,
    id: Uuid,
) -> rusqlite::Result<i64> {
    connection
        .query_row(
            "SELECT sync_version FROM native_offline_record
             WHERE user_id = ?1 AND public_id = ?2 LIMIT 1",
            params![user_id.to_string(), id.to_string()],
            |row| row.get::<_, Option<i64>>(0),
        )
        .optional()
        .map(|version| version.flatten().unwrap_or(0))
}

/// Records what one transaction of the captured `call` wrote (`notes`) in its outbox entry, in
/// that transaction: the call's first such transaction inserts the entry, made at `timestamp`; a
/// later one (a transaction update after its statement plan) adds its ids to it. Returns the
/// entry's sequence.
pub(crate) fn record_entry(
    connection: &Connection,
    call: &CallCapture,
    notes: &WriteNotes,
    timestamp: &str,
) -> Result<i64, StoreError> {
    let mut merged = call.notes.clone();
    merged.merge(notes);
    let assigned = serde_json::to_string(&merged.assigned).map_err(|_| StoreError)?;
    let touched = serde_json::to_string(&merged.touched).map_err(|_| StoreError)?;
    if let Some(sequence) = call.sequence {
        connection
            .execute(
                "UPDATE native_replica_outbox SET assigned_ids_json = ?1, touched_json = ?2
                 WHERE sequence = ?3",
                params![assigned, touched, sequence],
            )
            .map_err(|_| StoreError)?;
        return Ok(sequence);
    }
    let request = &call.request;
    let text = |value: &Value| serde_json::to_string(value).map_err(|_| StoreError);
    let base_versions = match request.target {
        Some(target) => {
            let version = call.base.map_or(0, |(_, version)| version);
            json!({ target.to_string(): version })
        }
        None => json!({}),
    };
    connection
        .execute(
            "INSERT INTO native_replica_outbox(replay_id, method, route, query_json, body_json,
                 upload_json, assigned_ids_json, base_versions_json, target_id, touched_json,
                 made_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)",
            params![
                call.replay_id.to_string(),
                request.method,
                request.route,
                text(&request.query)?,
                request.body.as_ref().map(text).transpose()?,
                request.upload.as_ref().map(text).transpose()?,
                assigned,
                text(&base_versions)?,
                request.target.map(|target| target.to_string()),
                touched,
                timestamp
            ],
        )
        .map_err(|_| StoreError)?;
    Ok(connection.last_insert_rowid())
}

/// The pending entries, oldest first, at most `limit` of them.
pub(crate) fn outbox_on(
    connection: &Connection,
    limit: Option<usize>,
) -> rusqlite::Result<Vec<OutboxEntry>> {
    let limit = limit.map_or(-1, |limit| i64::try_from(limit).unwrap_or(i64::MAX));
    let mut statement = connection.prepare(
        "SELECT sequence, replay_id, method, route, query_json, body_json, upload_json,
                assigned_ids_json, base_versions_json, target_id, touched_json, made_at
         FROM native_replica_outbox ORDER BY sequence LIMIT ?1",
    )?;
    statement
        .query_map([limit], |row| {
            Ok(OutboxEntry {
                sequence: row.get(0)?,
                replay_id: row.get(1)?,
                method: row.get(2)?,
                route: row.get(3)?,
                query_json: row.get(4)?,
                body_json: row.get(5)?,
                upload_json: row.get(6)?,
                assigned_ids_json: row.get(7)?,
                base_versions_json: row.get(8)?,
                target_id: row.get(9)?,
                touched_json: row.get(10)?,
                made_at: row.get(11)?,
            })
        })?
        .collect()
}

/// What [`NativeStore::begin_replica`] did.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum ReplicaStart {
    /// The copy's user, marker and import job were written.
    Started { user_id: Uuid, job_id: Uuid },
    /// The core has a local account, records, or a copy (a start in progress included).
    NotEmpty,
}

/// The row that makes a core a local copy.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct ReplicaMarker {
    pub(crate) user_id: Uuid,
    pub(crate) server_address: String,
    pub(crate) subject: String,
    pub(crate) cursor: Option<String>,
    pub(crate) device_key_hash: [u8; 32],
    pub(crate) import_job_id: Uuid,
    pub(crate) ready: bool,
}

impl NativeStore {
    /// The copy's marker, if this core holds a copy.
    pub(crate) fn replica_marker(&self) -> Result<Option<ReplicaMarker>, StoreError> {
        self.with_connection(|connection| {
            connection
                .query_row(
                    "SELECT user_id, server_address, subject, cursor, device_key_hash,
                            import_job_id, ready
                     FROM native_replica WHERE singleton = 1",
                    [],
                    |row| {
                        let user_id: String = row.get(0)?;
                        let hash: Vec<u8> = row.get(4)?;
                        let job: String = row.get(5)?;
                        Ok((
                            user_id,
                            row.get::<_, String>(1)?,
                            row.get::<_, String>(2)?,
                            row.get::<_, Option<String>>(3)?,
                            hash,
                            job,
                            row.get::<_, bool>(6)?,
                        ))
                    },
                )
                .optional()
        })?
        .map(
            |(user_id, server_address, subject, cursor, hash, job, ready)| {
                Ok(ReplicaMarker {
                    user_id: Uuid::parse_str(&user_id).map_err(|_| StoreError)?,
                    server_address,
                    subject,
                    cursor,
                    device_key_hash: hash.try_into().map_err(|_| StoreError)?,
                    import_job_id: Uuid::parse_str(&job).map_err(|_| StoreError)?,
                    ready,
                })
            },
        )
        .transpose()
    }

    /// Starts a local copy, in one transaction, unless the core holds a local account, a record
    /// or a copy already: a new profile, the copy's marker (not ready, no cursor) and the
    /// pending archive import (`{"mode": "replica"}`) that restores the copy.
    pub(crate) fn begin_replica(
        &self,
        server_address: &str,
        subject: &str,
        device_key_hash: &[u8; 32],
        timestamp: &str,
    ) -> Result<ReplicaStart, StoreError> {
        let mut connection = self.open()?;
        // IMMEDIATE takes the write lock up front: two starts serialize on the check.
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let occupied: bool = transaction
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM native_local_account)
                     OR EXISTS(SELECT 1 FROM native_offline_record)
                     OR EXISTS(SELECT 1 FROM native_replica)",
                [],
                |row| row.get(0),
            )
            .map_err(|_| StoreError)?;
        if occupied {
            return Ok(ReplicaStart::NotEmpty);
        }
        let user_id = Uuid::new_v4();
        let job_id = Uuid::new_v4();
        let user = user_id.to_string();
        let job = job_id.to_string();
        let request = json!({"mode": "replica"}).to_string();
        let written = transaction
            .execute(
                "INSERT INTO native_user_profile(
                     public_id, display_name, display_currency, created_at, updated_at)
                 VALUES (?1, ?2, ?3, ?4, ?4)",
                params![user, STARTING_DISPLAY_NAME, DEFAULT_CURRENCY, timestamp],
            )
            .and_then(|_| {
                transaction.execute(
                    "INSERT INTO native_replica(singleton, user_id, server_address, subject,
                         cursor, device_key_hash, import_job_id, ready, started_at)
                     VALUES (1, ?1, ?2, ?3, NULL, ?4, ?5, 0, ?6)",
                    params![
                        user,
                        server_address,
                        subject,
                        &device_key_hash[..],
                        job,
                        timestamp
                    ],
                )
            })
            .and_then(|_| {
                transaction.execute(
                    "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                         request_json, created_at, updated_at)
                     VALUES (?1, ?2, ?3, 1, 0, ?4, ?5, ?5)",
                    params![job, user, DATA_IMPORT, request, timestamp],
                )
            });
        written.map_err(|_| StoreError)?;
        transaction.commit().map_err(|_| StoreError)?;
        Ok(ReplicaStart::Started { user_id, job_id })
    }

    /// Undoes the unfinished start of `user_id`'s copy, in one transaction: its import job,
    /// its marker, its records and audit trail, and its profile, so the core is as it was
    /// before the start. A copy that is ready, or another user's, is left alone.
    pub(crate) fn discard_replica_start(&self, user_id: Uuid) -> Result<(), StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        discard_start_on(&transaction, &user_id.to_string()).map_err(|_| StoreError)?;
        transaction.commit().map_err(|_| StoreError)
    }

    /// At initialization: a start whose import never finished (the process stopped meanwhile)
    /// is undone, as [`Self::discard_replica_start`] does. Its archive was held only in memory.
    pub(crate) fn discard_unfinished_replica(&self) -> Result<(), StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let unfinished: Option<String> = transaction
            .query_row(
                "SELECT user_id FROM native_replica WHERE singleton = 1 AND ready = 0",
                [],
                |row| row.get(0),
            )
            .optional()
            .map_err(|_| StoreError)?;
        if let Some(user) = unfinished {
            discard_start_on(&transaction, &user).map_err(|_| StoreError)?;
        }
        transaction.commit().map_err(|_| StoreError)
    }

    /// The pending entries as `GET /api/replica/outbox` answers them, oldest first, at most
    /// `limit` of them.
    pub(crate) fn outbox_entries(&self, limit: usize) -> Result<Vec<Value>, StoreError> {
        self.with_connection(|connection| outbox_on(connection, Some(limit)))?
            .iter()
            .map(OutboxEntry::to_contract)
            .collect()
    }

    /// What `GET /api/replica` answers, or `None` without a copy.
    pub(crate) fn replica_summary(&self) -> Result<Option<Value>, StoreError> {
        self.with_connection(|connection| {
            let Some((address, subject, cursor)) = connection
                .query_row(
                    "SELECT server_address, subject, cursor FROM native_replica
                     WHERE singleton = 1",
                    [],
                    |row| {
                        Ok((
                            row.get::<_, String>(0)?,
                            row.get::<_, String>(1)?,
                            row.get::<_, Option<String>>(2)?,
                        ))
                    },
                )
                .optional()?
            else {
                return Ok(None);
            };
            let pending = count(connection, "SELECT COUNT(*) FROM native_replica_outbox")?;
            let conflicts = count(connection, "SELECT COUNT(*) FROM native_replica_conflict")?;
            let missing = count(
                connection,
                &format!("SELECT COUNT(*) FROM native_offline_record WHERE {MISSING_ATTACHMENT_PREDICATE}"),
            )?;
            let mut statement =
                connection.prepare("SELECT record_id FROM native_replica_refresh ORDER BY record_id")?;
            let to_refresh = statement
                .query_map([], |row| row.get::<_, String>(0))?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            Ok(Some(json!({
                "serverAddress": address,
                "subject": subject,
                "cursor": cursor,
                "pending": pending,
                "conflicts": conflicts,
                "missingAttachments": missing,
                "toRefresh": to_refresh,
            })))
        })
    }
}

/// See [`NativeStore::discard_replica_start`]: the rows a start, and a restore that did not
/// roll back, wrote for `user`, children first.
fn discard_start_on(connection: &Connection, user: &str) -> rusqlite::Result<()> {
    let unfinished: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM native_replica
                       WHERE singleton = 1 AND user_id = ?1 AND ready = 0)",
        [user],
        |row| row.get(0),
    )?;
    if !unfinished {
        return Ok(());
    }
    for sql in [
        "DELETE FROM native_replica WHERE user_id = ?1",
        "DELETE FROM native_operation_job WHERE user_id = ?1",
        "DELETE FROM native_offline_record WHERE user_id = ?1",
        "DELETE FROM native_audit_entry WHERE subject_reference IN (
             SELECT subject_reference FROM native_audit_subject WHERE user_id = ?1)",
        "DELETE FROM native_audit_subject WHERE user_id = ?1",
        "DELETE FROM native_user_profile WHERE public_id = ?1",
    ] {
        connection.execute(sql, [user])?;
    }
    Ok(())
}

fn count(connection: &Connection, sql: &str) -> rusqlite::Result<i64> {
    connection.query_row(sql, [], |row| row.get(0))
}

#[cfg(test)]
mod tests {
    use std::collections::BTreeSet;

    use super::*;

    const NAMED: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";

    fn entry() -> OutboxEntry {
        OutboxEntry {
            sequence: 1,
            replay_id: Uuid::new_v4().to_string(),
            method: "POST".to_owned(),
            route: "/api/transactions".to_owned(),
            query_json: "{}".to_owned(),
            body_json: None,
            upload_json: None,
            assigned_ids_json: "{}".to_owned(),
            base_versions_json: "{}".to_owned(),
            target_id: None,
            touched_json: "[]".to_owned(),
            made_at: "2026-12-20T10:00:00Z".to_owned(),
        }
    }

    fn names(entry: &OutboxEntry) -> bool {
        entry_names_any(entry, &BTreeSet::from([Uuid::parse_str(NAMED).unwrap()]))
    }

    #[test]
    fn given_an_entry_naming_an_id_anywhere_but_its_upload_then_it_names_it() {
        let mut ways: Vec<OutboxEntry> = Vec::new();
        let mut way = |change: &dyn Fn(&mut OutboxEntry)| {
            let mut named = entry();
            change(&mut named);
            ways.push(named);
        };
        way(&|entry| entry.route = format!("/api/transactions/{NAMED}/tags/x"));
        way(&|entry| entry.query_json = json!({"accountId": NAMED}).to_string());
        way(&|entry| {
            entry.body_json = Some(json!({"financialAccountId": NAMED.to_uppercase()}).to_string());
        });
        way(&|entry| entry.assigned_ids_json = json!({"id": NAMED}).to_string());
        way(&|entry| entry.touched_json = json!([NAMED]).to_string());
        way(&|entry| entry.target_id = Some(NAMED.to_owned()));

        for named in &ways {
            assert!(names(named), "{:?}", named.route);
        }
        assert!(!names(&entry()));
    }

    #[test]
    fn given_an_id_only_in_the_upload_then_the_entry_does_not_name_it() {
        let mut uploaded = entry();
        uploaded.upload_json = Some(
            json!({"fileName": format!("{NAMED}.pdf"), "contentType": "application/pdf",
                "content": NAMED})
            .to_string(),
        );

        assert!(!names(&uploaded));
    }
}
