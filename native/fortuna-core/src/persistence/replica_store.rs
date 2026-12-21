//! The local copy's marker, summary and outbox (`native_replica` and its outbox, conflict and
//! refresh tables, schema version 11), and the server's records applied to it.

use std::cell::Cell;
use std::collections::{BTreeMap, BTreeSet};
use std::str::FromStr;

use base64::Engine as _;
use base64::engine::general_purpose::STANDARD;
use chrono::NaiveDate;
use rusqlite::{Connection, OptionalExtension, TransactionBehavior, params};
use rust_decimal::Decimal;
use serde_json::{Map, Value, json};
use uuid::Uuid;

use super::{DATA_IMPORT, NativeStore, StoreError};
use crate::archive_format::{self, RESTORED_PARTS, canonical_uuid};
use crate::archive_import::{
    self, DeriveSource, NOT_REPLICATED, SYNCED_AMOUNT_DUE, SYNCED_PURCHASE_TOTAL,
};
use crate::capture::{CallCapture, WriteNotes};
use crate::operation::{DEFAULT_CURRENCY, currency_supported, decimal_number, value_decimal};
use crate::replica::{Change, FeedPage, Rate, Settlement};

mod conflicts;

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
///
/// Its assigned ids and touched records are read as the JSON they were written as: an entry
/// whose columns do not parse is a [`StoreError`], never an entry that names nothing.
pub(crate) fn entry_names_any(
    entry: &OutboxEntry,
    ids: &BTreeSet<Uuid>,
) -> Result<bool, StoreError> {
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
        .map_err(|_| StoreError)?;
    let touched =
        serde_json::from_str::<Vec<String>>(&entry.touched_json).map_err(|_| StoreError)?;
    Ok(ids.iter().any(|id| text.contains(&id.to_string()))
        || assigned
            .values()
            .chain(&touched)
            .chain(&entry.target_id)
            .filter_map(|id| parsed(id))
            .any(|id| ids.contains(&id)))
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

/// Records what the captured `call`'s write wrote (`notes`) as its outbox entry, made at
/// `timestamp`, in that write's transaction. A call writes in one transaction, its entry's
/// (the transaction PUT runs its statement plan in its update's): a second transaction of the
/// same call that touches records is refused by the entry's unique replay id, and rolls back.
/// Without the copy's marker (the copy ended since the call was captured) it is a
/// [`StoreError`], so the write rolls back too.
pub(crate) fn record_entry(
    connection: &Connection,
    call: &CallCapture,
    notes: &WriteNotes,
    timestamp: &str,
) -> Result<(), StoreError> {
    let assigned = serde_json::to_string(&notes.assigned).map_err(|_| StoreError)?;
    let touched = serde_json::to_string(&notes.touched).map_err(|_| StoreError)?;
    let request = &call.request;
    let text = |value: &Value| serde_json::to_string(value).map_err(|_| StoreError);
    let base_versions = match request.target {
        Some(target) => {
            let version = call.base.map_or(0, |(_, version)| version);
            json!({ target.to_string(): version })
        }
        None => json!({}),
    };
    // Only while the copy exists, read in this transaction: a write whose copy was ended after
    // its call was captured fails whole, rather than leaving an entry no copy owns.
    let written = connection
        .execute(
            "INSERT INTO native_replica_outbox(replay_id, method, route, query_json, body_json,
                 upload_json, assigned_ids_json, base_versions_json, target_id, touched_json,
                 made_at)
             SELECT ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11
             WHERE EXISTS(SELECT 1 FROM native_replica WHERE singleton = 1)",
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
    if written == 1 {
        Ok(())
    } else {
        Err(StoreError)
    }
}

/// The columns an outbox entry has, in both [`ENTRY_TABLES`], in the order [`entry_of`] reads.
const ENTRY_COLUMNS: &str = "sequence, replay_id, method, route, query_json, body_json, \
     upload_json, assigned_ids_json, base_versions_json, target_id, touched_json, made_at";

/// The entry a row selected with [`ENTRY_COLUMNS`] first holds.
fn entry_of(row: &rusqlite::Row<'_>) -> rusqlite::Result<OutboxEntry> {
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
}

/// The pending entries, oldest first, at most `limit` of them.
pub(crate) fn outbox_on(
    connection: &Connection,
    limit: Option<usize>,
) -> rusqlite::Result<Vec<OutboxEntry>> {
    let limit = limit.map_or(-1, |limit| i64::try_from(limit).unwrap_or(i64::MAX));
    let mut statement = connection.prepare(&format!(
        "SELECT {ENTRY_COLUMNS} FROM native_replica_outbox ORDER BY sequence LIMIT ?1"
    ))?;
    statement.query_map([limit], entry_of)?.collect()
}

/// What storing an attachment's file came to.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum ContentOutcome {
    Stored,
    NotFound,
    SizeMismatch,
}

/// What [`NativeStore::begin_replica`] did.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum ReplicaStart {
    /// The copy's user, marker and import job were written.
    Started { user_id: Uuid, job_id: Uuid },
    /// The core has a local account, records, or a copy (a start in progress included).
    NotEmpty,
}

/// What makes a core not empty for a start (see [`occupant_on`]), the first that applies.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Occupant {
    /// A copy's marker; not `ready` while the start's import is pending or running.
    Replica { ready: bool },
    /// A local account.
    LocalAccount,
    /// Neither, but exactly one profile, with or without records, and no row of
    /// [`WORK_TABLES`]: what `end` with `keep: true` leaves, which the local account created
    /// next adopts (`create_local_account`). The user's, never "nothing owns".
    KeptData,
    /// Neither, but a row of [`WORK_TABLES`], more than one profile, or records with no single
    /// profile to adopt them: no account here can open them.
    Leftovers,
}

/// A copy's own work rows: its outbox, conflicts, statements to recompute and ids to refresh.
/// Without a marker, nothing reads them.
const WORK_TABLES: [&str; 4] = [
    "native_replica_outbox",
    "native_replica_conflict",
    "native_replica_dirty_statement",
    "native_replica_refresh",
];

