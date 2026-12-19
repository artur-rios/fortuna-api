# Personal-data archive import (Project 2, plan 2 of 4) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** fortuna-api and the native core each restore a personal-data archive written by either of them, keeping public ids, timestamps and soft-deleted state, in `empty` or `replace` mode, all or nothing.

**Architecture:** The hosted API's archive (schema version 1, written by `EfPersonalDataArchiveBuilder`, with JSON Schemas per part) is the one format. The API restores it generically, reversing the builder over the EF model. The core, whose records are API-response documents, translates in both directions in one Rust module: it **writes** the API's format (changing today's core archive) and **reads** it back into its records, keeping the archive fields it does not serve in a side column so a round trip loses nothing. Two committed fixture archives, one written by each side, prove each restores the other's in CI without running both.

**Tech Stack:** .NET 10 / EF Core; Rust (`native/fortuna-core`, rusqlite, zip, serde_json); xUnit v3; cargo test.

**Spec:** `docs/superpowers/specs/2026-12-18-fortuna-billing-and-sync-design.md` (Project 2, "Moving data up and down") and pull request #335: System Requirements FR-EX-16…22, FR-BL-14, §5.1; Use Case UC-92; Business Rule BR-56.

**Depends on:** plan 1 (`2026-12-19-billing-server.md`) Task 3 (`ISubscriptionStore.UsageAsync`), Task 8 (`SubscriptionGateMiddleware`, which covers the new routes) and Task 9 (`IUserDataPurge`). Work on the same `feature/billing` branch after plan 1, or on `feature/archive-import` from `develop` once plan 1 has merged.

## Global Constraints

- Format: the API's archive as it is — `manifest.json` (`schemaVersion: 1`, `archiveType: "fortuna-personal-data"`, `parts[{name,path,schema,count}]`, `attachments`), `data/<part>.json` (`{schemaVersion: 1, records}`), `schemas/<part>.schema.json`, attachment files at `attachments/{publicId:N}/{safeFileName}`. Money as invariant decimal strings. FR-EX-22: the core writes exactly these parts, fields and paths.
- Restored parts (FR-EX-19): profile (display name and display currency only), financial-accounts, credit-cards, credit-card-statements, investments, investment-movements, investment-valuations, transactions, transfers, installment-plans, recurring-transactions, categories, tags, counterparties, budgets, goals, attachments, import-jobs, imported-records. Never restored: local-account, connections, connection-resources, processing-consents, audit-entries, export-history. A part that is not restored may be present or absent.
- Modes: `empty` (refused `409 Conflict`, code `account-not-empty`, while any record but the profile exists) and `replace` (purge every record as plan 1's `IUserDataPurge` does, then restore). One transaction: refused or failed means unchanged.
- Refusals (FR-EX-21), each a job failure with a reason naming the part or file: not a ZIP; no or unreadable manifest; another `archiveType`; a `schemaVersion` other than 1; a listed part or attachment file missing; a record its entity's rules refuse; a reference to a record the archive does not contain (currencies are reference data, resolved by code, and an unknown currency code is a refusal); larger than `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES` (default 2 GiB, refused at upload with `413`).
- Routes: `POST /api/me/data-import` (multipart: `archive` file, `mode` = `empty` | `replace`) → `202 Accepted` with the job handle; `GET /api/me/data-import/{jobId}` → status `Pending | Running | Completed | Failed`, `counts` per part when completed, `reason` when failed; foreign, absent or expired handles `404`. Natively the same two routes, the archive as base64 `content` in the JSON body.
- Native size limit: the core refuses an archive over 512 MiB (`MAX_IMPORT_ARCHIVE_BYTES`) with a reason, so the web core never exhausts its memory.
- Tests: Given-When-Then names (`given_…_when_…_then_…` in Rust); `[UnitFact]`/`[FunctionalFact]`; one test project or class at a time; the Rust suite through `ci/native-build.sh`.
- Commits as in plan 1 (lowercase Conventional Commits, ≤ 50 characters, `Claude-Session` trailer, authored as the owner).

## Review Focus

1. **Soft-deleted records keep their state across a round trip:** a soft-deleted transaction archived by the API, restored by the core and archived again comes back soft-deleted with the same `updatedAt`. Pinned by the round-trip tests of Tasks 4 and 6.
2. **A record that references a soft-deleted parent:** restoring a live transaction whose category is soft-deleted succeeds (the archive is the truth; validation is about shape and references, not today's write rules about live parents). Test in Task 3.
3. **An archive with the same attachment file name twice** (two receipts named `receipt.pdf`): both restore, each under its own public id. Test in Task 3 and Task 6.
4. **A restore interrupted halfway** (the process stops): nothing is left, and the job runs again from the start (FR-IM-21). Test in Task 3.
5. **The same archive imported twice in `replace` mode** gives an identical account (FR-EX-20). Test in Task 3 and Task 6.

---

### Task 1: The format contract and the API's fixture

**Files:**
- Create: `docs/archive-format.md` — per restored part, a table: archive field (as the API writes it), type, the core resource and field it maps to (`publicId` → `id`; `<x>Id` references → the core's `<x>Id`; `currencyCode` stays; fields the core does not serve marked *kept aside*), and the core fields not in the archive (computed outputs, such as `counterpartyName`, `nextOccurrences`) marked *derived, not archived*.
- Create: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Archives/ArchiveFixtureSeed.cs` (seeds one profile with at least two records of every restored part, a soft-deleted transaction, a soft-deleted category referenced by a live transaction, two attachments both named `receipt.pdf`, an installment plan, a transfer, a recurring rule, an import job with imported records, a connection and an audit trail)
- Create: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Archives/ApiArchiveFixtureTests.cs`
- Create: `native/fortuna-core/tests/fixtures/archives/api-v1.zip` (written by the test below)

**Interfaces:**
- Produces: `ArchiveFixtureSeed.SeedAsync(AppDbContext, long userId, TimeProvider) → Task<ArchiveFixtureIds>`; `docs/archive-format.md` is the mapping Tasks 2, 5 and 6 implement.
- Produces: `ArchiveComparer` (test support, C#) — compares two archives part by part, ignoring `manifest.generatedAt`/`expiresAt` and the never-restored parts, sorting records by `publicId`.

- [ ] **Step 1: Write the test** `GivenSeededAccount_WhenArchived_ThenMatchesCommittedApiFixture`: builds the archive with `EfPersonalDataArchiveBuilder` at a fixed clock and compares it with `native/fortuna-core/tests/fixtures/archives/api-v1.zip` through `ArchiveComparer`; with `FORTUNA_WRITE_ARCHIVE_FIXTURES=1` it writes the fixture instead.
- [ ] **Step 2: Run** it with `FORTUNA_WRITE_ARCHIVE_FIXTURES=1`, then without — PASS.
- [ ] **Step 3: Write `docs/archive-format.md`** from the fixture's `schemas/*.schema.json` and the core's records (`native/fortuna-core/src/operation.rs` record shapes, and the OpenAPI output schemas in `docs/openapi/fortuna.json`). Every field of every restored part appears exactly once.
- [ ] **Step 4: Commit** `test: fix the api's archive as the shared format`.

### Task 2: The API's restore engine

**Files:**
- Create: `src/Application/ArturRios.Fortuna.Shared/Exports/IPersonalDataArchiveRestorer.cs`; `src/Infrastructure/ArturRios.Fortuna.Data/Exports/EfPersonalDataArchiveRestorer.cs`, `ArchiveReader.cs` (opens and validates the ZIP and manifest), `ArchiveRestoreOrder.cs` (parts in dependency order: categories, tags, counterparties, financial-accounts, credit-cards, credit-card-statements, investments, investment-movements, investment-valuations, import-jobs, imported-records, installment-plans, recurring-transactions, transactions, transfers, budgets, goals, attachments)
- Test: `tests/Infrastructure/ArturRios.Fortuna.Data.Tests/Exports/ArchiveReaderTests.cs`, `PersonalDataArchiveRestorerTests.cs`

**Interfaces:**
- Produces: `IPersonalDataArchiveRestorer.RestoreAsync(long userId, Stream archive, ArchiveImportMode mode, CancellationToken) → Task<ArchiveRestoreResult>`; `enum ArchiveImportMode { Empty = 1, Replace = 2 }`; `record ArchiveRestoreResult(bool Succeeded, string? Reason, IReadOnlyDictionary<string,int> Counts)`; reason constants in `src/Application/ArturRios.Fortuna.Shared/Messages/ArchiveImportMessages.cs`.
- Behaviour: reverse of the builder over the EF model — each record's `publicId` becomes the entity's `PublicId`; `<name>Id` references are resolved to the internal key of the record restored with that public id (first from this archive, never from another user); `<name>Code` currencies resolved by code; `<name>Ids` many-to-many restored; timestamps and `IsDeleted` set directly (through EF property access, bypassing the lifecycle methods); attachment bytes written through `IAttachmentStore` and removed again if the transaction rolls back (the erasure store's compensation pattern); the profile's display name and currency updated; `userId` references always the importing user. Fields the API does not have (written by a newer archive) are a refusal.

- [ ] **Step 1: Write the failing tests** — `ArchiveReader`: `GivenNotZip_WhenRead_ThenRefusedNotAZip`; `GivenNoManifest_WhenRead_ThenRefused`; `GivenOtherArchiveType_WhenRead_ThenRefused`; `GivenSchemaVersion2_WhenRead_ThenRefused`; `GivenListedPartMissing_WhenRead_ThenRefusedNamingIt`; `GivenListedAttachmentMissing_WhenRead_ThenRefusedNamingIt`. Restorer (Testcontainers PostgreSQL, the Task 1 seed archived then restored into a second user): `GivenApiFixture_WhenRestoredIntoEmptyAccount_ThenArchivingAgainMatches` (`ArchiveComparer`); `GivenLiveTransactionOnDeletedCategory_WhenRestored_ThenBothRestored` (Review Focus 2); `GivenTwoReceiptsSameName_WhenRestored_ThenBothFilesStored` (Review Focus 3); `GivenDanglingReference_WhenRestored_ThenRefusedAndNothingWritten`; `GivenUnknownCurrency_WhenRestored_ThenRefused`; `GivenFailureMidway_WhenRestored_ThenNoRowsAndNoFilesRemain` (a store that throws on the second attachment — Review Focus 4); `GivenEmptyModeAndExistingRecord_WhenRestored_ThenRefusedAccountNotEmpty`; `GivenReplaceTwice_WhenRestored_ThenSameAccount` (Review Focus 5); `GivenArchiveWithConnectionsAndAudit_WhenRestored_ThenNeitherRestored`.
- [ ] **Step 2: Run** `dotnet test tests/Infrastructure/ArturRios.Fortuna.Data.Tests --filter "FullyQualifiedName~Archive"` — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: restore a personal-data archive`.

### Task 3: The import routes and job

**Files:**
- Modify: `src/Presentation/ArturRios.Fortuna.WebApi/Configuration/FortunaOptions.cs` (`ArchiveImportMaximumBytes`, `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES`, default `2_147_483_648`)
- Create: `src/Domain/ArturRios.Fortuna.Domain/Exports/DataImport.cs` (job record like `DataExport`: `PublicId`, `UserId`, `Mode`, `Status`, `StorageKey`, `Counts` JSON, `Reason`, `ExpiresAt` = completion + `FORTUNA_EXPORT_RETENTION_HOURS`), its map and the `AddDataImports` migrations (PostgreSQL and SQLite, as plan 1 Task 3)
- Create: `RequestPersonalDataImportCommand` (+ validator, handler), `PersonalDataImportJobHandler` (job type `"personal-data-import"`), `GetPersonalDataImportQuery`; routes on `MeController` (`[RequestSizeLimit]` from the option; `[BillingGate(BillingGates.AttachmentQuota)]` is **not** used here, because the size that counts is the archive's attachments, not the upload's)
- Modify: `EfUserErasureStore` and plan 1's `EfUserDataPurge` (delete the user's `DataImport` rows and stored archives); `PersonalDataArchiveCoverage` (data imports excluded, reason "import job state")
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Archives/DataImportEndpointsTests.cs`

**Interfaces:**
- Consumes: `IPersonalDataArchiveRestorer` (Task 2); `ISubscriptionStore.UsageAsync` and `PlanCatalog.AttachmentBytes` (plan 1). With payments on, the quota (FR-BL-14, UC-92 AF-03) is the archive's attachments — the uncompressed sizes of its `attachments/` entries, read from the ZIP's central directory — plus, in `empty` mode only, the account's current attachment bytes. The handler checks it before storing anything and answers `413` with `BillingRefusal{Code = "attachment-quota", StoredBytes, AllowedBytes}`; the job checks it again from the manifest (the entries may lie about their size) and fails with reason `attachment-quota`.
- The handler stores the upload through `IAttachmentStore` at `imports/archives/{userPublicId:N}/{importPublicId:N}.zip` and deletes it when the job finishes, either way.

- [ ] **Step 1: Write the failing tests** — `GivenArchive_WhenImported_Then202ThenCompletedWithCounts`; `GivenEmptyModeAndRecords_WhenImported_Then409AccountNotEmpty` (decided at the request, nothing stored); `GivenTooLarge_WhenImported_Then413`; `GivenInvalidMode_WhenImported_Then400`; `GivenRefusedArchive_WhenJobRuns_ThenFailedWithReason`; `GivenOverQuotaWithPaymentsOn_WhenImported_Then413AttachmentQuotaAndNothingStored` and `GivenEntrySizesUnderstated_WhenJobRuns_ThenFailedAttachmentQuota` (both in plan 1's `Billing` collection); `GivenOtherUsersHandle_WhenRead_Then404`; `GivenNoSubscriptionWithPaymentsOn_WhenImported_Then402` (the plan-1 gate covers the route); `GivenRestart_WhenJobPending_ThenRunsAgain`.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: import a personal-data archive`.

### Task 4: The core writes the shared format

**Files:**
- Create: `native/fortuna-core/src/archive_format.rs` — the mapping of `docs/archive-format.md`: `fn to_archive_record(resource: &str, body: &Value, extra: Option<&Value>) -> Result<Value, ArchiveError>` and `fn from_archive_record(part: &str, record: &Value) -> Result<(String /* resource */, Value /* body */, Option<Value> /* extra */), ArchiveError>`; `const RESTORED_PARTS: [&str; 19]`.
- Modify: `native/fortuna-core/src/personal_archive.rs` (`build()` writes each record through `to_archive_record`, the profile as the API's profile part, attachments at `attachments/{id:N}/{safeFileName}` — the API's hyphen-free form — and the API's JSON Schemas, copied from the API fixture into `native/fortuna-core/src/archive_schemas/` and embedded with `include_str!`)
- Modify: `native/fortuna-core/src/persistence.rs` (schema version 10: `ALTER TABLE native_offline_record ADD COLUMN archive_extra_json TEXT`)
- Create: `native/fortuna-core/tests/fixtures/archives/core-v1.zip` (written by the test below)

**Interfaces:**
- Produces: `archive_format::{to_archive_record, from_archive_record, RESTORED_PARTS}`; the `archive_extra_json` column, read and written only by the archive code.

- [ ] **Step 1: Write the failing tests** in `personal_archive.rs`'s `mod tests`: `given_seeded_core_when_archived_then_parts_and_fields_match_api_schemas` (every record of every part validates against the embedded schema; field sets equal the schema's properties); `given_seeded_core_when_archived_then_matches_committed_core_fixture` (with `FORTUNA_WRITE_ARCHIVE_FIXTURES=1` it writes `tests/fixtures/archives/core-v1.zip`); `given_attachment_when_archived_then_path_has_no_hyphens`. In `archive_format.rs`: `given_each_resource_when_mapped_there_and_back_then_identical` (property-style over one sample per resource).
- [ ] **Step 2: Run** `cargo test --manifest-path native/fortuna-core/Cargo.toml archive` — FAIL.
- [ ] **Step 3: Implement**; update the existing `given_native_owner_data_when_personal_archive_completes_then_zip_is_complete_exact_and_secret_free` to the new field names.
- [ ] **Step 4: Run** with the fixture flag, then without; then `ci/native-build.sh` — PASS.
- [ ] **Step 5: Commit** `feat: write the api's archive format natively`.

### Task 5: The API restores the core's fixture

**Files:**
- Test: `tests/Infrastructure/ArturRios.Fortuna.Data.Tests/Exports/CoreArchiveRestoreTests.cs`

- [ ] **Step 1: Write the test** `GivenCoreFixture_WhenRestored_ThenEveryRecordRestoredWithIdsTimestampsAndDeletion` — restores `native/fortuna-core/tests/fixtures/archives/core-v1.zip`, archives again, and compares with `ArchiveComparer` (the core has no connections or import evidence of Pluggy, so those parts are empty on both sides).
- [ ] **Step 2: Run** — it passes if Task 2 and Task 4 agree; any difference is fixed on the side `docs/archive-format.md` says is wrong.
- [ ] **Step 3: Commit** `test: restore the core's archive on the server`.

### Task 6: The core's import routes

**Files:**
- Modify: `docs/openapi/fortuna.json` (regenerated after Task 3 — the routes exist already), `native/fortuna-core/build.rs` (`long_running` adds `/api/me/data-import`; nothing excluded), `native/fortuna-core/src/operation.rs` (branches for `POST /api/me/data-import` and `GET /api/me/data-import/{jobId}`), `native/fortuna-core/src/persistence.rs` (`restore_archive(owner, records, attachments, mode)` in one transaction: `replace` deletes the owner's records, jobs and archives but not the profile or the local account; inserts with the archive's `id`, `createdAt`, `updatedAt`, `isDeleted` without the `insert()` overwrite; the attachment bytes into the record's `content`; one audit entry `DataImport`)
- Create: `native/fortuna-core/src/archive_import.rs` (reads and validates the ZIP as Task 2's `ArchiveReader` does, `MAX_IMPORT_ARCHIVE_BYTES = 512 * 1024 * 1024`)
- Modify: the hard-coded counts (`src/lib.rs`: 116 → 118 and 123 → 125), `README.md:150`, `native/README.md:149`, `docs/requirements/System Requirements Document.md` §5 ("116 generated offline route exports" → 118), `include/fortuna_core.h` (regenerated by the build)

**Interfaces:**
- Consumes: `archive_format::from_archive_record` (Task 4).
- Produces: exports `fortuna_api_me_data_import_post` and `fortuna_api_me_data_import_by_job_id_get`, answering as the HTTP routes.

- [ ] **Step 1: Write the failing tests** in `src/lib.rs`'s end-to-end module: `given_api_fixture_when_imported_into_empty_core_then_archiving_again_matches_fixture` (Review Focus 1); `given_core_with_records_when_imported_empty_then_409_account_not_empty`; `given_replace_twice_when_imported_then_same_records` (Review Focus 5); `given_two_receipts_same_name_when_imported_then_both_kept` (Review Focus 3); `given_dangling_reference_when_imported_then_failed_and_core_unchanged`; `given_archive_over_limit_when_imported_then_refused_with_reason`; `given_import_job_when_read_by_another_token_then_404`. Also the `single-connection` feature run.
- [ ] **Step 2: Run** `cargo test --manifest-path native/fortuna-core/Cargo.toml import` — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `ci/native-build.sh` — PASS (header regenerated and committed in the same change); `node native/fortuna-core/web/worker.test.mjs` if the web dispatch table is tested there.
- [ ] **Step 5: Commit** `feat: import an archive into the native core`.

### Task 7: Documents

**Files:**
- Modify: `CHANGELOG.md` (`[Unreleased]` → Added: archive import on both sides, `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES`, migration `AddDataImports`, core schema version 10, two new native exports; Changed: the core's archive now has the API's fields and attachment paths), `README.md` (backlog row UC-92 ✅)
- [ ] **Step 1: Run** `python3 scripts/openapi.py --check`, `dotnet test src/ArturRios.Fortuna.sln -m:1 --filter Category=Unit`, then `ci/test.sh` alone — all exit 0.
- [ ] **Step 2: Commit** `docs: record the archive import`.

After merging, fortuna-ui takes the new header and bindings (plan 3, Task 1).
