# Local copies, the follow-ups (Project 3) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close what Project 3 left open: the protocol follow-ups A38, A53, A57 and A69 (fortuna-ui #195's rulings), the residuals parked as A74, the app's keep-text bug, the sync receipts the 30-day deletion leaves behind, and the questions fortuna-docs #24 left for the owner.

**Architecture:** Three core additions to the replica operations (contract §4): `outboxTail` in the state (A57), a pending guard on `end(keep: false)` plus a key-less `forget` for a copy whose key is lost (A69), and a conflict settle that brings a successful Redo into the core (A53). A38 needs no protocol change: the app settles a range answer whose feed range expired, or an answer the core refuses, with a safe settlement that substitutes nothing. One server fix: the 30-day deletion also deletes the account's replay receipts and superseded mappings. The app takes the new core and closes the A74 residuals. The docs draft #24 answers its open questions.

**Tech Stack:** Rust (native/fortuna-core), .NET 10 (fortuna-api), Flutter 3.50.1 (fortuna-ui), Hugo (fortuna-docs).

**Spec:** `docs/superpowers/specs/2026-12-20-fortuna-local-copy-sync-design.md` and the binding contract `docs/superpowers/plans/2026-12-20-local-copy-contract.md`. This plan's Task 1 changes the contract. The rulings come from fortuna-ui #195's body: A38, A53, A57, A69 and A74. The questions come from fortuna-docs #24's body.

**Branches:**
- Tasks 1–4: fortuna-api `feature/local-copy-followups`, from develop, with a PR into develop.
- Tasks 5–9: fortuna-ui `feature/local-copy-followups`, from develop, with a PR into develop. It pins the core at the fortuna-api branch's head, and is re-pinned to the merge commit once the owner merges that PR.
- Task 10: fortuna-docs `feature/local-copy-docs`, the draft #24.

## Global Constraints

- The core's Global Constraints from `2026-12-20-local-copy-core.md` still hold:
  - refusals go through `replica::refusal`;
  - nothing a replica operation writes adds an outbox or audit entry;
  - tests are named `given_…_when_…_then_…`, in `mod replica` in `src/lib.rs`'s tests;
  - one heavy build at a time.
- New hand-written exports are added the way Project 3's were: `HAND_WRITTEN_EXPORTS`, `cbindgen.toml` `[export] include`, the regenerated `include/fortuna_core.h`, the dispatch tests' list and counts, and the web worker's dispatch if it lists the exports.
- New core codes reuse the existing ones: `not-a-replica`, `core-not-empty`, `outbox-not-empty`. No new code is added.
- Contract text is changed in Task 1, and only there. Each later task implements it exactly.
- fortuna-ui:
  - texts go in `lib/features/local_copy/ui/local_copy_texts.dart`;
  - tests are named `Given…_When…_Then…`, as the repo does;
  - the gates are `flutter analyze`, `flutter test`, `dart format --set-exit-if-changed lib test tool`, `dart run tool/check_boundaries.dart`, plus `ci-check analyze-and-test` at the end of the app tasks.
- Commits:
  - lowercase Conventional Commits; subject ≤ 50 characters, in the imperative; body wrapped at 72, saying why;
  - authored as the owner (`git config user.name`/`user.email` as author and committer);
  - ending with `Claude-Session: https://claude.ai/code/session_01BAem18bfA19Ho4hyGpoBx6`;
  - no Co-Authored-By.
- CHANGELOG: an entry under `[Unreleased]` in each repository, in its style, for every user-visible change.

## Review Focus

1. **A Redo whose create the server superseded.** The redone record and every pending entry and other conflict naming the device id carry the server's id after the conflict settle, so a dependant's Redo is accepted. Test in Task 3 (core) and Task 7 (app).
2. **A range answer whose feed range expired (410) on a write that created records.** The entry settles: the created records are kept at the server's versions, and nothing is substituted into later entries. The next pull's 410 takes a fresh copy once the outbox is empty. Test in Task 6.
3. **`forget` while a start's import is still running.** It answers 409 `core-not-empty` and erases nothing. With no marker, it answers 409 `not-a-replica`, and a plain local account is untouched. Test in Task 2.
4. **The 30-day deletion on an account with receipts and superseded mappings.** Both are gone, the tombstones stay, and another account's receipts stay. Test in Task 4.
5. **Two tabs, one copy, sign-out:** a write in the other tab between the ask and the confirm is seen through `outboxTail`, even when the counts are equal. Test in Task 5.