/// What the core holds that a start refuses it for, or `None` when a start is not refused as
/// `core-not-empty` (no marker, no local account, no profile, no record, no work row): the one
/// rule [`NativeStore::begin_replica`] and [`NativeStore::occupant`] share. One statement, so
/// its answer is one snapshot.
fn occupant_on(connection: &Connection) -> Result<Option<Occupant>, StoreError> {
    let work = WORK_TABLES
        .map(|table| format!("EXISTS(SELECT 1 FROM {table})"))
        .join(" OR ");
    let (marker, local_account, profiles, records, work): (Option<bool>, bool, i64, bool, bool) =
        connection
            .query_row(
                &format!(
                    "SELECT (SELECT ready FROM native_replica),
                            EXISTS(SELECT 1 FROM native_local_account),
                            (SELECT COUNT(*) FROM (SELECT 1 FROM native_user_profile LIMIT 2)),
                            EXISTS(SELECT 1 FROM native_offline_record),
                            {work}"
                ),
                [],
                |row| {
                    Ok((
                        row.get(0)?,
                        row.get(1)?,
                        row.get(2)?,
                        row.get(3)?,
                        row.get(4)?,
                    ))
                },
            )
            .map_err(|_| StoreError)?;
    Ok(match (marker, local_account, profiles, records, work) {
        (Some(ready), ..) => Some(Occupant::Replica { ready }),
        (None, true, ..) => Some(Occupant::LocalAccount),
        (None, false, 0, false, false) => None,
        (None, false, 1, _, false) => Some(Occupant::KeptData),
        _ => Some(Occupant::Leftovers),
    })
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

    /// What the core holds that a start refuses it for ([`occupant_on`]), or `None`.
    pub(crate) fn occupant(&self) -> Result<Option<Occupant>, StoreError> {
        occupant_on(&*self.open()?)
    }

    /// Starts a local copy, in one transaction, unless the core holds a copy already, a local
    /// account, a profile, a record, or a row of a copy's outbox, conflicts, statements to
    /// recompute or ids to refresh ([`occupant_on`]): a new profile, the copy's marker (not
    /// ready, no cursor) and the pending archive import (`{"mode": "replica"}`) that restores
    /// the copy.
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
        if occupant_on(&transaction)?.is_some() {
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

    /// The live attachments whose file this device has not downloaded, newest `created_at`
    /// first, at most `limit` of them.
    pub(crate) fn missing_attachments(&self, limit: usize) -> Result<Vec<Uuid>, StoreError> {
        let limit = i64::try_from(limit).unwrap_or(i64::MAX);
        self.with_connection(|connection| {
            let mut statement = connection.prepare(&format!(
                "SELECT public_id FROM native_offline_record WHERE {MISSING_ATTACHMENT_PREDICATE}
                 ORDER BY created_at DESC, public_id DESC LIMIT ?1"
            ))?;
            statement
                .query_map([limit], |row| row.get::<_, String>(0))?
                .collect::<rusqlite::Result<Vec<_>>>()
        })?
        .iter()
        .map(|id| Uuid::parse_str(id).map_err(|_| StoreError))
        .collect()
    }

    /// Stores `content` as the file of the live attachment `id` (a deleted one is not found),
    /// when it holds exactly the bytes the record's `sizeInBytes` states. The file is the device's copy of what the server holds, so
    /// it stamps nothing and adds no outbox or audit entry.
    pub(crate) fn store_attachment_content(
        &self,
        id: Uuid,
        content: &[u8],
    ) -> Result<ContentOutcome, StoreError> {
        self.with_connection(|connection| {
            let Some(size) = connection
                .query_row(
                    "SELECT json_extract(body_json, '$.sizeInBytes') FROM native_offline_record
                     WHERE resource = 'attachments' AND public_id = ?1 AND is_deleted = 0",
                    [id.to_string()],
                    |row| row.get::<_, Option<i64>>(0),
                )
                .optional()?
            else {
                return Ok(ContentOutcome::NotFound);
            };
            if size != i64::try_from(content.len()).ok() {
                return Ok(ContentOutcome::SizeMismatch);
            }
            connection.execute(
                "UPDATE native_offline_record
                 SET body_json = json_set(body_json, '$.content', ?2)
                 WHERE resource = 'attachments' AND public_id = ?1 AND is_deleted = 0",
                params![id.to_string(), STANDARD.encode(content)],
            )?;
            Ok(ContentOutcome::Stored)
        })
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
            // AUTOINCREMENT keeps the highest sequence ever assigned, however many entries left.
            let outbox_tail = connection
                .query_row(
                    "SELECT seq FROM sqlite_sequence WHERE name = 'native_replica_outbox'",
                    [],
                    |row| row.get::<_, i64>(0),
                )
                .optional()?
                .unwrap_or(0);
            Ok(Some(json!({
                "serverAddress": address,
                "subject": subject,
                "cursor": cursor,
                "pending": pending,
                "conflicts": conflicts,
                "missingAttachments": missing,
                "toRefresh": to_refresh,
                "outboxTail": outbox_tail,
            })))
        })
    }
}

/// What applying the server's records to the copy did.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum ApplyOutcome {
    /// Every change was applied.
    Applied,
    /// A write waits for the server (any, for a feed page; one naming a record, for records):
    /// nothing was applied.
    OutboxNotEmpty,
    /// A change or rate was refused, for the reason given: nothing was applied.
    Refused(String),
}

/// Why applying stopped: a refusal (answered, nothing applied) or a storage failure.
enum Stop {
    Refused(String),
    Store,
}

impl From<StoreError> for Stop {
    fn from(_: StoreError) -> Self {
        Self::Store
    }
}

impl From<rusqlite::Error> for Stop {
    fn from(_: rusqlite::Error) -> Self {
        Self::Store
    }
}

/// The outcome of applying in `transaction`, committed only when everything was applied.
fn settled(
    transaction: rusqlite::Transaction<'_>,
    applied: Result<ApplyOutcome, Stop>,
) -> Result<ApplyOutcome, StoreError> {
    match applied {
        Ok(ApplyOutcome::Applied) => {
            transaction.commit().map_err(|_| StoreError)?;
            Ok(ApplyOutcome::Applied)
        }
        Ok(outcome) => Ok(outcome),
        Err(Stop::Refused(reason)) => Ok(ApplyOutcome::Refused(reason)),
        Err(Stop::Store) => Err(StoreError),
    }
}

const UPSERT: &str = "upsert";
const PURGE: &str = "purge";
const TRANSACTIONS: &str = "transactions";
const TRANSFERS: &str = "transfers";
const STATEMENTS: &str = "statements";
const ATTACHMENTS: &str = "attachments";
const EXCHANGE_RATES: &str = "exchange-rates";
const MOVEMENTS: &str = "investment-movements";
const INVESTMENTS: &str = "investments";
const LEG_SIDES: [&str; 2] = ["outboundTransactionId", "inboundTransactionId"];

/// What applying records changed that other records derive from.
#[derive(Default)]
struct Applied {
    /// The ids applied, upserted or purged.
    ids: BTreeSet<String>,
    /// Transactions upserted or purged: each is re-marked as a leg, and the transfers naming it
    /// take its figures again.
    transactions: BTreeSet<String>,
    /// Transfers upserted, whose figures are derived from their legs.
    transfers: BTreeSet<String>,
    /// The legs a transfer upserted or purged names, before and after: re-marked.
    legs: BTreeSet<String>,
    /// Statements upserted or purged, and those a transaction upserted or purged named before
    /// and after: their offsets are recomputed.
    statements: BTreeSet<String>,
    /// The transactions a statement upserted or purged was settled by, before and after: the
    /// transfers they are legs of take their statement again.
    settlements: BTreeSet<String>,
    /// Investment movements upserted or purged: the transfers they fund take their figures again.
    movements: BTreeSet<String>,
    /// Investments upserted or purged: the transfers funding their movements take their currency
    /// again.
    investments: BTreeSet<String>,
}

impl Applied {
    /// Notes the record `id` of `resource`, as it was `before` and is `after` (`None` when
    /// absent).
    fn note(&mut self, resource: &str, id: &str, before: Option<&Value>, after: Option<&Value>) {
        self.ids.insert(id.to_owned());
        let named = |field: &str| {
            [before, after]
                .into_iter()
                .flatten()
                .filter_map(|body| body[field].as_str().map(str::to_owned))
                .collect::<Vec<_>>()
        };
        match resource {
            TRANSACTIONS => {
                self.transactions.insert(id.to_owned());
                self.statements.extend(named("statementId"));
            }
            TRANSFERS => {
                if after.is_some() {
                    self.transfers.insert(id.to_owned());
                }
                for side in LEG_SIDES {
                    self.legs.extend(named(side));
                }
            }
            STATEMENTS => {
                self.statements.insert(id.to_owned());
                self.settlements.extend(named("settlementTransactionId"));
            }
            MOVEMENTS => {
                self.movements.insert(id.to_owned());
            }
            INVESTMENTS => {
                self.investments.insert(id.to_owned());
            }
            _ => {}
        }
    }
}

/// The owner of the ready copy.
fn ready_owner(connection: &Connection) -> rusqlite::Result<Option<String>> {
    connection
        .query_row(
            "SELECT user_id FROM native_replica WHERE singleton = 1 AND ready = 1",
            [],
            |row| row.get(0),
        )
        .optional()
}

/// Whether a local copy holds records of the archive's `part`: the contract's resources, the
/// imports excepted.
fn synced(part: &str) -> bool {
    RESTORED_PARTS.contains(&part) && !NOT_REPLICATED.contains(&part)
}

/// Applies `changes` in order, verbatim. `nameless_purge` accepts a purge without a resource
/// (`GET /api/sync/records` names no resource for an id the account doesn't have).
fn apply_rows(
    connection: &Connection,
    user: &str,
    changes: &[Change],
    nameless_purge: bool,
) -> Result<Applied, Stop> {
    let mut applied = Applied::default();
    for change in changes {
        apply_change(connection, user, change, nameless_purge, &mut applied)?;
    }
    Ok(applied)
}

