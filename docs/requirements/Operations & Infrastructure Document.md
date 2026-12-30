# Operations & Infrastructure Document — Fortuna API

## 1. Introduction

### 1.1 Purpose

This document captures **cross-cutting platform concerns** for the **Fortuna API** that fall outside
the financial domain modeled in the [Vision Document](Vision%20Document.md),
[System Requirements Document](System%20Requirements%20Document.md), and
[Use Case Specification Document](Use%20Case%20Specification%20Document.md).

These are functional capabilities of the *platform* rather than of the domain, so they are documented
here to keep the domain documents focused while still tracking the work formally. The specific
technologies and versions this platform is built on are defined once in the
[Technology Stack Document](Technology%20Stack%20Document.md) and referenced from here rather than
duplicated.

Platform requirements carry their own identifier space, **`IR-xx`**, so they never collide with the
domain's `FR-<AREA>-xx`. The health check is the one platform capability with a user-facing surface,
so it carries `FR-HC-xx` requirements and **UC-75**, continuing the numbering of the Use Case
Specification Document rather than restarting.

### 1.2 Scope

- The **technical foundation** — solution layout, layering, package management, the data layer and
  its migrations, seeding, and the job runner every asynchronous operation depends on.
- The **extension points** — the ingestion source registry and the attachment storage abstraction.
- **Configuration** — how every setting reaches the process, and which of them are secrets.
- **Logging and monitoring** — what is recorded, and what is deliberately never recorded.
- **Health endpoints** — liveness and a detailed dependency check.
- **Environments** — the four this project runs in, and what differs between them.
- **Build and delivery** — the container image, the compose deployment, and continuous integration.

---

## 2. Technical Foundation

### 2.1 Overview

