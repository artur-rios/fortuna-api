//! The local copy's marker and summary (`native_replica` and its outbox, conflict and refresh
//! tables, schema version 11).

use rusqlite::{Connection, OptionalExtension, TransactionBehavior, params};
use serde_json::{Value, json};
use uuid::Uuid;

use super::{DATA_IMPORT, NativeStore, StoreError};
use crate::operation::DEFAULT_CURRENCY;

/// The display name a copy's profile has until its archive's profile is restored.
const STARTING_DISPLAY_NAME: &str = "Fortuna";

/// The live `attachments` records whose body has no `content`: files this device has not
/// downloaded. The count in the replica summary and the attachment route's
/// `attachment-not-downloaded` refusal read it, so both say the same thing.
pub(crate) const MISSING_ATTACHMENT_PREDICATE: &str = "resource = 'attachments' AND is_deleted = 0
     AND json_extract(body_json, '$.content') IS NULL";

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
