# Fortuna local copies synced with the server — design

**Date:** 2026-12-20
**Status:** approved by the owner, 2026-12-20
**Parent:** `2026-12-18-fortuna-billing-and-sync-design.md`, Project 3. That document's decisions stand: approach A
(replay and change feed), server wins, a conflict list, file imports processed on the server. This one settles what
it left to the builder (§6 there): the feed's mechanism, the outbox's storage, and how ids made offline are accepted.
**Repositories:** fortuna-api (and `native/fortuna-core`), fortuna-ui, fortuna-docs

## 1. Intent

A subscriber can keep a copy of their data on a device, use the app fully offline, and have every change made there
reach the server, and every change made elsewhere reach the device, without losing or silently dropping anything.
The server copy stays the real one.

## 2. What the code has today, and what that forces

| Finding | Consequence |
|---|---|
| fortuna-api assigns every public id (`RecordLifecycleEntity`, `Guid.NewGuid()`); no create command takes one. | The API must accept the ids a device assigned. |
| Many writes create **derived records** with their own ids: transfer legs, installment charges, statements (on a cycle's first charge), settlement transfers, carry statements, recurring occurrences, counterparties, tags and categories created by name, the "Transfers" category. The core makes the same kinds of records, with its own random ids. | The ids a device's core assigned to derived records must travel with the replayed request too, not only the main record's id. |
| Statements, counterparties, tags and the "Transfers" category are found by a **natural key** (card and cycle; normalized name) before one is created. Two devices offline can each create one. | A replayed request can meet a record the server already has under another id. |
| No optimistic concurrency anywhere (no If-Match, no version). | "The record changed since" cannot be detected without a record version. |
| The audit trail records one id per command, is written after and outside the command's transaction, best-effort, and misses derived records, cascades, bulk updates and background jobs. | It cannot be the feed. |
| Timestamps are taken before commit and shared by every record of a command; several instances may run. | An `UpdatedAt` cursor would miss or repeat changes. |
| Hard deletes leave no row behind. | Purges need tombstones. |
| Exchange rates are instance-wide (no owner) and not in the personal-data archive; recording a manual rate on the server needs the installation administrator. | The feed carries rates as instance data, beside the account's records; a local copy doesn't record manual rates. |
| A server write is not one transaction: stores open their own, and some commit several times on purpose (recurring materialization, per occurrence). | The journal rides on each `SaveChanges`; the replay receipt can't share one transaction with the whole write. |
| Imported records have only a numeric id, and reconciliation refers to that id. | Import jobs, imported records and reconciliation stay on the server in a local copy. |
| The core's SQLite is not encrypted (free local mode isn't either). | A device key authenticates the app to the core; it doesn't encrypt the file. |
| A self-hosted server signs users in with its own local accounts and may run on SQLite. | Local copies stay with Heimdall-signed instances on PostgreSQL, as the parent design's table has it. |
| The server **stores** statement totals; the core **computes** them on read, plus offsets kept in `archive_extra_json` (Project 2). | After the device takes in server records, its offsets must be recomputed. |
| The core's archive format (Project 2) maps one record both ways, every field the server owns included (`to_archive_record`, `from_archive_record_at`; the server's archive builder). | The feed and the device's apply reuse the archive's record format. |
| The core runs once per process, and its sessions are issued only against a local account's password. | A device's copy needs its own way to open the core without a password typed each time. |
| On the web the core lives in one worker per origin, held by one tab. | Only that tab syncs. |

## 3. Decisions

### 3.1 The change journal and record versions (server)

- **Synced records** are the financial, classification, planning and attachment records a local copy holds, the
  user's **profile** (display name and display currency, `PUT /api/me`; its journal resource is the profile) and the
  exchange rates (below). Import jobs and imported records are not synced (§3.6).
- A table **`sync_change`**: one row per synced record, `(owner, resource, public_id) → (sequence, kind)`, where
  kind is *upsert* or *purge*. Every write to a synced record replaces its row with a new sequence, in the **same
  transaction** as the write. Purge rows are the tombstones.
- Sequences are **per account**, taken from a per-account counter row (`sync_account`) updated inside the
  transaction. Its row lock serializes one account's writes, so an account's changes commit in sequence order and
  the feed cannot miss one made "in the same instant". Different accounts don't wait on each other.
