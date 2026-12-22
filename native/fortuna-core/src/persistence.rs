use std::cell::RefCell;
use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::PathBuf;
use std::sync::Arc;

use rusqlite::{Connection, OptionalExtension, Transaction, TransactionBehavior, params};
use serde_json::{Map, Value};
use uuid::Uuid;

use crate::archive_format;
use crate::archive_import::RestorePlan;
use crate::capture::{self, Role, WriteNotes};
use crate::connection::{Connections, Lent};
use crate::operation::DEFAULT_CURRENCY;
use crate::personal_archive::{self, PersonalDataSnapshot, StoredRecord};

mod replica_store;

pub(crate) use replica_store::{
    ApplyOutcome, ContentOutcome, EndOutcome, Occupant, ReplicaMarker, ReplicaStart, SettleOutcome,
};

/// How an archive is restored: into an account that holds no records (`empty`), over the
/// account's records (`replace`), or as the start of a local copy (`replica`: as `empty`, into
/// the profile the start made, without the archive's import jobs).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum RestoreMode {
    Empty,
    Replace,
    Replica,
}

/// What a soft delete, a restore or a hard delete did to a record.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum DeletionOutcome {
    Changed,
    NotFound,
    /// A restore or a hard delete of a record that is not soft-deleted.
    NotSoftDeleted,
    /// A change to a transaction that belongs to, or paid, a settled credit-card statement.
    Frozen,
    /// A hard delete the HTTP host refuses while other records still need the record.
    Referenced(Refusal),
}

/// Why a hard delete is refused, as the HTTP host's lifecycle stores answer
/// (`docs/archive-format.md`, rule 11).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Refusal {
    /// A live transaction (or, for a category, a live recurring transaction) names it.
    LiveTransactions,
    /// A live goal names it.
    LiveGoal,
    /// Another record the HTTP host keeps (a budget, a goal, a recurring transaction, a live
    /// transfer leg, an installment or a statement settlement) still needs it.
    Dependents,
}

/// Whether any of the owner's records, other than `erased`, names one of the `erased` records
/// (resource and id) by the archive's references (`docs/archive-format.md`, "References").
pub(crate) fn named_by_others(
    connection: &Connection,
    user_id: Uuid,
    erased: &[(&str, Uuid)],
) -> Result<bool, StoreError> {
    let user = user_id.to_string();
    let mut targets: HashMap<&str, HashSet<String>> = HashMap::new();
    let mut erased_by_resource: HashMap<&str, HashSet<String>> = HashMap::new();
    for (resource, id) in erased {
        if let Some(part) = archive_format::part_of(resource) {
            targets.entry(part).or_default().insert(id.to_string());
        }
        erased_by_resource
            .entry(resource)
            .or_default()
            .insert(id.to_string());
    }
    for (part, field, named) in archive_format::REFERENCES {
        let Some(ids) = targets.get(named) else {
            continue;
        };
        let Some(referrer) = archive_format::resource_of(part) else {
            continue;
        };
        let going = erased_by_resource.get(referrer);
        let path = archive_format::reference_path(part, field);
        let mut statement = connection
            .prepare(
                "SELECT public_id, body_json, archive_extra_json
                 FROM native_offline_record WHERE user_id = ?1 AND resource = ?2",
            )
            .map_err(|_| StoreError)?;
        let rows = statement
            .query_map(params![user, referrer], |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, Option<String>>(2)?,
                ))
            })
            .map_err(|_| StoreError)?;
        for row in rows {
            let (public_id, body, extra) = row.map_err(|_| StoreError)?;
            let public_id = archive_format::canonical_uuid(&public_id).unwrap_or(public_id);
            if going.is_some_and(|going| going.contains(&public_id)) {
                continue;
            }
            let source: Value = match (path, extra) {
                (Some(_), _) => serde_json::from_str(&body).map_err(|_| StoreError)?,
                (None, Some(extra)) => serde_json::from_str(&extra).map_err(|_| StoreError)?,
                (None, None) => continue,
            };
            let value = path.map_or_else(
                || source.get(field),
                |path| {
                    path.split('.')
                        .try_fold(&source, |value, name| value.get(name))
                },
            );
            let names = |value: &Value| {
                value
                    .as_str()
                    .and_then(archive_format::canonical_uuid)
                    .is_some_and(|named| ids.contains(&named))
            };
            let named_here = match value {
                Some(Value::Array(list)) => list.iter().any(names),
                Some(value) => names(value),
                None => false,
            };
            if named_here {
                return Ok(true);
            }
        }
    }
    Ok(false)
}

#[derive(Clone, Debug)]
pub(crate) struct NativeStore {
    /// Shared by the store's clones, so a worker's clone uses the same connection in
    /// single-connection mode.
    connections: Arc<Connections>,
}

#[derive(Debug)]
pub(crate) struct CredentialRecord {
    pub(crate) user_id: String,
    pub(crate) secret_hash: String,
}

#[derive(Debug)]
pub(crate) struct LocalAccountRecord {
    pub(crate) account_id: String,
    pub(crate) user_id: String,
    pub(crate) secret_hash: String,
}

#[derive(Debug)]
pub(crate) struct PersonalArchiveState {
    pub(crate) status: i64,
    pub(crate) progress: i64,
    pub(crate) failure_reason: Option<String>,
    pub(crate) created_at: String,
    pub(crate) updated_at: String,
    pub(crate) expires_at: String,
    pub(crate) content: Option<Vec<u8>>,
}

impl NativeStore {
    pub(crate) fn initialize(database_path: PathBuf) -> Result<Self, StoreError> {
        #[cfg(not(all(target_family = "wasm", target_os = "unknown")))]
        prepare_parent(&database_path).map_err(|_| StoreError)?;
        let store = Self {
            connections: Arc::new(Connections::new(database_path)),
        };
        migrate(&mut *store.open()?).map_err(|_| StoreError)?;
        store.discard_unfinished_replica()?;
        store.fail_interrupted_jobs()?;
        store.link_named_counterparties()?;
        store.assign_statements()?;
        store.mark_manual_sources()?;
        Ok(store)
    }

    /// A job a stopped process left pending or running (it was killed, or crashed) has no
    /// worker any more: it is failed as interrupted, so it can be retried instead of polled
    /// forever. This runs before the core starts any worker; finished jobs are left alone, and
    /// so are import jobs restored from a personal-data archive (the only jobs with archive
    /// fields kept aside): no worker of this core ever ran them, and they keep the status the
    /// archive gave them.
    fn fail_interrupted_jobs(&self) -> Result<(), StoreError> {
        let now = chrono::Utc::now();
        let timestamp = crate::wire_timestamp(now);
        let expires_at = crate::wire_timestamp(now + chrono::Duration::hours(24));
        self.with_connection(|connection| {
            // An archive import is readable for a day after it ends, as a finished one is; it
            // is not re-run: its archive was held only in memory.
            connection.execute(
                "UPDATE native_operation_job SET status = 4, failure_reason = ?1, updated_at = ?2,
                     request_json = CASE WHEN kind = ?3
                         THEN json_set(request_json, '$.expiresAt', ?4) ELSE request_json END
                 WHERE status IN (1, 2) AND archive_extra_json IS NULL",
                params![INTERRUPTED, timestamp, DATA_IMPORT, expires_at],
            )
        })?;
        Ok(())
    }

    /// Version 6: earlier versions stored the counterparty a transaction or recurring rule names
    /// without linking it to a counterparty record. Each owner's records are linked once, as
    /// they would have been on creation; the records' own timestamps are kept.
    fn link_named_counterparties(&self) -> Result<(), StoreError> {
        self.once_per_owner(6, crate::classification::link_named_counterparties)
    }

    /// Version 7: see [`crate::statement::assign_unassigned`].
    fn assign_statements(&self) -> Result<(), StoreError> {
        self.once_per_owner(7, crate::statement::assign_unassigned)
    }

    /// Version 9: earlier versions stored transactions without a source. Each one without is
    /// `Manual`, as the HTTP host's are; the records' own timestamps are kept.
    fn mark_manual_sources(&self) -> Result<(), StoreError> {
        self.once_per_owner(9, |records| {
            for mut transaction in records.records(TRANSACTIONS, true)? {
                if transaction["sourceType"].is_null() {
                    transaction["sourceType"] = Value::from(MANUAL_SOURCE);
                    records.rewrite_keeping_timestamp(TRANSACTIONS, &transaction)?;
                }
            }
            Ok(())
        })
    }

