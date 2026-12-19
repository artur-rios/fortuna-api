# Local mode everywhere, part B (the web) — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Local mode works in the browser: the Fortuna core runs as WebAssembly in a Web Worker, its database lives
in the browser's private file system (OPFS), and the web app protects that data as well as a browser allows.

**Architecture:** `native/fortuna-core` builds for `wasm32-unknown-unknown` with `wasm-bindgen`. SQLite stays
`rusqlite` 0.44 `bundled`, persisted through the `sahpool` OPFS VFS. A worker script shipped with the core
(`native/fortuna-core/web/worker.js`) owns the module and answers `{id, symbol, request}` messages with
`{id, status, body}`. In fortuna-ui, a `core_dispatcher_web.dart` implements the existing `CoreDispatcher` contract
over that worker. The rest of the app (the Dio adapter, routes, local accounts) is unchanged. Web data safety comes
from four things: a persistent-storage request, an install offer, backup reminders, and a risk statement where the
user picks local mode.

**Tech Stack:** Rust 1.99.1 (MSRV 1.89 unchanged), `wasm-bindgen` 0.2.130, `sqlite-wasm-rs` 0.7, `sqlite-wasm-vfs`
0.3 (`sahpool`), binaryen `wasm-opt`, Playwright 1.66.1 for the browser smoke test, Flutter 3.50.1 with
`dart:js_interop` + `package:web`.

**Spec:** `docs/superpowers/specs/2026-12-18-fortuna-billing-and-sync-design.md` (§4 Project 1, "Web data safety"),
with the decision record `docs/superpowers/specs/2026-12-18-web-core-decision.md`, which this plan follows. The
throwaway spike is the local branch `feature/spike-web-core` (`native/fortuna-core/src/web.rs`,
`spike-web/web/worker.js`). Read it, and never merge it.

## Global Constraints

- Target `wasm32-unknown-unknown` + `wasm-bindgen` 0.2.130; the CLI is pinned to the crate's version. No emscripten, no threads, no `SharedArrayBuffer`, no COOP/COEP headers.
- Web-only dependencies, only under `cfg(all(target_family = "wasm", target_os = "unknown"))`: `wasm-bindgen` 0.2.130, `wasm-bindgen-futures` 0.4, `js-sys` 0.3, `sqlite-wasm-rs` 0.7 (`default-features = false`), `sqlite-wasm-vfs` 0.3 (`sahpool`), `rusqlite` + `wasm-bindgen`, `chrono` + `wasmbind`, `getrandom` 0.4 + `wasm_js`, `uuid` + `js`.
- Native builds do not change behaviour: `ci/native-build.sh`, `native-msrv` (rustc 1.89) and `native-android` stay green, and `include/fortuna_core.h` does not change.
- The web database name is `fortuna.db`, inside the sahpool pool. `PRAGMA journal_mode = WAL` has no effect there.
- The worker protocol: request `{id: number, symbol: string, request: string}`, reply `{id, status: number, body: string}`, or `{id, error: {kind, message}}` with `kind` one of `openElsewhere`, `storageUnavailable`, `crashed`. The body always stays a JSON **string** and is never parsed in JS.
- Core assets are served under `core/` next to the web app: `core/worker.js`, `core/fortuna_core.js`, `core/fortuna_core_bg.wasm`. They are fetched only in local mode.
- The size budget for `fortuna_core_bg.wasm` after `wasm-opt -Oz` is at most 2.5 MB gzip -9 (the spike measured 2.16 MB).
- One heavy build at a time on this machine (6 CPUs, 8 GB). Rust/WASM builds and browser runs go through containers (`ci-check` or `docker run` with `--cpus 4 --memory 6g`).
- A build address wins over the local default (ruling R9 of part A). The hosted web app keeps opening connected; local mode is reached through "Use this device only". A build without an address (the release zip) defaults to local when the core loads.
- UI text is plain English literals, as everywhere in fortuna-ui. Copy that this plan quotes is used verbatim.
- Tests are named Given-When-Then. Commits are lowercase Conventional Commits with a subject of at most 50 characters. A CHANGELOG entry goes under `[Unreleased]` for every user-visible change.

## Review Focus

1. **A second tab** opens while the first holds the database: it shows "Fortuna is open in another tab" with a retry. It does not hang, and the first tab's data is unharmed. Owned by Task 3 (the worker test) and Task 7 (the dispatcher test).
2. **The browser refuses OPFS** (private browsing, storage off, quota): installing the VFS fails, and the app shows the storage-unavailable notice instead of spinning. Owned by Task 3 and Task 8.
3. **A core panic in the middle of a write:**
   - the in-flight request fails as `CoreUnavailable(crashed)`;
   - the worker is replaced and the database reopens with every earlier commit intact;
   - the next call works once the user signs in again.

   Owned by Task 4 (smoke) and Task 7.