fn apply_change(
    connection: &Connection,
    user: &str,
    change: &Change,
    nameless_purge: bool,
    applied: &mut Applied,
) -> Result<(), Stop> {
    let refused = |reason: &str| Stop::Refused(format!("Change {}: {reason}", change.sequence));
    let kind = change.kind.as_str();
    if kind != UPSERT && kind != PURGE {
        return Err(refused("its kind is neither upsert nor purge."));
    }
    let part = match change.resource.as_deref() {
        None if kind == PURGE && nameless_purge => None,
        None => return Err(refused("it names no resource.")),
        Some(part) if synced(part) => Some(part),
        Some(part) => return Err(refused(&format!("{part} is not a synced resource."))),
    };
    let id = canonical_uuid(&change.id).ok_or_else(|| refused("its id is not a GUID."))?;
    if kind == PURGE {
        return purge_row(connection, user, part, &id, applied);
    }
    let (Some(part), Some(record)) = (part, change.record.as_ref()) else {
        return Err(refused("an upsert carries its record."));
    };
    if part == "profile" {
        let profile = profile_of(record).map_err(|reason| refused(&reason))?;
        apply_profile(connection, user, profile)?;
        applied.ids.insert(id);
        return Ok(());
    }
    let mapped = archive_format::from_archive_record_at(part, record, None)
        .map_err(|error| refused(&format!("{error}.")))?;
    if mapped.1["id"].as_str() != Some(id.as_str()) {
        return Err(refused("its record's publicId is not its id."));
    }
    upsert_row(connection, user, mapped, record, change.version, applied)
}

/// A record mapped from the archive's format: the core's resource, body and kept-aside fields.
type Mapped = (String, Value, Option<Value>);

/// The feed's profile record, `{displayName, displayCurrency}` (contract section 1): its
/// currency, and its name unless null or blank; or why it is refused.
fn profile_of(record: &Value) -> Result<(Option<&str>, &str), String> {
    let object = record
        .as_object()
        .ok_or("profile: the record is not an object.")?;
    if let Some(unknown) = object
        .keys()
        .find(|name| !matches!(name.as_str(), "displayName" | "displayCurrency"))
    {
        return Err(format!("profile: {unknown} is not a field of the record."));
    }
    let currency = object
        .get("displayCurrency")
        .and_then(Value::as_str)
        .filter(|code| currency_supported(code))
        .ok_or("profile: displayCurrency is not a currency this core knows.")?;
    let name = match object.get("displayName") {
        None | Some(Value::Null) => None,
        Some(Value::String(name)) => Some(name.as_str()).filter(|name| !name.trim().is_empty()),
        Some(_) => return Err("profile: displayName is not a string.".to_owned()),
    };
    Ok((name, currency))
}

/// Stores the feed's `profile` (see [`profile_of`]) as the copy owner's, its time untouched.
fn apply_profile(
    connection: &Connection,
    user: &str,
    (name, currency): (Option<&str>, &str),
) -> Result<(), Stop> {
    connection.execute(
        "UPDATE native_user_profile
         SET display_currency = ?1, display_name = COALESCE(?2, display_name)
         WHERE public_id = ?3",
        params![currency, name, user],
    )?;
    Ok(())
}

/// Removes the owner's record `id` of `part`, or of any resource when `part` is `None`. The
/// profile is the copy's owner, never removed.
fn purge_row(
    connection: &Connection,
    user: &str,
    part: Option<&str>,
    id: &str,
    applied: &mut Applied,
) -> Result<(), Stop> {
    let resource = match part {
        Some("profile") => {
            applied.ids.insert(id.to_owned());
            return Ok(());
        }
        Some(part) => Some(archive_format::resource_of(part).ok_or(Stop::Store)?),
        None => None,
    };
    let stored = {
        let mut statement = connection.prepare(
            "SELECT resource, body_json FROM native_offline_record
             WHERE user_id = ?1 AND public_id = ?2 AND (?3 IS NULL OR resource = ?3)",
        )?;
        statement
            .query_map(params![user, id, resource], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?
    };
    for (resource, body) in stored {
        let before: Value = serde_json::from_str(&body).map_err(|_| Stop::Store)?;
        connection.execute(
            "DELETE FROM native_offline_record
             WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
            params![user, resource, id],
        )?;
        applied.note(&resource, id, Some(&before), None);
    }
    applied.ids.insert(id.to_owned());
    Ok(())
}

/// Stores the server's `record`, `mapped` into the core's resource, body and kept-aside fields,
/// at `version`: the owner's row is deleted and inserted again in its place, as an `UPDATE` of
/// `is_deleted` would let the lifecycle trigger drop the record's kept deletion cascade. An
/// attachment keeps the file the copy downloaded while its size is the same; a statement keeps
/// the server's totals aside.
fn upsert_row(
    connection: &Connection,
    user: &str,
    (resource, mut body, mut extra): Mapped,
    record: &Value,
    version: i64,
    applied: &mut Applied,
) -> Result<(), Stop> {
    let resource = resource.as_str();
    let id = body["id"].as_str().ok_or(Stop::Store)?.to_owned();
    let previous = connection
        .query_row(
            "SELECT rowid, body_json FROM native_offline_record
             WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
            params![user, resource, id],
            |row| Ok((row.get::<_, i64>(0)?, row.get::<_, String>(1)?)),
        )
        .optional()?
        .map(|(rowid, body)| serde_json::from_str::<Value>(&body).map(|body| (rowid, body)))
        .transpose()
        .map_err(|_| Stop::Store)?;
    if let (ATTACHMENTS, Some((_, before)), Some(object)) =
        (resource, &previous, body.as_object_mut())
        && before["sizeInBytes"] == object["sizeInBytes"]
        && let Some(content) = before.get("content").filter(|content| content.is_string())
    {
        object.insert("content".to_owned(), content.clone());
    }
    if resource == STATEMENTS {
        let figure = |name: &str| value_decimal(&record[name]).unwrap_or(Decimal::ZERO);
        let kept = extra.get_or_insert_with(|| Value::Object(Map::new()));
        if let Some(kept) = kept.as_object_mut() {
            for (name, archived) in [
                (SYNCED_PURCHASE_TOTAL, "purchaseTotal"),
                (SYNCED_AMOUNT_DUE, "amountDue"),
            ] {
                kept.insert(
                    name.to_owned(),
                    Value::Number(decimal_number(figure(archived))),
                );
            }
        }
    }
    let text = |name: &str| body[name].as_str().map(str::to_owned).ok_or(Stop::Store);
    let (created_at, updated_at) = (text("createdAt")?, text("updatedAt")?);
    connection.execute(
        "DELETE FROM native_offline_record
         WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
        params![user, resource, id],
    )?;
    connection.execute(
        "INSERT INTO native_offline_record(
             rowid, public_id, user_id, resource, body_json, is_deleted, created_at, updated_at,
             archive_extra_json, sync_version)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
        params![
            previous.as_ref().map(|(rowid, _)| *rowid),
            id,
            user,
            resource,
            serde_json::to_string(&body).map_err(|_| Stop::Store)?,
            body["isDeleted"].as_bool().unwrap_or(false),
            created_at,
            updated_at,
            extra.as_ref().map(Value::to_string),
            version,
        ],
    )?;
    applied.note(
        resource,
        &id,
        previous.as_ref().map(|(_, before)| before),
        Some(&body),
    );
    Ok(())
}