    /// Runs data migration `version` over each owner's records once, recording it as applied.
    fn once_per_owner(
        &self,
        version: i64,
        work: impl Fn(&RecordTransaction<'_>) -> Result<(), StoreError>,
    ) -> Result<(), StoreError> {
        let mut connection = self.open()?;
        let applied: bool = connection
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = ?1)",
                [version],
                |row| row.get(0),
            )
            .map_err(|_| StoreError)?;
        if applied {
            return Ok(());
        }
        let owners = {
            let mut statement = connection
                .prepare("SELECT public_id FROM native_user_profile ORDER BY public_id")
                .map_err(|_| StoreError)?;
            statement
                .query_map([], |row| row.get::<_, String>(0))
                .map_err(|_| StoreError)?
                .collect::<rusqlite::Result<Vec<_>>>()
                .map_err(|_| StoreError)?
        };
        let timestamp = crate::wire_timestamp(chrono::Utc::now());
        for owner in owners {
            let owner = Uuid::parse_str(&owner).map_err(|_| StoreError)?;
            transact_on(
                &mut connection,
                TransactionBehavior::Immediate,
                owner,
                &timestamp,
                &work,
            )?;
        }
        connection
            .execute(
                "INSERT OR IGNORE INTO native_schema_migration(version) VALUES (?1)",
                [version],
            )
            .map_err(|_| StoreError)?;
        Ok(())
    }

    pub(crate) fn health(&self) -> Result<(), StoreError> {
        self.with_connection(|connection| connection.query_row("SELECT 1", [], |_| Ok(())))
    }

    pub(crate) fn find_credentials(
        &self,
        name: &str,
    ) -> Result<Option<CredentialRecord>, StoreError> {
        self.with_connection(|connection| {
            connection
                .query_row(
                    "SELECT user_id, secret_hash FROM native_local_account WHERE name = ?1",
                    params![name],
                    |row| {
                        Ok(CredentialRecord {
                            user_id: row.get(0)?,
                            secret_hash: row.get(1)?,
                        })
                    },
                )
                .optional()
        })
    }

    pub(crate) fn create_local_account(
        &self,
        display_name: &str,
        secret_hash: &str,
        recovery_hashes: &[String],
        timestamp: &str,
    ) -> Result<(Uuid, Uuid), LocalAccountCreationError> {
        let mut connection = self.open()?;
        // IMMEDIATE takes the write lock up front, so two concurrent creations serialize on the
        // existence check instead of one failing with SQLITE_BUSY when upgrading its read.
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let exists: bool = transaction
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM native_local_account)",
                [],
                |row| row.get(0),
            )
            .map_err(|_| StoreError)?;
        if exists {
            return Err(LocalAccountCreationError::AlreadyExists);
        }
        // A local copy ended keeping its records leaves its profile alone in the core: the
        // account is created for it, so it owns them. Without one, the account gets a new profile.
        let kept: Option<String> = transaction
            .query_row(
                "SELECT public_id FROM native_user_profile
                 WHERE (SELECT COUNT(*) FROM native_user_profile) = 1",
                [],
                |row| row.get(0),
            )
            .optional()
            .map_err(|_| StoreError)?;
        let user_id = match kept {
            Some(kept) => {
                let user_id = Uuid::parse_str(&kept).map_err(|_| StoreError)?;
                transaction
                    .execute(
                        "UPDATE native_user_profile SET display_name = ?2, updated_at = ?3
                         WHERE public_id = ?1",
                        params![kept, display_name, timestamp],
                    )
                    .map_err(|_| StoreError)?;
                user_id
            }
            None => {
                let user_id = Uuid::new_v4();
                transaction
                    .execute(
                        "INSERT INTO native_user_profile(public_id, display_name, display_currency, created_at, updated_at)
                         VALUES (?1, ?2, ?3, ?4, ?4)",
                        params![user_id.to_string(), display_name, DEFAULT_CURRENCY, timestamp],
                    )
                    .map_err(|_| StoreError)?;
                user_id
            }
        };
        let account_id = Uuid::new_v4();
        transaction
            .execute(
                "INSERT INTO native_local_account(public_id, user_id, name, secret_hash, created_at, updated_at)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?5)",
                params![account_id.to_string(), user_id.to_string(), display_name, secret_hash, timestamp],
            )
            .map_err(|_| StoreError)?;
        for hash in recovery_hashes {
            transaction
                .execute(
                    "INSERT INTO native_local_recovery_code(public_id, local_account_id, code_hash, created_at)
                     VALUES (?1, ?2, ?3, ?4)",
                    params![Uuid::new_v4().to_string(), account_id.to_string(), hash, timestamp],
                )
                .map_err(|_| StoreError)?;
        }
        transaction.commit().map_err(|_| StoreError)?;
        Ok((account_id, user_id))
    }

    /// Whether this installation has its local account (UC-07 AF-04). There is at most one.
    pub(crate) fn local_account_exists(&self) -> Result<bool, StoreError> {
        let connection = self.open()?;
        connection
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM native_local_account)",
                [],
                |row| row.get(0),
            )
            .map_err(|_| StoreError)
    }

    pub(crate) fn find_local_account(
        &self,
        name: &str,
    ) -> Result<Option<LocalAccountRecord>, StoreError> {
        self.with_connection(|connection| {
            connection
                .query_row(
                    "SELECT public_id, user_id, secret_hash FROM native_local_account WHERE name = ?1",
                    params![name],
                    |row| {
                        Ok(LocalAccountRecord {
                            account_id: row.get(0)?,
                            user_id: row.get(1)?,
                            secret_hash: row.get(2)?,
                        })
                    },
                )
                .optional()
        })
    }

    pub(crate) fn find_local_account_by_user(
        &self,
        user_id: Uuid,
    ) -> Result<Option<LocalAccountRecord>, StoreError> {
        self.with_connection(|connection| {
            connection
                .query_row(
                    "SELECT public_id, user_id, secret_hash
                         FROM native_local_account WHERE user_id = ?1",
                    params![user_id.to_string()],
                    |row| {
                        Ok(LocalAccountRecord {
                            account_id: row.get(0)?,
                            user_id: row.get(1)?,
                            secret_hash: row.get(2)?,
                        })
                    },
                )
                .optional()
        })
    }

    pub(crate) fn consume_recovery_code(
        &self,
        account_id: &str,
        code_hash: &str,
        new_secret_hash: &str,
        timestamp: &str,
    ) -> Result<Option<usize>, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection.transaction().map_err(|_| StoreError)?;
        let changed = transaction
            .execute(
                "UPDATE native_local_recovery_code SET used_at = ?1
                 WHERE local_account_id = ?2 AND code_hash = ?3 AND used_at IS NULL",
                params![timestamp, account_id, code_hash],
            )
            .map_err(|_| StoreError)?;
        if changed == 0 {
            return Ok(None);
        }
        transaction
            .execute(
                "UPDATE native_local_account SET secret_hash = ?1, updated_at = ?2 WHERE public_id = ?3",
                params![new_secret_hash, timestamp, account_id],
            )
            .map_err(|_| StoreError)?;
        let remaining: i64 = transaction
            .query_row(
                "SELECT count(*) FROM native_local_recovery_code
                 WHERE local_account_id = ?1 AND used_at IS NULL",
                params![account_id],
                |row| row.get(0),
            )
            .map_err(|_| StoreError)?;
        transaction.commit().map_err(|_| StoreError)?;
        Ok(Some(remaining as usize))
    }

    pub(crate) fn replace_recovery_codes(
        &self,
        account_id: &str,
        recovery_hashes: &[String],
        timestamp: &str,
    ) -> Result<(), StoreError> {
        let mut connection = self.open()?;
        let transaction = connection.transaction().map_err(|_| StoreError)?;
        transaction
            .execute(
                "DELETE FROM native_local_recovery_code WHERE local_account_id = ?1",
                params![account_id],
            )
            .map_err(|_| StoreError)?;
        for hash in recovery_hashes {
            transaction
                .execute(
                    "INSERT INTO native_local_recovery_code(public_id, local_account_id, code_hash, created_at)
                     VALUES (?1, ?2, ?3, ?4)",
                    params![Uuid::new_v4().to_string(), account_id, hash, timestamp],
                )
                .map_err(|_| StoreError)?;
        }
        transaction.commit().map_err(|_| StoreError)
    }

    pub(crate) fn get_profile(&self, user_id: Uuid) -> Result<Option<Value>, StoreError> {
        self.with_connection(|connection| {
            connection
                .query_row(
                    "SELECT public_id, display_name, display_currency, created_at, updated_at
                         FROM native_user_profile WHERE public_id = ?1",
                    params![user_id.to_string()],
                    |row| {
                        Ok(serde_json::json!({
                            "id": row.get::<_, String>(0)?,
                            "displayName": row.get::<_, String>(1)?,
                            "displayCurrency": row.get::<_, Option<String>>(2)?,
                            "displayCurrencyRequiresConfirmation": false,
                            "createdAt": row.get::<_, String>(3)?,
                            "updatedAt": row.get::<_, String>(4)?,
                        }))
                    },
                )
                .optional()
        })
    }

    pub(crate) fn create_record(
        &self,
        user_id: Uuid,
        resource: &str,
        body: Value,
        timestamp: &str,
    ) -> Result<Value, StoreError> {
        self.write(user_id, timestamp, |writer| {
            writer.insert(Role::Id, resource, body)
        })
    }

    /// Runs `work` in one IMMEDIATE transaction and commits it when `work` succeeds, so a
    /// multi-record change (a reassignment, a merge, a record with the counterparty it names)
    /// is applied completely or not at all.
    pub(crate) fn write<T>(
        &self,
        user_id: Uuid,
        timestamp: &str,
        work: impl FnOnce(&RecordTransaction<'_>) -> Result<T, StoreError>,
    ) -> Result<T, StoreError> {
        self.transact(TransactionBehavior::Immediate, user_id, timestamp, work)
    }

    /// Runs read-only `work` against one consistent snapshot of the owner's records.
    pub(crate) fn read<T>(
        &self,
        user_id: Uuid,
        work: impl FnOnce(&RecordTransaction<'_>) -> Result<T, StoreError>,
    ) -> Result<T, StoreError> {
        self.transact(TransactionBehavior::Deferred, user_id, "", work)
    }

    fn transact<T>(
        &self,
        behavior: TransactionBehavior,
        user_id: Uuid,
        timestamp: &str,
        work: impl FnOnce(&RecordTransaction<'_>) -> Result<T, StoreError>,
    ) -> Result<T, StoreError> {
        transact_on(&mut *self.open()?, behavior, user_id, timestamp, work)
    }

    pub(crate) fn get_record(
        &self,
        user_id: Uuid,
        resource: &str,
        id: Uuid,
        include_deleted: bool,
    ) -> Result<Option<Value>, StoreError> {
        self.with_connection(|connection| {
            connection
                .query_row(
                    "SELECT body_json FROM native_offline_record
                         WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3
                           AND (?4 = 1 OR is_deleted = 0)",
                    params![
                        user_id.to_string(),
                        resource,
                        id.to_string(),
                        include_deleted
                    ],
                    |row| row.get::<_, String>(0),
                )
                .optional()
        })?
        .map(|json| serde_json::from_str(&json).map_err(|_| StoreError))
        .transpose()
    }

    pub(crate) fn list_records(
        &self,
        user_id: Uuid,
        resource: &str,
        include_deleted: bool,
    ) -> Result<Vec<Value>, StoreError> {
        let connection = self.open()?;
        let mut statement = connection
            .prepare(
                "SELECT body_json FROM native_offline_record
                 WHERE user_id = ?1 AND resource = ?2 AND (?3 = 1 OR is_deleted = 0)
                 ORDER BY created_at, public_id",
            )
            .map_err(|_| StoreError)?;
        let rows = statement
            .query_map(
                params![user_id.to_string(), resource, include_deleted],
                |row| row.get::<_, String>(0),
            )
            .map_err(|_| StoreError)?;
        rows.map(|row| {
            let json = row.map_err(|_| StoreError)?;
            serde_json::from_str(&json).map_err(|_| StoreError)
        })
        .collect()
    }

    /// The records of `resource` whose `parent_key` field names `parent_id`, in the order
    /// [`Self::list_records`] returns them. The parent filter runs in SQL, so a parent's
    /// children are read without loading every record of the resource, and `omit`, when
    /// given, names a top-level field left out of each row by SQLite (an attachment's file),
    /// so it never reaches Rust.
    pub(crate) fn list_children(
        &self,
        user_id: Uuid,
        resource: &str,
        parent_key: &str,
        parent_id: Uuid,
        omit: Option<&str>,
        include_deleted: bool,
    ) -> Result<Vec<Value>, StoreError> {
        let connection = self.open()?;
        let mut statement = connection
            .prepare(
                "SELECT CASE WHEN ?5 IS NULL THEN body_json
                             ELSE json_remove(body_json, '$.' || ?5) END
                 FROM native_offline_record
                 WHERE user_id = ?1 AND resource = ?2 AND (?3 = 1 OR is_deleted = 0)
                   AND json_extract(body_json, '$.' || ?4) = ?6
                 ORDER BY created_at, public_id",
            )
            .map_err(|_| StoreError)?;
        let rows = statement
            .query_map(
                params![
                    user_id.to_string(),
                    resource,
                    include_deleted,
                    parent_key,
                    omit,
                    parent_id.to_string()
                ],
                |row| row.get::<_, String>(0),
            )
            .map_err(|_| StoreError)?;
        rows.map(|row| {
            let json = row.map_err(|_| StoreError)?;
            serde_json::from_str(&json).map_err(|_| StoreError)
        })
        .collect()
    }

    /// Merges `body` into a live record. The read and the write run in one IMMEDIATE
    /// transaction, so concurrent updates of the same record serialize instead of the later
    /// writer silently discarding the earlier one's fields. A soft-deleted record is not
    /// updatable, as in the HTTP host, and yields `None`.
    pub(crate) fn update_record(
        &self,
        user_id: Uuid,
        resource: &str,
        id: Uuid,
        body: Value,
        timestamp: &str,
    ) -> Result<Option<Value>, StoreError> {
        if !body.is_object() {
            return Err(StoreError);
        }
        self.update_record_with(user_id, resource, id, timestamp, |_| body)
    }

    /// Like [`Self::update_record`], but the fields to merge are computed from the current
    /// document inside the same transaction, for read-modify-write changes such as adding a tag.
    pub(crate) fn update_record_with(
        &self,
        user_id: Uuid,
        resource: &str,
        id: Uuid,
        timestamp: &str,
        changes: impl FnOnce(&Value) -> Value,
    ) -> Result<Option<Value>, StoreError> {
        self.write(user_id, timestamp, |writer| {
            writer.update_with(resource, id, changes)
        })
    }

    /// Soft-deletes (`deleted`) or restores the owner's record `id` of `resource`, auditing it as
    /// a `Delete` or a `Restore`.
    pub(crate) fn set_deleted(
        &self,
        user_id: Uuid,
        resource: &str,
        id: Uuid,
        deleted: bool,
        timestamp: &str,
    ) -> Result<DeletionOutcome, StoreError> {
        self.write(user_id, timestamp, |records| {
            let Some(mut value) = records.get(resource, id)? else {
                return Ok(DeletionOutcome::NotFound);
            };
            // As the HTTP host's lifecycle stores: a record is restored only once it is
            // soft-deleted, and a refusal changes nothing. A hard delete is `hard_delete`'s.
            let soft_deleted = value["isDeleted"].as_bool().unwrap_or(false);
            if !deleted && !soft_deleted {
                return Ok(DeletionOutcome::NotSoftDeleted);
            }
            let object = value.as_object_mut().ok_or(StoreError)?;
            object.insert("isDeleted".to_owned(), Value::Bool(deleted));
            object.insert("updatedAt".to_owned(), Value::String(timestamp.to_owned()));
            if !records.store_document(resource, &value)? {
                return Ok(DeletionOutcome::NotFound);
            }
            records.audit(resource, id, if deleted { "Delete" } else { "Restore" })?;
            Ok(DeletionOutcome::Changed)
        })
    }

    pub(crate) fn audit_entries(&self, user_id: Uuid) -> Result<Vec<Value>, StoreError> {
        audit_entries_on(&*self.open()?, user_id)
    }

    /// Erases `user_id` and every record, credential and job it owns, in one transaction, as
    /// `POST /api/me/erasure` does; `None` when there is no such user. See [`erase_owner_on`].
    pub(crate) fn erase_user(
        &self,
        user_id: Uuid,
        timestamp: &str,
    ) -> Result<Option<Value>, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let erased = erase_owner_on(&transaction, user_id, timestamp)?;
        if erased.is_some() {
            transaction.commit().map_err(|_| StoreError)?;
        }
        Ok(erased)
    }

    pub(crate) fn create_job(
        &self,
        user_id: Uuid,
        kind: &str,
        request: &Value,
        timestamp: &str,
    ) -> Result<Value, StoreError> {
        let id = Uuid::new_v4();
        self.with_connection(|connection| {
                connection.execute(
                    "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress, request_json, created_at, updated_at)
                     VALUES (?1, ?2, ?3, 1, 0, ?4, ?5, ?5)",
                    params![id.to_string(), user_id.to_string(), kind,
                        serde_json::to_string(request).map_err(|_| rusqlite::Error::InvalidQuery)?, timestamp],
                )?;
                Ok(())
            })?;
        Ok(job_json(
            id,
            kind,
            (1, 0, None),
            request,
            timestamp,
            timestamp,
        ))
    }

    pub(crate) fn get_job(&self, user_id: Uuid, id: Uuid) -> Result<Option<Value>, StoreError> {
        self.with_connection(|connection| {
                connection
                    .query_row(
                        "SELECT kind, status, progress, request_json, created_at, updated_at, failure_reason
                         FROM native_operation_job WHERE user_id = ?1 AND public_id = ?2",
                        params![user_id.to_string(), id.to_string()],
                        |row| {
                            let kind: String = row.get(0)?;
                            let status: i64 = row.get(1)?;
                            let progress: i64 = row.get(2)?;
                            let request_json: String = row.get(3)?;
                            let request = serde_json::from_str(&request_json).unwrap_or(Value::Null);
                            let created_at: String = row.get(4)?;
                            let updated_at: String = row.get(5)?;
                            let failure_reason: Option<String> = row.get(6)?;
                            Ok(job_json(
                                id,
                                &kind,
                                (status, progress, failure_reason.as_deref()),
                                &request,
                                &created_at,
                                &updated_at,
                            ))
                        },
                    )
                    .optional()
            })
    }

    pub(crate) fn list_jobs(&self, user_id: Uuid) -> Result<Vec<Value>, StoreError> {
        list_jobs_on(&*self.open()?, user_id)
    }

    pub(crate) fn generate_personal_archive(
        &self,
        user_id: Uuid,
        id: Uuid,
        generated_at: &str,
        expires_at: &str,
    ) -> Result<(), StoreError> {
        self.with_connection(|connection| {
            connection.execute(
                "UPDATE native_operation_job
                     SET status = 2, progress = 50, failure_reason = NULL, updated_at = ?1
                     WHERE user_id = ?2 AND public_id = ?3 AND kind = '/api/me/data-export'",
                params![generated_at, user_id.to_string(), id.to_string()],
            )?;
            Ok(())
        })?;

        let snapshot = self.personal_data_snapshot(user_id)?;
        let content = match personal_archive::build(snapshot, generated_at, expires_at) {
            Ok(content) => content,
            // A record the archive cannot hold fails the job with a reason that names its part,
            // id and field (never its values), so the owner can find and fix it.
            Err(error) => {
                let reason = format!("{ARCHIVE_FAILED} {error}.");
                return self.record_personal_archive_failure(user_id, id, generated_at, &reason);
            }
        };
        let mut connection = self.open()?;
        let transaction = connection.transaction().map_err(|_| StoreError)?;
        transaction
            .execute(
                "INSERT OR REPLACE INTO native_personal_archive(job_id, content, expires_at)
                 VALUES (?1, ?2, ?3)",
                params![id.to_string(), content, expires_at],
            )
            .map_err(|_| StoreError)?;
        transaction
            .execute(
                "UPDATE native_operation_job
                 SET status = 3, progress = 100, failure_reason = NULL, updated_at = ?1
                 WHERE user_id = ?2 AND public_id = ?3 AND kind = '/api/me/data-export'",
                params![generated_at, user_id.to_string(), id.to_string()],
            )
            .map_err(|_| StoreError)?;
        transaction.commit().map_err(|_| StoreError)
    }

    pub(crate) fn fail_personal_archive(
        &self,
        user_id: Uuid,
        id: Uuid,
        timestamp: &str,
    ) -> Result<(), StoreError> {
        self.record_personal_archive_failure(user_id, id, timestamp, ARCHIVE_FAILED)
    }

    fn record_personal_archive_failure(
        &self,
        user_id: Uuid,
        id: Uuid,
        timestamp: &str,
        reason: &str,
    ) -> Result<(), StoreError> {
        self.with_connection(|connection| {
            connection.execute(
                "UPDATE native_operation_job
                     SET status = 4, progress = 100, failure_reason = ?1, updated_at = ?2
                     WHERE user_id = ?3 AND public_id = ?4 AND kind = '/api/me/data-export'",
                params![reason, timestamp, user_id.to_string(), id.to_string()],
            )?;
            Ok(())
        })
    }

    pub(crate) fn get_personal_archive(
        &self,
        user_id: Uuid,
        id: Uuid,
    ) -> Result<Option<PersonalArchiveState>, StoreError> {
        self.with_connection(|connection| {
            connection
                .query_row(
                    "SELECT job.status, job.progress, job.failure_reason,
                                job.created_at, job.updated_at,
                                COALESCE(archive.expires_at,
                                    json_extract(job.request_json, '$.expiresAt')),
                                archive.content
                         FROM native_operation_job AS job
                         LEFT JOIN native_personal_archive AS archive
                           ON archive.job_id = job.public_id
                         WHERE job.user_id = ?1 AND job.public_id = ?2
                           AND job.kind = '/api/me/data-export'",
                    params![user_id.to_string(), id.to_string()],
                    |row| {
                        Ok(PersonalArchiveState {
                            status: row.get(0)?,
                            progress: row.get(1)?,
                            failure_reason: row.get(2)?,
                            created_at: row.get(3)?,
                            updated_at: row.get(4)?,
                            expires_at: row.get(5)?,
                            content: row.get(6)?,
                        })
                    },
                )
                .optional()
        })
    }

    fn personal_data_snapshot(&self, user_id: Uuid) -> Result<PersonalDataSnapshot, StoreError> {
        let connection = self.open()?;
        let user = user_id.to_string();
        let profile = connection
            .query_row(
                "SELECT public_id, display_name, display_currency, created_at, updated_at
                 FROM native_user_profile WHERE public_id = ?1",
                params![user],
                |row| {
                    Ok(serde_json::json!({
                        "id": row.get::<_, String>(0)?,
                        "displayName": row.get::<_, String>(1)?,
                        "displayCurrencyCode": row.get::<_, Option<String>>(2)?,
                        "createdAt": row.get::<_, String>(3)?,
                        "updatedAt": row.get::<_, String>(4)?,
                    }))
                },
            )
            .map_err(|_| StoreError)?;
        // The account's name and times only: its secret and recovery codes never leave.
        let local_account = connection
            .query_row(
                "SELECT public_id, name, created_at, updated_at
                 FROM native_local_account WHERE user_id = ?1",
                params![user],
                |row| {
                    Ok(serde_json::json!({
                        "id": row.get::<_, String>(0)?,
                        "name": row.get::<_, String>(1)?,
                        "createdAt": row.get::<_, String>(2)?,
                        "updatedAt": row.get::<_, String>(3)?,
                    }))
                },
            )
            .optional()
            .map_err(|_| StoreError)?;

        let mut records = BTreeMap::<String, Vec<StoredRecord>>::new();
        let mut statement = connection
            .prepare(
                "SELECT resource, body_json, archive_extra_json FROM native_offline_record
                 WHERE user_id = ?1 ORDER BY resource, created_at, public_id",
            )
            .map_err(|_| StoreError)?;
        let rows = statement
            .query_map(params![user], |row| {
                let body: String = row.get(1)?;
                let extra: Option<String> = row.get(2)?;
                let parse = |json: &str| {
                    serde_json::from_str::<Value>(json).map_err(|_| rusqlite::Error::InvalidQuery)
                };
                Ok((
                    row.get::<_, String>(0)?,
                    StoredRecord {
                        body: parse(&body)?,
                        extra: extra.as_deref().map(parse).transpose()?,
                    },
                ))
            })
            .map_err(|_| StoreError)?;
        for row in rows {
            let (resource, record) = row.map_err(|_| StoreError)?;
            records.entry(resource).or_default().push(record);
        }
        drop(statement);

        let audit_entries = audit_entries_on(&connection, user_id)?;
        let jobs = list_jobs_on(&connection, user_id)?;
        let mut job_extras = HashMap::new();
        let mut statement = connection
            .prepare(
                "SELECT public_id, archive_extra_json FROM native_operation_job
                 WHERE user_id = ?1 AND archive_extra_json IS NOT NULL",
            )
            .map_err(|_| StoreError)?;
        let rows = statement
            .query_map(params![user], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
            })
            .map_err(|_| StoreError)?;
        for row in rows {
            let (job, extra) = row.map_err(|_| StoreError)?;
            let extra: Value = serde_json::from_str(&extra).map_err(|_| StoreError)?;
            job_extras.insert(job.to_lowercase(), extra);
        }
        drop(statement);
        let import_jobs = jobs
            .iter()
            .filter(|job| {
                job["kind"]
                    .as_str()
                    .is_some_and(|kind| kind.starts_with("/api/imports/"))
            })
            .map(|job| StoredRecord {
                body: job.clone(),
                extra: job["id"]
                    .as_str()
                    .and_then(|id| job_extras.remove(&id.to_lowercase())),
            })
            .collect();
        let export_history = jobs
            .into_iter()
            .filter(|job| {
                job["kind"]
                    .as_str()
                    .is_some_and(|kind| kind.contains("export"))
            })
            .collect();
        Ok(PersonalDataSnapshot {
            owner: user,
            profile,
            local_account,
            records,
            audit_entries,
            import_jobs,
            export_history,
        })
    }

    /// Whether the owner holds any record but the profile and the local account: what an
    /// `empty`-mode import refuses (FR-EX-17, UC-92 AF-01). Import jobs are records of the
    /// archive; export jobs, archive imports and manual exchange rates are not.
    pub(crate) fn holds_records(&self, user_id: Uuid) -> Result<bool, StoreError> {
        holds_records_on(&*self.open()?, &user_id.to_string()).map_err(|_| StoreError)
    }

    /// Whether another of the owner's jobs is pending or running (see [`JOBS_RUNNING`]).
    pub(crate) fn runs_jobs(&self, user_id: Uuid) -> Result<bool, StoreError> {
        runs_jobs_on(&*self.open()?, &user_id.to_string()).map_err(|_| StoreError)
    }

    /// Marks the owner's archive import `id` running.
    pub(crate) fn begin_data_import(
        &self,
        user_id: Uuid,
        id: Uuid,
        timestamp: &str,
    ) -> Result<(), StoreError> {
        self.with_connection(|connection| {
            connection.execute(
                "UPDATE native_operation_job
                 SET status = 2, progress = 50, failure_reason = NULL, updated_at = ?1
                 WHERE user_id = ?2 AND public_id = ?3 AND kind = ?4",
                params![timestamp, user_id.to_string(), id.to_string(), DATA_IMPORT],
            )?;
            Ok(())
        })
    }

    /// Fails the owner's archive import `id` with `reason`, readable until `expires_at`.
    pub(crate) fn fail_data_import(
        &self,
        user_id: Uuid,
        id: Uuid,
        reason: &str,
        timestamp: &str,
        expires_at: &str,
    ) -> Result<(), StoreError> {
        self.with_connection(|connection| {
            connection.execute(
                "UPDATE native_operation_job
                 SET status = 4, progress = 100, failure_reason = ?1, updated_at = ?2,
                     request_json = json_set(request_json, '$.expiresAt', ?3)
                 WHERE user_id = ?4 AND public_id = ?5 AND kind = ?6",
                params![
                    reason,
                    timestamp,
                    expires_at,
                    user_id.to_string(),
                    id.to_string(),
                    DATA_IMPORT
                ],
            )?;
            Ok(())
        })
    }

    /// Restores the archive's `plan` into the owner's account as import `id` completes, in one
    /// transaction: a refused or failed restore leaves the core unchanged (FR-EX-20). `Replace`
    /// first removes the owner's records, jobs and archives, keeping the profile, the local
    /// account, the archive imports and the manual exchange rates (no part holds them); `Empty`
    /// and `Replica` refuse an account that holds records. Every record is inserted with the
    /// archive's identity, times, deleted state and kept-aside fields, bypassing
    /// [`RecordTransaction::insert`]'s stamping, and with the plan's sync sequence as its
    /// version (none outside a local copy); the import is audited as one operation. `Replica`
    /// writes no jobs and marks the copy ready at the manifest's cursor.
    pub(crate) fn restore_archive(
        &self,
        user_id: Uuid,
        id: Uuid,
        mut plan: RestorePlan,
        mode: RestoreMode,
        timestamp: &str,
        expires_at: &str,
    ) -> Result<RestoreOutcome, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let user = user_id.to_string();
        if mode == RestoreMode::Replace {
            // Checked again in the write transaction: a job may have started since the request.
            if runs_jobs_on(&transaction, &user).map_err(|_| StoreError)? {
                return Ok(RestoreOutcome::Refused(JOBS_RUNNING.to_owned()));
            }
            for resource in archived_resources_of(&transaction, &user).map_err(|_| StoreError)? {
                transaction
                    .execute(
                        "DELETE FROM native_offline_record WHERE user_id = ?1 AND resource = ?2",
                        params![user, resource],
                    )
                    .map_err(|_| StoreError)?;
            }
            // The archive imports stay: they are job state, not records, and one of them is
            // running this restore.
            for sql in [
                "DELETE FROM native_personal_archive WHERE job_id IN (
                     SELECT public_id FROM native_operation_job
                     WHERE user_id = ?1 AND kind <> ?2)",
                "DELETE FROM native_import_file WHERE job_id IN (
                     SELECT public_id FROM native_operation_job
                     WHERE user_id = ?1 AND kind <> ?2)",
                "DELETE FROM native_operation_job WHERE user_id = ?1 AND kind <> ?2",
            ] {
                transaction
                    .execute(sql, params![user, DATA_IMPORT])
                    .map_err(|_| StoreError)?;
            }
        } else if holds_records_on(&transaction, &user).map_err(|_| StoreError)? {
            return Ok(RestoreOutcome::Refused(ACCOUNT_NOT_EMPTY.to_owned()));
        }

        // Each record is consumed as it is written, so its file is freed once it is stored.
        for record in std::mem::take(&mut plan.records) {
            let body = &record.body;
            let inserted = transaction.execute(
                "INSERT INTO native_offline_record(
                     public_id, user_id, resource, body_json, is_deleted, created_at, updated_at,
                     archive_extra_json, sync_version)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)",
                params![
                    body["id"].as_str().unwrap_or_default(),
                    user,
                    record.resource,
                    record.stored_body().map_err(|_| StoreError)?,
                    body["isDeleted"].as_bool().unwrap_or(false),
                    body["createdAt"].as_str().unwrap_or(timestamp),
                    body["updatedAt"].as_str().unwrap_or(timestamp),
                    record.extra.as_ref().map(Value::to_string),
                    plan.sync_sequence,
                ],
            );
            if inserted.is_err() {
                return Ok(RestoreOutcome::Refused(records_refused(&record.resource)));
            }
        }
        // A local copy leaves the imports to the server (its plan holds none either).
        let jobs = if mode == RestoreMode::Replica {
            &[][..]
        } else {
            &plan.jobs[..]
        };
        for job in jobs {
            let body = &job.body;
            let inserted = transaction.execute(
                "INSERT INTO native_operation_job(
                     public_id, user_id, kind, status, progress, request_json, created_at,
                     updated_at, failure_reason, archive_extra_json)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
                params![
                    body["id"].as_str().unwrap_or_default(),
                    user,
                    body["kind"].as_str().unwrap_or_default(),
                    body["status"].as_i64().unwrap_or(1),
                    body["progress"].as_i64().unwrap_or(0),
                    body.get("request")
                        .cloned()
                        .unwrap_or_else(|| Value::Object(Map::new()))
                        .to_string(),
                    body["createdAt"].as_str().unwrap_or(timestamp),
                    body["updatedAt"].as_str().unwrap_or(timestamp),
                    body["failureReason"].as_str(),
                    job.extra.as_ref().map(Value::to_string),
                ],
            );
            match inserted {
                Ok(_) => {}
                // A job's id is unique on the installation, records' only per owner: an id
                // another account's job holds is that account's, not a broken rule.
                Err(error) if is_primary_key_conflict(&error) => {
                    return Ok(RestoreOutcome::Refused(ARCHIVE_COLLIDES.to_owned()));
                }
                Err(_) => return Ok(RestoreOutcome::Refused(records_refused("import-jobs"))),
            }
        }
        if let Some(profile) = &plan.profile {
            transaction
                .execute(
                    "UPDATE native_user_profile
                     SET display_name = ?1, display_currency = ?2, updated_at = ?3
                     WHERE public_id = ?4",
                    params![
                        profile.display_name,
                        profile.display_currency,
                        timestamp,
                        user
                    ],
                )
                .map_err(|_| StoreError)?;
        }
        append_audit(
            &transaction,
            user_id,
            DATA_IMPORT_ENTITY,
            id,
            DATA_IMPORT_OPERATION,
            "Succeeded",
            timestamp,
        )
        .map_err(|_| StoreError)?;
        let completed = transaction
            .execute(
                "UPDATE native_operation_job
                 SET status = 3, progress = 100, failure_reason = NULL, updated_at = ?1,
                     request_json = json_set(request_json, '$.counts', json(?2), '$.expiresAt', ?3)
                 WHERE user_id = ?4 AND public_id = ?5 AND kind = ?6",
                params![
                    timestamp,
                    serde_json::to_string(&plan.counts).map_err(|_| StoreError)?,
                    expires_at,
                    user,
                    id.to_string(),
                    DATA_IMPORT
                ],
            )
            .map_err(|_| StoreError)?;
        // An erasure that ran meanwhile took the import with it: nothing is restored.
        if completed != 1 {
            return Err(StoreError);
        }
        if mode == RestoreMode::Replica {
            let ready = transaction
                .execute(
                    "UPDATE native_replica SET cursor = ?1, ready = 1
                     WHERE singleton = 1 AND user_id = ?2 AND import_job_id = ?3 AND ready = 0",
                    params![plan.sync_cursor, user, id.to_string()],
                )
                .map_err(|_| StoreError)?;
            // The start this import belongs to is gone: nothing is restored.
            if ready != 1 {
                return Err(StoreError);
            }
        }
        transaction.commit().map_err(|_| StoreError)?;
        Ok(RestoreOutcome::Restored)
    }

    /// A connection to the database: a new one, or in single-connection mode the store's one
    /// (see [`crate::connection`]).
    fn open(&self) -> Result<Lent<'_>, StoreError> {
        self.connections.lend()
    }

    /// Runs `work` on a connection; any SQLite failure is a [`StoreError`].
    fn with_connection<T>(
        &self,
        work: impl FnOnce(&Connection) -> rusqlite::Result<T>,
    ) -> Result<T, StoreError> {
        work(&*self.open()?).map_err(|_| StoreError)
    }
}

