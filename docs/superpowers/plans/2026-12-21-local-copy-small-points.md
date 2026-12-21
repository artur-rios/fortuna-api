# Local Copy Small Points Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close every small point the local copy work left open, as the owner asked on 2026-12-21 ("Implement/fix
all small points there are still open").

**Architecture:** One core addition (fortuna-api `native/fortuna-core`): a no-token query that says what the core
holds before a start, and a forget that also clears rows nothing owns. The app (fortuna-ui) uses both so that
starting a copy never dead-ends and never downloads the server's archive for nothing. The rest is app behaviour,
texts and docs.

**Tech Stack:** Rust (fortuna-core, C ABI), ASP.NET Core docs only, Flutter/Dart + Riverpod, Hugo.

**Spec:** the open points, as the earlier PRs list them:
- fortuna-api #351 / fortuna-ui #198 rulings:
  - E2: the erased-account stop is kept only in memory;
  - E3: turn-off is refused at zero counts while stopped, and the status line may show "Synced" after a Redo
    stopped sync while a cycle ran;
  - the final review's notes: no test for the stop's count-read fallback, and two long lines in fortuna-api.
- fortuna-ui #196 rulings:
  - F8: the CHANGELOG's "never erases the key" is too strong after an in-process reset; a discard that meets
    another tab's copy says "could not be discarded" instead of naming the other tab; `signedOutForAnotherCopy`
    sits outside the texts file's owner-review section;
  - F9: a core holding a copy with no marker on the device can't be discarded from the app (a start answers
    "This device already keeps a copy of someone's data." and stops); the start's up-front check misses a core
    that holds data but no copy and no account, so the server's archive is downloaded before the core refuses.
- fortuna-ui #196 storage notes:
  - AF-04 is a dead end when secure storage can't open even after a reset: the app stops at start-up;
  - after that reset, the reset-on options hold until the app restarts, so a device key written in the same run
    could be deleted on a read error.
- fortuna-docs #24 notes: the status-table row for *Paused — payment* is no longer guarded by a `required_text`
  row.

Not in scope, with the reason recorded in the PR: the 30-day purge removing replay idempotency for a write in
flight. FR-SY-16 documents it, and keeping receipts past the purge would undo the privacy fix.

## Global Constraints

- Core query, exactly: `fortuna_replica_vacancy`, route `GET /api/replica/vacancy`, core-only (not in
  `fortuna_capabilities`). Request `{}` (no token; a body that is not JSON answers 400). Answers 200 with
  `data: {"holds": null | "replica" | "localAccount" | "keptData" | "leftovers"}`. The values, in this order of
  precedence:
  - `replica`: the core holds a copy (its marker); 409 `core-not-empty` while a start's import is pending or
    running;
  - `localAccount`: the core holds a local account;
  - `keptData`: no marker and no local account, exactly one profile, and no outbox, conflict, statement-to-
    recompute or id-to-refresh row. This is what `end` with `keep: true` leaves and what `create_local_account`
    adopts: data the user chose to keep, never "nothing owns". A core with one profile and no records is
    `keptData` too.
  - `leftovers`: no marker and no local account, and any work row or more than one profile (an account created
    next would not adopt them), or records with no single profile to adopt them;
  - `null`: no marker, no local account, no profile, no work row.
  
  `fortuna_replica_start` refuses with 409 `core-not-empty` exactly when the vacancy is not `null`: one shared
  predicate, profiles counted.
- `fortuna_replica_forget` is unchanged for a core with a marker. With no marker and no local account:
  - for `leftovers`, it clears every row the predicate counts and every profile (erasure-style: jobs go, the
    audit trail stays with its `EraseUserCommand` row) and answers 200;
  - for `keptData`, an empty core or a local account, it answers 409 `not-a-replica` and touches nothing.
- Every new core export goes into contract §4 (`docs/superpowers/plans/2026-12-20-local-copy-contract.md`), the
  header the API publishes, and fortuna-ui's vendored header, bindings, `lib/core/bindings/replica_routes.dart`,
  and `native/CORE_VERSION`. The pin is the fortuna-api PR head until that PR merges, then its merge commit.
