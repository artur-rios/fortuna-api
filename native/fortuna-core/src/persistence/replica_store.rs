//! The local copy's marker and summary (`native_replica` and its outbox, conflict and refresh
//! tables, schema version 11).

use rusqlite::{Connection, OptionalExtension};
use serde_json::{Value, json};
use uuid::Uuid;

use super::{NativeStore, StoreError};

/// The live `attachments` records whose body has no `content`: files this device has not
/// downloaded. The count in the replica summary and the attachment route's
/// `attachment-not-downloaded` refusal read it, so both say the same thing.
pub(crate) const MISSING_ATTACHMENT_PREDICATE: &str = "resource = 'attachments' AND is_deleted = 0
     AND json_extract(body_json, '$.content') IS NULL";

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

fn count(connection: &Connection, sql: &str) -> rusqlite::Result<i64> {
    connection.query_row(sql, [], |row| row.get(0))
}
