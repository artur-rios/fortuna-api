# Changelog

All notable changes to the Fortuna API are recorded in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed

- The Compose file no longer marks `DB_USER` and `DB_PASSWORD` as required in the fallback it assembles when
  `FORTUNA_DATA_CONNECTIONSTRING` is not set, so yggdrasil's `ygg setup` stops listing them as missing where the
  connection string is set. Set them when the connection string is not.

### Fixed

- CONTRIBUTING.md and the README describe how a release is made now: Jenkins deploys the `release/x.y.z → main` pull
  request to production once its checks pass and the owner clicks **Deploy**, then merges it, tags it and publishes the
  release on the git server with that version's changelog section as its notes. They said that Jenkins waited for
  GitHub checks, created a GitHub release and deleted the release branch, and named GitHub rulesets and
  `github/rulesets.py` for the branch rules, which yggdrasil's `scripts/rules.py` applies on the git server.
- The README names 4.7.0 as the latest release, where it said that 1.0.0 was released, and its roadmap links the
  milestones on the git server, with `M-02` at its 17 closed issues. It no longer lists native routes that answer
  `501`: the native core implements every route it exports.
- The Operations & Infrastructure Document counts four native checks (`native-msrv`, `native-build`, `native-android`
  and `native-web`), where it said three and left `native-android` out of the table. The stages of `test`,
  `native-build` and `native-web` follow their scripts under `ci/`: every test runs once, each test project in a
  process of its own, where the document described a unit pass before a functional one.

## [4.7.0] - 2026-12-23

### Added

- `FORTUNA_CLOUDFLARE_PROXIED`: behind Cloudflare, the caller is the visitor Cloudflare reports, the entry of
  `X-Forwarded-For` before Cloudflare's own address, as heimdall-api, moneta-api and mosaic-api read it. Before, every
  visitor was counted as the Cloudflare address that served them, which unrelated visitors share, by the rate limits,
  in the request log, and in the address named to Heimdall with the caller key.

## [4.6.1] - 2026-12-22

### Fixed

- The Docker image's compose file now hands the container the local copy and billing settings
  (`FORTUNA_SYNC_ENABLED`, `FORTUNA_SYNC_TOMBSTONE_DAYS`, `FORTUNA_SYNC_RECEIPT_DAYS`, `FORTUNA_PAYMENTS_ENABLED`,
  `FORTUNA_SUBSCRIPTION_*`, `FORTUNA_HERMES_*` and `FORTUNA_MONETA_*`). In 4.6.0 it left them out, so a deployed
  instance ran with local copies and payments off whatever its env file said.

## [4.6.0] - 2026-12-22

### Added

- Plans and billing through Moneta on a hosted instance, behind `FORTUNA_PAYMENTS_ENABLED` (off by default: nothing
  is gated and every billing route but `GET /api/server` answers `404`; UC-83 … UC-91).
  - **Plans:** `Sync` and `SyncOpenFinance` (1 GiB of attachments; 0 and 5 connections). `GET /api/server`
    answers whether payments are on and, if so, the plans and their prices from Moneta's catalogue.
  - **Subscription:** `GET /api/subscription`, `POST /api/subscription/checkout`, `/change`, `/cancellation` and
    `/portal` read, start, change and cancel it, and open Moneta's customer area.
  - **Moneta's events:** `POST /api/billing/{provider}/webhook` applies the signed events to the subscription
    and its ledger. A second paid subscription that goes live while one is live (two checkouts paid at once) never
    replaces it: it is recorded, not applied, and logged at Error for the owner to refund or cancel at Moneta,
    unless Moneta says the one held was already cancelled. A live event on a price that maps to no plan is logged at
    Error too.
  - **Gates:** a user without a subscription, with an unpaid one, or past a plan's limit is refused with the codes
    `subscription-required`, `open-finance-required`, `payment-overdue`, `connection-limit`, `attachment-quota`
    and `billing-unavailable`; the checkout, change and cancellation answer `subscription-exists`,
    `no-paid-subscription` and `paid-subscription-live`. Retrying a failed Pluggy synchronization
    (`POST /api/import-jobs/{id}/retry`) is refused as `/sync` is, and a synchronization queued before a suspension
    or a move to a plan without Open Finance fails with that reason.
  - **Cancellation:** a cancellation Moneta refuses because it already cancelled the subscription (an end event
    Fortuna missed) ends it here and answers `202` with that date.
  - **Grants:** an administrator lists the users with their subscriptions (`GET /api/users`) and grants a plan to a
    user or removes it (`PUT` and `DELETE /api/users/{id}/grant`). A grant keeps the Moneta customer, so a past
    payer still opens the customer area.
  - **Daily run:** ends subscriptions, warns by email before the deletion, deletes the data of a subscription
    ended for the retention period, and removes the user's Pluggy items. It asks Moneta about every live paid
    subscription a day past its period end, and a subscription it ends on Moneta's word is not resumed by an older
    event that arrives late.
  - **Profile email:** read from Heimdall.
  - **Settings:** `FORTUNA_PAYMENTS_ENABLED`, `FORTUNA_MONETA_BASE_URL`, `FORTUNA_MONETA_API_KEY`,
    `FORTUNA_MONETA_WEBHOOK_SECRET`, `FORTUNA_MONETA_PRICE_IDS`, `FORTUNA_MONETA_SUCCESS_URL`,
    `FORTUNA_MONETA_CANCEL_URL`, `FORTUNA_MONETA_RETURN_URL`, `FORTUNA_SUBSCRIPTION_RETENTION_DAYS` (30, 1 to 365),
    `FORTUNA_SUBSCRIPTION_WARNING_DAYS` (7, below the retention), `FORTUNA_HERMES_BASE_URL` and
    `FORTUNA_HERMES_API_KEY`; with payments off only `FORTUNA_PAYMENTS_ENABLED` is read.
  - **Migration:** `AddBilling`, in both databases (SQLite and PostgreSQL), with the subscription indexed by Moneta's
    subscription id.
  - **Native core:** the new routes are not generated; it has no plans.
  - **Archive import:** `POST /api/me/data-import` takes a personal-data archive (UC-79) written by this API or by
    the native core, with `mode` `empty` or `replace`, and answers `202` with a job read at
    `GET /api/me/data-import/{jobId}` (UC-92). `empty` on an account that holds records answers `409`
    `account-not-empty`; an archive over `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES` (default 2 GiB) answers `413`, and so does
    one whose attachments pass the plan's allowance with payments on (`attachment-quota`). The `DataImport` job
    validates the whole archive first, then restores in one transaction; a refusal names the part or file at fault, and
    an archive whose records already belong to another account on the instance is refused as a collision.
    `FORTUNA_ARCHIVE_IMPORT_MAX_DATA_BYTES` (default 128 MiB) bounds what the manifest and data parts inflate to, and
    `FORTUNA_ARCHIVE_IMPORT_MAX_RECORDS` (default 500 000) the records the manifest counts, checked before any part is
    parsed; each part is parsed a record at a time and refused as soon as it holds more records than counted. A
    manifest over 16 MiB, and a record (or other part field) over 1 MiB, is refused before it is parsed. A
    storage outage or a lost database connection leaves the import running and retries it (up to three claims), and
    an instance that keeps serving queues again, every 5 minutes, an import left by a run that went away. Files a
    stopped run stored are deleted by the next run, by the failure of an import interrupted too often, and by an
    erasure or the deletion of the account's data.
  - **Migration:** `AddDataImports`, in both databases (SQLite and PostgreSQL).
  - **Native core:** imports an archive through two new exports, `fortuna_api_me_data_import_post` and
    `fortuna_api_me_data_import_by_job_id_get`, and answers the new status `FORTUNA_STATUS_PAYLOAD_TOO_LARGE` (413).
    An archive is limited to 512 MiB on desktop hosts and 128 MiB in the web core and on Android, to 500 000
    records, to a 16 MiB manifest and to 1 MiB a record; invalid base64 answers `400`, and a `replace` while another import or a data export of the account is
    pending or running answers `409`. Core schema version 10.