4. **A page reload during a long import:** the import's transaction rolls back. On the next start, the job left `running` is marked failed, so it doesn't stay "running" forever. This applies natively too (an app killed mid-import). Owned by Task 2.
5. **Large amounts cross JS** byte-identical: a body holding `123456789012345.6789` reaches Dart unchanged, because no JSON parse happens on the way. Owned by Task 7.

---

## File Structure

**fortuna-api**, branch `feature/web-core`:
- `native/fortuna-core/Cargo.toml`: the wasm target dependencies, the `single-connection` feature and `[profile.web]`.
- `native/fortuna-core/src/persistence.rs`: the connection holder, the two nested opens removed, and the stale-job repair.
- `native/fortuna-core/src/lib.rs`: inline jobs under `single-connection`, `mod web`, and `dispatch_symbol`.
- `native/fortuna-core/build.rs`: generates `web_dispatch.rs` (a `match` over every exported symbol).
- `native/fortuna-core/src/web.rs` (new): `installOpfs`, `call`, and the panic hook.
- `native/fortuna-core/web/worker.js` (new): the worker, with its Web Lock and protocol.
- `native/fortuna-core/web/smoke/` (new): the Playwright smoke page and runner.
- `ci/native-web.sh` (new; modes `build` and `smoke`), `ci/native-build.sh` (a second test run) and `yggdrasil.yml` (check `native-web`).
- `native/README.md` and `docs/requirements/*`.

**fortuna-ui**, branch `feature/web-local-mode`:
- `ci/fetch-core.sh` (a `web` mode), `Dockerfile` (a core stage), `docker/nginx.conf` (`/core/`), `ci/release-build.sh` (the web zip carries the core), `ci/analyze-and-test.sh` (compiles the web) and `.gitignore`.
- `lib/core/bindings/core_dispatcher_web.dart`, `worker_core_dispatcher.dart` and `core_library_web.dart` (all new), plus the conditional imports in `core_dispatcher.dart` and `core_library.dart`.
- `lib/core/web/` (new): `storage_safety.dart` (persist and the estimate) and `install_offer.dart` (interop). All are interop-thin, with pure state in `lib/features/data_safety/`.
- `lib/features/data_safety/` (new): `backup_reminder_controller.dart`, `ui/backup_reminder_banner.dart` and `ui/storage_status_section.dart`.
- `lib/features/setup/ui/setup_screen.dart` (the risk statement), the core-state notices, `web/index.html`, `web/manifest.json`, `docs/requirements/*`, README, CONTRIBUTING and CHANGELOG.

**fortuna-docs:** more commits on PR #20 (`feature/local-mode-docs`).

**yggdrasil:** a catalog entry for `native-web` after fortuna-api's change merges (Task 11).

---

### Task 1: Requirements for local mode on the web

**Files:**
- Modify (fortuna-ui `docs/requirements/`):
  - `System Requirements Document.md`: FR-CF-05 (:141), plus new FR-CF-12 to FR-CF-16 and NFR rows;
  - `Use Case Specification Document.md`: UC-01, the alternative flows for the web;
  - `Operations & Infrastructure Document.md`: the core assets, nginx `/core/` and the Docker stage.
- Modify (fortuna-api `docs/requirements/`):
  - `System Requirements Document.md`: the native-core NFRs gain the web target;
  - `Operations & Infrastructure Document.md`: the `native-web` check;
  - `Technology Stack Document.md`: the wasm dependencies.

- [ ] **Step 1: Write the requirement changes.** FR-CF-05 becomes "The system shall offer local mode on the web where
  the browser supports Web Workers, WebAssembly and OPFS (`navigator.storage.getDirectory`)." Add:
  - FR-CF-12: one tab at a time owns the local database, and other tabs say so and offer a retry.
  - FR-CF-13: request persistent storage when local mode is chosen on the web, and show its state.
  - FR-CF-14: offer installing the app.
  - FR-CF-15: remind the user to save an archive after 7 days (3 days while storage is not persistent) since the last one.
  - FR-CF-16: state the risk where local mode is picked on the web.

  Also add NFR rows: the `.wasm` budget of 2.5 MB gzip, and the core loaded only in local mode. Trace them in the
  matrix next to BR-25 (:685).
- [ ] **Step 2: Check consistency.** Run `grep -n "FR-CF-05\|until the web core" -r docs` in fortuna-ui. Expected: no
  remaining "no local mode on the web" wording, and the README line (:153) is listed for Task 10.
- [ ] **Step 3: Commit** in each repo: `docs: require local mode on the web`.

### Task 2: One connection and inline jobs (the core, native and testable)

**Files:**
- Modify: `native/fortuna-core/Cargo.toml` (`[features] single-connection = []`), `src/persistence.rs` (`open`
  :1019, `once_per_owner` :88-126, `personal_data_snapshot` :950-992, `migrate` :1399, `initialize` :51) and
  `src/lib.rs` (`spawn_worker` :185, `join_workers` :197).
