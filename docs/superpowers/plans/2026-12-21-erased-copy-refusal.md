# Erased-Account Copy Refusal Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A device whose local copy belongs to an account that was erased elsewhere can no longer send its unsent
changes into the person's new, empty account. The server refuses them, and the device stops and offers to keep the
copy or sign out.

**Architecture:** Every write a copy sends from its outbox (and every Redo) carries the copy's feed cursor in a new
request header, `Fortuna-Copy-Cursor`. A cursor names the account (profile id) it was made for, and erasure gives
the person a new profile id. With sync on, the server's `SyncRequestMiddleware` refuses the write before anything
runs: 409 `copy-account-erased` when the cursor names another account, and 400 `invalid-cursor` when a write carrying
`Fortuna-Replay-Id` comes without the header or with a malformed cursor. The app treats the 409 as a stop, not as a
conflict.

**Tech Stack:** ASP.NET Core (.NET 10) in fortuna-api; Flutter/Dart with Riverpod in fortuna-ui; Hugo pages in
fortuna-docs.

**Spec:** the owner's decision of 2026-12-21: "should the server refuse sync writes after an account is erased, so
another device can't re-create the erased data?" Answered *yes*, and the design was approved:
- the app sends its copy's cursor with every outbox write in `Fortuna-Copy-Cursor`;
- with sync on, the server answers 409 `copy-account-erased` when the cursor names a profile other than the
  person's current one, and nothing is written;
- a write carrying `Fortuna-Replay-Id` without the header gets 400 (local copies are unreleased, so no app in use
  breaks);
- the device stops syncing and says "This device's copy belongs to an account that was erased.", offering **Keep
  this device's copy** and **Sign out**;
- with payments on, the 402 still comes first, and subscribing again meets this refusal instead of re-creating
  the erased data.

The contract this extends is `docs/superpowers/plans/2026-12-20-local-copy-contract.md` §2 (fortuna-api).

## Global Constraints

- Header name, exactly: `Fortuna-Copy-Cursor`. Its value is the copy's current feed cursor, as the core reports it
  (`ReplicaState.cursor`), unchanged.
- Refusal codes, exactly: `copy-account-erased` (409) and `invalid-cursor` (400, the existing code). The code goes
  in the envelope's `data.code` and the human message in `errors[0]` (contract §2).
- Server messages, exactly: `SyncMessages.CopyAccountErased = "This copy belongs to an account that was erased."` and
  `SyncMessages.CopyCursorInvalid = "The Fortuna-Copy-Cursor header is missing or is not a cursor."`.
- App text, exactly: `copyAccountErasedText = "This device's copy belongs to an account that was erased."`.
  Button labels are the existing `keepThisDevicesCopyLabel` and "Sign out".
- With `FORTUNA_SYNC_ENABLED` off, the server ignores `Fortuna-Copy-Cursor`, as it ignores `Fortuna-Replay-Id`.
- A write without `Fortuna-Replay-Id` (an online-mode write) is never checked.
- No core (`native/fortuna-core`) change, so fortuna-ui's `native/CORE_VERSION` and its header and bindings stay.
- Commits: lowercase Conventional Commits, subject ≤ 50 characters, body wrapped at 72 saying why, ending with the
  `Claude-Session:` line the controller gives; tests named Given…When…Then; failing test first.

## Review Focus

1. A 409 `copy-account-erased` reaching the app must not become a conflict: 409 is in `refusedStatuses`, so the
   code must be checked first. Task 2 Step 1 pins it.
2. A Redo of a conflict on a copy whose account was erased must stop the same way, leaving the conflict in the list.
   Task 2 Step 1 pins it.
3. Once stopped, the device must not keep retrying the refused write every trigger, and must not take a fresh copy
   (that would delete the unsent changes the user may want to keep). Task 2 Step 1 pins it.
4. With sync off, a write carrying a bad or missing `Fortuna-Copy-Cursor` must still succeed. Task 1 Step 1 pins it.
5. The refusal must come before the replay lookup: a replay id of the old account must never be answered from a
   receipt. Erasure deletes receipts, but the order is pinned anyway in Task 1 Step 1.

---

### Task 1: The server refuses a copy of an erased account (fortuna-api)