- Local copies of a person's data on the server's side, behind `FORTUNA_SYNC_ENABLED` (off by default: no change is
  journaled, every `/api/sync` route answers `404`, and `Fortuna-Replay-Id` and `If-Match` are ignored while
  `Fortuna-Assigned-Ids` is still honoured; UC-93 … UC-96). Turning it on is refused at start-up unless the database
  is PostgreSQL and `FORTUNA_LOCAL_AUTH_ENABLED` is off, so only Heimdall sign-ins sync. With it on, a write that
  carries `Fortuna-Replay-Id` must also carry `Fortuna-Copy-Cursor`, the copy's feed cursor: a missing or malformed
  one is refused with `400` `invalid-cursor`, and one of another account (the copy's account was erased) with `409`
  `copy-account-erased`, before anything runs. A fortuna-ui that does not send `Fortuna-Copy-Cursor` is refused on every
  replayed write, so ship the two together.
  - **Change journal:** with sync on, every change to an account's records is journaled with a version, and a deletion
    leaves a tombstone, so an app can catch up. `GET /api/server` answers `localCopies` (whether the server offers
    them).
  - **Reading:** `GET /api/sync/changes` pages the account's changes after a cursor (`limit` 1 to 1,000, 500 by
    default) with the exchange rates changed since; `GET /api/sync/records?ids=` answers the current state of up to
    200 records a call, in the order asked, a record the account does not have as a purge. A refused cursor is
    `invalid-cursor` (`400`), and one older than the tombstones the server still keeps is `cursor-expired` (`410`),
    after which the app takes a fresh copy.
  - **Writing:** the write routes a copy replays take `Fortuna-Assigned-Ids` (ids the app gave the records it creates;
    honoured on every server and database, sync on or off), `Fortuna-Replay-Id` (a write sent again after a lost
    answer is applied once and answers what the first did, with `Fortuna-Replayed: true`; while the first is still
    running the answer is `503` with `Retry-After`) and `If-Match` (the version the change is based on, on a record's
    own route). They answer `Fortuna-Versions` (the records a write changed with their versions, and in `observed` the
    ids whose version it reports without having written them, a natural key's record or a create sent again, whose
    bodies the app reads before taking their versions; a write that changes more than 1,000 names its range of the
    feed instead, `{"range":{"after":"<cursor>","through":<sequence>}}`, when its journal rows are one unbroken run) and
    `Fortuna-Superseded` (an id the app assigned that a natural key answered with a record the server already had).
    A refusal carries its code in `data.code`: `invalid-assigned-ids` (`400`), `id-taken` (`409`) and `changed-since`
    (`412`). A write a deadlock aborts runs once more.
  - **Archive:** the manifest of a personal-data archive on a server with local copies has `syncCursor` and
    `syncSequence`, the account's position when the archive was read.
  - **Settings:** `FORTUNA_SYNC_ENABLED`, `FORTUNA_SYNC_TOMBSTONE_DAYS` (default 180) and
    `FORTUNA_SYNC_RECEIPT_DAYS` (default 90), the two day counts read only with sync on. A daily clean-up removes the
    tombstones and the replay receipts older than them; the deletion of an ended subscription's data (FR-BL-16) also
    deletes the account's replay receipts and superseded-id mappings; the tombstones stay.
  - **Migration:** `AddSyncJournal`, in both databases (SQLite and PostgreSQL).
  - **Native core:** lists `/api/sync/**` as unavailable in `fortuna_capabilities`; a copy never serves the feed
    itself. No export is added or removed.
  - **Operators:** set `FORTUNA_SYNC_ENABLED=true` on development, homologation and production before this release
    (Operations & Infrastructure Document, 6.3).

- Local copies in the native core (UC-96 … UC-99): a core restored from a sync-enabled server's personal-data
  archive keeps the account offline and prepares its changes for the server.
  - **Exports:** 17 core-only `fortuna_replica_*` exports (state, start, open, outbox, changes, records, settle,
    refuse, conflicts, discard, conflict_refused, conflict_settle, attachments_missing, attachment_content, end,
    forget, vacancy), not in `fortuna_capabilities`; the 118 route exports are unchanged.
  - **Outbox:** every write in a copy is recorded with its replay id, assigned ids and base versions, and settled
    with the server's versions or moved to the conflicts when refused, with the writes that depend on it.
  - **Redo:** a conflict the server accepted on a Redo is settled into the copy (`conflict_settle`): the ids the
    server superseded are rewritten in the records, the pending writes and the other conflicts, and the server's
    records are stored at their versions.
  - **Refusals:** `not-a-replica`, `core-not-empty`, `outbox-not-empty`, `replica-server-only` (imports, import
    jobs, reconciliation, manual rates, data import, erasure and local accounts run on the server) and
    `attachment-not-downloaded`.
  - **Ending:** a copy ends keeping or erasing its records; erasing refuses while changes wait to be sent unless
    told to discard them (`discardPending`); `forget` erases a copy whose device key is lost.
  - **Vacancy:** `vacancy` says, without a token and by the start's own rule, whether the core holds a copy, a local
    account, a copy's kept data or rows no account can open, before a start downloads the server's archive; a start
    is refused in a core that holds any of them. `forget` clears those rows, never a local account or kept data.
  - **Status:** `FORTUNA_STATUS_NO_CONTENT` (204). Core schema version 11.

### Changed

- A local account created after a local copy ends keeping its data owns that data.
- Erasing an account with payments on first cancels a live paid subscription at Moneta, and queues the deletion of
  the user's Pluggy items. It is refused with `503 billing-unavailable` only while Moneta cannot say the
  subscription is cancelled: one Moneta already cancelled is erased. With payments off, erasing a profile whose paid
  subscription is still live logs a warning naming it, for the owner to cancel at Moneta by hand.
- The native core's personal-data archive now has the API's parts, fields and attachment paths, so one archive moves
  between the core and the server in both directions. Amounts finer than 4 decimal places (rates, 8) are rounded half
  away from zero when the core writes them; the core's manual exchange rates are no longer in its archive; and an
  export with a malformed record fails, naming the part, record and field.
- A restored statement keeps an imported invoice's own totals.
- The native core deletes for good (`/hard`) as the API does: a record goes with the soft-deleted records only it holds
  up (attachments, transfer legs, installments, subcategories, recurring transactions, movements), and a live referrer
  or a budget, goal or recurring transaction refuses it with `409` in the API's wording, so its archives never hold a
  dangling reference; one left by a hand-edited database is written as `null` (or dropped from a list), and a required
  one fails the export naming it.

## [4.5.1] - 2026-12-19

### Fixed

- Erasing an account works on PostgreSQL: it found the user's recurring-transaction jobs with a text search on the
  job payload, a `jsonb` column there, and failed with `operator does not exist: jsonb ~~ jsonb`, so every erasure
  failed. The jobs are read by type and matched in memory, and a PostgreSQL test now covers the erasure.

## [4.5.0] - 2026-12-19

### Added

- The native core builds for the web: `ci/native-web.sh build` compiles it to WebAssembly (`wasm32-unknown-unknown`,
  `wasm-bindgen`) with its database in the browser's private file system (OPFS), and writes the three files the web
  app serves under `core/`: `worker.js`, `fortuna_core.js` and `fortuna_core_bg.wasm` (at most 2.5 MiB gzip).
  - **Worker:** `worker.js` runs the core in a dedicated worker and answers `{id, symbol, request}` with the core's
    status and body, the body passed on as the core wrote it.
  - **One tab at a time:** the worker holds the Web Lock `fortuna-core`; another tab's requests answer
    `openElsewhere`, and a browser that refuses OPFS answers `storageUnavailable`, instead of hanging.
  - **Crashes:** a panic answers `crashed` with its message, and a new worker finds every earlier commit. A module
    that fails to load (a network failure) answers `crashed` too, so the app retries with a new worker.
  - **`native-web` check:** in Playwright's image, a browser smoke test runs the core in Chromium, Firefox and
    WebKit (data kept across a reload, a second tab, a panic, an amount of `123456789012345.6789` kept to the last
    digit), then the build as shipped is held to its size budget. It runs once yggdrasil's catalog lists it.
- The native core builds for Android (`arm64-v8a` and `x86_64`, API level 24) with `ci/native-android.sh`, run by
  the new `native-android` check, which archives the libraries as `jniLibs` for the Flutter app to package.