/// Upserts the server's `rate` (the `position`th of its page) into the owner's exchange rates,
/// by pair, date and source, as `record_manual_rate` stores one: a new rate is created at
/// `timestamp`, a known one keeps its identity and times.
fn upsert_rate(
    connection: &Connection,
    user: &str,
    position: usize,
    rate: &Rate,
    timestamp: &str,
) -> Result<(), Stop> {
    let refused = |reason: &str| Stop::Refused(format!("Rate {position}: {reason}"));
    let source = match rate.source.as_str() {
        "published" => 1,
        "manual" => 2,
        _ => return Err(refused("its source is neither published nor manual.")),
    };
    if !currency_supported(&rate.base_currency)
        || !currency_supported(&rate.quote_currency)
        || rate.base_currency == rate.quote_currency
    {
        return Err(refused("its currencies are invalid or unsupported."));
    }
    if rate.rate_date.len() != 10 || NaiveDate::parse_from_str(&rate.rate_date, "%Y-%m-%d").is_err()
    {
        return Err(refused("its rateDate is not a date."));
    }
    let value = Decimal::from_str(rate.rate.trim())
        .ok()
        .filter(|value| *value > Decimal::ZERO)
        .ok_or_else(|| refused("its rate is not a positive decimal."))?;
    let key = json!({
        "baseCurrencyCode": rate.base_currency,
        "quoteCurrencyCode": rate.quote_currency,
        "rate": decimal_number(value),
        "rateDate": rate.rate_date,
        "source": source,
    });
    let known = connection
        .query_row(
            "SELECT public_id, body_json FROM native_offline_record
             WHERE user_id = ?1 AND resource = ?2
               AND json_extract(body_json, '$.baseCurrencyCode') = ?3
               AND json_extract(body_json, '$.quoteCurrencyCode') = ?4
               AND json_extract(body_json, '$.rateDate') = ?5
               AND json_extract(body_json, '$.source') = ?6
             ORDER BY rowid LIMIT 1",
            params![
                user,
                EXCHANGE_RATES,
                rate.base_currency,
                rate.quote_currency,
                rate.rate_date,
                source
            ],
            |row| Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?)),
        )
        .optional()?;
    match known {
        Some((id, body)) => {
            let mut body: Value = serde_json::from_str(&body).map_err(|_| Stop::Store)?;
            let object = body.as_object_mut().ok_or(Stop::Store)?;
            object.insert("rate".to_owned(), key["rate"].clone());
            connection.execute(
                "UPDATE native_offline_record SET body_json = ?1
                 WHERE user_id = ?2 AND resource = ?3 AND public_id = ?4",
                params![body.to_string(), user, EXCHANGE_RATES, id],
            )?;
        }
        None => {
            let id = Uuid::new_v4().to_string();
            let mut body = key;
            let object = body.as_object_mut().ok_or(Stop::Store)?;
            object.insert("id".to_owned(), Value::String(id.clone()));
            object.insert("createdAt".to_owned(), Value::from(timestamp));
            object.insert("updatedAt".to_owned(), Value::from(timestamp));
            object.insert("isDeleted".to_owned(), Value::Bool(false));
            connection.execute(
                "INSERT INTO native_offline_record(
                     public_id, user_id, resource, body_json, is_deleted, created_at, updated_at)
                 VALUES (?1, ?2, ?3, ?4, 0, ?5, ?5)",
                params![id, user, EXCHANGE_RATES, body.to_string(), timestamp],
            )?;
        }
    }
    Ok(())
}

/// The owner's stored records, read for a derivation inside the applying transaction. A read
/// that fails is remembered, so the derivation it fed is not written: see [`Self::finish`].
struct StoredSource<'a> {
    connection: &'a Connection,
    user: &'a str,
    failed: Cell<bool>,
}

impl<'a> StoredSource<'a> {
    fn new(connection: &'a Connection, user: &'a str) -> Self {
        Self {
            connection,
            user,
            failed: Cell::new(false),
        }
    }

    fn read<T>(&self, read: rusqlite::Result<Option<T>>) -> Option<T> {
        read.unwrap_or_else(|_| {
            self.failed.set(true);
            None
        })
    }

    /// The id of the owner's first record of `resource` whose body's `field` is `value`.
    fn named_by(&self, resource: &str, fields: &[&str], value: &str) -> Option<Value> {
        let condition = fields
            .iter()
            .map(|field| format!("json_extract(body_json, '$.{field}') = ?3"))
            .collect::<Vec<_>>()
            .join(" OR ");
        self.read(
            self.connection
                .query_row(
                    &format!(
                        "SELECT public_id FROM native_offline_record
                         WHERE user_id = ?1 AND resource = ?2 AND ({condition})
                         ORDER BY rowid LIMIT 1"
                    ),
                    params![self.user, resource, value],
                    |row| row.get::<_, String>(0),
                )
                .optional(),
        )
        .map(Value::String)
    }

    fn finish(self) -> Result<(), StoreError> {
        if self.failed.get() {
            Err(StoreError)
        } else {
            Ok(())
        }
    }
}

impl DeriveSource for StoredSource<'_> {
    fn record(&self, resource: &str, id: &str) -> Option<Value> {
        self.read(
            stored_body(self.connection, self.user, resource, id)
                .map(|stored| stored.and_then(|body| serde_json::from_str(&body).ok())),
        )
    }

    fn transfer_of_leg(&self, transaction: &str) -> Option<Value> {
        self.named_by(TRANSFERS, &LEG_SIDES, transaction)
    }

    fn statement_settled_by(&self, transaction: &str) -> Option<Value> {
        self.named_by(STATEMENTS, &["settlementTransactionId"], transaction)
    }
}

fn stored_body(
    connection: &Connection,
    user: &str,
    resource: &str,
    id: &str,
) -> rusqlite::Result<Option<String>> {
    connection
        .query_row(
            "SELECT body_json FROM native_offline_record
             WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
            params![user, resource, id],
            |row| row.get(0),
        )
        .optional()
}

/// A stored record's body and kept-aside fields.
type Stored = (Map<String, Value>, Option<Value>);

/// The owner's record `id` of `resource` as stored: its body and kept-aside fields.
fn stored(
    connection: &Connection,
    user: &str,
    resource: &str,
    id: &str,
) -> Result<Option<Stored>, StoreError> {
    connection
        .query_row(
            "SELECT body_json, archive_extra_json FROM native_offline_record
             WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
            params![user, resource, id],
            |row| Ok((row.get::<_, String>(0)?, row.get::<_, Option<String>>(1)?)),
        )
        .optional()
        .map_err(|_| StoreError)?
        .map(|(body, extra)| {
            let body = serde_json::from_str::<Map<String, Value>>(&body).map_err(|_| StoreError)?;
            let extra = extra
                .map(|extra| serde_json::from_str::<Value>(&extra))
                .transpose()
                .map_err(|_| StoreError)?;
            Ok((body, extra))
        })
        .transpose()
}

/// Rewrites the body of the owner's record `id` of `resource`, nothing else: its times, its
/// deleted state and its kept-aside fields stay.
fn store_body(
    connection: &Connection,
    user: &str,
    resource: &str,
    id: &str,
    body: &Map<String, Value>,
) -> Result<(), StoreError> {
    let json = serde_json::to_string(body).map_err(|_| StoreError)?;
    connection
        .execute(
            "UPDATE native_offline_record SET body_json = ?1
             WHERE user_id = ?2 AND resource = ?3 AND public_id = ?4",
            params![json, user, resource, id],
        )
        .map_err(|_| StoreError)?;
    Ok(())
}

/// The owner's transfers that `condition` (SQL over a transfer's row, `?2` the value) holds for,
/// for each of `values`.
fn transfers_where<'a>(
    connection: &Connection,
    user: &str,
    condition: &str,
    values: impl IntoIterator<Item = &'a String>,
) -> Result<BTreeSet<String>, StoreError> {
    let mut statement = connection
        .prepare(&format!(
            "SELECT public_id FROM native_offline_record
             WHERE user_id = ?1 AND resource = '{TRANSFERS}' AND ({condition})"
        ))
        .map_err(|_| StoreError)?;
    let mut transfers = BTreeSet::new();
    for value in values {
        let naming = statement
            .query_map(params![user, value], |row| row.get::<_, String>(0))
            .and_then(Iterator::collect::<rusqlite::Result<Vec<_>>>)
            .map_err(|_| StoreError)?;
        transfers.extend(naming);
    }
    Ok(transfers)
}

/// What the archive import derives, derived again from the stored records for what `applied`
/// changed: the figures of the transfers it upserted, or whose legs, funding movement (or its
/// investment) or settled statement it changed, then the leg markers of the transactions it
/// upserted and of the legs its transfers name. A feed is ordered by sequence, not by
/// dependency, and one server write can span two pages: a transfer may come before or after
/// what it derives from.
fn derive_applied(
    connection: &Connection,
    user: &str,
    applied: &Applied,
) -> Result<(), StoreError> {
    let source = StoredSource::new(connection, user);
    let mut transfers = applied.transfers.clone();
    transfers.extend(transfers_where(
        connection,
        user,
        "json_extract(body_json, '$.outboundTransactionId') = ?2
         OR json_extract(body_json, '$.inboundTransactionId') = ?2",
        applied.transactions.union(&applied.settlements),
    )?);
    transfers.extend(transfers_where(
        connection,
        user,
        "json_extract(archive_extra_json, '$.inboundInvestmentMovementId') = ?2",
        &applied.movements,
    )?);
    transfers.extend(transfers_where(
        connection,
        user,
        &format!(
            "json_extract(archive_extra_json, '$.inboundInvestmentMovementId') IN (
                 SELECT public_id FROM native_offline_record
                 WHERE user_id = ?1 AND resource = '{MOVEMENTS}'
                   AND json_extract(body_json, '$.investmentId') = ?2)"
        ),
        &applied.investments,
    )?);
    for id in &transfers {
        if let Some((mut body, extra)) = stored(connection, user, TRANSFERS, id)? {
            archive_import::derive_transfer(&mut body, extra.as_ref(), &source);
            store_body(connection, user, TRANSFERS, id, &body)?;
        }
    }
    for id in applied.transactions.union(&applied.legs) {
        if let Some((mut body, _)) = stored(connection, user, TRANSACTIONS, id)? {
            archive_import::derive_leg(&mut body, &source);
            store_body(connection, user, TRANSACTIONS, id, &body)?;
        }
    }
    source.finish()
}