- Modify: `ci/native-build.sh` (a second `cargo test --features single-connection`).
- Test: the existing module tests, plus new tests in `persistence.rs` and `lib.rs` test modules.

**Interfaces:**
- Produces:
  - `#[cfg(any(feature = "single-connection", all(target_family = "wasm", target_os = "unknown")))]`, the
    "single-connection mode" used by Task 3.
  - In that mode:
    - `NativeStore::open()` lends one cached `Connection` per store;
    - an open while it is lent returns `StoreError` with the message `nested database connection` (never a second
      connection);
    - `spawn_worker(work)` runs `work()` inline.
  - In every mode: `NativeStore::initialize` marks every `native_operation_job` row with status 2 (running) or 1
    (pending) as 4 (failed), with `failure_reason` `"interrupted"`.

- [ ] **Step 1: Write the failing tests** (in `persistence.rs` tests, run under the feature):
  `given_a_lent_connection_when_opened_again_then_it_is_a_nested_connection_error`. Assert
  `store.read(user, |_| store.read(user, |_| Ok(())))` returns `Err` whose text contains `nested database connection`.
  Also `given_a_job_left_running_when_the_core_initializes_then_it_is_failed_as_interrupted`: insert a job with status
  2, re-run `NativeStore::initialize`, then assert status 4 and `failure_reason == "interrupted"`.
- [ ] **Step 2: Run** `cargo test --manifest-path native/fortuna-core/Cargo.toml --locked --features single-connection`
  in the `rust:1.99.1-bookworm` image used by `native-build`. Expected: the two new tests fail. Note which existing
  tests also fail: those are the nested opens to remove.
- [ ] **Step 3: Implement the holder.** Make `open()` return a guard that derefs to `Connection` and puts it back on
  drop. Under the feature, the store keeps a `Mutex<Option<Connection>>` plus a "lent" flag. The default build keeps
  today's open-per-call. `migrate` takes its connection from the holder too, instead of `Connection::open` (:1400).
- [ ] **Step 4: Remove the nested opens.** `once_per_owner` runs its check and its `write` on one connection (pass
  the `RecordTransaction` down instead of calling `self.write` while holding `connection`). `personal_data_snapshot`
  reads audit entries and jobs through the connection it already holds (add `audit_entries_on(&Connection, …)` and
  `list_jobs_on(&Connection, …)`, and keep the public methods as wrappers). Fix any other site the Step 2 run listed.
- [ ] **Step 5: Implement inline jobs and the interrupted-job repair.** In single-connection mode, `spawn_worker` calls
  `work()` and returns; `join_workers` compiles without `std::thread`. The repair runs in `initialize` after `migrate`.
- [ ] **Step 6: Run both suites.** Run `cargo test --locked` and `cargo test --locked --features single-connection`.
  Expected: all pass. Then `cargo clippy --all-targets --locked -- -D warnings` with and without the feature: clean.
- [ ] **Step 7: Add to `ci/native-build.sh`,** after the existing test line:
  `cargo test --manifest-path "$manifest" --locked --features single-connection`. Run `ci-check native-build`.
  Expected: passes, and the header is unchanged.
- [ ] **Step 8: Commit:** `feat(native): use one connection on the web`.

### Task 3: The web build of the core

**Files:**
- Modify: `native/fortuna-core/Cargo.toml` (the target table from Global Constraints, and `[profile.web] inherits =
  "release"`, `opt-level = "s"`, `lto = "fat"`, `codegen-units = 1`, `strip = "debuginfo"`). Also modify `build.rs`
  (emit `$OUT_DIR/web_dispatch.rs`), `src/lib.rs` (`pub(crate) fn dispatch_symbol`, `mod web`) and
  `src/persistence.rs` (gate `prepare_parent` off on wasm).
- Create: `native/fortuna-core/src/web.rs`, `native/fortuna-core/web/worker.js` and `ci/native-web.sh` (mode `build`).
- Test: a `lib.rs` test of `dispatch_symbol`, and `web/worker.test.mjs` (Node's `node:test`, with fake `Worker`
  globals).