---

### Task 1: The contract, and `outboxTail` (A57)

**Files:**
- Modify: `docs/superpowers/plans/2026-12-20-local-copy-contract.md` §4
- Modify: `native/fortuna-core/src/replica.rs` (`state`), `native/fortuna-core/src/persistence/replica_store.rs` (`replica_summary`), and the native README, if it lists the state's keys.

**Contract changes, all in §4, in this task:**
- `fortuna_replica_state`'s data gains `outboxTail: number`. It is the highest outbox sequence this copy ever assigned, or 0 when none. It never goes down: sequences are `AUTOINCREMENT` and never reused, and a settle or a refuse doesn't lower it. A write anywhere on the copy raises it, so a reader that saw a tail and reads a greater one knows a write happened in between.
- `fortuna_replica_end`'s body gains `discardPending: boolean` (optional, default false). `keep: false` with pending entries answers **409 `outbox-not-empty`** and changes nothing, unless `discardPending` is true. Conflicts don't count. `keep: true` is unchanged.
- A new row, `fortuna_replica_forget` | `POST /api/replica/forget` | none | `{}` → 200:
  - It erases the copy exactly as `end` with `keep: false, discardPending: true` does: records, outbox, conflicts, marker and key hash. It is for a copy whose device key is lost, so it needs no token.
  - It answers 409 `not-a-replica` when the core has no marker, and touches nothing (a plain local account stays).
  - It answers 409 `core-not-empty` while a start's import is pending or running.
- A new row, `fortuna_replica_conflict_settle` | `POST /api/replica/conflicts/{id}/settle` | token | `{superseded, records}` → 204:
  - It brings a successful Redo into the core, in one transaction:
    1. each superseded device id is rewritten to the server's in every record, pending entry, other conflict and statement to recompute, exactly as settle's step 1;
    2. `records` (`[Change]`) are applied verbatim at their own versions, with no outbox guard. Their ids leave `toRefresh`, and nothing is substituted into any entry's base versions;
    3. the conflict is removed.
  - Unknown keys answer 400 and change nothing. An unknown conflict answers as `fortuna_replica_discard` does for one.
  - The app reads `records` through `GET /api/sync/records?ids=` for every id in the answer's versions (or its range, expanded as for settle), purged and observed lists, `Fortuna-Superseded`'s server ids, and the conflict's target and assigned ids that the server didn't supersede.
  - Because no version is substituted, a pending edit made before the Redo, against the old body, is still refused (412), as it must be. An edit made after the conflict settle has the Redo's body and version.
- Under the table, the Redo paragraph: after a Redo the server accepts, the app calls `conflict_settle` (not `discard`). Only when that fails does it fall back to `discard`, as before.
- In "Taking a fresh copy": the app's `end` passes `discardPending: false`. A sign-out, turn-off or erasure the user confirmed passes `discardPending: true`.

- [ ] **Step 1:** Make the contract edits above (no code).
- [ ] **Step 2: Write the failing tests.**
  - `given_a_new_copy_when_state_is_read_then_outbox_tail_is_zero`.
  - `given_two_writes_one_settled_when_state_is_read_then_outbox_tail_is_the_second_sequence`.
  - `given_an_entry_refused_into_the_conflicts_when_state_is_read_then_outbox_tail_is_unchanged`.
- [ ] **Step 3:** Implement. Read `seq` from `sqlite_sequence` for `native_replica_outbox`, or 0 when there is no row.
- [ ] **Step 4:** `ci/native-build.sh` passes.
- [ ] **Step 5:** Commit.

### Task 2: `end`'s pending guard, and `forget` (A69)

**Files:** `native/fortuna-core/src/replica.rs`, `src/lib.rs` (export `fortuna_replica_forget` and its doc comment), `src/persistence/replica_store.rs`, `build.rs`, `cbindgen.toml`, `include/fortuna_core.h`, the web worker dispatch if it lists exports, and `native/fortuna-core/README.md` (or wherever the replica exports are listed).