**Files:**
- Modify: `docs/superpowers/plans/2026-12-20-local-copy-contract.md` (§2: the header row, two refusal rows)
- Modify: `docs/requirements/System Requirements Document.md` (new FR-SY-35 after FR-SY-34)
- Modify: `src/Application/ArturRios.Fortuna.Shared/Messages/SyncMessages.cs`,
  `src/Application/ArturRios.Fortuna.Shared/Sync/SyncRefusal.cs`
- Modify: `src/Presentation/ArturRios.Fortuna.WebApi/Sync/SyncHeaders.cs` (constant),
  `src/Presentation/ArturRios.Fortuna.WebApi/Sync/SyncRequestMiddleware.cs`
- Modify: `src/Presentation/ArturRios.Fortuna.WebApi/OpenApi/SyncHeadersOperationFilter.cs`,
  `src/Presentation/ArturRios.Fortuna.WebApi/OpenApi/ErrorResponseOperationFilter.cs`, and the committed
  `docs/openapi/fortuna.json` the API publishes
- Modify: every test helper that sends `Fortuna-Replay-Id` with sync on, starting with
  `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Sync/SyncTestHost.cs`
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Sync/SyncHeadersTests.cs`,
  `tests/Application/ArturRios.Fortuna.Shared.Tests/Sync/SyncRefusalTests.cs`
- Modify: `CHANGELOG.md` (`[Unreleased]`, beside the local copies entry)

**Interfaces:**
- Produces: `SyncHeaders.CopyCursor = "Fortuna-Copy-Cursor"`; `SyncRefusal.CopyAccountErased =
  "copy-account-erased"`; `SyncMessages.CopyAccountErased`, `SyncMessages.CopyCursorInvalid` (values in Global
  Constraints); `SyncRefusal.ForMessage(CopyAccountErased message)` → code `copy-account-erased`,
  `ForMessage(CopyCursorInvalid message)` → `invalid-cursor`. The API's OpenAPI document lists the header on every
  write route that already lists `Fortuna-Replay-Id`, and the 409 refusal.

- [ ] **Step 1: Write the failing tests** in `SyncHeadersTests` (sync on unless named):
  - `GivenReplayIdWithoutCopyCursor_WhenWrite_Then400InvalidCursor`: status 400, `data.code` `invalid-cursor`,
    first error `SyncMessages.CopyCursorInvalid`, nothing written (the record is not there afterwards).
  - `GivenMalformedCopyCursor_WhenWrite_Then400InvalidCursor`: header `nope`.
  - `GivenCopyCursorOfAnotherAccount_WhenWrite_Then409CopyAccountErased`: a cursor encoded for another profile id
    (`SyncCursor.Start(Guid.NewGuid()).Encode()`); status 409, `data.code` `copy-account-erased`, first error
    `SyncMessages.CopyAccountErased`, nothing written.
  - `GivenCopyCursorOfTheAccount_WhenWrite_ThenWritten`: the account's own cursor; 2xx with `Fortuna-Versions`.
  - `GivenErasedAccount_WhenTheOldCopyWrites_Then409AndNothingRecreated`: write with a cursor, erase the account
    (`DELETE /api/me/erasure` or the existing erasure helper), then the same subject writes a create with the old
    cursor and a new replay id: 409 `copy-account-erased`, and the new profile holds no record.
  - `GivenOldAccountsReplayId_WhenRefused_ThenNoReceiptAnswers`: the refusal comes before `SyncReplayMiddleware`
    (a replay id the old account used, sent with the old cursor, gets the 409, not `Fortuna-Replayed: true`).
  - `GivenSyncOff_WhenCopyCursorMissingOrMalformed_ThenWritten`.
  - `GivenNoReplayId_WhenWriteWithoutCopyCursor_ThenWritten` (an online write).
  - In `SyncRefusalTests`: the two messages map to their codes.
- [ ] **Step 2: Run them, see them fail.** `dotnet test src/ArturRios.Fortuna.sln --filter
  "FullyQualifiedName~SyncHeadersTests|FullyQualifiedName~SyncRefusalTests"` .
- [ ] **Step 3: Implement.** In `SyncRequestMiddleware`, with sync on and a replay id present, after the replay id is
  read and the account resolved: read `SyncHeaders.CopyCursor`; missing or not `SyncCursor.TryDecode` → 400 with
  `SyncRefusalExceptionFilter.Body(SyncRefusal.InvalidCursor, SyncMessages.CopyCursorInvalid)`; decoded
  `AccountId` ≠ the resolved account id → 409 with `Body(SyncRefusal.CopyAccountErased,
  SyncMessages.CopyAccountErased)`. `RefuseAsync` takes the status. Add the codes to `SyncRefusal`'s map. Document
  the header in `SyncHeadersOperationFilter` (request, optional, string: "The copy's feed cursor. Required with
  `Fortuna-Replay-Id` while sync is on; a cursor of another account is refused with 409 `copy-account-erased`.")
  and the 409 in `ErrorResponseOperationFilter`, then regenerate `docs/openapi/fortuna.json` the way the repository
  does (its test that compares the document says how).
- [ ] **Step 4: Fix the existing tests that send a replay id with sync on** by giving the helpers the account's own
  cursor (`SyncCursor.Start(profileId).Encode()` or a cursor the test read from the feed). Do not weaken any
  assertion.
- [ ] **Step 5: Docs.** Contract §2: a request row for `Fortuna-Copy-Cursor` ("The copy's current feed cursor
  (§3), unchanged. On every request that carries `Fortuna-Replay-Id`. With sync on, the server refuses the write
  before anything runs when the cursor is missing or malformed (400 `invalid-cursor`) or names another account than
  the caller's current one (409 `copy-account-erased`): the account the copy was taken from was erased, and the
  person now has a new, empty one."), and both rows in the refusal table. SRD FR-SY-35: "With sync on, the server
  shall refuse, before it runs, every write that carries a replay id unless it also carries the sending copy's feed
  cursor and that cursor names the caller's current account: a missing or malformed cursor with 400
  `invalid-cursor`, and a cursor of another account — a copy taken before the account was erased — with 409
  `copy-account-erased`, so a copy's unsent changes never reach the new, empty account of a person who erased
  theirs." CHANGELOG: one sentence in the local copies entry.
- [ ] **Step 6: Run** the filter from Step 2, then `dotnet test` on `tests/Presentation/ArturRios.Fortuna.WebApi.Tests`
  one sync class at a time where the suite is large (`--filter "Category=Functional&FullyQualifiedName~Sync"`),
  then `--filter Category=Unit`. All pass.
- [ ] **Step 7: Commit** (several commits are fine: docs, refusal, test helpers).

### Task 2: The app sends its cursor and stops on the refusal (fortuna-ui)

**Files:**
- Modify: `api/fortuna.json` (copied from fortuna-api's `docs/openapi/fortuna.json` on Task 1's branch) and the
  generated client (`dart run tool/generate_api_client.dart`; never hand-edit `packages/fortuna_api_client/lib`)
- Modify: `lib/features/local_copy/data/sync_server_repository.dart` (`SyncStop`, `send`, `_outcomeOfFailure`)
- Modify: `lib/features/local_copy/state/sync_cycle.dart`,
  `lib/features/local_copy/state/conflicts_controller.dart` (the Redo's send),
  `lib/features/local_copy/state/sync_controller.dart`, `lib/features/local_copy/domain/sync_status.dart`
- Modify: `lib/features/local_copy/ui/sync_status_line.dart`, `lib/features/local_copy/ui/local_copy_texts.dart`,
  and every exhaustive `switch` on `SyncPhase` (`turn_off_controller.dart`, `copy_sign_out.dart`, …)
- Modify: the app's requirements (`docs/requirements/System Requirements Document.md`: a new FR-SY after its last one) and `CHANGELOG.md`
- Test: `test/features/local_copy/data/sync_server_repository_test.dart`,
  `test/features/local_copy/state/sync_cycle_test.dart`, `sync_controller_test.dart`,
  `conflicts_controller_test.dart`, the status line's widget test

**Interfaces:**
- Consumes: Task 1's header name, codes and statuses.
- Produces: `SyncStop.accountErased`; `SyncPhase.accountErased`; `copyAccountErasedText`;
  `SyncServerRepository.send(OutboxEntry entry, {required String copyCursor, String? replayId, int? baseVersion})`
  (the fake in `test/features/local_copy/support/` records the cursor it was given).

- [ ] **Step 1: Write the failing tests.**
  - Repository: `GivenACopyCursor_WhenSent_ThenFortunaCopyCursorCarriesIt`;
    `GivenA409CopyAccountErased_WhenSent_ThenStoppedAccountErased` (a `SendStopped(SyncStop.accountErased, …)`,
    never a `SendRefused`); a 409 with any other code is still a `SendRefused`.
  - Cycle: the cursor sent is the copy's current cursor (`ReplicaState.cursor`); a stop with `accountErased`
    leaves the entry pending, moves nothing to conflicts and settles nothing.
  - Controller: the stop gives `SyncPhase.accountErased` with the pending and conflict counts; no further cycle runs
    on the five-minute trigger, on resume or on a local write while in that phase (the copy is never taken fresh);
    keeping the copy or signing out leaves the phase (the copy is gone, so `idle`).
  - Redo: a Redo answered 409 `copy-account-erased` leaves the conflict in the list and puts sync in
    `accountErased`.
  - Status line: `accountErased` shows `copyAccountErasedText`, a **Keep this device's copy** button
    (`Key('localCopy.accountErased.keep')`, calling `keepCopyControllerProvider.notifier.begin()`) and a **Sign
    out** button (`Key('localCopy.accountErased.signOut')`, signing out the way the subscription notice's **Sign
    out** does, which asks about the copy).
- [ ] **Step 2: Run them, see them fail.** `flutter test test/features/local_copy/`.
- [ ] **Step 3: Implement.** `send` adds `'Fortuna-Copy-Cursor': copyCursor` beside `Fortuna-Replay-Id`;
  `_outcomeOfFailure` returns `SendStopped(SyncStop.accountErased, message)` for status 409 with code
  `copy-account-erased`, before the `refusedStatuses` check. The cycle and the Redo pass the copy's current cursor.
  The controller handles the new stop like `SyncStop.signIn` (a flag that keeps cycles from running), with
  `SyncPhase.accountErased`, cleared when the copy ends. The text goes into `local_copy_texts.dart` under the
  section listed for the owner's review.
- [ ] **Step 4: Refresh the API contract.** Copy `docs/openapi/fortuna.json` from fortuna-api's
  `feature/erased-copy-refusal` to `api/fortuna.json`, run `dart run tool/generate_api_client.dart`, and commit the
  result (no hand edits).
- [ ] **Step 5: Docs.** App SRD, the next FR-SY number: "The app shall send the copy's feed cursor with every change it sends
  from the outbox and every Redo, and when the server answers that the copy belongs to an account that was erased
  (409 `copy-account-erased`) it shall stop syncing that copy, keep its pending changes and conflicts, never take
  it fresh, and offer to keep the copy as local data or to sign out." CHANGELOG: one sentence in the local copies
  entry.
- [ ] **Step 6: Run** `flutter analyze`, `flutter test`, `dart format --set-exit-if-changed lib test tool`,
  `dart run tool/check_boundaries.dart`, then `ci-check analyze-and-test /home/dev/repositories/fortuna-ui`. All pass.
- [ ] **Step 7: Commit.**

### Task 3: The pages say what a device does after an erasure (fortuna-docs, branch `feature/local-copy-docs`)

**Files:**
- Modify: `content/en/docs/user-guide/local-copy.md` (the section "If the account is erased on another device", and
  "After the server deletes the data" where it says unsent changes are sent first)
- Modify: `content/en/legal/privacy.md` (the "Local copies" sentence pointing to other devices), if it repeats the
  old behaviour
- Modify: `scripts/required_text.txt` (rows first, so the checker fails), `CHANGELOG.md`

- [ ] **Step 1: Change the `required_text` rows first** so the checker fails: drop the rows that quote the old
  payments-off behaviour (unsent changes sent to the new, empty account) and add rows for the new text, including
  the app's text verbatim: "This device's copy belongs to an account that was erased."
- [ ] **Step 2: Rewrite the section** to say, for every instance: the other device's next sync is refused, its
  unsent changes never reach the person's new, empty account, and it stops with "This device's copy belongs to an
  account that was erased.", offering **Keep this device's copy** and **Sign out**. Where the instance takes
  payments, the device first pauses on *Paused — payment*; subscribing again meets the same refusal. After the
  copy is kept or the device signs out, signing in again starts a new copy of the new account. Keep "After the
  server deletes the data" true: a copy whose account still exists (it was not erased, the subscription ended)
  still sends its unsent changes first.
- [ ] **Step 3: Run** `PATH=$PWD/node_modules/.bin:$PATH hugo --minify > $TMPDIR/hugo.log 2>&1`,
  `python3 scripts/check_site.py --public public --build-log $TMPDIR/hugo.log` (0 problems),
  `python3 -m unittest discover -s scripts -p "test_*.py"`, and `ci-check build /home/dev/repositories/fortuna-docs`.
- [ ] **Step 4: Commit.**