- New app texts, exactly, in `lib/features/local_copy/ui/local_copy_texts.dart`'s section listed for the owner's
  review, unless the task names another file:
  - `startBlockedAfterStorageReset = "Restart Fortuna before keeping a copy on this device."`
  - `deviceKeepsKeptData = "This device keeps the data of an earlier copy. Open it in local mode before keeping a new copy here."`
  - `deviceHoldsUnownedData = "This device holds data that no account here can open. Discard it to keep a copy on this device."`
  - `cannotStaySignedIn = "This device can't keep you signed in: you'll be asked to sign in each time Fortuna starts."`
    This one goes in the session/auth texts.
- Reused texts, verbatim: `discardLostCopyLabel` ("Discard this device's copy"), `discardLostCopyWarning`,
  `copyHeldElsewhere`, `copyNotDiscarded`, `copyAccountErasedText`, `_alreadyKept` / `_coreHoldsACopy`.
- Commits: lowercase Conventional Commits, subject ≤ 50, body at 72 saying why, ending with the controller's
  `Claude-Session:` line; tests Given…When…Then; failing test first.

## Review Focus

1. A start must never download the server's archive when the core already holds anything. The vacancy is
   asked first, and every `holds` value has its outcome. Task 2 pins it.
2. Discarding at the start must never touch a local account: only `replica` and `leftovers` are offered a
   discard. Task 1 and Task 2 pin it.
3. The persisted erased-account stop must clear when the copy ends, and must not survive into a new copy, even
   after a restart in between. Task 3 pins it.
4. An unusable secure storage must still let the user sign in and use the app for the session, and must never
   loop on start-up. Task 4 pins it.
5. A storage reset in this run blocks only a copy's start: signing in, server use and local mode go on.
   Task 4 pins it.

---

### Task 1: The core says what it holds, and forget clears leftovers (fortuna-api)

**Files:**
- Modify: `native/fortuna-core/src/lib.rs` (the export and its doc), `native/fortuna-core/src/replica.rs`, the
  store module that holds `forget_replica` and the start's emptiness predicate
- Modify: the published header `native/fortuna-core/include/fortuna_core.h` (generated as the repository does)
- Modify: `docs/superpowers/plans/2026-12-20-local-copy-contract.md` §4; `docs/requirements/System Requirements
  Document.md` (FR-SY-34 for forget, and a new FR-SY-36 for the vacancy); `CHANGELOG.md`
- Also, the final review's two cosmetic lines: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Sync/SyncOpenApiTests.cs:12`
  (wrap) and the UC-95 main flow step 1 in `docs/requirements/Use Case Specification Document.md` (wrap)
- Test: the core's replica tests

**Interfaces:**
- Produces: `fortuna_replica_vacancy(request_json, response_json) -> c_int`, as in Global Constraints;
  `fortuna_replica_forget` clearing leftovers.

- [ ] **Step 1: Write the failing tests:**
  - `given_empty_core_when_vacancy_then_holds_null`;
  - `given_replica_when_vacancy_then_holds_replica`;
  - `given_local_account_when_vacancy_then_holds_local_account`;
  - `given_leftover_outbox_row_when_vacancy_then_holds_leftovers`, plus one per leftover kind the start counts:
    records with no account, conflicts, statements to recompute, ids to refresh;
  - `given_import_running_when_vacancy_then_409_core_not_empty`;
  - `given_non_json_when_vacancy_then_400`;
  - `given_leftovers_when_forget_then_cleared_and_vacancy_null`;
  - `given_local_account_when_forget_then_409_not_a_replica_and_untouched`;
  - `given_empty_core_when_forget_then_409_not_a_replica`.
  
  Also a property: for every fixture state, `vacancy == null` exactly when `start` is not refused with
  `core-not-empty`.
- [ ] **Step 2: Run them, see them fail** (`ci/native-build.sh` runs fmt, clippy and tests).
- [ ] **Step 3: Implement.** Put the start's emptiness predicate in one function that both `start` and the vacancy
  call. Forget's leftovers branch clears exactly the rows that predicate counts.
