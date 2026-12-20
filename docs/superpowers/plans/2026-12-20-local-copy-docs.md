# Local copies on the documentation site (Project 3, docs plan) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** fortuna-docs tells users what a local copy is and how to use it (a guide page, "Keep a copy on this device"), explains the conflict list (a page, "Changes the server refused"), links both from where readers look for them, and states in the privacy notice how a local copy stores data.

**Architecture:** Two Hugo content pages in the user guide, written from the design and the app's requirements and saying nothing more. No code and no new check logic: each page is pinned by rows in `scripts/required_pages.txt` and `scripts/required_text.txt`, which `scripts/check_site.py` reads inside the Dockerfile's `verify` stage, run by `ci/build.sh`. The test comes first in each task: the rows are added, the build fails, then the page is written.

**Tech Stack:** Hugo (extended, >= 0.158.0) with Docsy, Dart Sass from `node_modules`, `scripts/check_site.py` and its unit tests (Python, `unittest`), `ci/build.sh`.

**Spec:** fortuna-api `docs/superpowers/specs/2026-12-20-fortuna-local-copy-sync-design.md` (on branch `feature/local-copy-requirements`; §3.5 to §3.7 and §8, "fortuna-docs: the user guide's 'keep a copy on this device' and conflicts pages, after the code"); fortuna-ui `docs/requirements/Use Case Specification Document.md` UC-55 to UC-61 and `System Requirements Document.md` §3.18 (FR-SY-01 to FR-SY-17), both on branch `feature/local-copy-requirements`. Read the design and those requirements before writing any page: a sentence on a page must be traceable to them.

