# Fortuna native core

The native core is the in-process backend for Windows, Linux and Android installations (local mode). It is a
Rust `cdylib` with its own SQLite persistence layer, selected after the .NET NativeAOT feasibility
probe showed that EF Core 10 could not produce this library reliably. The ASP.NET Core API remains
the server and connected-mode backend; it is not linked into this library.

## Build and test

```bash
cargo test --manifest-path native/fortuna-core/Cargo.toml
cargo build --manifest-path native/fortuna-core/Cargo.toml --release
```

The build produces `libfortuna_core.so` on Linux and `fortuna_core.dll` on Windows. It also runs
`cbindgen`, which generates the committed [C header](fortuna-core/include/fortuna_core.h). To verify
that the published header has not drifted:

```bash
cargo build --manifest-path native/fortuna-core/Cargo.toml
git diff --exit-code -- native/fortuna-core/include/fortuna_core.h
```

CI runs the tests and publishes a native library plus the header for both supported platforms.

### Android

The Flutter app packages the core for Android as `libfortuna_core.so` in its `jniLibs`, for `arm64-v8a`
(devices) and `x86_64` (the emulator). `ci/native-android.sh` builds both with
[`cargo-ndk`](https://github.com/bbqsrc/cargo-ndk) (pinned) and the Android NDK r27c (downloaded and verified
against its checksum), for API level 24, linked for 16 KB pages (Android 15+ devices with 16 KB pages refuse a
library aligned to 4 KB). It then checks that each library exports `fortuna_capabilities` and that every `LOAD`
segment is aligned to 16 KB (`0x4000`):

```bash
ci/native-android.sh
ls native/fortuna-core/target/android/jniLibs/*/libfortuna_core.so
```

The `native-android` check runs it in the same Rust image as `native-build` and archives
`native/fortuna-core/target/android/jniLibs/**`. Outside that image you need `rustup`, `curl` and `unzip`.

### Web

In the browser the core is WebAssembly (`wasm32-unknown-unknown`, through `wasm-bindgen` 0.2.131) running in a
dedicated module worker, with its SQLite database in the origin's private file system (OPFS, through the `sahpool`
VFS of `sqlite-wasm-vfs`). It is the same core: `rusqlite` and every route are unchanged, the store keeps one
connection and runs jobs inline (single-connection mode), and no threads, `SharedArrayBuffer` or cross-origin
isolation headers are needed. [The web-core decision](../docs/superpowers/specs/2026-12-18-web-core-decision.md) has
why, and what each browser measured.

The web app serves three files under `core/`, and fetches them only in local mode:

| File | What it is |
| --- | --- |
| `core/worker.js` | The worker ([web/worker.js](fortuna-core/web/worker.js)): it loads the core and answers requests |
| `core/fortuna_core.js` | The `wasm-bindgen` bindings: `installOpfs()` and `call(symbol, request)` |
| `core/fortuna_core_bg.wasm` | The core, shrunk by `wasm-opt -Oz`: at most 2.5 MiB gzip -9 (NFR-29) |

Build them with `ci/native-web.sh build <out-dir>`. It installs what is missing, each tool at a pinned version: rustup
and Rust 1.101.0 where there is no rustup (its installer checked against its SHA-256), the `wasm32-unknown-unknown`
target, clang, lld and llvm through apt (which needs root), `wasm-bindgen-cli` and binaryen's `wasm-opt`. The Rust
image of the native checks has all it needs to run it:

```bash
docker run --rm --cpus 4 --memory 6g -v "$PWD:/src" -w /src rust:1.101.0-bookworm ci/native-web.sh build target/web
ls target/web    # worker.js fortuna_core.js fortuna_core_bg.wasm
```

It prints the module's size line (`fortuna_core_bg.wasm: <raw> bytes, gzip -9 <n> bytes (budget 2621440)`) and fails
over budget.

#### The worker protocol

The app posts one message per request, and the worker answers each with its `id`, one at a time:

| Message | Shape |
| --- | --- |
| Request | `{id: number, symbol: string, request: string}`: the C ABI symbol and its request JSON, as `dart:ffi` passes them |
| Reply | `{id, status: number, body: string}`: the core's status and response JSON |
| Failure | `{id, error: {kind, message}}`, `kind` one of `openElsewhere`, `storageUnavailable`, `crashed` |

The body stays a JSON **string**: it is never parsed in JavaScript, so an amount such as `123456789012345.6789` keeps
every digit until the app's own decoder reads it. The failures:

- **`openElsewhere`: one tab at a time.** OPFS's sync access handles are exclusive, so the worker holds the Web Lock
  `fortuna-core` for its whole life. A worker that cannot take it (another tab of the same origin holds the core)
  answers every request `openElsewhere` and never starts the core. Once the other tab closes, a new worker takes
  it.