/// Sets the offsets of each of `statements` still stored with the server's totals (its
/// `syncedPurchaseTotal` and `syncedAmountDue`), so the statement serves those totals over the
/// charges the copy holds now: the offsets are its kept-aside fields, its body and `updatedAt`
/// stay. A statement this device created has no server totals and is left alone.
fn recompute_statements<'a>(
    connection: &Connection,
    user: &str,
    statements: impl IntoIterator<Item = &'a String>,
) -> Result<(), StoreError> {
    for id in statements {
        let Some((body, Some(Value::Object(mut extra)))) =
            stored(connection, user, STATEMENTS, id)?
        else {
            continue;
        };
        let (Some(purchases), Some(due)) = (
            extra.get(SYNCED_PURCHASE_TOTAL).cloned(),
            extra.get(SYNCED_AMOUNT_DUE).cloned(),
        ) else {
            continue;
        };
        let mut figures = body;
        figures.insert("purchaseTotal".to_owned(), purchases);
        figures.insert("amountDue".to_owned(), due);
        let charges = {
            let mut statement = connection
                .prepare(
                    "SELECT body_json FROM native_offline_record
                     WHERE user_id = ?1 AND resource = ?2 AND is_deleted = 0
                       AND json_extract(body_json, '$.statementId') = ?3",
                )
                .map_err(|_| StoreError)?;
            statement
                .query_map(params![user, TRANSACTIONS, id], |row| {
                    row.get::<_, String>(0)
                })
                .and_then(Iterator::collect::<rusqlite::Result<Vec<_>>>)
                .map_err(|_| StoreError)?
                .iter()
                .map(|body| serde_json::from_str::<Value>(body).map_err(|_| StoreError))
                .collect::<Result<Vec<_>, _>>()?
        };
        for (name, offset) in archive_import::statement_offsets(&Value::Object(figures), &charges) {
            if offset.is_zero() {
                extra.remove(name);
            } else {
                extra.insert(name.to_owned(), Value::Number(decimal_number(offset)));
            }
        }
        connection
            .execute(
                "UPDATE native_offline_record SET archive_extra_json = ?1
                 WHERE user_id = ?2 AND resource = ?3 AND public_id = ?4",
                params![Value::Object(extra).to_string(), user, STATEMENTS, id],
            )
            .map_err(|_| StoreError)?;
    }
    Ok(())
}

/// Applies `records`, read from the server by id, verbatim in `connection`'s transaction, for
/// the copy of `user`: each record is stored at its own version (a purge without a resource
/// removes that id in whatever resource), what derives from them is derived again, the
/// statements they touched are recomputed at once, and their ids leave the ids to refresh. The
/// outbox is not consulted: `records` and a settlement check it, each its own way. Answers
/// [`ApplyOutcome::Applied`] or [`ApplyOutcome::Refused`], after which the caller must not commit.
pub(crate) fn apply_records_on(
    connection: &Connection,
    user: &str,
    records: &[Change],
) -> Result<ApplyOutcome, StoreError> {
    let applied = match apply_rows(connection, user, records, true) {
        Ok(applied) => applied,
        Err(Stop::Refused(reason)) => return Ok(ApplyOutcome::Refused(reason)),
        Err(Stop::Store) => return Err(StoreError),
    };
    derive_applied(connection, user, &applied)?;
    recompute_statements(connection, user, &applied.statements)?;
    for id in &applied.ids {
        connection
            .execute(
                "DELETE FROM native_replica_refresh WHERE record_id = ?1",
                [id],
            )
            .map_err(|_| StoreError)?;
    }
    Ok(ApplyOutcome::Applied)
}

impl NativeStore {
    /// Applies a page of the server's feed to the ready copy, in one transaction, all or
    /// nothing: refused while any write waits for the server. Each change is stored verbatim at
    /// its version and the rates are upserted; what derives from the changed records is derived
    /// again; the statements they touched wait in `native_replica_dirty_statement` until the
    /// catch-up's last page (`hasMore: false`) recomputes them; and the page's cursor is stored.
    pub(crate) fn apply_changes(&self, page: &FeedPage) -> Result<ApplyOutcome, StoreError> {
        let timestamp = crate::wire_timestamp(chrono::Utc::now());
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let applied = (|| {
            let user = ready_owner(&transaction)?.ok_or(Stop::Store)?;
            if count(&transaction, "SELECT COUNT(*) FROM native_replica_outbox")? > 0 {
                return Ok(ApplyOutcome::OutboxNotEmpty);
            }
            let applied = apply_rows(&transaction, &user, &page.changes, false)?;
            for (index, rate) in page.rates.iter().enumerate() {
                upsert_rate(&transaction, &user, index + 1, rate, &timestamp)?;
            }
            derive_applied(&transaction, &user, &applied)?;
            for statement in &applied.statements {
                transaction.execute(
                    "INSERT OR IGNORE INTO native_replica_dirty_statement(statement_id)
                     VALUES (?1)",
                    [statement],
                )?;
            }
            transaction.execute(
                "UPDATE native_replica SET cursor = ?1 WHERE singleton = 1",
                [&page.cursor],
            )?;
            if !page.has_more {
                let dirty = {
                    let mut statement = transaction
                        .prepare("SELECT statement_id FROM native_replica_dirty_statement")?;
                    statement
                        .query_map([], |row| row.get::<_, String>(0))?
                        .collect::<rusqlite::Result<Vec<_>>>()?
                };
                recompute_statements(&transaction, &user, &dirty)?;
                transaction.execute("DELETE FROM native_replica_dirty_statement", [])?;
            }
            Ok(ApplyOutcome::Applied)
        })();
        settled(transaction, applied)
    }

    /// Applies records the app read from the server by id to the ready copy, in one transaction,
    /// all or nothing: refused when a waiting write names one of their ids, its own edit not
    /// sent yet. See [`apply_records_on`]; the cursor is untouched.
    pub(crate) fn apply_records(&self, records: &[Change]) -> Result<ApplyOutcome, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let applied = (|| {
            let user = ready_owner(&transaction)?.ok_or(Stop::Store)?;
            let ids: BTreeSet<Uuid> = records
                .iter()
                .filter_map(|record| Uuid::parse_str(&record.id).ok())
                .collect();
            for entry in outbox_on(&transaction, None)? {
                if entry_names_any(&entry, &ids)? {
                    return Ok(ApplyOutcome::OutboxNotEmpty);
                }
            }
            Ok(apply_records_on(&transaction, &user, records)?)
        })();
        settled(transaction, applied)
    }
}

/// What [`NativeStore::settle_entry`] did.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum SettleOutcome {
    /// The entry was settled and removed.
    Settled,
    /// No pending entry has that sequence: nothing changed.
    NotFound,
    /// A record of the settlement was refused, for the reason given: nothing changed.
    Refused(String),
}

/// The tables whose rows are outbox entries: the pending ones and the conflicts.
const ENTRY_TABLES: [&str; 2] = ["native_replica_outbox", "native_replica_conflict"];

/// Replaces with `to` every string of `value` that is the id `from` (any case), at any depth:
/// array items and object values, never object keys. Answers whether anything changed.
fn rewrite_id(value: &mut Value, from: &str, to: &str) -> bool {
    match value {
        Value::String(text) if text.eq_ignore_ascii_case(from) => {
            to.clone_into(text);
            true
        }
        Value::Array(items) => items
            .iter_mut()
            .fold(false, |changed, item| rewrite_id(item, from, to) | changed),
        Value::Object(fields) => fields
            .values_mut()
            .fold(false, |changed, item| rewrite_id(item, from, to) | changed),
        _ => false,
    }
}

/// Whether `text` holds the lowercase id `id` in any case.
fn holds_id(text: &str, id: &str) -> bool {
    text.to_ascii_lowercase().contains(id)
}