/// Runs `work` in one transaction on `connection` and commits it when `work` succeeds; see
/// [`NativeStore::write`] and [`NativeStore::read`].
fn transact_on<T>(
    connection: &mut Connection,
    behavior: TransactionBehavior,
    user_id: Uuid,
    timestamp: &str,
    work: impl FnOnce(&RecordTransaction<'_>) -> Result<T, StoreError>,
) -> Result<T, StoreError> {
    let transaction = connection
        .transaction_with_behavior(behavior)
        .map_err(|_| StoreError)?;
    // A write while a local copy's call is captured: the call's target is read before the
    // call's first write changes or removes it.
    let captured = match behavior {
        TransactionBehavior::Immediate => capture::with_call(|call| {
            if let (Some(target), None) = (call.request.target, call.base) {
                let version = replica_store::sync_version(&transaction, user_id, target)
                    .map_err(|_| StoreError)?;
                call.base = Some((target, version));
            }
            Ok::<_, StoreError>(())
        })
        .transpose()?
        .is_some(),
        _ => false,
    };
    let records = RecordTransaction {
        transaction,
        user_id,
        timestamp,
        notes: RefCell::default(),
    };
    let result = work(&records)?;
    let RecordTransaction {
        transaction, notes, ..
    } = records;
    let notes = notes.into_inner();
    // The call's entry is written by the transaction that wrote: the two commit together or not
    // at all.
    if captured && !notes.touched.is_empty() {
        capture::with_call(|call| {
            replica_store::record_entry(&transaction, call, &notes, timestamp)
        })
        .transpose()?;
    }
    transaction.commit().map_err(|_| StoreError)?;
    Ok(result)
}

fn audit_entries_on(connection: &Connection, user_id: Uuid) -> Result<Vec<Value>, StoreError> {
    let mut statement = connection
        .prepare(
            "SELECT entry.public_id, entry.subject_reference, entry.entity_type, entry.entity_id,
                    entry.operation, entry.outcome, entry.occurred_at
             FROM native_audit_entry AS entry
             JOIN native_audit_subject AS subject
               ON subject.subject_reference = entry.subject_reference
             WHERE subject.user_id = ?1
             ORDER BY entry.occurred_at DESC, entry.public_id DESC",
        )
        .map_err(|_| StoreError)?;
    let rows = statement
        .query_map(params![user_id.to_string()], |row| {
            Ok(serde_json::json!({
                "id": row.get::<_, String>(0)?,
                "subjectReference": row.get::<_, String>(1)?,
                "entityType": row.get::<_, Option<String>>(2)?,
                "entityId": row.get::<_, Option<String>>(3)?,
                "operation": row.get::<_, String>(4)?,
                "outcome": row.get::<_, String>(5)?,
                "occurredAt": row.get::<_, String>(6)?,
            }))
        })
        .map_err(|_| StoreError)?;
    rows.map(|row| row.map_err(|_| StoreError)).collect()
}

fn list_jobs_on(connection: &Connection, user_id: Uuid) -> Result<Vec<Value>, StoreError> {
    let mut statement = connection
        .prepare(
            "SELECT public_id, kind, status, progress, request_json, created_at, updated_at,
                    failure_reason
             FROM native_operation_job WHERE user_id = ?1 ORDER BY created_at DESC, public_id DESC",
        )
        .map_err(|_| StoreError)?;
    let rows = statement
        .query_map(params![user_id.to_string()], |row| {
            let id = Uuid::parse_str(&row.get::<_, String>(0)?)
                .map_err(|_| rusqlite::Error::InvalidQuery)?;
            let request_json: String = row.get(4)?;
            let request = serde_json::from_str(&request_json).unwrap_or(Value::Null);
            let failure_reason: Option<String> = row.get(7)?;
            Ok(job_json(
                id,
                &row.get::<_, String>(1)?,
                (row.get(2)?, row.get(3)?, failure_reason.as_deref()),
                &request,
                &row.get::<_, String>(5)?,
                &row.get::<_, String>(6)?,
            ))
        })
        .map_err(|_| StoreError)?;
    rows.map(|row| row.map_err(|_| StoreError)).collect()
}

/// Whether `error` is a primary-key (or unique) constraint failure.
fn is_primary_key_conflict(error: &rusqlite::Error) -> bool {
    matches!(
        error.sqlite_error().map(|error| error.extended_code.get()),
        Some(rusqlite::ffi::SQLITE_CONSTRAINT_PRIMARYKEY | rusqlite::ffi::SQLITE_CONSTRAINT_UNIQUE)
    )
}

/// See [`NativeStore::holds_records`].
fn holds_records_on(connection: &Connection, user: &str) -> rusqlite::Result<bool> {
    if !archived_resources_of(connection, user)?.is_empty() {
        return Ok(true);
    }
    connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM native_operation_job
                       WHERE user_id = ?1 AND kind LIKE '/api/imports/%')",
        params![user],
        |row| row.get(0),
    )
}

