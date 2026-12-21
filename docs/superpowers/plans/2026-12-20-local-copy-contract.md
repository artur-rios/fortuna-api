# Local copies — the contract between the plans

**Spec:** `docs/superpowers/specs/2026-12-20-fortuna-local-copy-sync-design.md`; requirements fortuna-api FR-SY-01..34
(SRD §3.16) and fortuna-ui FR-SY-01..17 (SRD §3.18).

Three plans meet here: `2026-12-20-local-copy-server.md` (fortuna-api), `2026-12-20-local-copy-core.md`
(`native/fortuna-core`) and `2026-12-20-local-copy-app.md` (fortuna-ui). Each implements its side of what follows
exactly; nothing here is restated in their tasks. A change to this file changes all three plans.

## 1. Words

- **Resource**: the personal-data archive's part name (`financial-accounts`, `credit-cards`,
  `credit-card-statements`, `investments`, `investment-movements`, `investment-valuations`, `transactions`,
  `transfers`, `installment-plans`, `recurring-transactions`, `categories`, `tags`, `counterparties`, `budgets`,
  `goals`, `attachments`), plus `profile`. `import-jobs` and `imported-records` are never synced.
- **Record**: one record in the archive's record format for its part (the format `to_archive_record` /
  `from_archive_record_at` and the server's archive builder already write and read), carrying every field the
  server owns. `profile`'s record is `{ "displayName": string|null, "displayCurrency": string }`.
- **Version**: a positive 64-bit integer, the record's current `sync_change` sequence. Written in JSON as a number.
- **Cursor**: an opaque string the server makes and the device only stores and sends back.

## 2. Server headers (every write route that the core also answers)

