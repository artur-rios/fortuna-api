# Decision: how fortuna-core runs in a browser

- **Date:** 2026-12-18
- **Status:** Decided by the spike (Task 2 of local mode, part A). Part B plans the web build from this.
- **Context:** design §4 "Project 1": the free tier keeps data on the device through `native/fortuna-core`
  (Rust, C ABI, `rusqlite` 0.44 `bundled`). Windows, Linux and Android load it through `dart:ffi`; the web
  cannot, so the core must become WebAssembly with its SQLite database persisted in the browser.
- **Spike:** local branch `feature/spike-web-core` (never pushed). Each option ran the real core: capabilities,
  `fortuna_initialize`, `POST /api/local-accounts`, authenticate, `POST /api/accounts` + `GET /api/accounts`,
  10 000 × `POST /api/transactions`, then every page of `GET /api/transactions` (101 pages of 100). The browser
  was then closed and started again on the same profile, to check that the data was still there and to time a
  second cold start and read.

## Decision

| Question | Answer |
|---|---|
| Target triple | `wasm32-unknown-unknown`, with `wasm-bindgen` (0.2.130, CLI pinned to the crate's version) |
| SQLite build | Unchanged `rusqlite` 0.44 `bundled`, plus its `wasm-bindgen` feature. On this target `libsqlite3-sys` 0.41 builds SQLite through `sqlite-wasm-rs` 0.7 (compiled by clang for wasm32). No SQL or persistence code changes. |
| Persistence | **OPFS**, through `sqlite-wasm-vfs` 0.3 `sahpool`: a Rust port of SQLite's own `opfs-sahpool` VFS, installed as the default VFS before `fortuna_initialize`. Each commit is flushed to OPFS, so it is durable when the call returns. No IndexedDB. |
| Where it runs | A dedicated module Web Worker. OPFS sync access handles exist only in workers, and the worker keeps the UI thread free. |
| How Dart calls it | A `core_dispatcher_web.dart`, picked by the existing conditional import beside `core_dispatcher_native.dart`, built on `dart:js_interop` + `package:web`. It posts `{id, symbol, requestJson}` to the worker and completes on `{id, status, body}`. The body stays a JSON **string**, as with FFI. This is the same `CoreDispatcher.call(symbol, requestJson)` contract the isolate dispatcher has. The worker calls one `#[wasm_bindgen] call(symbol, json) -> [status, body]` export that dispatches by C ABI symbol through the generated `NATIVE_OPERATIONS` table, so routes keep their names on every platform. |
| Cross-origin isolation | **Not needed.** No `SharedArrayBuffer`, no threads, so there are no COOP/COEP headers. `crossOriginIsolated` was `false` in every run. fortuna-ui's `docker/nginx.conf` stays as it is (it already serves `application/wasm` and gzips it). |
| Browsers tried | Headless Chromium 161.0.8219.4, Firefox 162.0.1 and WebKit 27.2, from Playwright 1.66.1. All three work. WebKit is Playwright's Linux build, not Safari on macOS or iOS. |

## Measurements

Machine: the DevOps Server, with the browsers in a container capped at 4 CPUs and 6 GB. The page is served
from the same container, so network time is near zero; times are wall-clock. "Cold start" runs from navigation
start until `fortuna_initialize` returns: fetching and compiling the module, installing the VFS, and opening and
migrating the database. "Write 10 000" is 10 000 sequential `POST /api/transactions` calls, each a separate commit.
"Read 10 000" is the 101 pages of `GET /api/transactions` (PageSize 100). "Durable write" is one more POST
followed by whatever makes it durable.

Every figure is a single run on a shared server, so differences of less than about 20% are noise.

### Chosen option (wasm32-unknown-unknown + OPFS sahpool), size-optimized build, one cached connection

| Browser | Cold start, 1st / 2nd launch (module ready) | Authenticate (Argon2) | Write 10 000 | Durable write | Read 10 000, 1st / 2nd launch | Data after restart |
|---|---|---|---|---|---|---|
| Chromium 161 | 333 / 172 ms (191 / 114) | 28 ms | **39.5 s** (3.9 ms per commit) | 4 ms | 14.5 s / 13.3 s | yes: the account and all 10 001 transactions |
| Firefox 162 | 751 / 287 ms (340 / 235) | 37 ms | **201.6 s** (20 ms per commit) | 19 ms | 18.3 s / 17.7 s | yes |
| WebKit 27.2 | 285 / 143 ms (126 / 95) | 36 ms | **50.4 s** (5.0 ms per commit) | 6 ms | 10.1 s / 11.2 s | yes |

### The same option, default release build

| Browser | Per-call connection: write 10 000 | Read 10 000 | Cold start (1st / 2nd launch) | Cached connection: write 10 000 | Read 10 000 | Cold start |
|---|---|---|---|---|---|---|
| Chromium | 105.0 s | 12.0 s / 13.8 s | 356 / 218 ms | 52.5 s | 10.6 s / 10.5 s | 400 / 271 ms |
| Firefox | 380.0 s | 21.0 s / 23.5 s | 792 / 404 ms | 185.6 s | 17.7 s / 16.3 s | 487 / 257 ms |
| WebKit | 117.8 s | 10.7 s / 11.3 s | 621 / 188 ms | 48.1 s | 9.5 s / 9.8 s | 320 / 203 ms |

A durable single write at 10 000 rows took 11 / 37 / 18 ms (Chromium / Firefox / WebKit) with the per-call
connection, and 6 / 13 / 7 ms with the cached one. The size-optimized build in the first table took 4 / 19 / 6 ms.
The database file was 11.2 MB after 10 001 transactions.

**Native baseline** (same core, x86_64 release build, WAL on local disk, same scenario through the C ABI):
initialize 25 ms, authenticate 20 ms, **write 10 000: 14.9 s, read 10 000: 12.7 s**. Reading costs about the same
in the browser as natively. That is the core's own cost: `GET /api/transactions` loads and filters every
transaction for each page, so 100 pages cost about 100 full scans. Writing is 2.6–13.5× slower than native,
mostly in the OPFS flush on each commit, and Firefox's flush is the slowest. The two are not like for like: the
native run uses WAL, while the browser uses a rollback journal (see "Journal mode" below), which writes more per
commit. The ratio is an upper bound on what the browser alone costs.

### Bundle size

| Build | `.wasm` raw | gzip -9 | brotli 11 | JS glue |
|---|---|---|---|---|
| wasm32-unknown-unknown, default release | 9.47 MB | 2.87 MB | 1.94 MB | 25 KB |
| … `wasm-opt -Oz` | 7.97 MB | 2.71 MB | 1.88 MB | 25 KB |
| … `opt-level=s`, `lto=fat`, `codegen-units=1`, `strip=debuginfo`, then `wasm-opt -Oz` (**recommended**) | **6.45 MB** | **2.16 MB** | **1.59 MB** | 26 KB (6 KB gzip) |
| emscripten (rejected), `-O3` | 8.33 MB | 2.75 MB | 1.93 MB | 79 KB |

nginx's `gzip_comp_level 6` gives slightly more than the gzip -9 column. This is loaded only when the user is in
local mode. It can be fetched lazily, after the Flutter app has started.

## Options tried and why they were not chosen

1. **`wasm32-unknown-emscripten` + IDBFS** (emsdk 7.0.5, `-fwasm-exceptions`, static library linked by `emcc`).
   It **works** in all three browsers without COOP/COEP, and its writes are the fastest (Chromium 31.7 s, Firefox
   37.6 s, WebKit 19.2 s for 10 000; reads 13.5–14.9 s; cold start 295–449 ms). It is fast because the database
   lives in memory (MEMFS) and is copied to IndexedDB only by `FS.syncfs`:
   - A write is lost if the tab closes or crashes before the next sync.
   - Each sync rewrites the whole changed file into IndexedDB. One durable write at 11 MB took 69–117 ms, and
     that cost grows with the database.
   - The whole database is held in wasm memory.
   - Firefox warns that Rust's emscripten output uses the deprecated legacy exception-handling `try` instruction.

   In its favour: the emscripten target builds std with `panic = "unwind"` on wasm exceptions, so `guarded_call`'s
   `catch_unwind` still turns a panic into a 500, as it does natively. On `wasm32-unknown-unknown`, a panic kills
   the instance (see "A panic kills the core" under the risks). That is a real point for emscripten, but it does
   not change the decision: the worker restart described there covers it, while durability and the toolchain do
   not have a workaround.

   It is rejected for weaker durability and a separate toolchain (emsdk, linked by hand). It is the fallback if
   OPFS ever proves unusable.
2. **`wasm32-unknown-emscripten` + SQLite's OPFS through emscripten's WASMFS OPFS backend.**
   - *With pthreads* (the backend's normal mode, and also what SQLite's own `opfs` VFS needs): linking fails,
     because Rust's prebuilt std is not compiled with atomics (`wasm-ld: --shared-memory is disallowed by
     alloc-….o because it was not compiled with 'atomics' or 'bulk-memory' features`). It would need nightly
     `-Zbuild-std` **and** cross-origin isolation (COOP `same-origin` + COEP `require-corp`/`credentialless`)
     on fortuna-ui's nginx. That breaks Google Sign-In: its popup needs the opener, and its scripts and iframe
     from `accounts.google.com` would have to be CORP/credentialless-compatible. Any other third-party embed
     would break the same way. Rejected.
   - *With JSPI* (no threads; `-sWASMFS -sJSPI`, worker): it ran and the data survived a restart, but each write
     took about **700 ms in Chromium and 2.6 s in Firefox 162**. Every `Connection::open` and journal file goes
     through asynchronous OPFS calls, so 10 000 writes would take hours. In WebKit, `fortuna_initialize`
     answered 500 because there is no JSPI. Rejected.
   - SQLite's official OPFS VFSs (`opfs`, `opfs-sahpool`) are JavaScript bound to SQLite's own `sqlite3.wasm`.
     They cannot be attached to the SQLite that `rusqlite` compiles into our module. The chosen option uses the
     Rust port of `opfs-sahpool`, which is the same design inside our module.
3. **SQLite's official WASM build called from Rust through JS**, and **a storage trait with an IndexedDB
   implementation**: not built. Both replace `rusqlite` in `persistence.rs` (1 687 lines, 73 SQL call sites
   outside tests) with an asynchronous JS bridge under a synchronous core, or replace SQL with a key-value store.
   The chosen option needs neither, because the same `rusqlite` code runs unchanged.

## What part B must change in the core (seen in the spike)

1. **No threads on the web.** `Core::spawn_worker` uses `std::thread::spawn`, which panics on
   `wasm32-unknown-unknown`. The spike ran the work inline under `cfg(target_family = "wasm")`. The 202 + job
   route contract still holds: the job is complete when it is first polled. However, a long import or archive
   blocks the worker, and every other call, until it finishes. That blocking, not the cost per commit, is the
   web cost of an import: an import already applies all its rows in one transaction (`store.write(…, |records|
   apply(records, job_id, request, &rows))` in `import.rs`, and the same for an invoice), and
   `NativeStore::transact` commits once per call. Part B decides between inline work and chunked
   work (`wasm_bindgen_futures::spawn_local`, yielding between chunks).
2. **Keep one connection open.** Today every call opens and closes a `Connection`. In the browser, caching one
   per database halved the write time (Chromium 105 → 52 s, Firefox 380 → 186 s, WebKit 118 → 48 s). `sahpool`
   also requires *one connection per database at a time*: it does not coordinate locks between connections. The
   spike's cache counted nested opens (an open while the cached connection was lent out): **0** in this
   scenario. Part B must make the cache the rule and verify that no path opens a second connection, for example
   imports, archives, the personal-data export and migrations.
3. **Target-specific dependencies** (only under `cfg(all(target_family = "wasm", target_os = "unknown"))`):
   `wasm-bindgen`, `wasm-bindgen-futures`, `js-sys`, `sqlite-wasm-rs` 0.7 (`default-features = false`),
   `sqlite-wasm-vfs` 0.3 (`sahpool`), `rusqlite` + `wasm-bindgen`, `chrono` + `wasmbind` (otherwise `Utc::now()`
   panics), `getrandom` 0.4 + `wasm_js` (used by uuid, argon2's password-hash and zip), and `uuid` + `js`.
   Everything else (argon2, zip, calamine, lopdf, regex) compiled unchanged.
4. **A `web` module**: `installOpfs()` (async, once per worker) and `call(symbol, json)`. It should be generated
   by `build.rs` next to the C exports, not written by hand.
5. **Journal mode:** `PRAGMA journal_mode = WAL` has no effect on `sahpool`, which has no shared memory. The
   database uses a rollback journal, as the VFS expects. `databasePath` is a name inside the pool (the spike used
   `fortuna.db`). Attachments live in SQLite rows today, so they go to OPFS with the database.
6. **Build and CI:** `CC_wasm32_unknown_unknown=clang` from an LLVM with the wasm32 target (the emsdk image's
   clang worked), `cargo build --target wasm32-unknown-unknown`, `wasm-bindgen --target web`, `wasm-opt -Oz`
   with explicit features (`--all-features` produced a module Chromium refused: "Invalid import kind 127"). A
   `ci-check` for the web core needs an image with Rust + the target, clang, wasm-bindgen-cli 0.2.130 and binaryen.

## Risks and open questions for part B

- **One tab at a time.** `sahpool` takes exclusive OPFS sync access handles, so a second tab of the app cannot
  open the database while the first holds it. This was not exercised in the spike. Part B needs tab
  coordination, for example Web Locks with a "Fortuna is open in another tab" state, or `pause()`/`resume()`
  handing the pool over.
- **A panic kills the core.** Natively, every route goes through `guarded_call` (`lib.rs`), whose `catch_unwind`
  turns a panic into a 500 and leaves the core running. On `wasm32-unknown-unknown`, stable Rust builds std with
  `panic = "abort"` (`rustc --print cfg --target wasm32-unknown-unknown` reports `panic="abort"`). A panic
  therefore traps the whole instance: JS sees a `RuntimeError: unreachable`, and the core is left in the middle of
  a call, with a lock held or a transaction open. Every later call on that worker must be treated as failed. The
  worker also keeps holding the OPFS sync access handles until it is terminated, so a new worker cannot open the
  database until the old one is gone. Part B's web dispatcher must:
  - detect a dead worker: a trap reported in the reply, an `error` event, or no reply within a timeout;
  - `terminate()` it, which releases the handles;
  - start a new worker, then re-run `installOpfs()` and `fortuna_initialize` (tokens are in memory, so the user
    signs in again unless part B keeps sessions elsewhere);
  - answer the request that was in flight as a failure (a 500-like `CoreUnavailable`). A write that trapped before
    its commit rolled back, so retrying is safe only for reads and idempotent routes. The UI decides for the
    others;
  - report the panic message: install a panic hook (for example `console_error_panic_hook`) that posts the
    message before the trap.
- **Storage can be evicted, and asking to keep it differs by engine.** `navigator.storage.persisted()` was `false`
  in every run. `persist()` was never requested in the spike, so none of what follows was tested here. Without
  persistent mode, an origin's data is "best effort" and can be evicted under storage pressure, which also covers
  OPFS. Engines answer `persist()` differently:
  - **Chromium** grants or denies without a prompt, by heuristics: site engagement, an installed web app, a
    bookmark, notification permission.
  - **Firefox** shows a permission prompt and grants it if the user accepts.
  - **Safari/WebKit** grants it "based on heuristics like whether the website is opened as a Home Screen Web App"
    (WebKit, *Updates to Storage Policy*, 2023). Persistent mode excludes the origin from quota eviction.
    Separately, Safari's Intelligent Tracking Prevention deletes "all of a website's script-writable storage after
    seven days of Safari use without user interaction on the site" (WebKit, *Full Third-Party Cookie Blocking and
    More*, 2020). That post lists IndexedDB, LocalStorage, media keys, SessionStorage and Service Worker
    registrations and cache, but it predates OPFS. The 2023 post lists "File System" among the storage types its
    policy covers and says sites "not interacted with by the user for some time" can be evicted. **Unconfirmed:**
    whether the 7-day rule deletes OPFS. Plan as if it does. Home Screen web apps are not part of Safari: they
    "have their own counter of days of use", and WebKit does not expect their first-party data to be deleted.

  Private-browsing modes may refuse or wipe OPFS. That was not tested either, so the app must report a failed
  `installOpfs()` instead of hanging. Part B's data-safety plan can choose among these, and can combine them:
  - always request `persist()` when local mode is chosen, and show its result;
  - require, or strongly push, installing the app as a web app. On Safari this is the only reliable protection
    from the 7-day rule, and it improves Chromium's grant;
  - remind the user to save the archive backup (export) regularly, more often while the storage is not
    persistent;
  - state the risk where the user picks local mode on the web.
- **Real Safari** (macOS and iOS) was not available here. Only Playwright's WebKit build on Linux ran. Verify
  on a device before release.
- **Firefox writes are slow**: about 20 ms per commit with the cached connection. That is fine for a person's
  clicks. It hurts flows that send one request per row, such as a client loop of `POST /api/transactions` like
  this spike's, or a sync that replays an outbox one record at a time. Such flows need a batch route that commits
  once. Imports already commit once (see "No threads on the web"). The archive restore that Project 2 needs does
  not exist in the core yet (only the export, in `personal_archive.rs`). It must restore the whole archive in one
  `NativeStore::write` transaction, which also gives the all-or-nothing behaviour an import into an empty
  database wants.
- **Reads cost O(all transactions) per page in the core itself.** This is the same natively (12.7 s for 100
  pages at 10 000 rows), so it is a core optimization, not a web one, but the web inherits it.
- **Number precision across JS:** the harness's `JSON.parse` showed `123456789012345.6789` as `…345.67`. The
  dispatcher must pass the body through as a string (as the spike's worker does) and leave decoding to the
  existing Dio adapter.
- **Size:** about 2.2 MB gzip (1.6 MB brotli) on top of the Flutter web app. Load it only for local mode.