/// Whether one of the owner's jobs other than an archive import, and not restored from an
/// archive (those are never run), is pending or running: its worker would go on writing.
fn runs_jobs_on(connection: &Connection, user: &str) -> rusqlite::Result<bool> {
    connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM native_operation_job
                       WHERE user_id = ?1 AND kind <> ?2 AND status IN (1, 2)
                         AND archive_extra_json IS NULL)",
        params![user, DATA_IMPORT],
        |row| row.get(0),
    )
}

/// The resources the owner holds records of that a personal-data archive has a part for. The
/// others (the owner's manual exchange rates) are reference data in the API, outside the
/// account's records: they never make an account "not empty", and a `replace` keeps them, since
/// no archive could bring them back.
fn archived_resources_of(connection: &Connection, user: &str) -> rusqlite::Result<Vec<String>> {
    let mut statement = connection
        .prepare("SELECT DISTINCT resource FROM native_offline_record WHERE user_id = ?1")?;
    let resources = statement
        .query_map(params![user], |row| row.get::<_, String>(0))?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    Ok(resources
        .into_iter()
        .filter(|resource| crate::archive_format::part_of(resource).is_some())
        .collect())
}

/// The reason a restore gives when the store refuses the records of `resource`: the part, never
/// the store's own words.
fn records_refused(resource: &str) -> String {
    format!(
        "{}: the records break a rule of this core.",
        crate::archive_format::part_of(resource).unwrap_or(resource)
    )
}

/// What a restore did.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum RestoreOutcome {
    Restored,
    /// Nothing was written, for this reason.
    Refused(String),
}

/// A storage failure. Written `StoreError`, the constant below, it is the ordinary one, as when
/// this was a unit struct; [`StoreError::nested_connection`] says why an open was refused.
#[derive(Debug, Clone, Copy)]
pub(crate) struct StoreError {
    reason: &'static str,
}

/// The ordinary storage failure, named as the type so every `Err(StoreError)` reads as before.
#[allow(non_upper_case_globals)]
pub(crate) const StoreError: StoreError = StoreError {
    reason: "storage failure",
};

impl StoreError {
    /// An open while the store's one connection is lent to the same caller, in
    /// single-connection mode: a second connection would break the web's OPFS VFS, and waiting
    /// would never end.
    #[cfg(single_connection)]
    pub(crate) const fn nested_connection() -> Self {
        Self {
            reason: "nested database connection: the store's connection is already lent to this thread",
        }
    }
}

impl std::fmt::Display for StoreError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str(self.reason)
    }
}

/// One owner's records inside an open write transaction; see [`NativeStore::write`].
pub(crate) struct RecordTransaction<'a> {
    transaction: rusqlite::Transaction<'a>,
    user_id: Uuid,
    timestamp: &'a str,
    /// What this transaction wrote, for a local copy's outbox.
    notes: RefCell<WriteNotes>,
}