**Interfaces:**
- Consumes: single-connection mode (Task 2).
- Produces:
  - `pub(crate) fn dispatch_symbol(symbol: &str, request_json: &str) -> (i32, String)`, compiled on every target. It
    calls the C export of that name, so the hand-written ones (`fortuna_capabilities`, `fortuna_initialize`,
    `fortuna_shutdown`, `fortuna_version`, `fortuna_health`, `fortuna_api_local_accounts_authenticate`,
    `fortuna_api_accounts_get_by_id`) are included, and every generated one too. It frees the string, and answers an
    unknown symbol with 404 and the core's failure envelope, code `UNKNOWN_SYMBOL`.
  - wasm exports: `installOpfs(): Promise<void>` and `call(symbol, json): [status, body]`.
  - The panic hook stores the message in `globalThis.fortunaPanic` (`js_sys::Reflect::set`) before the trap.
  - `ci/native-web.sh build <out-dir>` writes `worker.js`, `fortuna_core.js` and `fortuna_core_bg.wasm` into
    `<out-dir>`. It pins clang (Debian packages `clang`, `lld`, `llvm`), `wasm-bindgen-cli` 0.2.130 (`cargo install
    --locked`, cached by `ci/lib/rust.sh`) and binaryen (a release tarball, checked by SHA-256). It runs `cargo build
    --profile web --target wasm32-unknown-unknown --locked --features single-connection` with
    `CC_wasm32_unknown_unknown=clang`, then `wasm-bindgen --target web`, then `wasm-opt -Oz` with explicit
    `--enable-*` features (never `--all-features`). It fails if gzip -9 of the `.wasm` exceeds 2 621 440 bytes.
- The worker (`web/worker.js`, an ES module) behaves like this:
  - At start it requests the Web Lock `fortuna-core` with `{ifAvailable: true}` and holds it for its whole life. If
    the lock isn't granted, every request answers `{id, error: {kind: "openElsewhere", message}}`.
  - It then does `init()` and `installOpfs()`. If those throw, every request answers `storageUnavailable` with the
    error text.
  - A `RuntimeError` from `call` answers `crashed`, with `globalThis.fortunaPanic ?? error.message`. From then on the
    worker answers every request `crashed`.

- [ ] **Step 1: Write the failing tests:**
  - `given_every_exported_symbol_when_dispatched_then_it_reaches_its_operation` (a `lib.rs` test). For each name in
    `NATIVE_OPERATIONS` and the seven hand-written exports, call `dispatch_symbol(name, "{}")` before initialization
    and assert the status is not 404. Before initialization the core answers 503 or 400, which shows that the name
    routed.
  - `given_an_unknown_symbol_when_dispatched_then_it_is_a_404_unknown_symbol`.
  - `web/worker.test.mjs`, with a stubbed `navigator.locks`, an `installOpfs` that rejects, and a `call` that throws.
    It covers three cases: the lock is refused (`openElsewhere`), OPFS fails (`storageUnavailable` with the
    message), and a trap (`crashed` with `fortunaPanic`, and later requests are still `crashed`). The worker exports
    its handler factory, `createHandler({lock, init, installOpfs, call})`, so the test runs without a browser.
- [ ] **Step 2: Run** `cargo test --locked dispatch_symbol` and `node --test native/fortuna-core/web/`. Expected: both
  fail (function or file missing).