- [ ] **Step 1: Write the failing tests.**
  - `given_a_pending_entry_when_ended_without_keep_then_outbox_not_empty_and_nothing_changes`.
  - `given_a_pending_entry_when_ended_without_keep_discarding_pending_then_the_copy_is_erased`.
  - `given_only_conflicts_when_ended_without_keep_then_the_copy_is_erased`.
  - `given_a_ready_copy_when_forgotten_then_records_outbox_conflicts_marker_and_key_are_gone_and_start_is_accepted`.
  - `given_no_marker_and_a_local_account_when_forgotten_then_not_a_replica_and_the_account_stays`.
  - `given_a_start_still_importing_when_forgotten_then_core_not_empty`.
  - `given_a_forgotten_copy_when_its_old_token_is_used_then_not_a_replica`.
- [ ] **Step 2:** Implement. `forget` shares `end_replica`'s erasure, so it keeps its audit row. It takes the owner from the marker, not from a session, and drops that owner's sessions.
- [ ] **Step 3:** `ci/native-build.sh` and `ci-check native-web` pass.
- [ ] **Step 4:** Commit.

### Task 3: `conflict_settle` (A53)

**Files:** as Task 2, plus `src/persistence/replica_store/conflicts.rs`.

- [ ] **Step 1: Write the failing tests.**
  - `given_a_redone_create_the_server_superseded_when_conflict_settled_then_its_dependants_name_the_server_id`. Its dependants are another conflict and a pending entry, and both name the server id afterwards.
  - `given_records_when_conflict_settled_then_they_are_stored_at_their_versions_and_no_base_version_moves`.
  - `given_a_record_in_to_refresh_when_conflict_settled_with_it_then_it_leaves_to_refresh`.
  - `given_an_unknown_key_when_conflict_settled_then_400_and_nothing_changes`.
  - `given_an_unknown_conflict_when_conflict_settled_then_it_answers_as_discard_does`.
- [ ] **Step 2:** Implement. Reuse settle's superseded rewrite (`rewrite_records`, `rewrite_entries` over both entry tables, the dirty statements, `supersede_record`) and `apply_records_on`, without duplicating them. Then derive and recompute what they touched, as settle does.
- [ ] **Step 3:** `ci/native-build.sh` passes, then `ci-check native-web`, `ci-check native-android` and `ci-check native-msrv`, one at a time.
- [ ] **Step 4:** Commit.

### Task 4: The 30-day deletion forgets replay receipts

**Files:** `src/Infrastructure/ArturRios.Fortuna.Data/Billing/EfUserDataPurge.cs`, its tests, `docs/requirements` (the retention wording for receipts, if any says they outlive the deletion), `CHANGELOG.md`.

The purge (`PurgeAsync` / `PurgeEndedAsync`) keeps the account and writes tombstones (FR-SY-22). It leaves the account's `ReplayReceipts`, whose response bodies hold personal data, for up to 90 days, and its `SyncSuperseded` mappings, which are kept as long as receipts.

- [ ] **Step 1: Write the failing test.** `GivenAnAccountWithReplayReceiptsAndSupersededMappings_WhenItsDataIsPurged_ThenBothAreDeletedAndItsTombstonesStay`. Another account's receipts stay.
- [ ] **Step 2:** Implement. In the purge's transaction, after the records' deletion, delete the account's `ReplayReceipts` and `SyncSuperseded` rows. Keep `SyncChanges` (the tombstones) and `SyncAccounts`.
- [ ] **Step 3:** The Data and unit tests pass, plus the purge's functional class on its own (`--filter "Category=Functional&FullyQualifiedName~<Class>"`).
- [ ] **Step 4:** CHANGELOG, then commit.

---

### Task 5: The new core in the app; `outboxTail` and the pending guard (A57, A69)