| Header | Direction | Value |
|---|---|---|
| `Fortuna-Assigned-Ids` | request | JSON object, role → GUID (`"d"` format, lowercase). Roles below. Sent as ASCII-only JSON: every non-ASCII character (an accent in a normalized name) is escaped as `\uXXXX`, because a header value travels as Latin-1 bytes; the server reads it as JSON, so the escaped role equals its own. |
| `Fortuna-Replay-Id` | request | GUID. Present on every replayed request and every Redo. |
| `Fortuna-Copy-Cursor` | request | The copy's current feed cursor (§3), unchanged. On every request that carries `Fortuna-Replay-Id`. With sync on, the server refuses the write before anything runs when the cursor is missing or malformed (400 `invalid-cursor`) or names another account than the caller's current one (409 `copy-account-erased`): the account the copy was taken from was erased, and the person now has a new, empty one. |
| `If-Match` | request | The base version as a quoted entity tag: `"42"`. On every update, delete, restore and purge a device replays. The server refuses when the record's current version is **greater than** the base (versions only grow within an account), so a record the device knows only from its starting archive uses the archive's `syncSequence` as its base, and a record never journaled has version 0. |
| `Fortuna-Versions` | response, every 2xx write | JSON `{"versions":{"<id>":<version>,…},"purged":["<id>",…],"observed":["<id>",…]}`: every synced record the request changed, plus the current version of every server record named in `Fortuna-Superseded` (changed or not), plus the current version of a create answered as already applied (a repeat whose assigned `id` names the record it made before, FR-SY-12). `observed` is always present in the list form (`[]` when none) and lists the ids whose version is reported although this request did not write them: a superseded server record it did not change, the records of a repeat, and in a crash-rule answer a record a later write took from the replay (R35). An id the request wrote is never in `observed`. **Before** it settles, the client reads through `GET /api/sync/records?ids=` the bodies of **observed ∪ (versions − {target, unsuperseded assigned ids})** and passes them to settle as `records`, which applies them with the settlement (R41). The target is the entry's target (the key of its `baseVersions`); the unsuperseded assigned ids are the entry's assigned ids that `Fortuna-Superseded` doesn't name. The set holds every observed id, an observed id that is also an unsuperseded assigned id included (a repeat's record, FR-SY-12, or a record a later write took from the replay in a crash-rule answer, R35: the server's body is not the one this device created), the server ids in `Fortuna-Superseded`, and every other record the request wrote (a card charge's statement, the transactions a category reassignment or a counterparty merge moved). Ids in `records` are stored at their own version and never substituted into later entries' base versions (R38a). The core never takes a version without its body except for the target and the unsuperseded assigned ids, the records this write created (R38): a version that comes without its body is not stored, and its record keeps the version it had. The settlement has no `observed` key, so the core cannot tell an observed assigned id from one this write created: only its body in `records` keeps the core from substituting its version into a queued edit made against the device's own creation body. When the lists would hold more than 1,000 records (a bulk write: a category reassignment, a counterparty merge), `{"range":{"after":"<cursor>","through":B}}` instead, so the header stays small. `after` is a feed cursor (§3): the account, the account's sequence before the request's first journal row, and the exchange rates' sequence when the answer was written. `B` is a number, the request's last sequence. The request held the account's counter, so its changes are the account's feed rows after the cursor with `sequence` ≤ B. The client pages `GET /api/sync/changes?after=<cursor>` and stops at the first change whose `sequence` is greater than B, ignoring `rates`: each `upsert` becomes a version (`id` → `version`), each `purge` an id in `purged`, and each `upsert` of an id outside {target, unsuperseded assigned ids} also goes into `records` as it is (the feed's change carries the body at that version, so it needs no further read). It settles the entry with those lists, so the core only ever receives the list form. The range holds only what the request changed: the server ids in `Fortuna-Superseded` and every assigned id the range doesn't name are not in it, so with the range form the client also reads `GET /api/sync/records?ids=` for those ids and puts each `upsert`'s version into `versions` and the `upsert` into `records`, as for an observed id. The server names a range only when the request's journal rows are one unbroken run (a request that commits more than once, such as a materialization, releases the account's counter between its commits, so another writer's rows could fall inside); in a crash-rule answer, only when the rows still carrying the replay id are contiguous and no record moved to a later write. Otherwise it answers the list form, however long (R36). The spec's `movement` and `transaction` roles are used by neither side (the server's test pins their absence; the core creates no record that would take them). `Fortuna-Superseded` is never capped, and a receipt replays the header as it was sent. |
| `Fortuna-Superseded` | response, when not empty | JSON object, device id → server id. Each mapping is stored in the write's own transaction (with the replay id, kept as long as receipts), so an answer given by the crash rule carries it too. |
| `Fortuna-Replayed` | response | `true` when the answer came from a receipt or from the crash rule (FR-SY on receipts). |

Roles, exactly: `id`, `outbound`, `inbound`, `transfer`, `charge:{n}` (1-based),
`statement:{cardId}:{closingDate}` (closing date `yyyy-MM-dd`), `occurrence:{ruleId}:{date}` (`yyyy-MM-dd`),
`counterparty:{normalizedName}`, `tag:{normalizedName}`, `category:{normalizedPath}` (names normalized as each side
already normalizes them, joined with `/`), `category:transfers`. Ids inside roles are lowercase `"d"` GUIDs.
A fixture `sync-roles.json` at `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Sync/Fixtures/` (server) and its
copy at `native/fortuna-core/tests/fixtures/sync-roles.json` lists, per write route, a request and three role lists:
`roles` (both sides create the record under that role), `deviceOnly` (the core creates it and the server drops it,
e.g. none today: a close opens no statement in the core, which creates a carry statement only when a settle or a charge needs one) and `serverOnly` (the server creates it with its own
id, e.g. a tag created by name). The server's test asserts it produces exactly `roles` + `serverOnly` and honours
`roles`; the core's test asserts it produces exactly `roles` + `deviceOnly`. A test on each side fails when the two
files differ. A settle that leaves a balance carries it into the next cycle's statement: the core's settle creates that statement itself when the device has none for the cycle, and the device sends that statement's id under its `statement:{cardId}:{closingDate}` role, and the
server's carry takes it, or supersedes it with the server's statement for that cycle (R28). The file is `{"schemaVersion": 1, "cases": [...]}`; a case has a `name`, `given` steps (requests that
make what the case needs, each answer kept under its `as`), a `request` (`method`, `path`, `route`, `query`, `body`)
and the three lists. In a path, body or role, `{name}` is the `data.id` of the given step whose `as` is `name`, and
`{name.a.b}` any other path of that step's answer (`{charge.data.statementId}`); the lists are sorted ordinally after
substitution. `serverOnly` lists only records the request itself creates, never what a `given` step made.