- [ ] **Step 3: Implement** `build.rs`'s `web_dispatch.rs` (a `match symbol { "fortuna_…" => fortuna_…(req, &mut
  out), … }` over every C export), `dispatch_symbol`, `web.rs` (`installOpfs` as in the spike's `web.rs`, `call`
  wrapping `dispatch_symbol`, and a panic hook installed once in `installOpfs`) and `worker.js`. The spike's
  `web.rs` and `worker.js` are the reference. Keep the public C header unchanged: `dispatch_symbol` is `pub(crate)`
  and `web.rs` is cfg-gated.
- [ ] **Step 4: Run** the Step 2 commands (expected: pass), then `ci/native-web.sh build /tmp/web-core` in a
  `rust:1.99.1-bookworm` container (`--cpus 4 --memory 6g`). Expected: three files, and the printed gzip size is at
  most 2.5 MB.
- [ ] **Step 5: Commit:** `feat(native): build the core for the web`.

### Task 4: Browser smoke test and the `native-web` check

**Files:**
- Create: `native/fortuna-core/web/smoke/index.html`, `native/fortuna-core/web/smoke/run.mjs` (Playwright 1.66.1,
  Chromium + Firefox + WebKit) and the `smoke` mode of `ci/native-web.sh`.
- Modify: `native/fortuna-core/Cargo.toml` (feature `smoke-panic`, which adds a symbol `fortuna_smoke_panic` that
  panics; release builds never enable it), `yggdrasil.yml` (check `native-web`), `native/README.md` (the web target,
  the worker protocol and the assets) and `CHANGELOG.md`.

**Interfaces:**
- Consumes: `ci/native-web.sh build` (Task 3).
- Produces: check `native-web` in `yggdrasil.yml`:
  - image `mcr.microsoft.com/playwright:v1.66.1-noble@sha256:6e51ecafc37cbc4a35e851b5610767561f89e7f0de7d2e91032b74a24f854199`;
  - `run: ci/native-web.sh check`, which builds with `smoke-panic`, runs the smoke test, then builds again without
    it and checks the size;
  - `paths` the same as `native-build`'s.

  `ci/native-web.sh` installs the pinned rustup and Rust 1.99.1 in this image the way fortuna-ui's `fetch-core.sh`
  does (checksummed `rustup-init` 1.29.4).

- [ ] **Step 1: Write the smoke scenarios** in `run.mjs`. Each browser serves the build over HTTP from the container,
  and every scenario asserts:
  1. **Persist:** `fortuna_initialize` (`databasePath: "fortuna.db"`), then create a local account, authenticate,
     `POST /api/accounts`, and 20 × `POST /api/transactions`. Reload the page, re-initialize and authenticate, then
     check that `GET /api/transactions` returns the 20.
  2. **Second tab:** while page 1 holds the core, page 2's first call replies `error.kind === "openElsewhere"`. Page
     1 still answers 200. Close page 1, retry on page 2 (a new worker): 200.
  3. **Panic:** call `fortuna_smoke_panic`. Expect `crashed` with a message containing `smoke panic`. Terminate that
     worker and start a new one: it re-initializes, and the 20 transactions are still there.
  4. **Precision:** POST a transaction with amount `123456789012345.6789`. The raw `body` string returned by GET
     contains `123456789012345.6789`.
- [ ] **Step 2: Run** `ci-check native-web` (after adding the check to `yggdrasil.yml`). Expected: all four
  scenarios pass in the three browsers, followed by the size line. It is run alone (it's heavy).
- [ ] **Step 3: Write docs:** `native/README.md` covers the web target, the worker protocol from Global Constraints,
  one tab at a time, and how to build. Add a CHANGELOG entry under Added.
- [ ] **Step 4: Commit:** `build: check the core in a browser`. The PR changes `yggdrasil.yml`, so the owner merges
  it. The check runs only once Task 11's catalog entry is released and pinned.

### Task 5: Fetch and ship the web core (fortuna-ui)

**Files:**
- Modify: `ci/fetch-core.sh` (mode `web <destination>`: runs fortuna-api's `ci/native-web.sh build <destination>` at
  `native/CORE_VERSION`), `native/CORE_VERSION` (the head of fortuna-api `feature/web-core` until it merges, then the
  merge commit, as part A did), and `.gitignore` (`web/core/`).
- Modify: `Dockerfile`. Add a stage `core` from `rust:1.99.1-bookworm@sha256:e6f2cff35d0f309acf8433b4f05878ed77092602c5065cc81801177da0bb3a9c` that
  runs `ci/fetch-core.sh web /core`. The Flutter stage copies `/core` to `web/core/` before `flutter build web`.
- Modify: `docker/nginx.conf` (`location /core/ { try_files $uri =404; }`, with the same headers as `/`, and
  `application/wasm` kept in `gzip_types`) and `ci/release-build.sh` (`ci/fetch-core.sh web web/core` before `flutter
  build web`; `requires` checks that the web zip holds `core/worker.js`, `core/fortuna_core.js` and
  `core/fortuna_core_bg.wasm`).

- [ ] **Step 1: Write the failing check.** Extend `release-build.sh`'s `requires` for the web zip as above, then run
  the web part. Expected: fails with "core/worker.js is missing from the build".
- [ ] **Step 2: Implement** the fetch mode, the Dockerfile stage and the nginx location.
- [ ] **Step 3: Verify.** In the release image (as for Android signing), run the release script's web part: passes.
  Then `docker build` the image. In a running container, `curl -sI /core/fortuna_core_bg.wasm` gives `200` and
  `content-type: application/wasm`, and `curl -sI /core/missing.js` gives `404`, not index.html.
- [ ] **Step 4: Commit:** `build: ship the web core with the web app`.

### Task 6: The web core probe and database name (fortuna-ui)

**Files:**
- Create: `lib/core/bindings/core_library_web.dart`.
- Modify: `lib/core/bindings/core_library.dart:20-21`. Add the arm `if (dart.library.js_interop)
  'core_library_web.dart'` before the ffi one: on the web, `dart.library.ffi` is false. Also modify
  `lib/core/network/api_client.dart:280-302` (`coreDispatcherProvider`) and `lib/main.dart:39`.
- Test: `test/core/bindings/core_library_test.dart` and `test/core/network/api_client_test.dart`.

**Interfaces:**
- Produces:
  - `Future<CoreLibraryAvailability> probeWebCore({required bool supported, required Future<int> Function(String
    url) head})`, a pure function. If `supported` is false it returns `unsupportedPlatform`. If the HEAD of
    `core/fortuna_core_bg.wasm` returns 200 it returns `available`; any other status or an exception gives `absent`.
  - `supported` is `Worker`, `WebAssembly` and `navigator.storage.getDirectory` all present.
  - `platformPrepareDirectories()` on the web runs the probe and stores the result. `platformCoreLibraryProbe()`
    returns it as a `FixedCoreLibraryProbe`, with `libraryPath` `'core/'`.
  - `platformDatabasePath` on the web returns `'fortuna.db'`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAnUnsupportedBrowser_WhenProbed_ThenItIsUnsupportedPlatform`
  - `GivenTheCoreAssetsAreServed_WhenProbed_ThenItIsAvailable` (head → 200)
  - `GivenTheCoreAssetsAre404_WhenProbed_ThenItIsAbsent`
  - `GivenTheHeadRequestThrows_WhenProbed_ThenItIsAbsent`
  - in `api_client_test`: `GivenLocalModeOnTheWeb_WhenTheDispatcherIsBuilt_ThenTheDatabaseIsFortunaDb`, which
    asserts the configuration JSON has `"databasePath":"fortuna.db"`.