- **`storageUnavailable`:** the browser has no Web Locks, or it refused OPFS (private browsing, storage turned off).
  Every request answers it.
- **`crashed`:** the core panicked, or its module did not load (a network failure while fetching `fortuna_core.js`
  or the wasm, most often). On this target a panic aborts, which traps the instance, so that request and every later
  one answer `crashed`, with the panic's (or the load failure's) message. The app terminates the worker, which
  releases the lock and the OPFS handles, and starts a new one, which loads the module and initializes again; every
  earlier commit is still there. A message
  that is not a request (no data, or a symbol or request that is not a string) is answered `crashed` with the message
  `bad request` too, but only for that message: the core goes on answering.

The worker installs OPFS once, before its first request. The app then calls `fortuna_initialize` with
`"databasePath": "fortuna.db"`, a name inside the OPFS pool. `PRAGMA journal_mode = WAL` has no effect there: SQLite
uses a rollback journal, and each commit is durable when its call returns.

#### The `native-web` check

`ci/native-web.sh check` is the `native-web` check of `yggdrasil.yml`, run in Playwright's image (1.66.1), with the same
`paths` as `native-build`:

1. the worker's protocol tests (`node --test native/fortuna-core/web/`);
2. a build with the `smoke-panic` feature, which adds `fortuna_smoke_panic`, a symbol that panics, reachable only
   through `call` (it is not a C export and never in the header; release builds never enable the feature);
3. the browser smoke test (`ci/native-web.sh smoke <dir>`, [web/smoke](fortuna-core/web/smoke/run.mjs)) on that
   build in Chromium, Firefox and WebKit. It checks that 20 transactions survive a reload, that a second tab gets
   `openElsewhere` while the first still answers, that a panic answers `crashed` and a new worker finds the data, and
   that `123456789012345.6789` comes back with every digit;
4. the build as shipped, without `smoke-panic`, and its size line.

```bash
ci-check native-web    # or: docker run --rm --cpus 4 --memory 6g -v "$PWD:/src" -w /src <the check's image> ci/native-web.sh check
```

The image's Playwright and [web/smoke/package-lock.json](fortuna-core/web/smoke/package-lock.json) must be the same
version. Playwright's WebKit is its Linux build, not Safari: check Safari on a device before a release.

## ABI contract

Every function except `fortuna_string_free` returns an HTTP-compatible numeric status and writes a
UTF-8 JSON response to `char **response_json`. Responses use the HTTP API's
`data`, `messages`, `errors`, `timestamp`, `success` envelope in that order. The caller owns no
returned allocation: it must pass every non-null response to `fortuna_string_free` exactly once,
including failure responses.

The caller must pass valid NUL-terminated UTF-8 for request strings and a valid response out pointer.
A null response out pointer returns `400` because no error body can safely be written. No Rust panic
is allowed to unwind across the boundary. Calls are safe from concurrent background threads; each
operation opens its own SQLite connection, while lifecycle changes and the hashed session registry
are synchronized.

| Function | Request JSON | Success |
| --- | --- | --- |
| `fortuna_initialize` | `{"databasePath":"/path/fortuna.db","localAuthEnabled":true,"tokenLifetimeSeconds":3600}` | `200` |
| `fortuna_shutdown` | `{}` | `200` |
| `fortuna_version` | `{}` | `200` |
| `fortuna_health` | `{}` | `200` after initialization |
| `fortuna_capabilities` | `{}` | `200`; initialization is not required |
| `fortuna_api_local_accounts_authenticate` | HTTP authentication body: `{"name":"...","secret":"..."}` | `200` |
| `fortuna_api_accounts_get_by_id` | `{"token":"...","id":"uuid","includeDeleted":false}` | `200` |
| `fortuna_replica_state` | `{"token":"..."}` | `200` |
| `fortuna_replica_start` | `{"body":{"serverAddress":"...","subject":"...","deviceKey":"<base64, 32 bytes>","archive":{"fileName":"...","contentType":"...","content":"<base64>"}}}` (no token) | `202` `{jobId, token}` |
| `fortuna_replica_open` | `{"body":{"deviceKey":"<base64, 32 bytes>"}}` (no token) | `200` `{token, expiresAt}` |
| `fortuna_replica_outbox` | `{"token":"...","query":{"limit":100}}` | `200` `{entries}` |
| `fortuna_replica_changes` | `{"token":"...","body":{"changes":[...],"rates":[...],"cursor":"...","hasMore":false}}` | `200` |
| `fortuna_replica_records` | `{"token":"...","body":{"records":[...]}}` | `200` |
| `fortuna_replica_settle` | `{"token":"...","route":{"sequence":3},"body":{"versions":{},"purged":[],"superseded":{},"records":[]}}` | `200` |
| `fortuna_replica_refuse` | `{"token":"...","route":{"sequence":3},"body":{"status":412,"code":"...","message":"..."}}` | `200` `{ids}` |
| `fortuna_replica_conflicts` | `{"token":"..."}` | `200` `{conflicts}` |
| `fortuna_replica_discard` | `{"token":"...","route":{"id":"uuid"}}` | `204` |
| `fortuna_replica_conflict_refused` | `{"token":"...","route":{"id":"uuid"},"body":{"status":409,"code":"...","message":"..."}}` | `204` |
| `fortuna_replica_conflict_settle` | `{"token":"...","route":{"id":"uuid"},"body":{"superseded":{},"records":[]}}` | `204` |
| `fortuna_replica_attachments_missing` | `{"token":"...","query":{"limit":100}}` | `200` `{ids}` |
| `fortuna_replica_attachment_content` | `{"token":"...","route":{"id":"uuid"},"body":{"content":"<base64>"}}` | `204` |
| `fortuna_replica_end` | `{"token":"...","body":{"keep":true}}` (`keep:false` also takes `"discardPending":true`) | `200` |
| `fortuna_replica_forget` | `{}` (no token) | `200` |
| `fortuna_replica_vacancy` | `{}` (no token) | `200` `{holds}` |

