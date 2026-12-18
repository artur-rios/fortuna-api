# Local mode everywhere, part A — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make the free local mode (the native core on the device) the default on Windows, Linux and Android,
with the core shipped inside every build, attachments working locally, and a decision on how the core runs in a
browser.

**Architecture:** The Rust core (`fortuna-api/native/fortuna-core`) is built for Android with the NDK and packaged
into the APK's `jniLibs`; Linux and Windows release builds also start carrying it. fortuna-ui generalizes
`AppMode.desktopOffline` into `AppMode.local`, persists the user's mode, and starts a new install in local mode
wherever the core loads. The web build is *not* in this plan: Task 2's spike decides how the core runs in a
browser, and part B is planned from its decision record.

**Tech Stack:** Rust 1.89+ (core MSRV), Android NDK through `cargo-ndk`, Flutter 3.50.1 / Dart, `dart:ffi`,
Riverpod, go_router.

**Spec:** `fortuna-api/docs/superpowers/specs/2026-12-18-fortuna-billing-and-sync-design.md` — Project 1.

## Global Constraints

- Nothing of Projects 1–3 is **released** until all three are merged (design §4, "Release"): merge into `develop`
  only; no `release/*` of fortuna-api or fortuna-ui for this work.
- Free means without limits: no feature may be gated or reduced in local mode (design §2, anti-goals).
- Each repository's requirements change first (Task 1), then code.
- Android stays a **direct-download APK**; no Google Play, no AAB.
- ABIs for Android: `arm64-v8a` and `x86_64`.
- This machine has no Android SDK/NDK and only the `x86_64-unknown-linux-gnu` Rust target: Android builds and
  checks run in a container image through `ci-check`; never install toolchains with apt.
- A pull request that changes `yggdrasil.yml` or a Jenkinsfile is merged by the owner.
- Tests are named "Given … when … then …" (fortuna-ui strings; Rust `given_…_when_…_then_…`).
- Every user-visible change gets a CHANGELOG line under `[Unreleased]` in its repository.

## Review Focus

1. **An install where the core does not load** (corrupt APK, missing `.so`, unsupported ABI): the app must not
   start in local mode; it falls back to the setup screen with the failure notice, never a blank screen.
   → Task 5, test "Given a local mode chosen earlier and a core that no longer loads…".
2. **Upgrading an existing connected/self-hosted install**: a user who already has an address stored must stay on
   their server; local becomes the default only for installs with no stored choice. → Task 5.
3. **Restart after choosing "Use this device only"**: the choice must survive a restart (today it does not).
   → Task 5.
4. **A large attachment locally** (a 20 MB PDF): attach, list and download must work and download the same bytes.
   → Task 6.
5. **Android process death / app update**: the database path must be in the app's persistent documents directory,
   not a cache or temp directory, so data survives an update. → Task 4.

---

### Task 1: Requirements change for local mode everywhere

**Files:**
- Modify (fortuna-ui `docs/requirements/`): `System Requirements Document.md` (FR-CF-04, FR-CF-05, FR-CF-07,
  `OfflineAvailable` row :411, traceability :684), `Use Case Specification Document.md` (UC-01 AF-03; UC-06, UC-07,
  UC-08 preconditions), `Vision Document.md` (:51), `Operations & Infrastructure Document.md` (:214 IR-21, :319
  Android row, :228 build flags), `../initial/Business Rules.md` (BR-25), `../initial/Technology Stack.md`
  (:27-29, :65, :167), `../initial/Project Overview.md` (:44, :46), `README.md` (:36)
- Modify (fortuna-api): `docs/requirements/System Requirements Document.md` (NFR-29, NFR-34),
  `docs/requirements/Operations & Infrastructure Document.md` (IR-25), `docs/requirements/Technology Stack Document.md`
  (:53, and the stale rusqlite `0.40.2` at :97 → `0.44.0`), `native/README.md` (:3)

**Interfaces:**
- Produces: requirement ids later tasks cite — the reworded FR-CF-04/05/07 and BR-25, and a new **FR-CF-11**
  "The system shall remember the mode the user chose for this installation, and start in it."