- [ ] **Step 2: Run** `flutter test test/core/bindings/core_library_test.dart test/core/network/api_client_test.dart`.
  Expected: they fail (the function doesn't exist).
- [ ] **Step 3: Implement.** `probeWebCore` is pure Dart in `core_library.dart`. `core_library_web.dart` does the
  interop (`package:web` `window.fetch` with method HEAD). The database path is picked by the conditional import, not
  by checking `kIsWeb` inline.
- [ ] **Step 4: Run** the Step 2 tests (expected: pass), then `flutter analyze`. Expected: no issues.
- [ ] **Step 5: Commit:** `feat: find the web core`.

### Task 7: The web core dispatcher (fortuna-ui)

**Files:**
- Create:
  - `lib/core/bindings/worker_core_dispatcher.dart`, pure Dart. It defines `abstract interface class CoreWorkerPort {
    void post(int id, String symbol, String request); Stream<CoreWorkerReply> get replies; void terminate(); }` and
    `typedef CoreWorkerPortFactory = CoreWorkerPort Function()`.
  - `lib/core/bindings/core_dispatcher_web.dart`, the interop. Its port is `web.Worker('core/worker.js', type:
    module)`, and a worker `error` event maps to a `crashed` reply for every pending id. Its `platformCoreDispatcher`
    returns `WorkerCoreDispatcher(...)`.
- Modify: `lib/core/bindings/core_dispatcher.dart`:
  - the conditional import (:15-16): add `if (dart.library.js_interop) 'core_dispatcher_web.dart'` first;
  - `CoreUnavailable` (:38) gains `final CoreUnavailableKind kind` (`enum CoreUnavailableKind {unavailable,
    openElsewhere, storageUnavailable, crashed}`, default `unavailable`).
- Test: `test/core/bindings/worker_core_dispatcher_test.dart` (a fake port).

**Interfaces:**
- Consumes: the worker protocol (Global Constraints), `CoreDispatcher` and `CoreResponse` (core_dispatcher.dart:23,48).
- Produces: `WorkerCoreDispatcher implements CoreDispatcher`. It:
  - answers `CoreResponse(status, body)` with the body untouched;
  - maps an error reply to `throw CoreUnavailable(kind: …)`;
  - on `crashed`, terminates the port, fails every pending call `crashed`, and makes the next call use a fresh port
    from the factory. It replays the remembered `initialize` request on that port first; 409 counts as success;
  - on `openElsewhere`, terminates the port so the next call can retry with a new worker;
  - exposes `Stream<CoreUnavailableKind> get problems` for the UI (Task 8).

  `coreProblemProvider` (a Riverpod `StreamProvider`) is fed from it, or is empty off the web.

- [ ] **Step 1: Write the failing tests** (fake port, no browser):
  - `GivenAReply_WhenCalled_ThenTheBodyIsReturnedByteForByte`, with body `'{"data":{"amount":123456789012345.6789}}'`
    asserted `equals` the same string.
  - `GivenAnOpenElsewhereReply_WhenCalled_ThenItThrowsOpenElsewhere_AndTheNextCallUsesANewPort`
  - `GivenACrash_WhenTwoCallsArePending_ThenBothFailCrashed_AndTheNextCallReinitializesOnANewPort`, which asserts the
    new port's first post is `fortuna_initialize` with the remembered JSON.
  - `GivenStorageUnavailable_WhenCalled_ThenItThrowsStorageUnavailable`
  - `GivenADisposedDispatcher_WhenCalled_ThenItThrowsUnavailable`
- [ ] **Step 2: Run** `flutter test test/core/bindings/worker_core_dispatcher_test.dart`. Expected: fails.
- [ ] **Step 3: Implement** the dispatcher and the interop port. `ffi_transport.dart`'s 503 mapping (:90-94) keeps
  working for every kind.
- [ ] **Step 4: Run** the test file, `test/core/bindings/` and `test/core/network/`, then `flutter analyze` and
  `flutter build web --release` (in the release image; it compiles the web-only file). Expected: everything passes.
- [ ] **Step 5: Commit:** `feat: run the core in a web worker`.

### Task 8: Local mode on the web in the app (fortuna-ui)

**Files:**
- Modify: `lib/features/setup/ui/setup_screen.dart` (:96-181), `lib/features/setup/state/setup_controller.dart:158`
  and `lib/core/config/instance_config.dart` (`useLocalMode`, :175).
- Create: `lib/features/data_safety/ui/core_problem_notice.dart`, shown by the app shell when `coreProblemProvider`
  emits `openElsewhere` or `storageUnavailable`.
- Create: `lib/core/web/storage_safety.dart`, interop: `Future<bool> requestPersistentStorage()`, `Future<bool>
  isStoragePersistent()` and `Future<({int usage, int quota})?> storageEstimate()`. Off the web they return `false`
  / `null` (conditional import). Also create `isWebProvider` (`Provider<bool>`, `kIsWeb` by default), so tests can
  override the platform.
- Modify: `web/index.html` and `web/manifest.json`. The names become "Fortuna" and the description "Personal finance"
  (the placeholders are "fortuna_ui" and "A new Flutter project.").
- Test: `test/features/setup/setup_screen_test.dart` and `test/features/data_safety/core_problem_notice_test.dart`.

**Interfaces:**
- Consumes: `probeWebCore` (Task 6), `coreProblemProvider` and `CoreUnavailableKind` (Task 7).
- Produces: on the web, choosing "Use this device only" calls `requestPersistentStorage()` and then `useLocalMode()`.
  A denied request doesn't block local mode; it's shown in Privacy (Task 9).

Exact copy:
- The risk statement, under the "Use this device only" button on the web only (key `setup.webRisk`): "On the web,
  your data stays in this browser only. Clearing this site's data, or in Safari not opening Fortuna for 7 days, can
  delete it. Install Fortuna and save an archive regularly to keep it safe."
- Open elsewhere (key `core.openElsewhere`): "Fortuna is open in another tab. Close it there, then select Try again."
  The button is "Try again".
- Storage unavailable (key `core.storageUnavailable`): "This browser cannot keep Fortuna's data here, for example in
  a private window. Use a regular window, or connect to an instance." The button is "Use a server instead", which
  goes to setup.

- [ ] **Step 1: Write the failing tests:**
  - `GivenTheWebWithTheCore_WhenSetupIsShown_ThenTheRiskStatementIsShown`
  - `GivenANativePlatform_WhenSetupIsShown_ThenNoRiskStatement`
  - `GivenOpenElsewhere_WhenTheNoticeShows_ThenTryAgainRetriesTheCore`
  - `GivenStorageUnavailable_WhenUseAServerInsteadIsSelected_ThenSetupIsShown`

  The platform is decided by an overridable `isWebProvider`, never `kIsWeb` inline.
- [ ] **Step 2: Run** the two test files. Expected: fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the whole suite as CI does: `ci/analyze-and-test.sh`. Expected: passes.
- [ ] **Step 5: Commit:** `feat: offer local mode on the web`.

### Task 9: Web data safety: storage, install and reminders (fortuna-ui)

**Files:**
- Consumes: `storage_safety.dart` and `isWebProvider` (Task 8).
- Create:
  - `lib/core/web/install_offer.dart`. `web/index.html` captures `beforeinstallprompt` into
    `window.fortunaInstallPrompt`; Dart reads it via interop. It exposes `bool get canPrompt`, `Future<bool>
    prompt()`, `bool get isInstalled` (`matchMedia('(display-mode: standalone)')` or `navigator.standalone`) and
    `bool get isAppleMobile`.
  - `lib/features/data_safety/backup_reminder_controller.dart`, pure.
  - `lib/features/data_safety/ui/backup_reminder_banner.dart` and `lib/features/data_safety/ui/storage_status_section.dart`.
- Modify:
  - `lib/core/storage/preferences_store.dart:20`: new keys `lastArchiveSavedAt` and `backupReminderSnoozedUntil`.
  - `lib/features/privacy/data/archive_saver.dart:18`: on a successful save, write `lastArchiveSavedAt` as an ISO-8601
    UTC instant.
  - `lib/features/privacy/ui/privacy_screen.dart`: add the storage status section, web and local only.

**Interfaces:**
- Produces: `BackupReminderController.shouldRemind({required DateTime now, DateTime? lastSaved, DateTime?
  snoozedUntil, required bool persistent})`, which is true when:
  - local mode is active on the web, `now` is not before `snoozedUntil`, and
  - `lastSaved` is null or older than 7 days (persistent) or 3 days (not persistent).

  "Later" sets `snoozedUntil = now + 1 day`.

Exact copy:
- Banner: "Your data is only in this browser. Last archive saved: {date in the user's locale format, or "never"}."
  The buttons are "Save an archive" (goes to Privacy) and "Later".
- Storage status when persistent: "Kept: this browser will not clear Fortuna's data on its own." When not: "Not
  guaranteed: this browser may clear Fortuna's data when space runs low." The button "Ask the browser to keep it"
  shows only when not persistent.
- Install: when `canPrompt`, the button "Install Fortuna". When `isAppleMobile` and not installed: "In Safari, select
  Share, then Add to Home Screen. Installed, Fortuna's data is safe from Safari's 7-day clean-up." Nothing shows when
  installed.

- [ ] **Step 1: Write the failing tests:**
  - `GivenNoArchiveEver_WhenChecked_ThenItReminds`
  - `GivenAnArchive6DaysAgo_AndPersistentStorage_WhenChecked_ThenNoReminder`
  - `GivenAnArchive4DaysAgo_AndStorageNotPersistent_WhenChecked_ThenItReminds`
  - `GivenLaterSelected_WhenCheckedWithinADay_ThenNoReminder`
  - `GivenConnectedMode_WhenChecked_ThenNoReminder`
  - `GivenANativeLocalInstall_WhenChecked_ThenNoReminder`
  - `GivenASavedArchive_WhenSaveSucceeds_ThenLastArchiveSavedAtIsWritten`
  - `GivenACancelledSave_WhenSaveReturns_ThenLastArchiveSavedAtIsUnchanged`
  - the widget tests for the three status texts and the install button rules (fakes for storage and install).
- [ ] **Step 2: Run** them. Expected: fail.
- [ ] **Step 3: Implement.** The banner sits on the app shell under the core-problem notice.
- [ ] **Step 4: Run** `ci/analyze-and-test.sh`. Expected: passes.
- [ ] **Step 5: Commit:** `feat: keep web data safe`.

### Task 10: CI compiles the web; docs (fortuna-ui, fortuna-docs)

**Files:**
- Modify: `ci/analyze-and-test.sh`. After the tests, run `flutter build web --release --no-web-resources-cdn` without
  the core assets: the probe then finds `absent`, which is fine. This compiles every `dart.library.js_interop` file
  in CI.
- Modify: `README.md` (:149-159 and :153), `CONTRIBUTING.md` (building the web with the core:
  `ci/fetch-core.sh web web/core`) and `CHANGELOG.md` (Added: local mode on the web; storage, install and reminder;
  Changed: the web app's name in the manifest).
- Modify (fortuna-docs, branch `feature/local-mode-docs`, PR #20): `content/en/docs/user-guide/offline-mode.md`
  (local mode on the web, one tab, the risks, installing, the reminder), `installation/_index.md` and
  `docs/fact-sheet.md`.

- [ ] **Step 1: Run** `ci/analyze-and-test.sh` after the change. Expected: passes, including the web build.
- [ ] **Step 2: Build** fortuna-docs: `npm ci`, then `PATH=$PWD/node_modules/.bin:$PATH hugo`. Expected: exit 0, no
  new warnings.
- [ ] **Step 3: End-to-end check by hand.** Build fortuna-ui's image with the core, run it, and in the Playwright
  container drive Chromium to the app:
  1. choose "Use this device only";
  2. create a local account;
  3. add an account;
  4. reload: the account is still there;
  5. open a second tab: the open-elsewhere notice shows.

  Save a screenshot of each in the scratchpad and list them in the PR.
- [ ] **Step 4: Commit** in each repo: `docs: describe local mode on the web`. The fortuna-docs commits go on PR #20,
  which stays unmerged until the release.

### Task 11: Catalog entry for `native-web` (yggdrasil, after fortuna-api's PR merges)

**Files:**
- Modify (yggdrasil): `catalog.yaml` (fortuna-api's `checks` gain `native-web`), `docs/migration-checklist.md` (the
  job row `yggdrasil.yml/native-web on jenkins → check native-web` and the "Check names" row) and `CHANGELOG.md`.

- [ ] **Step 1: Run** `python3 -m unittest test_catalog test_pipeline_config test_pipeline_library` from `scripts/`.
  Expected: OK.
- [ ] **Step 2: Open the PR.** After it merges, a yggdrasil release, the owner's pin and `platform.sh up`, and then
  the branch-rules run for fortuna-api make the check required. All of these are the owner's steps, as for
  `native-android`.

---

**Order and merges:**
1. fortuna-api `feature/web-core` (Tasks 1 api-part, 2, 3, 4). The owner merges it, since it changes `yggdrasil.yml`.
2. Task 11.
3. fortuna-ui `feature/web-local-mode` (Tasks 1 ui-part, 5–10), with `CORE_VERSION` moved to fortuna-api's merge
   commit before it merges.
4. fortuna-docs #20 stays open until the release.

After part B, remove the spike's Docker images (emsdk 7.0.5, ruling R7), and delete the local `feature/spike-web-core`
branch.