impl RecordTransaction<'_> {
    /// The owner's records of `resource` in the order they were stored.
    pub(crate) fn records(
        &self,
        resource: &str,
        include_deleted: bool,
    ) -> Result<Vec<Value>, StoreError> {
        let mut statement = self
            .transaction
            .prepare(
                "SELECT body_json FROM native_offline_record
                 WHERE user_id = ?1 AND resource = ?2 AND (?3 = 1 OR is_deleted = 0)
                 ORDER BY rowid",
            )
            .map_err(|_| StoreError)?;
        let rows = statement
            .query_map(
                params![self.user_id.to_string(), resource, include_deleted],
                |row| row.get::<_, String>(0),
            )
            .map_err(|_| StoreError)?;
        rows.map(|row| {
            let json = row.map_err(|_| StoreError)?;
            serde_json::from_str(&json).map_err(|_| StoreError)
        })
        .collect()
    }

    /// The owner's record `id` of `resource`, soft-deleted or not.
    pub(crate) fn get(&self, resource: &str, id: Uuid) -> Result<Option<Value>, StoreError> {
        self.transaction
            .query_row(
                "SELECT body_json FROM native_offline_record
                 WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
                params![self.user_id.to_string(), resource, id.to_string()],
                |row| row.get::<_, String>(0),
            )
            .optional()
            .map_err(|_| StoreError)?
            .map(|json| serde_json::from_str(&json).map_err(|_| StoreError))
            .transpose()
    }

    /// The archive fields the owner's record `id` of `resource` keeps aside, if any.
    pub(crate) fn archive_extra(
        &self,
        resource: &str,
        id: Uuid,
    ) -> Result<Option<Value>, StoreError> {
        self.transaction
            .query_row(
                "SELECT archive_extra_json FROM native_offline_record
                 WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
                params![self.user_id.to_string(), resource, id.to_string()],
                |row| row.get::<_, Option<String>>(0),
            )
            .optional()
            .map_err(|_| StoreError)?
            .flatten()
            .map(|json| serde_json::from_str(&json).map_err(|_| StoreError))
            .transpose()
    }

    /// Whether any of the owner's other records names one of the `erased` records.
    pub(crate) fn names_any(&self, erased: &[(&str, Uuid)]) -> Result<bool, StoreError> {
        named_by_others(&self.transaction, self.user_id, erased)
    }

    /// Erases the owner's record `id` of `resource` for good, auditing it as a hard delete.
    /// Returns whether it existed.
    pub(crate) fn remove(&self, resource: &str, id: Uuid) -> Result<bool, StoreError> {
        let removed = self
            .transaction
            .execute(
                "DELETE FROM native_offline_record
                 WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
                params![self.user_id.to_string(), resource, id.to_string()],
            )
            .map_err(|_| StoreError)?;
        if removed > 0 {
            self.audit(resource, id, "HardDelete")?;
            self.notes.borrow_mut().touched.insert(id);
        }
        Ok(removed > 0)
    }

    /// Queues a new job of `kind` for the owner, pending, with the file it processes.
    pub(crate) fn create_job_with_file(
        &self,
        kind: &str,
        request: &Value,
        content: &[u8],
    ) -> Result<Value, StoreError> {
        let id = Uuid::new_v4();
        let request_json = serde_json::to_string(request).map_err(|_| StoreError)?;
        self.transaction
            .execute(
                "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress, request_json, created_at, updated_at)
                 VALUES (?1, ?2, ?3, 1, 0, ?4, ?5, ?5)",
                params![id.to_string(), self.user_id.to_string(), kind, request_json, self.timestamp],
            )
            .map_err(|_| StoreError)?;
        self.transaction
            .execute(
                "INSERT INTO native_import_file(job_id, content) VALUES (?1, ?2)",
                params![id.to_string(), content],
            )
            .map_err(|_| StoreError)?;
        Ok(job_json(
            id,
            kind,
            (1, 0, None),
            request,
            self.timestamp,
            self.timestamp,
        ))
    }

    /// The owner's job `id`, of any kind.
    pub(crate) fn job(&self, id: Uuid) -> Result<Option<Value>, StoreError> {
        self.transaction
            .query_row(
                "SELECT kind, status, progress, request_json, created_at, updated_at, failure_reason
                 FROM native_operation_job WHERE user_id = ?1 AND public_id = ?2",
                params![self.user_id.to_string(), id.to_string()],
                |row| {
                    let kind: String = row.get(0)?;
                    let request_json: String = row.get(3)?;
                    let request = serde_json::from_str(&request_json).unwrap_or(Value::Null);
                    let failure_reason: Option<String> = row.get(6)?;
                    Ok(job_json(
                        id,
                        &kind,
                        (row.get(1)?, row.get(2)?, failure_reason.as_deref()),
                        &request,
                        &row.get::<_, String>(4)?,
                        &row.get::<_, String>(5)?,
                    ))
                },
            )
            .optional()
            .map_err(|_| StoreError)
    }

    /// Moves the owner's job `id` to `status`, stamped with this transaction's time.
    pub(crate) fn set_job_state(
        &self,
        id: Uuid,
        status: i64,
        progress: i64,
        failure_reason: Option<&str>,
    ) -> Result<(), StoreError> {
        self.transaction
            .execute(
                "UPDATE native_operation_job
                 SET status = ?1, progress = ?2, failure_reason = ?3, updated_at = ?4
                 WHERE user_id = ?5 AND public_id = ?6",
                params![
                    status,
                    progress,
                    failure_reason,
                    self.timestamp,
                    self.user_id.to_string(),
                    id.to_string()
                ],
            )
            .map_err(|_| StoreError)?;
        Ok(())
    }

    /// Replaces what the owner's job `id` records of its request, as a job does when it learns
    /// more about its work, such as an import's period.
    pub(crate) fn set_job_request(&self, id: Uuid, request: &Value) -> Result<(), StoreError> {
        let request_json = serde_json::to_string(request).map_err(|_| StoreError)?;
        self.transaction
            .execute(
                "UPDATE native_operation_job SET request_json = ?1, updated_at = ?2
                 WHERE user_id = ?3 AND public_id = ?4",
                params![
                    request_json,
                    self.timestamp,
                    self.user_id.to_string(),
                    id.to_string()
                ],
            )
            .map_err(|_| StoreError)?;
        Ok(())
    }

    /// The file the owner's job `id` processes, when it is kept.
    pub(crate) fn job_file(&self, id: Uuid) -> Result<Option<Vec<u8>>, StoreError> {
        self.transaction
            .query_row(
                "SELECT file.content FROM native_import_file AS file
                 JOIN native_operation_job AS job ON job.public_id = file.job_id
                 WHERE job.user_id = ?1 AND file.job_id = ?2",
                params![self.user_id.to_string(), id.to_string()],
                |row| row.get(0),
            )
            .optional()
            .map_err(|_| StoreError)
    }

    /// Stores a new record, which plays `role` in the write; the identifier may be chosen by the
    /// caller, the lifecycle fields never are. In a local copy's captured call a role names one
    /// record: a second record under a role the write already assigned is a [`StoreError`], so
    /// the write rolls back rather than send an entry that lost an assigned id.
    pub(crate) fn insert(
        &self,
        role: Role<'_>,
        resource: &str,
        mut body: Value,
    ) -> Result<Value, StoreError> {
        let key = role.key();
        if capture::with_call(|_| ()).is_some() && self.notes.borrow().assigned.contains_key(&key) {
            return Err(StoreError);
        }
        let object = body.as_object_mut().ok_or(StoreError)?;
        let id = object
            .get("id")
            .and_then(Value::as_str)
            .and_then(|value| Uuid::parse_str(value).ok())
            .unwrap_or_else(Uuid::new_v4);
        object.insert("id".to_owned(), Value::String(id.to_string()));
        // Lifecycle fields are server-controlled: a client value would make the document disagree
        // with the indexed `is_deleted`/`created_at` columns.
        object.insert(
            "createdAt".to_owned(),
            Value::String(self.timestamp.to_owned()),
        );
        object.insert(
            "updatedAt".to_owned(),
            Value::String(self.timestamp.to_owned()),
        );
        object.insert("isDeleted".to_owned(), Value::Bool(false));
        // `FinancialTransaction`'s default: a transaction no import names is manual.
        if resource == TRANSACTIONS && object.get("sourceType").is_none_or(Value::is_null) {
            object.insert("sourceType".to_owned(), Value::from(MANUAL_SOURCE));
        }
        let body_json = serde_json::to_string(&body).map_err(|_| StoreError)?;
        self.transaction
            .execute(
                "INSERT INTO native_offline_record(user_id, resource, public_id, body_json, is_deleted, created_at, updated_at)
                 VALUES (?1, ?2, ?3, ?4, 0, ?5, ?5)",
                params![self.user_id.to_string(), resource, id.to_string(), body_json, self.timestamp],
            )
            .map_err(|_| StoreError)?;
        self.audit(resource, id, "Create")?;
        let mut notes = self.notes.borrow_mut();
        notes.assigned.insert(key, id);
        notes.touched.insert(id);
        Ok(body)
    }

    /// Merges the fields `changes` computes from a live record into it. A soft-deleted record is
    /// not updatable, as in the HTTP host, and yields `None`.
    pub(crate) fn update_with(
        &self,
        resource: &str,
        id: Uuid,
        changes: impl FnOnce(&Value) -> Value,
    ) -> Result<Option<Value>, StoreError> {
        let Some(existing) = self
            .transaction
            .query_row(
                "SELECT body_json FROM native_offline_record
                 WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3 AND is_deleted = 0",
                params![self.user_id.to_string(), resource, id.to_string()],
                |row| row.get::<_, String>(0),
            )
            .optional()
            .map_err(|_| StoreError)?
        else {
            return Ok(None);
        };
        let existing: Value = serde_json::from_str(&existing).map_err(|_| StoreError)?;
        let Value::Object(updates) = changes(&existing) else {
            return Err(StoreError);
        };
        let mut merged = existing.as_object().cloned().unwrap_or_default();
        for (key, value) in updates {
            if !matches!(key.as_str(), "id" | "createdAt" | "updatedAt" | "isDeleted") {
                merged.insert(key, value);
            }
        }
        merged.insert("id".to_owned(), Value::String(id.to_string()));
        let result = Value::Object(merged);
        if !self.replace(resource, &result, "Update")? {
            return Ok(None);
        }
        Ok(Some(self.stamped(result)))
    }

    /// Rewrites a stored record of the owner, `isDeleted` included, stamping `updatedAt` and
    /// auditing `operation`. Returns whether the record existed.
    pub(crate) fn replace(
        &self,
        resource: &str,
        record: &Value,
        operation: &str,
    ) -> Result<bool, StoreError> {
        let replaced = self.rewrite(resource, record)?;
        if replaced {
            let id = record_id(record).ok_or(StoreError)?;
            self.audit(resource, id, operation)?;
        }
        Ok(replaced)
    }

    /// Like [`Self::replace`] without an audit entry, for the records a bulk operation changes
    /// on behalf of the one entity it audits, as the HTTP host's set-based updates do.
    pub(crate) fn rewrite(&self, resource: &str, record: &Value) -> Result<bool, StoreError> {
        self.store_document(resource, &self.stamped(record.clone()))
    }

    /// Like [`Self::rewrite`], keeping the record's own `updatedAt`: for a schema migration,
    /// which is not an edit by the owner.
    pub(crate) fn rewrite_keeping_timestamp(
        &self,
        resource: &str,
        record: &Value,
    ) -> Result<bool, StoreError> {
        self.store_document(resource, record)
    }

    fn store_document(&self, resource: &str, record: &Value) -> Result<bool, StoreError> {
        let id = record_id(record).ok_or(StoreError)?;
        let updated_at = record["updatedAt"].as_str().unwrap_or(self.timestamp);
        let deleted = record["isDeleted"].as_bool().unwrap_or(false);
        let json = serde_json::to_string(record).map_err(|_| StoreError)?;
        let changed = self
            .transaction
            .execute(
                "UPDATE native_offline_record SET body_json = ?1, is_deleted = ?2, updated_at = ?3
                 WHERE user_id = ?4 AND resource = ?5 AND public_id = ?6",
                params![
                    json,
                    deleted,
                    updated_at,
                    self.user_id.to_string(),
                    resource,
                    id.to_string()
                ],
            )
            .map_err(|_| StoreError)?;
        if changed == 1 {
            self.notes.borrow_mut().touched.insert(id);
        }
        Ok(changed == 1)
    }

    /// Records a successful operation in the owner's audit trail.
    pub(crate) fn audit(
        &self,
        resource: &str,
        id: Uuid,
        operation: &str,
    ) -> Result<(), StoreError> {
        append_audit(
            &self.transaction,
            self.user_id,
            resource,
            id,
            operation,
            "Succeeded",
            self.timestamp,
        )
        .map_err(|_| StoreError)
    }

    fn stamped(&self, mut record: Value) -> Value {
        if let Some(object) = record.as_object_mut() {
            object.insert(
                "updatedAt".to_owned(),
                Value::String(self.timestamp.to_owned()),
            );
        }
        record
    }
}

/// Why a local account could not be created: only an existing account is a conflict; any other
/// failure is a storage error.
#[derive(Debug)]
pub(crate) enum LocalAccountCreationError {
    AlreadyExists,
    Store,
}

impl From<StoreError> for LocalAccountCreationError {
    fn from(_: StoreError) -> Self {
        Self::Store
    }
}

/// Creates the database's directory. Not on the web: the database is a name in the OPFS pool,
/// and the browser has no file system for `std::fs`.
#[cfg(not(all(target_family = "wasm", target_os = "unknown")))]
fn prepare_parent(database_path: &std::path::Path) -> std::io::Result<()> {
    if let Some(parent) = database_path
        .parent()
        .filter(|parent| !parent.as_os_str().is_empty())
    {
        std::fs::create_dir_all(parent)?;
    }
    Ok(())
}