/// `text` with every occurrence of the lowercase id `from`, in any case, replaced by `to`.
fn replace_id(text: &str, from: &str, to: &str) -> String {
    // ASCII lowercasing keeps every byte where it was, so the offsets found hold in `text`.
    let lowered = text.to_ascii_lowercase();
    let mut replaced = String::with_capacity(text.len());
    let mut copied = 0;
    for (start, _) in lowered.match_indices(from) {
        replaced.push_str(&text[copied..start]);
        replaced.push_str(to);
        copied = start + from.len();
    }
    replaced.push_str(&text[copied..]);
    replaced
}

/// The JSON `text` with the id `from` rewritten to `to` by [`rewrite_id`], or `text` itself
/// when it does not hold it.
fn rewritten_json(text: String, from: &str, to: &str) -> Result<String, StoreError> {
    if !holds_id(&text, from) {
        return Ok(text);
    }
    let mut value: Value = serde_json::from_str(&text).map_err(|_| StoreError)?;
    Ok(if rewrite_id(&mut value, from, to) {
        value.to_string()
    } else {
        text
    })
}

/// The base versions `text` (`{id: version}`) with the key `from` renamed `to`. A base version
/// the entry already holds for `to` is kept.
fn rekeyed_base_versions(text: String, from: &str, to: &str) -> Result<String, StoreError> {
    let mut base: Map<String, Value> = serde_json::from_str(&text).map_err(|_| StoreError)?;
    let Some(key) = base
        .keys()
        .find(|key| key.eq_ignore_ascii_case(from))
        .cloned()
    else {
        return Ok(text);
    };
    let version = base.remove(&key).unwrap_or(Value::Null);
    base.entry(to.to_owned()).or_insert(version);
    Ok(Value::Object(base).to_string())
}

/// Rewrites the id `from` to `to` in every string of the owner's records, their bodies and
/// kept-aside fields, at any depth. Only those columns change: a record's times and deleted
/// state stay.
fn rewrite_records(
    connection: &Connection,
    user: &str,
    from: &str,
    to: &str,
) -> Result<(), StoreError> {
    let holding = {
        let mut statement = connection
            .prepare(
                "SELECT resource, public_id, body_json, archive_extra_json
                 FROM native_offline_record
                 WHERE user_id = ?1 AND (instr(lower(body_json), ?2) > 0
                       OR instr(lower(COALESCE(archive_extra_json, '')), ?2) > 0)",
            )
            .map_err(|_| StoreError)?;
        statement
            .query_map(params![user, from], |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, String>(2)?,
                    row.get::<_, Option<String>>(3)?,
                ))
            })
            .and_then(Iterator::collect::<rusqlite::Result<Vec<_>>>)
            .map_err(|_| StoreError)?
    };
    for (resource, id, body, extra) in holding {
        let body = rewritten_json(body, from, to)?;
        let extra = extra
            .map(|extra| rewritten_json(extra, from, to))
            .transpose()?;
        connection
            .execute(
                "UPDATE native_offline_record SET body_json = ?1, archive_extra_json = ?2
                 WHERE user_id = ?3 AND resource = ?4 AND public_id = ?5",
                params![body, extra, user, resource, id],
            )
            .map_err(|_| StoreError)?;
    }
    Ok(())
}

/// A stored entry's columns that may name a record.
struct EntryIds {
    route: String,
    query: String,
    body: Option<String>,
    upload: Option<String>,
    assigned: String,
    base_versions: String,
    target: Option<String>,
    touched: String,
}

impl EntryIds {
    /// Whether a column holds the lowercase id `id`, in any case.
    fn hold(&self, id: &str) -> bool {
        [
            Some(&self.route),
            Some(&self.query),
            self.body.as_ref(),
            self.upload.as_ref(),
            Some(&self.assigned),
            Some(&self.base_versions),
            self.target.as_ref(),
            Some(&self.touched),
        ]
        .into_iter()
        .flatten()
        .any(|text| holds_id(text, id))
    }

    /// The columns with the id `from` rewritten to `to`: a substring of the route, a value of
    /// the query, body, upload, assigned ids and touched records, a key of the base versions, and
    /// the target.
    fn rewritten(self, from: &str, to: &str) -> Result<Self, StoreError> {
        let json = |text: String| rewritten_json(text, from, to);
        Ok(Self {
            route: replace_id(&self.route, from, to),
            query: json(self.query)?,
            body: self.body.map(json).transpose()?,
            upload: self.upload.map(json).transpose()?,
            assigned: json(self.assigned)?,
            base_versions: rekeyed_base_versions(self.base_versions, from, to)?,
            target: self.target.map(|target| {
                if target.eq_ignore_ascii_case(from) {
                    to.to_owned()
                } else {
                    target
                }
            }),
            touched: json(self.touched)?,
        })
    }
}

/// Rewrites the id `from` to `to` in every entry of `table` (see [`ENTRY_TABLES`]) but the
/// entry `settled`, as [`EntryIds::rewritten`] does.
fn rewrite_entries(
    connection: &Connection,
    table: &str,
    settled: i64,
    from: &str,
    to: &str,
) -> Result<(), StoreError> {
    let entries = {
        let mut statement = connection
            .prepare(&format!(
                "SELECT sequence, route, query_json, body_json, upload_json, assigned_ids_json,
                        base_versions_json, target_id, touched_json
                 FROM {table} WHERE sequence <> ?1"
            ))
            .map_err(|_| StoreError)?;
        statement
            .query_map([settled], |row| {
                Ok((
                    row.get::<_, i64>(0)?,
                    EntryIds {
                        route: row.get(1)?,
                        query: row.get(2)?,
                        body: row.get(3)?,
                        upload: row.get(4)?,
                        assigned: row.get(5)?,
                        base_versions: row.get(6)?,
                        target: row.get(7)?,
                        touched: row.get(8)?,
                    },
                ))
            })
            .and_then(Iterator::collect::<rusqlite::Result<Vec<_>>>)
            .map_err(|_| StoreError)?
    };
    for (sequence, ids) in entries.into_iter().filter(|(_, ids)| ids.hold(from)) {
        let ids = ids.rewritten(from, to)?;
        connection
            .execute(
                &format!(
                    "UPDATE {table} SET route = ?1, query_json = ?2, body_json = ?3,
                         upload_json = ?4, assigned_ids_json = ?5, base_versions_json = ?6,
                         target_id = ?7, touched_json = ?8
                     WHERE sequence = ?9"
                ),
                params![
                    ids.route,
                    ids.query,
                    ids.body,
                    ids.upload,
                    ids.assigned,
                    ids.base_versions,
                    ids.target,
                    ids.touched,
                    sequence
                ],
            )
            .map_err(|_| StoreError)?;
    }
    Ok(())
}

/// The device's record `from`, superseded by the server's `to` (its references already
/// rewritten): removed when the server's record is stored or `carried` by the settlement's
/// records, else re-keyed to `to` (its body's `id` already is), so nothing names a record the
/// copy lacks until the feed brings the server's. What it did is noted in `applied`.
fn supersede_record(
    connection: &Connection,
    user: &str,
    from: &str,
    to: &str,
    carried: bool,
    applied: &mut Applied,
) -> Result<(), StoreError> {
    let device = {
        let mut statement = connection
            .prepare(
                "SELECT resource, body_json FROM native_offline_record
                 WHERE user_id = ?1 AND public_id = ?2",
            )
            .map_err(|_| StoreError)?;
        statement
            .query_map(params![user, from], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
            })
            .and_then(Iterator::collect::<rusqlite::Result<Vec<_>>>)
            .map_err(|_| StoreError)?
    };
    let stored: bool = connection
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM native_offline_record
                           WHERE user_id = ?1 AND public_id = ?2)",
            params![user, to],
            |row| row.get(0),
        )
        .map_err(|_| StoreError)?;
    for (resource, body) in device {
        let body: Value = serde_json::from_str(&body).map_err(|_| StoreError)?;
        let done = if stored || carried {
            applied.note(&resource, to, Some(&body), None);
            connection.execute(
                "DELETE FROM native_offline_record
                 WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
                params![user, resource, from],
            )
        } else {
            applied.note(&resource, to, None, Some(&body));
            connection.execute(
                "UPDATE native_offline_record SET public_id = ?4
                 WHERE user_id = ?1 AND resource = ?2 AND public_id = ?3",
                params![user, resource, from, to],
            )
        };
        done.map_err(|_| StoreError)?;
    }
    Ok(())
}