The `fortuna_replica_*` exports are core-only (see Local copies): they are not in `fortuna_capabilities`.

The header additionally contains 118 concrete route functions generated from the checked-in OpenAPI
contract. Their deterministic names end in the lowercase HTTP method; for example,
`fortuna_api_transactions_by_id_put` mirrors `PUT /api/transactions/{id}`. An authenticated call
wraps transport metadata while leaving the HTTP body unchanged:

```json
{
  "token": "opaque-local-token",
  "route": { "id": "00000000-0000-0000-0000-000000000000" },
  "query": { "includeDeleted": false },
  "body": { "name": "Updated name" }
}
```

`fortuna_capabilities` is the machine-readable registry. Its `operations` list gives each implemented
function's symbol, method, path, area and `longRunning` flag, and `unavailable` explains why
connected identity, administrator-only user erasure, Pluggy, remote rate synchronization and
HTTP-host health routes are not exported at all.

### Routes not implemented offline

Every eligible route has an export, and the native core implements all of them (#200). A route it
did not implement would answer `FORTUNA_STATUS_NOT_IMPLEMENTED` (`501`) with a failure envelope
whose error names the route and the reason, before and after initialization alike, and do no work.
`fortuna_capabilities` would list it under `notImplemented` (same fields as `operations`, plus
`reason`) instead of `operations`; that list is empty today, and the generated header says so.

Earlier versions answered unimplemented routes with a success while doing nothing: imports and exports returned
`202` and marked their job completed without parsing or rendering anything, and the rest stored the
request as one generic record. Schema migration 5 marks every such import and export job failed with
the reason, so a client shows that the file was never imported. The generic records are kept and
are part of the personal data archive.

Those jobs can still be read through `GET /api/import-jobs` and `GET /api/exports/{id}`. Their files
were not kept, so retrying one answers `409`.

### Excel imports ported from the HTTP API

`POST /api/imports/excel` (UC-59), `GET /api/import-jobs`, `GET /api/import-jobs/{id}`, its `records`
(UC-61, UC-63) and `POST /api/import-jobs/{id}/retry` (UC-62) follow the HTTP host's validator, command
handlers, `ExcelWorkbookParser`, `ExcelImportJobHandler`, `EfExcelImportStore` and import-job queries:

- **Request:** the HTTP form's fields as JSON (`targetId`, `targetType`, `dateColumn`, `amountColumn`,
  `directionColumn`, `descriptionColumn`, `categoryColumn`, `externalIdColumn`,
  `createMissingCategories`), with `fileName` and the workbook as base64 in `content` in place of
  `File`. Up to 10 MiB, as `FORTUNA_EXCEL_IMPORT_MAX_BYTES` defaults. The header is checked at
  once, and the import is queued (`202`) and processed by a worker.
- **Rows:** the first sheet's first used row names the columns. A date cell or serial number is a
  date; text is read day first when it has a slash, else month first. A number cell is an amount;
  text with a comma is read the pt-BR way first. Directions take the parser's English and
  Portuguese words, or `1` and `2`.
- **Outcomes:** every row is stored as an imported record, `Imported`, `Duplicate` or `Rejected`
  with the parser's reason. A duplicate has the date, the stored amount and the target of a
  transaction that existed before the import, and its external id when the row has one, or
  repeats a row of the same file. An amount beyond `numeric(19,4)` fails the whole import and
  keeps nothing.
- **Transactions:** an imported row becomes a reconciled transaction marked as imported from
  Excel. A missing category is created when asked, else the row goes to `Uncategorized`. A card
  charge joins its billing cycle's statement, the next open one when that cycle is settled.
- **Jobs:** schema migration 8 keeps each import's file beside its job, so a failed job can be
  retried. A job's counts come from its records. The list filters by `sourceType` and `status`
  and sorts as the HTTP host does.

