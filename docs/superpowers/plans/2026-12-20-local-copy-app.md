# Local copies in the app (fortuna-ui) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A subscriber keeps a copy of their data on the device and works in it offline. fortuna-ui sends the copy's outbox to the server, takes in the server's feed, shows every refusal as a conflict, and drops nothing silently.

**Architecture:** A device holding a copy stays in connected mode, with the core beside the server. A marker in preferences (`InstanceConfig.localCopy`) has `coreDispatcherProvider` build the core. `LocalCopyAccess` opens the core with the device key from secure storage. `dioProvider` gets a `RoutingHttpClientAdapter` that sends each request to the core or the server by its route. A `local_copy` feature holds the replica client (core), the sync client (server), the cycle and its triggers, and the screens. Starting a copy reuses billing's `LocalCoreSession` for the core check, the replica start and the job polling, and switches the data path only once the copy is complete.

**Tech Stack:** Flutter 3.50.1, Riverpod, go_router, dio + the generated `fortuna_api_client`, `flutter_secure_storage`, flutter_test.

**Spec:**
- The design: fortuna-api `docs/superpowers/specs/2026-12-20-fortuna-local-copy-sync-design.md` (on fortuna-api `feature/local-copy-requirements`), §3.5–3.7.
- **The binding contract:** `docs/superpowers/plans/2026-12-20-local-copy-contract.md`. Use §2 (headers, roles, refusals), §3 (server routes) and §4 (replica operations, the core's `replica-server-only` list) exactly as written. This plan does not restate them.
- fortuna-ui `docs/requirements` on `feature/local-copy-requirements`:
  - System Requirements §3.18 FR-SY-01…17, FR-SE-36, the qualified FR-SE-18/19/20, FR-CF-06/12/13 and FR-DA-02, §4.10, and §5.2 (`/settings/device`, `/settings/device/conflicts`);
  - Use Cases UC-55…61 and §4.5;
  - Business Rules BR-47…50.

**Depends on:**
- fortuna-api's `2026-12-20-local-copy-server.md` and `2026-12-20-local-copy-core.md`, both merged into fortuna-api `develop` and mirrored to GitHub. **This plan runs only after both.**
  - header-drift compares the vendored header with the mirror's `develop`.
  - api-client-drift and bindings-drift regenerate from the contract and header copied from that `develop`.
- No released core has the replica operations before then. As the billing app plan did:
  - `native/CORE_VERSION` names the fortuna-api `develop` merge commit that carries the core plan;
  - every test here runs against fake dispatchers, and `flutter test` never loads a core.
- Branch `feature/local-copy` in fortuna-ui, from `develop`.

## Global Constraints

- **Contract.** Contract §2–4 exactly. Records, changes and rates go from the server to the core as decoded JSON, never through a Dart model of a record. Every server and core answer is read from the envelope's `data`. Failures go through `failureFromDioException`, whose `Failure.code` is `data.code`. Every contract code, the server's and the core's alike (`changed-since`, `cursor-expired`, `invalid-cursor`, `id-taken`, `not-a-replica`, `outbox-not-empty`, `core-not-empty`, `replica-server-only`, `attachment-not-downloaded`), is read from `data.code` only, and the message from `errors[0]`. No branch reads a message, a status alone or `errors`, to tell codes apart. This covers `SendRefused.code` and the routing adapter's check of an attachment answer, which reads the core's body the same way.
- **An outbox entry's `route`** is the concrete path the core executed (`/api/transactions/9b1…`). The replayer sends it as is, and never derives a target record from it.
- **`If-Match`.** A replay sends the entry's `ifMatch` (the core's base version) as `If-Match` when it isn't null, and no `If-Match` when it is null (contract §4).
- **Uploads.** An entry's `upload` is rebuilt as `multipart/form-data` with the file in the field **`File`** (the API's name), its file name and its content type.
- **The core's session.** On a core 401 in a local copy, the app reopens the session with `fortuna_replica_open` and retries once. A core 401 never reaches `onUnauthenticated`, and never ends the server session.
- **The data path in a copy.**
  - A request goes to the core when `resolveCoreRoute` resolves it and `isReplicaServerOnly` does not hold. Otherwise it goes to the server.
  - `isReplicaServerOnly` is contract §4's list, exactly.
  - Offline, a server-bound request fails as it does today (`instanceUnreachableMessage`). That is FR-SY-05's existing message.