/// Puts each of `versions` (`id → version`) into the base versions of every pending entry
/// after `settled` whose base versions or target name that id: a record this device created
/// takes its first version, an edit the version the settled write left.
fn substitute_base_versions(
    connection: &Connection,
    settled: i64,
    versions: &BTreeMap<String, i64>,
) -> Result<(), StoreError> {
    let later = {
        let mut statement = connection
            .prepare(
                "SELECT sequence, base_versions_json, target_id FROM native_replica_outbox
                 WHERE sequence > ?1",
            )
            .map_err(|_| StoreError)?;
        statement
            .query_map([settled], |row| {
                Ok((
                    row.get::<_, i64>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, Option<String>>(2)?,
                ))
            })
            .and_then(Iterator::collect::<rusqlite::Result<Vec<_>>>)
            .map_err(|_| StoreError)?
    };
    for (sequence, base, target) in later {
        let mut base: Map<String, Value> = serde_json::from_str(&base).map_err(|_| StoreError)?;
        let mut changed = false;
        for (id, version) in versions {
            if base.contains_key(id) || target.as_deref() == Some(id.as_str()) {
                base.insert(id.clone(), Value::from(*version));
                changed = true;
            }
        }
        if changed {
            connection
                .execute(
                    "UPDATE native_replica_outbox SET base_versions_json = ?1
                     WHERE sequence = ?2",
                    params![Value::Object(base).to_string(), sequence],
                )
                .map_err(|_| StoreError)?;
        }
    }
    Ok(())
}

/// Removes the owner's record `id`, whatever its resource, noting it in `applied`.
fn remove_record(
    connection: &Connection,
    user: &str,
    id: &str,
    applied: &mut Applied,
) -> Result<(), StoreError> {
    purge_row(connection, user, None, id, applied).map_err(|_| StoreError)
}

/// The owner of the copy, from its marker.
fn replica_user(connection: &Connection) -> Result<String, StoreError> {
    connection
        .query_row(
            "SELECT user_id FROM native_replica WHERE singleton = 1",
            [],
            |row| row.get(0),
        )
        .map_err(|_| StoreError)
}

/// What a write the server accepted brings into the copy of `user`, in `connection`'s
/// transaction, before anything else of its settlement: (1) each of `superseded`'s device ids
/// is rewritten to the server's in every record, every entry and conflict but `skipped` (the
/// one being settled) and every statement to recompute, and its record removed when the
/// server's is stored or carried by `records`, else re-keyed; (2) `records` are applied
/// verbatim, each at its own version (see [`apply_records_on`]). What step 1 changed is noted
/// in `applied`, for the caller to derive and recompute. Answers [`ApplyOutcome::Refused`] when
/// a record is refused, after which the caller must not commit.
fn bring_in(
    connection: &Connection,
    user: &str,
    skipped: i64,
    superseded: &BTreeMap<Uuid, Uuid>,
    records: &[Change],
    applied: &mut Applied,
) -> Result<ApplyOutcome, StoreError> {
    let carried: BTreeSet<String> = records
        .iter()
        .filter(|record| record.kind == UPSERT)
        .filter_map(|record| canonical_uuid(&record.id))
        .collect();
    // 1. Superseded: the server's id replaces the device's everywhere.
    for (device, server) in superseded {
        if device == server {
            continue;
        }
        let (from, to) = (device.to_string(), server.to_string());
        rewrite_records(connection, user, &from, &to)?;
        for table in ENTRY_TABLES {
            rewrite_entries(connection, table, skipped, &from, &to)?;
        }
        connection
            .execute(
                "UPDATE OR IGNORE native_replica_dirty_statement SET statement_id = ?2
                 WHERE statement_id = ?1",
                params![from, to],
            )
            .and_then(|_| {
                connection.execute(
                    "DELETE FROM native_replica_dirty_statement WHERE statement_id = ?1",
                    [&from],
                )
            })
            .map_err(|_| StoreError)?;
        // A superseded device id must not stay in the ids still to refresh.
        connection
            .execute(
                "UPDATE OR IGNORE native_replica_refresh SET record_id = ?2 WHERE record_id = ?1",
                params![from, to],
            )
            .and_then(|_| {
                connection.execute(
                    "DELETE FROM native_replica_refresh WHERE record_id = ?1",
                    [&from],
                )
            })
            .map_err(|_| StoreError)?;
        supersede_record(connection, user, &from, &to, carried.contains(&to), applied)?;
    }
    // 2. Records: the bodies the app read from the server, verbatim, each at its own version.
    apply_records_on(connection, user, records)
}

/// See [`NativeStore::settle_entry`]: the settlement of the entry `sequence`, in `connection`'s
/// transaction, which the caller commits only when it answers [`SettleOutcome::Settled`].
fn settle_on(
    connection: &Connection,
    sequence: i64,
    settlement: &Settlement,
) -> Result<SettleOutcome, StoreError> {
    let user = replica_user(connection)?;
    let Some((assigned, target)) = connection
        .query_row(
            "SELECT assigned_ids_json, target_id FROM native_replica_outbox WHERE sequence = ?1",
            [sequence],
            |row| Ok((row.get::<_, String>(0)?, row.get::<_, Option<String>>(1)?)),
        )
        .optional()
        .map_err(|_| StoreError)?
    else {
        return Ok(SettleOutcome::NotFound);
    };
    let assigned = serde_json::from_str::<BTreeMap<String, String>>(&assigned)
        .map_err(|_| StoreError)?
        .into_values()
        .map(|id| Uuid::parse_str(&id).map_err(|_| StoreError))
        .collect::<Result<Vec<_>, _>>()?;
    let observed: BTreeSet<String> = settlement
        .records
        .iter()
        .filter_map(|record| canonical_uuid(&record.id))
        .collect();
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
    // 3. Versions, only of the records whose server body this device holds by construction:
    // the target, which the request changed from the device's own base, and the records the
    // write created under the device's ids. Any other record the request changed (a charge's
    // statement, what a reassignment moved, a superseded server record) takes a version only
    // with its body, in `records`, at that body's version. No id of `records` is substituted:
    // a later edit made against the device's old body must still be refused by the server.
    let created: BTreeSet<String> = assigned
        .iter()
        .filter(|id| !settlement.superseded.contains_key(id))
        .map(Uuid::to_string)
        .collect();
    let versions: BTreeMap<String, i64> = settlement
        .versions
        .iter()
        .map(|(id, version)| (id.to_string(), *version))
        .filter(|(id, _)| target.as_deref() == Some(id.as_str()) || created.contains(id))
        .filter(|(id, _)| !observed.contains(id))
        .collect();
    for (id, version) in &versions {
        connection
            .execute(
                "UPDATE native_offline_record SET sync_version = ?1
                 WHERE user_id = ?2 AND public_id = ?3",
                params![version, user, id],
            )
            .map_err(|_| StoreError)?;
    }
    substitute_base_versions(connection, sequence, &versions)?;
    // 4. Purged.
    for id in &settlement.purged {
        remove_record(connection, &user, &id.to_string(), &mut applied)?;
    }
    // 5. Dropped: what the device created for this write and the server did not keep.
    for id in assigned {
        if !settlement.versions.contains_key(&id) && !settlement.superseded.contains_key(&id) {
            remove_record(connection, &user, &id.to_string(), &mut applied)?;
        }
    }
    derive_applied(connection, &user, &applied)?;
    recompute_statements(connection, &user, &applied.statements)?;
    // 6. The entry.
    connection
        .execute(
            "DELETE FROM native_replica_outbox WHERE sequence = ?1",
            [sequence],
        )
        .map_err(|_| StoreError)?;
    Ok(SettleOutcome::Settled)
}

impl NativeStore {
    /// Settles the pending entry `sequence` with what the server answered when it accepted it
    /// (contract section 4), in one transaction, all or nothing: (1) each superseded device id
    /// is rewritten to the server's in every record and every other entry and conflict, and its
    /// record removed when the server's is stored or carried by `records`, else re-keyed;
    /// (2) `records` are applied verbatim; (3) the `versions` of the entry's target and of the
    /// records it created that were not superseded are stored and substituted into later
    /// entries' base versions, but for the ids in `records`, and every other version is left
    /// out (its record keeps the version it has: never a version without its body, R38);
    /// (4) `purged` ids are removed;
    /// (5) the entry's assigned ids neither versioned nor superseded are dropped; (6) the entry
    /// is removed. What derives from the records it changed is derived again, and the statements
    /// they touched are recomputed. Nothing it writes is an outbox or audit entry.
    pub(crate) fn settle_entry(
        &self,
        sequence: i64,
        settlement: &Settlement,
    ) -> Result<SettleOutcome, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let outcome = settle_on(&transaction, sequence, settlement)?;
        if outcome == SettleOutcome::Settled {
            transaction.commit().map_err(|_| StoreError)?;
        }
        Ok(outcome)
    }
}