The core reads the workbook with `calamine`. Text cells follow the parser's own rules. The HTTP host
first converts a cell with ClosedXML, which in its invariant culture reads a text `12,50` as `1250`.
Cell text in `rawPayload` is written as ClosedXML's defaults write it (`1/10/2026`, `TRUE`, `1E+15`).

### PDF invoice imports ported from the HTTP API

`POST /api/imports/pdf` (UC-60) follows the HTTP host's validator, command handler,
`NubankPdfInvoiceParser`, `PdfInvoiceImportJobHandler` and
`EfPdfInvoiceImportStore`. Its job is read, listed and retried like an Excel import's, with
`sourceType` `4` and the invoice's period once it has been read.

- **Request:** `creditCardId`, `fileName` and the invoice as base64 in `content`. Up to 20 MiB, as
  `FORTUNA_PDF_IMPORT_MAX_BYTES` defaults, starting with `%PDF-`. A missing card answers `404`, a
  deleted one `409`.
- **Reading:** the text layer's words are grouped into lines by their baselines, top to bottom and
  left to right, page by page. A PDF without one fails with the OCR message. The Nubank layout's
  header, summary and lines are read with the parser's patterns, and an invoice whose lines do not
  add up to its amount due fails with both figures.
- **Applying:** in one store transaction, on the card, as the host does.
  - **Statement:** the invoice takes the statement of its period, created when missing. It receives
    the summary and closes.
  - **Late invoice:** when that statement is settled, the lines arrive late on the next open
    statement instead, and the summary is left alone.
  - **Lines:** each line becomes a reconciled `Uncategorized` transaction, with its foreign
    currency details.
  - **Installments:** an installment purchase joins its plan, or starts one.
  - **Payments:** a payment is on no statement. Payments matching the invoice's and the previous
    closed statement's figures settle that statement.
  - **Duplicates:** a line already imported on the card is a `Duplicate` record, identified as the
    host identifies it (`nubank:<period end>:<sequence>:<hash>`).
- **Failures:** a summary that does not reconcile, a due date before the period's end, a zero line,
  an unsupported currency or a card deleted meanwhile fails the job with the host's message and
  keeps nothing.

The core reads the PDF with `lopdf` and its own small text extractor, not PdfPig. A word's baseline
places it, where PdfPig uses its glyphs' bounding boxes. A font without a `Widths` array is assumed
500 units a glyph wide. Text-layer PDFs as the bank issues them read alike; an unusual layout may
group words differently than over HTTP.

### Reconciliation ported from the HTTP API

`POST /api/transactions/{id}/reconcile` (UC-40) follows the HTTP host's validator, command handler
and `EfTransactionStore.ReconcileAsync`:

- **Reconciling:** the body names an import job and one of its records (`importJobId`,
  `importedRecordId`, the number the transaction reads give). The record must be the owner's, not
  rejected, with an amount and a date, and not matched to another transaction, deleted or not.
  The transaction then carries the record's job, amount and date.
- **Unreconciling:** `{"unreconcile": true}`, with no references, frees the record.
- **Refusals:** a transaction already reconciled, or not reconciled when undoing, answers `409`,
  as does one on a settled statement. A record matched elsewhere answers `409` and names the other
  transaction in `messages`.
- **Answer:** the transaction's figures, with the match and whether it differs from the record by
  more than a cent or a day (the HTTP host's default tolerances).

An imported record's `transactionId`, in `GET /api/import-jobs/{id}/records`, is the transaction
reconciled with it, as over HTTP: an import's own transactions until they are unreconciled.

A transaction's `sourceType` is `1` (Manual) unless an import stored it, and its import fields
(`sourceType`, `isReconciled`, `importJobId`, `importedRecordId`, `importedAmount`,
`importedOccurredOn`) are set only by an import or a reconciliation: a client's are dropped from a
create or an update, as the HTTP API binds none of them. Schema migration 9 marks, once, the
transactions earlier versions stored without a source as manual, keeping their timestamps.

### Transfers ported from the HTTP API

Transfers between the owner's own accounts (UC-34, UC-35) follow `RecordTransferCommandHandler` and the
transfer cascade of the HTTP host's transaction store, with its validation messages and statuses:

- A transfer is two transactions in the owner's root `Transfers` category, created on first use: an expense
  on the origin and an earning on the destination. They are stored together with the `transfers` record
  that pairs them, or not at all. Each leg answers `isTransfer: true`.
- Between currencies, the inbound leg is converted at the latest rate on or before the transfer date and
  rounded to the destination's minor units. It records the original amount, currency, rate and rate
  date. With no rate the transfer is refused with `409`.
- Legs move both balances but are left out of the income and expense totals of `GET /api/transactions`.
- Deleting, restoring or permanently deleting either leg, or the transfer, does the same to the other
  leg and the transfer. A transfer left half-deleted is deleted whole.
- A leg's update may change only its description, category and tags (`400` otherwise).
- A transfer whose destination is a statement pays it, as settling the statement does (below).

### Table reports ported from the HTTP API

`POST /api/reports/table` (UC-67) follows the HTTP host's validator, query handler and
`EfTableReportReader`:

- **Record sets:** the same 18, with the same columns and joins and the same live rules. A
  transaction's account, card and category must be live, and a statement's card, a movement's
  investment and an attachment's transaction too.
- **Filters:** each column type takes the reader's operators (`eq`, `ne`, `gt`, `gte`, `lt`,
  `lte`, `contains`, `startsWith`, `endsWith`). Values are parsed as the reader parses them. Text
  patterns ignore case, and a null cell matches no filter.