- `GET /api/local-accounts/status` answers, without a session, whether this installation has its desktop local
  account (`{"exists": true}`), so a client offers sign-in or creation (FR-ID-57, #308). It names no account, and
  like every local-account route it answers `404` where local accounts are off. The native core exports it as
  `fortuna_api_local_accounts_status_get`, which brings its generated route exports to 116.
- The native core (offline mode) records, reads, deletes and restores transfers between the owner's own
  accounts, as the HTTP API does (UC-34, UC-35, #200). Its four `/api/transfers` routes no longer answer
  `501`, and `fortuna_capabilities` lists them under `operations`.
  - **Recording:** both legs and the transfer are stored together, in the owner's `Transfers` category.
  - **Currencies:** a transfer between currencies is converted at the latest rate on or before its date.
    With no rate it is refused with `409`.
  - **Totals:** the legs move both balances and stay out of the income and expense totals.
  - **Lifecycle:** deleting, restoring or erasing either leg takes the other leg and the transfer with it.
  - **Editing a leg:** only its description, category and tags may change.
  - **Paying a statement:** a transfer to a statement (`destinationStatementId`) settles it, as below.
- The native core (offline mode) keeps credit-card statements as the HTTP API does (UC-20 … UC-23, #200). Its
  four statement routes no longer answer `501`.
  - **Billing cycles:** every card charge belongs to its billing cycle's statement (`statementId`). One
    dated in a settled cycle goes to the next open statement as `isLateArriving`.
  - **Routes:** statements can be listed, read, closed and settled.
  - **Settling:** a settlement carries the unpaid rest to the next statement and freezes the settled one.
  - **Earlier charges:** card charges stored by earlier versions are assigned to their statements once,
    when the core starts.
- The native core (offline mode) records installment purchases as the HTTP API does (UC-36, #200). Its
  four installment plan routes no longer answer `501`.
  - **Splitting:** a purchase is split into one card charge per billing cycle that add up to its total,
    each assigned to its cycle's statement, converted at the purchase date's rate when needed.
  - **Whole plans:** an installment is deleted, restored or erased only with its plan, and keeps its
    amount, direction and date.
- The native core (offline mode) imports Excel workbooks and reads, lists and retries import jobs as
  the HTTP API does (UC-59, UC-61 … UC-63, #200). `POST /api/imports/excel` and
  `POST /api/import-jobs/{id}/retry` no longer answer `501`.
  - **Request:** the workbook comes as base64 in the JSON body's `content`, beside the form's fields.
  - **Processing:** a worker stores every row as an imported, duplicate or rejected record and
    creates the imported transactions, on a card in their statements.
  - **Retry:** the import's file is kept with its job, so a failed import can be retried.
  - **Text amounts:** a text amount with a comma is read the pt-BR way first (`12,50` is 12.50).
- The native core (offline mode) reconciles a transaction with an imported record, and undoes it, as the
  HTTP API does (UC-40, #200). `POST /api/transactions/{id}/reconcile` no longer answers `501`: the core now
  implements every route it exports, and `fortuna_capabilities` lists none under `notImplemented`.
- The native core (offline mode) imports Nubank credit card invoice PDFs as the HTTP API does (UC-60,
  #200): `POST /api/imports/pdf` no longer answers `501`.
  - **Request:** the invoice comes as base64 in the JSON body's `content`, beside `creditCardId`.
  - **Processing:** a worker reads the PDF's text layer and puts the lines on the card's statement of
    the invoice's period, with its summary. Foreign purchases, installments and duplicates are
    handled as over HTTP, and the payments settle the statement before it.
  - **Retry:** a failed invoice import can be retried with its kept file.
- The native core (offline mode) exports a record set as CSV, xlsx or PDF as the HTTP API does (UC-73,
  #200): `POST /api/exports` no longer answers `501`. The file comes back at once, as base64 in
  `data.content`, and dates and numbers follow one of eight locales (`pt-BR` by default).
- The native core (offline mode) queries records as a table as the HTTP API does (UC-67, #200):
  `POST /api/reports/table` no longer answers `501`.
- The native core (offline mode) aggregates transactions for charts and drills into their buckets as
  the HTTP API does (UC-68, UC-69, #200). `GET /api/reports/aggregate` and
  `GET /api/reports/drill-down` no longer answer `501`.
- The native core (offline mode) computes the net position, the cash-flow projection and the committed
  obligations as the HTTP API does (UC-70 … UC-72, #200). `GET /api/reports/net-position`,
  `GET /api/projections/cash-flow` and `GET /api/projections/commitments` no longer answer `501`.
- The native core (offline mode) computes budget consumption and goal progress as the HTTP API does
  (UC-49, UC-51, #200). `GET /api/budgets/{id}/consumption` and `GET /api/goals/{id}/progress` no
  longer answer `501`.
  - **Consumption:** covered expenses of the period, converted at each day's rate.
  - **Progress:** linked balances and investment positions, converted at today's rate.
- The native core (offline mode) materializes recurring rules as the HTTP API does (UC-38, #200):
  `POST /api/recurring-transactions/materialize` no longer answers `501`. Each occurrence due through
  today is recorded once and flagged when an imported twin exists. A rule whose account, card or
  category is deleted is skipped with the reason.

### Changed

- The native core (offline mode) holds an attachment to the server's own rules, so what it keeps can be
  replayed to the server: a file of at most 10 MB (`FORTUNA_UPLOAD_MAX_BYTES`'s default) whose content matches
  its declared type (`application/pdf`, `image/jpeg` or `image/png`) and a name of at most 300 characters are
  accepted, and a refusal lists every reason with the server's messages, before the transaction is looked up.
  The record keeps `sizeInBytes`, the file name without its path and the type in lower case, and the list of a
  transaction's attachments no longer carries each file's `content`: the core reads only that transaction's
  rows, with the file left out by SQLite, instead of every attachment of the user with its file.
- The requirements now make local mode, the native core's in-process mode, the default everywhere the core is
  carried: Windows x64, Linux x64, and Android arm64-v8a and x86_64 (NFR-29, NFR-34, IR-25). The web follows later.

### Fixed

- The native core fails, when it starts, every job a stopped process left pending or running (it was killed or
  crashed), with the reason `interrupted`, so an import can be retried and no job reads as in progress forever.
  Finished jobs are left alone.
- The native core (offline mode) reads a transaction that no import stored as manual (`sourceType` 1), as the
  HTTP API does, instead of 0. Schema migration 9 marks the transactions stored by earlier versions once. A
  transaction's source, reconciliation and import figures can no longer be set through its create or update body:
  the HTTP API binds none of them.
- The native core (offline mode) answers `null` for an optional nested object that is absent, as the HTTP API
  does, instead of an object of empty defaults (such as an unreconciled transaction's `reconciliation`).
- An Excel import reads a text amount with a comma as a decimal comma, as meant: `12,50` is 12.50 and
  `0,5` is 0.5 (UC-59). In the server's invariant culture they were read as 1250 and 5, and a date
  typed in the amount column was stored as its Excel serial instead of being rejected. Only number
  cells are now read as numbers; text goes through the parser's pt-BR, then invariant, reading.
- The native core (offline mode) now follows the HTTP API in places where it stored or answered whatever it was
  given (#201):
  - **Transactions are validated** on create and update, with the HTTP validators' rules, messages and order. A
    value of the wrong shape, such as `{"amount": "abc"}`, is refused with `400` naming the field.
  - **Counterparty names are unique:** creating one with a live counterparty's name reuses it (`200`, "The
    existing counterparty was reused."), and renaming onto another one's name is refused with `409`. Names are
    required and at most 200 characters.
  - **Restoring or permanently deleting** a record that isn't soft-deleted is refused with `409` and the HTTP
    host's message for its kind.
  - **Transactions and recurring rules name what they reference:** `categoryName`, `counterpartyName`,
    `financialAccountName` and `creditCardName`.
  - **Recurring rules answer their next five `nextOccurrences`,** counted from `startsOn` and stopping at
    `endsOn`.
  - **`fortuna_shutdown` waits** for the personal-archive workers it started, so none outlives the core.
  - **Transaction search (`GET /api/transactions`) applies its filters and sorting**, with the HTTP validator's
    messages. Its totals are summed by currency and converted to the display currency at `FigureDate`, with
    `missingRates` and the partial-conversion message when a rate is missing. A transaction recorded without a
    currency answers its account's or card's, and one whose category, account or card is deleted is hidden with
    it.

## [4.4.1] - 2026-12-18

### Fixed

- Operators: the Operations & Infrastructure Document (6.1) gave production's Fortuna sender as `fortuna@example.com`.
  It names `fortuna@mail.techcraftsmen.dev` now, on the domain Hermes sends from rather than the web domain, and says
  that the scope's invitation link is fortuna-ui's `/sign-up`: it has no `/invitation` page (#307).

## [4.4.0] - 2026-12-17

### Added

- Operators: Heimdall's email to Fortuna's people (sign-up confirmation, verification, password reset,
  second-factor codes, registration invitations and the rest) can come from Fortuna instead of Heimdall. In each
  environment, list Fortuna's address for Heimdall's client in Hermes (`HERMES_CLIENTS__<n>__SENDERS__<i>`), then,
  as a Heimdall System Admin, set the scope's sender to `Fortuna` at that address (IR-28; Operations &
  Infrastructure Document, 6.1). It needs Hermes 1.2.0, heimdall-api 8.5.0 and heimdall-ui 4.7.0; nothing in
  Fortuna changes (#301).

### Fixed

- A person signed in through Heimdall was refused with `401` on every request (#303): Fortuna required the audience
  `fortuna`, but Heimdall gives every token its `HEIMDALL_AUTH_TOKEN_AUDIENCE`, `heimdall`. **Operators:** set
  `FORTUNA_AUTH_TOKEN_AUDIENCE` to Heimdall's `HEIMDALL_AUTH_TOKEN_AUDIENCE` (`heimdall`) when you deploy this release,
  not before it; the example env files now say so.

### Security

- A token Heimdall issued is admitted only for Fortuna's scope (`FORTUNA_HEIMDALL_SCOPE_ID`, FR-ID-56): a User's when
  its `scopeId` names it, a Scope Admin's when its `ownedScopeIds` include it, and a System Admin's, Fortuna's instance
  administrator, as before. Any other answers `401`, and a Warning names the token's scopes and Fortuna's. Heimdall
  gives every scope's tokens the same issuer and audience, so without this check a person of any of its scopes could
  have used Fortuna once the audience is Heimdall's. Local-account tokens are unchanged.

- GHSA-jhxf-6qff-p2jg (a denial of service in `Microsoft.Bcl.Cryptography` up to 10.0.15, which failed NuGet's
  restore audit with `NU1903`): `ArturRios.Jwt` 1.5.0 → 1.5.1, `ArturRios.Util.WebApi` 6.0.2 → 6.0.3 and, test-only,
  `ArturRios.Util.Test` 6.1.2 → 6.1.3. They require the fixed 10.0.16 themselves, in place of the 10.0.2 that
  `Microsoft.IdentityModel.Tokens` asks for, so no pin is needed.

- The native core's `serde_json` dependency is upgraded to 1.0.157, which patches RUSTSEC-2026-0649 (deserializing a
  `RawValue` from a map skipped JSON validation) and RUSTSEC-2026-0650 (parsing a `Value` from untrusted input could
  overflow the stack), and clears the `audit` check.

## [4.3.0] - 2026-12-02

### Added

- `GET /api/transactions` and `GET /api/accounts` take an optional `DeletedOnly` query parameter (FR-RL-12). When it
  is `true`, only the soft-deleted records are returned, whatever `IncludeDeleted` says, so a client can list what is
  restorable without reading every live record. A transaction is listed when its own record is deleted; the search
  totals stay empty for such a page. The desktop native core honours it on the same two routes.
- UC-82 (#279): `POST /api/auth/register` and `POST /api/auth/google` take an optional `invitationCode`, the Heimdall
  invitation mailed to the address. It is sent to Heimdall trimmed, with the configured scope (a blank one is no code),
  and is never logged, echoed or stored. A code that creates the account answers `201` "Your account is ready. You can
  sign in now." with no person identifier, so a client tells it from the codeless `202` ("check your email"). A
  sign-up without a code to an `InviteOnly` scope answers `403` "This scope accepts registrations by invitation only.";
  a code Heimdall refuses, whatever the cause, answers `400` with Heimdall's message ("This invitation code is not
  valid."). A password registration for an address that already has an account answers `409` "This address already
  has an account. Sign in instead.", and the code is not spent; a Google sign-up for one answers `409` "A person with
  this email already exists.", and Google in a `Closed` scope answers `401` as any refused Google sign-in does.
  A code over 64 characters is refused with `400` without calling Heimdall. A Google user who already has an account
  signs in as before. Two anonymous routes let a sign-up page prepare:
  `POST /api/auth/invitations/check` `{ code }` answers `200` `{ valid, expiresAt }` (never an address; `valid: false`
  alike for every cause), and `GET /api/auth/registration-mode` answers `200` `{ mode }`, one of `Closed`,
  `InviteOnly`, `OpenWithInvites` or `OpenWithoutInvites`. Both ask about Fortuna's configured scope only; a `scopeId`
  the caller adds is ignored. A missing, blank or over-64-character code is refused with `400` without calling
  Heimdall; Heimdall's rate limit is relayed as `429` with its `Retry-After`, and any other refusal by Heimdall, which
  refuses no code it is asked about, answers `503`, as an unreachable Heimdall does. Both share the one budget of
  every anonymous auth route, ten requests a minute per client address, so a client reads the mode once and checks a
  code on demand, not per keystroke. The OpenAPI document lists the new field, `register`'s `201`, `google`'s `403`
  and the two routes, with `mode` a non-null string limited to the four names; the native core answers them, as every
  `/api/auth/**` route, as unavailable offline.

### Changed

- The tests run on xUnit v3: `xunit` 2.9.3 → `xunit.v3.mtp-off` 4.0.3 and `ArturRios.Util.Test` 4.0.0 → 5.0.1, the
  release built on xUnit v3. The `mtp-off` flavour runs through VSTest, so `dotnet test`, its `Category` filters and
  the `.trx` logger work as before. Test-only; the HTTP API, the OpenAPI document and the native core are unchanged.
- The `ArturRios.*` packages are on their newest releases: `ArturRios.Util.WebApi` 5.2.0 → 6.0.0, `ArturRios.Util.Test`
  5.0.1 → 6.0.0 (test-only), `ArturRios.Data.PostgreSql` 4.0.0 → 4.0.1, `ArturRios.Data.Relational.Core` 5.0.1 →
  5.0.2, `ArturRios.Jwt` 1.4.1 → 1.4.2, `ArturRios.Mediator` 2.0.1 → 2.0.2 and `ArturRios.Util` 2.2.0 → 2.2.1.
  `Swashbuckle.AspNetCore` and the `swashbuckle.aspnetcore.cli` tool move from 10.3.1 to 11.0.1, on `Microsoft.OpenApi`
  3.11.0; the document is still OpenAPI 3.0.4 and `EnumNamesSchemaFilter` still publishes `x-enum-varnames`.
  `ArturRios.Configuration` comes in at 2.0.0 (it was 1.2.0) through `ArturRios.Util.WebApi`; Fortuna loads no `.env`
  file through it, so its `.env` precedence change does not apply. These packages also bring `ArturRios.Output` 3.3.1
  (it was 3.2.0), whose `PaginatedOutput` carries `nextPageToken` and `hasNextPage`: every paginated response now
  includes `"nextPageToken": null` and `"hasNextPage": false` next to the existing page fields, and the OpenAPI
  document lists both on each `*PaginatedOutput` schema. The change is additive; no existing field changes.
- The OpenAPI document is now OpenAPI 3.1 (`3.1.2`), both `docs/openapi/fortuna.json` and the one Swagger serves at
  `/swagger/v1/swagger.json`. Nullable fields use 3.1's `null` type, since 3.0's `nullable: true` beside a reference
  was read by client generators such as swagger_parser 2 as never `null`: a nullable scalar or array is
  `"type": ["null", "string"]` (`"array"`, `"integer"`, ...), and a nullable reference, such as every envelope's
  `data`, is `anyOf` over the `$ref` and `{"type": "null"}`. The `nullable` keyword is gone. JSON request bodies list
  `application/json` first, then `text/json` and `application/*+json` (the document used to sort them, putting
  `application/*+json` first, which a generator then sent); responses list their media types in the API's order, too.
  The enum names (`x-enum-varnames`) stay on the enum's own schema, not repeated beside each reference to it. Nothing
  changes on the wire: paths, statuses, bodies, the media types the API accepts and the JSON it answers are as
  before. The desktop native core reads the 3.1 forms, and its responses are unchanged.

### Fixed

- A JSON request body that the server refuses as it reads it is now answered as the client's mistake, with
  Kestrel's own status, instead of `500`. This changes the wire on every operation that takes a JSON body. The
  answer is the usual `DataOutput` envelope, as `application/json`, with a message that says what was wrong:
  - `413` for a body over the size limit ("The request body is larger than the server accepts.");
  - `408` for a body that arrived too slowly ("The request body arrived too slowly.");
  - `400` for a malformed or badly chunked body ("The request could not be read: it is malformed or
    incomplete.").

  The server logs these as warnings without a stack trace, no longer as unhandled exceptions. Every other
  unexpected failure is still the generic `500`.

  The three upload routes are unchanged: a form the server cannot read is still a `400` from model binding,
  naming the cause. The OpenAPI document lists `413`, `408` and `400` with the envelope on the JSON-body
  operations, and their `500` no longer mentions body refusals. A generated client is unchanged.
- The OpenAPI document leaves no status a client can receive unstated. Nothing changes on the wire, and the
  desktop native core and a generated client are unchanged.
  - **Kestrel's own refusals.** Every operation lists `408`, `414`, `431` and `505`, and its `400` says it can come
    from Kestrel too. Kestrel answers a malformed or slow request line or header, one over its limits, or an HTTP
    version it does not speak itself, with no body, before the API sees the request.
  - **Request bodies.** A `[FromBody]` body Kestrel refuses as it is read (over 30,000,000 bytes, too slow, badly
    chunked) reaches the exception handler, so its `500` says so; Kestrel's own `413`, `408` and `400` never
    arrive. On the three upload routes, a form Kestrel refuses fails model binding with a `400` that names the
    cause. A body cut short ends the connection with no answer.
  - **The `500`.** It says that a failure escaping the exception handler itself is Kestrel's `500` with no body.
  - **Traefik.** Every operation lists Traefik's `502` (the API is unreachable, or the connection was refused or
    reset) and `504` (no connection in time), as the `text/plain` reason phrase Traefik sends.
  - **Unknown query parameters.** The `400` of the 11 operations under `[AllowedQuery]` names that refusal too.
  - **Shared helpers.** A handler's statuses no longer include those of another handler it borrows a helper from,
    only the helper's: `401` is no longer a handler answer on seven `/api/auth/*` routes.
  - **`info.description`** states what no response can say:
    - handler statuses are an upper bound;
    - the failures that end the connection with no answer;
    - Cloudflare's own pages in environments behind it;
    - the Development exception page;
    - the 404 and 405 outside the operations.
- The OpenAPI document lists, for each operation, only the error statuses its own handler can answer. Before, it
  listed every status any map of the operation's controller held, the shared map's included. As a result, nearly
  every operation listed `404`, `409` and `503`; `GET /api/tags`, for one, listed `503` for a storage failure it
  cannot meet. Now `scripts/error_responses.py` reads from the source the messages each action, its handler, the
  input's validator and the code they reach name, and keeps them in `OpenApi/handler-messages.json`. The document
  looks those messages up in the status map the action really resolves with. A handler that relays a Heimdall
  refusal keeps the relayed outcome's status (`409`, `429` with `Retry-After`). `400` stays on every operation.
  Across the 145 operations:
  - `503` is now listed by 40 operations (it was 144), `409` by 65 (143), `404` by 128 (143), `403` by 123 (144)
    and `422` by 1 (15).
  - Where only `[RoleRequirement]` still answers `403`, that response is documented as the `ProcessOutput` it
    sends.
  - A `401` or `500` that no handler answers lost the handler's body or media type.
  - The pipeline's responses (binding, authentication, roles, `415`, `429`, `500`, ranges) are as before.
  - Nothing changes on the wire, and the desktop native core is unchanged.
- The OpenAPI document lists the error responses every operation can give, each with the body, media type and
  headers the API really sends. Before, it listed only the success statuses, apart from the detailed health check's
  `503` and a few on `POST /api/auth/register` and `/api/auth/verify-email`.
  - **Handler refusals** come from the status map the action resolves its handler's output with: each operation
    lists the statuses its own handler's messages map to (see the next entry), and `400` for a failure no map
    holds, with the action's own envelope and a null `data`.
  - **Model binding:** `400` with `DataOutput<object?>`, whose `errors` names the field, wherever a body, form or
    query value is bound. Also the upload limit's `400` on the upload routes.
  - **Authentication and roles:** `401` with no body on every operation. Off the `[AllowAnonymous]` routes it
    carries `WWW-Authenticate: Bearer`. `403` with a `ProcessOutput` under `[RoleRequirement]`, and a `403` as
    problem details (`application/problem+json`) on the installation-administrator routes
    (`POST /api/exchange-rates`, `/api/exchange-rates/sync`).
  - **Unsupported bodies:** `415` as problem details on every `[FromBody]` route. On the three
    `multipart/form-data` upload routes it has no body.
  - **Rate limiting:** `429` with no body and no `Retry-After` on the rate-limited authentication routes. Where
    `AuthController` relays Heimdall's refusal, its `429` has the envelope and Heimdall's `Retry-After`.
  - **Unexpected failures:** `500`, as `application/json` only, on every operation.
  - **Schemas:** each error schema accepts every body that is really written under it. A `ProcessOutput`, or an
    envelope with `"data": null`, validates against the action's envelope despite `additionalProperties: false`.
    `ProcessOutput` and `ProblemDetails` are new schemas.
  - **Ranges:** the three file routes that serve ranges (`GET /api/attachments/{id}`, `/api/exports/{id}`,
    `/api/me/data-export/{jobId}`) list `206 Partial Content`, with the file's media types and `Content-Range`. They
    also list `416 Range Not Satisfiable` with no body and `Content-Range: bytes */<length>`. Each file response
    lists `Content-Disposition`, and the ranged ones list `Accept-Ranges`.
  - **`text/plain`:** it is no longer listed beside every JSON response. The API never sends it: an envelope asked
    for as `text/plain` comes back as `application/json`.
  - **No change outside the document:** nothing changes on the wire. The desktop native core's operation table is
    unchanged byte for byte, and so are its C header and its responses. A generated client's methods do not change.
- The OpenAPI document describes the routes that answer a file as files: each lists, on its `200`, the media types
  the file is really sent as, each `type: string, format: binary`. `POST /api/exports` sent a small export straight
  away but documented it as a binary string under `application/json`, `text/json` and `text/plain`; it now lists
  `application/vnd.openxmlformats-officedocument.spreadsheetml.sheet`, `application/pdf` and `text/csv`, and keeps
  the `202` envelope of a queued export. `GET /api/exports/{id}` answers the export's record (JSON) until it is
  completed and the file after; it documented only the record and now lists the same three file types beside it.
  `GET /api/me/data-export/{jobId}` likewise lists `application/zip` beside its report, and
  `GET /api/attachments/{id}`, which documented no body at all, lists `application/pdf`, `image/jpeg` and
  `image/png`, the types `FORTUNA_UPLOAD_ALLOWED_CONTENT_TYPES` allows by default. A generated client reads the
  attachment and the direct export as bytes; the record and report reads are unchanged. Nothing changes on the
  wire, and the desktop native core's responses do not change either.
- The desktop native core keeps the fields an update may not change, as the HTTP API does (UC-13, UC-32 AF-03,
  BR-08, NFR-28). On `PUT /api/accounts/{id}` these are `ownerId`, `currencyCode` and `openingBalance`. On
  `/credit-cards/{id}` and `/investments/{id}` it is `currencyCode`. On `/transactions/{id}` these are
  `financialAccountId`, `creditCardId`, `currencyCode` and `ownerId`, and on `/recurring-transactions/{id}` it is
  `ownerId`. Before, the core merged the whole body into the stored record, so a client that writes every key
  cleared those values offline: an account lost its currency and opening balance, and a transaction lost its account.
  A value could also change them, where the HTTP API answers `400`. Now a null or absent key leaves the stored value
  as it is. A value is refused with `400` and the HTTP validator's message, and nothing is written. The HTTP API and
  the OpenAPI document are unchanged.
- The OpenAPI document (`docs/openapi/fortuna.json`) now describes what the API answers, so a client generated from it
  accepts real responses. Nothing changes on the wire: statuses, bodies and JSON are as before.
  - **Success statuses.** Creates declare `201 Created` (`POST /api/accounts`, `/budgets`, `/categories`,
    `/connections`, `/credit-cards`, `/goals`, `/installment-plans`, `/investments`, `/local-accounts`,
    `/recurring-transactions`, `/tags`, `/transactions`, `/transactions/{id}/attachments`, `/transfers`) and queued
    work declares `202 Accepted` (`POST /api/connections/{id}/sync`, `/import-jobs/{id}/retry`, `/imports/excel`,
    `/imports/pdf`) instead of `200`. `POST /api/counterparties` declares `201` for a new counterparty and `200` for a
    reused one, and `POST /api/exchange-rates` `201` for a new rate and `200` for a replaced one.
  - **Required bodies.** Every JSON request body the API rejects when it is missing is marked `required: true`. The
    one body that may be omitted, `POST /api/exchange-rates/sync`'s, stays optional.
  - **Nullable properties.** A property that refers to another schema and can be `null` (every envelope's `data`,
    which is `null` on a failure, and nullable fields such as `rateSource` or a drill-down's `transaction`) is published
    as nullable (in OpenAPI 3.1's form, under Changed); it was a bare `$ref`, which said it is never `null`. The
    desktop native core, which reads the document to shape its responses, resolves the new form exactly like the plain
    reference, so its responses do not change either.
- On SQLite (the desktop offline mode), `GET /api/recurring-transactions?SortBy=Amount` now orders the rules by their
  exact amount whatever the machine's regional format. With Portuguese (Brazil), or any format that writes `1.000,50`,
  the rules came back as if `9.99` were 999 and `20.0` were 200: 20.00, 9.99, 100.50 instead of 9.99, 20.00, 100.49.
  The stored amounts were always right and do not change, so existing desktop databases need no migration. Any other
  ordering by a decimal column on SQLite gets the same fix.
- The OpenAPI document no longer lists `409` for `POST /api/auth/invitations/check`, `GET /api/auth/registration-mode`
  and `POST /api/auth/2fa/challenge/resend` (#281), none of which answers it: the first two answer Heimdall's rate
  limit with `429` and any other refusal with `503`, and the third answers a conflict as it answers a resent code.
  Nothing changes on the wire. `scripts/error_responses.py` now reads which of Heimdall's refusals each route relays,
  not only whether it relays one, and follows a validator into the rules a helper beside it adds. So
  `OpenApi/handler-messages.json` now also lists the over-long invitation code's message for `register`, `google` and
  the code check, the two-factor factor messages for `2fa/disable` and `2fa/recovery-codes/regenerate`, and the goal
  field messages for `POST /api/goals` and `PUT /api/goals/{id}`; each is a `400`, which those routes already list.

## [4.2.0] - 2026-11-10

### Added

- `GET /internal/health` on the metrics port (`FORTUNA_METRICS_PORT`, `9464` by default): the per-dependency report
  for yggdrasil's status API, as `{ "status", "services": [{ "name", "status", "reason" }] }`, with no credential.
  `200` for `Healthy` and `Degraded`, `503` for `Unhealthy`. Traefik routes only `8080` and nothing publishes the
  metrics port, so it is never reachable from outside. It answers within about four seconds whatever its dependencies
  do: checks run side by side, each bounded at three seconds, and the report is reused for five seconds. The rest of
  the metrics port stays closed, and `FORTUNA_METRICS_PORT=0` removes this route with the exporter. It changes
  nothing: its `AttachmentStorage` entry checks only that the store can be reached (the directory can be listed, or
  `HeadBucket` answers), so unlike `/healthcheck/detailed` it does not notice a read-only or full volume.
- `/healthcheck/detailed` lists `Heimdall`, an optional service checked at `FORTUNA_HEIMDALL_JWKS_URL`: a failure
  degrades the report without failing it, and an installation using local authentication reports it as
  `NotConfigured`. A service entry can carry an optional `reason`, such as `connection refused` or `HTTP 503`.

### Fixed

- The native core uses `rusqlite` 0.41.1, whose bundled SQLite (`libsqlite3-sys` 0.39.1) is past RUSTSEC-2026-0459.
  `rusqlite` 0.41 needs Rust 1.89, so the native core's minimum Rust (`rust-version`, the `native-msrv` image and its
  Renovate rule) moves from 1.88 to 1.89.
- The filesystem store's write probe removes its `.health-*.tmp` file when the write is cancelled or fails. It used
  to stay on the attachment volume, and nothing removes those files.

## [4.1.0] - 2026-10-30

### Added

- `FORTUNA_INSECURE_TEST_SECRET_HASHING=true` derives local-account secrets and recovery codes with the cheapest
  Argon2id cost (one lane, one pass, 8 KB) instead of 600 MB and 16 lanes, for the test suite, which sets it in
  `tests/default.runsettings`. At the production cost the suite's test process grew past the CI agent's memory limit
  and was killed. Unset, or any value but `true`, keeps the production cost. Startup refuses it anywhere but
  Development, an unset `ASPNETCORE_ENVIRONMENT` counting as Production, since it makes every secret trivial to
  brute-force and no secret stored under it verifies once it is removed.

## [4.0.1] - 2026-10-21

### Fixed

- Each plain-HTTP connection attempt to Heimdall gets three seconds before the next private address the host
  resolves to is tried. An address that never answered used to hold the exchange until the client's ten-second
  timeout, so the addresses after it were never reached.
- A `FORTUNA_HEIMDALL_BASE_URL` with a user name or password and a public plain-HTTP address now reports only the
  address, the first thing to fix, rather than the user name or password.

### Security

- The Heimdall client never follows a redirect, over TLS as well as plain HTTP. .NET drops `Authorization` when it
  follows one but forwards every other header, so the caller key could have reached whatever host a 3xx named; a
  redirect is now a failed exchange, answered as Heimdall being unavailable.

## [4.0.0] - 2026-10-20

### Upgrading from 3.x to 4.0

- **Operators:** remove `FORTUNA_AUTH_TOKEN_SECRET` and `_PREVIOUS` from the environment once both 4.0.0 releases
  are live, in the order below; they are no longer read, and a warning names them while set (never their value).
  Deploy only after heimdall-api 3.0.0 has run for 24 hours. Heimdall's HS256 tokens are refused with `401`,
  whether or not the secret is still set. Local-account tokens are unaffected: they are signed with
  `FORTUNA_LOCAL_TOKEN_SECRET` under the local issuer, and still carry the `fortuna_local` claim fortuna-ui reads.
- **Order:** this release ships first, and heimdall-api 4.0.0 ships only once fortuna-api 4.0.0 is live. Neither
  4.0.0 compose file passes the secrets, so the running containers stop receiving them at those deploys. Only then
  are the store values unset, Fortuna's references before Heimdall's values: `FORTUNA_AUTH_TOKEN_SECRET` in each
  environment, then `FORTUNA_AUTH_TOKEN_SECRET_PREVIOUS`, then `HEIMDALL_AUTH_TOKEN_SECRET` in each environment,
  then `HEIMDALL_AUTH_TOKEN_SECRET_PREVIOUS`, then `ygg vars check`. In the store, Fortuna's secret is a reference
  to Heimdall's, so unsetting Heimdall's value first breaks `ygg vars check`, and with it Fortuna's next deploy.
- **Rolling back to 3.1.0 or 3.0.0:** both treat the secret alike, and what they do depends on whether it is still
  in the store.
  - While `FORTUNA_AUTH_TOKEN_SECRET` is set, 3.x starts and re-opens the HS256 overlap, with no sign but its
    start-up line (`accepted until FORTUNA_AUTH_TOKEN_SECRET is removed`). It accepts HS256 tokens under Heimdall's
    issuer again and honours the `fortuna_local` claim on them, so anyone holding the secret can mint tokens
    Fortuna accepts, local-account ones included.
  - Once it is unset, 3.x still starts (its compose file maps `${FORTUNA_AUTH_TOKEN_SECRET:-}`, and the secret is
    optional there) and refuses those tokens, as 4.0.0 does. It does not start with `_PREVIOUS` set alone, so
    unset both.

### Removed

- **Breaking (configuration):** the legacy HS256 secret; Heimdall-issuer HS256 tokens and the `fortuna_local` claim
  on them are refused. `FORTUNA_AUTH_TOKEN_SECRET` and `FORTUNA_AUTH_TOKEN_SECRET_PREVIOUS` are no longer read or
  checked, and the compose file and the environment templates no longer pass them. The start-up line now always
  reports Heimdall's HS256 tokens as `refused`.

### Security

- Only Heimdall's published keys verify a Heimdall token. A token under Heimdall's issuer that names no key gets
  none, and the `fortuna_local` claim is removed from every token not under the local issuer.

## [3.1.0] - 2026-10-20

### Added

- `FORTUNA_HEIMDALL_BASE_URL` may be plain HTTP to a private host, so Fortuna reaches Heimdall over the internal
  network; inside yggdrasil that is `http://heimdall-api.<environment>:8080/`. HTTPS URLs work as before.
  Startup refuses a plain-HTTP URL that names a public IP address, and any URL that carries a user name or
  password.
- A private-address guard on that plain-HTTP transport: each connection is opened only to a private address
  (10/8, 172.16/12, 192.168/16, loopback, `fc00::/7`; an IPv4-mapped IPv6 address counts as its IPv4 address),
  checked when the connection is made rather than at startup, so a name that resolves to a public address, then
  or later, is refused before any credential or caller key is sent. Link-local addresses are not private.
- In plain-HTTP mode no redirect is followed, so a redirect never carries a request to another host, and no
  proxy from the environment is used.
- A start-up line names the transport: `Heimdall credential exchange: <url> over TLS` or
  `over plain HTTP to private addresses only`, and whether the caller key is configured, never the key.
- When the guard refuses a connection, the warning that reports Heimdall unavailable says so, instead of naming
  only the exception type.
- Upgrading: deploy 3.1.0 before switching `FORTUNA_HEIMDALL_BASE_URL` to `http`; 3.0.0 refuses it at startup.

### Fixed

- The tests no longer try to reach a PostgreSQL on localhost. Suites that start no test database configure an
  unreachable placeholder instead, so a run never logs in to a server that happens to listen on the default port.

## [3.0.0] - 2026-10-18

### Added

- **Breaking (configuration):** Heimdall's ES256 tokens are verified with the public keys Heimdall publishes. The
  new, required `FORTUNA_HEIMDALL_JWKS_URL` names its key set; inside yggdrasil that is
  `http://heimdall-api.<environment>:8080/.well-known/jwks.json`. The set is fetched when a token names a key
  Fortuna does not know, at most once a minute, and a failed fetch keeps the keys already known.
- **Breaking (configuration):** `FORTUNA_LOCAL_TOKEN_SECRET` (required) and `FORTUNA_LOCAL_TOKEN_ISSUER` (default
  `fortuna-local`). The secret must be at least 32 characters and differ from `FORTUNA_AUTH_TOKEN_SECRET` and
  `FORTUNA_AUTH_TOKEN_SECRET_PREVIOUS`, and the issuer must differ from `FORTUNA_AUTH_TOKEN_ISSUER`. Local-account
  tokens are signed with Fortuna's own key under Fortuna's own issuer, so Heimdall never accepts them and no other
  service can mint them.

### Changed

- `FORTUNA_AUTH_TOKEN_SECRET` is optional. While it is set (and optionally `_PREVIOUS`), Heimdall's HS256 tokens
  and the local tokens Fortuna issued under Heimdall's issuer are still accepted, and each secret must still be at
  least 32 characters. Remove both once Heimdall no longer issues HS256 tokens and a token lifetime has passed.
  `_PREVIOUS` without the secret stops startup.
- A token is a local-account token when it names the local issuer. The `fortuna_local` claim counts only on an
  HS256 token under Heimdall's issuer, verified with the legacy shared secret while it is configured; it is removed
  from every other token, so an ES256 token from Heimdall is never local by claim.

### Security

- Each key verifies its own algorithm only (an EC key ES256, a secret HS256), and the token's issuer chooses the
  keys, so a token's `alg` header never selects the kind of key. Fortuna previously accepted any HMAC algorithm.
  `ArturRios.Jwt` 1.4.0 is referenced directly, replacing the 1.2.0 that `ArturRios.Util.WebApi` brought in.
- The key-source and forwarding settings under `Authentication:Schemes:Bearer` (for example the
  `Authentication__Schemes__Bearer__Authority`, `__MetadataAddress` or `__ForwardDefault` environment variables) are
  now ignored. Before, `Authority` or `MetadataAddress` made Fortuna fetch that address's key set and accept tokens
  signed with its keys; exploiting it needed write access to the environment. Now only Heimdall's published key set,
  the legacy shared secret and Fortuna's local secret verify a token.

**Operators:** set `FORTUNA_HEIMDALL_JWKS_URL` and `FORTUNA_LOCAL_TOKEN_SECRET` before deploying; startup refuses
to run without them. Leave `FORTUNA_AUTH_TOKEN_SECRET` and `FORTUNA_AUTH_TOKEN_SECRET_PREVIOUS` as they are when
deploying: Heimdall issues HS256 tokens until its own move to ES256. While the secret is set, local-account users
stay signed in with their current token until it expires; their next sign-in issues a token under the local
issuer. Remove both only once Heimdall no longer issues HS256 tokens and a token lifetime has passed. From then on,
Heimdall's HS256 tokens and the local-account tokens issued under Heimdall's issuer are answered `401`, and their
holders sign in again.

## [2.2.0] - 2026-10-18

### Changed

- A Heimdall `429` is answered `429` with Heimdall's message and, when Heimdall gives it in seconds, its
  `Retry-After` header, instead of always "Too many attempts. Wait a minute and try again." with no `Retry-After`.
  This covers Heimdall's per-person mail budgets on `resend-verification` and the email method of `2fa/enable`.
  "Too many attempts. Wait a minute and try again." remains the message when Heimdall's answer carries none (#213).
- `FORTUNA_HEIMDALL_CALLER_KEY` may not contain a comma, since Heimdall splits `HEIMDALL_TRUSTED_CALLER_KEYS` on
  commas and could never match such a key. Startup rejects it, naming the variable and not its value (#213).
- Microsoft packages upgraded to 10.0.13, which brings patched `System.Security.Cryptography.Pkcs` and
  `System.Security.Cryptography.Xml` (GHSA-846f-f764-76mx, GHSA-2fmv-rv2c-59x7, GHSA-r955-8q5j-3h83,
  GHSA-7hqp-7c5m-4vq6, GHSA-c399-9853-6jmj).

### Fixed

- A Heimdall `409 Conflict`, such as for two-factor authentication that is already active, is answered `409` with
  Heimdall's message instead of `503` "The identity service is temporarily unavailable.". When Heimdall's answer
  carries no message, the message is "The identity request conflicts with the account's current state.".
  `register` and `verify-email` document it. `POST /api/auth/2fa/challenge/resend` still answers it like a
  success (#213).

### Security

- The native core's `zip` dependency is upgraded to 9.0.5, which patches RUSTSEC-2026-0367, RUSTSEC-2026-0368 and
  RUSTSEC-2026-0369 (GHSA-vv5m-jxxh-4627, GHSA-4v9h-p7m9-rh26, GHSA-4684-h2q9-2vcp) and clears the `audit` check.
  Fortuna only writes archives, so the affected extraction functions were never called. The native core now needs
  Rust 1.88.

## [2.1.0] - 2026-10-13

### Added

- UC-81: `POST /api/auth/register` forwards self-registration to Heimdall with the configured scope, answering new and taken addresses alike.
- `POST /api/auth/verify-email` accepts the optional `password` chosen at sign-up and forwards it to Heimdall, which requires it to confirm a registration. A missing password answers `422` and a wrong one `401`, each with its own message.
- Optional `FORTUNA_HEIMDALL_CALLER_KEY`: one of Heimdall's `HEIMDALL_TRUSTED_CALLER_KEYS` (at least 32 visible ASCII characters; startup rejects anything else). When set, requests to Heimdall carry the key and the end user's address, so Heimdall rate-limits anonymous auth per user instead of once for the whole instance. Unset, nothing changes.

### Changed

- Heimdall's `429` is answered `429` "Too many attempts. Wait a minute and try again." instead of `503` "The identity service is temporarily unavailable.", and `register` and `verify-email` document it.
- The anonymous-auth rate limiter groups IPv6 clients by their `/64`, so a client cannot dodge the limit by rotating addresses within its prefix.

## [2.0.0] - 2026-10-12

### Added

- Every API request is logged with its client IP address, which is also tagged on the request's trace as
  `client.address`. Behind a reverse proxy, list the proxy in `FORTUNA_FORWARDED_KNOWN_NETWORKS` or
  `FORTUNA_FORWARDED_KNOWN_PROXIES` so the address is the caller's. Scrapes of the private metrics port are not
  logged.

### Changed

- **Breaking (native C ABI):** the 26 routes the native core exports but does not implement now answer the new
  `FORTUNA_STATUS_NOT_IMPLEMENTED` (`501`) with the reason, and `fortuna_capabilities` lists them under a new
  `notImplemented` field instead of `operations`. They are file imports and import retry, data-set exports, reports,
  projections, transfers, installment plans, statements, recurring materialization, budget consumption, goal
  progress and reconciliation. They used to report success without doing the work: imports and exports were marked
  completed without parsing or rendering anything, reports and projections returned zeros, and the rest stored the
  request as one unvalidated record. No exported function changed; clients must re-vendor the regenerated header.
- Job correlation ids taken from a request are now its 32-character W3C trace id.
- The OpenAPI document no longer marks `ObjectDataOutput.data` as `nullable`.
- Dependencies upgraded to their latest stable releases, among them the `ArturRios.*` packages (Util.WebApi 5.1.0,
  Mediator 2.0.0, Util 2.1.0, Data.Relational.Core 5.0.0), Microsoft 10.0.12, OpenTelemetry 1.19 and
  Swashbuckle 10.3.0, the Docker base images, and the native core's `zip`, `base64` and `uuid` crates.
- The deployment targets four environments: `local` on Docker Desktop, and `development`, `homologation` and
  `production` on one Linux VPS, deployed by yggdrasil (development and homologation on demand). Docker in WSL is no
  longer a target. `docker/homologation.env.example` is new, and the templates now carry each environment's public
  host names (`PUBLIC_HOST`, `UI_HOST`), its own database (`fortuna_local`, `fortuna_development`,
  `fortuna_homologation`, `fortuna`) on that machine's PostgreSQL at `host.docker.internal`, its own Heimdall
  (`https://heimdall-api-dev.example.com/`, `-hml`, `https://heimdall-api.example.com/`) and, on the VPS, the Docker
  networks as trusted proxies. Locally the API is published on port `8083`, beside heimdall-api's `8080`.

### Fixed

- The license names Fortuna; its title still read "ArturRios.Heimdall".
- Regenerating local account recovery codes with an empty current secret is refused as an invalid secret instead
  of failing with a server error.
- Pluggy synchronization imports transactions again. Pluggy's ISO 8601 date-times were rejected, so every
  transaction was refused as invalid and auto-created cards got closing and due day 1.
- Excel and Pluggy imports put a charge dated in a settled billing cycle on the next open statement, flagged as
  late-arriving, instead of failing the whole import.
- A failed Excel or Pluggy import commits none of its rows. Rows applied before the failure used to be saved under
  the failed job, and a failed database save left the import job and its background job running forever.
- A PDF import that fails after it was picked up marks its background job failed too, so it can be retried.
- Re-importing a row whose amount has more than 4 decimal places, or whose external id is longer than 200
  characters, is detected as a duplicate instead of being imported again.
- An Excel row whose category name is longer than 200 characters, or whose amount rounds to zero at four decimal
  places, is rejected on its own instead of failing the import.
- Retrying a failed Pluggy synchronization is refused with `409 Conflict` when the connection is revoked, needs
  reauthentication, or already has a synchronization pending or running. The retry used to be accepted and either
  stay pending forever or fail with a server error.
- Each installment of a plan lands in the billing cycle after the previous one, including purchases made on the
  29th to the 31st. Before, two installments could share a statement. The plan's total now always equals the sum
  of its installments.
- Editing the description, category or tags of a statement payment's card leg no longer adds the payment to a
  statement and lowers that statement's total.
- Budget periods anchored on the 29th to the 31st are now contiguous. Before, days such as 28 to 30 March were in
  no period, so their expenses were never counted.
- Net position and goal progress count an investment movement dated on its valuation day the same way the
  investment endpoints do.
- Recording an investment movement returns the position computed from the latest valuation.
- A cross-currency statement payment that converts to less than the card currency's minor unit is refused with
  `400 Bad Request` instead of failing with a server error.
- Audit entries for Excel and PDF imports and for data exports record the queued job.
- Queries stop when the client disconnects.
- Native core: recovery codes ignore case and surrounding whitespace, names are trimmed, and a secret's length is
  counted in characters with the 1024-character maximum enforced, as in the HTTP API. Creating a second local
  account returns the HTTP API's message, and a storage failure returns `500` instead of `409`.
- Native core: a database migrated from schema version 1 no longer copies its accounts again on every
  initialization. Hard-deleted accounts came back, and erasing the account always failed.
- Native core: concurrent updates of the same record, such as assigning two tags at once, no longer overwrite each
  other. A soft-deleted record cannot be updated (`404`), and `isDeleted`, `createdAt` and `updatedAt` are set by
  the core, not by the request body.
- Native core: import-job routes no longer return export jobs, and the export route no longer returns import jobs.
- Native core: imports and exports that earlier versions reported as completed without processing them are now
  reported as failed, with the reason, so a file that was never imported no longer looks imported.
- Native core: reassigning a category's transactions, merging counterparties and suggesting a counterparty's
  category apply the HTTP API's rules, messages and statuses. Before, reassigning and merging only stamped the source
  record and reported success, and the suggestion was always an empty list. A transaction or recurring rule that
  names a counterparty is now linked to it, matched by trimmed, case-insensitive name and created when missing, as
  over HTTP; a name longer than 200 characters is refused. Transactions and rules recorded offline before this
  version are linked the first time the core starts.
- The generated C header no longer contains `/*` inside a comment, which made C compilers warn about a nested
  comment.
- Native core: an account balance applies `asOf`, as the HTTP API does, and rejects an `asOf` outside 1900 to 2100.
- Native core: a manual exchange rate recorded for a pair and date whose earlier rate was deleted takes effect.

### Security

- Native core: local account recovery and recovery-code regeneration are unavailable (`404`) when local
  authentication is disabled, as in the HTTP API. Before, a recovery code still issued a session.
- Native core: recovering a local account takes the same time for an unknown name as for a known one.
- Personal data archives replace backslashes in attachment file names, so an archive extracted on Windows cannot
  write outside its folder.

## [1.0.0] - 2026-09-19

### Added

- Authentication with Heimdall tokens, profile provisioning on first access, and Heimdall sign-in, credential and
  two-factor management proxied through the Fortuna API.
- A desktop local account for offline mode, with sign-in, recovery codes and their regeneration.
- Supported currencies, exchange rates synchronized from the Banco Central do Brasil's PTAX service or recorded
  manually, and figures converted to a display currency.
- Financial accounts with derived balances, credit cards with billing cycles, statements and settlement, and
  investments with movements, valuations and positions.
- Transactions, transfers, installment purchases, recurring transactions and reconciliation.
- Categories, tags, counterparties, budgets and goals.
- Ingestion from Pluggy connections, Excel workbooks and Nubank credit card invoice PDFs, with import job
  monitoring, retries and review of imported records.
- Attachments, tabular queries, chart aggregations with drill-down, net position, cash-flow projections, committed
  obligations, and CSV, Excel and PDF exports.
- Two-stage deletion and restoration of records, the audit trail, processing consent, a complete personal data
  export and account erasure.
- PostgreSQL for shared deployments and SQLite for desktop offline mode, plus a native desktop core exposing the
  offline operation surface through a C ABI.
- A public liveness check that reports the API contract version, an administrator-only detailed health check, and
  Prometheus metrics on a private port.

[Unreleased]: https://github.com/artur-rios/fortuna-api/compare/v4.7.0...HEAD
[4.7.0]: https://github.com/artur-rios/fortuna-api/compare/v4.6.1...v4.7.0
[4.6.1]: https://github.com/artur-rios/fortuna-api/compare/v4.6.0...v4.6.1
[4.6.0]: https://github.com/artur-rios/fortuna-api/compare/v4.5.1...v4.6.0
[4.5.1]: https://github.com/artur-rios/fortuna-api/compare/v4.5.0...v4.5.1
[4.5.0]: https://github.com/artur-rios/fortuna-api/compare/v4.4.1...v4.5.0
[4.4.1]: https://github.com/artur-rios/fortuna-api/compare/v4.4.0...v4.4.1
[4.4.0]: https://github.com/artur-rios/fortuna-api/compare/v4.3.0...v4.4.0
[4.3.0]: https://github.com/artur-rios/fortuna-api/compare/v4.2.0...v4.3.0
[4.2.0]: https://github.com/artur-rios/fortuna-api/compare/v4.1.0...v4.2.0
[4.1.0]: https://github.com/artur-rios/fortuna-api/compare/v4.0.1...v4.1.0
[4.0.1]: https://github.com/artur-rios/fortuna-api/compare/v4.0.0...v4.0.1
[4.0.0]: https://github.com/artur-rios/fortuna-api/compare/v3.1.0...v4.0.0
[3.1.0]: https://github.com/artur-rios/fortuna-api/compare/v3.0.0...v3.1.0
[3.0.0]: https://github.com/artur-rios/fortuna-api/compare/v2.2.0...v3.0.0
[2.2.0]: https://github.com/artur-rios/fortuna-api/compare/v2.1.0...v2.2.0
[2.1.0]: https://github.com/artur-rios/fortuna-api/compare/v2.0.0...v2.1.0
[2.0.0]: https://github.com/artur-rios/fortuna-api/compare/v1.0.0...v2.0.0
[1.0.0]: https://github.com/artur-rios/fortuna-api/releases/tag/v1.0.0