/// What ending or forgetting a copy did.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum EndOutcome {
    /// The copy ended; its owner.
    Ended(Uuid),
    /// The core holds no ready copy of the user: no marker, another user's, or (for
    /// [`NativeStore::forget_replica`]) no marker at all.
    NotReplica,
    /// The marker is not ready: the start's import is pending or running.
    NotReady,
    /// The outbox holds entries and they were not to be discarded: nothing changed.
    OutboxNotEmpty,
    /// No copy and no local account, and the leftovers no account here could open were cleared
    /// ([`NativeStore::forget_replica`]); the profiles erased with them.
    LeftoversCleared(Vec<Uuid>),
}

impl NativeStore {
    /// Ends `user_id`'s ready copy, in one transaction, and answers its owner;
    /// [`EndOutcome::NotReplica`] when the core holds no ready copy of that user (no marker,
    /// another user's, or a start whose import is still pending or running, which only its own
    /// job ends). The outbox, the conflicts, the statements to recompute, the ids to refresh
    /// and the marker, with the device key's hash, are removed. `keep: false` then erases the
    /// owner as `POST /api/me/erasure` does (see [`super::erase_owner_on`]): its records,
    /// jobs and profile go, the audit trail stays with erasure's own row; with entries still in
    /// the outbox and `discard_pending` false it changes nothing and answers
    /// [`EndOutcome::OutboxNotEmpty`] (conflicts don't count). `keep: true` only
    /// forgets the records' versions, which were the server's: the records, the profile, its
    /// jobs and the audit trail stay as they are, for the local account created next.
    pub(crate) fn end_replica(
        &self,
        user_id: Uuid,
        keep: bool,
        discard_pending: bool,
        timestamp: &str,
    ) -> Result<EndOutcome, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let ready: bool = transaction
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM native_replica
                               WHERE singleton = 1 AND ready = 1 AND user_id = ?1)",
                [user_id.to_string()],
                |row| row.get(0),
            )
            .map_err(|_| StoreError)?;
        if !ready {
            return Ok(EndOutcome::NotReplica);
        }
        if !keep && !discard_pending && outbox_pending(&transaction)? {
            return Ok(EndOutcome::OutboxNotEmpty);
        }
        end_on(&transaction, user_id, keep, timestamp)?;
        transaction.commit().map_err(|_| StoreError)?;
        Ok(EndOutcome::Ended(user_id))
    }

    /// Erases the copy this core holds, whatever its device key: the marker's owner, as
    /// `end_replica(owner, false, true, ..)` does, with the audit row of the erasure. With a
    /// marker that is not ready: [`EndOutcome::NotReady`]. With no marker and no local account
    /// but leftovers ([`Occupant::Leftovers`]): every profile is erased as `POST /api/me/erasure`
    /// does (its records, jobs and profile go, the audit trail stays with erasure's own row),
    /// and every other record and work row goes: [`EndOutcome::LeftoversCleared`]. Otherwise
    /// (kept data a local account would adopt, a local account, or an empty core):
    /// [`EndOutcome::NotReplica`], and nothing is touched.
    pub(crate) fn forget_replica(&self, timestamp: &str) -> Result<EndOutcome, StoreError> {
        let mut connection = self.open()?;
        let transaction = connection
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .map_err(|_| StoreError)?;
        let marker: Option<(String, bool)> = transaction
            .query_row(
                "SELECT user_id, ready FROM native_replica WHERE singleton = 1",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()
            .map_err(|_| StoreError)?;
        let Some((user, ready)) = marker else {
            if occupant_on(&transaction)? != Some(Occupant::Leftovers) {
                return Ok(EndOutcome::NotReplica);
            }
            let erased = clear_leftovers_on(&transaction, timestamp)?;
            transaction.commit().map_err(|_| StoreError)?;
            return Ok(EndOutcome::LeftoversCleared(erased));
        };
        if !ready {
            return Ok(EndOutcome::NotReady);
        }
        let user_id = Uuid::parse_str(&user).map_err(|_| StoreError)?;
        end_on(&transaction, user_id, false, timestamp)?;
        transaction.commit().map_err(|_| StoreError)?;
        Ok(EndOutcome::Ended(user_id))
    }
}

/// See [`NativeStore::forget_replica`]: in a core with no marker and no local account, erases
/// every profile, then clears every record left and every row of [`WORK_TABLES`]: every row
/// [`occupant_on`] counts. Answers the profiles erased.
fn clear_leftovers_on(
    transaction: &rusqlite::Transaction<'_>,
    timestamp: &str,
) -> Result<Vec<Uuid>, StoreError> {
    let profiles = {
        let mut statement = transaction
            .prepare("SELECT public_id FROM native_user_profile")
            .map_err(|_| StoreError)?;
        statement
            .query_map([], |row| row.get::<_, String>(0))
            .and_then(Iterator::collect::<rusqlite::Result<Vec<_>>>)
            .map_err(|_| StoreError)?
    };
    let mut erased = Vec::with_capacity(profiles.len());
    for profile in profiles {
        let user_id = Uuid::parse_str(&profile).map_err(|_| StoreError)?;
        if super::erase_owner_on(transaction, user_id, timestamp)?.is_none() {
            return Err(StoreError);
        }
        erased.push(user_id);
    }
    for table in std::iter::once("native_offline_record").chain(WORK_TABLES) {
        transaction
            .execute(&format!("DELETE FROM {table}"), [])
            .map_err(|_| StoreError)?;
    }
    Ok(erased)
}

/// Whether the copy's outbox holds an entry.
fn outbox_pending(connection: &Connection) -> Result<bool, StoreError> {
    connection
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM native_replica_outbox)",
            [],
            |row| row.get(0),
        )
        .map_err(|_| StoreError)
}

/// The erasure `end_replica` and `forget_replica` share, in their transaction.
fn end_on(
    transaction: &rusqlite::Transaction<'_>,
    user_id: Uuid,
    keep: bool,
    timestamp: &str,
) -> Result<(), StoreError> {
    for sql in [
        "DELETE FROM native_replica_outbox",
        "DELETE FROM native_replica_conflict",
        "DELETE FROM native_replica_dirty_statement",
        "DELETE FROM native_replica_refresh",
        "DELETE FROM native_replica",
    ] {
        transaction.execute(sql, []).map_err(|_| StoreError)?;
    }
    if keep {
        transaction
            .execute("UPDATE native_offline_record SET sync_version = NULL", [])
            .map_err(|_| StoreError)?;
    } else if super::erase_owner_on(transaction, user_id, timestamp)?.is_none() {
        return Err(StoreError);
    }
    Ok(())
}

/// See [`NativeStore::discard_replica_start`]: the rows a start, and a restore that did not
/// roll back, wrote for `user`, children first, and whatever the copy's outbox, conflicts,
/// statements to recompute and ids to refresh hold.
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
    // The copy's own tables hold nothing of another copy: there is one marker.
    for sql in [
        "DELETE FROM native_replica_outbox",
        "DELETE FROM native_replica_conflict",
        "DELETE FROM native_replica_dirty_statement",
        "DELETE FROM native_replica_refresh",
    ] {
        connection.execute(sql, [])?;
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
        entry_names_any(entry, &BTreeSet::from([Uuid::parse_str(NAMED).unwrap()])).unwrap()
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
    fn given_an_entry_whose_ids_are_malformed_json_then_asking_what_it_names_is_a_store_error() {
        let ids = BTreeSet::from([Uuid::parse_str(NAMED).unwrap()]);
        let mut assigned = entry();
        assigned.assigned_ids_json = "{not json".to_owned();
        let mut touched = entry();
        touched.touched_json = json!({"id": NAMED}).to_string();

        for malformed in [assigned, touched] {
            assert!(entry_names_any(&malformed, &ids).is_err(), "{malformed:?}");
        }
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