- **Sorts:** the requested sorts, else the set's default order, then the id. Nulls sort last
  ascending and first descending, as in PostgreSQL. Text compares case-insensitively, then
  ordinally, where PostgreSQL applies its collation.
- **Totals:**
  - Integer and plain decimal columns are summed.
  - Money columns are summed per currency and figure date, each converted to the display
    currency. Balances and limits have no date and convert at today's rate.
  - A set with no matching rows has no totals.
- **Statement figures:** a statement's purchase total and amount due come from its live charges,
  as the statement routes compute them.

### Data-set exports ported from the HTTP API

`POST /api/exports` (UC-73) follows the HTTP host's validator, command handler, `DataExportBuilder`
and `DataExportRenderer`:

- **Rows and totals:** the table report's reader, with every matching row. A money column brings
  its `currencyCode` column along. Without a display currency the totals are per column and
  currency. With one, each column is converted, rounded to the currency's minor units, and left
  empty when a rate is missing.
- **CSV:** UTF-8 with a byte-order mark and the locale's list separator. Text starting with `=`,
  `+`, `-`, `@`, a tab or a carriage return is prefixed with `'`, so a spreadsheet does not run it
  as a formula.
- **xlsx:** one sheet named `Export`, every cell as text, the totals below a blank row.
- **PDF:** a title, the header and one line per row, then the totals: 55 lines a page in Helvetica,
  each cut at 115 characters, and characters outside Latin-1 written as `?`.
- **Locale:** numbers, dates and times are written for `pt-BR` (the default), `pt-PT`, `en-US`,
  `en-GB`, `es-ES`, `fr-FR`, `de-DE` or `it-IT`. Any other locale is refused, where the HTTP host
  accepts every specific .NET culture and defaults to `FORTUNA_LOCALE`.
- **Delivery:** always direct, with the file as base64 in `data.content` beside `fileName` and
  `contentType`. The HTTP host answers with the file itself, and queues an export of more than
  `FORTUNA_EXPORT_SYNC_THRESHOLD_ROWS` rows (`202`).

### Aggregation and drill-down ported from the HTTP API

`GET /api/reports/aggregate` (UC-68) and `GET /api/reports/drill-down` (UC-69) follow the HTTP
host's validators and query handlers, and its aggregation reader:

- **Aggregation:** live, non-transfer transactions in the range, after the filters, are summed per
  bucket of the dimension and per currency and date, each converted at its date.
  - Dimensions: a period (every period in the range, empty ones included, weeks from Monday),
    a category (or its root category), an account, a card, a counterparty ("No counterparty"
    included), or a tag (one row per live tag).
  - Shares are taken of the absolute totals once every bucket converts. The range's maximum is
    the HTTP default, 366 days.
- **Drill-down:** a bucket's key opens into its one transaction; or into the next period, or the
  dimension asked for; or into its transactions, newest first, by page. Records added or changed
  since the key was issued are flagged.
- **Keys:** the HTTP host protects a drill-down key with ASP.NET Data Protection. The core signs
  it with HMAC-SHA256 under a secret each process draws at random. Its payload is readable but
  cannot be altered, and it expires after 15 minutes or when the app restarts.

### Net position and projections ported from the HTTP API

`GET /api/reports/net-position` (UC-70), `GET /api/projections/cash-flow` (UC-71) and
`GET /api/projections/commitments` (UC-72) follow the HTTP host's readers and query handlers, with
its `FigureConverter`:

- **Net position:** each currency nets its live accounts' balances and investments' positions, less
  what its live cards owe, on the as-of date. It is converted at that date's rate. Investments and
  cards created later are left out.
- **Cash flow:** today's balances roll forward period by period (daily, weekly or monthly):
  - projected: recurring occurrences not yet materialized;
  - committed: future installments, and closed statements on their due date (or tomorrow when
    overdue);
  - estimated, when asked: the daily average of up to 90 days of history, needing at least 30.
  Each flow converts at its own date. A flow without a rate is left out and reported.