Refusals: the code is in the envelope's `data.code` and the human message in `errors[0]`, as `BillingRefusal` already
does and the app's `Failure.code` reads. This holds for every code in this contract, the core's included:

| Status | Code | When |
|---|---|---|
| 400 | `invalid-assigned-ids` | header not a JSON object of role → GUID |
| 409 | `id-taken` | an assigned id used by another account, or by another resource in this account |
| 409 | `copy-account-erased` | `Fortuna-Copy-Cursor` names another account than the caller's current one: the account the copy came from was erased; the write is not applied |
| 412 | `changed-since` | the record's current version is greater than `If-Match` |
| 410 | `cursor-expired` | the cursor precedes a removed tombstone |
| 400 | `invalid-cursor` | `Fortuna-Copy-Cursor` missing or malformed on a write that carries `Fortuna-Replay-Id`; malformed cursor, another account's cursor, `limit` < 1 or > 1,000, no id or more than 200 ids (repeats counted), an id that is not a GUID |
| 404 | — | `/api/sync/*` while `FORTUNA_SYNC_ENABLED` is off |

## 3. Server routes (server-only; the core build excludes `/api/sync`)

- `GET /api/server` gains `localCopies: boolean`.
- `GET /api/sync/changes?after={cursor}&limit={n}` (no `after`: from the start; `limit` default 500). R18's "never
  `410`" holds for the first page of a read from the start only: that page answers an ordinary cursor, and a later page
  read from it answers `410 cursor-expired` like any other when tombstones were removed in between →
  `{ "changes": [Change], "rates": [Rate], "cursor": string, "hasMore": boolean }`.
  - `Change = { "sequence": number, "resource": string, "id": string, "kind": "upsert"|"purge", "version": number,
    "record": object|null }` (`record` null for a purge; `version` is the sequence).
  - `Rate = { "baseCurrency": string, "quoteCurrency": string, "rateDate": "yyyy-MM-dd", "source":
    "published"|"manual", "rate": string }` (`rate` as an exact decimal string). Rates are upserts keyed by the
    first four fields.