/// Brings the schema up to date, on the connection [`NativeStore::initialize`] opens (in
/// single-connection mode, the store's one connection).
fn migrate(connection: &mut Connection) -> rusqlite::Result<()> {
    connection.execute_batch(
        "PRAGMA foreign_keys = ON;
         PRAGMA journal_mode = WAL;
         CREATE TABLE IF NOT EXISTS native_schema_migration (
             version INTEGER PRIMARY KEY NOT NULL,
             applied_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
         );
         CREATE TABLE IF NOT EXISTS native_user_profile (
             public_id TEXT PRIMARY KEY NOT NULL,
             display_name TEXT NOT NULL CHECK(length(display_name) BETWEEN 1 AND 200),
             display_currency TEXT NULL CHECK(display_currency IS NULL OR length(display_currency) = 3),
             created_at TEXT NOT NULL,
             updated_at TEXT NOT NULL
         );
         CREATE TABLE IF NOT EXISTS native_local_account (
             public_id TEXT PRIMARY KEY NOT NULL,
             user_id TEXT NOT NULL UNIQUE REFERENCES native_user_profile(public_id) ON DELETE CASCADE,
             name TEXT NOT NULL UNIQUE CHECK(length(name) BETWEEN 1 AND 200),
             secret_hash TEXT NOT NULL,
             created_at TEXT NOT NULL,
             updated_at TEXT NOT NULL
         );
         CREATE TABLE IF NOT EXISTS native_financial_account (
             public_id TEXT PRIMARY KEY NOT NULL,
             user_id TEXT NOT NULL REFERENCES native_user_profile(public_id) ON DELETE RESTRICT,
             name TEXT NOT NULL CHECK(length(name) BETWEEN 1 AND 200),
             institution TEXT NULL CHECK(institution IS NULL OR length(institution) <= 200),
             account_type INTEGER NOT NULL CHECK(account_type BETWEEN 1 AND 4),
             currency_code TEXT NOT NULL CHECK(length(currency_code) = 3),
             opening_balance TEXT NOT NULL,
             is_deleted INTEGER NOT NULL DEFAULT 0 CHECK(is_deleted IN (0, 1)),
             created_at TEXT NOT NULL,
             updated_at TEXT NOT NULL
         );
         CREATE INDEX IF NOT EXISTS ix_native_financial_account_owner
             ON native_financial_account(user_id, is_deleted);
         CREATE TABLE IF NOT EXISTS native_local_recovery_code (
             public_id TEXT PRIMARY KEY NOT NULL,
             local_account_id TEXT NOT NULL REFERENCES native_local_account(public_id) ON DELETE CASCADE,
             code_hash TEXT NOT NULL,
             created_at TEXT NOT NULL,
             used_at TEXT NULL,
             UNIQUE(local_account_id, code_hash)
         );
         CREATE TABLE IF NOT EXISTS native_offline_record (
             public_id TEXT NOT NULL,
             user_id TEXT NOT NULL REFERENCES native_user_profile(public_id) ON DELETE RESTRICT,
             resource TEXT NOT NULL,
             body_json TEXT NOT NULL,
             is_deleted INTEGER NOT NULL DEFAULT 0 CHECK(is_deleted IN (0, 1)),
             created_at TEXT NOT NULL,
             updated_at TEXT NOT NULL,
             PRIMARY KEY(user_id, resource, public_id)
         );
         CREATE INDEX IF NOT EXISTS ix_native_offline_record_owner_resource
             ON native_offline_record(user_id, resource, is_deleted, created_at);
         CREATE TABLE IF NOT EXISTS native_audit_entry (
             public_id TEXT PRIMARY KEY NOT NULL,
             user_id TEXT NOT NULL REFERENCES native_user_profile(public_id) ON DELETE RESTRICT,
             entity_type TEXT NOT NULL,
             entity_id TEXT NOT NULL,
             operation TEXT NOT NULL,
             outcome TEXT NOT NULL,
             occurred_at TEXT NOT NULL
         );
         CREATE TABLE IF NOT EXISTS native_operation_job (
             public_id TEXT PRIMARY KEY NOT NULL,
             user_id TEXT NOT NULL REFERENCES native_user_profile(public_id) ON DELETE RESTRICT,
             kind TEXT NOT NULL,
             status INTEGER NOT NULL CHECK(status BETWEEN 1 AND 4),
             progress INTEGER NOT NULL CHECK(progress BETWEEN 0 AND 100),
             request_json TEXT NOT NULL,
             created_at TEXT NOT NULL,
             updated_at TEXT NOT NULL
         );
         INSERT OR IGNORE INTO native_schema_migration(version) VALUES (1);",
    )?;
    let has_display_currency = {
        let mut statement = connection.prepare("PRAGMA table_info(native_user_profile)")?;
        statement
            .query_map([], |row| row.get::<_, String>(1))?
            .collect::<rusqlite::Result<Vec<_>>>()?
            .iter()
            .any(|column| column == "display_currency")
    };
    if !has_display_currency {
        connection.execute(
            "ALTER TABLE native_user_profile ADD COLUMN display_currency TEXT NULL",
            [],
        )?;
    }
    // Version 2 moved schema-version-1 accounts into the shared record store. The copy runs
    // once: repeating it on every initialization would resurrect hard-deleted accounts and, for
    // an erased owner, fail on the profile foreign key and block initialization.
    let has_v2: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = 2)",
        [],
        |row| row.get(0),
    )?;
    if !has_v2 {
        let transaction = connection.transaction()?;
        transaction.execute_batch(
            "INSERT OR IGNORE INTO native_offline_record(
                 public_id, user_id, resource, body_json, is_deleted, created_at, updated_at)
             SELECT public_id, user_id, 'accounts', json_object(
                 'id', public_id,
                 'name', name,
                 'institution', institution,
                 'accountType', account_type,
                 'currencyCode', currency_code,
                 'openingBalance', json(opening_balance),
                 'isDeleted', json(CASE is_deleted WHEN 1 THEN 'true' ELSE 'false' END),
                 'createdAt', created_at,
                 'updatedAt', updated_at),
                 is_deleted, created_at, updated_at
             FROM native_financial_account;
             INSERT INTO native_schema_migration(version) VALUES (2);",
        )?;
        transaction.commit()?;
    }
    let has_v3: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = 3)",
        [],
        |row| row.get(0),
    )?;
    if !has_v3 {
        let transaction = connection.transaction()?;
        transaction.execute_batch(
            "CREATE TABLE native_audit_subject (
                 user_id TEXT PRIMARY KEY NOT NULL
                     REFERENCES native_user_profile(public_id) ON DELETE RESTRICT,
                 subject_reference TEXT NOT NULL UNIQUE
             );
             CREATE TABLE native_audit_entry_v3 (
                 public_id TEXT PRIMARY KEY NOT NULL,
                 subject_reference TEXT NULL,
                 entity_type TEXT NULL,
                 entity_id TEXT NULL,
                 operation TEXT NOT NULL,
                 outcome TEXT NOT NULL,
                 occurred_at TEXT NOT NULL
             );",
        )?;
        let user_ids = {
            let mut statement = transaction
                .prepare("SELECT DISTINCT user_id FROM native_audit_entry ORDER BY user_id")?;
            statement
                .query_map([], |row| row.get::<_, String>(0))?
                .collect::<rusqlite::Result<Vec<_>>>()?
        };
        for user_id in user_ids {
            transaction.execute(
                "INSERT INTO native_audit_subject(user_id, subject_reference) VALUES (?1, ?2)",
                params![user_id, Uuid::new_v4().to_string()],
            )?;
        }
        transaction.execute_batch(
            "INSERT INTO native_audit_entry_v3(
                 public_id, subject_reference, entity_type, entity_id, operation, outcome, occurred_at)
             SELECT entry.public_id, subject.subject_reference, entry.entity_type, entry.entity_id,
                    entry.operation, entry.outcome, entry.occurred_at
             FROM native_audit_entry AS entry
             LEFT JOIN native_audit_subject AS subject ON subject.user_id = entry.user_id;
             DROP TABLE native_audit_entry;
             ALTER TABLE native_audit_entry_v3 RENAME TO native_audit_entry;
             CREATE INDEX ix_native_audit_entry_subject
                 ON native_audit_entry(subject_reference, occurred_at);
             INSERT INTO native_schema_migration(version) VALUES (3);",
        )?;
        transaction.commit()?;
    }
    let has_failure_reason =
        table_has_column(connection, "native_operation_job", "failure_reason")?;
    if !has_failure_reason {
        connection.execute(
            "ALTER TABLE native_operation_job ADD COLUMN failure_reason TEXT NULL",
            [],
        )?;
    }
    connection.execute_batch(
        "CREATE TABLE IF NOT EXISTS native_personal_archive (
             job_id TEXT PRIMARY KEY NOT NULL
                 REFERENCES native_operation_job(public_id) ON DELETE CASCADE,
             content BLOB NOT NULL,
             expires_at TEXT NOT NULL
         );
         INSERT OR IGNORE INTO native_schema_migration(version) VALUES (4);",
    )?;
    // Version 5: earlier versions queued file imports and data-set exports, then marked them
    // completed without parsing or rendering anything. Those jobs are reported as failed with
    // the reason, so a user can see the file was never imported instead of trusting a false
    // "completed". Personal-data archives were really generated and are left alone.
    let has_v5: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = 5)",
        [],
        |row| row.get(0),
    )?;
    if !has_v5 {
        let transaction = connection.transaction()?;
        transaction.execute(
            "UPDATE native_operation_job SET status = 4, progress = 0, failure_reason = ?1
             WHERE kind LIKE '/api/imports/%' AND status <> 4",
            params![UNPROCESSED_IMPORT],
        )?;
        transaction.execute(
            "UPDATE native_operation_job SET status = 4, progress = 0, failure_reason = ?1
             WHERE kind = '/api/exports' AND status <> 4",
            params![UNPROCESSED_EXPORT],
        )?;
        transaction.execute(
            "INSERT INTO native_schema_migration(version) VALUES (5)",
            [],
        )?;
        transaction.commit()?;
    }
    // Version 8 (6 and 7 are data migrations, see `NativeStore::initialize`): an import keeps
    // its file beside its job, so the job can run in the background and be retried after a
    // failure, as the HTTP host keeps the file in the job's payload.
    connection.execute_batch(
        "CREATE TABLE IF NOT EXISTS native_import_file (
             job_id TEXT PRIMARY KEY NOT NULL
                 REFERENCES native_operation_job(public_id) ON DELETE CASCADE,
             content BLOB NOT NULL
         );
         INSERT OR IGNORE INTO native_schema_migration(version) VALUES (8);",
    )?;
    // Version 10 (9 is a data migration): a record or import job restored from a personal-data
    // archive keeps the archive's fields the core has no field of its own for, or computes,
    // beside its body, so archiving it again writes them back (`docs/archive-format.md`, *kept
    // aside*). Only the archive code reads and writes the columns.
    let has_v10: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = 10)",
        [],
        |row| row.get(0),
    )?;
    if !has_v10 {
        let transaction = connection.transaction()?;
        for table in ["native_offline_record", "native_operation_job"] {
            if !table_has_column(&transaction, table, "archive_extra_json")? {
                transaction.execute(
                    &format!("ALTER TABLE {table} ADD COLUMN archive_extra_json TEXT"),
                    [],
                )?;
            }
        }
        // A kept deletion cascade belongs to the deletion the archive recorded: once the record
        // is restored or deleted again, the core's own lifecycle owns it, and a record the core
        // deleted itself is archived with its own id. Every path that flips `is_deleted`
        // clears it here; an update that writes the column itself (a restore) is left alone.
        transaction.execute_batch(
            "CREATE TRIGGER IF NOT EXISTS native_offline_record_lifecycle_clears_cascade
             AFTER UPDATE OF is_deleted ON native_offline_record
             WHEN OLD.is_deleted <> NEW.is_deleted
                  AND NEW.archive_extra_json IS NOT NULL
                  AND NEW.archive_extra_json IS OLD.archive_extra_json
             BEGIN
                 UPDATE native_offline_record
                    SET archive_extra_json =
                        NULLIF(json_remove(NEW.archive_extra_json, '$.deletionCascadeId'), '{}')
                  WHERE user_id = NEW.user_id AND resource = NEW.resource
                    AND public_id = NEW.public_id;
             END;",
        )?;
        transaction.execute(
            "INSERT INTO native_schema_migration(version) VALUES (10)",
            [],
        )?;
        transaction.commit()?;
    }
    // Version 11: a local copy, a replica of a server account (`docs/openapi` is untouched: the
    // replica exports are core-only). `native_replica` is the marker (one row once a start
    // began), the outbox holds the writes waiting for the server, a conflict is an outbox entry
    // the server refused (it keeps its sequence), and `sync_version` is a record's version on
    // the server.
    let has_v11: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = 11)",
        [],
        |row| row.get(0),
    )?;
    if !has_v11 {
        let transaction = connection.transaction()?;
        transaction.execute_batch(
            "CREATE TABLE IF NOT EXISTS native_replica (
                 singleton INTEGER PRIMARY KEY CHECK(singleton = 1),
                 user_id TEXT NOT NULL
                     REFERENCES native_user_profile(public_id) ON DELETE CASCADE,
                 server_address TEXT NOT NULL,
                 subject TEXT NOT NULL,
                 cursor TEXT NULL,
                 device_key_hash BLOB NOT NULL CHECK(length(device_key_hash) = 32),
                 import_job_id TEXT NOT NULL,
                 ready INTEGER NOT NULL DEFAULT 0 CHECK(ready IN (0, 1)),
                 started_at TEXT NOT NULL
             );
             CREATE TABLE IF NOT EXISTS native_replica_outbox (
                 sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                 replay_id TEXT NOT NULL UNIQUE,
                 method TEXT NOT NULL,
                 route TEXT NOT NULL,
                 query_json TEXT NOT NULL,
                 body_json TEXT NULL,
                 upload_json TEXT NULL,
                 assigned_ids_json TEXT NOT NULL,
                 base_versions_json TEXT NOT NULL,
                 target_id TEXT NULL,
                 touched_json TEXT NOT NULL,
                 made_at TEXT NOT NULL
             );
             CREATE TABLE IF NOT EXISTS native_replica_conflict (
                 id TEXT PRIMARY KEY NOT NULL,
                 sequence INTEGER NOT NULL UNIQUE,
                 replay_id TEXT NOT NULL,
                 method TEXT NOT NULL,
                 route TEXT NOT NULL,
                 query_json TEXT NOT NULL,
                 body_json TEXT NULL,
                 upload_json TEXT NULL,
                 assigned_ids_json TEXT NOT NULL,
                 base_versions_json TEXT NOT NULL,
                 target_id TEXT NULL,
                 touched_json TEXT NOT NULL,
                 made_at TEXT NOT NULL,
                 refused_at TEXT NOT NULL,
                 status INTEGER NOT NULL,
                 code TEXT NULL,
                 message TEXT NOT NULL,
                 depends_on INTEGER NULL
             );
             CREATE TABLE IF NOT EXISTS native_replica_dirty_statement (
                 statement_id TEXT PRIMARY KEY NOT NULL
             );
             CREATE TABLE IF NOT EXISTS native_replica_refresh (
                 record_id TEXT PRIMARY KEY NOT NULL
             );",
        )?;
        if !table_has_column(&transaction, "native_offline_record", "sync_version")? {
            transaction.execute(
                "ALTER TABLE native_offline_record ADD COLUMN sync_version INTEGER NULL",
                [],
            )?;
        }
        transaction.execute(
            "INSERT INTO native_schema_migration(version) VALUES (11)",
            [],
        )?;
        transaction.commit()?;
    }
    Ok(())
}

/// The identifier of a stored record document.
pub(crate) fn record_id(record: &Value) -> Option<Uuid> {
    record
        .get("id")
        .and_then(Value::as_str)
        .and_then(|value| Uuid::parse_str(value).ok())
}