- [ ] **Step 1: Reword the rules** (one branch per repository, `feature/local-mode-everywhere`):
  - BR-25 → "Local mode is available on Windows, Linux and Android wherever the installation carries the core
    library, and is the default for a new installation. The web gets it in a later change (design Project 1, part B)."
  - FR-CF-04 → "The system shall offer local mode on Windows, Linux and Android wherever the installation provides
    the core library, and start a new installation in it."
  - FR-CF-05 → "The system shall offer no local mode on the web until the web core exists."
  - FR-CF-07: "desktop offline mode" → "local mode".
  - Add FR-CF-11 (above). UC-01: local is the first path; "Connect to an instance" is the alternative. AF-03 keeps
    "not offered … without the core library".
  - Android row (:319): "An `.apk` carrying the core for arm64-v8a and x86_64. Local mode by default."
  - NFR-29/NFR-34/IR-25 and Tech Stack: Windows x64, Linux x64, **Android arm64-v8a and x86_64**.
- [ ] **Step 2: Add CHANGELOG lines** under `[Unreleased]` → Changed, in both repositories.
- [ ] **Step 3: Commit and open one pull request per repository** into `develop` (`docs: make local mode the
  default everywhere`). Merge when green, as the batch rule for docs PRs.

### Task 2: Spike — the core in a browser (throwaway)

**Files:**
- Create (throwaway branch `feature/spike-web-core`, never merged): anything needed.
- Create (kept): `fortuna-api/docs/superpowers/specs/2026-12-18-web-core-decision.md`

**Interfaces:**
- Produces: the decision record part B is planned from: target triple, SQLite build and persistence (OPFS or
  IndexedDB), how Dart calls it (JS interop), the measured cold start and a 10 000-transaction write/read timing,
  bundle size, and which browsers were tried.

- [ ] **Step 1: Try `wasm32-unknown-emscripten`** with `rusqlite` `bundled` and SQLite's OPFS VFS; run the core's
  `fortuna_initialize` and one `POST /api/financial-accounts` + `GET` in Chrome and Firefox through a minimal HTML
  page. Record what works.
- [ ] **Step 2: Try the alternative** if Step 1 fails or needs cross-origin isolation the app cannot have: a storage
  trait in the core with an IndexedDB-backed implementation on `wasm32-unknown-unknown` (`wasm-bindgen`), or
  SQLite's official WASM build called from Rust through JS. Record what works.
- [ ] **Step 3: Write the decision record** with the chosen option and the numbers above. The spike branch stays
  local and unpushed. Commit the record on `feature/local-mode-everywhere` in fortuna-api.

### Task 3: The core for Android

**Files:**
- Create: `fortuna-api/ci/native-android.sh`
- Modify: `fortuna-api/yggdrasil.yml` (new check `native-android`) — owner merges this PR
- Modify: `fortuna-api/native/fortuna-core/README.md` (build section), `CHANGELOG.md`

**Interfaces:**
- Produces: `native/fortuna-core/target/android/jniLibs/{arm64-v8a,x86_64}/libfortuna_core.so`, archived by the
  check as `android-jniLibs/**`. Task 4 consumes these paths.

- [ ] **Step 1: Write `ci/native-android.sh`**: `set -euo pipefail`; `rustup target add aarch64-linux-android
  x86_64-linux-android`; `cargo install cargo-ndk --locked` (pinned version); `cargo ndk -t arm64-v8a -t x86_64
  --platform 24 -o target/android/jniLibs build --release --locked` from `native/fortuna-core`; then assert both
  `.so` files exist and export `fortuna_capabilities` (`llvm-nm -D … | grep -q fortuna_capabilities`).
- [ ] **Step 2: Add the check** to `yggdrasil.yml`: an image with Rust ≥ 1.89 and NDK r27 (pinned by digest),
  `run: ci/native-android.sh`, `paths` as `native-build`'s, `archive: "native/fortuna-core/target/android/jniLibs/**"`.
- [ ] **Step 3: Run it locally** with `ci-check native-android ~/repositories/fortuna-api`. Expected: exit 0, both
  libraries listed.
- [ ] **Step 4: Commit and open the PR** (`build: build the native core for android`). Note in the PR that the
  owner merges it (yggdrasil.yml).

### Task 4: fortuna-ui loads the core on Android

