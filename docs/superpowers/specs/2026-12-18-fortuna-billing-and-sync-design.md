# Fortuna billing and sync — design

**Date:** 2026-12-18
**Status:** approved in conversation with the owner; this document records it
**Repositories:** fortuna-api (and its `native/fortuna-core`), fortuna-ui, fortuna-docs

## 1. Intent

Fortuna becomes **free to use, everywhere, with the data on the device**, and the owner charges only for
what costs the owner money per user:

- **keeping a user's data on the owner's server and syncing it between devices**, and
- **Open Finance** (bank connections through Pluggy, whose credentials and fees are the owner's).

Everything else, every screen and feature, is free. A free user can also sync between their own devices
for free through their own cloud drive, as Mosaic does.

Billing goes through **Moneta**, the owner's billing engine, on the same Moneta seller as Heimdall and
Mosaic, with one Moneta integration for Fortuna (its own API key and webhook secret).

## 2. Goals, non-goals, anti-goals

**Goals**

- G-1. The full app works for free on Windows, Linux, Android and the web, with the data only on that device.
- G-2. Two paid plans, sold through Moneta: **Sync** and **Sync + Open Finance**.
- G-3. A paying user chooses, **per device and at any time**, between *server only* and *a local copy synced
  with the server*.
- G-4. A free user can sync devices through Dropbox, OneDrive or a folder, encrypted on the device.
- G-5. Nobody loses data: subscribing moves it up, ending a subscription moves it back down.

**Non-goals (for now)**

- An Open Finance–only plan. There is none: Open Finance always comes with server sync.
- Open Finance without the data on the server (a relay that keeps only the connection). Possible later.
- A free trial. The whole app is already free on the device.
- iOS and macOS apps. iPhone and Mac users use the web app.
- End-to-end encryption of the **server** copy. The server must read the data: Open Finance, imports and
  reports run there. Drive sync (G-4) *is* end-to-end encrypted.

**Anti-goals (failure even if it works)**

- Any feature other than server sync and Open Finance ending up behind a paywall, including limits on
  accounts, transactions, imports, reports or exports in the free app.
- A user losing data when they subscribe, change plan, switch a device's mode, or stop paying.
- The owner paying Pluggy for connections of users who no longer pay for them.
- A device in "local copy" mode silently dropping a change the server refused.

## 3. The decisions

### 3.1 Plans and prices (owner-approved, may change later)

Monthly or yearly, a year at ten months' price; each price carries a BRL and a USD amount in Moneta's catalogue.

| Plan | Adds to the free app | Monthly | Yearly |
|---|---|---|---|
| **Sync** | Data on the owner's server, synced across the user's devices; up to **1 GB** of attachments | $4 / R$ 19,90 | $40 / R$ 199,00 |
| **Sync + Open Finance** | Everything in Sync, plus up to **5 active bank connections** (Pluggy items) | $10 / R$ 49,90 | $100 / R$ 499,00 |

Reasoning recorded for later changes: Sync matches Mosaic's entry plan; Pluggy publishes no per-connection
price — its Data plan starts at R$ 2.500/month with volume included, tied in one Pluggy post to about 500
active connections (≈ R$ 5 per connection/month), so 5 connections cost ≈ R$ 25/month at full volume.
About 50 subscribers to the Open Finance plan cover Pluggy's minimum. The 5-connection cap matches what Pluggy
gives individuals free (Meu Pluggy). Prices live in Moneta's catalogue; Fortuna reads them, never hard-codes them.

### 3.2 Plan behaviour (owner-approved)

- **Subscribing** uploads one device's local data to the server: the user chooses which device's data becomes the
  server copy. Before any other device that holds local data joins, it saves that data as a personal-data archive
  file (the existing export) where the user chooses, then switches to the server copy. Nothing is merged and nothing
  is lost.
- **No free trial.**
- **Downgrading** from Sync + Open Finance to Sync takes effect at the end of the period already paid, when Moneta
  applies the smaller plan; the bank connections are then removed at Pluggy (stopping the owner's cost); the data they
  imported stays.
- **A late payment** changes nothing while Moneta is still retrying it: the user is still subscribed and the
  connections keep synchronizing. **Once Moneta suspends the subscription**, Pluggy synchronizations pause; the
  connections are deleted only when the subscription ends.
- **Ending a subscription:** the app moves the user's data back into the device's local database, so the user
  goes on for free; the connections are removed at Pluggy at once; the server deletes its copy **30 days
  after the end**, warning the user before it does.
- **Existing production users** are granted Sync + Open Finance by the owner (a plan granted outside Moneta's
  checkout, as Mosaic's spec has), so nobody loses anything at release.
- **Sign-up stays invite-only**, as for all the owner's apps for now: a free user subscribes only once they have an
  invitation to Fortuna's Heimdall scope; the Plans screen says so. Opening sign-up is a later, separate decision.
- **Self-hosting stays free**: a self-hosted fortuna-api has no plans and no limits; Open Finance on it uses the
  self-hoster's own Pluggy credentials.

### 3.3 Device modes

| Who | Mode | Where the data is | Offline? |
|---|---|---|---|
| Free user | **Local** (default for every new install) | The native core's database on the device | Yes |
| Free user | **Local, synced through a drive** | Each device's core database; encrypted change sets in the user's drive | Yes |
| Subscriber | **Server only** | fortuna-api (today's hosted mode) | No |
| Subscriber | **Local copy, synced with the server** | fortuna-api holds the real copy; the device keeps a replica in its core | Yes |
| Anyone | **Self-hosted** | The user's own fortuna-api | As server only |

A subscriber picks the mode **per device**, in Settings, **at any time**. Switching from *server only* to
*local copy* downloads the data into the core and starts syncing; switching back pushes any pending change,
then removes the local copy.

### 3.4 Approaches considered

**What the paid server sync is**

1. *The paid plans are today's hosted mode* — chosen as the **server only** mode.
2. *Local-first everywhere, the server as one more sync remote (as Mosaic)* — rejected as the only model: it
   would turn fortuna-api into a sync server and make every server feature (Pluggy, imports, reports) merge into
   device databases. The owner then asked for **both**: server only, and a synced local copy, chosen per device.

**How a local copy stays in step with the server** (owner chose A)

- **A. Replay and change feed — chosen.** The core answers the same 116 operations as fortuna-api with the same
  contracts, so a change made on a synced device is queued as the API call it already is and replayed against
  fortuna-api when online; the server offers a change feed ("everything changed since cursor X") that devices
  apply to their core. Server wins on conflict; the user sees each refused change and redoes or discards it.
- B. Record merging on the devices (Mosaic-style) — rejected: the ledger's rules (balances, statements,
  transfers, installments) would have to hold under any merge.
- C. A read-only local copy — rejected: not "works offline."

**Open Finance and the server** (owner chose A)

- A. Open Finance requires server sync — chosen; one data home for bank imports.
- B. Open Finance relayed to local-only devices — deferred.

## 4. The work, in order

**Release:** Projects 1, 2 and 3 ship as **one release** (owner's decision): billing never reaches users before a
subscriber can keep a synced local copy, so no desktop user loses offline use by subscribing. They are built and
merged in the order below; nothing is released until all three are in. Project 4 follows as its own release.

Four projects, each starting as a requirements change in Fortuna's documents (fortuna-api `docs/requirements`,
fortuna-ui's specs, then fortuna-docs' user pages) before any code, as Heimdall's and Mosaic's billing did.

### Project 1 — Local mode on Android and the web

*Why first:* the server cannot be charged for while the web and Android have nowhere else to keep data.

- Build `fortuna-core` for **Android** (arm64-v8a and x86_64 at least) and load it through the existing
  `dart:ffi` bindings; extend `platformSupportsOffline` to Android.
- Build `fortuna-core` for the **web** as WebAssembly, with its database persisted in the browser (OPFS or
  IndexedDB), and a JS-interop transport beside today's `FfiTransport` exposing the same request/response
  contract. **Risk:** the core uses `rusqlite` (bundled SQLite); compiling it for the web is the open technical
  question. Start with a spike comparing `wasm32-unknown-emscripten` + SQLite's own WASM build with OPFS against
  alternatives, and decide before specifying the web build.
- **Local becomes the default** for a new install (`AppMode.desktopOffline` generalized, e.g. `AppMode.local`),
  on every platform; the setup screen offers "Sign in to Fortuna's server" and "Use my own server" as the other
  paths.
- The local account (local-account routes, Settings → Security) works on all four platforms.
- **Attachments offline:** today they are blocked in the UI offline. The free app must cover them (anti-goal: no
  feature behind the paywall): store attachments in the core (a file store beside the database on native, OPFS
  on the web).
- **Web data safety** (free web users keep data only in the browser, which can lose it: Safari clears a site's
  storage after about 7 days without a visit unless the app is on the Home Screen, and any browser loses it when site
  data is cleared): request persistent storage, offer installing the app (to the Home Screen or as a desktop app),
  remind the user regularly to save an archive backup, and state the risk where the user picks local mode. *(Builder's
  call recorded by the designer.)*
- **Android stays a direct download** (no Google Play for now, owner's decision), so Moneta's hosted checkout works
  on every platform; Google Play's billing rules are a later concern.
- Builds: an Android APK carrying the core, a web build carrying the WASM core; CI checks for both through
  `ci-check`.

### Project 2 — Billing and server-only mode

- **Moneta in fortuna-api:** `ArturRios.Billing.Moneta` registered as Heimdall does
  (`Registration/BillingRegistrationExtensions.cs`, `AddMonetaBilling(read, "FORTUNA", …)`), settings
  `FORTUNA_MONETA_*`, the webhook route on `api/billing` like Heimdall's `BillingWebhookController`.
  A switch to run with payments disabled (self-hosting, development): then every signed-in user has every
  feature.
- **Subscriptions:** a subscription per Fortuna account (plan, cycle, state, period end, granted-or-paid),
  updated from Moneta's events; the owner's grant (a plan given without checkout) for existing users.
- **Endpoints for the app:** whether payments are enabled and the plans with their prices read from Moneta
  (as Mosaic's `GET /api/server`); start a checkout; open the customer area; change plan; cancel.
- **What the plan gates** — on the server only, never in the free app:
  - using the hosted server at all needs an active subscription (or a grant) — a signed-in user without one sees
    the plans and their local data, nothing is lost;
  - creating a Pluggy connection needs Sync + Open Finance and fewer than 5 active connections; synchronizing an
    existing one needs the plan too;
  - attachment uploads stop at 1 GB of the account's attachments.
- **Suspension, downgrade and end:** while Moneta reports the subscription suspended, refuse Pluggy
  synchronizations (scheduled and manual); when the Open Finance plan ends or the downgrade takes effect, delete the
  account's Pluggy items at Pluggy and mark the connections removed; keep imported data. On the subscription ending,
  start the 30-day clock; warn the user (email through Hermes and a banner, with a link to download the archive)
  before deletion; delete the server copy when it runs out, unless the user subscribed again. *(Designer's calls:)*
  each device that opens after the end takes the server's copy into its local database, and a local-copy device keeps
  its replica, with any change the server never received kept locally; the server deletes on day 30 whether or not
  a device downloaded; a user who subscribes again within the 30 days chooses whether this device's copy or the
  server's becomes the server copy (the server's by default), through the archive import in replace mode.
- **Moving data up and down:** a **personal-data archive import** on both sides — fortuna-api restores an archive
  into an empty account (upload on subscribing), and the core restores one into an empty local database (download
  on ending, and the first sync of a local copy). Exports of the archive already exist on both sides
  (`EfPersonalDataArchiveBuilder`, the core's own archive); the import is new, keeps every record's public id and
  timestamps, and is idempotent. It has two modes: *into an empty account or database*, and *replace* (subscribing
  again within the 30 days).
- **Accounts:** a free user's local account is not a Heimdall account; subscribing signs the user in to Fortuna's
  Heimdall scope first, which needs an invitation while sign-up is invite-only (§3.2).
- **The app:** a Plans screen (from the server's plan list), checkout through Moneta's hosted page, a Billing
  section in Settings (plan, renewal, change, cancel, customer area), the gating messages, the 30-day warning.
- **Public pages** (fortuna-docs or the app's public page): features, prices, terms, refund policy and privacy
  notice reachable before anything is sold, as Mosaic requires.
- **Owner set-up** (documented, done by the owner): the Fortuna integration in Moneta's seller area, the two
  products with monthly and yearly prices in BRL and USD in Moneta's catalogue, the webhook endpoint, the price
  ids in Fortuna's settings, and the grants for existing users.

### Project 3 — Local copies synced with the server

- **Per-device mode switch** in Settings for subscribers: *server only* ↔ *local copy*.
- **Outbox on the device:** while in *local copy* mode, every write the app sends to the core is also queued, in
  order, as the API request it is (method, route, body, the record ids the core assigned), and replayed against
  fortuna-api when online. Ids are assigned on the device and kept by the server, so a replayed create keeps its
  id (the server must accept a client-supplied public id on create for replay; today it assigns them).
- **Change feed on the server:** `GET` changes since a cursor, per account, covering every resource the core
  holds (creates, updates, soft deletes and purges), ordered and paged; the cursor survives restarts. Based on
  each record's `UpdatedAt` and lifecycle state, or on the audit trail — the builder decides, but the feed must
  not miss a change made in the same instant as the cursor.
- **Operations that create further records** (transfers' two legs, installment plans' charges, statements,
  recurring occurrences, reconciliation): the replayed request carries **every id the core assigned**, derived
  records included, and the server creates them with those ids, so later offline edits of them replay cleanly.
  **File imports (Excel, PDF) are not replayed:** in local-copy mode the file is sent to the server and processed
  there, its results arriving through the feed, because the two sides' parsers differ; such an import waits for a
  connection. Free local mode keeps importing on the device. *(Designer's calls.)*
- **Conflicts:** the server wins. A replayed request the server refuses (validation, frozen statement, the record
  changed since) moves to a **conflict list** on the device, showing what was refused and why, with *redo on the
  current data* and *discard*. Nothing is dropped silently.
- **Server-side work arrives through the feed:** Pluggy synchronizations, imports processed on the server, other
  devices' edits.
- Attachments sync both ways within the 1 GB quota.

### Project 4 — Free sync through the user's own drive

- Dropbox, OneDrive or a folder on the computer, as Mosaic's first release; each inside Fortuna's app folder.
- **End-to-end encrypted** on the device with a passphrase that never leaves the user's devices, and a recovery key
  (Mosaic's design is the reference: `mosaic-docs`, F-18 and its use cases).
- The drive cannot run logic, so the devices do the merging: each device writes encrypted, ordered change sets
  (the same operations as Project 3's outbox) to the drive and applies the others'. Conflicts go to the same
  conflict list as Project 3. This is where record merging (approach B, rejected for the server) is unavoidable;
  its rules for the ledger are this project's main design work.
- Moving between drive sync and a subscription (both ways) goes through the archive import of Project 2.

## 5. Constraints

- Fortuna's requirements live in fortuna-api `docs/requirements`; each project changes them first.
- One Moneta seller for all the owner's apps; Fortuna gets its own integration (key, webhook secret).
- Moneta's App API is reached only through `ArturRios.Billing.Moneta` (0.1.0 on nuget.org).
- The native core and fortuna-api answer the same operations with the same contracts; new operations
  (archive import, feed) are added to both where both need them.
- The machine that builds is limited (6 CPUs, 8 GB): Android and WASM builds go through `ci-check`.
- Pluggy's credentials are the owner's; on self-hosted instances they are the self-hoster's.

## 6. Left to the builder, and open points

- The web storage and the WASM build of the core (Project 1's spike).
- The feed's mechanism, the outbox's storage, and how ids assigned offline are accepted by the server.
- The exact gating responses and the app's messages.
- How existing hosted users are told about the change before release.
- Nothing is open for the owner. Decided later, separately: opening sign-up, and Google Play.