- `GET /api/sync/records?ids={id},{id}…` (at most 200, so the request line stays under Kestrel's default 8 KB) →
  `{ "records": [Change] }`, one per id asked, in the order asked, a repeated id answered each time; an id the
  account doesn't have comes back as `kind: "purge"` with `version` 0 and `resource` null.
- The personal-data archive built by `POST /api/me/data-export` on an instance with local copies has
  `"syncCursor": string` and `"syncSequence": number` in its manifest: the account's cursor and its account sequence,
  both read before the archive was built.

## 4. Core replica operations (core-only, hand-written exports beside `fortuna_capabilities`)

The app calls them through its existing core envelope (`{token, route, query, body}` → status + `{data, messages,
errors, timestamp, success}`). fortuna-ui adds them to its route table by hand. Outside a local copy every one but
`start` and `vacancy` answers **409 `not-a-replica`** (`forget` clears leftovers instead, below).

| Symbol | Route | Auth | Body → data |
|---|---|---|---|
| `fortuna_replica_start` | `POST /api/replica/start` | none; refused 409 `core-not-empty` exactly when `vacancy` would not answer `null` (one shared rule): a core with a copy, a local account, a profile, records, or a row of a copy's outbox, conflicts, statements to recompute or ids to refresh | `{serverAddress, subject, deviceKey, archive: {fileName, contentType, content(base64)}}` → 202 `{jobId, token}`: the replica's identity exists from this call, and `token` is its session, used to poll the existing `GET /api/me/data-import/{jobId}`. A start that fails or is interrupted leaves the core as it was before the call (no records, no identity, no marker, no key), so it can be started again. On completion the core is a replica of that subject, its cursor is the manifest's `syncCursor`, every restored record's version is the manifest's `syncSequence`, and `import-jobs`/`imported-records` are skipped. |
| `fortuna_replica_open` | `POST /api/replica/open` | none | `{deviceKey}` → 200 `{token, expiresAt}`; 409 `not-a-replica` when the core holds no local copy (no marker), 401 on a wrong key. `deviceKey` is base64 of 32 bytes; the core keeps only its SHA-256. |
| `fortuna_replica_state` | `GET /api/replica` | token | → `{serverAddress, subject, cursor, pending, conflicts, missingAttachments, outboxTail: number, toRefresh: [string]}`. `outboxTail` is the highest outbox sequence this core's database ever assigned, kept across an end and a new start, or 0 when none ever was. It never goes down: sequences are `AUTOINCREMENT` and never reused, and a settle or a refuse doesn't lower it. A write anywhere on the copy raises it, so a reader that saw a tail and reads a greater one knows a write happened in between. `toRefresh` holds the ids a `refuse` answered that no `records` call has applied yet; the app fetches and applies them at the start of every cycle, so an interrupted refusal is finished later. |
| `fortuna_replica_outbox` | `GET /api/replica/outbox?limit={n}` | token | → `{entries: [Entry]}`, oldest first. `Entry = {sequence, replayId, method, route, query, body, upload: {fileName, contentType, content}|null, assignedIds, baseVersions: {<id>: version}, ifMatch: number|null, madeAt}`. `route` is the concrete path (ids filled in). `ifMatch` is the base version of the record the route targets, computed by the core; the app sends it as `If-Match` when it isn't null and never derives one itself. An `upload` is rebuilt by the app as `multipart/form-data` with the file in the field `File` (the API's field name for `POST /api/transactions/{id}/attachments`). |
| `fortuna_replica_settle` | `POST /api/replica/outbox/{sequence}/settle` | token | `{versions, purged, superseded, records}` → 200. The first three are the server's response headers; `records` is `[Change]` and holds the bodies of **observed ∪ (versions − {target, unsuperseded assigned ids})**, which the app read through `GET /api/sync/records?ids=` before settling (§2, R41): an observed id is in it even when it is one of the entry's unsuperseded assigned ids. Unknown keys and a `range` key are refused with 400 and change nothing. In one transaction, in this order: (1) superseded ids are rewritten (a superseded record is re-keyed to the server's id only as a fallback, when the settlement carries no body for it); (2) `records` are applied verbatim, each with its own `Change.version` and no outbox guard; (3) versions are stored and substituted into later entries' `baseVersions` (so their `ifMatch` moves too) only for the entry's target and its assigned ids the server did not supersede (the records this write created under the device's ids), never for ids in `records`, which are stored at their own `Change.version` and never substituted (R38a); any other versioned id keeps its `sync_version` and is not substituted (R38): a record the request changed besides its target, such as a card charge's statement or a transaction a reassignment or merge moved, takes a version only with its body in `records`, and a superseded record re-keyed without its body keeps the version it had; (4) purged ids are removed; (5) the entry's assigned ids that are neither versioned nor superseded are dropped. No id in `records` is substituted into later entries' base versions, so a queued edit made against the device's old body answers `412 changed-since` and becomes a conflict; a version without its body can only cause such a refusal, never an overwrite. The role map travels in the outbox entry (`Entry.assignedIds`), not in the write's response (spec §3.3). |
| `fortuna_replica_refuse` | `POST /api/replica/outbox/{sequence}/refuse` | token | `{status, code, message}` → 200 `{ids: [string]}`: moves the entry and every later entry naming one of its records (transitively) to the conflicts, and answers every id those entries touched or created; the app fetches them with `/api/sync/records` and applies them with `records`. |
| `fortuna_replica_records` | `POST /api/replica/records` | token | `{records: [Change]}` → 200. Verbatim apply; removes the applied ids from `toRefresh`; 409 `outbox-not-empty` if a pending entry names one of them, and then nothing is applied and the ids stay in `toRefresh`. At the cycle's start or after a refuse, that 409 means: go on to send, and retry the refresh once the entries naming them have settled or become conflicts (R39), so the outbox is never held behind its own refresh. |
| `fortuna_replica_changes` | `POST /api/replica/changes` | token | `{changes: [Change], rates: [Rate], cursor, hasMore}` → 200. Verbatim apply and cursor stored in one transaction; 409 `outbox-not-empty` while any entry is pending; on `hasMore: false` recomputes the statement offsets touched since the last catch-up. |
| `fortuna_replica_conflicts` | `GET /api/replica/conflicts` | token | → `{conflicts: [Conflict]}`, oldest first. `Conflict = Entry + {id, refusedAt, status, code, message, dependsOn: sequence|null}` |
| `fortuna_replica_discard` | `DELETE /api/replica/conflicts/{id}` | token | → 204. It is also the fallback after a Redo when `conflict_settle` fails. |
| `fortuna_replica_conflict_refused` | `PUT /api/replica/conflicts/{id}` | token | `{status, code, message}` → 204: a Redo refused again keeps the conflict with the new reason. |
| `fortuna_replica_attachments_missing` | `GET /api/replica/attachments/missing?limit={n}` | token | → `{ids: [string]}` attachments whose file isn't stored, newest first |
| `fortuna_replica_attachment_content` | `PUT /api/replica/attachments/{id}/content` | token | `{content(base64)}` → 204 |
| `fortuna_replica_end` | `POST /api/replica/end` | token | `{keep: boolean, discardPending?: boolean}` → 200 (a present `discardPending` that isn't a boolean answers 400, like `keep`). `keep: false` erases every record, the outbox, the conflicts, the replica marker and the key. With pending outbox entries, `keep: false` answers **409 `outbox-not-empty`** and changes nothing, unless `discardPending` is true (default false); conflicts don't count. `keep: true` is unchanged: it drops the outbox, the conflicts, the marker and the key, and leaves the records to the local account the app creates next with the existing `POST /api/local-accounts`, which then owns them. |
| `fortuna_replica_forget` | `POST /api/replica/forget` | none | `{}` → 200. Erases the copy exactly as `end` with `keep: false, discardPending: true` does: records, outbox, conflicts, marker and key hash. It is for a copy whose device key is lost, so it needs no token. Answers 409 `core-not-empty` while a start's import is pending or running. With no marker and no local account: for `leftovers` (what `vacancy` answers as `leftovers`) it clears them and answers 200: every profile is erased as `POST /api/me/erasure` does (jobs go, the audit trail stays with its `EraseUserCommand` row), and every other row `start` counts goes, so `vacancy` then answers `null`; for `keptData`, an empty core or a local account it answers 409 `not-a-replica` and touches nothing (kept data is the user's, opened by the local account created next). |
| `fortuna_replica_vacancy` | `GET /api/replica/vacancy` | none | `{}` → 200 `{holds: null \| "replica" \| "localAccount" \| "keptData" \| "leftovers"}`, the first that applies: `replica` when the core holds a copy (its marker), and 409 `core-not-empty` instead while a start's import is pending or running; `localAccount` when it holds a local account; `keptData` when it holds neither but exactly one profile, with or without records, and no outbox, conflict, statement-to-recompute or id-to-refresh row: what `end` with `keep: true` leaves and `POST /api/local-accounts` adopts, data the user chose to keep, never "nothing owns"; `leftovers` when it holds neither but any such row, more than one profile (an account created next would adopt none), or records with no single profile to adopt them; `null` when it holds no marker, local account, profile, record or such row. `start` refuses with 409 `core-not-empty` exactly when `vacancy` is not `null`: one shared predicate, profiles counted. 400 when the body is not JSON. The app asks it before it downloads the server's archive for a start. |
| `fortuna_replica_conflict_settle` | `POST /api/replica/conflicts/{id}/settle` | token | `{superseded, records}` → 204. Brings a successful Redo into the core, in one transaction: (1) each superseded device id is rewritten to the server's in every record, pending entry, other conflict and statement to recompute, exactly as settle's step 1; (2) `records` (`[Change]`) are applied verbatim at their own versions, with no outbox guard, their ids leave `toRefresh`, and nothing is substituted into any entry's base versions; (3) the conflict is removed. Unknown keys answer 400 and change nothing, and a record the core refuses answers 400 and changes nothing. An unknown conflict answers as `fortuna_replica_discard` does for one. The app reads `records` through `GET /api/sync/records?ids=` for every id in the answer's versions (or its range, expanded as for settle), purged and observed lists, `Fortuna-Superseded`'s server ids, and the conflict's target and assigned ids that the server didn't supersede. Because no version is substituted, a pending edit made before the Redo, against the old body, is still refused (412), as it must be; an edit made after the conflict settle has the Redo's body and version. |