- [ ] **Step 4: Docs.** Contract §4 rows; SRD FR-SY-36 ("The native core shall answer, without a session, whether
  it holds a local copy, a local account, or rows nothing owns, using the same rule its start uses, so that a
  client can decide before downloading the server's archive") and FR-SY-34's forget clause; CHANGELOG one line.
- [ ] **Step 5: Run** `ci/native-build.sh`, then `ci-check native-web`, `ci-check native-android`,
  `ci-check native-msrv`, one at a time. All pass.
- [ ] **Step 6: Commit.**

### Task 2: A start that never dead-ends (fortuna-ui)

**Files:**
- Modify: `native/CORE_VERSION` (Task 1's branch head), `native/include/fortuna_core.h`, the generated bindings
  (`dart run tool/generate_bindings.dart`), `lib/core/bindings/replica_routes.dart`, the local core session (where
  `openReplica` / `forgetReplica` live)
- Modify: `lib/features/local_copy/state/start_copy_controller.dart`, the start's screen or dialog that shows
  `StartFailed`, `lib/features/local_copy/ui/local_copy_texts.dart`
- Test: `test/features/local_copy/state/start_copy_controller_test.dart`, the start screen's widget test

**Interfaces:**
- Consumes: Task 1's `vacancy` and `forget`.
- Produces: `LocalCoreSession.replicaVacancy() -> Future<Result<CoreVacancy>>`, with `enum CoreVacancy { vacant,
  replica, localAccount, keptData, leftovers }`; a start state that offers the discard, `StartBlockedByUnownedData`.

- [ ] **Step 1: Write the failing tests.** Before anything is downloaded, the start asks the vacancy, which
  replaces the A74 probe with a random key.
  - `vacant`: the start goes on.
  - `localAccount`: the existing local-account path (`StartNeedsPassword`), unchanged.
  - `keptData`: the start stops with `deviceKeepsKeptData` and never offers a discard. Where the app has a way to open kept data in local mode (the keep flow's account step), the message offers it.
  - `LostCopy.discard()`: when its reopen finds no copy (`not-a-replica`), it no longer calls `forget`, which now clears leftovers. It answers as before without touching the core.
  - `replica` for a copy this device has no key for, or `leftovers`: `StartBlockedByUnownedData`, showing
    `deviceHoldsUnownedData`, the button `discardLostCopyLabel` and the warning `discardLostCopyWarning`. Its
    discard calls `forget`; on success the start begins again from the vacancy check. A refused forget shows
    `copyNotDiscarded`.
  - `replica` for this device's own copy (the marker is there): unchanged from today.
  - A `core-not-empty` 409 from the vacancy (an import is running) is the existing `_coreHoldsACopy` failure.
  - In every one of these cases, no archive is downloaded.
- [ ] **Step 2: Run them, see them fail.**
- [ ] **Step 3: Implement**, and re-pin `native/CORE_VERSION` to Task 1's head, with the header and bindings
  regenerated (README `native/` says how; the NDK's libclang as before).
- [ ] **Step 4: Run** `flutter analyze`, `flutter test`, format, boundaries.
- [ ] **Step 5: Commit.**

### Task 3: The erased-account stop holds, and its rough edges (fortuna-ui)

**Files:**
- Modify: `lib/core/config/instance_config.dart` (`LocalCopyMarker`), `lib/features/local_copy/state/sync_controller.dart`,
  `lib/features/local_copy/state/turn_off_controller.dart`, `lib/features/local_copy/state/lost_copy.dart` and
  its callers (sign-out, turn-off, the device screen), `lib/features/local_copy/ui/local_copy_texts.dart`
  (move `signedOutForAnotherCopy` into the owner-review section), `CHANGELOG.md`, the app SRD (FR-SY-18)
- Test: the matching tests

**Interfaces:**
- Produces: `LocalCopyMarker.accountErased` (bool, default false, written as `"accountErased": true` only when
  true, read leniently); `LostCopyDiscard.elsewhere`.

- [ ] **Step 1: Write the failing tests:**
  - stopping for an erased account writes the marker's `accountErased`;
  - after a restart (a new controller reading that marker), sync is in `accountErased` with the copy's counts, and
    no cycle runs;
  - keeping the copy, signing out, discarding or turning off removes the marker, and a new copy starts with
    `accountErased` false, even across a restart;
  - an older marker without the field reads as false;
  - turn-off in `accountErased` with zero pending and zero conflicts erases the copy, as turn-off does with nothing
    to lose, and with anything pending it is still refused with `copyAccountErasedText`;
  - a cycle that ends `CycleDone` while the stop is set leaves the phase `accountErased`, never `synced`;
  - the stop's count read failing still shows `accountErased` with the counts it had, which is the untested
    fallback;
  - a discard that meets a copy another tab holds answers `LostCopyDiscard.elsewhere`, and sign-out, turn-off
    and the device screen say `copyHeldElsewhere` for it.
- [ ] **Step 2: Run them, see them fail.** Then implement.
- [ ] **Step 3: Docs.**
  - The app SRD FR-SY-18: drop "while the app runs; after a restart the first send is refused again", and say
    the stop is kept with the copy.
  - CHANGELOG: correct "an error reading the device's secure storage never erases the key" to say the one
    exception (a storage that can't open at all is reset, which drops the key; Task 4 keeps a copy from starting
    until the app restarts).
- [ ] **Step 4: Run** `flutter analyze`, `flutter test`, format, boundaries. **Commit.**

### Task 4: Secure storage that can't be used (fortuna-ui)

**Files:**
- Modify: `lib/core/storage/token_store.dart`, `lib/core/session/session_controller.dart`, the sign-in screen
  (where `cannotStaySignedIn` shows), `lib/features/local_copy/state/start_copy_controller.dart` (the start
  blocked after a reset), the device key store if it needs the reset flag
- Test: `test/core/storage/token_store_test.dart`, the session controller's tests, the start controller's tests

**Interfaces:**
- Produces: `TokenStore.usable` (false once the storage has failed beyond reset in this run);
  `SecureStorageHealth.resetThisRun` (or a field on the token store) read by the start.

- [ ] **Step 1: Write the failing tests:**
  - a store that can't be read or reset: `restore` goes to `SignedOut` without throwing, and the app is never
    stuck at start-up;
  - signing in then works, with the token held in memory for this run (a failing write keeps the session), and
    the sign-in screen shows `cannotStaySignedIn`;
  - a store reset in this run: starting a copy is refused with `startBlockedAfterStorageReset`, before the vacancy
    or any download, while signing in, using the server and local mode are unaffected;
  - with no reset, nothing changes.
- [ ] **Step 2: Run them, see them fail.** Then implement.
- [ ] **Step 3: Docs.** The app's UC for restore (UC-11 AF-04) says the app goes on to sign-in and can't keep the
  session. The storage options' comment says the start is blocked after a reset. CHANGELOG.
- [ ] **Step 4: Run** `flutter analyze`, `flutter test`, format, boundaries, then
  `ci-check analyze-and-test /home/dev/repositories/fortuna-ui`. **Commit.**

### Task 5: The pages follow (fortuna-docs, branch `feature/local-copy-docs`)

**Files:**
- Modify: `content/en/docs/user-guide/local-copy.md` (the erased-account stop is now kept across restarts; the
  start offers to discard data no account here can open; a storage reset blocks a copy until a restart), the
  sign-in page if it covers staying signed in (`cannotStaySignedIn`), `scripts/required_text.txt` (rows first,
  including one that guards the status table's *Paused — payment* row again), `CHANGELOG.md`

- [ ] **Step 1: Change the `required_text` rows first**, so the checker fails.
- [ ] **Step 2: Write the text** from the code as built (Tasks 2–4), with app texts verbatim. Remove "The stop is
  kept only while the app runs…" and its "until the app restarts" clauses.
- [ ] **Step 3: Run** hugo, `check_site.py` (0 problems), the unittests, and `ci-check build`. **Commit.**