**Files:**
- Modify: `lib/core/bindings/core_library_native.dart:33` (platform check), `:44-62` (`locate`)
- Modify: `lib/core/bindings/core_library.dart:60-61` (`coreLibraryFileName`), `:84` (`platformDatabasePath`)
- Modify: `android/app/build.gradle.kts` (`ndk { abiFilters += listOf("arm64-v8a", "x86_64") }`)
- Create: `native/CORE_VERSION` (the fortuna-api tag or commit the app's core is built from), `ci/fetch-core.sh`
- Modify: `ci/release-build.sh` (call `ci/fetch-core.sh`, copy into `android/app/src/main/jniLibs/` and beside the
  Linux bundle's executable), `.github/workflows/release-windows.yml` (build the core at `CORE_VERSION` and copy
  `fortuna_core.dll` beside the exe)
- Test: `test/core/bindings/core_library_test.dart`

**Interfaces:**
- Consumes: Task 3's `jniLibs` layout.
- Produces: `String coreLibraryFileName({required bool isWindows})` unchanged for desktop; on Android
  `NativeCoreLibraryProbe.locate()` returns the bare `'libfortuna_core.so'` (the loader finds it in the APK's
  native library directory). `platformDatabasePath` returns `<getApplicationDocumentsDirectory()>/fortuna.db` on
  Android.

- [ ] **Step 1: Write the failing tests** in `core_library_test.dart`:
  - "Given Android, when the core library is classified with a library that opens, then it is available" —
    `classifyCoreLibrary(platformSupportsOffline: true, locatedAt: 'libfortuna_core.so', open: (_) => true)` →
    `CoreLibraryAvailability.available`.
  - "Given Android, when the database path is resolved, then it is in the documents directory" — the resolver
    given documents dir `/data/user/0/app/files` returns `/data/user/0/app/files/fortuna.db`.
- [ ] **Step 2: Run** `flutter test test/core/bindings/core_library_test.dart`. Expected: the new tests FAIL.
- [ ] **Step 3: Implement**: `platformSupportsOffline: Platform.isWindows || Platform.isLinux || Platform.isAndroid`;
  `locate()` returns `'libfortuna_core.so'` on Android without probing the file system; the Android database path
  as above.
- [ ] **Step 4: Run** the tests. Expected: PASS. Then `flutter analyze` — no issues.
- [ ] **Step 5: Packaging**: write `ci/fetch-core.sh <platform>` that clones fortuna-api at `native/CORE_VERSION`
  (as `ci/header-drift.sh` clones it) and builds the core for `linux` (cargo) or `android` (Task 3's script);
  wire it into `ci/release-build.sh` and the Windows workflow. Verify with `ci-check build` (release check) that
  `dist/` holds an APK whose `lib/arm64-v8a/libfortuna_core.so` exists (`unzip -l`) and a Linux tarball with
  `libfortuna_core.so` beside the executable.
- [ ] **Step 6: Commit** (`feat: load the core on android and ship it in builds`).

### Task 5: Local is the default, and the mode is remembered

**Files:**
- Modify: `lib/core/session/session.dart:23` — `enum AppMode { connected, selfHosted, local }` (rename
  `desktopOffline` → `local` across lib/ and test/)
- Modify: `lib/core/storage/preferences_store.dart:20-31` — add `PreferenceKey.instanceMode`
- Modify: `lib/core/config/instance_config.dart:84-150` — startup resolution, `restore()`, `useOfflineMode()` →
  `useLocalMode()`; remove the unused `supportsOfflineMode` (:104-109)
- Modify: `lib/core/config/app_config.dart:39` — `FORTUNA_TRANSPORT_FFI` keeps forcing local (developer builds)
- Modify: `lib/features/setup/ui/setup_screen.dart`, `lib/features/setup/state/setup_controller.dart:158-180`
- Modify: `lib/app/route_guard.dart` (mode name only)
- Test: `test/core/config/instance_config_test.dart`, `test/features/setup/setup_screen_test.dart`,
  `test/features/setup/setup_controller_test.dart`

**Interfaces:**
- Produces: `Future<bool> InstanceConfigController.useLocalMode()` (persists `instanceMode=local`, returns false
  when the core is not available); `restore()` order: stored `instanceMode=local` and core available → local;
  stored address → selfHosted; nothing stored and core available → local; otherwise connected/setup as today.

- [ ] **Step 1: Write the failing tests** in `instance_config_test.dart`:
  - "Given a new installation where the core loads, when the app starts, then it starts in local mode".
  - "Given a stored instance address, when the app starts, then it stays self-hosted even though the core loads".
  - "Given local mode chosen earlier, when the app restarts, then it starts in local mode".
  - "Given a local mode chosen earlier and a core that no longer loads, when the app starts, then it shows setup with
    the failure notice" (`offlineFailed` true, mode not local).
- [ ] **Step 2: Write the failing widget test** in `setup_screen_test.dart`: "Given the core loads, when setup is
  shown, then 'Use this device only' comes first and 'Connect to an instance' second" — find `Key('setup.offline')`
  above `Key('setup.address')`; caption reads "Your data stays on this device. No server, no network."
- [ ] **Step 3: Run** `flutter test test/core/config test/features/setup`. Expected: the new tests FAIL.
- [ ] **Step 4: Implement** the rename, `PreferenceKey.instanceMode`, `useLocalMode()`, the `restore()` order above,
  and the setup screen order and caption.
- [ ] **Step 5: Run** `flutter test` (whole suite) and `flutter analyze`. Expected: all pass, no issues.
- [ ] **Step 6: Commit** (`feat: start in local mode and remember the mode`), CHANGELOG under Changed.

### Task 6: Attachments work locally

**Files:**
- Modify: `lib/features/attachments/ui/attachments_section.dart:16, 38-72` — remove the offline block
- Modify: `lib/core/network/ffi_transport.dart` — the response of `GET /api/attachments/{id}` becomes the file's
  bytes with `content-type` and `content-disposition`, as over HTTP
- Test: `test/features/attachments/attachments_test.dart`, `test/core/network/ffi_transport_test.dart`
- Possibly modify (fortuna-api): `native/fortuna-core/src/operation.rs` only if the core's record lacks
  `contentType`/`fileName` (add a core test `given_an_attachment_when_read_then_it_carries_its_name_type_and_content`)

**Interfaces:**
- Consumes: the core's attachment record `{id, fileName, contentType, content (base64), …}`.
- Produces: `ResponseBody coreAttachmentResponse(Map<String, Object?> record)` in `ffi_transport.dart`.

- [ ] **Step 1: Write the failing tests**:
  - ffi_transport: "Given the core answers an attachment record, when the app downloads it, then it receives the
    decoded bytes with the record's content type and file name" — record content base64 of bytes `[1,2,3]`,
    `contentType: 'application/pdf'`, `fileName: 'a.pdf'` → body bytes `[1,2,3]`, header `content-type:
    application/pdf`.
  - attachments: "Given local mode, when the attachments section is shown, then the add button is offered" —
    `Key('attachments.add')` found, `Key('attachments.offline')` not found.
  - attachments: "Given local mode and a 20 MB PDF, when it is attached and downloaded, then the same bytes come
    back" (fake dispatcher echoing the stored record).
- [ ] **Step 2: Run** `flutter test test/features/attachments test/core/network`. Expected: FAIL.
- [ ] **Step 3: Implement** `coreAttachmentResponse` and route `GET /api/attachments/{id}` through it in
  `FfiHttpClientAdapter`; remove `attachingUnavailableOffline` and its condition.
- [ ] **Step 4: Run** `flutter test` and `flutter analyze`. Expected: all pass.
- [ ] **Step 5: Commit** (`feat: attach files in local mode`), CHANGELOG under Added.

### Task 7: User documentation

**Files:**
- Modify (fortuna-docs `content/en/docs/`): `user-guide/offline-mode.md` (rename the page to "Local mode", :11),
  `installation/_index.md` (:473-498), `architecture/_index.md` (:294, :306-307), `user-guide/signing-in.md`
  (:56-61), `overview/_index.md` (:107, :122-127), `concepts/_index.md` (:403-405), `../_index.md` (:69),
  `docs/fact-sheet.md` (:613)

- [ ] **Step 1: Rewrite** each passage to: local mode is the default on Windows, Linux and Android, with the core in
  the build; the web connects to an instance until part B; attachments work locally; the "cannot be signed into
  yet" lines are removed.
- [ ] **Step 2: Build** with `npm ci` then `PATH=$PWD/node_modules/.bin:$PATH hugo`. Expected: exit 0, no new
  warnings.
- [ ] **Step 3: Commit and open the PR** (`docs: describe local mode everywhere`). Merge after Tasks 4–6 merge.

---

**Part B** (the web core, its storage, the JS-interop transport, and web data safety: persistent storage request,
install prompt, backup reminders, the stated risk) is planned from Task 2's decision record.