- **Commitments:** future installments on open statements and closed statements with an amount due,
  due by the horizon, each converted at its due date, overdue ones first, with monthly totals.
- The horizon's maximum is the HTTP host's default, 366 days: the native core has no
  `FORTUNA_PROJECTION_MAX_HORIZON_DAYS`.

### Budget consumption and goal progress ported from the HTTP API

`GET /api/budgets/{id}/consumption` (UC-49) and `GET /api/goals/{id}/progress` (UC-51) follow the HTTP
host's `EfBudgetStore` and `EfGoalStore`:

- **Budget periods:** a budget's period counts both bounds from its anchor. A requested date before
  the anchor answers the "precedes the budget's start" detail.
- **Consumption:** the live expenses of the budget's categories (and their live descendants when
  asked) in the period are summed per currency and day. Transfer legs are left out. Each sum is
  converted at its day's rate and grouped by currency and rate.
- **Goal progress:** a goal adds its live accounts' balances and its live investments' positions on
  today, each converted at today's rate. A position is the latest valuation plus the movements
  after it. Deleted resources are listed but excluded.
- **Unconverted figures:** a figure left unconverted leaves no total and adds the partial-conversion
  message.
- A transaction stored without a currency counts in its account's or card's currency, as the HTTP
  host records it.

### Recurring materialization ported from the HTTP API

`POST /api/recurring-transactions/materialize` (UC-38) follows the HTTP host's
`EfRecurringTransactionStore.MaterializeAsync`:

- Every live rule that has started records each occurrence due through today, from the day after its
  `lastMaterializedOn` marker, oldest rule first. Each occurrence carries `recurringTransactionId`
  and is never recorded twice, and the marker only moves forward.
- An occurrence with an imported twin (same target, direction, amount and date) is
  `isPossibleDuplicate`. A card occurrence is assigned to its statement.
- A rule whose account, card or category is deleted is skipped with the reason.
- Clients can't set `lastMaterializedOn`, `recurringTransactionId` or `isPossibleDuplicate`.
- One difference: the run is one store transaction, so a store failure answers `500` and records
  nothing, where the HTTP host reports the failed occurrence and goes on (UC-38 AF-04). The next run
  starts again from the same markers.

### Installment plans ported from the HTTP API

Installment plans (UC-36) follow the HTTP host's `RecordInstallmentPlanCommandHandler`,
`InstallmentPlan.TrySplit` and `EfInstallmentPlanStore`:

- A purchase is split into card charges that add up to its total. The first one takes the
  rounding remainder.
- Each charge falls in the billing cycle after the previous one, on the purchase's day of the
  month, clamped to that cycle. Each is assigned to its cycle's statement, late-arriving after a
  settled one.
- In another currency the total is converted at the purchase date's rate, and each installment
  keeps its share of the original amount.
- Installments carry `installmentPlanId` and `installmentNumber`. One is deleted, restored or
  erased only with the whole plan, and keeps its amount, direction and date (`400` otherwise).
- A plan with an installment in a settled statement is frozen (`409`).

### Credit-card statements ported from the HTTP API

Statements (UC-20 … UC-23) follow the HTTP host's `BillingCycle`, `CreditCardStatementResolver` and
`EfCreditCardStatementStore`:

- Every card charge belongs to the statement of its billing cycle (`statementId`). The statement is
  created open on first use. A charge dated in a settled cycle goes to the next open statement and is
  marked `isLateArriving`. Changing a charge's date to another cycle moves it there.
- A statement's purchase total is computed from its live charges (expenses less earnings), and its
  amount due adds the previous balance.
- `POST /api/statements/{id}/close` closes an open statement. `POST /api/statements/{id}/settle`, or a
  transfer to the statement, pays a closed one with a transfer from an account, converted across
  currencies at the latest rate. What is left unpaid becomes the previous balance of the next
  statement that is not settled.
- A settled statement is frozen: its charges and its payment can't be repriced, moved, deleted or
  restored (`409`).
- Schema migration 7 assigns the card charges that earlier versions stored to their statements, once,
  keeping their timestamps.

### Classification rules ported from the HTTP API

Category reassignment (`POST /api/categories/{id}/reassign`), counterparty merging
(`POST /api/counterparties/{id}/merge`) and category suggestion
(`GET /api/counterparties/{id}/suggested-category`) apply the HTTP API's rules, messages and statuses.
They rely on the counterparty a transaction names: creating or updating a transaction or a
recurring rule with a `counterparty` name links it, by `counterpartyId`, to the owner's live
counterparty with the same trimmed, case-insensitive name, creating one when none exists. A blank
name clears the link; a name over 200 characters is refused. Schema migration 6 links, once, the transactions and
rules earlier versions stored with the name only, keeping their timestamps.