The solution is a **layered, DDD-style .NET Web API** using a CQRS split in the application layer,
structured exactly as the [Heimdall API](https://github.com/artur-rios/heimdall-api) is, with one
addition: a dedicated `Integration` project under `Infrastructure`. Fortuna's external surface —
an open-banking aggregator, an exchange rate service, statement parsers, export renderers and two
attachment stores — is substantial enough that folding it into the data project would bury the
persistence code. Everything else follows Heimdall's shape.

The in-process desktop surface is a separate Rust native core with its own SQLite persistence. This
is an explicit exception to the .NET layering above: it exists because the EF Core stack did not pass
the NativeAOT feasibility gate, and it shares transport contracts rather than runtime assemblies.

The foundational scaffolding establishes the project structure, the Entity Framework Core data layer
with its initial migration, startup seeding, the background job runner, the two extension points,
and the test harness that every use case is then built on.

### 2.2 Solution Architecture

```mermaid
graph TD
    subgraph Presentation
        WebApi[ArturRios.Fortuna.WebApi<br/>ASP.NET Core host, controllers, security]
        Desktop[Desktop client<br/>C ABI, no socket]
    end
    subgraph Application
        Command[ArturRios.Fortuna.Command<br/>write handlers and validators]
        Query[ArturRios.Fortuna.Query<br/>read handlers and read models]
        Shared[ArturRios.Fortuna.Shared<br/>currency conversion, ownership checks]
    end
    subgraph Domain
        DomainLayer[ArturRios.Fortuna.Domain<br/>entities, money, billing cycles, invariants]
    end
    subgraph Infrastructure
        Data[ArturRios.Fortuna.Data<br/>DbContext, entity maps, migrations, seeding]
        Integration[ArturRios.Fortuna.Integration<br/>Pluggy, PTAX, parsers, exporters, storage]
        Jobs[Job runner<br/>hosted service + queue]
        DB[(PostgreSQL)]
        Store[Filesystem / S3-compatible store]
    end
    subgraph Native
        NativeCore[fortuna_core<br/>Rust domain and services]
        NativeDb[(SQLite<br/>native_ tables)]
    end

    WebApi --> Command
    WebApi --> Query
    WebApi --> Jobs
    Command --> DomainLayer
    Query --> DomainLayer
    Command --> Shared
    Query --> Shared
    Command --> Data
    Query --> Data
    Jobs --> Command
    Jobs --> Integration
    Integration --> DomainLayer
    Integration --> Store
    Data --> DomainLayer
    Data --> DB
    Desktop --> NativeCore
    NativeCore --> NativeDb
```

The dependency that is deliberately absent: **`Integration` does not reference `Data`**. A parser or
an aggregator client produces domain-shaped results and hands them to a command handler, which is
what persists them. Keeping the arrow out is what stops a statement parser from growing the ability
to write a row.

### 2.3 Repository Layout

```
fortuna-api/
├── .github/workflows/            native-core.yml (the Windows build; Jenkins runs the other checks)
├── ci/                           the scripts of the Jenkins checks (test, docker, audit, native-*)
├── docker/                       local, development, homologation and production .env.example
├── docs/
│   ├── initial/                  Brainstorm, Project Overview, Technology Stack, Workflow, Business Rules
│   └── requirements/             this document and the six beside it
├── scripts/                      coverage.py, migrations.py, vulnerabilities.py, openapi.py
├── native/fortuna-core/          Rust core, SQLite persistence, generated C header
├── src/
│   ├── ArturRios.Fortuna.sln
│   ├── Domain/ArturRios.Fortuna.Domain/
│   ├── Application/
│   │   ├── ArturRios.Fortuna.Command/
│   │   ├── ArturRios.Fortuna.Query/
│   │   └── ArturRios.Fortuna.Shared/
│   ├── Infrastructure/
│   │   ├── ArturRios.Fortuna.Data/
│   │   └── ArturRios.Fortuna.Integration/
│   └── Presentation/ArturRios.Fortuna.WebApi/
├── tests/                        mirrors src/, plus Fixtures/
├── Directory.Packages.props
├── Dockerfile
├── docker-compose.yml
├── LICENSE
├── README.md
├── renovate.json                 dependency updates (extends yggdrasil's preset)
└── yggdrasil.yml                 the Jenkins checks: images, scripts, paths
```

### 2.4 Platform Requirements

| ID | Requirement |
| --- | --- |
| IR-01 | The solution shall be organized into `Domain`, `Application` (`Command` / `Query` / `Shared`), `Infrastructure` (`Data` / `Integration`), and `Presentation` (`WebApi`) layers, with `Integration` holding no reference to `Data` |
| IR-02 | Package versions shall be managed centrally in `Directory.Packages.props`, with transitive pinning enabled, so every project in the build resolves one version of each dependency |
| IR-03 | The data layer shall use Entity Framework Core code-first, with a design-time factory and an initial migration, the `Data` project acting as its own startup project |
| IR-04 | Database tables and columns shall use `snake_case`, singular naming, and EF sensitive-data logging and detailed errors shall be enabled only outside Production |
| IR-05 | The schema shall be `fortuna`, and the connection's `Search Path` shall be pinned to it so the migrations history table resolves to the same schema on every run |
| IR-06 | Monetary columns shall be `numeric(19,4)` and exchange rate columns `numeric(19,8)`; no monetary or rate column shall use a floating-point type |
| IR-07 | The ISO 4217 currency reference set shall be seeded on startup, and seeding shall be idempotent |
| IR-08 | The application shall resolve its entire configuration from environment variables prefixed `FORTUNA_`, and shall refuse to start when a required setting is absent |
| IR-09 | Environment files shall be copied to the build output and shall never be baked into the container image |
| IR-10 | The application shall run a background job runner as a hosted service, backed by a bounded in-process queue and a durable job table |
| IR-11 | The job runner shall re-queue every job left `Pending` or `Running` when the process starts, and re-running a job shall import no duplicate |
| IR-12 | Ingestion sources shall be registered through one contract in a source registry, so adding a source requires no change to any existing source or consumer |
| IR-13 | Attachment storage shall be reached through one abstraction with a filesystem implementation and an S3-compatible implementation, selected by configuration |
| IR-14 | The API shall serve a Swagger/OpenAPI document, and the committed document shall be verified against the code in continuous integration |
| IR-15 | A migration helper script shall be provided under `scripts/`, and shall never print a connection string containing a password |
| IR-16 | Test projects shall mirror the `src/` layer folders one-for-one, and the functional harness shall apply migrations to a real PostgreSQL container and assert the resulting schema |
| IR-17 | Continuous integration shall, on every pull request into and every commit to `develop` and `main`, restore, scan for vulnerable dependencies, build, run the unit suite, run the functional suite, enforce the coverage floor, and build the container image |
| IR-18 | A single `docker-compose.yml` shall bring the instance up on Docker Desktop for Windows and on a Linux VPS — in every environment of [section 6](#6-environments) — differing only in the environment file supplied |
| IR-19 | The container shall declare a health check against the liveness endpoint |
| IR-20 | The instance shall make no Heimdall call on the request path except fetching Heimdall's published key set, cached and refetched at most once a minute when a token names a key it does not know, so a token whose key is known is verified without Heimdall; a desktop installation shall run with no network at all |
| IR-21 | The in-process desktop core shall publish `fortuna_core.dll` for Windows x64, `libfortuna_core.so` for Linux x64, and the Android libraries for arm64-v8a and x86_64, together with its generated C header, and the WebAssembly build of the same core for the web |
| IR-22 | Native initialization shall take an explicit database path and configuration, create and migrate the native SQLite schema on demand, and native shutdown shall invalidate all process-local sessions |
| IR-23 | A native operation called before initialization shall return the distinct HTTP-compatible status `503` and a JSON failure envelope rather than crash |
| IR-24 | Every native function that returns JSON shall allocate it in the native library, document ownership in the header, and accept release through `fortuna_string_free` on success and failure alike |
| IR-25 | Native CI shall build and test the library on Windows and Linux, build it for Android arm64-v8a and x86_64 and for the web (`native-web`), reject generated-header drift, and publish every platform artifact on every pull request into and every commit to `develop` and `main` that changes the native core or the OpenAPI document it is generated from |
| IR-26 | The native core shall own a namespaced SQLite schema independent from EF migrations; monetary values in it shall use SQLite `TEXT` and arbitrary-precision JSON serialization |
| IR-27 | The hosted API shall expose Prometheus metrics only on a dedicated private listener, selected by the connection's local port and never by a request header, outside authentication and the OpenAPI document |
| IR-28 | In each environment, the email Heimdall sends Fortuna's people shall come from Fortuna: Fortuna's scope in Heimdall has the sender `Fortuna` at Fortuna's address on that environment's mail domain, an address that environment's Hermes lists for Heimdall's client ([6.1](#61-fortunas-scope-in-heimdall)) |
| IR-29 | Fortuna shall reach Moneta only through `ArturRios.Billing.Moneta`, registered with `AddMonetaBilling(read, "FORTUNA", …)` and the plan codes `sync` and `sync-open-finance`, as Fortuna's own integration on the owner's one Moneta seller, with its own API key and webhook secret ([6.2](#62-payments-through-moneta)) |
| IR-30 | Fortuna shall send its own email (FR-BL-17) through Hermes as Hermes' client `fortuna`, from the sender `Fortuna` at Fortuna's address on that environment's mail domain, keeping each email in a durable outbox that is retried until Hermes takes it |
| IR-31 | The change journal (FR-SY-01) shall be written by an EF Core `SaveChanges` interceptor that reads the tracked entries of the synced entity types, in whichever transaction that `SaveChanges` runs in; a bulk statement (`ExecuteUpdate`, `ExecuteDelete`) against a synced table shall write its journal rows explicitly inside a transaction, and an architecture test shall fail on one that does not |
| IR-32 | The removal of expired tombstones and replay receipts (FR-SY-22) shall run every day on every instance with local copies enabled, whether or not it takes payments — on its own schedule, or on the daily billing run's timer (UC-91) regardless of payments, as the plan decides; a missed day is caught up by the next run ([6.3](#63-local-copies)) |

---

## 3. Configuration

Every setting is read from the environment. Nothing is read from a file baked into the image, and no
setting has a production-safe default that hides its absence — a missing required value stops the
process at startup rather than surfacing as a failure later (IR-08).

| Concern | Keys | Notes |
| --- | --- | --- |
| Runtime | `ASPNETCORE_ENVIRONMENT` | `Development` in the local and development environments; `Production` in homologation and production. Governs Swagger, the developer exception page and EF diagnostics. |
| Database | `FORTUNA_DATA_CONNECTIONSTRING`, `FORTUNA_DATA_DATABASETYPE` | `PostgreSql` plus a server connection string for shared deployments; `SQLite` plus either `Data Source=/path/fortuna.db` or the file path alone for desktop offline mode. PostgreSQL credentials are **secret**. |
| Migrations | `FORTUNA_RUN_MIGRATIONS` | Whether the entrypoint applies pending migrations before starting. `false` when they are applied out of band. |
| Token validation | `FORTUNA_HEIMDALL_JWKS_URL`, `FORTUNA_AUTH_TOKEN_ISSUER`, `FORTUNA_AUTH_TOKEN_AUDIENCE` | Heimdall's tokens are ES256, verified with the public keys Heimdall publishes at the required `FORTUNA_HEIMDALL_JWKS_URL` (HTTP or HTTPS; inside yggdrasil `http://heimdall-api.<environment>:8080/.well-known/jwks.json`, over the internal network). The key set is fetched when a token under Heimdall's issuer names a key Fortuna does not know, at most once a minute; that request waits for the fetch (at most five seconds), and a failed fetch keeps the keys already known. Each key verifies its own algorithm only, and only these keys verify a Heimdall token: its former HS256 tokens are answered `401`. The issuer and audience are Heimdall's own `HEIMDALL_AUTH_TOKEN_ISSUER` and `HEIMDALL_AUTH_TOKEN_AUDIENCE` (`heimdall` and `heimdall` in every environment): Heimdall gives every scope's tokens the same audience, so Fortuna also admits a Heimdall token only for `FORTUNA_HEIMDALL_SCOPE_ID` (FR-ID-56), and logs a refused one with its scopes and Fortuna's. `FORTUNA_AUTH_TOKEN_SECRET` and `FORTUNA_AUTH_TOKEN_SECRET_PREVIOUS`, which held Heimdall's former HS256 secret, were removed in 4.0.0 and are no longer read; while either is still set, startup logs a warning naming it, never its value. Under yggdrasil the compose file no longer passes either variable to the container, so the warning never appears there: check the store with `ygg vars list <scope> --keys`. |
| Local tokens | `FORTUNA_LOCAL_TOKEN_SECRET`, `FORTUNA_LOCAL_TOKEN_ISSUER` | Fortuna's own HS256 key (required, at least 32 characters, never shared) and issuer (default `fortuna-local`, different from `FORTUNA_AUTH_TOKEN_ISSUER`) for local-account tokens. A token is a local-account token when it names this issuer. **Secret.** |
| Test secret hashing | `FORTUNA_INSECURE_TEST_SECRET_HASHING` | Unset: local-account secrets and recovery codes are derived at the production Argon2id cost (600 MB and 16 lanes for secrets). `true` selects the cheapest cost Argon2id accepts, for the test suite only (`tests/default.runsettings` sets it). Startup refuses it anywhere but Development (unset `ASPNETCORE_ENVIRONMENT` counts as Production), and no secret stored under it verifies once it is removed: **never set it in a deployment.** |
| Token lifetime | `FORTUNA_AUTH_TOKEN_EXPIRATION_IN_SECONDS` | Bounds the window in which a token revoked at Heimdall is still accepted here (NFR-14). |
| Heimdall exchange | `FORTUNA_HEIMDALL_BASE_URL`, `FORTUNA_HEIMDALL_SCOPE_ID` | Required base URL and non-empty public scope identifier used only by the explicit `api/auth` credential exchanges. The URL is HTTPS, or plain HTTP to a private address (inside yggdrasil `http://heimdall-api.<environment>:8080/`). |
| Heimdall caller key | `FORTUNA_HEIMDALL_CALLER_KEY` | Optional. One of Heimdall's `HEIMDALL_TRUSTED_CALLER_KEYS`, at least 32 visible ASCII characters with no spaces or commas (Heimdall splits its list on commas); startup rejects anything else. When set, each `api/auth` request names the end user's address so Heimdall rate-limits per user rather than per instance ([4.1](#41-client-ip-addresses)). Unset, no address is sent. **Secret.** |
| User profile defaults | `FORTUNA_DEFAULT_DISPLAY_CURRENCY`, `FORTUNA_LOCALE` | The optional ISO 4217 currency is assigned to newly provisioned profiles. When it is unset, the required specific locale (for example `pt-BR`) supplies an inferred currency that the client must ask the user to confirm. |
| Local authentication | `FORTUNA_LOCAL_AUTH_ENABLED`, `FORTUNA_LOCAL_AUTH_RECOVERY_CODE_COUNT` | Desktop mode. When disabled, the local account endpoints respond `404`. Ten recovery codes are generated by default. The portable host supports `InMemory`; a host must replace the availability service when it supplies an operating-system credential-store adapter. |
| Aggregator | `FORTUNA_PLUGGY_CLIENT_ID`, `FORTUNA_PLUGGY_CLIENT_SECRET`, `FORTUNA_PLUGGY_BASE_URL` | Unset, the Pluggy source is listed as unavailable rather than failing at call time. **Secret.** |
| Processing consent | `FORTUNA_CONSENT_EXTERNAL_PROCESSING_VERSION` | Current hosted `external-data-processing` disclosure version. Defaults to `1.0`; changing it makes older decisions non-current until explicitly granted again. |
| Exchange rates | `FORTUNA_RATES_SOURCE_BASE_URL`, `FORTUNA_RATES_SYNC_CRON`, `FORTUNA_RATES_CURRENCIES` | The PTAX service needs no key. |
| Attachment storage | `FORTUNA_STORAGE_PROVIDER`, `FORTUNA_STORAGE_PATH`, `FORTUNA_STORAGE_S3_ENDPOINT`, `FORTUNA_STORAGE_S3_BUCKET`, `FORTUNA_STORAGE_S3_ACCESS_KEY`, `FORTUNA_STORAGE_S3_SECRET_KEY` | `Filesystem` or `S3`. The S3 keys are **secret**. |
| Upload limits | `FORTUNA_UPLOAD_MAX_BYTES`, `FORTUNA_UPLOAD_ALLOWED_CONTENT_TYPES` | Enforced for attachments and for import files. |
| Export | `FORTUNA_EXPORT_SYNC_THRESHOLD_ROWS`, `FORTUNA_EXPORT_RETENTION_HOURS` | Above the threshold an export becomes a job; retention bounds how long a produced file is kept. |
| Health | `FORTUNA_HEALTH_JOB_MAX_PENDING_SECONDS` | Maximum age of the oldest pending job before the job runner is reported unhealthy; defaults to `300`. |
| Reporting bounds | `FORTUNA_REPORT_MAX_RANGE_DAYS`, `FORTUNA_REPORT_KEY_TTL_MINUTES`, `FORTUNA_PROJECTION_MAX_HORIZON_DAYS`, `FORTUNA_PAGE_SIZE_MAX` | The limits the endpoints validate against, including drill-down key lifetime. |
| Transaction tags | `FORTUNA_TRANSACTION_MAX_TAGS` | Maximum number of live tags attached to one transaction; defaults to `50`. |
| Reconciliation | `FORTUNA_RECONCILIATION_AMOUNT_TOLERANCE`, `FORTUNA_RECONCILIATION_DATE_TOLERANCE_DAYS` | Differences beyond these non-negative amount and day tolerances are accepted but flagged. Defaults to `0.01` and `1`. |
| Metrics | `FORTUNA_METRICS_PORT` | Local port whose listener serves `GET /metrics` (IR-27) and `GET /internal/health` (FR-HC-13). Defaults to `9464`; `0` disables the exporter. The container entrypoint opens this port next to `8080`; outside the container it must also be one Kestrel listens on (`ASPNETCORE_HTTP_PORTS`). |
| Reverse proxy | `FORTUNA_FORWARDED_KNOWN_NETWORKS`, `FORTUNA_FORWARDED_KNOWN_PROXIES` | Comma-separated CIDR networks and IP addresses whose `X-Forwarded-For` / `X-Forwarded-Proto` are believed, one hop deep; loopback is always trusted. Set the proxy's network in production, or every caller is the proxy — see [4.1](#41-client-ip-addresses). |
| Cloudflare | `FORTUNA_CLOUDFLARE_PROXIED` | `true` when Cloudflare is in front of the trusted proxy: the caller is the visitor Cloudflare reports, the `X-Forwarded-For` entry before its edge, rather than the edge address unrelated visitors share. Default `false` — see [4.1](#41-client-ip-addresses). |
| CORS | `FORTUNA_CORS_ALLOWED_ORIGINS` | Empty by default, which refuses every cross-origin request; a browser client does not reach the API until its origin is listed. |
| Payments | `FORTUNA_PAYMENTS_ENABLED` | `false` by default: no plans, no limits, no Moneta setting read (FR-BL-01). `true` only on Fortuna's own hosted instance ([6.2](#62-payments-through-moneta)). |
| Moneta | `FORTUNA_MONETA_BASE_URL`, `FORTUNA_MONETA_API_KEY`, `FORTUNA_MONETA_WEBHOOK_SECRET`, `FORTUNA_MONETA_PRICE_IDS`, `FORTUNA_MONETA_SUCCESS_URL`, `FORTUNA_MONETA_CANCEL_URL`, `FORTUNA_MONETA_RETURN_URL` | Read only with payments on, all required then. The price ids are `code:monthlyId:yearlyId` for the codes `sync` and `sync-open-finance`. The key and the webhook secret are **secret**. |
| Subscription ends | `FORTUNA_SUBSCRIPTION_RETENTION_DAYS`, `FORTUNA_SUBSCRIPTION_WARNING_DAYS` | Days an ended subscription's data is kept (default `30`, 1 to 365) and days before the deletion that the warning is sent (default `7`, less than the retention). |
| Hermes | `FORTUNA_HERMES_BASE_URL`, `FORTUNA_HERMES_API_KEY` | Read only with payments on, required then (IR-30). The key is **secret**. |
| Archive import | `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES` | The largest archive `POST /api/me/data-import` accepts; default 2 GiB, room for the plans' 1 GiB of attachments and the data. |
| Archive import | `FORTUNA_ARCHIVE_IMPORT_MAX_DATA_BYTES` | The most bytes an archive's manifest and data parts may inflate to; default 128 MiB. |
| Archive import | `FORTUNA_ARCHIVE_IMPORT_MAX_RECORDS` | The most records an archive's restored parts may count, checked from the manifest before any part is parsed; default 500 000. |
| Local copies | `FORTUNA_SYNC_ENABLED` | `false` by default: no sync routes (`404`), no change journal written. `true` only on Fortuna's hosted development, homologation and production instances; startup refuses it unless the database is PostgreSQL, Heimdall signs users in and `FORTUNA_LOCAL_AUTH_ENABLED` is off (FR-SY-19, IR-08). |
| Local copies | `FORTUNA_SYNC_TOMBSTONE_DAYS`, `FORTUNA_SYNC_RECEIPT_DAYS` | Days a purged record's tombstone is kept in the change journal (default `180`; a device whose cursor is older takes a fresh copy, FR-SY-09) and days a replay receipt is kept (default `90`, FR-SY-16). The daily clean-up removes what is older (IR-32). |
| Logging | `FORTUNA_LOG_DIRECTORY`, `FORTUNA_LOG_LEVEL` | The log directory is a mounted volume in a container. |

No secret value appears in this document, in the repository, or in a log line. The `docker/*.env.example`
files carry keys with empty or placeholder values only.

---

## 4. Logging & Monitoring

| Concern | Approach |
| --- | --- |
| Format | Structured JSON, through Serilog, wired with `Host.UseSerilog()`. |
| Destination | Console, plus a JSON file rolled daily under `FORTUNA_LOG_DIRECTORY/<yyyy>/<MM>/` (`fortuna-<yyyyMMdd>.json`), which is a named volume in a container. Fortuna deletes no log file itself: how long one is kept is the operator's rotation. |
| Correlation | Every request carries a correlation identifier — its W3C trace id, returned in the `traceparent` response header — propagated into any job it starts, so a job's log lines can be traced back to the request that queued it. |
| Request start | `ArturRios.Util.WebApi`'s `TraceActivityMiddleware` logs `Started request with TraceId {TraceId} from {ClientIp}` for every API request and tags the request's activity with `client.address` — see [4.1](#41-client-ip-addresses). |
| Levels | `Information` for request start and completion, job state transitions and startup decisions; `Warning` for a degraded external dependency; `Error` for an unhandled failure. |
| Job logging | Each job logs its acceptance, its start, its per-outcome counts and its completion — never the content of a row it processed. |
| **Never logged** | A monetary amount. An account, card or investment identifier or name. A token, a signing key, an aggregator secret, an access token, a recovery code or its hash. Attachment content. The contents of an imported file. A connection string with its password. |

The exclusion list is longer than most services need, and deliberately so: a log aggregator is a
second copy of whatever reaches it, held under weaker controls than the database. A support engineer
reading a log should be able to tell **that** an import processed 412 rows and rejected 3, and
**why** those 3 were rejected in the system's own words — without learning what anybody spent.

### 4.1 Client IP addresses

The client IP address is the one identifying value the logs carry on purpose. Every request that
reaches the API — anonymous, refused, rate-limited or served — is logged at `Information` with its
trace id and the caller's address, before request logging, rate limiting and authentication run, so
the source of a credential-stuffing run or of an account's misuse can be found afterwards. The same
address is tagged on the request's activity as `client.address`; no trace exporter is configured
today, so the tag leaves the process only if one is added. A Prometheus scrape on the private
listener is answered before the middleware and is not logged. The behavior is set explicitly in
`AddFortunaWebApi` (`TraceActivityOptions.LogClientIp` and `TagClientAddress`, both `true`), not
inherited from the library's defaults.

**An IP address is personal data under the GDPR and the LGPD.** It is written to the console and to
the monthly JSON log files under `FORTUNA_LOG_DIRECTORY`, and kept for as long as those files are —
whole-account erasure does not rewrite them, so the deployment's log rotation is what bounds it. It
is never written to the database, an audit entry or an export.

Which address it is depends on the reverse proxy configuration. Behind a proxy every connection
comes from the proxy, and the caller's own address travels in `X-Forwarded-For`. Forwarded headers
are applied first in the pipeline, and only from the networks and addresses in
`FORTUNA_FORWARDED_KNOWN_NETWORKS` / `FORTUNA_FORWARDED_KNOWN_PROXIES` (plus loopback):

| Proxy configuration | Address logged (and used by the per-client rate limiter) |
| --- | --- |
| The proxy is listed | The caller's — the rightmost `X-Forwarded-For` entry, the one hop the proxy vouches for; an earlier entry a caller forged is ignored |
| The proxy is not listed | The proxy's, which identifies nobody — and every caller shares one rate-limit partition |
| A connection from outside the listed ranges sends `X-Forwarded-For` | The connection's own address; the header is ignored |
| Cloudflare is in front of the listed proxy, with `FORTUNA_CLOUDFLARE_PROXIED=true` | The visitor's — the entry Cloudflare appended, before its edge's; entries further left, which the visitor sent, are dropped |
| Cloudflare is in front, without `FORTUNA_CLOUDFLARE_PROXIED` | The Cloudflare edge's, which unrelated visitors share: they share its rate-limit partition, and Heimdall counts them together with the caller key |

Never list a range a caller can originate from: anything trusted here can claim any address it likes.

**Heimdall's anonymous budget is shared by every user of the instance.** Fortuna's own limiter allows
ten requests per minute per source address. Heimdall partitions its `AuthAnonymous` limit by
connection IP, and for every Fortuna user that connection is fortuna-api's address, so all of an
instance's anonymous auth calls share one Heimdall budget of ten per minute: sign-in, Google,
recovery, reset, verify-email, two-factor and register.

Set `FORTUNA_HEIMDALL_CALLER_KEY` to one of Heimdall's `HEIMDALL_TRUSTED_CALLER_KEYS` to end the sharing.
With it, every request fortuna-api makes to Heimdall on behalf of a user carries the key in
`X-Heimdall-Caller-Key` and the user's address in `X-Heimdall-Client-Address` (IPv4 or IPv6; an
IPv4-mapped address is sent as IPv4), and Heimdall counts the request in that address's own partition
instead of fortuna-api's. Heimdall groups an IPv6 address by its /56 there, as it does for direct
connections. The address is the one Fortuna itself logs and rate-limits by, so list the reverse proxy in
`FORTUNA_FORWARDED_KNOWN_PROXIES` or `FORTUNA_FORWARDED_KNOWN_NETWORKS` (above); otherwise it is the
proxy's address. The key is a secret of at least 32 visible ASCII characters with no spaces or commas,
and startup rejects any other, naming the variable and never its value. A request with no client
address, such as one made outside a user's request, is sent without either header and is counted by
connection like today.

**A wrong key fails silently.** Heimdall does not reject a key it does not hold, or an address it cannot
parse: it counts the request under the connection address, fortuna-api's, exactly as if no header had
been sent. Nothing in Fortuna's responses shows it. A key Heimdall does not list (a typo, a key removed
from `HEIMDALL_TRUSTED_CALLER_KEYS` by a rotation, or the key of another environment's Heimdall) brings
back the shared bucket below. Rotate the way Heimdall's operations guide describes: list the new key
beside the old one in Heimdall first, then change Fortuna's.

Without the variable nothing is sent and the shared bucket remains: once its ten requests a minute are
spent, Heimdall answers `429`. Fortuna's own limiter groups IPv6 clients by /64, so one subscriber cannot
dodge it by rotating addresses within their prefix.

**Heimdall's refusals reach the client as Heimdall gave them.** A Heimdall `429` is answered `429` with
Heimdall's message and, when Heimdall sent one in seconds, the same `Retry-After` header. That covers
its anonymous-auth limiter ("Too many requests.") and its per-person mail budgets on
`resend-verification` and the email method of `2fa/enable` ("An email of this kind was sent to you
recently. Try again in a few minutes.", "You have reached the limit for account emails. Try again
later."). A Heimdall `409`, such as two-factor authentication that is already active, is answered `409`
with Heimdall's message. When Heimdall's answer carries no message, for example a `429` from a proxy in
front of it, Fortuna answers with its own: "Too many attempts. Wait a minute and try again." or "The
identity request conflicts with the account's current state.". A `Retry-After` given as a date, or as
anything other than a whole number of seconds, is not passed on. Every other Heimdall refusal is still
mapped to Fortuna's own message, without Heimdall's text. `POST /api/auth/2fa/challenge/resend` answers a
`409` like a success, as it does every other outcome but unavailability and the rate limit (UC-77 AF-08).

---

## 5. Health & Monitoring Endpoints

### 5.1 Endpoints

| Endpoint | Purpose | Authorization |
| --- | --- | --- |
| `GET /healthcheck` | Liveness — identifies `Fortuna API` and its published contract version without touching dependencies | **Public** |
| `GET /healthcheck/detailed` | Per-dependency status and an aggregate | **Instance Administrator only** |
| `GET /metrics` | Prometheus scrape of OpenTelemetry metrics — see [5.5](#55-metrics) | **Private listener only** — never served on the public port |
| `GET /internal/health` | The per-dependency report for yggdrasil's status API — see [5.3](#53-response-contract) | **Private listener only** — no credential, never served on the public port |

### 5.2 Functional Requirements

| ID | Requirement | Priority |
| --- | --- | --- |
| FR-HC-01 | The system shall expose a **public** liveness endpoint confirming the process is running, requiring no authentication | High |
| FR-HC-02 | The system shall expose a **detailed** health endpoint accessible only to an instance administrator | High |
| FR-HC-03 | The detailed check shall verify the database connection | High |
| FR-HC-04 | The detailed check shall verify the configured attachment storage backing | High |
| FR-HC-05 | The detailed check shall verify the job runner is processing, reporting the queue depth and the age of the oldest pending job | High |
| FR-HC-06 | The detailed check shall report each verified dependency individually | High |
| FR-HC-07 | The detailed check shall report an aggregate status of `Healthy` when every verified dependency is up, and `Unhealthy` when any is down | High |
| FR-HC-08 | The detailed check shall report a configured-but-unreachable external service — the aggregator, the rate source — as `Degraded` rather than `Unhealthy`, since neither is required to serve a user's own data | Medium |
| FR-HC-09 | The health check design shall be extensible: a new verification appends an entry to the response and participates in the same aggregation, with no change to the contract | Medium |
| FR-HC-10 | The detailed endpoint shall map the aggregate to an HTTP status — `200 OK` for `Healthy` and `Degraded`, `503 Service Unavailable` for `Unhealthy` | Medium |
| FR-HC-11 | The health response shall contain no configuration value, no connection string and no credential | High |
| FR-HC-12 | Public liveness shall return exactly service identifier `Fortuna API` and `contractVersion` equal to the OpenAPI `info.version`; it shall expose no build version or operational detail | High |
| FR-HC-13 | The system shall serve the per-dependency report at `GET /internal/health` on the metrics listener only, selected by the connection's local port, with no credential and with no other method answered. Calling it shall change nothing: its `AttachmentStorage` entry only checks that the store can be reached, where the detailed endpoint proves it by writing | High |
| FR-HC-14 | The internal report shall answer within about four seconds whatever its dependencies do: its checks run side by side, each in its own dependency-injection scope and bounded at three seconds, and a check past its bound reads `Unhealthy` with reason `timeout` | High |
| FR-HC-15 | The internal report shall be reused for five seconds from when its checks finished, and callers who arrive during a run shall share it; the run shall belong to no request | Medium |
| FR-HC-16 | A health entry's optional `reason` shall be one word or phrase of a fixed vocabulary, or `HTTP <code>`, and never exception text | High |
| FR-HC-17 | The detailed and internal checks shall verify Heimdall at `FORTUNA_HEIMDALL_JWKS_URL`, through the client real key fetches use and with no credential. Only a 2xx passes, within three seconds. Heimdall is optional, and installations using local authentication report it as not configured without calling it | Medium |

### 5.3 Response Contract

Public liveness is deliberately small and stable:

```json
{
  "contractVersion": "v1",
  "service": "Fortuna API"
}
```

Its `200 OK` meaning remains “the process is answering,” so callers that ignore the additive body
are unaffected. It never probes the database, storage, job runner or external services. The version
is the published API contract version, not a build or assembly identifier.

The administrator-only detailed response is:

```json
{
  "status": "Healthy",
  "services": [
    { "name": "Database", "status": "Healthy" },
    { "name": "AttachmentStorage", "status": "Healthy" },
    { "name": "JobRunner", "status": "Healthy", "queueDepth": 0, "oldestPendingSeconds": 0 },
    { "name": "Aggregator", "status": "Degraded" },
    { "name": "ExchangeRateSource", "status": "Healthy" }
  ]
}
```

The aggregate is `Healthy` only when every entry is healthy; `Degraded` when the only non-healthy
entries are optional external services (FR-HC-08); `Unhealthy` when a required dependency — the
database, the storage backing, the job runner — is down.

Both reports also list `Heimdall`, an optional entry (FR-HC-17). An entry that failed may carry a
`reason`, omitted when there is none (FR-HC-16):

```json
{ "name": "Heimdall", "status": "Unhealthy", "reason": "HTTP 503" }
```

`reason` is one of `timeout`, `connection refused`, `connection failed`, `connection reset`,
`connection closed`, `name not resolved`, `host unreachable`, `tls error`, `invalid response`,
`request failed` or `HTTP <code>`. A failing `Heimdall` entry reads `Unhealthy`, and being optional it
makes the aggregate `Degraded`, not `Unhealthy`.

`GET /internal/health` answers the same bare shape and the same status codes on the metrics port
(FR-HC-13). The admin route still runs its checks one after another under the administrator's
request. The internal route cannot, because yggdrasil's status API gives a report five seconds and
counts anything slower as the API not answering, so it runs them side by side, each bounded at three
seconds (FR-HC-14), and caches the result (FR-HC-15). A failed check is logged once per change of
status, with its reason and no stack trace.

### 5.4 Use Case — UC-75: Check API Health

| Field | Value |
| --- | --- |
| **ID** | UC-75 |
| **Name** | Check API Health |
| **Actors** | Monitoring system or anonymous caller (liveness), Instance Administrator (detailed) |
| **Description** | Observe whether the API is running, and whether its dependencies are healthy |
| **Preconditions** | For the detailed check, the caller is authenticated as an instance administrator. The liveness check has no preconditions |
| **Postconditions** | Health information is returned; no state is modified |
| **Requirements** | FR-HC-01 … FR-HC-17 |

**Main Flow (liveness)**

1. A monitor, load balancer or anonymous caller requests the liveness endpoint.
2. The system returns `200 OK` with service `Fortuna API` and the published OpenAPI
   `contractVersion`, without touching any dependency.

**Main Flow (detailed)**

```mermaid
sequenceDiagram
    actor Admin as Instance Administrator
    participant API as Fortuna API
    participant DB as PostgreSQL
    participant ST as Attachment store
    participant JR as Job runner
    participant EXT as Aggregator / rate source

    Admin->>API: GET /healthcheck/detailed
    API->>API: Authorize — administrator only
    API->>DB: Verify connection
    API->>ST: Verify the configured backing
    API->>JR: Read queue depth and oldest pending age
    API->>EXT: Verify each configured external service
    API->>API: Aggregate — required down ⇒ Unhealthy,<br/>only optional down ⇒ Degraded
    API-->>Admin: 200 / 503 { status, services[] }
```

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The detailed check is requested by a caller who is not an instance administrator | `403 Forbidden` |
| AF-02 | The detailed check is requested with no or an invalid token | `401 Unauthorized` |
| AF-03 | The database is unreachable | `503` with the aggregate `Unhealthy` and the database marked down |
| AF-04 | Only the aggregator or the rate source is unreachable | `200` with the aggregate `Degraded`; a user's own data is still served |
| AF-05 | An external service is not configured in this deployment | It is reported as not configured, and does not affect the aggregate |
| AF-06 | The job queue's oldest pending job exceeds the configured age threshold | The job runner is reported `Unhealthy`, since jobs are accepted but not progressing |
| AF-07 | A liveness caller ignores the response body | It remains compatible: `200 OK` still means the process is up |
| AF-08 | Dependencies are starting or not ready | Liveness still returns its two published identifiers; dependency readiness remains detailed-only |

### 5.5 Metrics

The hosted API publishes OpenTelemetry metrics in the Prometheus text format, under the resource
service name `fortuna-api`: ASP.NET Core request and outbound `HttpClient` instrumentation plus the
built-in `System.Runtime`, `Microsoft.AspNetCore.Server.Kestrel`, `Microsoft.EntityFrameworkCore` and
`Npgsql` meters. The native desktop core is a separate Rust library and exposes no metrics.

The container listens on two ports: `8080` and `FORTUNA_METRICS_PORT` (`9464` by default). The
entrypoint derives `ASPNETCORE_HTTP_PORTS` from that setting (`8080;9464`, or just `8080` when the
exporter is disabled) and refuses to start when it equals the API port; an explicit
`ASPNETCORE_HTTP_PORTS` still takes precedence. The reverse proxy routes only `8080`; Prometheus
scrapes `http://<container>:9464/metrics` over the private Docker network, and the compose file never
publishes `9464` on the host. A request is served as a scrape only when its path is `/metrics` **and**
the connection's local port equals `FORTUNA_METRICS_PORT` (IR-27). The `Host` header plays no part:
the proxy forwards the caller's, so a client could forge any value. The private port serves the
scrape and `GET /internal/health` (FR-HC-13), selected the same way, and nothing else: every other
path or method that arrives on it is answered `404` before it reaches the API.

The exporter runs before the request-start entry, request logging, rate limiting, authentication
and authorization, so a scrape needs no token and is not logged; it is middleware rather than a controller, so it is absent
from the OpenAPI document. On `8080`, `/metrics` falls through to the normal pipeline like any
unknown path (`401` anonymous, `404` authenticated) and is never served. Setting
`FORTUNA_METRICS_PORT=0` removes the exporter and its instrumentation entirely.

```yaml
scrape_configs:
  - job_name: fortuna-api
    static_configs:
      - targets: ["fortuna-api:9464"]
```

---

## 6. Environments

One topology, four deployments. What differs is configuration, not shape — which is why there is one
compose file and one environment file per environment (`docker/<environment>.env.example`) rather
than four compose files. Local runs on the developer's machine; the other three share one Linux VPS,
deployed by [yggdrasil](https://github.com/artur-rios/yggdrasil), each as its own Compose project
(`fortuna-api-<environment>`) with its own volumes, database and secrets. `example.com` stands for the
real domain.

| Environment | Where | Deployed by | Public host | Database | Differences |
| --- | --- | --- | --- | --- | --- |
| **Local** | The developer's Windows machine, Docker Desktop | By hand (`docker compose --env-file docker/local.env up -d --build`), or yggdrasil's `scripts/deploy.sh local fortuna-api …` | `http://localhost:8083` | `fortuna_local`, on the PostgreSQL installed on Windows | Runs as `Development`: Swagger served, developer exception page on, EF logs parameter values. Reaches the host's PostgreSQL through `host.docker.internal`, which Docker Desktop defines. Attachment storage is the filesystem. Signs in with the local account (`FORTUNA_LOCAL_AUTH_ENABLED`), since the local Heimdall is plain HTTP; external services unconfigured, so their sources list as unavailable. |
| **Development** | The VPS, on demand (started only when used) | Jenkins, on every push to `develop`; a stopped development stays stopped, and `scripts/ygg.sh env start development` on the VPS turns it on | `fortuna-api-dev.example.com` | `fortuna_development`, on the VPS's PostgreSQL | Also runs as `Development`. `host.docker.internal` is **not** defined by the plain Docker engine, so the compose file maps it to the bridge gateway — which is what lets one `DB_HOST` value work on both machines. Validates tokens from development's Heimdall (`heimdall-api-dev.example.com`). |
| **Homologation** | The VPS, on demand | Jenkins, on every push of a `release/x.y.z` branch | `fortuna-api-hml.example.com` | `fortuna_homologation` | Configured like production, with its own secrets, bucket and Heimdall (`heimdall-api-hml.example.com`). Runs as `Production`, because any other ASP.NET environment serves the OpenAPI UI and detailed errors. |
| **Production** | The VPS, always on | Jenkins, on a green `release/x.y.z → main` pull request, once the owner clicks **Deploy**; it then merges and tags | `fortuna-api.example.com` | `fortuna` | Runs as `Production`: Swagger off, developer page off, EF diagnostics off. Attachment storage is the S3-compatible store. Every secret supplied by the environment file, none defaulted. |

On the VPS, Traefik routes each environment's public host to its container over the shared `edge`
network, and also serves the API under its web UI's host at `/api/` (`fortuna-dev.example.com/api/`,
`fortuna-hml.example.com/api/`, `fortuna.example.com/api/`), so the browser client reaches it on its
own origin. No host port is published there, and the Docker networks (`172.16.0.0/12`) are the
trusted proxies ([4.1](#41-client-ip-addresses)). `FORTUNA_HEIMDALL_BASE_URL` is HTTPS, or plain HTTP to a
private address, so each environment reaches its Heimdall over the `edge` network
(`http://heimdall-api.<environment>:8080/`), as `FORTUNA_HEIMDALL_JWKS_URL` reads that Heimdall's public
signing keys (`http://heimdall-api.<environment>:8080/.well-known/jwks.json`). Plain HTTP connects only to a
private address (10/8, 172.16/12, 192.168/16, loopback, `fc00::/7`), checked each time a connection is opened
rather than once at startup; each private address the host resolves to is tried in turn, for at most three
seconds, and startup refuses a plain-HTTP URL that names a public IP address. Over either transport the client
follows no redirect, which would carry the caller key to the host it names: a redirect is a failed exchange,
answered as Heimdall being unavailable. Startup logs the transport in use and whether the caller key is
configured, never the key.

PostgreSQL is **not** a service in the compose file. Each machine already runs an instance shared
between services and environments, each service and environment owning its own database — which is
why `Search Path` is pinned (IR-05).

A **local-mode installation** (Windows, Linux or Android) is another shape rather than another
environment. Its package carries the native core with the client: `fortuna_core.dll` (Windows) or
`libfortuna_core.so` (Linux) beside the executable, and `libfortuna_core.so` in the Android app's
`jniLibs` for `arm64-v8a` and `x86_64`, all built against the generated `fortuna_core.h` contract.
The client calls initialization with a writable SQLite path, calls operations from a worker isolate,
frees every returned string and shuts the core down before exit. No helper process, bound port, Heimdall connection, aggregator or rate source is
required (IR-20 … IR-26).

The managed HTTP host remains an alternative local deployment: it selects `SQLite` through
`FORTUNA_DATA_DATABASETYPE`, points `FORTUNA_DATA_CONNECTIONSTRING` at a writable database file and
applies the EF SQLite migration set. The native and managed SQLite schemas are separate persistence
implementations and are not interchangeable files.

### 6.1 Fortuna's scope in Heimdall

Fortuna is one scope in each environment's Heimdall, created there once; its public identifier is
`FORTUNA_HEIMDALL_SCOPE_ID` ([3](#3-configuration)). People never see Heimdall: they sign up, sign in and
reset their password on Fortuna's own pages, and the email Heimdall sends them comes from Fortuna (IR-28).
That is every email Heimdall sends a User of the scope or an address invited to it: the sign-up
confirmation, the registration-attempt notice, email verification, password reset, second-factor codes,
the email-change notice, the restriction-lift notice and registration invitations, including those the
owner sends from Heimdall's UI. Email to Scope Admins and System Admins still comes from Heimdall.

| Setting | Value |
| --- | --- |
| Link bases (`EmailVerificationUrl`, `PasswordResetUrl`, `RegistrationInvitationUrl`) | Pages of fortuna-ui, listed under *Emailed links* in [its Operations & Infrastructure Document](https://git.techcraftsmen.net/artur-rios/fortuna-ui/src/branch/develop/docs/requirements/Operations%20%26%20Infrastructure%20Document.md). The invitation link is `/sign-up`: fortuna-ui has no `/invitation` page |
| Sender (`senderName`, `senderAddress`) | `Fortuna` at Fortuna's address on the domain the environment's Hermes sends from (its `MAILGUN_DOMAIN`), which is not the web domain: `fortuna@mail.techcraftsmen.dev` in production. Homologation's Mailgun sandbox sends only from its own domain, so there the address is `fortuna@` that sandbox domain |

Set the sender in each environment, homologation first, in this order:

1. **List the address for Heimdall's client in that environment's Hermes** (Hermes 1.2.0 or later):
   `HERMES_CLIENTS__<n>__SENDERS__<i>=Fortuna <fortuna@mail.techcraftsmen.dev>` in production, where `<n>`
   is Heimdall's place in Hermes' `HERMES_CLIENTS` list and `<i>` the next free place in that client's
   `SENDERS`. Then redeploy hermes-api, which reads its clients once, at startup.
2. **As a Heimdall System Admin, set the scope's sender** to the name `Fortuna` and that address, in the
   scope's email settings in Heimdall's UI (heimdall-api 8.5.0 and heimdall-ui 4.7.0 or later). Only a System
   Admin may change it, and Heimdall refuses an address Hermes does not list for its client.

An environment whose Hermes has no Mailgun credentials logs its email instead of sending it, but Heimdall
still checks the address against that Hermes, so the order is the same there. If the address is later
removed from Hermes, Heimdall sends the email from its own sender instead, with a warning naming the scope,
so the person still gets it: list the address again, or clear the scope's sender.

### 6.2 Payments through Moneta

Payments are off unless `FORTUNA_PAYMENTS_ENABLED` is `true` (FR-BL-01), which is only for Fortuna's own
hosted instance in homologation and production; a self-hosted instance leaves it unset (BR-55). With it on,
a missing or malformed `FORTUNA_MONETA_*` or `FORTUNA_HERMES_*` setting stops the process at startup, naming
the setting (IR-08).

One Moneta seller bills Heimdall, Mosaic and Fortuna, on the owner's Stripe account (IR-29). What the owner
sets up, in each environment, homologation first:

1. **In Moneta's seller area, connect the seller's Stripe account**, in test mode in homologation and live in
   production, if Heimdall's or Mosaic's set-up has not already.
2. **In Moneta's Catalogue, create two products**, *Fortuna Sync* and *Fortuna Sync + Open Finance*, each
   with a monthly and a yearly price carrying a BRL and a USD amount: R$ 19,90 / $4 and R$ 199,00 / $40 for
   Sync, R$ 49,90 / $10 and R$ 499,00 / $100 for Sync + Open Finance (§4.13.1 of the System Requirements).
   Read their price ids with `curl -H "Authorization: Bearer <key>" <base>/api/v1/products`, once step 3
   has given the key.
3. **Create an integration named "Fortuna"**: copy its `mk_` API key; set its webhook endpoint to
   `https://<api host>/api/billing/moneta/webhook` (`https://fortuna-api.techcraftsmen.net/...` in
   production) and copy its `whsec_` secret.
4. **Make Fortuna a Hermes client** in that environment's Hermes: `HERMES_CLIENTS__<n>__ID=fortuna`, the
   SHA-256 hash of a new key as `HERMES_CLIENTS__<n>__KEYHASHES__0`, `HERMES_CLIENTS__<n>__SENDER=Fortuna
   <fortuna@mail.techcraftsmen.dev>` in production (homologation's sandbox domain there),
   `HERMES_CLIENTS__<n>__RECIPIENTPOLICY=any`, and both limits, which Hermes requires of every client:
   `HERMES_CLIENTS__<n>__LIMITPERMINUTE=30` and `HERMES_CLIENTS__<n>__LIMITPERDAY=1000`. Take the first free
   `<n>`. Then redeploy hermes-api. Hermes refuses to start when a client's setting is missing, and rolling the
   deploy back does not help, since it keeps the same settings: fix or remove the client's settings and redeploy.
5. **Set Fortuna's variables** with `ygg vars set fortuna-api@<env> KEY=value` (`KEY=-` asks for a secret,
   typed hidden): `FORTUNA_PAYMENTS_ENABLED=true`, `FORTUNA_MONETA_BASE_URL`, `FORTUNA_MONETA_API_KEY`,
   `FORTUNA_MONETA_WEBHOOK_SECRET`, `FORTUNA_MONETA_PRICE_IDS=sync:<monthly id>:<yearly id>,sync-open-finance:<monthly id>:<yearly id>`,
   `FORTUNA_MONETA_SUCCESS_URL`, `FORTUNA_MONETA_CANCEL_URL` and `FORTUNA_MONETA_RETURN_URL` (fortuna-ui's
   pages, listed under *Billing return pages* in its Operations & Infrastructure Document),
   `FORTUNA_HERMES_BASE_URL` and `FORTUNA_HERMES_API_KEY` (the key of step 4). Then redeploy fortuna-api.
   `FORTUNA_MONETA_BASE_URL` is moneta-api's public address (`https://moneta-api.techcraftsmen.net`, with
   `-hml` in homologation): the billing library accepts only `https`, or `http` on localhost. Hermes has no
   public address, so `FORTUNA_HERMES_BASE_URL` is its internal one, `http://hermes-api.<environment>:8080`.
6. **Grant the users already on the instance** Sync + Open Finance with no end (UC-90, BR-54), from the
   administration screen of fortuna-ui, before anyone is told that billing has arrived.

Moneta's events for the seller's other apps reach Fortuna's webhook too when they name no Fortuna profile;
Fortuna answers them and records nothing (FR-BL-06).

### 6.3 Local copies

An instance offers local copies of its users' data only with `FORTUNA_SYNC_ENABLED` set to `true`
(FR-SY-19), which startup accepts only on PostgreSQL, with Heimdall signing users in and local accounts
off. `GET /api/server` reports it. While it is off the sync routes answer `404` and no change journal is
written; turning it on later needs nothing more, because a device starts its copy from the archive anyway.
The local environment, which signs in with the local account, and a self-hosted instance leave it off and
stay server only (BR-62).

**Before the release of local copies, the owner sets `FORTUNA_SYNC_ENABLED=true`** on the hosted
development, homologation and production instances (`ygg vars set fortuna-api@<env>
FORTUNA_SYNC_ENABLED=true`, then redeploy fortuna-api). The defaults of `FORTUNA_SYNC_TOMBSTONE_DAYS` (180)
and `FORTUNA_SYNC_RECEIPT_DAYS` (90) hold unless set. The clean-up that removes expired tombstones and
receipts runs every day on an instance with local copies enabled, even when payments are off (IR-32).

---

## 7. Build & Delivery

**The image.** A multi-stage `Dockerfile` restores from an explicit list of project files —
`Directory.Packages.props` included — builds in Release, and publishes. It carries no environment
file and no secret. The entrypoint applies pending migrations when `FORTUNA_RUN_MIGRATIONS` is set,
then starts the API.

**Deployment.** Locally, one command:

```bash
docker compose --env-file docker/local.env up -d --build
```

The development, homologation and production instances on the VPS are deployed by
[yggdrasil](https://github.com/artur-rios/yggdrasil)'s Jenkins pipeline (this repository's `yggdrasil.yml` names its checks), which runs
this same `docker-compose.yml`, with `/etc/yggdrasil/<environment>/fortuna-api.env` as the
environment file, when `develop` is pushed (development), when a `release/x.y.z` branch is pushed
(homologation) and when its pull request into `main` passes every check and the owner clicks
**Deploy** (production); the release process is described in
[CONTRIBUTING.md](../../CONTRIBUTING.md#releasing).

**Continuous integration** (IR-17). Jenkins (yggdrasil's pipeline) runs the checks of `yggdrasil.yml`
on every pull request into `develop` and `main` and on every commit to either branch; each check is a
script under `ci/` that also runs on a developer machine. Every check is required on `develop` and
`main`. `test` and `audit` run with no path filters — a filter would let a change to an unlisted path
merge without evidence that anything still passes. Two kinds are path-filtered, and Jenkins reports a
skipped one as passed: the four native checks (`native-msrv`, `native-build`, `native-android` and
`native-web`), which run only when the native core or the OpenAPI document it is generated from
changes, and `docker`, which runs only when what the image build reads besides the sources changes (the
Dockerfile, its context, the project and package files): `test` compiles every source change in the
same Release configuration, and the deploy to development builds the image.

| Check | `ci/` script | Stages |
| --- | --- | --- |
| `test` | `test.sh` | Test the helper scripts → check for a blank line above every `return`, `break` and `yield` → restore → scan for vulnerable dependencies → check formatting (`dotnet format --verify-no-changes`) → build once in Release → regenerate the OpenAPI document from the code and fail if the committed one differs (IR-14) → fail if any test carries neither category (`Unit`, `Functional`) → run every test once, each test project in a process of its own and side by side, the Web API tests in three processes (the functional tests on a Testcontainers PostgreSQL) → merge the coverage reports and fail below the floor (the report is kept with the build) |
| `docker` | `docker.sh` | Build the container image |
| `native-msrv` | `native-msrv.sh` | Test the native core on the declared minimum Rust version (IR-21 … IR-25) |
| `native-build` | `native-build.sh` | Format-check, lint and test the Rust boundary on Linux → test it again in single-connection mode, as the web core runs → build the release dynamic library → reject generated-header drift → compile the C and C++ header consumers (IR-21 … IR-25) |
| `native-android` | `native-android.sh` | Build the core for Android (arm64-v8a and x86_64) with the pinned NDK r27c → check that each library exports `fortuna_capabilities` and that its `LOAD` segments are aligned to 16 KB (the libraries are kept with the build) (IR-25) |
| `native-web` | `native-web.sh` | Run the worker's protocol tests → build the core for `wasm32-unknown-unknown` with its JavaScript glue and run it in a Web Worker with OPFS in Chromium, Firefox and WebKit, in the Playwright image → build it again as it is shipped and check the `.wasm`, after `wasm-opt -Oz`, against its 2.5 MB gzip budget (NFR-29) |
| `audit` | `audit.sh` | Check the native core's Cargo dependencies against the RustSec advisory database — on every pull request, so a newly published advisory fails it without any change here |

The branching model, described in [CONTRIBUTING.md](../../CONTRIBUTING.md#branching-model), is enforced
by Jenkins' `branch-policy` check on pull requests into `develop` and `main`. The native core's Windows
build stays a GitHub Actions workflow (`native-core.yml`) on the mirror: it runs when the native core, the
OpenAPI document or the workflow itself changes, is waited for when it runs, and is never required.

The tests run once, unit and functional together, each test project in a process of its own and all of
them side by side. The Web API tests run as three processes, each with its own PostgreSQL container,
because they configure the API through process-wide environment variables. The vulnerability
scan runs straight after restore, because it needs the resolved graph and nothing else — and because
a dependency does not have to change to become vulnerable.

The coverage threshold lives in `scripts/coverage.py` rather than in the check's script, so that a local run
and a continuous integration run answer the same question, and so that raising it is one edit.

---

## 8. Traceability

| Platform capability | Requirements | Use case |
| --- | --- | --- |
| Solution structure, layering and package management | IR-01, IR-02 | — |
| Data layer, migrations, schema and monetary precision | IR-03, IR-04, IR-05, IR-06 | — |
| Reference data seeding | IR-07 | — |
| Configuration | IR-08, IR-09 | — |
| Background job execution | IR-10, IR-11 | — |
| Extension points — ingestion sources and attachment storage | IR-12, IR-13 | — |
| API documentation | IR-14 | — |
| Operational scripts | IR-15 | — |
| Test harness | IR-16 | — |
| Continuous integration | IR-17 | — |
| Containerization and deployment | IR-18, IR-19 | — |
| Offline and network-independent operation | IR-20 | — |
| In-process desktop native core and C ABI | IR-21 … IR-26 | — |
| Health and monitoring | FR-HC-01 … FR-HC-17 | UC-75 |
| Metrics | IR-27 | — |
| Email sent as Fortuna | IR-28, IR-30 | UC-91 |
| Payments through Moneta | IR-29 | UC-83 … UC-91 |
| Local copies synced with the server | IR-31, IR-32 | UC-93 … UC-99 |