- **A record's version is its current sequence.** No new column on the business tables.
- Rows are written in whichever transaction the `SaveChanges` runs in (a store's own, or the implicit one), so an
  operation that commits several times journals each part as it commits. They are written by an EF Core `SaveChanges` interceptor that reads the tracked entries of synced entity types, so
  derived records, cascades, Pluggy synchronizations, server-side imports and the archive restore are covered without
  each command knowing. Bulk statements (`ExecuteUpdate`/`ExecuteDelete`: category reassignment, counterparty merge,
  replace-mode restore, the subscription-end purge) bypass the tracker; each writes its journal rows
  explicitly, inside a transaction (category reassignment gets one), and an architecture test fails on a bulk statement against a synced table that doesn't.
  The subscription-end purge and the replace-mode restore leave a tombstone for each record they remove. **Erasure**
  removes the account's journal rows, its counter and its replay receipts with the rest of its data.
- The journal is written only while **`FORTUNA_SYNC_ENABLED`** is on (§6). An instance that turns it on later needs
  nothing more: a device starts its copy from the archive anyway (§3.6).
- **Exchange rates** get the same table with no owner and their own instance-wide counter.
- Tombstones are kept **180 days** (`FORTUNA_SYNC_TOMBSTONE_DAYS`). A cursor older than the oldest kept tombstone
  gets **410 Gone**: the device sends its pending changes, then takes a fresh copy (§3.6).
- The table holds one row per record, so it never grows faster than the data itself.

### 3.2 The feed (server)

- **`GET /api/sync/changes?after={cursor}&limit={n}`** (default 500, at most 1,000): the account's journal rows after
  the cursor, in sequence order, each with the record's **current** body in the personal-data archive's record
  format (purges carry no body), its resource, id and version; then the exchange rates changed after the cursor's
  rate part. It returns the new cursor and `hasMore`.
- The cursor is opaque to the device (it encodes the account and rate sequences).
- **`GET /api/sync/records?ids=…`**: the current body and version of chosen records, or *purged* for ones that don't
  exist; at most **200 ids** per call (so the request line fits a web server's default 8 KB), more answers
  **400**; a repeated id is answered each time. The device uses it to undo a refused change (§3.5).
- Both need an active server subscription (or a grant, or payments disabled), as every hosted route does since
  Project 2. A 402 pauses sync; it is not a conflict.

### 3.3 Ids a device assigned (server and core)

- Every write may carry **`Fortuna-Assigned-Ids`**: a JSON map from a **role** to an id, for every record the write
  creates. The main record's role is `id`; derived records have fixed roles: `outbound`, `inbound`, `transfer`,
  `charge:{n}`, `statement:{cardId}:{closingDate}`, `occurrence:{ruleId}:{date}`, `counterparty:{normalizedName}`,
  `tag:{normalizedName}`, `category:{normalizedPath}`, `category:transfers`, `movement`, `transaction`. Each journal row
  also records the replay id of the request that last changed it (§3.4). Both sides
  implement the same role vocabulary, pinned by shared test fixtures.
- The **core** fills that map for every write it executes (it assigns the ids, as today) and returns it with the
  response. fortuna-api uses the map's id for a role when it creates that record, and a new random id otherwise; an
  id must be a well-formed GUID, not used by another account, nor by another resource of the same account (else
  **409 `id-taken`**, which says nothing about the
  record that has it).
- A create whose `id` already exists **in the same account and resource** is treated as already applied: it answers
  the existing record, unchanged.
- When the server finds an existing record by natural key instead of creating the role's record, it reports the
  mapping in **`Fortuna-Superseded`** (`{deviceId: serverId}`). Natural keys: a statement's card and closing date, a
  counterparty's, tag's or category's normalized name, the "Transfers" category, and a recurring occurrence's rule and
  date (the server's background materialization often gets there first). The device then points every reference at the server's
  record and removes its own.
- After a replay, every id the core assigned for that request is **confirmed** (the server returns its version),
  **superseded**, or **dropped** (the server didn't create it and has no record under that natural key). The device removes dropped records. The server's own records arrive through the feed.
- The header is honoured for every client. Devices in server-only mode don't send it, so nothing changes for them.

### 3.4 Versions and replays (server)

- Every write answers **`Fortuna-Versions`**: the new version of each record it changed, and the purged ids. The
  versions it reports of records it did not change (a natural key's server record, a create answered as already
  applied) are listed as **observed**: the device reads their bodies before it takes their versions. A bulk write
  over 1,000 records names its range of the feed instead, when its journal rows are one unbroken run (contract §2).
- A replayed update, delete, restore or purge sends **`If-Match`** with the version the device based it on. A
  current version greater than that base is refused with **412 `changed-since`**. Writes without `If-Match` behave as today (last
  writer wins).
- Every replayed request carries **`Fortuna-Replay-Id`** (its outbox entry's id). The server keeps a **receipt** per
  account and replay id (the status and the response headers and body), kept **90 days**. A repeat answers the receipt, so a response lost on the way back never becomes a duplicate or a
  false conflict.
- The receipt is written **right after** the write commits (the write may be several transactions, §2). For a crash
  between the two, the journal rows the write produced carry its replay id: a repeat that finds no receipt but finds
  its target's row carrying that replay id is answered as applied, with the current versions. A create is idempotent
  by id anyway (§3.3).
- The server converting a replayed foreign-currency amount at its own rate is *server wins*, not a conflict: the
  feed brings the server's figure.

### 3.5 The outbox and the conflict list (core)

- The core knows it holds a **local copy** (a replica marker: server address, Heimdall subject, cursor). In that
  state it records each successful write **in the same transaction as the write**, in `native_replica_outbox`:
  sequence, replay id, method, route, query, body (uploads keep their bytes, file name and content type), the
  assigned-ids map, and the base version of each record the write targets. A write and its outbox entry commit
  together or not at all, so nothing can be applied locally and never sent.
- Base versions come from the versions the feed delivered, kept per record in the replica. When an earlier pending
  entry touched the same record, the replayer substitutes the version the server returned for that entry.
- Not recorded: local-account routes (refused in a local copy), exports and reports (reads), and the routes that run
  only on the server (§3.7).
- The **replayer** (in the app) sends entries in order. Outcomes:

  | Server answer | What happens |
  |---|---|
  | 2xx | Entry settled: versions stored, superseded ids rewritten, dropped ids removed. |
  | unreachable, timeout, 5xx | Stop; retry with backoff (5 s doubling to 5 min). |
  | 401 | Stop until the same Heimdall subject signs in again. |
  | 402 | Stop; the billing notice shows (Project 2). |
  | 400, 403, 404, 409, 412, 413, 422 | The entry moves to the **conflict list** with the server's message (see below), and the device takes the server's current state of every record the entry touched or created (`/api/sync/records`). The replayer goes on with the next entry. |

- **A refused entry takes its dependants with it.** When an entry is refused, every later pending entry that
  **names** a record the refused entry touched or created (its route or body contains that record's id) moves to the
  conflict list too, unsent, with the reason "depends on a refused change"; this cascades transitively. Only then,
  in the same core operation, does the core take in the server's state of those records: no pending entry touches
  them any more, so a server change still never overwrites an unsent local one (§3.6).

- The **conflict list** shows each refused change: what it was (in words, from the route and body), when it was made,
  and the server's reason. **Redo** sends it straight to the server, online only, against the server's current data:
  a new replay id, the same body and assigned-ids map, the current version as base. It doesn't go back through the
  core, whose data was already reverted. On success the conflict leaves the list, and the records it touched arrive
  through the next feed pull, which waits for an empty outbox (§3.6); nothing is applied directly. (Note, 2026-12-21, follow-up A53: a Redo the server accepts is now settled into the core by `conflict_settle`, which rewrites the superseded ids and applies the records the app read at their versions, superseding "nothing is applied directly".) A
  second refusal keeps it in the list with the new reason. **Discard** removes it. Nothing leaves the list any other
  way. Conflicts are listed oldest first, because a later one may depend on an earlier one (a transaction in an
  account whose creation was refused), so a dependent change is redone after the one it depends on.
- FR-SE-20 (never replay an action interrupted by an authentication failure) is about actions on screen. The outbox
  is the designed exception: it resumes only after the **same** subject signs in again, and never sends one subject's
  changes under another's session.

### 3.6 Taking in the server's changes (core)

- A new core operation applies a page of feed entries **verbatim**: an upsert by id, keeping the server's timestamps,
  lifecycle state and server-owned fields (the archive's per-record mapping), or a purge. It runs no business rule and
  adds no outbox entry. It is refused with **409 `outbox-not-empty`** while any entry is pending, so a server change
  can never overwrite a local one that hasn't been sent: a sync cycle sends first, then pulls.
- After the last page of a catch-up (`hasMore: false`), the core recomputes the statement offsets of every statement
  whose record or charges changed in it, so its totals equal the server's stored ones.
- A superseded id is rewritten in every record that refers to it, then removed.
- A profile entry is applied to the core's own profile, as the archive import does.
- **Starting a local copy** uses Project 2's archive import into an empty core: the server reads its account cursor,
  then builds the archive, and the device imports it and pulls from that cursor. A record changed between the two
  comes again through the feed, and applying it twice is harmless. In replica mode the core's import **skips the
  import jobs and imported records**, which stay on the server; a transaction's reconciliation fields arrive as
  plain fields of the transaction.

### 3.7 The device (fortuna-ui)

- **Settings → This device**, for a signed-in subscriber on a platform with the core: *Server only* or *Keep a copy
  on this device*.
  - Turning it on: the device's core must be empty or already settled (Project 2's data moves); the copy is
    downloaded, then the app switches its data path to the core.
  - Turning it off: pending changes are sent first (online needed). If conflicts remain, the user discards them
    or keeps the copy. Then the copy is erased.
- **One data path in a local copy:** routes the core answers go to the core, whose writes fill the outbox. Routes it
  doesn't answer go to the server and need a connection: sign-in, billing, Open Finance, consents, users, rate
  synchronization, manual exchange rates (administrator-only on the server), import jobs, their review and
  reconciliation. So do file imports (Excel, PDF), the personal-data import, and erasure. Offline, they show the
  existing "needs a connection" message.
- **The core's backstop:** in a local copy the core refuses every route the app sends to the server — file imports,
  import jobs, their retry and review, reconciliation, manual exchange rates, the personal-data import, erasure and
  the local-account routes — with **409 `replica-server-only`**, doing no work. A replica operation called outside a
  local copy answers **409 `not-a-replica`**.
- **Opening the copy without a password:** the core gets a **device key** (32 random bytes, kept in the platform's
  secure store beside the session token) when the copy is made; the app opens the core with it. The key
  authenticates the app to the core; like free local mode's database, the file itself is not encrypted on disk.
  *(Builder's call: encryption at rest would be a new work stream on every platform, and free local mode doesn't
  have it either.)* The user signs in to
  Heimdall as today; offline, the app opens the copy with the device key and syncs once the server session is valid.
- **The sync loop** runs app-wide while the app is open: at start, on resume, a few seconds after a local write, and
  every 5 minutes. One cycle sends the whole outbox, then pulls until `hasMore` is false, then downloads missing
  attachment files. A status line shows its state: synced, *N* changes waiting, offline, paused (sign in, or payment),
  or *N* conflicts.
- **Attachments:** their records travel through the feed; their files download in the background after a catch-up,
  within the 1 GB quota and the device's storage. A file not yet downloaded opens online only. Offline uploads go
  through the outbox, bytes included; a refusal over the quota goes to the conflict list.
- **The web:** the tab that holds the core syncs. Another tab of the same app can't open the copy; it works server
  only, online, and its changes reach the first tab through the feed.
- **Sign-out with pending changes:** the app says how many changes haven't been sent. The user can send them (online),
  save the whole copy as a personal-data archive and sign out, or cancel. Signing out **erases the copy** (and its
  device key); the next sign-in on that device downloads it again.
- **The subscription ends** (Project 2's designer's call stands): a device with a local copy keeps it as its free local
  data. Its pending changes stay applied locally. The app tells the user how many changes won't reach the server;
  then the outbox and the conflict list are dropped, and the user sets a local-account password to go on in local
  mode.

## 4. Approaches considered

**The feed's mechanism**

- **A. A one-row-per-record journal with a per-account sequence, written in the write's transaction — chosen.** It
  catches every writer, orders an account's changes exactly, and stays as small as the data.
- B. `UpdatedAt` with soft-delete flags — rejected: shared and pre-commit timestamps, no trace of purges, and several
  instances' clocks.
- C. The audit trail — rejected (§2).
- D. An append-only event log — rejected: it grows without bound, and the feed needs only a record's latest state.

**Where the outbox lives**

- **A. In the core's database, written in the write's transaction — chosen:** a crash can't separate a local change
  from its outbox entry.
- B. In the app (Dart), captured from the HTTP layer — rejected: it could record a change the core didn't commit, or
  lose one the core did. It also can't see the ids of derived records.

**How offline ids reach the server**

- **A. A role→id map the core fills and the server honours, plus a superseded map for natural-key matches — chosen.**
- B. Deterministic ids (a UUIDv5 from the parent id and the role) — rejected as the only mechanism: renamed
  counterparties and categories would collide with their own derived ids, and records created before the change keep
  random ids anyway.
- C. Optional id fields in every create command's schema — rejected: about 60 schema changes that still don't cover
  derived records.

**Conflicts**

- **A. Record-level versions; any change since the base refuses the replay — chosen.** It is simple, and every refusal
  is visible.
- B. Field-level merging — rejected for now: the ledger's rules would have to hold under any merge (the parent
  design's reason for rejecting approach B).

## 5. Goals and anti-goals for this project

- **Goal:** a subscriber (or a granted user) with a local copy works offline with the full app, except for the server-only routes in
  §3.7. Their changes reach the server, and other devices' and the server's changes reach them.
- **Anti-goal:** a change applied on the device and never sent, or refused and not shown.
- **Anti-goal:** a server change overwriting a device change that hasn't been sent.
- **Anti-goal:** duplicates from a lost response or a retry.
- **Anti-goal:** a device's changes sent under another person's session.

## 6. Constraints

- The core and fortuna-api keep answering the same operations with the same contracts. The new headers are part of
  the contract (`docs/openapi/fortuna.json`). The sync routes (`/api/sync/*`) are server-only, so the core build
  excludes them, and the core's replica operations are core-only exports.
- Local copies are offered by instances that sign users in through Heimdall and run on PostgreSQL: the hosted one
  and its development and homologation instances. An explicit setting, **`FORTUNA_SYNC_ENABLED`** (default
  `false`), turns them on; the server refuses to start with it `true` unless it runs on PostgreSQL with Heimdall
  sign-in and local accounts disabled. The owner turns it on for the hosted development, homologation and
  production instances before release. `GET /api/server` reports it, and with it off the sync routes answer
  **404** and no journal is written. A self-hosted server stays server only, as the parent design's table has it.
- Builds on the machine stay within 6 CPUs and 8 GB; Android and WASM go through `ci-check`.

## 7. Left to the plans

- The exact route vocabulary for the "what it was" line in the conflict list.
- The table layouts, the interceptor's registration, and the daily clean-up of tombstones and receipts. It runs every
  day on an instance with `FORTUNA_SYNC_ENABLED` on, **whether or not payments are enabled** (the billing run itself
  stops when payments are off): on its own schedule, or on the billing run's timer regardless of payments; the plan
  decides which.
- How the replica stores per-record versions (a column beside `body_json` is the likely choice).

## 8. Requirements changes this needs (Project 3's first step)

- fortuna-api `docs/requirements`: a **Sync (`SY`)** section in the SRD (the journal, feed, assigned ids, versions,
  receipts, retention), data-model and endpoint sections, the authorization matrix, the deletion strategy
  (tombstones, receipts), the native interface (replica operations), use cases (start and stop a local copy, sync,
  resolve a conflict), business rules (server wins; nothing dropped; same-subject replay), and the operations
  document's new settings.
- fortuna-ui `docs/requirements`: the device mode, the data path in a local copy, the sync loop and its status, the
  conflict list, sign-out with pending changes, and the FR-SE-20 exception.
- fortuna-docs: the user guide's "keep a copy on this device" and conflicts pages, after the code.