Personal-data portability is implemented inside the native boundary rather than delegated to the
hosted API. `POST /api/me/data-export` snapshots owner-keyed native records into an expiring ZIP,
stores the blob beside its native job, and returns immediately. The job route returns its ZIP as
base64 in the C ABI envelope. The archive contains a manifest, JSON data and schemas, real attachment
bytes when present, invariant decimal strings and redacted imported payloads; credential and recovery
tables are never read by the builder.

`POST /api/me/data-import` restores such an archive (written by the core or by the hosted API) into the
local database. The archive travels as base64 in the JSON body's `content`, with `mode` `empty` or
`replace`; the route answers `202` with a job read at `GET /api/me/data-import/{jobId}`. `empty` on a
database that holds records answers `409`, and an archive over the limit answers `413`
(`FORTUNA_STATUS_PAYLOAD_TOO_LARGE`): 512 MiB on desktop hosts and 128 MiB in the web core, whose wasm
memory never shrinks, and on Android, whose low-memory killer stops an app long before. An archive whose
parts count more than 500 000 records, or a part holding more records than its manifest count, is refused
before what is past the count is parsed, and so is a manifest over 16 MiB or a record over 1 MiB; invalid base64 in `content` answers `400`, and a `replace` while
another import or a data export of the account is pending or running answers `409`. A delete for good
(`/hard`) follows the API's plan: the soft-deleted records only the record holds up go with it, and a live
referrer, a budget, a goal or a recurring transaction answers `409`, so the core's archives never hold a
dangling reference. The archive is held in memory only, so an import interrupted when
the process stops is failed as "interrupted" and is not run again; the account is unchanged, and the
person imports again.

Local tokens are opaque, are stored only as SHA-256 hashes, expire at the configured lifetime, and
are invalidated at shutdown. Credential-bearing request copies are zeroized and never logged.

On the web this wiping (NFR-33) is best-effort: it covers the core's own copies only. The request
reaches the core as a JavaScript string, and the app's Dart and JavaScript copies of it can never be
wiped. wasm-bindgen copies it into linear memory, and when it holds non-ASCII characters it grows
that buffer by reallocating, which leaves an earlier, unwiped copy in freed wasm memory. The core
wipes the string it is handed once the export has read it (`call` in `src/web.rs`).

### Local copies

A core can hold a local copy of one server account (UC-96 … UC-99), the app's offline mode against a server
with `FORTUNA_SYNC_ENABLED`. The `fortuna_replica_*` exports are core-only: not in `fortuna_capabilities`,
not generated, and described in full in the header's doc comments. Core schema version 11.

- **Marker and start.** A `native_replica` row is the marker (server address, subject, cursor, the device key's
  hash). `fortuna_replica_start` makes an empty core a copy of the account in a personal-data archive written by a
  sync-enabled server (its manifest has `syncCursor` and `syncSequence`); restored records take the manifest's
  `syncSequence` as their version. Only where `fortuna_replica_vacancy` answers `null`, else
  `409 core-not-empty`; an archive over the data-import size limit answers `413` before it is read, and one that
  isn't a local-copy archive is refused with `400` at the call. A start that fails later is undone and its poll
  (`GET /api/me/data-import/{jobId}`, with the token the start answered) then answers `404`. The start keeps one
  data-import audit row. Without a marker, every other replica export but `fortuna_replica_vacancy` answers
  `409 not-a-replica`, except that `fortuna_replica_forget` clears leftovers instead (below).
- **Vacancy.** `fortuna_replica_vacancy` (no token) answers what the core holds before a start, by the start's own
  rule: `{"holds": "replica" | "localAccount" | "keptData" | "leftovers" | null}`, the first that applies. With no
  marker and no local account, `keptData` is exactly one profile, with or without records, and no row of a copy's
  outbox, conflicts, statements to recompute or ids to refresh: what `end` with `keep: true` leaves, which the local
  account created next adopts. `leftovers` is any such row, more than one profile, or records with no single
  profile to adopt them: no account here can open them. `null` (no profile, record or such row) is the only answer
  for which a start is not refused as `core-not-empty`. `409 core-not-empty`
  while a start's import still runs, `400` when the request is not JSON.
- **Device key.** The base64 of 32 bytes the app keeps; only its SHA-256 is stored, and the key and the request
  copy are zeroized and never logged. `fortuna_replica_open` gives a new session for it (`401` for another key); on
  a core `401` the app reopens and retries once, never treating it as a server sign-out.