const TRANSACTIONS: &str = "transactions";
/// The kind of an archive import's job (UC-92).
pub(crate) const DATA_IMPORT: &str = "/api/me/data-import";
/// The code an `empty`-mode import of an account that holds records answers with.
pub(crate) const ACCOUNT_NOT_EMPTY: &str = "account-not-empty";
/// Why a replace is refused while another of the owner's jobs (an Excel or PDF import, a data
/// export) is pending or running: replace deletes the jobs, and their workers would go on
/// writing into the restored account.
pub(crate) const JOBS_RUNNING: &str = "Another import or a data export of this account is still running; import the archive again once it has finished.";
/// The reason a restore gives when the archive's ids are another account's (the API's
/// `ArchiveImportMessages.ArchiveCollides`).
const ARCHIVE_COLLIDES: &str =
    "Records in this archive already belong to another account on this server.";
/// The audit entry of a restore, as the API writes it.
const DATA_IMPORT_ENTITY: &str = "DataImport";
const DATA_IMPORT_OPERATION: &str = "ImportPersonalDataArchive";
/// The failure reason of a job a stopped process left unfinished.
const INTERRUPTED: &str = "interrupted";
/// Why a personal-data archive failed; an archive error's reason follows it.
const ARCHIVE_FAILED: &str = "The personal data archive could not be generated.";
/// `TransactionSourceType.Manual`.
const MANUAL_SOURCE: i64 = 1;
const UNPROCESSED_IMPORT: &str = "This file was not processed: file imports are not available offline. Import it through the hosted API.";
const UNPROCESSED_EXPORT: &str =
    "No file was produced: data-set exports are not available offline.";

fn table_has_column(connection: &Connection, table: &str, column: &str) -> rusqlite::Result<bool> {
    let mut statement = connection.prepare(&format!("PRAGMA table_info({table})"))?;
    Ok(statement
        .query_map([], |row| row.get::<_, String>(1))?
        .collect::<rusqlite::Result<Vec<_>>>()?
        .iter()
        .any(|name| name == column))
}

fn append_audit(
    transaction: &rusqlite::Transaction<'_>,
    user_id: Uuid,
    entity_type: &str,
    entity_id: Uuid,
    operation: &str,
    outcome: &str,
    timestamp: &str,
) -> rusqlite::Result<()> {
    let subject_reference = audit_subject(transaction, user_id)?;
    transaction.execute(
        "INSERT INTO native_audit_entry(public_id, subject_reference, entity_type, entity_id, operation, outcome, occurred_at)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
        params![Uuid::new_v4().to_string(), subject_reference, entity_type, entity_id.to_string(),
            operation, outcome, timestamp],
    )?;
    Ok(())
}

fn audit_subject(
    transaction: &rusqlite::Transaction<'_>,
    user_id: Uuid,
) -> rusqlite::Result<String> {
    if let Some(reference) = transaction
        .query_row(
            "SELECT subject_reference FROM native_audit_subject WHERE user_id = ?1",
            params![user_id.to_string()],
            |row| row.get(0),
        )
        .optional()?
    {
        return Ok(reference);
    }

    let reference = Uuid::new_v4().to_string();
    transaction.execute(
        "INSERT INTO native_audit_subject(user_id, subject_reference) VALUES (?1, ?2)",
        params![user_id.to_string(), reference],
    )?;
    Ok(reference)
}

/// Erases `user_id` in `transaction`: its profile, local account and recovery codes, records and
/// jobs, and its audit subject, which detaches the audit trail it leaves behind; the one row it
/// adds is the trail's `EraseUserCommand`. Answers what was erased, as `POST /api/me/erasure`
/// does, or `None` (and writes nothing) when there is no such user. The caller commits.
fn erase_owner_on(
    transaction: &Transaction<'_>,
    user_id: Uuid,
    timestamp: &str,
) -> Result<Option<Value>, StoreError> {
    let user = user_id.to_string();
    let exists: bool = transaction
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM native_user_profile WHERE public_id = ?1)",
            params![user],
            |row| row.get(0),
        )
        .map_err(|_| StoreError)?;
    if !exists {
        return Ok(None);
    }

    let local_accounts = count(transaction, "native_local_account", &user)?;
    let recovery_codes: i64 = transaction
        .query_row(
            "SELECT count(*) FROM native_local_recovery_code
             WHERE local_account_id IN (
                 SELECT public_id FROM native_local_account WHERE user_id = ?1)",
            params![user],
            |row| row.get(0),
        )
        .map_err(|_| StoreError)?;
    let records = count(transaction, "native_offline_record", &user)?;
    let jobs = count(transaction, "native_operation_job", &user)?;
    let subject_reference = audit_subject(transaction, user_id).map_err(|_| StoreError)?;

    transaction
        .execute(
            "DELETE FROM native_local_recovery_code
             WHERE local_account_id IN (
                 SELECT public_id FROM native_local_account WHERE user_id = ?1)",
            params![user],
        )
        .map_err(|_| StoreError)?;
    transaction
        .execute(
            "DELETE FROM native_local_account WHERE user_id = ?1",
            params![user],
        )
        .map_err(|_| StoreError)?;
    transaction
        .execute(
            "DELETE FROM native_offline_record WHERE user_id = ?1",
            params![user],
        )
        .map_err(|_| StoreError)?;
    // Schema-version-1 account rows were copied into native_offline_record by the version-2
    // migration, but the legacy table keeps an ON DELETE RESTRICT reference to the profile.
    transaction
        .execute(
            "DELETE FROM native_financial_account WHERE user_id = ?1",
            params![user],
        )
        .map_err(|_| StoreError)?;
    transaction
        .execute(
            "DELETE FROM native_operation_job WHERE user_id = ?1",
            params![user],
        )
        .map_err(|_| StoreError)?;
    transaction
        .execute(
            "INSERT INTO native_audit_entry(
                public_id, subject_reference, entity_type, entity_id, operation, outcome, occurred_at)
             VALUES (?1, ?2, NULL, NULL, 'EraseUserCommand', 'Succeeded', ?3)",
            params![Uuid::new_v4().to_string(), subject_reference, timestamp],
        )
        .map_err(|_| StoreError)?;
    transaction
        .execute(
            "DELETE FROM native_audit_subject WHERE user_id = ?1",
            params![user],
        )
        .map_err(|_| StoreError)?;
    transaction
        .execute(
            "DELETE FROM native_user_profile WHERE public_id = ?1",
            params![user],
        )
        .map_err(|_| StoreError)?;
    Ok(Some(serde_json::json!({
        "erased": {
            "profiles": 1,
            "credentials": local_accounts,
            "recoveryCodes": recovery_codes,
            "financialRecords": records,
            "jobs": jobs
        },
        "revokedConnections": 0,
        "irreversible": true
    })))
}

fn count(
    transaction: &rusqlite::Transaction<'_>,
    table: &str,
    user_id: &str,
) -> Result<i64, StoreError> {
    let sql = format!("SELECT count(*) FROM {table} WHERE user_id = ?1");
    transaction
        .query_row(&sql, params![user_id], |row| row.get(0))
        .map_err(|_| StoreError)
}

/// A job's `(status, progress, failure reason)`.
type JobState<'a> = (i64, i64, Option<&'a str>);