After a Redo the server accepts, the app calls `conflict_settle` (not `discard`). Only when that fails does it fall back to `discard`, as before.

Notes on the operations above:

- Dependants are found by naming only (spec §3.5): `refuse` takes the later entries whose request, assigned ids,
  touched records or target name one of the refused entry's records. A later charge the core put into a refused
  statement is not a dependant; it is sent as it is, and its `statementId` is corrected by the feed.
- A statement's totals after `records` or a settle can briefly leave out the copy's pending local charges: both
  recompute it at once from the server's figures, which don't hold those charges yet, until the feed brings the
  statement back after the charges were sent.

In a local copy the core answers **409 `replica-server-only`** to: `/api/imports/*`, `/api/import-jobs/*`,
`/api/transactions/{id}/reconcile`, `POST /api/exchange-rates`, `POST /api/me/data-import` (its `GET` stays, for polling the start job), `/api/me/erasure`,
`/api/local-accounts/*`. Every other write it executes in a local copy adds an outbox entry in the same transaction.

A local copy's `GET /api/attachments/{id}` (and any route that serves an
attachment's file) answers **404 `attachment-not-downloaded`** for an attachment whose file isn't stored yet; the app
then fetches the file from the server, online only. The core's session lasts its configured lifetime: on a core 401
in a local copy the app reopens it with `fortuna_replica_open` and retries once, and never treats it as a server
sign-out.

Every transaction that writes to synced records, a background job's included, takes the account's counter row lock
first, before any other row lock; a PostgreSQL deadlock abort (`40P01`) is retried once.

**Taking a fresh copy** (after `410 cursor-expired`, or to repair one) happens only when the outbox is empty: the app
sends first and, while entries stay pending, keeps cycling instead. It downloads the server's archive completely
before it calls `end` with `keep: false` and `discardPending: false`, then calls `start` with it. A sign-out, turn-off or erasure the user confirmed passes `discardPending: true`.

**Ownership of shared files:** the server plan owns the `/api/sync` exclusion in `native/fortuna-core/build.rs`, the
header's "Deliberately unavailable" comment and the unavailable-route count, because it lands first and the core build
runs in its CI. The core plan doesn't edit them.