- **Outbox.** Every write the core executes in a copy adds an entry, in the write's transaction: `sequence`,
  `replayId`, `method`, the concrete `route`, `query`, `body`, an attachment `upload`, `assignedIds` (role to id,
  from the shared `sync-roles.json` fixture, which a test on each side compares with the server's), `baseVersions`
  (the target's version, `0` when this device created it and it is not settled yet), `ifMatch` (the target's base
  version when listed, or null) and `madeAt`. Reads, conversions, exports, report tables and the personal-data
  archive add none, and nothing a replica export writes adds an outbox or audit entry.
- **Catching up.** `fortuna_replica_changes` applies a page of `GET /api/sync/changes` verbatim and stores the
  cursor; `fortuna_replica_records` applies records read by id. Both refuse with `409 outbox-not-empty` while a
  write waits for the server (for `records`, only one that names one of its ids, and the ids stay in `toRefresh`:
  the app sends first and refreshes them once those entries settled or became conflicts).
- **Settling.** `fortuna_replica_settle` takes the server's `Fortuna-Versions` and `Fortuna-Superseded` answers as
  `{versions, purged, superseded, records}`: superseded ids are rewritten, `records` applied, versions stored and
  substituted into later entries' base versions, purged ids removed. It takes a version without its body only for
  the entry's target and the records the write created under the device's ids (its unsuperseded assigned ids);
  every other record the server versions (superseded server records, a charge's statement, what a reassignment or
  merge moved) keeps its version unless the app passes its body in `records`. The app reads, with
  `GET /api/sync/records`, the bodies of **observed ∪ (versions − {target, unsuperseded assigned ids})** and
  passes them as `records` (R41): an observed id that is also an assigned id (a repeat's record, or one a later
  write took in a crash-rule answer) is in it, because the settlement has no `observed` key and the core would
  otherwise take that id for one this write created. Ids in `records` are stored at their own version and never
  substituted (R38a), so an edit queued against the old body is refused by the server (`412 changed-since`),
  never applied over a body this device has not seen.
- **Conflicts.** `fortuna_replica_refuse` moves the refused entry and every later entry that names or touched its
  records to the conflicts (a dependant: code `depends-on-refused-change`) and answers the ids to read again, kept in
  the state's `toRefresh`. `fortuna_replica_conflicts` lists them, `fortuna_replica_discard` removes one and
  `fortuna_replica_conflict_refused` records a Redo the server refused again. `fortuna_replica_conflict_settle`
  brings a Redo the server accepted into the copy, in one transaction: the superseded device ids are rewritten as
  settle's step 1 does, `records` are applied verbatim at their own versions (no outbox guard; they leave
  `toRefresh`) and the conflict is removed. It substitutes no base version, so an edit queued against the old body
  is still refused (`412`). Any key but `superseded` and `records` answers `400`, an unknown conflict `404`, as
  `fortuna_replica_discard` does.
- **Attachments.** `GET /api/attachments/{id}` answers `404 attachment-not-downloaded` while the file isn't on the
  device; `fortuna_replica_attachments_missing` lists those and `fortuna_replica_attachment_content` stores one.
- **Server-only routes.** In a copy these answer `409 replica-server-only` without work: `/api/imports/*`,
  `/api/import-jobs/*`, `POST /api/transactions/{id}/reconcile`, `POST /api/exchange-rates`,
  `POST /api/me/data-import`, `POST /api/me/erasure`, `/api/local-accounts/*` (15 routes, and the hand-written
  authenticate export). `GET /api/me/data-import/{jobId}` stays open, to poll the start.
- **Ending.** `fortuna_replica_end` removes the outbox, the conflicts and the marker. `keep: false` then erases the
  owner as `POST /api/me/erasure` does (the audit trail and erasure's `EraseUserCommand` row stay); `keep: true`
  leaves the records, now unversioned, and a local account created afterwards owns them. `409 core-not-empty`
  while the start's import still runs. `keep: false` with entries in the outbox answers `409 outbox-not-empty` and
  changes nothing unless `discardPending` is true (conflicts don't count); a `discardPending` that is present and
  not a boolean answers `400`. `fortuna_replica_forget` erases the copy
  as `keep: false, discardPending: true` does, without a token (for a lost device key): it takes the owner from the
  marker; `400` when the request is not JSON, `409 core-not-empty` while the start's import still runs. With no
  marker and no local account but leftovers, it clears them instead: every profile is erased as
  `POST /api/me/erasure` does (the audit trail and erasure's row stay) and the other rows a start counts go. Kept
  data, a local account or an empty core answer `409 not-a-replica`, and nothing is touched.

## Persistence boundary

The native core owns tables prefixed `native_` and applies idempotent SQLite migrations during
initialization. It does not use EF migrations or the .NET domain/application assemblies. Monetary
amounts retain their decimal JSON lexemes in SQLite `TEXT` documents and are parsed with arbitrary
precision, never through binary floating point. The schema contains local profiles, credential and
recovery-code hashes, owner-keyed offline records, append-only audit entries and monitorable
operation jobs, and expiring personal-archive blobs. Every record query includes the authenticated owner identifier even though a desktop
installation normally has only one local user. Audit rows carry a separate random subject reference;
confirmed owner erasure deletes its mapping and all identity/record/job rows atomically while leaving
the now-unlinkable audit facts intact.