- **Who sync sends for.** The app sends the outbox, reads the feed and redoes changes only while the session is `SignedIn` with `server == ServerSession.verified`, and only for the copy's subject (FR-SE-36, BR-49).
- **Timings and sizes.**

  | What | Value |
  | --- | --- |
  | Cycle triggers | at start; on resume; 3 s after the last local write (this plan's "a few seconds"); every 5 min |
  | Backoff | 5 s, doubling to 5 min; reset by a completed cycle |
  | Feed page | `limit=500` |
  | `/api/sync/records` | ≤ 200 ids per call |
  | Outbox read | `limit=100` |
  | Missing attachments read | `limit=20` |
  | Attachments on the web | stop when `storageEstimate` leaves < 100 MiB |

- **The server's answer to a sent change** (FR-SY-10):

  | Answer | What happens |
  | --- | --- |
  | 2xx | settle |
  | No response, a timeout, a 5xx | stop, then back off |
  | 401 | pause until sign-in |
  | 402 | pause for payment |
  | 400, 403, 404, 409, 412, 413, 422 | refuse the change, fetch the records, apply them, go on with the next change |
  | Any other status | stop, then back off. Nothing is refused on a status the requirement doesn't list. |

- **The device key.**
  - It is 32 bytes from `Random.secure()`, base64.
  - It lives in secure storage only, under `fortuna.localCopy.deviceKey`.
  - It goes only to the core, in `replica/start` and `replica/open`. It never appears in preferences, a log or a server request (FR-SY-04).
- **Preferences.**
  - `deviceMode`: `keepCopy`, or absent for server only. Kept after sign-out.
  - `localCopy`: JSON `{address, subject}`. Written only once a copy is complete, and removed when it is erased.
- **Fixed copy:**
  - "Server only" · "Keep a copy on this device"
  - "Synced" · "1 change waiting" / "{n} changes waiting" · "Offline" · "Paused — sign in" · "Paused — payment" · "1 conflict" / "{n} conflicts"
  - "Another tab keeps this device's copy. This tab works on the server."
  - "Taking a fresh copy of your data…" · "Resolve the conflicts to catch up with the server."
  - "This device is taking a fresh copy of your data. Try again in a moment."
  - "This file is not on this device yet. It opens when you're online."
  - "Redo" · "Discard" · "Redo needs a connection."
  - "Sending your changes needs a connection."
  - "{n} changes haven't reached the server." · "Send them" · "Save a copy and sign out" · "Cancel"
  - "{n} changes made on this device won't reach the server. They stay on this device." · "Keep this device's copy"
  - "This device's copy could not be opened."
  - The reason "depends on a refused change" is the core's text, shown as given.
- **Where the text lives.** The app has no ARB files on `develop`: the Operations document's `lib/l10n/` was never built, and every screen writes inline English. Text used in more than one place goes in `lib/features/local_copy/ui/local_copy_texts.dart`, as billing's `subscription_texts.dart` does. This plan adds no ARB file.
- **Tests.**
  - Names are Given-When-Then and cite UC/AF ids.
  - Controls are found by `Key('localCopy.…')`.
  - The clock comes only through `clockProvider` (`tool/check_boundaries.dart`).
  - Timers come through `syncTimersProvider` (Task 10), and waits through `dataMoveWaitProvider`.
  - Run with `~/sdk/flutter/bin/flutter test`, `flutter analyze`, `dart run tool/check_boundaries.dart` and `dart format --set-exit-if-changed lib test`.
  - Web and Android go through `ci-check` and the release build (Task 16).
- **Commits.** Lowercase Conventional Commits, ≤ 50 characters, a `Claude-Session` trailer, authored as the owner. The pull request changes no `yggdrasil.yml`.

## Review Focus

1. **A response lost after the server applied it.** The app may stop between the server's 2xx and `settle`. The next cycle sends the same entry with the same `Fortuna-Replay-Id`. The server answers from its receipt (`Fortuna-Replayed: true`), and the entry is settled once. There are no duplicates and no false conflict. Test in Task 8.
2. **The user writes while a cycle runs.** `replica/changes` answers 409 `outbox-not-empty`. The cycle sends again, then pulls, for at most 3 rounds. This is never shown as a failure, and never loops without end. Test in Task 8.
3. **The core's session expires after an hour of use** (`tokenLifetimeSeconds: 3600`). The core is reopened with `fortuna_replica_open` and the device key, and the request is retried once. A core 401 never reaches `onUnauthenticated`, which would end the server session. Test in Task 6, on the main dio and on the replica dio.
4. **The app is closed during a copy start** (the key is stored, the marker is not written). The core is as it was before the start (contract §4). The device is still server only. The next start clears the leftover key before anything else, and starting again works. Test in Task 9.
5. **A refusal answers more than 200 ids** (a cascade of dependants). `/api/sync/records` is read in chunks of 200, and every chunk is applied before the next entry is sent. Test in Task 8; the chunking itself in Task 4.

---

### Task 1: The contract, the core and the replica route table

**Files:**
- Modify (taken from fortuna-api `develop`, then regenerated):
  - `api/fortuna.json`, from fortuna-api `docs/openapi/fortuna.json`;
  - `packages/fortuna_api_client/**`, with `dart run tool/generate_api_client.dart`;
  - `native/include/fortuna_core.h`, from `native/fortuna-core/include/fortuna_core.h`;
  - `lib/core/bindings/fortuna_bindings.dart` and `fortuna_routes.dart`, with `dart run tool/generate_bindings.dart`;
  - `native/CORE_VERSION`: the full sha of the `develop` merge carrying the core plan;
  - `native/README.md`: the `CORE_VERSION` paragraph names that merge, and one line says the replica routes are listed by hand in `replica_routes.dart`.
- Create: `lib/core/bindings/replica_routes.dart`:
  - `const replicaRoutes = <CoreRoute>[…]`: contract §4's 14 rows (method, route template, symbol), `fortuna_replica_conflict_refused` among them;
  - `const allCoreRoutes = <CoreRoute>[...coreRoutes, ...replicaRoutes]`.
- Modify:
  - `lib/core/bindings/core_route.dart`: `resolveCoreRoute`'s default `routes` becomes `allCoreRoutes`;
  - `lib/features/billing/domain/plans.dart`: `ServerOffer` gains `final bool localCopies` (default `false`);
  - `lib/features/billing/data/billing_repository.dart`: `offer()` reads `output.localCopies ?? false`.
- Test: `test/core/bindings/core_route_test.dart` (extend), `test/features/billing/data/billing_repository_test.dart` (extend).

**Interfaces:**
- Produces: `replicaRoutes`, `allCoreRoutes`, `ServerOffer.localCopies`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenReplicaStart_WhenResolved_ThenReplicaStartSymbol`: `POST /api/replica/start` → `fortuna_replica_start`.
  - `GivenConflictPath_WhenDiscardResolved_ThenIdCaptured`: `DELETE /api/replica/conflicts/c1` → `{'id': 'c1'}`.
  - `GivenConflictPath_WhenPutResolved_ThenConflictRefusedSymbol`: `PUT /api/replica/conflicts/c1` → `fortuna_replica_conflict_refused`.
  - `GivenMissingAttachments_WhenResolved_ThenMissingSymbol`.
  - `GivenVendoredHeader_WhenReplicaRoutesRead_ThenFourteenSymbolsDeclaredAndNoneGenerated`. It reads `native/include/fortuna_core.h`. `replicaRoutes` has exactly 14 entries with distinct symbols, every one matches `int <symbol>(`, and none is in `coreRoutes`.
  - `GivenServerOffersLocalCopies_WhenOfferRead_ThenLocalCopiesTrue`.
  - `GivenServerWithoutField_WhenOfferRead_ThenLocalCopiesFalse`.
- [ ] **Step 2: Run** `~/sdk/flutter/bin/flutter test test/core/bindings/core_route_test.dart test/features/billing/data/billing_repository_test.dart`. Expected: FAIL.
- [ ] **Step 3: Implement.** Copy and regenerate. Then run `ci/header-drift.sh`, `ci/api-client-drift.sh` and `ci/bindings-drift.sh`. Expected: exit 0.
- [ ] **Step 4: Run** the two test files, then `flutter analyze`. Expected: PASS, no issues.
- [ ] **Step 5: Commit** `build: take the local copy contract and core`.

### Task 2: The device mode, the device key and the copy marker

**Files:**
- Create: `lib/core/storage/device_key_store.dart`:
  - `abstract interface class DeviceKeyStore { Future<String?> read(); Future<void> write(String key); Future<void> clear(); }`;
  - `SecureDeviceKeyStore`, under `fortuna.localCopy.deviceKey`;
  - `InMemoryDeviceKeyStore`;
  - `deviceKeyStoreProvider`, which throws until overridden, as `tokenStoreProvider` does.
- Modify:
  - `lib/main.dart`: `startupOverrides` gains `required DeviceKeyStore deviceKeys`, and `main` passes `SecureDeviceKeyStore()`; also `test/main_test.dart`;
  - `lib/core/storage/preferences_store.dart`: `PreferenceKey.deviceMode` (`fortuna.preference.deviceMode`) and `PreferenceKey.localCopy` (`fortuna.preference.localCopy`).
- Modify: `lib/core/config/instance_config.dart`:
  - `@immutable class LocalCopyMarker { final String address; final String subject; }` with `toJson` / `fromJson`;
  - `InstanceConfig.localCopy` (`LocalCopyMarker?`), and `bool get holdsLocalCopy => mode != AppMode.local && localCopy?.address == address`;
  - `restore()` reads the marker once the address is resolved. A marker for another address is removed;
  - `Future<void> useLocalCopy(LocalCopyMarker marker)` and `Future<void> leaveLocalCopy()`;
  - `useInstance`, `useDefaultInstance` and `useLocalMode` throw `StateError` while `holdsLocalCopy`.
- Create:
  - `lib/features/local_copy/domain/identifiers.dart`: `String newDeviceKey()` and `String newReplayId()` (UUID v4, lowercase `"d"` format), both from `Random.secure()`;
  - `lib/features/local_copy/state/device_mode.dart`: `enum DeviceMode { serverOnly, keepCopy }` and `deviceModeProvider` (`AsyncNotifierProvider<DeviceModeController, DeviceMode>` with `Future<void> choose(DeviceMode)`).
- Test:
  - `test/core/storage/device_key_store_test.dart`;
  - `test/core/config/instance_config_test.dart` (extend);
  - `test/features/local_copy/domain/identifiers_test.dart`;
  - `test/features/local_copy/state/device_mode_test.dart`.

**Interfaces:**
- Produces: `DeviceKeyStore`, `deviceKeyStoreProvider`, `LocalCopyMarker`, `InstanceConfig.holdsLocalCopy`, `useLocalCopy`, `leaveLocalCopy`, `newDeviceKey`, `newReplayId`, `DeviceMode`, `deviceModeProvider`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenMarkerForThisAddress_WhenRestored_ThenHoldsLocalCopy`.
  - `GivenMarkerForAnotherAddress_WhenRestored_ThenNoCopyAndMarkerRemoved`.
  - `GivenLocalModeAndMarker_WhenRestored_ThenNoCopy`.
  - `GivenCopy_WhenLeft_ThenMarkerRemovedAndNoCopy`.
  - `GivenCopy_WhenUseInstance_ThenRefused`.
  - `GivenNewDeviceKey_WhenDecoded_Then32BytesAndTwoKeysDiffer`.
  - `GivenNewReplayId_WhenMade_ThenLowercaseGuidVersion4`.
  - `GivenNothingStored_WhenDeviceModeRead_ThenServerOnly`.
  - `GivenKeepCopyChosen_WhenReadInNewContainer_ThenKeepCopy`.
  - `GivenKey_WhenWrittenAndCleared_ThenGone`, for the in-memory store.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: keep the device mode and device key`.

### Task 3: The replica client (core side)

**Files:**
- Create: `lib/features/local_copy/domain/replica.dart`:
  - `ReplicaState {serverAddress, subject, cursor, pending, conflicts, missingAttachments, toRefresh}`, where `toRefresh` is `List<String>`: ids a `refuse` answered that no `records` call has applied yet;
  - `OutboxEntry {sequence, replayId, method, route, query, body, upload, assignedIds, baseVersions, ifMatch, madeAt}`, where `upload` is `OutboxUpload {fileName, contentType, content(base64)}?`, `assignedIds` is `Map<String, String>`, `baseVersions` is `Map<String, int>`, and `ifMatch` is `int?`;
  - `ReplicaConflict {entry, id, refusedAt, status, code, message, dependsOn}`;
  - `SettleHeaders {versions, purged, observed, superseded, records}`, with `factory SettleHeaders.fromResponseHeaders(Headers)` (`Fortuna-Versions`, and `Fortuna-Superseded`, `{}` when absent) and `Map<String, Object?> toJson()`. `Fortuna-Versions` has two forms (contract §2). The list form fills `versions` and `purged`, and `SettleHeaders` keeps `observed` (`List<String>`, always present in the list form, `[]` when none) for the read below; `toJson()` never sends it. **Before** `settle`, the sender reads through `GET /api/sync/records?ids=`, in chunks of 200, the bodies of **observed ∪ (versions − {target, unsuperseded assigned ids})** and passes them to `settle` as `records` (`[Change]`, in the settle body) (contract §2, R41). The target is the entry's target (the key of its `baseVersions`); the unsuperseded assigned ids are its `assignedIds` values that `superseded` doesn't name. The set holds every `observed` id (versions reported without the request having written the records, R35), an observed id that is also an unsuperseded assigned id included (a repeat's record, FR-SY-12, or a record a later write took from the replay in a crash-rule answer), the server ids in `superseded`, and every other record the request wrote, such as a card charge's statement or the transactions a category reassignment or counterparty merge moved (R38). Ids in `records` are stored at their own version and never substituted into later entries' base versions (R38a). The core takes no version without its body except the target's and those of the unsuperseded assigned ids, the records the write created: a version left without its body is not stored. The settlement has no `observed` key, so the core takes an observed assigned id sent without its body for one this write created, and substitutes its version into a queued edit made against the device's own creation body: a silent lost update. Its body in `records` is what prevents it. The range form, `{"range":{"after":"<cursor>","through":B}}`, leaves them empty and sets `SettleRange? range` (`{String after, int through}`). Before `settle`, the sender pages `GET /api/sync/changes?after=<cursor>` and stops at the first change whose `sequence` is greater than `through`, ignoring `rates`: each `upsert` goes into `versions` (`id` → `version`), each `purge` into `purged`, and each `upsert` of an id outside {target, unsuperseded assigned ids} also into `records` as it is (it carries the body at that version). It also reads `GET /api/sync/records?ids=` for the server ids in `superseded` and for every assigned id the range doesn't name (the range holds only what the request changed) and puts each `upsert`'s version into `versions` and the `upsert` into `records`, as for an `observed` id. It then clears `range`, so `toJson()` and the core only ever see the list form.
- Create: `lib/features/local_copy/data/replica_repository.dart`.
- Test: `test/features/local_copy/data/replica_repository_test.dart`, with `test/support/api_stub.dart`.

**Interfaces:**
- Produces `ReplicaRepository`, built by `HttpReplicaRepository.fromDio(Dio coreDio)`:
  - `Future<Result<ReplicaState>> state()`;
  - `Future<Result<List<OutboxEntry>>> outbox({int limit = 100})`;
  - `Future<Result<void>> settle(int sequence, SettleHeaders headers)`;
  - `Future<Result<List<String>>> refuse(int sequence, {required int status, String? code, required String message})`;
  - `Future<Result<void>> applyRecords(List<Map<String, Object?>> records)`;
  - `Future<Result<void>> applyChanges(Map<String, Object?> page)`;
  - `Future<Result<List<ReplicaConflict>>> conflicts()`;
  - `Future<Result<void>> discard(String conflictId)`;
  - `Future<Result<void>> refusedAgain(String conflictId, {required int status, String? code, required String message})`: `PUT /api/replica/conflicts/{id}`;
  - `Future<Result<List<String>>> missingAttachments({int limit = 20})`;
  - `Future<Result<void>> storeAttachment(String id, Uint8List content)`;
  - `Future<Result<void>> end({required bool keep})`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenOutboxPage_WhenRead_ThenEntriesInOrderWithUploadAssignedIdsBaseVersionsAndIfMatch` (versions as `int`; a null `ifMatch` stays null).
  - `GivenServerHeaders_WhenSettled_ThenBodyIsVersionsPurgedSupersededRecords`: `POST /api/replica/outbox/7/settle`, with the exact body.
  - `GivenNoSupersededHeader_WhenParsed_ThenEmptyMap`.
  - `GivenVersionsBesidesTargetAndCreated_WhenSettled_ThenTheirBodiesAreReadAndSentAsRecords`: a card charge's entry (target none, `id` assigned) answered with its statement's version: the statement's body is read and sent in `records`, the charge's is not (R38).
  - `GivenObservedAssignedId_WhenSettled_ThenItsBodyIsReadAndSentAsRecords` (R41): a create's entry (`id` assigned) answered as a repeat, its `id` in both `versions` and `observed`: the read asks exactly for that id, the settle body's `records` holds its `upsert` at the reported version, and the body has no `observed` key. The same answer with `observed: []` reads nothing and sends `records: []`.
  - `GivenRefusal_WhenRefused_ThenStatusCodeMessageSentAndIdsReturned`: `{status: 412, code: 'changed-since', …}`.
  - `GivenPage_WhenChangesApplied_ThenBodyIsThePageVerbatim`. A rate `"5.1234"` stays a string.
  - `GivenPendingEntry_WhenChangesApplied_ThenFailureCodeOutboxNotEmpty`.
  - `GivenNotAReplica_WhenStateRead_ThenFailureCodeNotAReplica`.
  - `GivenStateWithToRefresh_WhenRead_ThenIdsKept`.
  - `GivenKeep_WhenEnded_ThenBodyKeepTrue`.
  - `GivenRedoRefusedAgain_WhenRecorded_ThenPutStatusCodeMessage`: `PUT /api/replica/conflicts/c1` with `{status: 412, code: 'changed-since', message}`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: talk to the core's replica`.

### Task 4: The sync client (server side)

**Files:**
- Modify: `lib/core/network/api_client.dart`: `serverDioProvider`. It is a `Dio` on `instance.address` with the token interceptor, `onUnauthenticated` and `onPaymentRequired` as in `dioProvider`, and never a core.
- Create: `lib/features/local_copy/data/sync_server_repository.dart`.
- Test:
  - `test/features/local_copy/data/sync_server_repository_test.dart`;
  - `test/core/network/api_client_test.dart` (extend).

**Interfaces:**
- Consumes: `OutboxEntry`, `SettleHeaders` (Task 3).
- Produces:
  - `sealed class SendOutcome` with `SendSettled(SettleHeaders headers, {bool replayed})`, `SendRefused({required int status, String? code, required String message})` and `SendStopped(SyncStop reason, String message)`;
  - `enum SyncStop { unreachable, signIn, payment }`;
  - `const refusedStatuses = {400, 403, 404, 409, 412, 413, 422}`.
- Produces `SyncServerRepository`, through `syncServerRepositoryProvider` over `serverDioProvider`:
  - `Future<SendOutcome> send(OutboxEntry entry, {String? replayId, int? baseVersion})`;
  - `Future<Result<Map<String, Object?>>> changes({String? after, int limit = 500})`;
  - `Future<Result<List<Map<String, Object?>>>> records(List<String> ids)`: chunks of 200, in the order asked;
  - `Future<Result<Uint8List>> attachment(String id)`.
- How `send` builds the request:
  - It sends the entry's method, route and query.
  - `Fortuna-Replay-Id` is `replayId ?? entry.replayId`.
  - `Fortuna-Assigned-Ids` is the JSON of `entry.assignedIds`, sent when it isn't empty.
  - `If-Match` is `"<baseVersion ?? entry.ifMatch>"`, sent only when `entry.ifMatch` isn't null.
  - Without an upload, the body is `jsonEncode(entry.body)` as a `String`, which `RequestBodyInterceptor` leaves untouched, so the body goes verbatim.
  - With an upload, the body is a `FormData`: each body field as a string, and the file in the field `File` (`MultipartFile.fromBytes`, its file name and `DioMediaType.parse(contentType)`), the API's field name for `POST /api/transactions/{id}/attachments`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenUpdateEntry_WhenSent_ThenReplayAssignedIdsAndIfMatchHeaders`: `If-Match` is `"42"`.
  - `GivenIfMatch_WhenSent_ThenSentAsGivenNeverFromThePath`: the route holds other ids; `If-Match` is still `"<entry.ifMatch>"`.
  - `GivenNullIfMatch_WhenSent_ThenNoIfMatchHeader`.
  - `GivenBodyWithDecimalAndNull_WhenSent_ThenBodySentVerbatim`.
  - `GivenUploadEntry_WhenSent_ThenMultipartWithCapitalFileFieldNameTypeAndBytes`: the part is named `File`, not `file`.
  - `GivenOkWithHeaders_WhenSent_ThenSettledWithVersionsPurgedSupersededRecords`.
  - `GivenReplayedAnswer_WhenSent_ThenSettledReplayed`.
  - `GivenEachRefusedStatus_WhenSent_ThenRefusedWithCodeAndApiMessage`, one test per status in `refusedStatuses`.
  - `GivenNoResponseTimeout503Or429_WhenSent_ThenStoppedUnreachable`.
  - `Given401_WhenSent_ThenStoppedSignIn`.
  - `Given402_WhenSent_ThenStoppedPayment`.
  - `GivenRedoBaseVersion_WhenSent_ThenIfMatchFromOverride`.
  - `Given500Ids_WhenRecordsRead_ThenCallsOf200200And100InOrder` (Review Focus 5).
  - `GivenExpiredCursor_WhenChangesRead_ThenFailureCodeCursorExpired`.
  - `GivenServerDio_WhenRequestSent_ThenInstanceAddressWithBearer`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: send changes and read the server's feed`.

### Task 5: Opening the copy

**Files:**
- Create: `lib/core/network/local_copy_access.dart`:
  - `copyHeldElsewhereProvider` (`NotifierProvider<…, bool>`);
  - `localCopyAccessProvider` (`NotifierProvider<LocalCopyAccess, CopyAccessState>`).
- How `LocalCopyAccess` opens the copy:
  - It reads the `DeviceKeyStore` and calls `dispatcher.call('fortuna_replica_open', …)` directly, with an empty token and `body: {deviceKey}`.
  - On 200 it holds the token and `expiresAt`, in memory only.
  - On 401 the state is `CopyAccessFailed`.
  - On 409 `not-a-replica` the state is `CopyAccessNotAReplica`.
  - On `CoreUnavailable(openElsewhere)` the state is `CopyAccessElsewhere`, and `copyHeldElsewhereProvider` becomes true.
- Modify:
  - `lib/core/network/api_client.dart`: `coreDispatcherProvider` also builds when `instance.holdsLocalCopy && !ref.watch(copyHeldElsewhereProvider)`;
  - `lib/features/billing/data/local_core_session.dart`: `open` refuses with `openElsewhereCode` while `holdsLocalCopy`;
  - `lib/features/billing/state/data_move_controller.dart`: `localDataDecisionProvider` answers `LocalDataDecision.none` while `holdsLocalCopy`, without opening a session;
  - `lib/features/data_safety/ui/core_problem_notice.dart`: `openElsewhere` is not shown while `holdsLocalCopy`, because the tab works server only (FR-SY-15).
- Create: `lib/features/local_copy/data/replica_providers.dart`:
  - `replicaDioProvider`: `ApiClientFactory(baseUrl: 'core://fortuna/', tokenStore: <the access's token>, adapter: CopyCoreAdapter(…))`, from Task 6;
  - `replicaRepositoryProvider`.
- Test:
  - `test/core/network/local_copy_access_test.dart`;
  - extend `test/core/network/api_client_test.dart`, `test/features/billing/data/local_core_session_test.dart`, `test/features/billing/state/data_move_controller_test.dart` and `test/features/data_safety/core_problem_notice_test.dart`.

**Interfaces:**
- Produces:
  - `sealed class CopyAccessState` with `CopyAccessNone`, `CopyAccessOpening`, `CopyAccessOpen`, `CopyAccessElsewhere`, `CopyAccessRefreshing`, `CopyAccessNotAReplica` and `CopyAccessFailed(String message)`;
  - `abstract interface class CoreTokenSource { Future<String?> token(); Future<String?> renew(); }`, which `LocalCopyAccess` implements. `token()` renews when `expiresAt` is within 60 s of `clockProvider`;
  - `LocalCopyAccess` also has `Future<void> open()`, `void beginRefresh()`, `Future<void> endRefresh()` (which reopens), and `void reset()`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenCopyAndKey_WhenOpened_ThenOpenAndKeyNeverInPreferences`.
  - `GivenWrongKey_WhenOpened_ThenFailedWithCouldNotBeOpened`.
  - `GivenAnotherTabHoldsCore_WhenOpened_ThenElsewhereAndDispatcherNull` (FR-SY-15, UC-57 AF-04).
  - `GivenTokenNearExpiry_WhenTokenAsked_ThenReopenedWithKey`.
  - `GivenCoreNotAReplica_WhenOpened_ThenNotAReplica`: `replica/open` answers 409 with `data.code` `not-a-replica`.
  - `GivenCopyHeld_WhenDispatcherRead_ThenBuilt`.
  - `GivenServerOnly_WhenDispatcherRead_ThenNull`.
  - `GivenCopyHeld_WhenLocalCoreSessionOpened_ThenOpenElsewhere`.
  - `GivenCopyHeld_WhenLocalDataDecisionRead_ThenNoneAndCoreNotOpened`.
  - `GivenCopyHeld_WhenOpenElsewhereReported_ThenNoNotice`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: open the copy with the device key`.

### Task 6: The routing transport

**Files:**
- Create: `lib/core/network/copy_transport.dart`:
  - `bool isReplicaServerOnly(String method, String path)`;
  - `localWriteSignalProvider`, a counter as `paymentRequiredSignalProvider` is;
  - `CopyCoreAdapter`;
  - `RoutingHttpClientAdapter`.
- Modify: `lib/core/network/api_client.dart`:
  - `ApiClientFactory` gains `final HttpClientAdapter? adapter`, which wins over `offlineDispatcher`;
  - in a copy, `dioProvider` builds on `instance.address` with `RoutingHttpClientAdapter(core: CopyCoreAdapter(FfiHttpClientAdapter(dispatcher), ref.read(localCopyAccessProvider.notifier)), server: HttpClientAdapter(), …)`;
  - with `copyHeldElsewhereProvider` true, `dioProvider` is plain HTTP.
- Test: `test/core/network/copy_transport_test.dart`; `test/core/network/api_client_test.dart` (extend).

**Interfaces:**
- Consumes: `CoreTokenSource` and `LocalCopyAccess.beginRefresh` (Task 5); `resolveCoreRoute` (Task 1).
- Produces `CopyCoreAdapter(HttpClientAdapter inner, CoreTokenSource tokens)`:
  - It sets `Authorization: Bearer <core token>`.
  - On a 401 it calls `renew()` once, which reopens with `fortuna_replica_open`, and retries.
  - If renewing fails, it answers 503 "This device's copy could not be opened." No core 401 ever leaves it, so none reaches `onUnauthenticated`.
  - While refreshing, it answers 503 with the fresh-copy text.
- Produces `RoutingHttpClientAdapter({required HttpClientAdapter core, required HttpClientAdapter server, required void Function() onLocalWrite, required bool Function() serverSessionVerified})`:
  - It routes as Global Constraints say.
  - It calls `onLocalWrite` after a core-bound request that is not a `GET` answers 2xx.
  - `GET /api/attachments/{id}` goes to the core first. When the core answers 404 `attachment-not-downloaded`, the request goes to the server if `serverSessionVerified()`. Otherwise it answers 503 with the "not on this device yet" text (UC-58 AF-06). Any other 404 is passed on as it is.

- [ ] **Step 1: Write the failing tests.**
  - `GivenCoreRoute_WhenRequested_ThenCoreWithCoreTokenNotServerToken`.
  - `GivenRouteCoreLacks_WhenRequested_ThenServer`: `GET /api/subscription`, `POST /api/connections`.
  - `GivenEachContractServerOnlyRoute_WhenRequested_ThenServer`: `POST /api/imports/excel`, `POST /api/import-jobs/{id}/retry`, `POST /api/transactions/{id}/reconcile`, `POST /api/exchange-rates`, `POST /api/me/data-import`, `POST /api/me/erasure`, `POST /api/local-accounts`.
  - `GivenExchangeRateConvert_WhenRequested_ThenCore`.
  - `GivenImportJobPoll_WhenRequested_ThenCore`: `GET /api/me/data-import/{jobId}` stays on the core; only its `POST` is server-only.
  - `GivenServerOnlyRouteOffline_WhenRequested_ThenInstanceUnreachableMessage` (FR-SY-05, UC-57 AF-02).
  - `GivenCoreAnswers401_WhenRequested_ThenReopenedWithReplicaOpenRetriedOnceAndOnUnauthenticatedNeverCalled` (Review Focus 3). The dio is built by `dioProvider` with an `onUnauthenticated` spy; the fake dispatcher answers 401 once, then 200 after `fortuna_replica_open`.
  - `GivenReplicaDioCore401_WhenOutboxRead_ThenReopenedRetriedAndSessionStillSignedIn`.
  - `GivenRenewalFails_WhenRequested_Then503AndSessionNotEnded`.
  - `GivenCoreWriteOk_WhenRequested_ThenLocalWriteSignalled`.
  - `GivenCoreReadOrRefusedWrite_WhenRequested_ThenNotSignalled`.
  - `GivenAttachmentNotDownloadedOnline_WhenOpened_ThenServerBytes`.
  - `GivenOther404FromCore_WhenAttachmentOpened_ThenNotFoundNotServer`.
  - `GivenFileNotOnDeviceOffline_WhenOpened_ThenOpensOnlineOnly` (UC-58 AF-06).
  - `GivenRefreshing_WhenCoreRouteRequested_ThenFreshCopyMessage`.
  - `GivenCopyHeld_WhenDioBuilt_ThenRoutingOnInstanceAddress`.
  - `GivenHeldElsewhere_WhenDioBuilt_ThenPlainHttp`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: route each request to the core or server`.

### Task 7: The session in a copy (FR-SE-18/19 as qualified, FR-SY-06/07, FR-SE-36)

**Files:**
- Modify: `lib/core/session/session.dart`: `enum ServerSession { verified, unverified, ended }`; `SignedIn` gains `final ServerSession server` (default `verified`) and `copyWith({ServerSession? server})`.
- Modify: `lib/core/session/session_controller.dart`, while `holdsLocalCopy` and the state is `SignedIn` of the copy's subject:
  - `rejectedByApi` clears the token and sets `SignedIn(server: ended)`, with no teardown;
  - `challengeAbandoned` returns to that same ended session.
  - Elsewhere, both work as today.
- Modify: `lib/features/session/state/session_restore_controller.dart`:
  - In a copy, the stored token's subject is compared with the marker's.
  - Unreachable or a server error with the same subject gives `SignedIn(server: unverified)`.
  - 401 or 403 gives `ended`.
  - No token with a copy gives `SignedIn(role: accountOwner, subjectReference: marker.subject, server: ended)`.
  - Adds `Future<void> reverify()`: the verification again, for a session that is `unverified`.
- Modify: `lib/features/session/data/session_repository.dart`: the provider is built on `serverDioProvider`.
- Modify: `lib/app/route_guard.dart`: a `SignedIn` whose `server` isn't `verified` is admitted to `/sign-in` and `/sign-in/two-factor`.
- Create: `lib/features/local_copy/state/held_sign_in.dart`:
  - `heldSignInProvider` (`Notifier<HeldSignIn?>`, where `HeldSignIn {token, subject}` is in memory only);
  - `Future<bool> release()`: grants through `grantSession`;
  - `void drop()`.
- Modify:
  - `lib/features/auth/state/sign_in_controller.dart`: `grantSession` holds a token whose subject isn't the copy's and returns false; `_grant` then sets a new `SignInHeldByCopy` state in place of `SignInRefused`;
  - `lib/features/auth/state/two_factor_challenge_controller.dart`: the same.
- Test:
  - `test/core/session/session_controller_test.dart`;
  - `test/features/session/session_restore_controller_test.dart`;
  - `test/app/route_guard_test.dart`;
  - `test/features/auth/sign_in_controller_test.dart`;
  - `test/features/auth/two_factor_challenge_controller_test.dart`.

**Interfaces:**
- Produces: `ServerSession`, `SignedIn.server`, `SessionRestoreController.reverify()`, `heldSignInProvider`, `SignInHeldByCopy`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenCopyAndUnreachableApi_WhenRestored_ThenSignedInUnverifiedAsCopySubject` (FR-SY-06, UC-57 AF-01).
  - `GivenCopyAndTokenOfAnotherSubject_WhenUnreachable_ThenRestoreFailedAsToday`.
  - `GivenCopyAndNoToken_WhenRestored_ThenSignedInEndedAsCopySubject`.
  - `GivenCopy_When401_ThenTokenClearedServerEndedNoTeardown` (FR-SY-07, UC-57 AF-03).
  - `GivenNoCopy_When401_ThenSignedOutAsToday`.
  - `GivenEndedServerSession_WhenSignInOpened_ThenAdmitted`.
  - `GivenVerified_WhenSignInOpened_ThenSentHome`.
  - `GivenCopyOfA_WhenASignsIn_ThenGrantedVerified` (FR-SE-36).
  - `GivenCopyOfA_WhenBSignsIn_ThenHeldNotGranted` (UC-60 AF-04), for credentials and for two factors.
  - `GivenCopy_WhenChallengeAbandoned_ThenCopySessionEnded`.
  - `GivenUnverified_WhenReverifiedAndAccepted_ThenVerified`.
  - `GivenUnverified_WhenReverifiedAndRejected_ThenEnded`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: keep the copy open across sessions`.

### Task 8: The sync cycle

**Files:**
- Create: `lib/features/local_copy/state/sync_cycle.dart`.
- Create: `test/features/local_copy/support/replica_rig.dart`:
  - `FakeReplica implements ReplicaRepository`: an in-memory outbox, conflicts, cursor and records. `refuse` moves the later entries it is told to;
  - `FakeSyncServer implements SyncServerRepository`: scripted answers per sequence, feed pages and records.
- Test: `test/features/local_copy/state/sync_cycle_test.dart`.

**Interfaces:**
- Consumes: `ReplicaRepository` (Task 3), `SyncServerRepository` and `SyncStop` (Task 4).
- Produces:
  - `sealed class CycleOutcome` with `CycleDone({int pending, int conflicts})`, `CycleStopped(SyncStop reason, String message, {int pending, int conflicts})`, `CycleNeedsFreshCopy({int conflicts})` and `CycleFailed(String message)` (the core couldn't be reached);
  - `class SyncCycle { SyncCycle({required ReplicaRepository replica, required SyncServerRepository server, required Future<bool> Function() storageLeft}); Future<CycleOutcome> run({bool sendOnly = false}); }`;
  - `syncCycleProvider`.
- The cycle, in order:
  0. **Finish interrupted refusals.** Read `state()`. When `toRefresh` isn't empty: `records(toRefresh)`, then `applyRecords` for each chunk. A 409 `outbox-not-empty` (a pending entry still names one of the ids) goes on to step 1: the ids stay in `toRefresh`, and the refresh is retried once the entries naming them have settled or become conflicts, at the end of step 1 or else at the next cycle (R39). Any other failure stops the cycle as `send` maps it, and the ids stay in `toRefresh` for the next cycle.
  1. **Send.** Read the outbox and send each entry:
     - `SendSettled` → read the bodies of **observed ∪ (versions − {target, unsuperseded assigned ids})** (Task 3, R41), then `settle` with them as `records`. A body passed in `records` is stored at its own version but never substituted into later entries' base versions (R38a);
     - `SendRefused` → `refuse`, then `records(ids)`, then `applyRecords` for each chunk, then read the outbox again (the dependants are gone). A 409 `outbox-not-empty` from `applyRecords` carries on sending: the ids stay in `toRefresh` and are retried as step 0's are (R39);
     - `SendStopped` → return `CycleStopped`.
     Repeat until the outbox is empty. Then, when `state().toRefresh` isn't empty, refresh it once more as step 0 does; a 409 there leaves the ids for the next cycle.
  2. **Stop here** when `sendOnly` is set.
  3. **Pull.** From the state's `cursor`, read `changes`, then `applyChanges`, then advance the cursor to the page's `cursor`, until `hasMore` is false.
     - 409 `outbox-not-empty` goes back to step 1, at most 3 rounds per cycle. After the third it returns `CycleDone`, with the pending count.
     - `cursor-expired`: if the outbox isn't empty, back to step 1, within the same 3 rounds. `CycleNeedsFreshCopy` is returned only when `state().pending` is 0. Otherwise the cycle returns `CycleDone` with the pending count, and the next cycle tries again.
     - A failure of the feed read maps as `send` does: unreachable or a server error stops for the connection, unauthenticated for sign-in, payment required for payment.
  4. **Attachments** (after `hasMore: false`). Read `missingAttachments` until it is empty, then for each id: `server.attachment`, then `storeAttachment`.
     - A server 404 skips that id for this cycle.
     - Any other failure, or `storageLeft()` false, ends this step only.

- [ ] **Step 1: Write the failing tests.**
  - `GivenThreeEntries_WhenRun_ThenSentInOrderSettledThenPulled` (UC-58).
  - `GivenSettleLostBeforeStop_WhenRunAgain_ThenSameReplayIdSettledOnce` (Review Focus 1).
  - `GivenSecondEntryUnreachable_WhenRun_ThenFirstSettledSecondKeptStopped` (AF-01).
  - `Given401_WhenRun_ThenStoppedSignInNothingLaterSent` (AF-02).
  - `Given402_WhenRun_ThenStoppedPayment` (AF-03).
  - `GivenRefused412_WhenRun_ThenRecordsFetchedAppliedAndNextEntrySent` (AF-04).
  - `GivenRefusalTakesDependants_WhenRun_ThenDependantsNotSent`.
  - `GivenRefusalAnswers1200Ids_WhenRun_ThenThreeChunksAppliedBeforeNextEntry` (Review Focus 5).
  - `GivenTwoFeedPages_WhenPulled_ThenBothAppliedVerbatimAndCursorAdvanced`.
  - `GivenWriteDuringPull_WhenOutboxNotEmpty_ThenSentAgainThenPulled` (Review Focus 2).
  - `GivenOutboxNeverEmpties_WhenThreeRounds_ThenDoneWithPending`.
  - `GivenCursorExpired_WhenPulled_ThenNeedsFreshCopyWithConflictCount` (AF-05).
  - `GivenCursorExpiredAndEntriesStayPending_WhenPulled_ThenDoneWithPendingNotNeedsFreshCopy`.
  - `GivenRefreshAnswersOutboxNotEmpty_WhenRun_ThenSentThenRefreshedOnceTheOutboxIsEmpty` (R39): step 0's `applyRecords` answers 409 while an entry names an id; the cycle sends it, then applies the ids and `toRefresh` is empty.
  - `GivenRecordsFailedAfterRefuse_WhenNextCycleRuns_ThenToRefreshFetchedAndAppliedFirst`: the first cycle's `records` fails after `refuse`, and the second applies those ids before it sends anything.
  - `GivenMissingFiles_WhenCaughtUp_ThenDownloadedAndStored` (FR-SY-14).
  - `GivenFileGoneOnServer_WhenCaughtUp_ThenSkipped`.
  - `GivenStorageLow_WhenCaughtUp_ThenAttachmentsStop`.
  - `GivenSendOnly_WhenRun_ThenNoPull`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: run a sync cycle`.

### Task 9: Starting a copy (UC-55) and taking a fresh one

**Files:**
- Modify: `lib/features/billing/data/local_core_session.dart`:
  - `LocalCoreSession` gains `Future<Result<void>> eraseLocalAccount()`: `POST /api/me/erasure` with `{confirmation: 'ERASE'}`;
  - it gains `Future<Result<ImportOutcome>> startReplica({required String serverAddress, required String subject, required String deviceKey, required PersonalArchive archive})`: `POST /api/replica/start` answers `{jobId, token}`; the `token` goes into the session's in-memory token store, and the existing `_followImport` polls the job with it;
  - the body of `exportArchive` moves to a top-level `Future<Result<PersonalArchive>> exportCoreArchive(Dio coreDio, Future<void> Function(Duration) wait)`.
- Modify:
  - `lib/features/billing/state/data_move_controller.dart`: `_downloadServerArchive` becomes a top-level `Future<Result<PersonalArchive>> downloadServerArchive(Ref ref)`, with the same body;
  - `test/features/billing/support/data_move_rig.dart`: the fake session gains the new methods.
- Create: `lib/features/local_copy/state/eligibility.dart`: `localCopyEligibilityProvider` (`FutureProvider<bool>`). It is true when all of these hold (FR-SY-01):
  - the session is `SignedIn`, an account owner, with `server == verified`;
  - the mode isn't local;
  - `instance.offlineAvailable`;
  - `offer.localCopies`;
  - the server admits the user: payments are off, or `subscription.admitsServer`.
- Create: `lib/features/local_copy/state/start_copy_controller.dart`.
- Test:
  - `test/features/local_copy/state/start_copy_controller_test.dart`;
  - extend `test/features/billing/data/local_core_session_test.dart` and `test/features/billing/state/data_move_controller_test.dart`.

**Interfaces:**
- Consumes: `LocalCoreSession`, `ArchiveSaver`, `settleLocalDataFor` and `localDataSettledSubjects`, `persistentStorageRequestProvider`, `DeviceKeyStore`, `useLocalCopy`, `deviceModeProvider`, `LocalCopyAccess`, `replicaRepositoryProvider`.
- Produces:
  - `enum StartStep { checking, savingDeviceData, makingServerCopy, downloading, puttingOnDevice }`;
  - the states `StartIdle`, `StartNeedsPassword({required bool saveFirst})`, `StartWorking(StartStep step, {bool? storagePersistent})`, `StartDone`, `StartNothingChanged(String reason)` and `StartFailed(Failure<Object?> failure)`;
  - `startCopyControllerProvider`, with `Future<void> start()`, `Future<void> submitPassword({required String name, required String password})` and `void cancel()`;
  - `Future<Result<void>> refresh()`, for a cursor the server no longer serves;
  - `Future<void> startIfChosen()`, for UC-60 AF-05.
- **Start, in order:**
  1. On the web, call `request()` synchronously, before any `await`; its answer goes in `storagePersistent`.
  2. Check eligibility.
  3. A key without a marker: clear the key. A failed or interrupted start left the core as it was (Review Focus 4).
  4. Open a session and call `localAccountExists`.
  5. If the core holds an account, go to `StartNeedsPassword`. Its `saveFirst` is true unless the data is settled for this address and subject. On submit: `unlock`. If not settled, `exportCoreArchive`, then save, then confirm on the web as billing does, then `settleLocalDataFor`. Then `eraseLocalAccount`.
  6. `newDeviceKey`, and write the key.
  7. `downloadServerArchive`.
  8. `startReplica`.
  9. Close the session.
  10. `useLocalCopy(LocalCopyMarker(address, subject))`.
  11. Set `deviceMode` to `keepCopy`.

  Any failure after step 6 clears the key. The core is as it was before the start, so the device stays server only (AF-02). A cancelled save is `StartNothingChanged`. 409 `core-not-empty` is `StartFailed`, with the core's words.
- **`refresh`, in order** (contract §4, *Taking a fresh copy*):
  1. Read `state()`. If `pending` isn't 0, return `Failure(code: 'outbox-not-empty')` without touching anything; the controller goes on cycling.
  2. `downloadServerArchive` completely, holding the archive. A failure returns it, and the old copy is untouched.
  3. Read `state()` again. If `pending` isn't 0 (a write made meanwhile), return as in 1 without ending anything.
  4. `beginRefresh` (core-bound requests now wait with the fresh-copy text), then `replica.end(keep: false)`.
  5. `replica/start` with the held archive through `replicaDioProvider`, which answers `{jobId, token}`. Poll `/api/me/data-import/{jobId}` with that token.
  6. `endRefresh`, which reopens.
- **`startIfChosen`:** when signed in, `deviceMode` is `keepCopy`, there is no copy, the user is eligible and the core is empty, it runs `start`. When the core holds data, it doesn't run.

- [ ] **Step 1: Write the failing tests.**
  - `GivenEmptyCore_WhenStarted_ThenKeyStoredBeforeStartAndMarkerAfterCompletion` (UC-55). The key the core got equals the stored one, and the job is polled with the token `replica/start` answered.
  - `GivenSettledData_WhenStarted_ThenPasswordThenErasedThenStarted`.
  - `GivenUnsettledData_WhenStarted_ThenSavedSettledErasedThenStarted` (AF-01).
  - `GivenSaveCancelled_WhenStarted_ThenNothingChangedAndNoKey` (AF-01).
  - `GivenDownloadFails_WhenStarted_ThenServerOnlyAndKeyCleared` (AF-02).
  - `GivenImportFails_WhenStarted_ThenServerOnlyKeyClearedAndStartableAgain` (AF-02).
  - `GivenKeyWithoutMarker_WhenStarted_ThenLeftoverKeyClearedFirst` (Review Focus 4).
  - `GivenWeb_WhenStarted_ThenStorageAskedBeforeAnyAwaitAndAnswerShown` (FR-SY-02), with `FakeBrowserStorage`.
  - `GivenNotEligible_WhenStarted_ThenNothingTouched` (AF-03).
  - `GivenOtherTabHoldsCore_WhenStarted_ThenOpenElsewhereReason` (AF-04).
  - `GivenCursorExpired_WhenRefreshed_ThenArchiveDownloadedBeforeEndThenStartedAndReopened`. The fake records the order: download completes, then `end(keep: false)`, then `start`.
  - `GivenWriteBetweenCycleAndRefresh_WhenRefreshed_ThenNothingEndedAndEntryStillPending`: `pending` becomes 1 after the download; `end` is never called and the entry is still in the outbox.
  - `GivenDownloadFails_WhenRefreshed_ThenOldCopyIntact`: `end` is never called, the copy's records and outbox are unchanged, and the access stays open.
  - `GivenKeepCopyAndEmptyCore_WhenSignedInEligible_ThenStartedAutomatically` (UC-60 AF-05).
  - `GivenKeepCopyAndCoreHoldsData_WhenSignedIn_ThenNotStarted`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: download a copy onto this device`.

### Task 10: The sync controller, its triggers and its status

**Files:**
- Create: `lib/features/local_copy/domain/sync_status.dart`:
  - `enum SyncPhase { idle, synced, syncing, waiting, offline, pausedSignIn, pausedPayment, freshCopyNeeded, refreshing, elsewhere }`;
  - `class SyncStatus { final SyncPhase phase; final int pending; final int conflicts; }`.
- Create: `lib/features/local_copy/state/sync_controller.dart`:
  - `abstract interface class SyncTimers { void Function() every(Duration, void Function()); void Function() after(Duration, void Function()); }`, with `syncTimersProvider`;
  - the constants `syncDebounce = Duration(seconds: 3)`, `syncInterval = Duration(minutes: 5)`, `firstBackoff = Duration(seconds: 5)` and `maxBackoff = Duration(minutes: 5)`.
- Create: `lib/features/local_copy/ui/local_copy_host.dart`. `LocalCopyHost` does this:
  - it opens the access when a copy is held;
  - it calls `startIfChosen`;
  - it listens to `AppLifecycleListener(onResume:)`, `localWriteSignalProvider` and `sessionProvider`.
- Modify: `lib/app/app.dart`: `LocalCopyHost` wraps `DataMoveOutcomeNotice`, inside `BackupReminderBanner`.
- Test: `test/features/local_copy/state/sync_controller_test.dart`, with a fake `syncCycleProvider` and `FakeSyncTimers`.

**Interfaces:**
- Consumes: `SyncCycle` (Task 8), `StartCopyController.refresh` (Task 9), `SessionRestoreController.reverify` (Task 7), `LocalCopyAccess` (Task 5).
- Produces `syncControllerProvider` (`NotifierProvider<SyncController, SyncStatus>`):
  - `Future<void> requestCycle()`;
  - `Future<SyncStatus> sendNow()`: the send phase only, for UC-56 and UC-60;
  - `void localWrite()`, which debounces;
  - `void resumed()`.
- Rules:
  - One cycle runs at a time. A request during a cycle runs one more after it.
  - A cycle runs only when a copy is open and the session is the copy's subject. If the session is `unverified`, `reverify()` runs first; if that stays unreachable, the phase is `offline`.
  - `CycleStopped(unreachable)` → `offline`, with the next try at the backoff (5, 10, 20 … capped at 300 s).
  - `CycleStopped(signIn)` → `pausedSignIn`, with no retry until the session becomes `verified`.
  - `CycleStopped(payment)` → `pausedPayment`. The next 5-minute trigger tries again.
  - `CycleNeedsFreshCopy` (only ever with an empty outbox): with conflicts, `freshCopyNeeded`; without, `refreshing`, then `refresh()`, then another cycle. A `refresh()` answering `outbox-not-empty` goes back to cycling, with no backoff; any other failure stops as unreachable and backs off.
  - `CycleDone`: the phase is `synced` when nothing is pending, `waiting` otherwise, and the backoff resets.
  - `CopyAccessElsewhere` → `elsewhere`, and no cycle runs.

- [ ] **Step 1: Write the failing tests.**
  - `GivenCopyOpen_WhenHostStarts_ThenOneCycle` (FR-SY-08).
  - `GivenResume_WhenResumed_ThenCycle`.
  - `GivenThreeWritesWithin3s_WhenDebounced_ThenOneCycle3sAfterTheLast`.
  - `GivenFiveMinutes_WhenElapsed_ThenCycle`.
  - `GivenCycleRunning_WhenTriggeredTwice_ThenOneMoreAfterItNeverTwoAtOnce`.
  - `GivenUnreachable_WhenStoppedRepeatedly_ThenRetriesAt5_10_20UpTo300s` (UC-58 AF-01).
  - `GivenDoneAfterBackoff_WhenNextStop_ThenBackoffRestartsAt5s`.
  - `Given401_WhenStopped_ThenPausedSignInUntilSameSubjectVerified` (FR-SE-36, AF-02).
  - `GivenSessionOfAnotherSubject_WhenTriggered_ThenNothingSent` (BR-49).
  - `Given402_WhenStopped_ThenPausedPayment` (AF-03).
  - `GivenUnverifiedAndApiBack_WhenTriggered_ThenReverifiedThenCycle` (FR-SY-06).
  - `GivenFreshCopyNeededNoConflicts_WhenCycleEnds_ThenRefreshedThenCycleAgain`.
  - `GivenFreshCopyNeededWithConflicts_WhenCycleEnds_ThenFreshCopyNeededNoRefresh`.
  - `GivenRefreshAnswersOutboxNotEmpty_WhenCycleEnds_ThenCyclesAgainWithoutBackoff`.
  - `GivenNoCopy_WhenTriggered_ThenIdle`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: sync the copy while the app is open`.

### Task 11: Settings → This device, the status line and the routes

**Files:**
- Modify: `lib/app/routes.dart`: `settingsDevice = '$settings/device'` and `settingsDeviceConflicts = '$settings/device/conflicts'`.
- Modify: `lib/app/router.dart`:
  - both routes go inside the `ShellRoute`;
  - `SyncStatusLine(child: NavigationShell(…))` goes inside `SubscriptionNotice`.
- Modify: `lib/features/preferences/ui/settings_screen.dart`: a *This device* entry, `Key('settings.device')`, shown when `localCopyEligibilityProvider` is true or a copy is held.
- Create: `lib/features/local_copy/ui/device_screen.dart`:
  - the choice *Server only* / *Keep a copy on this device*, `Key('localCopy.mode')`;
  - the start's steps, and on the web whether the browser keeps the storage;
  - the name-and-password form for `StartNeedsPassword`, which says the data is saved first when `saveFirst` is set;
  - the status, and *See conflicts*.
  - Not eligible and no copy: the screen says why, and offers no choice.
- Create:
  - `lib/features/local_copy/ui/sync_status_line.dart`: shown only to an account owner while a copy is held or held elsewhere. *Sign in* goes to `/sign-in`, and the conflicts count to `/settings/device/conflicts`;
  - `lib/features/local_copy/ui/local_copy_texts.dart`: the fixed copy and plurals, from Global Constraints.
- Test:
  - `test/features/local_copy/ui/device_screen_test.dart`;
  - `test/features/local_copy/ui/sync_status_line_test.dart`;
  - extend `test/features/preferences/settings_screen_test.dart`, `test/app/route_guard_test.dart` and `test/app/router_test.dart`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenEligibleSubscriber_WhenSettingsShown_ThenThisDeviceEntry`.
  - `GivenNotAdmittedOrNoLocalCopiesOrNoCoreOrLocalMode_WhenSettingsShown_ThenNoEntry` (AF-03).
  - `GivenAdministrator_WhenDeviceOpened_ThenSentHome`.
  - `GivenServerOnly_WhenKeepCopyChosen_ThenStartRunsAndStepsShown`.
  - `GivenWebStorageRefused_WhenStarting_ThenSaysNotKeptAndGoesOn`.
  - `GivenCoreHoldsUnsettledData_WhenStarting_ThenPasswordFormSaysSavedFirst`.
  - The status line's text for each phase and count, `'1 change waiting'` and `'3 changes waiting'` among them.
  - `GivenPausedSignIn_WhenSignInTapped_ThenSignInOpened`.
  - `GivenConflicts_WhenCountTapped_ThenConflictsOpened`.
  - `GivenNoCopy_WhenShellShown_ThenNoStatusLine`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: choose this device's mode in settings`.

### Task 12: The conflict list, Redo and Discard (UC-59)

**Files:**
- Create: `lib/features/local_copy/domain/change_description.dart`: `String describeChange(String method, String route)`. This is the design's §7 vocabulary.
  - Nouns by first segment:

    | Segment | Noun |
    | --- | --- |
    | `accounts` | an account |
    | `credit-cards` | a credit card |
    | `transactions` | a transaction |
    | `transfers` | a transfer |
    | `installment-plans` | an installment purchase |
    | `recurring-transactions` | a recurring transaction |
    | `investments` | an investment |
    | `budgets` | a budget |
    | `goals` | a goal |
    | `categories` | a category |
    | `tags` | a tag |
    | `counterparties` | a counterparty |
    | `attachments` | an attachment |

  - Verbs: `POST` with no id → "Added"; `PUT` → "Changed"; `DELETE …/{id}` → "Deleted"; `DELETE …/hard` → "Removed … permanently"; `POST …/restore` → "Restored".
  - Specific routes:

    | Route | Description |
    | --- | --- |
    | `POST …/tags/{tagId}` | "Tagged a transaction" |
    | `DELETE …/tags/{tagId}` | "Removed a tag from a transaction" |
    | `POST …/attachments` | "Attached a file to a transaction" |
    | `…/movements` | "Recorded an investment movement" |
    | `…/valuations` | "Recorded an investment valuation" |
    | `…/reassign` | "Moved a category's records" |
    | `…/merge` | "Merged counterparties" |
    | `…/close` | "Closed a card statement" |
    | `…/settle` | "Paid a card statement" |
    | `…/materialize` | "Recorded the recurring transactions due" |

  - Otherwise: `"$method $route"`.
- Create: `lib/features/local_copy/state/conflicts_controller.dart`:
  - `conflictsProvider`;
  - `ConflictsController.redo(ReplicaConflict)` and `.discard(String id)`.
- Create: `lib/features/local_copy/ui/conflicts_screen.dart`.
- Modify: `lib/app/router.dart`: `settingsDeviceConflicts` → `ConflictsScreen`.
- Test:
  - `test/features/local_copy/domain/change_description_test.dart`;
  - `test/features/local_copy/state/conflicts_controller_test.dart`;
  - `test/features/local_copy/ui/conflicts_screen_test.dart`.

**Interfaces:**
- Consumes: `SyncServerRepository.send(entry, replayId:, baseVersion:)` and `.records`; `ReplicaRepository.conflicts`, `.discard` and `.refusedAgain`; `newReplayId`; `SyncController.requestCycle`.
- **Redo, in order:**
  1. The session must be `verified`; otherwise "Redo needs a connection." (AF-02).
  2. When `entry.ifMatch` isn't null: `v` = the greatest current version that `records(entry.baseVersions.keys)` answers (0 for a record never journaled). Versions only grow within an account, and the server refuses only a current version greater than the base, so `v` is the server's current data for whichever record the core targeted. No target is derived from the path.
  3. `send(conflict.entry, replayId: newReplayId(), baseVersion: v)`; with a null `ifMatch`, no `If-Match`.
  4. `SendSettled` → `discard(id)`, then `requestCycle()`. `SendRefused` → `refusedAgain(id, status:, code:, message:)`, and the list is read again, so the new reason survives a restart (AF-01). `SendStopped` → its message, and nothing is recorded.

- [ ] **Step 1: Write the failing tests.**
  - `describeChange`: one case per row above, and the fallback.
  - `GivenConflicts_WhenListed_ThenOldestFirstWithWordsDateAndReason` (FR-SY-12).
  - `GivenDependantConflict_WhenListed_ThenAfterTheOneItDependsOn` (AF-04).
  - `GivenOnline_WhenRedoAccepted_ThenNewReplayIdSameBodyAndIdsCurrentVersionThenRemoved`.
  - `GivenBaseVersions_WhenRedone_ThenIfMatchIsGreatestCurrentVersion`.
  - `GivenNullIfMatch_WhenRedone_ThenNoRecordsReadNoIfMatch`.
  - `GivenRedoRefused_WhenRedone_ThenRefusedAgainRecordedAndListShowsNewReason` (AF-01).
  - `GivenRedoUnreachable_WhenRedone_ThenNothingRecordedAndMessage`.
  - `GivenOffline_WhenShown_ThenRedoDisabledNeedsConnection` (AF-02).
  - `GivenDiscardConfirmed_WhenDiscarded_ThenRemoved` (AF-03).
  - `GivenDiscardCancelled_WhenAsked_ThenKept`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: resolve conflicts`.

### Task 13: Returning the device to server only (UC-56)

**Files:**
- Create: `lib/features/local_copy/state/local_copy_eraser.dart`: `Future<Result<void>> eraseLocalCopy(Ref ref)`. In order:
  1. `replica.end(keep: false)`. `not-a-replica` counts as done; any other failure is returned, and nothing is changed.
  2. `DeviceKeyStore.clear()`.
  3. `leaveLocalCopy()`.
  4. `LocalCopyAccess.reset()`.
- Create: `lib/features/local_copy/state/turn_off_controller.dart`, with the states `TurnOffIdle`, `TurnOffSending`, `TurnOffNeedsConnection`, `TurnOffStopped(String reason)`, `TurnOffConflicts(int count)`, `TurnOffDone` and `TurnOffFailed(String reason)`.
- Modify: `lib/features/local_copy/ui/device_screen.dart`: choosing *Server only* while a copy is held runs it. With conflicts it offers *See conflicts* and *Keep the copy*.
- Test: `test/features/local_copy/state/turn_off_controller_test.dart`; `test/features/local_copy/ui/device_screen_test.dart` (extend).

**Interfaces:**
- Produces: `eraseLocalCopy`, `turnOffControllerProvider` with `Future<void> turnOff()`.
- The order:
  1. The session must be `verified`; otherwise `TurnOffNeedsConnection` (AF-01).
  2. `sendNow()`. Anything still pending → `TurnOffStopped`, with the status's reason (AF-03).
  3. Conflicts → `TurnOffConflicts` (AF-02).
  4. `eraseLocalCopy`.
  5. `deviceMode` becomes `serverOnly`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenAllSent_WhenServerOnlyChosen_ThenEndedKeyClearedMarkerRemovedAndDioPlainHttp` (UC-56).
  - `GivenOffline_WhenServerOnlyChosen_ThenNeedsConnectionAndCopyKept` (AF-01).
  - `GivenConflictsRemain_WhenServerOnlyChosen_ThenConflictsOfferedAndCopyKept` (AF-02).
  - `Given402WhileSending_WhenServerOnlyChosen_ThenReasonAndCopyKept` (AF-03).
  - `GivenEndFails_WhenErased_ThenNothingChangedAndReason`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: return this device to server only`.

### Task 14: Signing out of a copy (UC-60), and another subject signing in

**Files:**
- Create: `lib/features/local_copy/state/copy_sign_out.dart`:
  - `copySignOutControllerProvider`, with the states `CopySignOutIdle`, `CopySignOutAsk({required int unsent, required bool canSend, required bool forAnotherSubject})`, `CopySignOutWorking` and `CopySignOutFailed(String reason)`;
  - the methods `Future<void> begin()`, `sendThem()`, `saveAndSignOut()` and `cancel()`.
- Create: `lib/features/local_copy/ui/copy_sign_out_dialog.dart`:
  - `Future<void> signOutOfDevice(BuildContext context, WidgetRef ref)`;
  - `HeldSignInNotice`, for UC-60 AF-04.
- Modify:
  - `lib/features/session/ui/sign_out_action.dart` and `lib/features/billing/ui/subscription_notice.dart` (`_signOut`): both call `signOutOfDevice`;
  - `lib/app/app.dart`: `HeldSignInNotice` in the builder, beside `LocalCopyHost`.
- Test:
  - `test/features/local_copy/state/copy_sign_out_test.dart`;
  - `test/features/local_copy/ui/copy_sign_out_dialog_test.dart`;
  - `test/features/session/sign_out_action_test.dart` (extend).

**Interfaces:**
- Consumes: `eraseLocalCopy` (Task 13), `exportCoreArchive` (Task 9), `ArchiveSaver`, `archiveSaveUnconfirmedProvider`, `heldSignInProvider` (Task 7), `SyncController.sendNow`.
- **Unsent** is `state.pending + state.conflicts`.
- **Signing out:** `eraseLocalCopy`, then `sessionProvider.signOut()`. If erasing fails, the session is kept and the reason shown (BR-50, a shared device). `deviceMode` is left as it is.
- **Saving:** `exportCoreArchive(replicaDio, wait)`, then `ArchiveSaver.save`, then the web confirmation as billing does, then sign out as above.
- **AF-04:** while `heldSignInProvider` holds a token, the notice asks the copy's subject's question without *Send them*. *Save a copy and sign out* saves and erases as above, then `release()` grants the new subject. *Cancel* calls `drop()`.

- [ ] **Step 1: Write the failing tests.**
  - `GivenNothingUnsent_WhenSignedOut_ThenCopyErasedSessionEndedDeviceModeKept` (UC-60).
  - `GivenUnsent_WhenSignedOut_ThenAskedWithCountConflictsIncluded` (AF-01).
  - `GivenOnline_WhenSendThem_ThenSentThenSignedOut` (AF-02).
  - `GivenConflictsLeftAfterSending_WhenSendThem_ThenAskedAgain` (AF-02).
  - `GivenOffline_WhenAsked_ThenSendThemDisabled`.
  - `GivenSave_WhenChosen_ThenCopyArchiveSavedThenErasedThenSignedOut` (AF-03).
  - `GivenSaveDialogClosed_WhenSaving_ThenNothingChanged`.
  - `GivenEraseFails_WhenSigningOut_ThenStillSignedInWithReason`.
  - `GivenAnotherSubjectHeld_WhenAsked_ThenNoSendThem` (AF-04).
  - `GivenAnotherSubjectHeld_WhenSaved_ThenCopyErasedThenNewSubjectGranted` (AF-04).
  - `GivenAnotherSubjectHeld_WhenCancelled_ThenTokenDroppedCopyKept`.
  - `GivenNoCopy_WhenSignOutTapped_ThenSignedOutAsToday`.
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: sign out of a device holding a copy`.

### Task 15: Keeping the copy when the subscription ends (UC-61)

**Files:**
- Create: `lib/features/local_copy/state/keep_copy_controller.dart`, with the states `KeepCopyIdle`, `KeepCopyTold(int unsent)`, `KeepCopyNeedsAccount({String? reason})`, `KeepCopyWorking`, `KeepCopyCodesShown(CreatedLocalAccount account)`, `KeepCopyDone` and `KeepCopyFailed(Failure<Object?> failure)`.
- Create: `lib/features/local_copy/ui/keep_copy_screen.dart`. It has the form fields and checks of `CreateLocalAccountScreen`, and shows the codes with `LocalRecoveryCodes`.
- Modify:
  - `lib/features/billing/ui/subscription_notice.dart`: in a copy, the gate offers *Keep this device's copy* (`Key('localCopy.keep')`) in place of *Take my data*;
  - `lib/core/network/local_copy_access.dart`: `CopyAccessNotAReplica` while the marker is held sends the user to `KeepCopyNeedsAccount`.
- Test:
  - `test/features/local_copy/state/keep_copy_controller_test.dart`;
  - `test/features/local_copy/ui/keep_copy_screen_test.dart`;
  - `test/features/billing/ui/subscription_notice_test.dart` (extend).

**Interfaces:**
- Consumes: `replicaRepositoryProvider`, and `HttpLocalAccountRepository.fromDio(replicaDio)` for `create` and `authenticate`, `useLocalMode`, `DeviceKeyStore`, `leaveLocalCopy`.
- The order (FR-SY-17):
  1. Count the unsent changes, then `KeepCopyTold`.
  2. Check the form.
  3. `replica.end(keep: true)`.
  4. `POST /api/local-accounts`, then `KeepCopyCodesShown`.
  5. Once the codes are confirmed: clear the key, `leaveLocalCopy`, and sign out of the server (with the marker gone, nothing is erased).
  6. `useLocalMode()`, then sign in locally with the same name and password, as `DataMoveController._switchToDevice` does.
  - If creating the account is refused, the user stays on `KeepCopyNeedsAccount` with the reason, and retrying only creates the account.

- [ ] **Step 1: Write the failing tests.**
  - `GivenNotAdmittedInCopy_WhenGateShown_ThenKeepThisDevicesCopyNotTakeMyData`.
  - `GivenUnsent_WhenKeeping_ThenCountToldBeforeAnythingDropped`.
  - `GivenPassword_WhenKept_ThenEndKeepTrueBeforeAccountCreatedAndCodesShownOnce`.
  - `GivenCodesConfirmed_WhenFinished_ThenLocalModeSignedInLocallyKeyClearedMarkerRemovedNothingErased`.
  - `GivenAccountRefused_WhenRetried_ThenOnlyCreateCalledAgain`.
  - `GivenEndedWithoutAccount_WhenAppRestarts_ThenAccountFormAgain`: after `end(keep: true)` and a new container, `replica/open` answers 409 `not-a-replica` (its `data.code`), the access is `CopyAccessNotAReplica` with the marker still held, and `KeepCopyNeedsAccount` is shown.
  - `GivenSubscribedAgain_WhenAdmitted_ThenSyncResumesAndCopyKept` (AF-01).
- [ ] **Step 2: Run.** Expected: FAIL. **Step 3: Implement.** **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: keep the copy when the subscription ends`.

### Task 16: Finish

- [ ] **Step 1: Update `CHANGELOG.md`.** Under `[Unreleased]` → Added, write one entry in the file's style. It says:
  - *Settings → This device* offers *Keep a copy on this device* to a subscriber on an instance that offers local copies;
  - the copy opens without a password and works offline, except the server-only operations;
  - its changes are sent and the server's taken in while the app is open, with a status line;
  - refused changes go to a conflict list with *Redo* and *Discard*;
  - signing out says how many changes haven't been sent;
  - when the subscription ends, the copy can be kept as local data;
  - on the web, only one tab keeps the copy.
- [ ] **Step 2: Run** `~/sdk/flutter/bin/flutter analyze`, `dart run tool/check_boundaries.dart`, `~/sdk/flutter/bin/dart format --set-exit-if-changed lib test`, then the whole `~/sdk/flutter/bin/flutter test`. Expected: all exit 0.
- [ ] **Step 3: Run** these through `ci-check` in fortuna-ui: `analyze-and-test` (CI's image), `header-drift`, `api-client-drift` and `bindings-drift`. Then run `~/sdk/flutter/bin/flutter build web --release`. Expected: all exit 0.
  - The web core with the replica exports, and the Android build, are proven by the release `build` check (`ci/release-build.sh` runs `ci/fetch-core.sh` at `CORE_VERSION`).
  - `ci-check build` needs signing credentials that stay in Jenkins.
- [ ] **Step 4: Commit** `docs: record local copies in the changelog`.