**Files:** `native/CORE_VERSION` (the full sha of fortuna-api `feature/local-copy-followups`'s head), the regenerated header and bindings (`tool/generate_bindings.dart`), the replica route table and `lib/features/local_copy/data/replica_repository.dart`, `domain/replica.dart`, `state/copy_sign_out.dart`, `state/local_copy_eraser.dart`, `state/start_copy_controller.dart`, `state/lost_copy.dart`, and their tests.

- [ ] **Step 1: Write the failing tests.**
  - The sign-out recheck uses `outboxTail`: a tail that moved between the ask and the confirm asks again, even with equal counts. This replaces the comparison of counts plus `localWriteSignalProvider`. Keep the signal only if something else reads it.
  - `end(keep: false)` passes `discardPending: true` on the paths where the user confirmed losing unsent changes or the server account is gone (sign-out, turn-off, account erasure), and `false` when taking a fresh copy. A 409 `outbox-not-empty` there stops the fresh copy and sends first, as a non-empty outbox does today.
  - `LostCopy.discard` calls `replica.forget()` before it drops the marker and key. `not-a-replica` counts as done. Any other failure keeps the marker and says so with the existing `copyNotDiscarded` text.
  - After a discard, a new start no longer answers `core-not-empty`. Remove the app's "core-not-empty after discard" handling, if it existed only for this.
- [ ] **Step 2:** Implement.
- [ ] **Step 3:** The fortuna-ui gates pass.
- [ ] **Step 4:** Commit.

### Task 6: A settle the range or the core can't complete (A38)

**Files:** `lib/features/local_copy/state/sync_cycle.dart` and its tests.

- [ ] **Step 1: Write the failing tests.**
  - `GivenARangeAnswerWhoseFeedExpired_WhenSettled_ThenEntrySettlesWithRecordsAndNothingSubstituted`. A `410 cursor-expired` (or `invalid-cursor`) while paging the range makes the safe settlement:
    - read `GET /api/sync/records` for the target, the entry's assigned ids and `Fortuna-Superseded`'s server ids;
    - `versions` gets each upsert's version, and `records` gets every upsert;
    - `purged` is empty: an id answered `purge` is left out, so the settle drops or re-keys it;
    - `superseded` is the header.
    
    The core then substitutes nothing, because every versioned id has its body (R38a). The cycle goes on; the next pull's 410 takes the fresh copy once the outbox is empty.
  - `GivenACoreThatRefusesASettle_WhenSettled_ThenTheSafeSettlementIsTried`. When the core answers the settle with a 4xx refusal (not a 5xx or a transport failure), it retries once with the safe settlement. If that is refused too, it settles with `{versions: {}, purged: [], superseded: {}, records: []}`, which drops the device's created records for the feed to bring back. Only if that also fails does the cycle fail, as it does today. Each fallback is logged without bodies.
  - `GivenACoreFailure5xx_WhenSettled_ThenNoFallbackAndTheCycleFails`. Unchanged behaviour.
- [ ] **Step 2:** Implement, keeping `_settle`'s list path unchanged.
- [ ] **Step 3:** The gates pass.
- [ ] **Step 4:** Commit.

### Task 7: A Redo settles into the core (A53)

**Files:** `lib/features/local_copy/state/conflicts_controller.dart`, `data/replica_repository.dart`, `data/sync_server_repository.dart` (if the Redo's response headers aren't read yet), and the tests.

- [ ] **Step 1: Write the failing tests.**
  - After the server accepts a Redo, the controller reads the bodies, in chunks of at most 200 ids. The ids are those the contract §4 `conflict_settle` row lists, from the Redo's `Fortuna-Versions` (range expanded through the feed, falling back as Task 6 on 410) and `Fortuna-Superseded`. It then calls `conflictSettle(id, superseded, records)`, not `discard`.
  - When `conflictSettle` fails, or the bodies can't be read, it falls back to `discard`, exactly as today. The "accepted but not discarded" set keeps its meaning: never send twice.
  - A dependant conflict of a redone create the server superseded is Redone with the server's id: the core rewrote it.
- [ ] **Step 2:** Implement.
- [ ] **Step 3:** The gates pass.
- [ ] **Step 4:** Commit.

### Task 8: The A74 residuals, part one (key, open, session, discard)

**Files:** as each item needs, under `lib/features/local_copy/` and `lib/features/session/`.

The items, from #195's ruling A74:
1. Map any 401 from `replica/open` to key lost, a stored key included. A partial desktop restore that brings the core back without its key must reach the lost-key screen, not strand the device.
2. Give `reloadLocalCopy` a write-generation guard, so a reload that read the marker before a same-tab marker write doesn't overwrite it.
3. Narrow the session guard at `session_controller.dart` (around line 87) to `eraseAccount` only. A re-verify after a key-lost discard must not sign out without a reason.
4. `LostCopy.discard` re-reads the key under the lock before clearing. When a key appeared meanwhile, it doesn't discard, and the copy opens.

- [ ] **Step 1:** One failing test per item, named after the item's condition.
- [ ] **Step 2:** Implement.
- [ ] **Step 3:** The gates pass.
- [ ] **Step 4:** Commit, one commit per item or one for all.

### Task 9: The A74 residuals, part two, and the keep text

1. The device screen shows `copyNotDiscarded` when a discard failed.
2. `retryElsewhere` opens the copy before it lowers its flag, so a failed open leaves the flag up.
3. On resume, a tab that adopts another tab's marker for a different subject ends the session (signs out locally with the existing reason text for another account).
4. The erasure ending (`_markCopyErased` / `LocalCopyEnding.eraseAccount`) is marked under the sync lock.
5. The device key store uses `resetOnError: false`, so a read error never wipes the key.
6. Before downloading the archive for a start, check that the core is empty (`core-not-empty` up front), so a doomed start downloads nothing.
7. On resume, the tab holding the copy acts on an `eraseAccount` ending another tab marked.
8. **Keep text (fortuna-docs #24, question 7):** the keep-the-copy message counts unsent changes only, never conflicts. Conflicts are dropped by `end(keep: true)`, so they don't "stay on this device". When there are conflicts, the screen states them separately: "{n} change(s) the server refused won't be kept." Add that text to `local_copy_texts.dart`, with singular and plural.

- [ ] **Step 1:** One failing test per item.
- [ ] **Step 2:** Implement.
- [ ] **Step 3:**
  - The gates pass, then `ci-check analyze-and-test`.
  - fortuna-ui's CHANGELOG gets entries under `[Unreleased]`: a Redo now shows at once, a lost key can be discarded fully, and the keep message is fixed.
- [ ] **Step 4:** Commit.

---

### Task 10: The docs answer #24's questions

**Files:** in fortuna-docs `feature/local-copy-docs`:
- `content/en/docs/user-guide/local-copy.md`;
- `content/en/docs/user-guide/local-copy-conflicts.md`;
- `content/en/legal/privacy.md`;
- `scripts/required_text.txt`;
- `CHANGELOG.md`.

Each claim is checked against the code: fortuna-api at the branch of Tasks 1–4, and fortuna-ui at the branch of Tasks 5–9.
1. **Erasing the account, and other devices.** Say what another device's copy does after the account is erased.
   - Today a request re-provisions an empty profile with no subscription, so the copy's sync is refused for no subscription, and that device offers to keep the copy or sign out.
   - Verify this in `UserProfileProvisioningMiddleware`, `SubscriptionGateMiddleware` and the app's sync stop handling before writing it.
   - Say that its copy stays on that device until it is kept or signed out of.
2. **Retention of sync data, in the privacy notice:**
   - the change journal and the records of deletions (tombstones, 180 days);
   - replay receipts with their response bodies (90 days);
   - all deleted on erasure;
   - at the 30-day deletion, receipts and mappings are deleted (Task 4), and the records of deletions stay so devices learn of the deletion.
   
   Read the retention values from the server's configuration defaults (`SyncCleanupHostedService` and its options), not from this plan.
3. **What the archive holds.** Keep the page's current wording (refused changes aren't in the archive). It stays an owner question in the PR body.
4. **A copy left after the deletion.** A copy that syncs again after the server deleted the data takes the server's state, so the deleted data leaves the device too. Say to keep the copy before then to hold on to it.
5. **Uninstalling.** Uninstalling the app, or clearing its data or the site's data, erases the copy and its device key, and changes not yet sent are lost. Verify where the key and the core live (Android keystore or secure storage; the web's site storage).
6. **The lost-key screen.** Document *Discard this device's copy*: when a backup restores the copy without its key, the app can't open it, and offers to discard it; unsent changes can't be recovered. Use the app's texts verbatim from `local_copy_texts.dart`.
7. **Redo:** a redone change shows at once (Task 7), if the conflicts page says otherwise.

- [ ] **Step 1:** Add the required_text rows, so the checker fails first.
- [ ] **Step 2:** Write the text.
- [ ] **Step 3:**
  - `PATH=$PWD/node_modules/.bin:$PATH hugo --minify > $TMPDIR/hugo.log 2>&1`;
  - `python3 scripts/check_site.py --public public --build-log $TMPDIR/hugo.log`;
  - `python3 -m unittest discover -s scripts -p "test_*.py"`;
  - `ci-check build`.
- [ ] **Step 4:** Commit.