fn job_json(
    id: Uuid,
    kind: &str,
    (status, progress, failure_reason): JobState<'_>,
    request: &Value,
    created_at: &str,
    updated_at: &str,
) -> Value {
    let mut output = Map::new();
    output.insert("id".to_owned(), Value::String(id.to_string()));
    output.insert("kind".to_owned(), Value::String(kind.to_owned()));
    output.insert("status".to_owned(), Value::Number(status.into()));
    output.insert("progress".to_owned(), Value::Number(progress.into()));
    output.insert(
        "failureReason".to_owned(),
        failure_reason.map_or(Value::Null, |reason| Value::String(reason.to_owned())),
    );
    output.insert("request".to_owned(), request.clone());
    output.insert("createdAt".to_owned(), Value::String(created_at.to_owned()));
    output.insert("updatedAt".to_owned(), Value::String(updated_at.to_owned()));
    Value::Object(output)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::Path;

    fn temp_database() -> PathBuf {
        std::env::temp_dir().join(format!("fortuna-persistence-{}.db", Uuid::new_v4()))
    }

    fn remove_database(path: &Path) {
        for suffix in ["", "-wal", "-shm"] {
            let mut file = path.as_os_str().to_owned();
            file.push(suffix);
            let _ = std::fs::remove_file(file);
        }
    }

    /// Stores an owner and one job of each given status, through a connection of the test's own.
    fn seed_jobs(path: &Path, statuses: &[(i64, Option<&str>)]) -> Vec<String> {
        let connection = Connection::open(path).unwrap();
        let user = Uuid::new_v4().to_string();
        let now = "2026-12-19T10:00:00Z";
        connection
            .execute(
                "INSERT INTO native_user_profile(public_id, display_name, created_at, updated_at)
                 VALUES (?1, 'Local User', ?2, ?2)",
                params![user, now],
            )
            .unwrap();
        statuses
            .iter()
            .map(|(status, failure_reason)| {
                let id = Uuid::new_v4().to_string();
                connection
                    .execute(
                        "INSERT INTO native_operation_job(public_id, user_id, kind, status, progress,
                             request_json, created_at, updated_at, failure_reason)
                         VALUES (?1, ?2, '/api/me/data-export', ?3, 50, '{}', ?4, ?4, ?5)",
                        params![id, user, status, now, failure_reason],
                    )
                    .unwrap();
                id
            })
            .collect()
    }

    fn job_state(path: &Path, id: &str) -> (i64, Option<String>) {
        Connection::open(path)
            .unwrap()
            .query_row(
                "SELECT status, failure_reason FROM native_operation_job WHERE public_id = ?1",
                [id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap()
    }

    #[test]
    fn given_a_data_export_running_when_a_replace_restores_then_refused_and_its_job_kept() {
        let path = temp_database();
        let store = NativeStore::initialize(path.clone()).unwrap();
        let running = seed_jobs(&path, &[(2, None)]);
        let user: String = Connection::open(&path)
            .unwrap()
            .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                row.get(0)
            })
            .unwrap();
        let user = Uuid::parse_str(&user).unwrap();

        let outcome = store
            .restore_archive(
                user,
                Uuid::new_v4(),
                RestorePlan::default(),
                RestoreMode::Replace,
                "2026-12-19T10:05:00Z",
                "2026-12-20T10:05:00Z",
            )
            .unwrap();

        assert_eq!(RestoreOutcome::Refused(JOBS_RUNNING.to_owned()), outcome);
        assert_eq!((2, None), job_state(&path, &running[0]));
        drop(store);
        remove_database(&path);
    }

    #[test]
    fn given_a_job_left_running_when_the_core_initializes_then_it_is_failed_as_interrupted() {
        let path = temp_database();
        drop(NativeStore::initialize(path.clone()).unwrap());
        let running = seed_jobs(&path, &[(2, None)]);

        drop(NativeStore::initialize(path.clone()).unwrap());

        assert_eq!(
            (4, Some("interrupted".to_owned())),
            job_state(&path, &running[0])
        );
        remove_database(&path);
    }

    #[test]
    fn given_a_job_left_pending_when_the_core_initializes_then_it_is_failed_as_interrupted() {
        let path = temp_database();
        drop(NativeStore::initialize(path.clone()).unwrap());
        let pending = seed_jobs(&path, &[(1, None)]);

        drop(NativeStore::initialize(path.clone()).unwrap());

        assert_eq!(
            (4, Some("interrupted".to_owned())),
            job_state(&path, &pending[0])
        );
        remove_database(&path);
    }

    #[test]
    fn given_finished_jobs_when_the_core_initializes_then_they_are_left_alone() {
        let path = temp_database();
        drop(NativeStore::initialize(path.clone()).unwrap());
        let finished = seed_jobs(&path, &[(3, None), (4, Some("The file was empty."))]);

        drop(NativeStore::initialize(path.clone()).unwrap());

        assert_eq!((3, None), job_state(&path, &finished[0]));
        assert_eq!(
            (4, Some("The file was empty.".to_owned())),
            job_state(&path, &finished[1])
        );
        remove_database(&path);
    }

    #[test]
    fn given_restored_import_jobs_left_pending_or_running_when_the_core_initializes_then_they_are_left_alone()
     {
        let path = temp_database();
        drop(NativeStore::initialize(path.clone()).unwrap());
        let restored = seed_jobs(&path, &[(1, None), (2, None)]);
        let connection = Connection::open(&path).unwrap();
        for id in &restored {
            connection
                .execute(
                    "UPDATE native_operation_job SET kind = '/api/imports/pluggy',
                         archive_extra_json = '{\"sourceType\":\"Pluggy\"}'
                     WHERE public_id = ?1",
                    [id],
                )
                .unwrap();
        }
        drop(connection);

        drop(NativeStore::initialize(path.clone()).unwrap());

        // An archive's job is a record of what happened elsewhere: no worker of this core ran
        // it, so none was interrupted.
        assert_eq!((1, None), job_state(&path, &restored[0]));
        assert_eq!((2, None), job_state(&path, &restored[1]));
        remove_database(&path);
    }

    #[test]
    fn given_archive_imports_left_pending_or_running_when_the_core_initializes_then_they_fail_with_an_expiry()
     {
        let path = temp_database();
        drop(NativeStore::initialize(path.clone()).unwrap());
        let imports = seed_jobs(&path, &[(1, None), (2, None)]);
        let connection = Connection::open(&path).unwrap();
        for id in &imports {
            connection
                .execute(
                    "UPDATE native_operation_job SET kind = ?1, request_json = '{\"mode\":\"empty\"}'
                     WHERE public_id = ?2",
                    params![DATA_IMPORT, id],
                )
                .unwrap();
        }
        drop(connection);
        let before = chrono::Utc::now();

        drop(NativeStore::initialize(path.clone()).unwrap());

        // An import whose worker died (or never began) is failed, and readable for as long as
        // a finished one: its expiry is set, or it would be polled forever.
        let connection = Connection::open(&path).unwrap();
        for id in &imports {
            assert_eq!((4, Some(INTERRUPTED.to_owned())), job_state(&path, id));
            let expires_at: String = connection
                .query_row(
                    "SELECT json_extract(request_json, '$.expiresAt') FROM native_operation_job
                     WHERE public_id = ?1",
                    [id],
                    |row| row.get(0),
                )
                .unwrap();
            let expires_at = chrono::DateTime::parse_from_rfc3339(&expires_at).unwrap();
            assert!(
                expires_at > before + chrono::Duration::hours(23),
                "{expires_at}"
            );
        }
        remove_database(&path);
    }

    #[test]
    fn given_a_version_9_store_when_initialized_then_records_and_jobs_gain_the_archive_extra_column()
     {
        let path = temp_database();
        drop(NativeStore::initialize(path.clone()).unwrap());
        let ids = seed_jobs(&path, &[]);
        assert!(ids.is_empty());
        let connection = Connection::open(&path).unwrap();
        let user: String = connection
            .query_row("SELECT public_id FROM native_user_profile", [], |row| {
                row.get(0)
            })
            .unwrap();
        connection
            .execute_batch(
                "DROP TRIGGER IF EXISTS native_offline_record_lifecycle_clears_cascade;
                 ALTER TABLE native_offline_record DROP COLUMN archive_extra_json;
                 ALTER TABLE native_operation_job DROP COLUMN archive_extra_json;
                 DELETE FROM native_schema_migration WHERE version = 10;",
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO native_offline_record(public_id, user_id, resource, body_json,
                     is_deleted, created_at, updated_at)
                 VALUES ('c1', ?1, 'tags', '{\"id\":\"c1\"}', 0, 't', 't')",
                params![user],
            )
            .unwrap();
        drop(connection);

        drop(NativeStore::initialize(path.clone()).unwrap());

        let connection = Connection::open(&path).unwrap();
        assert!(
            table_has_column(&connection, "native_offline_record", "archive_extra_json").unwrap()
        );
        assert!(
            table_has_column(&connection, "native_operation_job", "archive_extra_json").unwrap()
        );
        let (body, extra): (String, Option<String>) = connection
            .query_row(
                "SELECT body_json, archive_extra_json FROM native_offline_record",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(("{\"id\":\"c1\"}".to_owned(), None), (body, extra));
        let applied: bool = connection
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM native_schema_migration WHERE version = 10)",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert!(applied);
        drop(connection);
        remove_database(&path);
    }

    #[test]
    fn given_version_ten_database_when_initialized_then_replica_tables_and_sync_version_exist() {
        let path = temp_database();
        drop(NativeStore::initialize(path.clone()).unwrap());
        let connection = Connection::open(&path).unwrap();
        connection
            .execute_batch(
                "DROP TABLE native_replica_refresh;
                 DROP TABLE native_replica_dirty_statement;
                 DROP TABLE native_replica_conflict;
                 DROP TABLE native_replica_outbox;
                 DROP TABLE native_replica;
                 ALTER TABLE native_offline_record DROP COLUMN sync_version;
                 DELETE FROM native_schema_migration WHERE version = 11;",
            )
            .unwrap();
        drop(connection);

        drop(NativeStore::initialize(path.clone()).unwrap());
        // Initializing again is harmless.
        drop(NativeStore::initialize(path.clone()).unwrap());

        let connection = Connection::open(&path).unwrap();
        for table in [
            "native_replica",
            "native_replica_outbox",
            "native_replica_conflict",
            "native_replica_dirty_statement",
            "native_replica_refresh",
        ] {
            let exists: bool = connection
                .query_row(
                    "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = ?1)",
                    [table],
                    |row| row.get(0),
                )
                .unwrap();
            assert!(exists, "{table}");
        }
        for column in ["target_id", "touched_json", "base_versions_json"] {
            assert!(table_has_column(&connection, "native_replica_conflict", column).unwrap());
            assert!(table_has_column(&connection, "native_replica_outbox", column).unwrap());
        }
        assert!(table_has_column(&connection, "native_offline_record", "sync_version").unwrap());
        let applied: i64 = connection
            .query_row(
                "SELECT COUNT(*) FROM native_schema_migration WHERE version = 11",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(1, applied);
        drop(connection);
        remove_database(&path);
    }

    #[test]
    fn given_captured_call_when_written_failing_succeeding_and_again_then_one_record_and_one_entry()
    {
        let path = temp_database();
        let store = NativeStore::initialize(path.clone()).unwrap();
        let user = Uuid::new_v4();
        store
            .with_connection(|connection| {
                connection.execute(
                    "INSERT INTO native_user_profile(
                         public_id, display_name, display_currency, created_at, updated_at)
                     VALUES (?1, 'Owner', 'BRL', 't', 't')",
                    [user.to_string()],
                )?;
                connection.execute(
                    "INSERT INTO native_replica(singleton, user_id, server_address, subject,
                         cursor, device_key_hash, import_job_id, ready, started_at)
                     VALUES (1, ?1, 'https://fortuna.example', 'sub-1', 'c-1', zeroblob(32),
                         ?2, 1, 't')",
                    [user.to_string(), Uuid::new_v4().to_string()],
                )
            })
            .unwrap();
        let counts = || {
            store
                .with_connection(|connection| {
                    let count = |table: &str| {
                        connection.query_row(&format!("SELECT COUNT(*) FROM {table}"), [], |row| {
                            row.get::<_, i64>(0)
                        })
                    };
                    Ok((
                        count("native_offline_record")?,
                        count("native_replica_outbox")?,
                    ))
                })
                .unwrap()
        };
        let call = capture::begin(capture::CapturedRequest {
            method: "POST",
            route: "/api/tags".to_owned(),
            query: Value::Object(Map::new()),
            body: Some(serde_json::json!({"name": "Groceries"})),
            upload: None,
            target: None,
        });

        let failed = store.write(user, "2026-12-20T10:00:00Z", |records| {
            records.insert(Role::Id, "tags", serde_json::json!({"name": "Groceries"}))?;
            Err::<(), _>(StoreError)
        });

        assert!(failed.is_err());
        assert_eq!((0, 0), counts());
        // The same work, succeeding, is recorded with its write.
        store
            .write(user, "2026-12-20T10:00:01Z", |records| {
                records.insert(Role::Id, "tags", serde_json::json!({"name": "Groceries"}))
            })
            .unwrap();
        assert_eq!((1, 1), counts());
        // A call writes its entry once: a second write that touches records is refused whole.
        let again = store.write(user, "2026-12-20T10:00:02Z", |records| {
            records.insert(Role::Id, "tags", serde_json::json!({"name": "Dining"}))
        });
        assert!(again.is_err());
        assert_eq!((1, 1), counts());
        drop(call);
        drop(store);
        remove_database(&path);
    }

    /// A store at a new database holding `user`'s profile and a ready copy of it.
    fn store_with_copy(path: &std::path::Path, user: Uuid) -> NativeStore {
        let store = NativeStore::initialize(path.to_path_buf()).unwrap();
        store
            .with_connection(|connection| {
                connection.execute(
                    "INSERT INTO native_user_profile(
                         public_id, display_name, display_currency, created_at, updated_at)
                     VALUES (?1, 'Owner', 'BRL', 't', 't')",
                    [user.to_string()],
                )?;
                connection.execute(
                    "INSERT INTO native_replica(singleton, user_id, server_address, subject,
                         cursor, device_key_hash, import_job_id, ready, started_at)
                     VALUES (1, ?1, 'https://fortuna.example', 'sub-1', 'c-1', zeroblob(32),
                         ?2, 1, 't')",
                    [user.to_string(), Uuid::new_v4().to_string()],
                )
            })
            .unwrap();
        store
    }

    #[test]
    fn given_captured_call_when_a_write_assigns_one_role_twice_then_it_fails_and_nothing_is_written()
     {
        let path = temp_database();
        let user = Uuid::new_v4();
        let store = store_with_copy(&path, user);
        let call = capture::begin(capture::CapturedRequest {
            method: "POST",
            route: "/api/tags".to_owned(),
            query: Value::Object(Map::new()),
            body: Some(serde_json::json!({"name": "Groceries"})),
            upload: None,
            target: None,
        });

        let written = store.write(user, "2026-12-20T10:00:00Z", |records| {
            records.insert(Role::Id, "tags", serde_json::json!({"name": "Groceries"}))?;
            records.insert(Role::Id, "tags", serde_json::json!({"name": "Dining"}))
        });

        assert!(written.is_err());
        let counts = store
            .with_connection(|connection| {
                connection.query_row(
                    "SELECT (SELECT COUNT(*) FROM native_offline_record)
                          + (SELECT COUNT(*) FROM native_replica_outbox)",
                    [],
                    |row| row.get::<_, i64>(0),
                )
            })
            .unwrap();
        assert_eq!(0, counts);
        drop(call);
        // Outside a copy's call, one role for many records stays allowed (an import's rows).
        let imported = store.write(user, "2026-12-20T10:00:01Z", |records| {
            records.insert(Role::Id, "tags", serde_json::json!({"name": "Groceries"}))?;
            records.insert(Role::Id, "tags", serde_json::json!({"name": "Dining"}))
        });
        assert!(imported.is_ok());
        drop(store);
        remove_database(&path);
    }

    #[test]
    fn given_ready_copy_when_another_user_ends_it_then_nothing_ends() {
        let path = temp_database();
        let user = Uuid::new_v4();
        let store = store_with_copy(&path, user);

        let ended = store
            .end_replica(Uuid::new_v4(), true, false, "2026-12-20T10:00:00Z")
            .unwrap();

        assert_eq!(EndOutcome::NotReplica, ended);
        assert!(store.replica_marker().unwrap().is_some());
        assert_eq!(
            EndOutcome::Ended(user),
            store
                .end_replica(user, true, false, "2026-12-20T10:00:01Z")
                .unwrap()
        );
        assert!(store.replica_marker().unwrap().is_none());
        drop(store);
        remove_database(&path);
    }

    #[test]
    fn given_captured_call_when_the_core_holds_no_copy_then_its_write_fails_and_nothing_is_written()
    {
        // The copy was ended between the call's capture and its write.
        let path = temp_database();
        let store = NativeStore::initialize(path.clone()).unwrap();
        let user = Uuid::new_v4();
        store
            .with_connection(|connection| {
                connection.execute(
                    "INSERT INTO native_user_profile(
                         public_id, display_name, display_currency, created_at, updated_at)
                     VALUES (?1, 'Owner', 'BRL', 't', 't')",
                    [user.to_string()],
                )
            })
            .unwrap();
        let call = capture::begin(capture::CapturedRequest {
            method: "POST",
            route: "/api/tags".to_owned(),
            query: Value::Object(Map::new()),
            body: Some(serde_json::json!({"name": "Groceries"})),
            upload: None,
            target: None,
        });

        let written = store.write(user, "2026-12-20T10:00:00Z", |records| {
            records.insert(Role::Id, "tags", serde_json::json!({"name": "Groceries"}))
        });

        assert!(written.is_err());
        let counts = store
            .with_connection(|connection| {
                connection.query_row(
                    "SELECT (SELECT COUNT(*) FROM native_offline_record)
                          + (SELECT COUNT(*) FROM native_replica_outbox)",
                    [],
                    |row| row.get::<_, i64>(0),
                )
            })
            .unwrap();
        assert_eq!(0, counts);
        drop(call);
        drop(store);
        remove_database(&path);
    }

    #[cfg(single_connection)]
    #[test]
    fn given_a_lent_connection_when_opened_again_then_it_is_a_nested_connection_error() {
        let path = temp_database();
        let store = NativeStore::initialize(path.clone()).unwrap();
        let user = Uuid::new_v4();

        let nested = store.read(user, |_| store.read(user, |_| Ok(())));

        let error = nested.expect_err("a nested open must not get a second connection");
        assert!(
            format!("{error:?}").contains("nested database connection"),
            "{error:?}"
        );
        drop(store);
        remove_database(&path);
    }

    #[cfg(single_connection)]
    #[test]
    fn given_single_connection_mode_when_the_store_is_used_twice_then_both_share_one_connection() {
        let path = temp_database();
        let store = NativeStore::initialize(path.clone()).unwrap();
        let user = Uuid::new_v4();

        // A temporary table lives only in the connection that created it.
        store
            .write(user, "2026-12-19T10:00:00Z", |records| {
                records
                    .transaction
                    .execute("CREATE TEMP TABLE connection_probe(x)", [])
                    .map_err(|_| StoreError)
            })
            .unwrap();
        let seen: i64 = store
            .read(user, |records| {
                records
                    .transaction
                    .query_row(
                        "SELECT count(*) FROM temp.sqlite_master WHERE name = 'connection_probe'",
                        [],
                        |row| row.get(0),
                    )
                    .map_err(|_| StoreError)
            })
            .unwrap();

        assert_eq!(1, seen);
        drop(store);
        remove_database(&path);
    }

    #[cfg(single_connection)]
    #[test]
    fn given_a_connection_lent_to_another_thread_when_opened_then_it_waits_for_its_return() {
        let path = temp_database();
        let store = NativeStore::initialize(path.clone()).unwrap();
        let user = Uuid::new_v4();
        let (lent, wait) = std::sync::mpsc::channel();

        std::thread::scope(|scope| {
            let holder = scope.spawn(|| {
                store.read(user, |_| {
                    lent.send(()).unwrap();
                    std::thread::sleep(std::time::Duration::from_millis(100));
                    Ok(())
                })
            });
            wait.recv().unwrap();
            assert!(store.read(user, |_| Ok(())).is_ok());
            assert!(holder.join().unwrap().is_ok());
        });
        drop(store);
        remove_database(&path);
    }
}