**Depends on, and must wait for:**
- The billing docs (plan `2026-12-19-billing-docs.md`) are on fortuna-docs `main` already (#22, merge 2809235): `docs/user-guide/plans-and-billing.md`, `content/en/plans/_index.md`, `content/en/legal/privacy.md`, `scripts/required_pages.txt` and `scripts/required_text.txt` exist there.
- **Merging this pull request deploys the site, and it must wait for the release that ships local copies** (fortuna-api, fortuna-ui). The pages describe a feature that does not exist before it. Open the pull request as a draft, say so in its description, and the owner merges it after that release; do not merge it yourself.
- Branch `feature/local-copy-docs`, cut from fortuna-docs `main`, pull request into `main` (the repository's own flow, as the billing docs used).

## Global Constraints

- **Said nothing beyond the design.** Every claim on the pages comes from the design (§3.5 to §3.7), UC-55 to UC-61 or FR-SY-01 to FR-SY-17. Not stated, because the sources do not fix it: how long a sync takes, how large a copy is, what happens to a second device's own copy beyond what FR-SY-15 says about tabs, field-level merging, the 180 days of tombstones or the 90 days of receipts (the guide says only that a device whose cursor the server no longer serves sends its changes and takes a fresh copy, FR-SY-09).
- **Who gets it (FR-SY-01):** a user signed in through Heimdall whom the server admits (a subscription, a grant, or an instance that takes no payments), on a platform where local mode is available (Windows, Linux, Android, and the web), on an instance that offers local copies. Local copies are offered by Heimdall-signed instances on PostgreSQL: Fortuna's hosted instance and its development and homologation instances. A self-hosted server stays server only.
- **Where:** **Settings**, **This device**, choosing *Server only* or *Keep a copy on this device*. The status line states are: *Synced*, *N changes waiting*, *Offline*, *Paused — sign in*, *Paused — payment*, *N conflicts*; the app also shows, at those moments, that another tab keeps this device's copy, that it is taking a fresh copy, and that conflicts must be resolved before the copy is turned off. Use the app plan's (`2026-12-20-local-copy-app.md`) exact wording for those three. The sign-out choices are exactly *Send them*, *Save a copy and sign out*, *Cancel*. The conflict choices are exactly *Redo* and *Discard*.
- **What needs a connection in a local copy (FR-SY-05):** sign-in, billing, Open Finance, consents, users, exchange-rate synchronization, manual exchange rates, file imports (Excel and PDF), import jobs with their review and reconciliation, the personal-data import, and erasure. Offline they show the app's existing "needs a connection" message. Everything else the core answers, offline included.
- **Storage (FR-SY-04, design §3.7):** the device key (32 random bytes) opens the copy without a password and is kept in the platform's secure storage; it does not encrypt the copy, which is stored on the device unencrypted, as local mode's database is. On the web the app first asks the browser for persistent storage and shows whether it was granted (FR-SY-02).
- **Sync (FR-SY-08 to FR-SY-10):** it runs while the app is open: at start, on return to the foreground, a few seconds after a local write, and every 5 minutes. A cycle sends the changes in order, takes in the server's changes, then downloads the attachment files the device lacks. Retries back off from 5 seconds, doubling to 5 minutes. The server's copy is the real one. A 401 pauses sync until the same person signs in again; a 402 pauses it with the billing notice.
- **Terms:** *local copy* is the data kept on a device and synced with the server; *local mode* is the free, serverless mode of the existing `local-mode` page. The pages never use one for the other.
- **Style:** the site's: sentence-case headings, second person for users, no marketing superlatives, British-neutral spelling, relative links through `relref`.

## Review Focus

1. **A self-hoster, or a free local-mode user, thinks they can keep a copy:** the guide's first section says who gets it and that a self-hosted server stays server only; local mode is described as a different thing. Pinned by the text rules in Task 1.
2. **A reader thinks the copy is encrypted:** both the guide and the privacy notice say it is stored unencrypted, and that the device key does not encrypt it. Pinned in Task 1 and Task 3.
3. **A reader signs out, or returns to server only, with changes the server never received and loses them:** the guide says what is offered (*Send them*, *Save a copy and sign out*, *Cancel*), that signing out erases the copy, and that returning to server only needs a connection. Pinned in Task 1.
4. **A reader thinks *Redo* works offline, goes through the device's data, or can bring a record back after another conflict:** the conflicts page says *Redo* is online only, is sent to the server against its current data, and that a conflict leaves the list in no other way than *Redo* succeeding or *Discard*. Pinned in Task 2.
5. **A reader whose subscription ends thinks the unsent changes still reach the server:** the guide says the app states how many will not, drops the outbox and the conflict list, keeps every applied change on the device, and asks for a local-account password. Pinned in Task 1.

---

### Task 1: The guide, "Keep a copy on this device"

**Files:**
- Create: `content/en/docs/user-guide/local-copy.md` (title *Keep a copy on this device*, `weight: 160`, a one-sentence `description`)
- Modify: `scripts/required_pages.txt` (append `docs/user-guide/local-copy/`), `scripts/required_text.txt` (the rows below)
- Test: the checker's own unit tests (`scripts/test_check_site.py`, unchanged) and the build

**Interfaces:**
- Produces: the address `docs/user-guide/local-copy/`, with these headings (anchors later tasks link to): `## What a local copy is`, `## Turning it on`, `## Working offline`, `## The sync status`, `## On the web`, `## Signing out`, `## When the subscription ends`, `## Turning it off`.
- Consumes: the existing `docs/user-guide/local-mode/`, `docs/user-guide/plans-and-billing/`, `docs/user-guide/data-rights/` pages, linked with `relref`.

- [ ] **Step 1: Write the failing test.** Append to `scripts/required_pages.txt` the line `docs/user-guide/local-copy/`, and to `scripts/required_text.txt` these rows (page `docs/user-guide/local-copy/`), each text copied from Global Constraints so the page cannot drift:
  - `Keep a copy on this device`, `Settings`, `This device`, `Server only` (the choice and where it is);
  - `A self-hosted server stays server only` (Review Focus 1);
  - `not: the same as local mode` — and a positive row `local mode` (the pages keep the two apart);
  - `Synced`, `changes waiting`, `Offline`, `Paused — sign in`, `Paused — payment`, `conflicts` (the status line);
  - `needs a connection` and `file imports` (what needs a connection);
  - `unencrypted` and `does not encrypt` (Review Focus 2);
  - `Send them`, `Save a copy and sign out`, `Cancel`, `erases the copy` (Review Focus 3);
  - `only in the tab that holds` (the web, FR-SY-15) and `persistent storage`;
  - `will not reach the server` and `local-account password` (Review Focus 5);
  - `not: end-to-end` and `not: encrypted at rest` (claims the design does not make).
- [ ] **Step 2: Run the build, expecting FAIL.** `ci-check build ~/repositories/fortuna-docs` (the `build` check, which runs `ci/build.sh`). Expected: the `verify` stage fails with `required page not built: docs/user-guide/local-copy/`. For a faster loop, once Step 3 has written the page: `npm ci`, then `PATH=$PWD/node_modules/.bin:$PATH hugo --minify 2>&1 | tee $TMPDIR/hugo.log` and `python3 scripts/check_site.py --public public --build-log $TMPDIR/hugo.log --base-url https://docs.artur-rios.tech/fortuna-docs/`; `public/` is untracked build output, remove it with `$TMPDIR` afterwards.
- [ ] **Step 3: Write `local-copy.md`**, one section each, in this order, from the design and requirements:
  - *What a local copy is, and who gets it*: the data kept on a device and synced with the server, which holds the real copy; works offline with the whole app except the server-only operations; who is offered it, from Global Constraints; not the same thing as local mode (link to `local-mode`); *Server only* is the other choice.
  - *Turning it on* (UC-55, FR-SY-02): Settings, This device; the device's core must hold no data or settled data (link to the move-to-server section of `plans-and-billing`, which describes settling it, and the archive); the copy downloads with its progress, and the app switches to it only once it is complete; if the connection drops first, the device stays server only and the partial copy is erased; on the web it first asks for persistent storage and shows whether the browser granted it, because an evicted copy would lose the changes not yet sent; the device key and what it is (FR-SY-04), unencrypted.
  - *Working offline* (UC-57, FR-SY-05, FR-SY-06): the app opens the copy with the device key, without asking for a password; offline at start it admits the person who holds the copy to the screens the copy answers and checks the session once the server is reachable; the list of what needs a connection; a rejected token keeps the copy open and pauses sync (FR-SY-07); attachments (FR-SY-14): files download in the background within the 1 GB of attachments and the device's storage, a file not yet downloaded opens online only, a file attached offline is sent with the changes, a refusal over the allowance becomes a conflict (link to the conflicts page).
  - *The sync status* (UC-58, FR-SY-08 to FR-SY-11): when it runs; a table of the six states with one line each; the retry back-off; a server that no longer serves the device's position makes the app send its changes and take a fresh copy; a 401 and a 402 pause as in Global Constraints (link to `plans-and-billing`'s late-payment section for the billing notice).
  - *On the web* (FR-SY-15): only the tab that holds the copy syncs; another tab works server only, online, and its changes reach the first tab through the server.
  - *Signing out* (UC-60, FR-SY-16): nothing waiting and no conflict, it erases the copy and its device key and ends the session, and the device keeps its choice, so the next sign-in downloads the copy again; otherwise the app says how many changes have not reached the server, conflicts included, and offers *Send them* (online), *Save a copy and sign out* (the whole copy as a personal-data archive, link to `data-rights`), or *Cancel*; another person signing in on the device signs the first out the same way, without *Send them*.
  - *When the subscription ends* (UC-61, FR-SY-17): the copy stays as the device's free local data; the app says how many changes will not reach the server, conflicts included; you set a local-account password and are shown the recovery codes once; the outbox and conflict list are dropped and the device goes on in local mode (link); subscribing again instead resumes sync and keeps the copy.
  - *Turning it off* (UC-56, FR-SY-03): choose *Server only*; the app sends the changes first, which needs a connection; conflicts left are redone or discarded, or you keep the copy; then the copy and the key are erased.
  - End with a *Sources* paragraph naming UC-55 to UC-61 and FR-SY-01 to FR-SY-17, as `plans-and-billing.md` does.
- [ ] **Step 4: Run the build, expecting PASS** (same command; exit 0, and the quick loop's checker prints no findings). Run `python3 -m unittest discover -s scripts -p "test_*.py"` (expected OK, unchanged). Read the page against Global Constraints; every row of Step 1 is shown and no sentence lacks a source in the design or requirements.
- [ ] **Step 5: Commit** `docs: guide users to keep a copy on a device`.

### Task 2: The conflicts page, "Changes the server refused"

**Files:**
- Create: `content/en/docs/user-guide/local-copy-conflicts.md` (title *Changes the server refused*, `weight: 170`)
- Modify: `scripts/required_pages.txt` (append `docs/user-guide/local-copy-conflicts/`), `scripts/required_text.txt`, `content/en/docs/user-guide/local-copy.md` (replace each mention of conflicts, in the sync-status table and the attachments and sign-out sections, with a `relref` link to this page)

**Interfaces:**
- Consumes: the guide's sections from Task 1.
- Produces: the address `docs/user-guide/local-copy-conflicts/`.

- [ ] **Step 1: Write the failing test.** Append the page to `scripts/required_pages.txt`; rows in `scripts/required_text.txt` for `docs/user-guide/local-copy-conflicts/`:
  - `Redo`, `Discard`, `oldest first`, `the server's reason`;
  - `Redo needs a connection` (Review Focus 4) and `against its current data`;
  - `depends on a refused change`;
  - `in no other way` (no other way for a conflict to leave the list);
  - `not: merge` and `not: automatically` (the design merges and resolves nothing by itself);
  and one row on `docs/user-guide/local-copy/` that it links here: `Changes the server refused`.
- [ ] **Step 2: Run the build, expecting FAIL** (`required page not built: docs/user-guide/local-copy-conflicts/`).
- [ ] **Step 3: Write the page** from UC-59, FR-SY-10, FR-SY-12, FR-SY-13 and design §3.5:
  - *Why a change is refused*: the server's copy is the real one; a change the server answers with 400, 403, 404, 409, 412, 413 or 422 is not applied on the server, the device takes the server's current state of the records it touched, and the change moves to the list with the server's message; nothing is dropped silently and nothing is sent twice. (Name the status codes only in a closing "For reference" line; the body speaks of the server refusing.)
  - *Changes that depend on a refused one*: each later unsent change that names a record the refused change touched or created is listed too, with the reason "depends on a refused change"; the example from UC-59 AF-04, a transaction in an account whose creation was refused.
  - *The list*: from the status line or Settings, This device; oldest first, because a later one may depend on an earlier one; each shows what the change was in words, when it was made, and the server's reason.
  - *Redo*: online only (offline, *Redo* is not available and the app says it needs a connection); sends the change straight to the server against its current data, not through the device's copy, which was already reverted; on success it leaves the list and the records it touched arrive with the next sync, which waits until nothing is waiting to be sent; a second refusal keeps it in the list with the new reason; redo an earlier conflict before one that depends on it.
  - *Discard*: removes it from the list; the device already holds the server's state. A conflict leaves the list in no other way.
  - *Over the storage allowance*: a file attached offline and refused over the plan's 1 GB becomes a conflict like any other.
  - Link back to the guide's *The sync status* and *Signing out* sections.
- [ ] **Step 4: Run the build, expecting PASS**; the checker's link and anchor checks cover every `relref`. Compare the *Redo* paragraph with FR-SY-13 sentence by sentence (Review Focus 4).
- [ ] **Step 5: Commit** `docs: explain the changes the server refused`.

### Task 3: Links and the privacy notice

**Files:**
- Modify: `content/en/docs/user-guide/plans-and-billing.md` (the "Moving your data to the server" section and "When a payment is late, overdue, or the subscription ends": one sentence each, linking `local-copy`; the second says the changes of a local copy that will not reach the server are covered in "When the subscription ends" of the guide), `content/en/plans/_index.md` (one sentence after the paragraph on syncing between devices: a plan lets you keep a copy on a device and use it offline, linking `local-copy`), `content/en/legal/privacy.md` (a section *Local copies*, and the `Last updated:` date set to the day of the change), `scripts/required_text.txt`

**Interfaces:**
- Consumes: the addresses of Task 1 and Task 2.

- [ ] **Step 1: Write the failing test.** Rows in `scripts/required_text.txt`:
  - `docs/user-guide/plans-and-billing/ | Keep a copy on this device`;
  - `plans/ | Keep a copy on this device`;
  - `legal/privacy/ | Local copies`, `legal/privacy/ | unencrypted`, `legal/privacy/ | does not encrypt`, `legal/privacy/ | the device key` (Review Focus 2);
  - `legal/privacy/ | not: end-to-end` (nothing the design does not say).
- [ ] **Step 2: Run the build, expecting FAIL** (text missing on the three pages).
- [ ] **Step 3: Write the links and the privacy section.** The notice's *Local copies* section, in the notice's own voice: on a device where you keep a copy, your data is stored on that device as well as on the server; the file is not encrypted on the device, as in local mode; a device key kept in the platform's secure storage opens it and does not encrypt it; signing out erases the copy and its key from the device; when a subscription ends, the device keeps its copy as its local data, which then stays on the device only. Add nothing about retention, deletion or processors beyond what the notice already says. Keep the notice's opening sentence ("This page says only what Fortuna's requirements already fix. …") untouched. Link the guide with `relref`.
- [ ] **Step 4: Run the build, expecting PASS**; read the three edited places for sentences the design does not support.
- [ ] **Step 5: Commit** `docs: link local copies from billing and privacy`.

### Task 4: The CHANGELOG, the final check and the pull request

**Files:**
- Create or modify: `CHANGELOG.md` at the repository root. At the time of writing fortuna-docs has none: if the billing docs pull request or `main` still has none, create it in Keep a Changelog form (`# Changelog`, `## [Unreleased]`, `### Added`) with the billing entry the billing plan owed (features, plans, terms, refund policy and privacy notice; the billing guide) beside this plan's, and say so in the pull request; if one exists, follow its style.

- [ ] **Step 1: Write the entry** under `[Unreleased]`, **Added**: the user guide "Keep a copy on this device"; "Changes the server refused"; and under **Changed**: the privacy notice states how a local copy stores data, and the billing guide and plans page link the guide.
- [ ] **Step 2: Run the whole check** from a clean tree: `ci-check build ~/repositories/fortuna-docs` and `python3 -m unittest discover -s scripts -p "test_*.py"`; expected exit 0 and OK. Run `git status` and confirm only the files named in this plan changed.
- [ ] **Step 3: Commit** `docs: record the local copy pages`, push `feature/local-copy-docs`, and open the pull request into `main` **as a draft**. Its description says what changes and why, the checks run and passed, and, under what the owner must do: "Merge only after the release that ships local copies (fortuna-api and fortuna-ui) is deployed: merging deploys these pages to the live site." End it with the attribution line the session's instructions give. Check the Jenkins statuses with `tea api repos/artur-rios/fortuna-docs/commits/<sha>/status` and report the `/PR-<n>/` ones.

---

## Self-review

- **Spec coverage:** design §8's two pages (Tasks 1 and 2); UC-55 to UC-61 map to Task 1 (55, 56, 57, 58, 60, 61) and Task 2 (59); FR-SY-01 to FR-SY-17 each appear in Global Constraints or a section named in the tasks; the plans-page and billing-guide links and the privacy statement (Task 3); the CHANGELOG (Task 4). Not documented on purpose: the feed, the ids, receipts, tombstones and replay mechanics (server internals, not user-facing).
- **Step scan:** each page task names its sections and sources, and its tests are the exact text rules; no body is written out where the sources fix the words.
- **Type consistency:** addresses `docs/user-guide/local-copy/` and `docs/user-guide/local-copy-conflicts/`, and the labels in Global Constraints, are used identically in every task.
- **Review Focus:** all five lines have rows in Task 1, 2 or 3.
- **Proportion:** the plan is longer than a page's text because the pages are prose; the plan holds the decisions, not the prose.
