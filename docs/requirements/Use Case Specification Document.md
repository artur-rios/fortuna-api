# Use Case Specification Document — Fortuna API

## 1. Introduction

### 1.1 Purpose

This document specifies the use cases for the **Fortuna API**. Each use case describes actor
interactions, preconditions, postconditions, a main flow, and its alternative and exception flows.

Every `{id}` in these flows is the entity's **public identifier** — the GUID described in
[System Requirements Document §4.0](System%20Requirements%20Document.md). Internal keys never appear
in a path, a body or a flow.

Alternative flows are numbered `AF-01` upward **within** each use case, restarting for each.

These conventions hold across every use case and are therefore not repeated in each one:

- **Authentication.** Every use case except UC-03, UC-04, UC-05, UC-76's explicitly anonymous
  exchanges, UC-81's and UC-82's registration, and UC-77's recovery, reset and verification
  exchanges requires a valid token (`FR-ID-01`, `FR-ID-03`). A request without one is refused with
  `401 Unauthorized`.
- **Isolation.** Every use case operates on the acting user's own records (`FR-ID-07`). A request
  naming a record owned by somebody else is refused with `404 Not Found` — the same response as for
  a record that does not exist (`FR-ID-08`), so that no response reveals what another user holds.
- **Audit.** Every domain write produces exactly one audit entry, whether it succeeded or was refused
  (`FR-RL-06`). Credential exchanges modify no Fortuna state and are not audit entries.
- **Plans.** On a hosted instance that takes payments, every use case that reads or writes an owner's
  financial data also needs their subscription to admit the server; otherwise it is refused with
  `402 Payment Required`, code `subscription-required` (`FR-BL-11`). UC-54 … UC-58's Open Finance
  operations further need a plan with Open Finance (`FR-BL-12`, `FR-BL-13`), and UC-64's attachments
  stop at the plan's allowance (`FR-BL-14`). Without payments, and in the native core, nothing is gated.
- **Transport.** “HTTP + native” below means the same use-case request body, status family and
  camel-case output contract are available either through the ASP.NET route or its generated C ABI
  function. The C request wraps bearer, route and query metadata around that unchanged body.
  “HTTP only (native `501`)” means the native core exports the route but does not implement it:
  the C function answers `501` with the reason and does no work, and `fortuna_capabilities` lists
  it under `notImplemented`, so the client shows it as not available offline.

### 1.2 Actors

| Actor | Description |
| --- | --- |
| **Account Owner** | The human who owns a set of financial records, authenticated by a Heimdall-issued token. The primary actor of nearly every use case. |
| **Local Account Holder** | The same authority, on a desktop installation authenticated by a Fortuna-owned local account rather than by Heimdall. Wherever a use case says "Account Owner", a Local Account Holder may act identically — except where a network source is required. |
| **Instance Administrator** | Operates a shared deployment. Configures the instance, reads operational status and grants plans (UC-90); otherwise appears in these use cases only as the actor a domain request is **refused** for. |
| **Fortuna Client** | The Flutter application. The caller through which every human actor acts. |
| **Heimdall API** | External. Exchanges credentials, issues tokens and manages the connected identity through UC-76, UC-77, UC-81 and UC-82. Tokens are then validated locally by Fortuna on domain request paths. |
| **Moneta** | External. The owner's billing system: sells the plans on its hosted checkout and customer area and reports each subscription's state by signed events (UC-83 … UC-91). |
| **Hermes** | External. The owner's email service, through which Fortuna warns a user before deleting their server data (UC-91). |
| **Pluggy** | External. The open-banking aggregator synchronization pulls from. |
| **Banco Central do Brasil (PTAX)** | External. Publishes the exchange rates the rate synchronization job fetches. |
| **Job Runner** | Internal. Executes accepted jobs off the request thread; the actor of the flows that no human triggers directly. |

### 1.3 Use Case Overview

```mermaid
graph LR
    subgraph Actors
        OWNER(("Account Owner"))
        RUNNER(("Job Runner"))
    end

    subgraph Identity
        UC01[UC-01 … UC-06, UC-76 … UC-82<br/>Token access, profile,<br/>credentials and data rights]
    end

    subgraph Currency
        UC07[UC-07 … UC-10<br/>Currencies, rates,<br/>display currency]
    end

    subgraph Holdings
        UC11[UC-11 … UC-15<br/>Financial accounts]
        UC16[UC-16 … UC-23<br/>Cards and statements]
        UC24[UC-24 … UC-29<br/>Investments]
    end

    subgraph Movement
        UC30[UC-30 … UC-40<br/>Transactions, transfers,<br/>installments, recurrence]
    end

    subgraph Organization
        UC41[UC-41 … UC-47<br/>Categories, tags,<br/>counterparties]
        UC48[UC-48 … UC-51<br/>Budgets and goals]
        UC52[UC-52 … UC-53<br/>Lifecycle and audit]
    end

    subgraph Ingestion
        UC54[UC-54 … UC-63<br/>Sources, connections,<br/>imports, jobs]
    end

    subgraph Output
        UC64[UC-64 … UC-66<br/>Attachments]
        UC67[UC-67 … UC-70<br/>Tables, charts,<br/>drill-down, net position]
        UC71[UC-71 … UC-72<br/>Projections]
        UC73[UC-73 … UC-74<br/>Export]
    end

    subgraph Billing
        UC83[UC-83 … UC-91<br/>Plans, subscription,<br/>Moneta events, grants]
        UC92[UC-92<br/>Archive import]
    end

    subgraph Sync
        UC93[UC-93 … UC-99<br/>Local copies: feed,<br/>replay, replica]
    end

    OWNER --> UC01
    OWNER --> UC07
    OWNER --> UC11
    OWNER --> UC16
    OWNER --> UC24
    OWNER --> UC30
    OWNER --> UC41
    OWNER --> UC48
    OWNER --> UC52
    OWNER --> UC54
    OWNER --> UC64
    OWNER --> UC67
    OWNER --> UC71
    OWNER --> UC73
    OWNER --> UC83
    OWNER --> UC92
    OWNER --> UC93
    RUNNER --> UC83
    RUNNER --> UC07
    RUNNER --> UC54
    RUNNER --> UC73
```

### 1.4 Transport Availability

| Use cases | Transport note |
| --- | --- |
| UC-01 … UC-02 | HTTP only. Heimdall token validation and first connected access belong to the server; creating a local account provisions its native profile during UC-03. |
| UC-03 … UC-07 | HTTP + native. Native local-account creation, authentication, recovery, code regeneration, profile read and currency reference data use the generated offline exports. |
| UC-08 | HTTP only. Synchronization requires the remote exchange-rate source; native supports manual rates and conversion through UC-09 and UC-10. |
| UC-09 … UC-19 | HTTP + native. Manual rates, conversion, financial accounts, balances and credit cards retain owner scoping and publish exact decimals as invariant JSON strings in both transports. |
| UC-20 … UC-23 | HTTP + native. Charges are assigned to billing cycles natively; statements are listed, read, closed and settled with the HTTP rules, messages and statuses. |
| UC-24 … UC-33 | HTTP + native. Investments and transactions. |
| UC-34 … UC-35 | HTTP + native, paying a statement with a transfer (UC-34 AF-06) included. |
| UC-36 | HTTP + native. Installments are split, assigned to billing cycles and deleted or restored with their plan as the HTTP host does. |
| UC-37, UC-39 | HTTP + native. |
| UC-38 | HTTP + native. Offline, the run is one store transaction: a store failure records nothing and answers `500` instead of being reported per occurrence (AF-04). |
| UC-40 | HTTP + native. Natively the discrepancy check uses the HTTP host's default tolerances, a cent and a day. |
| UC-41 … UC-48 | HTTP + native. Category reassignment (UC-44), counterparty merging and category suggestion (UC-47) apply the HTTP rules, messages and statuses; a transaction or recurring rule naming a counterparty is linked to it as over HTTP. |
| UC-49 | HTTP + native. |
| UC-50 | HTTP + native. |
| UC-51 | HTTP + native. |
| UC-52 … UC-53 | HTTP + native. |
| UC-54 … UC-58 | HTTP only. Pluggy discovery and every connection operation require its remote service and are deliberately absent from the native header. |
| UC-59 | HTTP + native. Natively the workbook travels as base64 in the JSON body's `content`, beside the HTTP form's fields. A text amount with a comma is read the pt-BR way first. |
| UC-60 | HTTP + native. Natively the invoice travels as base64 in the JSON body's `content`, beside `creditCardId` and `fileName`; the core reads its text layer with its own extractor. |
| UC-61 … UC-63 | HTTP + native. Natively a job's counts come from the records it stored. An import that earlier versions accepted without processing reads as failed with the reason, and cannot be retried: its file was not kept. |
| UC-64 … UC-66 | HTTP + native. Attachments. |
| UC-67 … UC-69 | HTTP + native. Natively a drill-down key is signed per process, so a restart expires it. |
| UC-70 … UC-72 | HTTP + native. Natively the projection horizon's maximum is the HTTP default, 366 days. |
| UC-73 | HTTP + native. Natively every export is delivered at once, as base64 in the JSON answer, in one of eight locales. |
| UC-74 | HTTP + native read. Natively it returns only the export jobs earlier versions accepted without rendering, reported as failed with the reason. |
| UC-75 | HTTP + native through transport-specific health functions: anonymous `GET /healthcheck` identifies `Fortuna API` and its published `v1` contract without probing dependencies; `fortuna_health` reports the in-process native boundary. |
| UC-76 … UC-77, UC-81, UC-82 | HTTP only. Connected authentication and credential management require Heimdall and have no offline export. |
| UC-78 | HTTP + native owner erasure. The administrator route is HTTP-only because an offline installation has no instance administrator. |
| UC-79 | HTTP + native. Each transport owns its persistence and archive implementation; both return an owner-scoped asynchronous job and a complete, expiring ZIP without credentials or tokens. |
| UC-80 | HTTP only. Consent governs the hosted Pluggy processor. Native has no external processor, reports the route family unavailable, and leaves manual entry ungated. |
| UC-83 … UC-91 | HTTP only. Plans and billing belong to a hosted instance; the native core generates none of their routes. |
| UC-92 | HTTP + native. Natively the archive travels as base64 in the JSON body's `content`, and the import restores into the local database. |
| UC-93 … UC-95 | HTTP only. The sync routes are server-only; the native core generates none of them. |
| UC-96 | HTTP + native. The server builds the archive with its cursor; the core imports it through UC-92's native route and its replica operations. |
| UC-97 … UC-99 | Native only, through the core-only replica operations (System Requirements §5.13), which have no HTTP route. |

`fortuna_capabilities` returns the generated list of available operations, the exported operations
the native core does not implement (`notImplemented`, each with its reason), and the deliberately
absent route families. The committed C header contains the same notes, so a client never has to
probe an operation that is not available offline.

---

## 2. Use Case Specifications

---

### UC-01: Authenticate a Request with a Heimdall Token

| Field | Value |
| --- | --- |
| **ID** | UC-01 |
| **Name** | Authenticate a Request with a Heimdall Token |
| **Actors** | Account Owner, Fortuna Client, Heimdall API |
| **Description** | Establish who is calling, from a token Heimdall issued, without Fortuna calling Heimdall |
| **Preconditions** | The caller holds a token issued by Heimdall for the Fortuna scope |
| **Postconditions** | The acting user is resolved and every subsequent operation in the request is scoped to them; no state is modified |
| **Requirements** | FR-ID-01, FR-ID-02, FR-ID-03, FR-ID-04, FR-ID-07, FR-ID-08, FR-ID-16, FR-ID-56 |

**Main Flow**

1. The client sends a request carrying the token as a bearer credential.
2. The system verifies the token's signature against the configured signing key.
3. The system verifies the issuer, the audience and the expiration.
4. The system verifies that the token is for Fortuna's scope: a User's `scopeId` names it, a Scope Admin's
   `ownedScopeIds` include it, and a System Admin's token is for every scope (FR-ID-56).
5. The system reads the subject, role and scope permission claims.
6. The system resolves the acting user from the subject claim and scopes the request to their records.
7. The request proceeds to its own use case.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | No token is presented on an endpoint that requires one | `401 Unauthorized` |
| AF-02 | The token is malformed, or its signature does not verify | `401 Unauthorized`; the reason is logged, not returned |
| AF-03 | The token has expired, or its issuer or audience does not match | `401 Unauthorized` |
| AF-04 | The token is valid but names a record owned by another user | `404 Not Found` — indistinguishable from a record that does not exist |
| AF-05 | The token carries the instance administrator role and the request targets a financial record | `403 Forbidden`; administering the instance confers no access to its contents |
| AF-06 | The signing key is not configured | The API refuses to start rather than accept unverified tokens |
| AF-07 | The token is for another Heimdall scope, or a User's token names no scope | `401 Unauthorized`; the token's scopes and Fortuna's are logged |

---

### UC-02: Provision a User Profile on First Access

| Field | Value |
| --- | --- |
| **ID** | UC-02 |
| **Name** | Provision a User Profile on First Access |
| **Actors** | Account Owner |
| **Description** | Create the local profile a Heimdall identity's records hang from, the first time that identity calls |
| **Preconditions** | The request is authenticated (UC-01); no profile exists for the token's subject |
| **Postconditions** | A profile exists for that subject, with a display name and a default display currency; subsequent requests reuse it |
| **Requirements** | FR-ID-05, FR-ID-06 |

**Main Flow**

1. The Account Owner calls any authenticated endpoint for the first time.
2. The system finds no profile for the token's subject.
3. The system creates a profile, taking the display name from the token's claims and the display currency from the instance default.
4. The system stores no credential of any kind for that identity.
5. The system proceeds with the original request against the new profile.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A profile already exists for the subject | It is reused; nothing is created |
| AF-02 | Two requests for the same new subject arrive concurrently | Exactly one profile is created; the second request reuses it rather than failing |
| AF-03 | The token carries no subject claim | `401 Unauthorized`; no profile is created |
| AF-04 | The instance default display currency is not configured | The profile is created with the currency of the instance's locale, and the choice is surfaced to the user for confirmation |

---

### UC-03: Create a Desktop Local Account

| Field | Value |
| --- | --- |
| **ID** | UC-03 |
| **Name** | Create a Desktop Local Account |
| **Actors** | Local Account Holder |
| **Description** | Establish an offline identity on a desktop installation, with recovery codes as its only recovery path |
| **Preconditions** | Local authentication is enabled by configuration; no local account exists on this installation |
| **Postconditions** | A local account exists with a hashed secret and a set of hashed recovery codes; the codes are returned in this response and never again |
| **Requirements** | FR-ID-09, FR-ID-10, FR-ID-15 |

**Main Flow**

1. The holder supplies a display name and a secret.
2. The system validates that local authentication is enabled and that no local account exists.
3. The system hashes the secret and stores it with a per-account salt.
4. The system generates a set of recovery codes, stores each one hashed, and returns all of them in the clear exactly once.
5. The system returns the account with a plainly worded statement that these codes are the only way back in, and that losing them means losing the account.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Local authentication is disabled by configuration | `404 Not Found` — the endpoint does not exist in this deployment |
| AF-02 | A local account already exists on the installation | `409 Conflict`; the existing account is not replaced |
| AF-03 | The name or secret fails validation | `400 Bad Request` naming the failing field |
| AF-04 | The credential store is selected but unavailable on this operating system | `400 Bad Request`; the account is not created and the in-memory mode is offered instead |

---

### UC-04: Authenticate with a Local Account

| Field | Value |
| --- | --- |
| **ID** | UC-04 |
| **Name** | Authenticate with a Local Account |
| **Actors** | Local Account Holder |
| **Description** | Obtain a token on a desktop installation with no network and no Heimdall reachable |
| **Preconditions** | A local account exists; local authentication is enabled |
| **Postconditions** | A token bearing the account-owner authority for this installation is issued; no state changes otherwise |
| **Requirements** | FR-ID-11, FR-ID-14 |

**Main Flow**

1. The holder supplies the local account name and secret.
2. The system verifies the secret against the stored hash.
3. The system issues a token carrying the local profile's subject and the account-owner authority.
4. The system returns the token and its expiration.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The name is unknown, or the secret does not verify | `401 Unauthorized` with one message covering both, and the same work performed either way so the response does not reveal which |
| AF-02 | No local account exists | `401 Unauthorized`; the same response as an unknown name |
| AF-03 | Local authentication is disabled | `404 Not Found` |
| AF-04 | A password reset is requested | No such operation exists; the response directs the holder to recovery codes (UC-05) |

---

### UC-05: Recover a Local Account with a Recovery Code

| Field | Value |
| --- | --- |
| **ID** | UC-05 |
| **Name** | Recover a Local Account with a Recovery Code |
| **Actors** | Local Account Holder |
| **Description** | Regain access to a local account whose secret is lost, using one of the codes issued at creation |
| **Preconditions** | A local account exists and holds at least one unused recovery code |
| **Postconditions** | The holder is authenticated, the consumed code is permanently spent, and a new secret has been set |
| **Requirements** | FR-ID-12 |

**Main Flow**

1. The holder supplies the account name, one recovery code, and a new secret.
2. The system verifies the code against the stored hashes of that account's unused codes.
3. The system marks the matched code used, permanently.
4. The system replaces the account's secret with the hash of the new one.
5. The system issues a token and reports how many unused codes remain.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The code does not match any unused code | `401 Unauthorized`; no code is consumed and no secret changes |
| AF-02 | The code matches one already used | `401 Unauthorized`; a spent code is never accepted a second time |
| AF-03 | Every code has been used | `401 Unauthorized`, with the plain statement that the account cannot be recovered |
| AF-04 | The new secret fails validation | `400 Bad Request`; the code is **not** consumed, so the holder may retry with it |

---

### UC-06: Regenerate Local Account Recovery Codes

| Field | Value |
| --- | --- |
| **ID** | UC-06 |
| **Name** | Regenerate Local Account Recovery Codes |
| **Actors** | Local Account Holder |
| **Description** | Replace the recovery code set, for instance after using or misplacing some of it |
| **Preconditions** | The holder is authenticated against the local account |
| **Postconditions** | Every previously issued code is invalid; a new set exists and is returned once |
| **Requirements** | FR-ID-13 |

**Main Flow**

1. The authenticated holder requests regeneration, supplying the current secret.
2. The system verifies the secret.
3. The system invalidates every existing code for the account, used and unused alike.
4. The system generates and stores a new set as hashes.
5. The system returns the new codes in the clear, exactly once.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The supplied secret does not verify | `401 Unauthorized`; the existing codes remain valid |
| AF-02 | The caller is authenticated by Heimdall rather than by a local account | `404 Not Found`; the operation belongs to local accounts only |
| AF-03 | Generation fails partway | Nothing is committed; the previous code set remains valid |

---

### UC-07: List Supported Currencies

| Field | Value |
| --- | --- |
| **ID** | UC-07 |
| **Name** | List Supported Currencies |
| **Actors** | Account Owner |
| **Description** | Retrieve the currency reference set, so a client can offer a currency when creating an account |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-CU-01, FR-CU-02 |

**Main Flow**

1. The Account Owner requests the currency list.
2. The system returns each currency's ISO 4217 code, name and minor-unit precision.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The reference set has not been seeded | `500` is not returned; the system seeds it from its built-in ISO 4217 set on first access and returns it |
| AF-02 | A code is requested that is not in the set | `404 Not Found` |

---

### UC-08: Synchronize Exchange Rates

| Field | Value |
| --- | --- |
| **ID** | UC-08 |
| **Name** | Synchronize Exchange Rates |
| **Actors** | Job Runner, Account Owner, Banco Central do Brasil (PTAX) |
| **Description** | Fetch officially published rates so conversions use dated, attributable figures |
| **Preconditions** | The rate source is configured |
| **Postconditions** | Published rates for the requested dates are stored, each with its publication date; existing manual rates are untouched |
| **Requirements** | FR-CU-05, FR-CU-06, FR-CU-11 |

**Main Flow**

1. The synchronization is triggered on its schedule, or requested by an Account Owner.
2. The system persists the request as a job and responds with the job identifier.
3. The Job Runner requests the published quotations and parities for the configured currencies and dates.
4. The system stores each rate against its publication date, marked as published.
5. The system derives and stores cross rates for pairs the source publishes no direct quote for, using the published parities.
6. The job completes and reports how many rates were stored.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The rate source is unreachable | The job fails with the reason recorded; no user request fails because of it, and conversions continue on the most recent known rate, marked with its date |
| AF-02 | The source publishes no rate for a requested date, such as a weekend or holiday | The most recent prior publication is used, and the figure is attributed to that date rather than the requested one |
| AF-03 | A rate for a pair and date is already stored as published | It is replaced only if the source's value differs; a manual rate for that pair and date is never replaced |
| AF-04 | The source returns a rate that is zero or negative | The rate is rejected and the row reported as rejected; the rest of the job proceeds |
| AF-05 | The source's rate limit is reached | The job backs off and resumes rather than retrying immediately |

---

### UC-09: Record a Manual Exchange Rate

| Field | Value |
| --- | --- |
| **ID** | UC-09 |
| **Name** | Record a Manual Exchange Rate |
| **Actors** | Account Owner |
| **Description** | Supply a rate the official source does not publish, or override one that it does |
| **Preconditions** | The request is authenticated; both currencies exist in the reference set |
| **Postconditions** | A manual rate exists for the pair and date, and takes precedence over any published rate for the same pair and date |
| **Requirements** | FR-CU-08, FR-CU-09 |

**Main Flow**

1. The Account Owner supplies a base currency, a quote currency, a rate and a date.
2. The system validates that both currencies exist and differ, and that the rate is greater than zero.
3. The system stores the rate marked as manual.
4. The system returns the stored rate, noting that it now takes precedence for that pair and date.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The rate is zero or negative | `400 Bad Request` |
| AF-02 | Base and quote are the same currency | `400 Bad Request` |
| AF-03 | Either currency is not in the reference set | `400 Bad Request` naming the unknown code |
| AF-04 | A manual rate already exists for the pair and date | It is replaced, and the replacement is audited |

---

### UC-10: View Figures in a Display Currency

| Field | Value |
| --- | --- |
| **ID** | UC-10 |
| **Name** | View Figures in a Display Currency |
| **Actors** | Account Owner |
| **Description** | Express amounts held in several currencies as one comparable figure, with the conversion made explicit |
| **Preconditions** | The request is authenticated; a rate is available for each pair involved |
| **Postconditions** | None; the operation is read-only and persists no converted figure |
| **Requirements** | FR-CU-03, FR-CU-04, FR-CU-07, FR-CU-10 |

**Main Flow**

1. The Account Owner requests a figure, naming a display currency, or relies on their profile's default.
2. The system groups the underlying amounts by their own currency and totals each group without conversion.
3. The system converts each group's total to the display currency, using the rate for that pair on the figure's own date.
4. The system rounds each converted total once, to the display currency's minor-unit precision, half away from zero.
5. The system returns the total together with, per source currency, the rate applied and the date that rate was published for.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | No rate exists for a pair on the figure's date | The most recent prior rate is used and reported with its own date, so the figure remains attributable |
| AF-02 | No rate has ever been stored for a pair | The figure is returned split by currency, unconverted, with the reason stated; it is never silently summed |
| AF-03 | The display currency is not in the reference set | `400 Bad Request` |
| AF-04 | Every underlying amount is already in the display currency | No conversion is performed and no rate is reported |

---

### UC-11: Create a Financial Account

| Field | Value |
| --- | --- |
| **ID** | UC-11 |
| **Name** | Create a Financial Account |
| **Actors** | Account Owner |
| **Description** | Add a bank account or cash holding to be tracked |
| **Preconditions** | The request is authenticated; the chosen currency exists |
| **Postconditions** | The account exists, owned by the acting user, with its currency fixed for its lifetime |
| **Requirements** | FR-AC-01, FR-AC-02, FR-AC-03 |

**Main Flow**

1. The Account Owner supplies a name, institution, account type, currency and opening balance.
2. The system validates that the name does not duplicate another of their live accounts.
3. The system validates that the currency exists in the reference set.
4. The system creates the account owned by the acting user.
5. The system returns the account with its public identifier.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The name duplicates a live account of the same user | `409 Conflict` |
| AF-02 | The name duplicates a **soft-deleted** account | The account is created; a deleted name is free to reuse |
| AF-03 | A required field is missing or the currency is unknown | `400 Bad Request` naming the failing field |
| AF-04 | The opening balance is negative | Accepted — an overdrawn account is a real state |

---

### UC-12: View Financial Accounts

| Field | Value |
| --- | --- |
| **ID** | UC-12 |
| **Name** | View Financial Accounts |
| **Actors** | Account Owner |
| **Description** | Retrieve one account, or list them with filtering, sorting and pagination |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-AC-04, FR-AC-05, FR-RL-12 |

**Main Flow**

1. The Account Owner requests an account by its identifier, or a page of accounts with filter and sort criteria.
2. The system restricts the query to accounts the acting user owns.
3. The system excludes soft-deleted accounts unless they are explicitly requested.
4. The system returns the account, or the page with its total count.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The identifier matches no account of the acting user | `404 Not Found` |
| AF-02 | The identifier matches an account owned by another user | `404 Not Found` — the same response |
| AF-03 | An unsupported sort field or filter is supplied | `400 Bad Request` naming the field |
| AF-04 | The page size exceeds the configured maximum | It is clamped to the maximum and the applied value is reported |
| AF-05 | Only the soft-deleted accounts are requested (`DeletedOnly`) | Only those are returned, each marked deleted, whatever `IncludeDeleted` says |

---

### UC-13: Update a Financial Account

| Field | Value |
| --- | --- |
| **ID** | UC-13 |
| **Name** | Update a Financial Account |
| **Actors** | Account Owner |
| **Description** | Correct an account's descriptive fields, without touching what its history depends on |
| **Preconditions** | The request is authenticated; the account exists and is live |
| **Postconditions** | The account's name, institution and type reflect the request; its currency, owner and opening balance are unchanged |
| **Requirements** | FR-AC-06, FR-AC-03 |

**Main Flow**

1. The Account Owner supplies a new name, institution or type.
2. The system validates the account exists, is live, and is theirs.
3. The system validates the new name does not duplicate another live account of theirs.
4. The system applies the change and updates the last-update timestamp.
5. The system returns the updated account.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The request attempts to change the currency | `400 Bad Request`; changing it would reinterpret every transaction the account holds |
| AF-02 | The request attempts to change the owner | `400 Bad Request` |
| AF-03 | The new name duplicates another live account | `409 Conflict` |
| AF-04 | The account is soft-deleted | `404 Not Found`; restore it first |

---

### UC-14: View an Account Balance

| Field | Value |
| --- | --- |
| **ID** | UC-14 |
| **Name** | View an Account Balance |
| **Actors** | Account Owner |
| **Description** | Obtain an account's balance, derived from its own history rather than stored |
| **Preconditions** | The request is authenticated; the account exists |
| **Postconditions** | None; the operation is read-only and stores no balance |
| **Requirements** | FR-AC-07, FR-AC-08 |

**Main Flow**

1. The Account Owner requests the account's balance, optionally as of a date.
2. The system sums the account's opening balance and every live transaction against it, up to that date.
3. The system performs the sum in exact decimal arithmetic, with no intermediate rounding.
4. The system returns the balance with its currency and the date it was computed as of.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The account holds no transactions | The opening balance is returned |
| AF-02 | Soft-deleted transactions exist against the account | They are excluded; the balance reflects live records only |
| AF-03 | A balance is requested as of a date before the account was opened | The opening balance is returned, with the as-of date echoed |
| AF-04 | The caller attempts to set a balance | No such operation exists; `405 Method Not Allowed` |

---

### UC-15: Delete a Financial Account

| Field | Value |
| --- | --- |
| **ID** | UC-15 |
| **Name** | Delete a Financial Account |
| **Actors** | Account Owner |
| **Description** | Remove an account from view, and eventually from storage, without silently discarding its history |
| **Preconditions** | The request is authenticated; the account exists and is theirs |
| **Postconditions** | The account and its transactions are soft-deleted, restorable, and excluded from every figure; or, from that state, physically removed |
| **Requirements** | FR-AC-09, FR-AC-10, FR-AC-11 |

**Main Flow**

1. The Account Owner deletes the account.
2. The system soft-deletes the account and cascades the soft deletion to its transactions.
3. The system excludes them from balances, aggregates, projections, budgets and exports, while keeping them retrievable.
4. The Account Owner may restore, which reverses exactly the cascade the deletion performed.
5. The Account Owner may hard-delete an already soft-deleted account, after which its rows are removed.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A hard delete is requested for a live account | `409 Conflict`; it must be soft-deleted first |
| AF-02 | A hard delete is requested while a live record still references the account — an unsettled statement, a transfer leg, a goal | `409 Conflict` naming what still references it |
| AF-03 | A restore is requested for an account that was never deleted | `409 Conflict` |
| AF-04 | A transaction was soft-deleted **before** the account was | It stays deleted when the account is restored; the restore reverses only its own cascade |
| AF-05 | The account is hard-deleted | Its audit entries and imported records survive; they are never deleted |

---

### UC-16: Create a Credit Card

| Field | Value |
| --- | --- |
| **ID** | UC-16 |
| **Name** | Create a Credit Card |
| **Actors** | Account Owner |
| **Description** | Add a credit card, with the billing cycle anchors every later statement depends on |
| **Preconditions** | The request is authenticated; the chosen currency exists |
| **Postconditions** | The card exists with its closing and due days set, ready to accumulate charges |
| **Requirements** | FR-CC-01, FR-CC-02 |

**Main Flow**

1. The Account Owner supplies a name, issuer, currency, credit limit, closing day and due day, and optionally the card's last four digits.
2. The system validates the limit is greater than zero and both days fall in 1–31.
3. The system validates the name does not duplicate another live card of theirs.
4. The system creates the card owned by the acting user.
5. The system returns the card with its public identifier.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The credit limit is zero or negative | `400 Bad Request` |
| AF-02 | The closing or due day falls outside 1–31 | `400 Bad Request` naming the field |
| AF-03 | The name duplicates a live card | `409 Conflict` |
| AF-04 | The due day precedes the closing day in the month | Accepted; the due date falls in the following month, which is the normal arrangement |

---

### UC-17: View Credit Cards and Limits

| Field | Value |
| --- | --- |
| **ID** | UC-17 |
| **Name** | View Credit Cards and Limits |
| **Actors** | Account Owner |
| **Description** | Retrieve a card with how much of its limit is used and how much remains |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-CC-10, FR-CC-14 |

**Main Flow**

1. The Account Owner requests a card by its identifier, or a page of cards.
2. The system restricts the query to cards the acting user owns and excludes soft-deleted ones.
3. The system computes the used limit from the live charges not yet settled.
4. The system returns each card with its limit, used amount and available amount.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The identifier matches no card of the acting user | `404 Not Found` |
| AF-02 | Charges exceed the limit | The available amount is reported as zero and the overage stated separately, rather than as a negative available amount |
| AF-03 | The card holds no charges | The full limit is reported as available |

---

### UC-18: Update a Credit Card

| Field | Value |
| --- | --- |
| **ID** | UC-18 |
| **Name** | Update a Credit Card |
| **Actors** | Account Owner |
| **Description** | Change a card's issuer, limit or billing anchors as the issuer changes them |
| **Preconditions** | The request is authenticated; the card exists and is live |
| **Postconditions** | The card reflects the change; already-closed statements keep the cycle they were billed on |
| **Requirements** | FR-CC-13 |

**Main Flow**

1. The Account Owner supplies a new name, issuer, limit, closing day or due day.
2. The system validates the card is theirs and live, and that the new values pass the same checks as at creation.
3. The system applies the change.
4. The system applies a changed closing day to future cycles only, leaving closed and settled statements as billed.
5. The system returns the updated card.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The request attempts to change the currency | `400 Bad Request` |
| AF-02 | The new limit is zero or negative | `400 Bad Request` |
| AF-03 | A changed closing day would move a charge out of a settled statement | The settled statement is unchanged; the new day applies from the next open cycle |
| AF-04 | The card is soft-deleted | `404 Not Found` |

---

### UC-19: Delete a Credit Card

| Field | Value |
| --- | --- |
| **ID** | UC-19 |
| **Name** | Delete a Credit Card |
| **Actors** | Account Owner |
| **Description** | Retire a card, taking its statements and charges out of view without discarding them |
| **Preconditions** | The request is authenticated; the card exists and is theirs |
| **Postconditions** | The card, its statements and its charges are soft-deleted and restorable; or, from that state, removed |
| **Requirements** | FR-CC-14 |

**Main Flow**

1. The Account Owner deletes the card.
2. The system soft-deletes the card, cascading to its statements and their charges.
3. The system excludes them from every figure while keeping them retrievable.
4. The Account Owner may restore, reversing exactly that cascade, or hard-delete from the soft-deleted state.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A hard delete is requested for a live card | `409 Conflict` |
| AF-02 | A hard delete is requested while a live settlement transaction references one of its statements | `409 Conflict` naming the reference |
| AF-03 | The card has an unsettled statement | The deletion proceeds; the outstanding amount is reported in the response so it is not silently forgotten |
| AF-04 | A restore is requested | The card, and only what its deletion cascaded to, return to live |

---

### UC-20: Assign a Charge to a Billing Cycle

| Field | Value |
| --- | --- |
| **ID** | UC-20 |
| **Name** | Assign a Charge to a Billing Cycle |
| **Actors** | Account Owner, Job Runner |
| **Description** | Place every card charge in the statement the issuer would bill it on, whether it was entered by hand or imported |
| **Preconditions** | The charge names a live credit card owned by the acting user |
| **Postconditions** | The charge belongs to exactly one statement, and that statement is open unless the charge arrived late |
| **Requirements** | FR-CC-03, FR-CC-04, FR-CC-08 |

**Main Flow**

1. A charge is recorded against a credit card, by hand or by an import.
2. The system computes the billing cycle containing the charge's date, from the card's closing day.
3. The system finds the statement for that cycle, or opens one if none exists.
4. The system attaches the charge to that statement.
5. The system returns the charge with the statement it was billed to.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The statement for the charge's cycle is already settled | The charge attaches to the next open statement and is marked late-arriving; the settled statement is not altered |
| AF-02 | The statement for the cycle is closed but not settled | The charge attaches to it and the statement's total is recomputed |
| AF-03 | The charge's date precedes the card's earliest cycle | The earliest statement is opened for that cycle and the charge attaches to it |
| AF-04 | The card's closing day exceeds the days in the charge's month | The last day of that month is used as the closing date |

---

### UC-21: Close a Statement

| Field | Value |
| --- | --- |
| **ID** | UC-21 |
| **Name** | Close a Statement |
| **Actors** | Job Runner, Account Owner |
| **Description** | Fix a statement's total once its cycle has ended, so it can be settled against a known amount |
| **Preconditions** | The statement is open and its closing date has passed |
| **Postconditions** | The statement is closed with its total fixed; it accepts no composition change once settled |
| **Requirements** | FR-CC-05, FR-CC-09 |

**Main Flow**

1. The closing date passes, or the Account Owner closes the statement explicitly.
2. The system totals the statement's live charges in the card's currency.
3. The system records the total and moves the statement to closed.
4. The system returns the closed statement with its total and due date.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The closing date has not yet passed and no explicit request was made | The statement stays open |
| AF-02 | The statement is already closed | The request is idempotent; the total is recomputed only while it remains unsettled |
| AF-03 | The statement is settled and a change to its composition is attempted | `409 Conflict`; a settled statement is frozen |
| AF-04 | The statement holds no charges | It closes with a total of zero |

---

### UC-22: View a Statement

| Field | Value |
| --- | --- |
| **ID** | UC-22 |
| **Name** | View a Statement |
| **Actors** | Account Owner |
| **Description** | Read an invoice: its period, its summary figures and every charge on it |
| **Preconditions** | The request is authenticated; the statement belongs to a card the acting user owns |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-CC-11, FR-CC-12 |

**Main Flow**

1. The Account Owner requests a statement by its identifier, or a page of a card's statements.
2. The system verifies the card is theirs.
3. The system returns the statement's period, closing and due dates, status, summary figures and the charges attached to it.
4. The system excludes soft-deleted charges from the listing and from the total.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The statement belongs to another user's card | `404 Not Found` |
| AF-02 | The statement contains late-arriving charges | They are listed and flagged as such |
| AF-03 | The statement contains foreign-currency charges | Each is listed with its original amount, original currency and applied rate alongside the billed amount |

---

### UC-23: Settle a Statement

| Field | Value |
| --- | --- |
| **ID** | UC-23 |
| **Name** | Settle a Statement |
| **Actors** | Account Owner |
| **Description** | Record the invoice payment as what it is — money moving between the owner's own accounts, not a new expense |
| **Preconditions** | The statement is closed; the paying account is live and owned by the acting user |
| **Postconditions** | The statement is settled, linked to the paying transaction, and the payment counts as neither income nor expense |
| **Requirements** | FR-CC-06, FR-CC-07 |

**Main Flow**

1. The Account Owner names the statement, the paying financial account, the amount and the payment date.
2. The system validates the statement is closed and the account is theirs and live.
3. The system records the payment as a transfer from the account to the card.
4. The system excludes the payment from expense totals.
5. The system moves the statement to settled and links it to the paying transaction.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The statement is still open | `409 Conflict`; close it first, so the amount is known |
| AF-02 | The statement is already settled | `409 Conflict` |
| AF-03 | The payment is less than the total | The statement is settled partially, the remainder carries to the next statement as an opening balance, and the response says so |
| AF-04 | The payment exceeds the total | Accepted; the excess appears as a credit on the card |
| AF-05 | The paying account is in a different currency from the card | The conversion is applied and the rate and its date are recorded on the transfer |
| AF-06 | The paying account does not belong to the acting user | `404 Not Found` |

---

### UC-24: Create an Investment

| Field | Value |
| --- | --- |
| **ID** | UC-24 |
| **Name** | Create an Investment |
| **Actors** | Account Owner |
| **Description** | Begin tracking a held instrument |
| **Preconditions** | The request is authenticated; the chosen currency exists |
| **Postconditions** | The investment exists with its currency fixed, ready to receive movements and valuations |
| **Requirements** | FR-IV-01 |

**Main Flow**

1. The Account Owner supplies an instrument name, institution, investment type and currency.
2. The system validates the instrument name does not duplicate another live investment of theirs.
3. The system creates the investment owned by the acting user.
4. The system returns it with its public identifier.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The instrument name duplicates a live investment | `409 Conflict` |
| AF-02 | The currency is unknown | `400 Bad Request` |
| AF-03 | A required field is missing | `400 Bad Request` naming it |

---

### UC-25: Record an Investment Movement

| Field | Value |
| --- | --- |
| **ID** | UC-25 |
| **Name** | Record an Investment Movement |
| **Actors** | Account Owner |
| **Description** | Record a contribution, withdrawal, yield or fee against an investment |
| **Preconditions** | The request is authenticated; the investment exists and is live |
| **Postconditions** | The movement is recorded and the investment's computed position reflects it |
| **Requirements** | FR-IV-02 |

**Main Flow**

1. The Account Owner supplies the movement type, amount and date.
2. The system validates the amount is greater than zero and the type carries its own direction.
3. The system records the movement in the investment's currency.
4. The system returns the movement and the investment's recomputed position.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The amount is zero or negative | `400 Bad Request`; the direction belongs to the type, not the sign |
| AF-02 | The date is more than one day in the future | `400 Bad Request` |
| AF-03 | The investment is soft-deleted | `404 Not Found` |
| AF-04 | A contribution is funded from a financial account | The movement is recorded and the matching outflow is recorded as a transfer, so the money is not counted as an expense |

---

### UC-26: Record an Investment Valuation

| Field | Value |
| --- | --- |
| **ID** | UC-26 |
| **Name** | Record an Investment Valuation |
| **Actors** | Account Owner |
| **Description** | State what an investment was worth on a date, since Fortuna prices nothing itself |
| **Preconditions** | The request is authenticated; the investment exists and is live |
| **Postconditions** | The valuation is recorded and the investment's reported position uses the most recent one |
| **Requirements** | FR-IV-03, FR-IV-04 |

**Main Flow**

1. The Account Owner supplies a value and the date it applies to.
2. The system validates the date and records the valuation in the investment's currency.
3. The system reports the position from the recorded movements and the most recent valuation.
4. The system derives no figure from any market data source.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A valuation already exists for that date | It is replaced, and the replacement is audited |
| AF-02 | The value is negative | Accepted; a position can be worth less than nothing in some instruments |
| AF-03 | No valuation has ever been recorded | The position is reported from movements alone, labelled as not independently valued |
| AF-04 | The date is in the future | `400 Bad Request` |

---

### UC-27: View Investments and Positions

| Field | Value |
| --- | --- |
| **ID** | UC-27 |
| **Name** | View Investments and Positions |
| **Actors** | Account Owner |
| **Description** | Retrieve investments with their computed positions, and one investment's valuation history |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-IV-05, FR-IV-06 |

**Main Flow**

1. The Account Owner requests an investment, a page of investments, or one investment's valuation history over a period.
2. The system restricts the query to investments the acting user owns and excludes soft-deleted ones.
3. The system computes each position from live movements and the most recent valuation.
4. The system returns the result with each amount's currency.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The identifier matches no investment of the acting user | `404 Not Found` |
| AF-02 | The requested history period contains no valuation | An empty series is returned, not an error |
| AF-03 | Investments span several currencies and a display currency is requested | Each currency is converted per UC-10, with the rates reported |

---

### UC-28: Update an Investment

| Field | Value |
| --- | --- |
| **ID** | UC-28 |
| **Name** | Update an Investment |
| **Actors** | Account Owner |
| **Description** | Correct an investment's descriptive fields |
| **Preconditions** | The request is authenticated; the investment exists and is live |
| **Postconditions** | The instrument name, institution and type reflect the request; the currency and owner are unchanged |
| **Requirements** | FR-IV-07 |

**Main Flow**

1. The Account Owner supplies a new instrument name, institution or type.
2. The system validates the investment is theirs and live, and the name does not duplicate another.
3. The system applies the change and returns the updated investment.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The request attempts to change the currency | `400 Bad Request` |
| AF-02 | The new name duplicates a live investment | `409 Conflict` |
| AF-03 | The investment is soft-deleted | `404 Not Found` |

---

### UC-29: Delete an Investment

| Field | Value |
| --- | --- |
| **ID** | UC-29 |
| **Name** | Delete an Investment |
| **Actors** | Account Owner |
| **Description** | Retire an investment together with its movements and valuations |
| **Preconditions** | The request is authenticated; the investment exists and is theirs |
| **Postconditions** | The investment, its movements and its valuations are soft-deleted and restorable; or, from that state, removed |
| **Requirements** | FR-IV-08 |

**Main Flow**

1. The Account Owner deletes the investment.
2. The system soft-deletes it, cascading to its movements and valuations.
3. The system excludes them from positions, net position figures and exports.
4. The Account Owner may restore, or hard-delete from the soft-deleted state.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A hard delete is requested for a live investment | `409 Conflict` |
| AF-02 | A hard delete is requested while a live goal counts the investment toward its target | `409 Conflict` naming the goal |
| AF-03 | A restore is requested | The investment and exactly what its deletion cascaded to return to live |

---

### UC-30: Record a Transaction

| Field | Value |
| --- | --- |
| **ID** | UC-30 |
| **Name** | Record a Transaction |
| **Actors** | Account Owner |
| **Description** | Record one movement of money — the core operation of the system |
| **Preconditions** | The request is authenticated; the named account or card and the category are live and owned by the acting user |
| **Postconditions** | The transaction exists, owned immutably by the acting user, and every balance and aggregate that covers it reflects it |
| **Requirements** | FR-TX-01, FR-TX-02, FR-TX-03, FR-TX-04, FR-TX-05, FR-TX-06, FR-TX-07, FR-TX-08, FR-RL-11 |

**Main Flow**

1. The Account Owner supplies a date, amount, direction, owning account or credit card, and category, and optionally a description, counterparty and tags.
2. The system validates the amount is strictly greater than zero and the date is not more than one day ahead.
3. The system validates the account or card and the category belong to the acting user and are live.
4. The system denominates the transaction in the owning account's or card's currency.
5. The system creates the transaction, fixing its owner, and — if it is a card charge — assigns it to a billing cycle per UC-20.
6. The system returns the transaction with its public identifier.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The amount is zero or negative | `400 Bad Request`; the sign belongs to the direction |
| AF-02 | The date is more than one day in the future | `400 Bad Request`; a future movement is a recurring rule or a projection |
| AF-03 | The account, card or category belongs to another user | `404 Not Found` |
| AF-04 | Both an account and a card are named, or neither is | `400 Bad Request`; exactly one owns the transaction |
| AF-05 | The amount is supplied in a currency other than the owning account's | The system converts it, and records the original amount, original currency, applied rate and rate date alongside the converted amount |
| AF-06 | No rate is available for that conversion | `409 Conflict`; the transaction is not recorded with an invented rate |
| AF-07 | A tag or counterparty named does not exist | It is created for the acting user and attached |
| AF-08 | The request attempts to set the owner | `400 Bad Request`; ownership is fixed at creation |

---

### UC-31: Search Transactions

| Field | Value |
| --- | --- |
| **ID** | UC-31 |
| **Name** | Search Transactions |
| **Actors** | Account Owner |
| **Description** | Find transactions by any combination of criteria, shaped for a spreadsheet-style grid |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-TX-09, FR-TX-10, FR-TX-11, FR-RL-12 |

**Main Flow**

1. The Account Owner supplies any combination of date range, account, card, category, tag, counterparty, direction, amount range and free text.
2. The system restricts the query to the acting user's transactions and excludes soft-deleted ones.
3. The system applies the sort and pagination requested.
4. The system returns the page, its total count, and the totals for the matched set.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The identifier of a single transaction is requested and matches none of theirs | `404 Not Found` |
| AF-02 | No criterion is supplied | The first page of all their transactions is returned, most recent first |
| AF-03 | An unsupported sort field or filter is supplied | `400 Bad Request` naming it |
| AF-04 | The matched set spans several currencies | Totals are returned per currency unless a display currency is requested, in which case UC-10 applies |
| AF-05 | Soft-deleted transactions are explicitly requested | They are returned, each marked deleted, and excluded from the totals |
| AF-06 | Only the soft-deleted transactions are requested (`DeletedOnly`) | Only those whose own record is deleted are returned, whatever `IncludeDeleted` says; the totals stay empty, since no deleted record counts toward one |

---

### UC-32: Update a Transaction

| Field | Value |
| --- | --- |
| **ID** | UC-32 |
| **Name** | Update a Transaction |
| **Actors** | Account Owner |
| **Description** | Correct a recorded movement — most often a category, after an import guessed |
| **Preconditions** | The request is authenticated; the transaction exists, is live and is theirs |
| **Postconditions** | The transaction reflects the change; the imported record it derives from is untouched |
| **Requirements** | FR-TX-12 |

**Main Flow**

1. The Account Owner supplies a new date, amount, direction, category, counterparty, tag set or description.
2. The system validates the transaction is theirs and live, and applies the same field rules as at creation.
3. The system applies the change and, if the date moved a card charge into another cycle, reassigns it per UC-20.
4. The system leaves any imported record the transaction derives from exactly as received.
5. The system returns the updated transaction.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The new amount is zero or negative, or the new date is too far ahead | `400 Bad Request` |
| AF-02 | The transaction belongs to a settled statement and the change would alter that statement's total | `409 Conflict`; a settled statement is frozen |
| AF-03 | The request attempts to change the owning account or card | `400 Bad Request`; delete and re-record instead, so both balances move correctly |
| AF-04 | The transaction is a leg of a transfer | Only the description, category and tags may change; amount, date and accounts change through the transfer |
| AF-05 | The transaction derives from an imported record | The change applies to the transaction and the record stays untouched; the transaction is marked as manually corrected |

---

### UC-33: Delete a Transaction

| Field | Value |
| --- | --- |
| **ID** | UC-33 |
| **Name** | Delete a Transaction |
| **Actors** | Account Owner |
| **Description** | Remove a movement from every figure, reversibly, and eventually for good |
| **Preconditions** | The request is authenticated; the transaction exists and is theirs |
| **Postconditions** | The transaction is soft-deleted and excluded from every figure, or removed from a soft-deleted state |
| **Requirements** | FR-TX-26, FR-TX-17 |

**Main Flow**

1. The Account Owner deletes the transaction.
2. The system soft-deletes it, cascading to its attachments.
3. The system recomputes the balances and statement totals that covered it.
4. The Account Owner may restore it, or hard-delete it from the soft-deleted state.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The transaction is a leg of a transfer | Both legs are deleted together; neither can be deleted alone |
| AF-02 | The transaction belongs to a settled statement | `409 Conflict`; settling froze it |
| AF-03 | The transaction is an installment of a plan | Only the whole plan may be deleted; deleting one installment would break the sum |
| AF-04 | A hard delete is requested for a live transaction | `409 Conflict` |
| AF-05 | The transaction derives from an imported record | The transaction is deleted; the imported record survives and is marked as having no derived transaction |

---

### UC-34: Record a Transfer

| Field | Value |
| --- | --- |
| **ID** | UC-34 |
| **Name** | Record a Transfer |
| **Actors** | Account Owner |
| **Description** | Move money between the owner's own accounts without it counting as income or expense |
| **Preconditions** | The request is authenticated; both accounts are live and owned by the acting user |
| **Postconditions** | Two paired movements exist, applied atomically, excluded from income and expense totals |
| **Requirements** | FR-TX-13, FR-TX-14, FR-TX-15, FR-TX-16 |

**Main Flow**

1. The Account Owner names an origin account, a destination account, an amount and a date.
2. The system validates both belong to them, are live, and are different from each other.
3. The system creates the outbound and inbound movements in a single atomic operation.
4. The system excludes both from income and expense totals.
5. The system returns the transfer with both legs.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Origin and destination are the same account | `400 Bad Request` |
| AF-02 | Either account belongs to another user | `404 Not Found` |
| AF-03 | The two accounts hold different currencies | The conversion is applied, and the rate and its date are recorded on the transfer; both legs keep their own account's currency |
| AF-04 | No rate is available for that pair | `409 Conflict`; the transfer is not recorded with an invented rate |
| AF-05 | One leg fails to persist | Neither is persisted; the transfer is all or nothing |
| AF-06 | The destination is a credit card | Accepted; this is a statement settlement, and UC-23 applies |

---

### UC-35: Delete a Transfer

| Field | Value |
| --- | --- |
| **ID** | UC-35 |
| **Name** | Delete a Transfer |
| **Actors** | Account Owner |
| **Description** | Remove both sides of a movement between own accounts, together |
| **Preconditions** | The request is authenticated; the transfer exists and is theirs |
| **Postconditions** | Both legs are deleted, and both balances reflect it |
| **Requirements** | FR-TX-17 |

**Main Flow**

1. The Account Owner deletes the transfer.
2. The system soft-deletes both legs in one atomic operation.
3. The system recomputes both accounts' balances.
4. The Account Owner may restore, which restores both legs together.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A single leg is deleted directly | The other leg is deleted with it; a half-deleted transfer never exists |
| AF-02 | The transfer settled a statement | `409 Conflict` while the statement remains settled; unsettle it first |
| AF-03 | One leg is already soft-deleted and the other is not | The inconsistency is corrected by deleting both, and the correction is audited |

---

### UC-36: Record an Installment Purchase

| Field | Value |
| --- | --- |
| **ID** | UC-36 |
| **Name** | Record an Installment Purchase |
| **Actors** | Account Owner |
| **Description** | Split a purchase across future card charges whose parts sum exactly to the total |
| **Preconditions** | The request is authenticated; the card is live and theirs |
| **Postconditions** | A plan exists with one transaction per installment, summing exactly to the purchase total, each scheduled into a successive billing cycle |
| **Requirements** | FR-TX-18, FR-TX-19, FR-TX-20 |

**Main Flow**

1. The Account Owner supplies the card, the purchase total, the installment count, the purchase date, a category and optionally a counterparty.
2. The system validates the count is at least two and the total is greater than zero.
3. The system divides the total by the count, rounding each installment to the currency's minor unit.
4. The system assigns the rounding remainder to the first installment, so the parts sum to the total exactly.
5. The system creates one transaction per installment, each assigned to a successive billing cycle per UC-20.
6. The system returns the plan with its installments.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The installment count is less than two | `400 Bad Request`; a single charge is an ordinary transaction |
| AF-02 | The total is zero or negative | `400 Bad Request` |
| AF-03 | The total does not divide evenly by the count | The remainder lands on the first installment; the sum still equals the total exactly |
| AF-04 | An earlier installment's cycle is already settled | That installment attaches to the next open statement, marked late-arriving; later installments follow their own cycles |
| AF-05 | The purchase is in a foreign currency | Each installment records the original amount, currency and applied rate |
| AF-06 | The plan is deleted | Every installment is deleted with it; installments are never deleted individually |

---

### UC-37: Define a Recurring Transaction

| Field | Value |
| --- | --- |
| **ID** | UC-37 |
| **Name** | Define a Recurring Transaction |
| **Actors** | Account Owner |
| **Description** | Describe a commitment that repeats — salary, rent, a subscription — as a rule rather than as a movement |
| **Preconditions** | The request is authenticated; the named account or card and category are live and theirs |
| **Postconditions** | A rule exists; no transaction is created by defining it, and its future occurrences feed projections only |
| **Requirements** | FR-TX-21, FR-TX-23 |

**Main Flow**

1. The Account Owner supplies a frequency, a start date, an optional end date, and the template fields each occurrence will carry.
2. The system validates the end date, if given, is not before the start date.
3. The system validates the template's account or card and category are theirs and live.
4. The system creates the rule and creates no transaction.
5. The system returns the rule and the dates its next occurrences fall on.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The end date precedes the start date | `400 Bad Request` |
| AF-02 | The frequency is not one of the supported values | `400 Bad Request` naming the supported set |
| AF-03 | The start date is in the past | Accepted; occurrences from the start date onward are materialized on the next run of UC-38 |
| AF-04 | A monthly rule starts on a day later months do not have | The last day of the shorter month is used |
| AF-05 | The caller expects a balance to change | No balance changes; unmaterialized occurrences exist only inside projections |

---

### UC-38: Materialize Recurring Occurrences

| Field | Value |
| --- | --- |
| **ID** | UC-38 |
| **Name** | Materialize Recurring Occurrences |
| **Actors** | Job Runner, Account Owner |
| **Description** | Turn a rule's due occurrences into real transactions, without ever producing the same one twice |
| **Preconditions** | At least one rule has an occurrence due on or before today |
| **Postconditions** | Each due occurrence exists exactly once as a transaction, and the rule records how far it has been materialized |
| **Requirements** | FR-TX-22 |

**Main Flow**

1. The run is triggered on its schedule, or requested by an Account Owner.
2. The system finds each live rule with occurrences due since it was last materialized.
3. The system creates one transaction per due occurrence, from the rule's template.
4. The system advances each rule's last-materialized marker.
5. The system reports how many occurrences were created, per rule.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The run executes twice for the same period | No duplicate occurrence is created; the marker makes the operation idempotent |
| AF-02 | A rule's end date has passed | It produces no further occurrences and is reported as complete |
| AF-03 | A rule's template names an account or category that has since been deleted | That rule is skipped, reported with the reason, and does not stop the other rules |
| AF-04 | Materialization of one occurrence fails | The remaining occurrences and rules still process; the failure is reported per rule |
| AF-05 | A materialized occurrence duplicates a transaction already imported from a bank | The occurrence is created and flagged as a possible duplicate for the user to resolve, rather than silently skipped |

---

### UC-39: Update a Recurring Transaction

| Field | Value |
| --- | --- |
| **ID** | UC-39 |
| **Name** | Update a Recurring Transaction |
| **Actors** | Account Owner |
| **Description** | Change a commitment going forward, without rewriting what already happened |
| **Preconditions** | The request is authenticated; the rule exists and is theirs |
| **Postconditions** | Future occurrences follow the new definition; already-materialized occurrences are unchanged |
| **Requirements** | FR-TX-24 |

**Main Flow**

1. The Account Owner changes the rule's amount, frequency, end date, category or other template fields.
2. The system validates the change as at definition.
3. The system applies it to the rule.
4. The system leaves every already-materialized transaction exactly as recorded.
5. The system returns the rule and the dates its next occurrences now fall on.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The caller expects past occurrences to change | They do not; the response states that the change applies from the next occurrence |
| AF-02 | The new end date precedes the last materialized occurrence | Accepted; the rule stops producing, and the already-materialized occurrences stay |
| AF-03 | The rule is deleted | It produces no further occurrences; the transactions it already produced are untouched |

---

### UC-40: Reconcile a Transaction

| Field | Value |
| --- | --- |
| **ID** | UC-40 |
| **Name** | Reconcile a Transaction |
| **Actors** | Account Owner |
| **Description** | Confirm that a recorded movement corresponds to what the institution actually reported |
| **Preconditions** | The request is authenticated; both the transaction and the imported record are theirs |
| **Postconditions** | The transaction is marked reconciled and records which imported record matched it |
| **Requirements** | FR-TX-25 |

**Main Flow**

1. The Account Owner matches a manually recorded transaction to an imported record, or accepts a match the system proposed.
2. The system validates both belong to them, and that the record is not already matched to another transaction.
3. The system marks the transaction reconciled and stores the link.
4. The system returns the transaction with its reconciliation state.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The imported record is already linked to another transaction | `409 Conflict` naming the other transaction |
| AF-02 | The amounts or dates differ beyond the configured tolerance | The match is accepted but flagged as a discrepancy, with both figures reported |
| AF-03 | The transaction is already reconciled | `409 Conflict`; unreconcile first |
| AF-04 | The transaction is unreconciled | The link is removed and the record becomes available to match again |

---

### UC-41: Create a Category

| Field | Value |
| --- | --- |
| **ID** | UC-41 |
| **Name** | Create a Category |
| **Actors** | Account Owner |
| **Description** | Add a classification, optionally nested under an existing one |
| **Preconditions** | The request is authenticated; any parent named is live and theirs |
| **Postconditions** | The category exists in the acting user's tree |
| **Requirements** | FR-CT-01, FR-CT-02, FR-CT-03 |

**Main Flow**

1. The Account Owner supplies a name and optionally a parent category.
2. The system validates the parent is theirs and live.
3. The system validates the name does not duplicate a live sibling under that parent.
4. The system validates the placement creates no cycle.
5. The system creates the category and returns it.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The name duplicates a live sibling | `409 Conflict`; the same name under a different parent is fine |
| AF-02 | The parent belongs to another user | `404 Not Found` |
| AF-03 | The placement would create a cycle | `400 Bad Request` |
| AF-04 | No parent is given | A root category is created |

---

### UC-42: View the Category Tree

| Field | Value |
| --- | --- |
| **ID** | UC-42 |
| **Name** | View the Category Tree |
| **Actors** | Account Owner |
| **Description** | Retrieve the classification hierarchy a client renders and a user picks from |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-CT-04 |

**Main Flow**

1. The Account Owner requests their categories.
2. The system returns them as a tree, each node carrying its children.
3. The system excludes soft-deleted categories unless they are explicitly requested.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The user has no categories | An empty tree is returned, and the system offers to seed a default set |
| AF-02 | Usage counts are requested | Each node carries the number of live transactions classified by it, and by its descendants |
| AF-03 | A single category is requested by identifier and matches none of theirs | `404 Not Found` |

---

### UC-43: Update a Category

| Field | Value |
| --- | --- |
| **ID** | UC-43 |
| **Name** | Update a Category |
| **Actors** | Account Owner |
| **Description** | Rename a category, or move it within the tree |
| **Preconditions** | The request is authenticated; the category exists, is live and is theirs |
| **Postconditions** | The category reflects the change and the tree remains acyclic |
| **Requirements** | FR-CT-05, FR-CT-03 |

**Main Flow**

1. The Account Owner supplies a new name or a new parent.
2. The system validates the new parent is theirs and live, and that the move creates no cycle.
3. The system validates the name does not duplicate a live sibling under the new parent.
4. The system applies the change; transactions classified by the category keep their classification.
5. The system returns the updated category.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The new parent is the category itself, or one of its own descendants | `400 Bad Request`; a cycle is refused |
| AF-02 | The new name duplicates a live sibling | `409 Conflict` |
| AF-03 | The category is moved to the root | Accepted; the parent is cleared |
| AF-04 | The category is soft-deleted | `404 Not Found` |

---

### UC-44: Reassign Transactions Between Categories

| Field | Value |
| --- | --- |
| **ID** | UC-44 |
| **Name** | Reassign Transactions Between Categories |
| **Actors** | Account Owner |
| **Description** | Move every transaction of one category to another, in one operation — the prerequisite for retiring a category |
| **Preconditions** | The request is authenticated; both categories are live and theirs |
| **Postconditions** | No live transaction is classified by the source category any longer |
| **Requirements** | FR-CT-06 |

**Main Flow**

1. The Account Owner names a source category and a target category.
2. The system validates both are theirs, live, and different.
3. The system reassigns every live transaction from the source to the target in one atomic operation.
4. The system reports how many transactions were reassigned.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Source and target are the same category | `400 Bad Request` |
| AF-02 | Either category belongs to another user | `404 Not Found` |
| AF-03 | The source has no transactions | The operation succeeds, reporting zero |
| AF-04 | Descendants of the source are included in the request | Their transactions are reassigned too, and the count says so |
| AF-05 | The reassignment fails partway | Nothing is committed; no transaction is left half-moved |

---

### UC-45: Delete a Category

| Field | Value |
| --- | --- |
| **ID** | UC-45 |
| **Name** | Delete a Category |
| **Actors** | Account Owner |
| **Description** | Retire a classification, refusing to strand the transactions that depend on it |
| **Preconditions** | The request is authenticated; the category exists and is theirs |
| **Postconditions** | The category is soft-deleted, or removed from a soft-deleted state with nothing left referencing it |
| **Requirements** | FR-CT-07, FR-CT-12 |

**Main Flow**

1. The Account Owner deletes the category.
2. The system soft-deletes it; existing transactions keep their classification and continue to report under it.
3. The system removes it from the pickable set for new transactions.
4. The Account Owner may restore it, or hard-delete it once nothing live references it.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A hard delete is requested while live transactions reference the category | `409 Conflict` naming the count; reassign them first (UC-44) |
| AF-02 | The category has live child categories | They are soft-deleted with it, and restored with it |
| AF-03 | A hard delete is requested for a live category | `409 Conflict`; soft-delete first |
| AF-04 | A live budget covers the category | The soft delete proceeds and the budget is reported as covering a deleted category |

---

### UC-46: Manage Tags

| Field | Value |
| --- | --- |
| **ID** | UC-46 |
| **Name** | Manage Tags |
| **Actors** | Account Owner |
| **Description** | Create, list, rename and delete free-form labels, and attach them to transactions |
| **Preconditions** | The request is authenticated |
| **Postconditions** | The tag set reflects the request; attachments to transactions reflect the request |
| **Requirements** | FR-CT-08, FR-CT-09 |

**Main Flow**

1. The Account Owner creates a tag with a name, lists their tags, renames one, or deletes one.
2. The system validates the name is unique among their live tags.
3. The Account Owner attaches a tag to a transaction, or detaches it.
4. The system validates both the tag and the transaction are theirs and live.
5. The system applies the change and returns the result.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The name duplicates a live tag | `409 Conflict` |
| AF-02 | The tag or transaction belongs to another user | `404 Not Found` |
| AF-03 | The tag is already attached to the transaction | The request is idempotent; no duplicate attachment is created |
| AF-04 | A tag is deleted while attached to transactions | The attachments are removed and the count is reported |
| AF-05 | More tags are attached than the configured maximum per transaction | `400 Bad Request` stating the maximum |

---

### UC-47: Manage Counterparties

| Field | Value |
| --- | --- |
| **ID** | UC-47 |
| **Name** | Manage Counterparties |
| **Actors** | Account Owner |
| **Description** | Maintain the merchants and payees transactions are attributed to, and reuse what a past transaction learned about them |
| **Preconditions** | The request is authenticated |
| **Postconditions** | The counterparty set reflects the request; a suggestion draws only on the acting user's own history |
| **Requirements** | FR-CT-10, FR-CT-11 |

**Main Flow**

1. The Account Owner creates, lists, renames or deletes a counterparty.
2. The system normalizes an incoming name and matches it to an existing counterparty before creating a new one.
3. The Account Owner requests a category suggestion for a counterparty.
4. The system returns the category most recently used for that counterparty by that user.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The normalized name matches an existing counterparty | The existing one is reused; no duplicate is created |
| AF-02 | Two counterparties are merged | Their transactions are reattributed to the surviving one, and the count is reported |
| AF-03 | No prior transaction exists for the counterparty | No suggestion is returned, and the response says so rather than guessing |
| AF-04 | The counterparty belongs to another user | `404 Not Found` |

---

### UC-48: Define a Budget

| Field | Value |
| --- | --- |
| **ID** | UC-48 |
| **Name** | Define a Budget |
| **Actors** | Account Owner |
| **Description** | Set a spending ceiling over one or more categories for a repeating period |
| **Preconditions** | The request is authenticated; every category named is live and theirs |
| **Postconditions** | The budget exists and its consumption can be reported for any period it covers |
| **Requirements** | FR-PL-01 |

**Main Flow**

1. The Account Owner supplies an amount, a currency, a period type and start, and the categories the budget covers.
2. The system validates the amount is greater than zero and every category is theirs and live.
3. The system creates the budget.
4. The system returns it with the current period's consumption.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The amount is zero or negative | `400 Bad Request` |
| AF-02 | A category belongs to another user | `404 Not Found` |
| AF-03 | No category is named | `400 Bad Request`; a budget over nothing has no meaning |
| AF-04 | A category is also covered by another budget | Accepted; overlapping budgets are a legitimate way to view the same spending twice |
| AF-05 | Child categories of a named category exist | They are included by default, and the request may opt out |

---

### UC-49: Track Budget Consumption

| Field | Value |
| --- | --- |
| **ID** | UC-49 |
| **Name** | Track Budget Consumption |
| **Actors** | Account Owner |
| **Description** | Report what has been spent against a budget in a period, and whether it has been exceeded |
| **Preconditions** | The request is authenticated; the budget exists and is theirs |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-PL-02, FR-PL-03, FR-PL-04 |

**Main Flow**

1. The Account Owner requests a budget's consumption, optionally for a past period.
2. The system totals the live expense transactions in the budget's categories over that period.
3. The system excludes transfers and soft-deleted transactions from the total.
4. The system returns the amount spent, the ceiling, the remainder, and whether it has been exceeded and by how much.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Spending exceeds the ceiling | The overage is reported as a positive figure alongside a remainder of zero |
| AF-02 | The period contains no matching transactions | Zero spent, the whole ceiling remaining |
| AF-03 | Spending spans several currencies | Each is converted to the budget's currency per UC-10, with the rates reported |
| AF-04 | The period requested precedes the budget's start | An empty result is returned with the reason, not an error |
| AF-05 | An installment charge falls in the period | Only that period's installment counts, not the whole purchase |

---

### UC-50: Define a Goal

| Field | Value |
| --- | --- |
| **ID** | UC-50 |
| **Name** | Define a Goal |
| **Actors** | Account Owner |
| **Description** | Set a savings target with a date and the accounts that count toward it |
| **Preconditions** | The request is authenticated; every account named is live and theirs |
| **Postconditions** | The goal exists and its progress can be reported from actual balances |
| **Requirements** | FR-PL-05 |

**Main Flow**

1. The Account Owner supplies a name, target amount, currency, target date and the accounts or investments that count toward it.
2. The system validates the amount is greater than zero and the date is in the future.
3. The system validates every named account or investment is theirs and live.
4. The system creates the goal and returns it with its current progress.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The target amount is zero or negative | `400 Bad Request` |
| AF-02 | The target date is in the past | `400 Bad Request` |
| AF-03 | An account belongs to another user | `404 Not Found` |
| AF-04 | No account is named | `400 Bad Request`; progress must be measurable against something |

---

### UC-51: Track Goal Progress

| Field | Value |
| --- | --- |
| **ID** | UC-51 |
| **Name** | Track Goal Progress |
| **Actors** | Account Owner |
| **Description** | Report how far a savings target has come, from what is actually in the linked accounts |
| **Preconditions** | The request is authenticated; the goal exists and is theirs |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-PL-06 |

**Main Flow**

1. The Account Owner requests a goal's progress.
2. The system computes the current balance of each linked account and the position of each linked investment.
3. The system converts each to the goal's currency where they differ, per UC-10.
4. The system returns the total, the target, the proportion reached, and the days remaining.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The target has been reached or exceeded | The proportion is reported as at or above one, and the goal is marked reached |
| AF-02 | The target date has passed without the target being reached | The shortfall and the elapsed date are both reported; nothing is deleted |
| AF-03 | A linked account has been soft-deleted | It contributes nothing and is listed as excluded, with the reason |
| AF-04 | The linked balances are negative overall | The progress is reported as zero rather than as a negative proportion |

---

### UC-52: Delete and Restore a Record

| Field | Value |
| --- | --- |
| **ID** | UC-52 |
| **Name** | Delete and Restore a Record |
| **Actors** | Account Owner |
| **Description** | The two-stage deletion every user-owned entity follows, and the restore that reverses its first stage |
| **Preconditions** | The request is authenticated; the record exists and is theirs |
| **Postconditions** | The record is soft-deleted and excluded from every figure, restored to live, or physically removed from a soft-deleted state |
| **Requirements** | FR-RL-01, FR-RL-02, FR-RL-03, FR-RL-04, FR-RL-05, FR-RL-10, FR-CT-12, FR-PL-07, FR-IV-08, FR-CC-14 |

**Main Flow**

1. The Account Owner deletes a record of any user-owned kind.
2. The system marks it deleted and cascades that mark to the dependents its kind defines.
3. The system excludes it from balances, aggregates, projections, budget figures and exports, while keeping it retrievable and listable on request.
4. The Account Owner restores it, reversing exactly the cascade the deletion performed, or hard-deletes it.
5. On a hard delete, the system removes the rows, and any stored object they referenced, permanently.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A hard delete is requested for a live record | `409 Conflict`; there is no single-step path from live to gone |
| AF-02 | A hard delete is requested while a live record still references the target | `409 Conflict` naming what references it; the deletion never cascades into a live record |
| AF-03 | A restore is requested for a record that was never deleted | `409 Conflict` |
| AF-04 | A dependent was soft-deleted before its parent was | It stays deleted when the parent is restored |
| AF-05 | The record is hard-deleted | Its audit entries and any imported records survive it, permanently |
| AF-06 | The record belongs to another user | `404 Not Found` |

---

### UC-53: Read the Audit Trail

| Field | Value |
| --- | --- |
| **ID** | UC-53 |
| **Name** | Read the Audit Trail |
| **Actors** | Account Owner |
| **Description** | Answer "what happened to this record, and who did it" from an append-only history |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only, and the trail cannot be modified through any operation |
| **Requirements** | FR-RL-06, FR-RL-07, FR-RL-08, FR-RL-09 |

**Main Flow**

1. The Account Owner requests audit entries, optionally filtered by entity, operation, outcome or period.
2. The system restricts the result to entries concerning their own records.
3. The system returns each entry's operation, target, outcome, reason and timestamp.
4. The system exposes no operation that edits or removes an entry.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Entries are requested for a record that has been hard-deleted | They are returned; the entries outlive the record |
| AF-02 | Entries concerning another user's records are requested | They are excluded; the result is empty rather than forbidden |
| AF-03 | A refused write is looked for | It is present — refusals are audited exactly as successes are — with the reason drawn from the system's own messages |
| AF-04 | A deletion or edit of an entry is attempted | `405 Method Not Allowed`; no such operation exists |

---

### UC-54: Discover Available Data Sources

| Field | Value |
| --- | --- |
| **ID** | UC-54 |
| **Name** | Discover Available Data Sources |
| **Actors** | Account Owner |
| **Description** | Learn which ingestion sources this deployment offers, so the client can present them without hard-coding a list |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-IM-01, FR-IM-02 |

**Main Flow**

1. The Account Owner requests the available sources.
2. The system returns every registered implementation of the ingestion contract, with its kind, its display name and what it requires to run.
3. The system includes, for file-based sources, the supported layouts and formats.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A source is registered but not configured in this deployment | It is listed as unavailable, with the reason, rather than hidden |
| AF-02 | A new source implementation is registered | It appears in this list with no change to the endpoint, the client, or any existing source |
| AF-03 | The installation is offline | Network-backed sources are listed as unavailable; file-based sources remain usable |

---

### UC-55: Connect an Institution through Pluggy

| Field | Value |
| --- | --- |
| **ID** | UC-55 |
| **Name** | Connect an Institution through Pluggy |
| **Actors** | Account Owner, Pluggy |
| **Description** | Establish an open-banking link, holding a reference to it and never a bank credential |
| **Preconditions** | The request is authenticated; the aggregator is configured; the user has completed the aggregator's own authorization; a current `external-data-processing` consent exists (UC-80) |
| **Postconditions** | A connection exists, holding only the aggregator's connection reference and access token |
| **Requirements** | FR-IM-12, FR-IM-13, FR-ID-40 |

**Main Flow**

1. The Account Owner completes the aggregator's authorization in the client and supplies the resulting connection reference.
2. The system validates the reference against the aggregator.
3. The system stores the reference and the access token, encrypted at rest.
4. The system stores no bank username, password, token or second factor of any kind.
5. The system returns the connection with its status and the institution it reaches.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The reference is not valid at the aggregator | `400 Bad Request`; no connection is created |
| AF-02 | A connection already exists for that reference and user | `409 Conflict`; the existing one is returned |
| AF-03 | The request carries anything resembling a bank credential | It is rejected and never persisted or logged |
| AF-04 | The aggregator is unreachable | `503` for this operation only, with the reason; nothing else in the API is affected |
| AF-05 | The aggregator is not configured in this deployment | `404 Not Found` — the source is not available here |
| AF-06 | The current external-processing consent is absent | `403 Forbidden`, naming `external-data-processing`; Pluggy is not called |

---

### UC-56: Synchronize from a Connection

| Field | Value |
| --- | --- |
| **ID** | UC-56 |
| **Name** | Synchronize from a Connection |
| **Actors** | Account Owner, Job Runner, Pluggy |
| **Description** | Pull accounts, cards and transactions from an institution without blocking the caller |
| **Preconditions** | The request is authenticated; the connection is active and theirs |
| **Postconditions** | A job exists and, once it completes, new records are imported and duplicates are not |
| **Requirements** | FR-IM-03, FR-IM-14, FR-IM-09, FR-IM-10 |

**Main Flow**

1. The Account Owner requests a synchronization, optionally for a period.
2. The system persists the request as a job and returns its identifier immediately, without doing the work on the request thread.
3. The Job Runner fetches the accounts, cards and transactions from the aggregator.
4. The system stores each fetched entry as an imported record, exactly as received.
5. The system creates a transaction for each entry that is not a duplicate, linked to its record and marked as coming from this source.
6. The job completes and reports the imported, duplicate and rejected counts.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | An entry matches a live transaction on account, date, amount and the source's own identifier | It is recorded as a duplicate and no transaction is created |
| AF-02 | The connection needs reauthentication | The job fails with that reason and the connection is marked accordingly (UC-57) |
| AF-03 | The aggregator returns an account Fortuna does not yet track | A financial account or card is created for it, and the response says so |
| AF-04 | An entry cannot be mapped to any account | The row is rejected with a reason and the remaining rows still import |
| AF-05 | A synchronization is already running for the connection | `409 Conflict`; the running job's identifier is returned |
| AF-06 | The aggregator's rate limit is reached | The job backs off and resumes rather than failing |

---

### UC-57: Reauthenticate a Connection

| Field | Value |
| --- | --- |
| **ID** | UC-57 |
| **Name** | Reauthenticate a Connection |
| **Actors** | Account Owner, Pluggy |
| **Description** | Restore a link the institution has invalidated, without losing anything already imported |
| **Preconditions** | The request is authenticated; the connection is theirs and requires reauthentication |
| **Postconditions** | The connection is active again; every previously imported record is untouched |
| **Requirements** | FR-IM-15 |

**Main Flow**

1. The system marks a connection as requiring reauthentication when the aggregator reports its authorization is no longer valid.
2. The system surfaces that state on the connection and on any job that failed for it.
3. The Account Owner completes the aggregator's authorization again and supplies the new reference.
4. The system replaces the stored token and returns the connection to active.
5. The system leaves every imported record and derived transaction exactly as it was.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A synchronization is requested while the connection needs reauthentication | It is refused with that reason, rather than failing obscurely inside a job |
| AF-02 | The new reference is not valid | `400 Bad Request`; the connection stays in the reauthentication state |
| AF-03 | The connection has been revoked | `409 Conflict`; a revoked connection is not reauthenticated, it is replaced |

---

### UC-58: Revoke a Connection

| Field | Value |
| --- | --- |
| **ID** | UC-58 |
| **Name** | Revoke a Connection |
| **Actors** | Account Owner |
| **Description** | Cut an institution link permanently, keeping everything it already brought in |
| **Preconditions** | The request is authenticated; the connection is theirs |
| **Postconditions** | The connection is revoked, no further synchronization runs for it, and every imported record remains |
| **Requirements** | FR-IM-16, FR-IM-23 |

**Main Flow**

1. The Account Owner revokes the connection.
2. The system moves it to revoked and discards the stored access token.
3. The system stops accepting synchronization requests for it.
4. The system leaves every imported record and derived transaction in place.
5. The system records the revocation in the audit trail.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A synchronization is running when the revocation arrives | The running job is stopped and reported as stopped by revocation; what it already imported stays |
| AF-02 | A synchronization is requested afterwards | `409 Conflict`; the connection is revoked |
| AF-03 | The user expects the imported data to be removed | It is not; the response states that revoking is not deleting, and points at the deletion use cases |
| AF-04 | The connection is already revoked | The request is idempotent |

---

### UC-59: Import Transactions from an Excel Workbook

| Field | Value |
| --- | --- |
| **ID** | UC-59 |
| **Name** | Import Transactions from an Excel Workbook |
| **Actors** | Account Owner, Job Runner |
| **Description** | Bring in a spreadsheet of transactions under a caller-declared column mapping |
| **Preconditions** | The request is authenticated; the target account or card is live and theirs |
| **Postconditions** | A job exists; each row becomes an imported record and, unless it is a duplicate or rejected, a transaction |
| **Requirements** | FR-IM-17, FR-IM-07, FR-IM-09, FR-IM-11 |

**Main Flow**

1. The Account Owner uploads a workbook, names the target account or card, and declares which column carries which field.
2. The system validates the file, the mapping and the target, then persists the request as a job and returns its identifier.
3. The Job Runner reads each row, stores it as an imported record exactly as read, and applies the mapping.
4. The system creates a transaction for each row that is neither a duplicate nor rejected.
5. The job completes and reports the imported, duplicate and rejected counts.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A row's date or amount cannot be parsed | That row is rejected with the reason; the remaining rows still import |
| AF-02 | A row matches an existing live transaction | It is recorded as a duplicate; no transaction is created |
| AF-03 | The declared mapping omits a required field | `400 Bad Request` naming it; nothing is imported |
| AF-04 | The file is not a readable workbook, or exceeds the configured size | `400 Bad Request`; nothing is imported |
| AF-05 | A row names a category that does not exist | The category is created for the acting user, or the row is left uncategorized under a default, per the request's option |
| AF-06 | The same workbook is imported twice | The second import creates no duplicate transaction |

---

### UC-60: Import a Nubank Credit Card Invoice PDF

| Field | Value |
| --- | --- |
| **ID** | UC-60 |
| **Name** | Import a Nubank Credit Card Invoice PDF |
| **Actors** | Account Owner, Job Runner |
| **Description** | Read a credit card invoice PDF into a statement and its charges, recognizing the layout without being told which it is |
| **Preconditions** | The request is authenticated; the target card is live and theirs |
| **Postconditions** | A statement exists for the invoice's period with its summary figures, and each parsed line is an imported record and, unless duplicate, a transaction |
| **Requirements** | FR-IM-18, FR-IM-19, FR-IM-20, FR-IM-24, FR-IM-25, FR-IM-26, FR-IM-27, FR-IM-28, FR-IM-29, FR-IM-30, FR-IM-31, FR-IM-32, FR-IM-33, FR-IM-34, FR-IM-35, FR-IM-36, FR-IM-37, FR-IM-38 |

**Main Flow**

1. The Account Owner uploads the invoice and names the target credit card.
2. The system persists the request as a job and returns its identifier.
3. The Job Runner identifies the layout from the document's own content, without the caller declaring it.
4. The system reads the invoice's due date, issue date and billing period, and creates or matches the statement for that period.
5. The system reads the summary section: previous balance, payments received, purchase total, international transaction tax and amount due.
6. The system parses each transaction line into a date, an optional masked card number, a description and a signed amount — inferring the year from the billing period, reading Brazilian number formatting, and accepting either minus character as negative.
7. The system resolves the special line forms: installment markers, foreign-currency purchases with their original amount and stated rate, tax lines and their reversals, reversals of purchases, credit adjustments, and the payments section.
8. The system discards the per-cardholder subtotals, the repeated page headers and the regulatory notices.
9. The system asserts the parsed lines reconcile to the invoice's stated amount due.
10. The system stores each line as an imported record and creates a transaction for each non-duplicate, assigning it to the statement.
11. The job completes and reports the counts and the reconciliation result.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The layout is not recognized | The job fails with a reason naming the supported layouts; nothing is imported |
| AF-02 | The parsed lines do not reconcile to the stated amount due | The job fails and imports nothing; the discrepancy and both figures are reported |
| AF-03 | The billing period spans a year boundary | The year of each line is resolved from the period, not from the invoice date |
| AF-04 | A line carries the Unicode minus sign rather than an ASCII hyphen | It is read as negative; both characters are accepted |
| AF-05 | A description carries an installment marker | The transaction is recorded as that installment of a plan, and matched to an existing plan when its earlier installments are already present |
| AF-06 | A purchase is in a foreign currency | The original amount, original currency and the rate stated on the invoice are all recorded alongside the billed amount |
| AF-07 | A tax line names a purchase that is not in this invoice | It is imported as a standalone charge and flagged as unmatched, rather than rejected |
| AF-08 | The statement for the period is already settled | The invoice's lines import as late-arriving against the next open statement, and the settled statement is not altered |
| AF-09 | The same invoice is imported twice | The second import creates no duplicate transaction, and reports every line as a duplicate |
| AF-10 | The PDF carries no text layer | The job fails with that reason; no character recognition is attempted |
| AF-11 | The uploaded file exceeds the configured maximum size | `400 Bad Request`; nothing is imported |

---

### UC-61: Monitor an Import Job

| Field | Value |
| --- | --- |
| **ID** | UC-61 |
| **Name** | Monitor an Import Job |
| **Actors** | Account Owner |
| **Description** | Watch an accepted job through to its outcome, row by row |
| **Preconditions** | The request is authenticated; the job is theirs |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-IM-04, FR-IM-05, FR-IM-06 |

**Main Flow**

1. The Account Owner requests a job by its identifier, or lists their jobs.
2. The system returns its state, its progress, and its imported, duplicate and rejected counts.
3. The Account Owner requests the per-row outcomes.
4. The system returns each row with its outcome and, for a rejection, its reason.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The job belongs to another user | `404 Not Found` |
| AF-02 | The job is still running | The current progress is returned; the request does not wait for completion |
| AF-03 | The job failed | The failure reason is returned, drawn from the system's own messages, never from file content |
| AF-04 | Some rows were rejected and others imported | Both are reported; a rejection never rolled back the rows around it |

---

### UC-62: Retry a Failed Import Job

| Field | Value |
| --- | --- |
| **ID** | UC-62 |
| **Name** | Retry a Failed Import Job |
| **Actors** | Account Owner, Job Runner |
| **Description** | Run a failed job again once its cause is fixed, without importing anything twice |
| **Preconditions** | The request is authenticated; the job is theirs and failed |
| **Postconditions** | A new attempt runs and imports only what the earlier attempt did not |
| **Requirements** | FR-IM-21, FR-IM-22 |

**Main Flow**

1. The Account Owner retries the failed job.
2. The system queues a new attempt against the same source and period.
3. The Job Runner processes the rows, treating anything the earlier attempt already imported as a duplicate.
4. The job completes and reports what the retry added.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The job did not fail | `409 Conflict`; only a failed job is retried |
| AF-02 | The process restarted while jobs were pending or running | Those jobs are re-queued automatically at startup, with no user action |
| AF-03 | The retry fails for the same reason | It fails again with the same reason recorded; nothing is imported twice |
| AF-04 | The source file of a file-based job is no longer retained | The retry is refused with that reason and the file must be uploaded again |

---

### UC-63: Review Imported Records

| Field | Value |
| --- | --- |
| **ID** | UC-63 |
| **Name** | Review Imported Records |
| **Actors** | Account Owner |
| **Description** | Read the raw evidence an import worked from, to answer why a transaction looks the way it does |
| **Preconditions** | The request is authenticated; the job is theirs |
| **Postconditions** | None; imported records are immutable and no operation modifies them |
| **Requirements** | FR-IM-07, FR-IM-08 |

**Main Flow**

1. The Account Owner requests the records a job produced.
2. The system returns each one exactly as it was received, with its outcome and the transaction it produced, if any.
3. The system exposes no operation that edits or deletes a record.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | An edit or deletion of a record is attempted | `405 Method Not Allowed`; corrections are made on the derived transaction (UC-32) |
| AF-02 | The transaction a record produced has since been deleted | The record is returned, marked as having no live derived transaction |
| AF-03 | The job belongs to another user | `404 Not Found` |

---

### UC-64: Attach a Document to a Transaction

| Field | Value |
| --- | --- |
| **ID** | UC-64 |
| **Name** | Attach a Document to a Transaction |
| **Actors** | Account Owner |
| **Description** | File a receipt or document as evidence for a movement, in whichever store this deployment uses |
| **Preconditions** | The request is authenticated; the transaction is live and theirs |
| **Postconditions** | The file is stored in the active backing and the attachment references it |
| **Requirements** | FR-AT-01, FR-AT-02, FR-AT-03, FR-AT-04, FR-AT-05, FR-AT-06, FR-AT-07, FR-AT-10 |

**Main Flow**

1. The Account Owner uploads a file against a transaction.
2. The system validates the transaction is theirs and live, and that the file is within the configured size and allowed content types.
3. The system writes the content through the storage abstraction to whichever backing configuration selects — a filesystem directory, or an S3-compatible object store.
4. The system records the attachment with the file name, content type, size and the opaque storage key.
5. The system returns the attachment, and writes no part of the content to a log.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The file exceeds the configured maximum size | `400 Bad Request` stating the maximum; nothing is stored |
| AF-02 | The content type is not in the allowed set | `400 Bad Request` naming the allowed set |
| AF-03 | The transaction belongs to another user | `404 Not Found` |
| AF-04 | The storage backing is unreachable | `503` for this operation, with the reason; the attachment row is not created, so no record points at a missing object |
| AF-05 | The object is written but the row fails to persist | The object is removed, so the store does not accumulate orphans |
| AF-06 | A different storage backing is configured later | Existing attachments keep their keys and are read from the backing that holds them; new ones go to the newly configured store |

---

### UC-65: Download an Attachment

| Field | Value |
| --- | --- |
| **ID** | UC-65 |
| **Name** | Download an Attachment |
| **Actors** | Account Owner |
| **Description** | Retrieve a filed document, and only for the user whose transaction it evidences |
| **Preconditions** | The request is authenticated; the attachment's transaction is theirs |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-AT-08 |

**Main Flow**

1. The Account Owner requests an attachment by its identifier.
2. The system verifies the transaction it is filed against belongs to them.
3. The system reads the content from the storage backing by its key.
4. The system returns the content with its original file name and content type.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The attachment belongs to another user's transaction | `404 Not Found` |
| AF-02 | The attachment is soft-deleted | `404 Not Found` by default; restoring it makes it retrievable again |
| AF-03 | The stored object is missing from the backing | `404 Not Found` with the discrepancy recorded in the audit trail |
| AF-04 | The storage backing is unreachable | `503` for this operation only |

---

### UC-66: Delete an Attachment

| Field | Value |
| --- | --- |
| **ID** | UC-66 |
| **Name** | Delete an Attachment |
| **Actors** | Account Owner |
| **Description** | Remove a filed document, and remove the stored object only when the removal is final |
| **Preconditions** | The request is authenticated; the attachment is theirs |
| **Postconditions** | The attachment is soft-deleted with its object intact, or hard-deleted with its object removed |
| **Requirements** | FR-AT-09 |

**Main Flow**

1. The Account Owner deletes the attachment.
2. The system soft-deletes it and leaves the stored object in place, so a restore is possible.
3. The Account Owner hard-deletes it from that state.
4. The system removes the row and then the stored object, permanently.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A hard delete is requested for a live attachment | `409 Conflict`; soft-delete first |
| AF-02 | The object cannot be removed from the backing | The row is retained and the operation reported as failed, so no row-less object is left untracked |
| AF-03 | The transaction it evidences is deleted | The attachment is soft-deleted with it, and restored with it |
| AF-04 | The transaction it evidences is hard-deleted | Its attachments are hard-deleted with it, objects included |

---

### UC-67: Query Records as a Table

| Field | Value |
| --- | --- |
| **ID** | UC-67 |
| **Name** | Query Records as a Table |
| **Actors** | Account Owner |
| **Description** | Retrieve any record set in the shape a spreadsheet grid renders — chosen columns, filtered, sorted, paginated |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-RP-01 |

**Main Flow**

1. The Account Owner names a record set, the columns wanted, and the filter, sort and page.
2. The system restricts the query to their own records and excludes soft-deleted ones.
3. The system returns the rows, the column definitions with their types, the total count, and the totals of the numeric columns.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | An unknown record set, column, filter or sort field is named | `400 Bad Request` naming it |
| AF-02 | The page size exceeds the configured maximum | It is clamped, and the applied value is reported |
| AF-03 | The result spans several currencies | Numeric totals are returned per currency unless a display currency is requested |
| AF-04 | The result is empty | An empty page with its column definitions is returned, so the grid still renders |

---

### UC-68: Aggregate Transactions for a Chart

| Field | Value |
| --- | --- |
| **ID** | UC-68 |
| **Name** | Aggregate Transactions for a Chart |
| **Actors** | Account Owner |
| **Description** | Produce the buckets a chart is drawn from, each carrying what a click on it should resolve to |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-RP-02, FR-RP-03, FR-RP-04, FR-RP-05, FR-RP-07, FR-RP-08, FR-RP-11 |

**Main Flow**

1. The Account Owner names a dimension — period, category, account, card, counterparty or tag — a period granularity where relevant, and any filters.
2. The system restricts the query to their live transactions and excludes soft-deleted ones.
3. The system excludes transfers from income and expense figures.
4. The system totals each bucket in exact decimal arithmetic.
5. The system returns each bucket with its label, its total, its share, and the drill-down key that identifies the records behind it.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Aggregation is by category and a rollup is requested | Child categories are folded into their parent, and each parent bucket's drill-down key covers the subtree |
| AF-02 | A period contains no transactions | The bucket is returned with a total of zero, so a chart's axis has no gaps |
| AF-03 | The transactions span several currencies | Each bucket is converted to the display currency per UC-10, and the rates used are reported alongside |
| AF-04 | The requested range exceeds the configured maximum span | `400 Bad Request` stating the maximum |
| AF-05 | An unknown dimension or granularity is named | `400 Bad Request` naming the supported set |

---

### UC-69: Drill Into an Aggregation

| Field | Value |
| --- | --- |
| **ID** | UC-69 |
| **Name** | Drill Into an Aggregation |
| **Actors** | Account Owner |
| **Description** | Resolve a chart element into the finer breakdown behind it, and eventually into the transactions themselves |
| **Preconditions** | The request is authenticated; the drill-down key came from an aggregation of their own data |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-RP-06 |

**Main Flow**

1. The Account Owner supplies a drill-down key from a bucket, and optionally the dimension to break it down by.
2. The system validates the key resolves to records they own.
3. The system returns the next finer aggregation over exactly the records that bucket covered, each bucket carrying its own drill-down key.
4. At the finest level, the system returns the individual transactions instead of buckets.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The key is malformed or expired | `400 Bad Request`; the aggregation is requested again |
| AF-02 | The key resolves to records owned by another user | `404 Not Found` |
| AF-03 | The bucket holds a single transaction | That transaction is returned directly |
| AF-04 | No finer dimension remains | The transactions are returned, paginated |
| AF-05 | Records changed between the aggregation and the drill-down | The drill-down reflects current data, and the response reports that the totals may differ from the chart's |

---

### UC-70: View the Net Position

| Field | Value |
| --- | --- |
| **ID** | UC-70 |
| **Name** | View the Net Position |
| **Actors** | Account Owner |
| **Description** | One figure for what the owner is actually worth, across every holding and obligation, in one currency |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only and persists nothing |
| **Requirements** | FR-AC-12, FR-RP-09, FR-RP-10 |

**Main Flow**

1. The Account Owner requests their net position, naming a display currency or relying on their profile's default.
2. The system totals the balances of their live financial accounts and the positions of their live investments.
3. The system subtracts the outstanding balances of their live credit cards.
4. The system converts each currency group once, per UC-10, and rounds the result once.
5. The system returns the net figure, its components, and the rate and rate date used for each conversion.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The holdings span several currencies | Each is converted and the conversions are reported; the figure is never summed across currencies without them |
| AF-02 | A rate is missing for a currency | The figure is returned split by currency, with the reason, rather than silently summed |
| AF-03 | The net position is negative | It is returned as a negative figure; that is a real state, not an error |
| AF-04 | The user holds nothing | Zero is returned in the display currency |
| AF-05 | An as-of date is requested | Balances and positions are computed as of that date, and rates are taken for that date |

---

### UC-71: Project Cash Flow

| Field | Value |
| --- | --- |
| **ID** | UC-71 |
| **Name** | Project Cash Flow |
| **Actors** | Account Owner |
| **Description** | Answer "where will I be" from what is already committed, without ever recording the answer as fact |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; nothing is persisted, and the projection is recomputed on every request |
| **Requirements** | FR-PJ-01, FR-PJ-02, FR-PJ-03, FR-PJ-05, FR-PJ-06 |

**Main Flow**

1. The Account Owner requests a projection over a horizon, in a display currency.
2. The system takes the current balances as the starting point.
3. The system adds the occurrences their recurring rules will produce over the horizon.
4. The system adds the installments not yet charged and the statement settlements not yet made.
5. The system optionally adds a component estimated from their own historical averages, when the request asks for it.
6. The system returns a series per period, with every figure marked as recorded, committed or estimated, and persists none of it.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The user has no recurring rules and no open installments | The projection is a flat line at the current balance, and the response says why |
| AF-02 | The estimated component is requested but there is too little history | It is omitted with the reason, rather than estimated from nothing |
| AF-03 | The horizon exceeds the configured maximum | `400 Bad Request` stating the maximum |
| AF-04 | The projection is requested twice with data changed in between | Both reflect the data at their own moment; nothing was cached as fact |
| AF-05 | The caller expects the projection to appear in balances or exports of actuals | It does not; projected figures are never recorded and never mixed unmarked |

---

### UC-72: View Committed Obligations

| Field | Value |
| --- | --- |
| **ID** | UC-72 |
| **Name** | View Committed Obligations |
| **Actors** | Account Owner |
| **Description** | List what is already owed and when it falls due — the part of the future that is not a forecast |
| **Preconditions** | The request is authenticated |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-PJ-04 |

**Main Flow**

1. The Account Owner requests their commitments over a horizon.
2. The system collects the installments not yet charged, with the cycles they fall in.
3. The system collects the statements closed but not yet settled, with their due dates.
4. The system returns them ordered by due date, with a total per period, in the display currency.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Nothing is committed over the horizon | An empty result with a total of zero |
| AF-02 | A statement is overdue | It is listed first, marked overdue, with the days elapsed |
| AF-03 | Commitments span several currencies | Each is converted per UC-10 and the rates are reported |
| AF-04 | A recurring rule falls in the horizon | It is **not** listed here; a rule is a forecast, not a commitment, and belongs to UC-71 |

---

### UC-73: Export a Data Set

| Field | Value |
| --- | --- |
| **ID** | UC-73 |
| **Name** | Export a Data Set |
| **Actors** | Account Owner, Job Runner |
| **Description** | Render a queried data set to a file the owner can keep, open elsewhere, or archive |
| **Preconditions** | The request is authenticated |
| **Postconditions** | A file exists containing only the requesting user's live records, or a job exists that will produce it |
| **Requirements** | FR-EX-01, FR-EX-02, FR-EX-03, FR-EX-05, FR-EX-06, FR-EX-07 |

**Main Flow**

1. The Account Owner names a query — the same criteria UC-67 accepts — and a format of CSV, Excel or PDF.
2. The system restricts the query to their own live records.
3. The system renders the result, writing every monetary value as an exact decimal with its currency, formatted for the requested locale.
4. The system returns the file directly when the result is small, or a job identifier when it is not.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The result exceeds the configured synchronous threshold | The export becomes a job and the identifier is returned instead of the file (UC-74) |
| AF-02 | An unsupported format is requested | `400 Bad Request` naming the supported formats |
| AF-03 | The result is empty | A file with headers and no rows is produced, rather than an error |
| AF-04 | The result spans several currencies | Each row carries its own currency, and any total is given per currency unless a display currency was requested |
| AF-05 | Soft-deleted records fall in the query range | They are excluded |
| AF-06 | Attachments are referenced by the exported rows | Their names are exported; their contents never are |

---

### UC-74: Retrieve a Completed Export

| Field | Value |
| --- | --- |
| **ID** | UC-74 |
| **Name** | Retrieve a Completed Export |
| **Actors** | Account Owner |
| **Description** | Collect the file an asynchronous export produced |
| **Preconditions** | The request is authenticated; the export job is theirs |
| **Postconditions** | None; the operation is read-only |
| **Requirements** | FR-EX-04, FR-EX-08 |

**Main Flow**

1. The Account Owner requests the export by its identifier.
2. The system verifies the export was requested by them.
3. The system returns its state, and — once complete — the produced file.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The export was requested by another user | `404 Not Found` |
| AF-02 | The export is still running | Its progress is returned; the request does not wait |
| AF-03 | The export failed | The reason is returned, drawn from the system's own messages |
| AF-04 | The produced file has passed its retention period and been removed | `404 Not Found` with the reason, and the export may be requested again |

---

### UC-76: Authenticate through the Fortuna API

| Field | Value |
| --- | --- |
| **ID** | UC-76 |
| **Name** | Authenticate through the Fortuna API |
| **Actors** | Account Owner, Instance Administrator, Fortuna Client, Heimdall API |
| **Description** | Exchange credentials with Heimdall through Fortuna so clients depend on one API surface |
| **Preconditions** | The Heimdall base address and Fortuna scope public identifier are configured |
| **Postconditions** | The caller holds a Heimdall token or two-factor challenge; Fortuna state is unchanged |
| **Requirements** | FR-ID-17 through FR-ID-24, FR-ID-49 |

**Main Flow**

1. The client submits email/password credentials or a Google ID token to Fortuna.
2. Fortuna attaches its configured Heimdall scope identifier; the caller cannot select another scope.
3. Fortuna forwards the exchange to Heimdall over TLS, or plain HTTP to a private address, without
   storing or logging the credential.
4. Fortuna returns the issued token, or the two-factor challenge in place of a token.
5. A caller with a challenge submits an authenticator, email or recovery code to obtain the full token.
6. A Google-authenticated caller may forward their authenticated sign-out through Fortuna.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Heimdall rejects credentials for any reason | `401 Unauthorized` with one non-enumerating message |
| AF-02 | The account has two-factor authentication active | `200 OK` with a challenge and available methods, and no full token |
| AF-03 | A second factor is wrong, expired, spent, or the challenge is forged | `401 Unauthorized`, all alike |
| AF-04 | Heimdall is unreachable or returns a server error | `503 Service Unavailable`; upstream details are not returned |
| AF-05 | Heimdall address or scope configuration is absent or malformed | Startup is refused |
| AF-06 | A request is malformed | `400 Bad Request`, naming the invalid field |
| AF-07 | Sign-out is called without a valid bearer token | `401 Unauthorized` before Heimdall is called |
| AF-08 | Heimdall refuses the request for its rate | `429 Too Many Requests` with Heimdall's message ("Too many attempts. Wait a minute and try again." when Heimdall's answer carries no message) and its `Retry-After` when it is a whole number of seconds; the credential is not echoed |
| AF-09 | Heimdall answers `409 Conflict`, such as for a Google sign-in whose verified address another account in the scope already holds | `409 Conflict` with Heimdall's message ("The identity request conflicts with the account's current state." when Heimdall's answer carries no message) |

The anonymous login, Google sign-in and two-factor verification endpoints are limited to ten
attempts per source address per minute. UC-01 remains the request-path token validator: after a token
is issued, Fortuna validates it locally and does not call Heimdall to authorize domain requests.

---

### UC-77: Manage Credentials and Two-Factor Authentication through the Fortuna API

| Field | Value |
| --- | --- |
| **ID** | UC-77 |
| **Name** | Manage Credentials and Two-Factor Authentication through the Fortuna API |
| **Actors** | Account Owner, Instance Administrator, Fortuna Client, Heimdall API |
| **Description** | Recover a connected identity and manage its email verification and two-factor configuration through Fortuna |
| **Preconditions** | The Heimdall base address and Fortuna scope public identifier are configured; authenticated operations carry a valid token |
| **Postconditions** | Heimdall has applied the requested identity change; Fortuna state is unchanged |
| **Requirements** | FR-ID-25 through FR-ID-35, FR-ID-44, FR-ID-49 |

**Main Flow**

1. An anonymous caller requests password recovery, resets a password with a token, verifies an
   address with a token, or asks for an outstanding two-factor challenge's emailed code to be
   reissued; Fortuna rate-limits the request and attaches the configured scope where Heimdall
   requires it.
2. An authenticated caller may resend verification, inspect two-factor status, begin setup, confirm
   it, disable it, or regenerate recovery codes.
3. Fortuna forwards authenticated bearer tokens only as authorization headers and credentials only
   in the explicit request body, over TLS, or plain HTTP to a private address.
4. Setup returns an authenticator URI or email-code indication. Confirmation and regeneration return
   recovery codes exactly once; status never returns a secret.
5. Fortuna returns Heimdall's data in its normal `DataOutput<T>` response shape without persisting any
   credential, reset token, factor, or recovery code.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Recovery is requested for an address nobody holds | `200 OK` with the same message as a registered address |
| AF-02 | A reset or verification token is invalid or expired | `400 Bad Request` without echoing the token |
| AF-03 | An authenticated endpoint is called without a valid bearer token | `401 Unauthorized` before Heimdall is called |
| AF-04 | Confirmation or disabling carries a wrong password, wrong code, expired code, or spent factor | `401 Unauthorized`, without distinguishing or echoing the secret |
| AF-05 | Disabling or recovery-code regeneration is requested with no active setup | `404 Not Found` |
| AF-06 | Heimdall is unreachable or returns a server error | `503 Service Unavailable`; upstream details are not returned |
| AF-07 | A request is malformed | `400 Bad Request`, and Heimdall is not called |
| AF-08 | A challenge-code reissue is requested for a challenge that is valid, unknown, forged, expired, or names a person without the email method | `200 OK` with one message identical across all five, since a response that varied would reveal whether an address is registered and has email two-factor enabled |
| AF-09 | Heimdall refuses the request for its rate: its anonymous-auth limit, or the per-person mail budget behind verification resends and email two-factor setup | `429 Too Many Requests` with Heimdall's message ("Too many attempts. Wait a minute and try again." when Heimdall's answer carries no message) and its `Retry-After` when it is a whole number of seconds; on a challenge-code reissue only the anonymous-auth limit can apply, which counts the caller's address and says nothing about any account |
| AF-10 | Heimdall answers `409 Conflict`, such as for two-factor setup that is already active | `409 Conflict` with Heimdall's message ("The identity request conflicts with the account's current state." when Heimdall's answer carries no message), except on a challenge-code reissue, which answers it as AF-08 |

The connected Heimdall identity and the desktop local account remain separate. UC-77 does not add a
password-reset route to `api/local-accounts`. Every anonymous UC-77 endpoint uses the same limit of
ten attempts per source address per minute as UC-76.

`POST /api/auth/2fa/challenge/resend` is authorized by the challenge token rather than a bearer
token, which is what makes it reachable at all. FR-ID-33 requires local bearer authentication for
the connected credential-management endpoints, and a caller holding an outstanding challenge has
none — the challenge is precisely the state before a bearer token exists — so the other five
two-factor routes are unusable at exactly the moment this operation is needed. It never lengthens
the challenge: returning a new challenge token would only be possible for a genuine one, which is
exactly the disclosure AF-08 refuses. Heimdall owns how many reissues a challenge may authorize and
what that does to its own guessing bound.

---

### UC-78: Erase a User Account

| Field | Value |
| --- | --- |
| **ID** | UC-78 |
| **Name** | Erase a User Account |
| **Actors** | Account Owner, Instance Administrator, Fortuna Client |
| **Description** | Irreversibly erase a person and their complete ownership graph while preserving an unlinkable audit trail |
| **Preconditions** | The caller is the owner erasing themselves, or an instance administrator acting on a documented request; the caller supplies the exact `ERASE` confirmation |
| **Postconditions** | The profile, credentials, records, jobs, connections, imported data, stored objects and audit mapping are gone; audit entries remain without identifying the person |
| **Requirements** | FR-ID-36, FR-ID-37, FR-RL-12, FR-RL-13, FR-BL-20 |

**Main Flow**

1. The caller submits `ERASE` after the client has stated that the action is irreversible.
2. The system resolves only the caller's profile for `POST /api/me/erasure`, or only the public user
   identifier for an instance administrator's `DELETE /api/users/{id}` request.
3. The system revokes every live external connection and stages every attachment/export object so
   that it can compensate a failed cascade.
4. In one serializable transaction, the system removes links and dependents in the declared order,
   then financial and classification roots, imports and jobs, credentials and recovery codes.
5. The system appends one final audit entry containing the random opaque subject reference and no
   target or reason, deletes the user-to-reference mapping, and deletes the profile.
6. The system commits the object removals and reports category counts plus the number of connections
   revoked. It never returns record contents.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The caller is not the owner and not an instance administrator | `404 Not Found`, identical to an absent target |
| AF-02 | Confirmation is absent or differs from the case-sensitive literal `ERASE` | `400 Bad Request`; no erasure-store operation runs |
| AF-03 | The profile does not exist or has already been erased | `404 Not Found` |
| AF-04 | A database or stored-object step fails | The transaction rolls back and staged objects are restored; no partial erasure is reported or retained |
| AF-05 | One or more connections are live | Their access tokens are destroyed and they are marked revoked before removal; the response reports the count without exposing connection data |
| AF-06 | The person's paid subscription is live, on an instance that takes payments | Fortuna cancels it at Moneta at once before erasing (FR-BL-20); if Moneta cannot be reached, the erasure is refused with `503 Service Unavailable`, code `billing-unavailable`, and nothing is erased |

UC-78 is deliberately not UC-52 applied in a loop. It does not soft-delete anything, and immutable
import evidence is in scope because the subject—not a single record—is being erased. Audit rows
remain under BR-41; BR-42 makes them non-personal after their mapping is destroyed.

---

### UC-79: Export All Personal Data

| Field | Value |
| --- | --- |
| **ID** | UC-79 |
| **Name** | Export All Personal Data |
| **Actors** | Account Owner, Fortuna Client |
| **Description** | Produce a complete, structured and machine-readable copy of everything Fortuna holds about the caller |
| **Preconditions** | The caller is authenticated as the owner |
| **Postconditions** | An expiring ZIP archive is available through its job handle; domain state is unchanged |
| **Requirements** | FR-EX-09 through FR-EX-15 |

**Main Flow**

1. The owner calls `POST /api/me/data-export`; Fortuna creates a personal-archive export and a
   durable background job, then returns `202 Accepted` with its handle, progress and expiry.
2. The runner snapshots the complete ownership graph: profile, holdings, movements, classifications,
   planning data, connections without tokens, import evidence and outcomes, attachments, audit
   entries and export history. Soft-deleted records are included because portability is not a report.
3. The runner writes one JSON data part and one JSON Schema per entity kind, a manifest that names
   every part and schema, and attachment bytes under stable archive paths.
4. All monetary values are invariant exact decimal strings. Credential material, recovery codes,
   hashes, encrypted access tokens and sensitive token/password fields inside imported payloads are
   excluded or redacted.
5. The owner calls `GET /api/me/data-export/{jobId}`. An unfinished job returns status and progress;
   a completed job returns the ZIP. The hosted API and native core implement this independently in
   their own persistence layers.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The handle belongs to another user | `404 Not Found`, indistinguishable from an absent handle |
| AF-02 | The job is pending or running | `200 OK` with progress and no archive content |
| AF-03 | Assembly or storage fails | The job is `Failed`, a safe reason is reported, and a new request creates a retry job |
| AF-04 | The archive has expired | `404 Not Found`; the owner may request a fresh archive |
| AF-05 | Only the profile exists | A valid ZIP contains the profile and empty data arrays for every other declared part |

The `PersonalDataArchiveCoverage` contract is compared with the mapped owner graph in tests. Adding
an owned entity without an inclusion or explicit secret/operational exclusion therefore fails the
build instead of silently making future archives incomplete.

---

### UC-80: Record Processing Consent

| Field | Value |
| --- | --- |
| **ID** | UC-80 |
| **Name** | Record Processing Consent |
| **Actors** | Account Owner, Fortuna Client |
| **Description** | Record an explicit, versioned decision before the hosted service gives an external processor access to the owner's data |
| **Preconditions** | The caller is authenticated |
| **Postconditions** | The caller's decision is recorded with its purpose, text version and time, or is withdrawn immediately |
| **Requirements** | FR-ID-38 through FR-ID-43 |

**Main Flow**

1. The client calls `GET /api/me/consents` and receives every recognized purpose, its current text
   version, and the caller's granted version and time when present.
2. If `external-data-processing` is absent or outdated, the client presents the current disclosure
   describing what reaches Pluggy, why, and who receives it.
3. The owner explicitly accepts that named version through `POST /api/me/consents`; merely using a
   feature never creates a consent record.
4. UC-55 verifies that exact current decision before it calls Pluggy.
5. The owner may call `DELETE /api/me/consents/external-data-processing` as directly as they granted
   it. Fortuna removes the decision, revokes every dependent Pluggy connection, stops its unfinished
   synchronizations, and retains all already-imported evidence and transactions under BR-29.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A connection is attempted with no current consent | `403 Forbidden`, naming `external-data-processing`; no external call occurs |
| AF-02 | The configured consent text is newer than the stored decision | The stored version and time remain visible but `isCurrent` is false; a new explicit decision is required |
| AF-03 | Connections depend on a withdrawn consent | They are revoked, access tokens are destroyed, unfinished synchronizations fail, and imported data remains |
| AF-04 | The purpose was never granted, or belongs only to another owner | `404 Not Found`, indistinguishable across those cases |
| AF-05 | The purpose is not recognized, the version is absent, or the version is not current | `400 Bad Request` with the named reason; no decision is stored |

Consent records are owner-scoped portable personal data, not audit entries. Whole-account erasure
removes them. The only recognized purpose is `external-data-processing`; the native core does not
implement this hosted-integration decision, and local entry, Excel import and PDF import never ask
for it.

---

### UC-81: Register through the Fortuna API

| Field | Value |
| --- | --- |
| **ID** | UC-81 |
| **Name** | Register through the Fortuna API |
| **Actors** | Anonymous Fortuna Client, Heimdall API |
| **Description** | Create a connected identity in Fortuna's Heimdall scope without an administrator |
| **Preconditions** | The Heimdall base address and Fortuna scope public identifier are configured; the scope's registration mode opens self-registration in Heimdall (`OpenWithInvites` or `OpenWithoutInvites`; Heimdall UC-47) |
| **Postconditions** | Heimdall holds a pending registration, or has told the address's holder of the attempt; no account exists until the holder confirms with the password chosen at sign-up. Fortuna state is unchanged until the confirmed identity's first authenticated request provisions its profile |
| **Requirements** | FR-ID-45 through FR-ID-49 |

**Main Flow**

1. An anonymous caller sends a name, an email address and a password; Fortuna rate-limits the request.
2. Fortuna validates the request with Heimdall's field rules and attaches the configured scope.
3. Fortuna forwards the request to Heimdall and answers `202 Accepted` with one message. Heimdall writes a
   pending registration and mails a link to the address; no account exists yet.
4. The holder follows the link, and the client sends `POST /api/auth/verify-email` with the link's token and
   the password chosen at sign-up.
5. Fortuna forwards the token and password to Heimdall, which creates the account. The holder then signs in
   through UC-76, and the first authenticated request provisions the Fortuna profile.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The address is already registered | `202 Accepted` with the same message as a free address |
| AF-02 | The scope does not accept self-registration without a code: `Closed`, or `InviteOnly`, which UC-82 serves | `403 Forbidden` with a message that names no address; for `InviteOnly` the message tells the client to ask for a code (UC-82 AF-05) |
| AF-03 | A request is malformed | `400 Bad Request`, and Heimdall is not called |
| AF-04 | Heimdall is unreachable or returns a server error | `503 Service Unavailable`; upstream details are not returned |
| AF-05 | The confirmation carries no password | `422 Unprocessable Entity`: "Enter the password you chose when you signed up to finish creating your account." |
| AF-06 | The confirmation carries a password other than the one chosen at sign-up | `401 Unauthorized`: "That password does not match the one chosen when signing up." |
| AF-07 | The 10th wrong password is submitted for one registration | The 10th wrong password still answers `401 Unauthorized` (AF-06) and discards the registration; every later attempt with that link answers `400 Bad Request`, like any invalid token |
| AF-08 | Heimdall's own rate limit is spent | `429 Too Many Requests` with Heimdall's message ("Too many attempts. Wait a minute and try again." when Heimdall's answer carries no message) and its `Retry-After` when it is a whole number of seconds; the confirmation password is not echoed |

UC-81 uses the same limit of ten attempts per source address per minute as UC-76. That limit is
Fortuna's own; Heimdall applies its `AuthAnonymous` limit of its own, partitioned by connection IP,
and for every Fortuna user that connection is fortuna-api's address. All of an instance's anonymous
auth calls therefore share one Heimdall budget of ten per minute (sign-in, Google, recovery, reset,
verify-email, two-factor and register) unless fortuna-api is given `FORTUNA_HEIMDALL_CALLER_KEY`, one of
Heimdall's `HEIMDALL_TRUSTED_CALLER_KEYS`. With it, fortuna-api sends the key and the end user's address
(`X-Heimdall-Caller-Key`, `X-Heimdall-Client-Address`) with each request and Heimdall counts the request
against that user's address, IPv6 by its /56. A key Heimdall does not hold is not refused: Heimdall
counts the request under fortuna-api's address, as without the key. Without it the shared budget
remains, and once it is spent Heimdall's `429` is answered `429` with Heimdall's message and
`Retry-After` (AF-08). See the Operations & Infrastructure document, section 4.1. The native core
answers `/api/auth/**` as unavailable offline, which already covers this route. The confirmation password
is forwarded to Heimdall and is never logged, echoed or stored; a plain verification token (UC-77) ignores
it.

---

### UC-82: Sign Up by Invitation through the Fortuna API

| Field | Value |
| --- | --- |
| **ID** | UC-82 |
| **Name** | Sign Up by Invitation through the Fortuna API |
| **Actors** | Anonymous Fortuna Client, Heimdall API |
| **Description** | Create a connected identity in Fortuna's Heimdall scope with an invitation code mailed to the address, by password or by Google, and let a sign-up page learn whether to ask for a code |
| **Preconditions** | The Heimdall base address and Fortuna scope public identifier are configured; the scope's registration mode accepts invitations in Heimdall (`InviteOnly` or `OpenWithInvites`; Heimdall UC-68) |
| **Postconditions** | With a valid code, Heimdall holds a verified account and has spent the code; the holder can sign in at once through UC-76. Fortuna state is unchanged until that identity's first authenticated request provisions its profile. A refused request spends no code |
| **Requirements** | FR-ID-49 through FR-ID-55 |

**Main Flow**

1. An anonymous caller sends a name, an email address, a password and the invitation code, typed or taken
   from the emailed link, to `POST /api/auth/register`; Fortuna rate-limits the request.
2. Fortuna validates the request with Heimdall's field rules, trims the code and attaches the configured
   scope. A caller-supplied scope identifier is ignored.
3. Fortuna forwards the request to Heimdall, which creates the account verified and spends the code.
4. Fortuna answers `201 Created` with "Your account is ready. You can sign in now." and no person
   identifier, so a client tells it from UC-81's `202 Accepted` ("check your email"). The holder signs in
   through UC-76, and the first authenticated request provisions the Fortuna profile.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A caller signs up with Google: `POST /api/auth/google` carries the optional `invitationCode` | Fortuna forwards it with the ID token as UC-76 does and answers as UC-76 does; a first sign-in to an `InviteOnly` scope needs the code mailed to the Google account's address (AF-05), and a code that creates the account is spent with it. A Google user who already has an account signs in as before, and a code given then is ignored |
| AF-02 | A client checks a code: `POST /api/auth/invitations/check` with the code | `200 OK` with `{ valid, expiresAt }`, never an address; an invalid code answers `valid: false` as Heimdall does. Heimdall refuses no code it is asked about, so any refusal from it but its rate limit (AF-10) means Fortuna, or a proxy in front of Heimdall, is misconfigured: `503 Service Unavailable` without Heimdall's text. `400` is Fortuna's own answer to a missing, blank or over-64-character code (AF-08) |
| AF-03 | A client looks up the mode: `GET /api/auth/registration-mode` | `200 OK` with `{ mode }`, one of `Closed`, `InviteOnly`, `OpenWithInvites` or `OpenWithoutInvites`, for Fortuna's configured scope; the route takes no scope identifier. The caller sends nothing to refuse, so any refusal from Heimdall but its rate limit (AF-10), or a mode it names otherwise, is `503 Service Unavailable` |
| AF-04 | The code is not valid for any cause Heimdall reports: malformed, unknown, used, revoked, expired, exhausted, for another address or scope, or given to a scope that takes no invitations (`OpenWithoutInvites`) | `400 Bad Request` with Heimdall's message: "This invitation code is not valid." One answer for every cause; no address is revealed and nothing is created |
| AF-05 | The scope is `InviteOnly` and a sign-up carries no code (a Google user who already has an account signs in as before, AF-01) | `403 Forbidden` with Heimdall's message: "This scope accepts registrations by invitation only." |
| AF-06 | The address already has an account in the scope | Password registration: `409 Conflict` with Heimdall's message: "This address already has an account. Sign in instead."; the code is not spent. Google sign-up (AF-01): `409 Conflict` with Heimdall's message "A person with this email already exists.", and the code is not spent either |
| AF-07 | The scope is `Closed` | Password registration: `403 Forbidden` as UC-81 AF-02; the code is not looked at. Google: a `Closed` scope cannot have Google sign-in on (Heimdall FR-RI-03), so Heimdall answers that Google sign-in is not available, which Fortuna answers `401 Unauthorized` "The supplied authentication credentials are invalid." as UC-76 answers any refused Google sign-in |
| AF-08 | A request is malformed | `400 Bad Request`, and Heimdall is not called |
| AF-09 | Heimdall is unreachable or returns a server error | `503 Service Unavailable`; upstream details are not returned |
| AF-10 | Heimdall's own rate limit is spent | `429 Too Many Requests` as UC-81 AF-08 |

UC-82's routes are anonymous and send the trusted-caller headers (FR-ID-49) as every relay does. They draw on
the one `AuthAnonymous` budget that every anonymous auth route shares (sign-in, Google, two-factor
verification and its resend, password recovery and reset, email verification, registration, the local
account's sign-in and recovery, and these two): ten requests per client address per minute, a fixed window
with no queue, beyond which Fortuna answers `429` without calling Heimdall. A sign-up page therefore reads
the mode once and checks a code only on demand (when the field is left or the form is sent), never per
keystroke, or the checks spend the attempts the sign-up itself needs. The invitation code is
forwarded to Heimdall trimmed, Heimdall canonicalises it, and Fortuna never logs, echoes or stores it,
including when the upstream call fails. The native core answers `/api/auth/**` as unavailable offline,
which already covers these routes.

---

### UC-83: Read the Plans and Prices

| Field | Value |
| --- | --- |
| **ID** | UC-83 |
| **Name** | Read the Plans and Prices |
| **Actors** | Fortuna Client (anonymous or signed in), Moneta |
| **Description** | Learn whether the instance takes payments and, when it does, which plans it sells, what each allows and what it costs |
| **Preconditions** | None |
| **Postconditions** | Nothing changes, apart from the cached catalogue being refreshed when it is due |
| **Requirements** | FR-BL-01, FR-BL-02, FR-BL-03 |

**Main Flow**

1. A client sends `GET /api/server`, with or without a token.
2. Fortuna answers `200 OK` with `paymentsEnabled: true` and the two plans of §4.13.1, each with its
   `plan` (`Sync`, `SyncOpenFinance`), `attachmentBytes`, `connections` and `prices`: one entry per
   `period` (`Monthly`, `Yearly`), each with the `amounts` Moneta's catalogue holds, one per currency
   (`BRL`, `USD`), in minor units, sorted by currency code.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Payments are disabled (FR-BL-01) | `200 OK` with `paymentsEnabled: false` and no plans: every feature is available without a plan |
| AF-02 | The cached catalogue is older than an hour | Fortuna reads Moneta's catalogue (`GET products` through `ArturRios.Billing.Moneta`) and answers with it |
| AF-03 | Moneta cannot be reached | Fortuna answers with the last prices it read and tries again a minute later; before any successful read the plans carry no prices, and a client shows "Price at checkout" |
| AF-04 | Moneta's catalogue holds a price whose identifier `FORTUNA_MONETA_PRICE_IDS` does not name | It is ignored: the catalogue is the seller's, shared by the owner's apps |

The answer may be cached by a client or a proxy for five minutes. It names no Moneta price identifier.

### UC-84: Subscribe through Moneta's Checkout

| Field | Value |
| --- | --- |
| **ID** | UC-84 |
| **Name** | Subscribe through Moneta's Checkout |
| **Actors** | Account Owner, Moneta |
| **Description** | Start a hosted checkout for a plan and a period; the subscription begins when Moneta reports it paid (UC-89) |
| **Preconditions** | Payments are enabled; the owner is signed in through Heimdall; their profile has no live paid subscription |
| **Postconditions** | A Moneta checkout exists for the profile; nothing in Fortuna changes until Moneta's event arrives |
| **Requirements** | FR-BL-05, FR-BL-21, FR-BL-22 |

**Main Flow**

1. The owner sends `POST /api/subscription/checkout` with `{ plan, period }`.
2. Fortuna asks Moneta for a hosted checkout of that plan's price for that period, with the profile's
   public identifier as the reference and its proof in the metadata, the address the profile holds
   (FR-BL-21) as the customer's, and the configured success and cancel addresses.
3. Fortuna answers `200 OK` with `{ checkoutUrl }`; the client opens it. Card details are entered on
   Moneta's page only.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The profile's paid subscription is live (Active, PastDue or Suspended) | `409 Conflict`, code `subscription-exists`: the plan is changed through UC-86 |
| AF-02 | The profile holds a grant | The checkout is allowed; the paid subscription replaces the grant when Moneta reports it (UC-89) |
| AF-03 | The profile's subscription has ended and its data is not yet deleted | The checkout is allowed; once paid, the server admits the user again and the deletion is cancelled (UC-89 AF-05) |
| AF-04 | An unknown plan or period | `400 Bad Request` |
| AF-05 | The profile holds no email address yet and Heimdall cannot be reached to read it | `503 Service Unavailable`, code `billing-unavailable` |
| AF-06 | The caller is the local account, or an instance administrator | `403 Forbidden`: only a Heimdall user of Fortuna's scope subscribes |
| AF-07 | Moneta cannot be reached or refuses the request | `503 Service Unavailable`, code `billing-unavailable` |
| AF-08 | Payments are disabled | `404 Not Found` |

### UC-85: Read the Subscription

| Field | Value |
| --- | --- |
| **ID** | UC-85 |
| **Name** | Read the Subscription |
| **Actors** | Account Owner |
| **Description** | Learn what the profile's subscription allows and what happens next |
| **Preconditions** | Payments are enabled |
| **Postconditions** | Nothing changes |
| **Requirements** | FR-BL-10 |

**Main Flow**

1. The owner sends `GET /api/subscription`.
2. Fortuna answers `200 OK` with `source` (`Paid`, `Grant` or none), `plan`, `period`, `state`
   (§4.13.2), `admitsServer`, `currentPeriodEndsAt` (a grant's end, or none for a grant with no end),
   `cancelsAtPeriodEnd`, the scheduled change (`plan`, `period`, `at`), `dataDeletesAt`,
   `attachmentBytes` used against `attachmentBytesAllowed`, `connections` used against
   `connectionsAllowed`, and `holdsData`, whether the account holds any record but its profile.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The profile has never subscribed | `200 OK` with no source, no plan and `admitsServer: false` |
| AF-02 | Payments are disabled | `404 Not Found`; a client reads `GET /api/server` first |

### UC-86: Change the Plan or Period

| Field | Value |
| --- | --- |
| **ID** | UC-86 |
| **Name** | Change the Plan or Period |
| **Actors** | Account Owner, Moneta |
| **Description** | Move a paid subscription to the other plan or period, on Moneta's timing |
| **Preconditions** | Payments are enabled; the profile's paid subscription is Active or PastDue |
| **Postconditions** | Moneta holds the change; Fortuna applies it when Moneta's event arrives (UC-89) |
| **Requirements** | FR-BL-07, FR-BL-22 |

**Main Flow**

1. The owner sends `POST /api/subscription/change` with `{ plan, period }`.
2. Fortuna sends the change to Moneta and answers `202 Accepted` with when it applies: `now` for a bigger
   plan on the same period or a longer period, `periodEnd` with the date for a smaller plan or a shorter
   period.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The plan and period are the current ones | `400 Bad Request` |
| AF-02 | The profile has no paid subscription, holds a grant, or its subscription is Suspended or Ended | `409 Conflict`, code `no-paid-subscription` or `payment-overdue` |
| AF-03 | A change to Sync is scheduled and Moneta applies it at the period end | UC-89 applies the smaller plan; the connections are removed at Pluggy (FR-BL-15) |
| AF-04 | Moneta cannot be reached or refuses | `503 Service Unavailable`, code `billing-unavailable`; nothing changes |

### UC-87: Cancel a Subscription

| Field | Value |
| --- | --- |
| **ID** | UC-87 |
| **Name** | Cancel a Subscription |
| **Actors** | Account Owner, Moneta |
| **Description** | Stop the paid subscription from renewing; the plan holds until the end of the period already paid |
| **Preconditions** | Payments are enabled; the profile's paid subscription is Active or PastDue and not already cancelled |
| **Postconditions** | Moneta cancels at the period end; Fortuna records it when Moneta's event arrives, and ends the subscription when Moneta reports it ended (UC-89, UC-91) |
| **Requirements** | FR-BL-08, FR-BL-22 |

**Main Flow**

1. The owner sends `POST /api/subscription/cancellation`.
2. Fortuna asks Moneta to cancel the subscription at the period end and answers `202 Accepted` with the
   date the plan ends.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The subscription is already cancelled | `202 Accepted` with the same date; Moneta is not asked again |
| AF-02 | The profile holds a grant or no paid subscription | `409 Conflict`, code `no-paid-subscription` |
| AF-03 | The owner changes their mind | Undoing a cancellation is done in Moneta's customer area (UC-88) |
| AF-04 | Moneta cannot be reached or refuses | `503 Service Unavailable`, code `billing-unavailable` |

### UC-88: Open Moneta's Customer Area

| Field | Value |
| --- | --- |
| **ID** | UC-88 |
| **Name** | Open Moneta's Customer Area |
| **Actors** | Account Owner, Moneta |
| **Description** | Reach the payment methods, bills, receipts, refunds and an overdue bill on Moneta's own pages |
| **Preconditions** | Payments are enabled; the profile has paid through Moneta at least once |
| **Postconditions** | Nothing changes in Fortuna; what the owner does there arrives as Moneta's events |
| **Requirements** | FR-BL-09, FR-BL-22 |

**Main Flow**

1. The owner sends `POST /api/subscription/portal`.
2. Fortuna asks Moneta for a session link to the customer's area and answers `200 OK` with `{ url }`.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The profile has never paid through Moneta | `409 Conflict`, code `no-paid-subscription` |
| AF-02 | Moneta cannot be reached | `503 Service Unavailable`, code `billing-unavailable` |

The customer area is shared by the owner's apps, so the owner also sees there what they pay for Heimdall
or Mosaic.

### UC-89: Apply a Moneta Event

| Field | Value |
| --- | --- |
| **ID** | UC-89 |
| **Name** | Apply a Moneta Event |
| **Actors** | Moneta |
| **Description** | Bring a profile's paid subscription in step with what Moneta reports |
| **Preconditions** | Payments are enabled |
| **Postconditions** | The event is recorded once; the subscription reflects the state it carries |
| **Requirements** | FR-BL-06, FR-BL-15, FR-BL-16, FR-BL-17 |

**Main Flow**

1. Moneta sends `POST /api/billing/moneta/webhook`, signed as Standard Webhooks.
2. Fortuna verifies the signature through `ArturRios.Billing.Moneta`, finds the profile by the
   checkout's verified reference or by the Moneta subscription it already holds, and locks it.
3. Fortuna records the event by Moneta's event identifier and applies the subscription state it carries
   (§4.13.2): plan, period, period end, a scheduled change and the cancellation flag.
4. Fortuna answers `200 OK`.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The signature does not verify | `401 Unauthorized`; nothing is recorded |
| AF-02 | The body cannot be read | `400 Bad Request` |
| AF-03 | The event was already recorded, is older than the last one applied to the profile, or names no Fortuna profile | `200 OK`; nothing changes, and an event naming no profile is not recorded |
| AF-04 | The state is one Fortuna does not apply (`Incomplete`, unknown) | `200 OK`; the event is recorded as not applied |
| AF-05 | Moneta reports the subscription Active for a profile whose subscription had ended | The subscription is live again and the deletion is cancelled; a profile whose data was already deleted starts empty |
| AF-06 | Moneta reports the subscription ended | UC-91's end applies: the connections are removed at Pluggy, the deletion date is set and the first email is sent |
| AF-07 | Moneta applies a plan without Open Finance | The connections are removed at Pluggy (FR-BL-15) |
| AF-08 | A paid subscription arrives for a profile holding a grant | The paid subscription replaces the grant |
| AF-09 | Payments are disabled | `404 Not Found` |

The route is anonymous, accepts at most 64 KiB and is rate-limited per client address.

### UC-90: Grant a Plan, Remove a Grant

| Field | Value |
| --- | --- |
| **ID** | UC-90 |
| **Name** | Grant a Plan, Remove a Grant |
| **Actors** | Instance Administrator |
| **Description** | Give a user a plan without payment, until a date or with no end, or take it back |
| **Preconditions** | Payments are enabled; the caller is the instance administrator; the user exists |
| **Postconditions** | The user's subscription is a grant of that plan, or the grant has ended |
| **Requirements** | FR-BL-19, FR-BL-23, FR-BL-15, FR-BL-16 |

**Main Flow**

1. The administrator lists the users with `GET /api/users` (FR-BL-23), finds the user, and sends
   `PUT /api/users/{id}/grant` with `{ plan, until }`, `until` optional.
2. Fortuna stores a grant of that plan, Active, ending at `until` or never, replacing an earlier grant or
   an ended subscription and cancelling its deletion, and answers `200 OK`.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The administrator removes a grant: `DELETE /api/users/{id}/grant` | The grant ends at once as UC-91's end does: the server stops admitting the user, the connections are removed and the 30 days begin |
| AF-02 | The user's paid subscription is live | `409 Conflict`, code `paid-subscription-live` |
| AF-03 | A grant moves from Sync + Open Finance to Sync | The connections are removed at Pluggy (FR-BL-15) |
| AF-04 | `until` is in the past | `400 Bad Request` |
| AF-05 | Removing a grant the user does not hold | `404 Not Found` |
| AF-06 | The caller is not the instance administrator | `403 Forbidden` |

At the release of billing, the owner grants Sync + Open Finance, with no end, to every user already on
the hosted instance (BR-54).

### UC-91: End a Subscription and Delete the Server Data

| Field | Value |
| --- | --- |
| **ID** | UC-91 |
| **Name** | End a Subscription and Delete the Server Data |
| **Actors** | Job Runner, Moneta, Pluggy, Hermes |
| **Description** | The daily run that ends grants and lapsed subscriptions, warns the user and deletes the data 30 days after the end |
| **Preconditions** | Payments are enabled |
| **Postconditions** | Every subscription due to end has ended, every warning due has been sent, every deletion due has run |
| **Requirements** | FR-BL-15, FR-BL-16, FR-BL-17, FR-BL-18 |

**Main Flow**

1. Once a day the runner ends every grant past its end.
2. For every paid subscription that is cancelled, past due or suspended and still not ended a day after its
   period end, it asks Moneta for its state and ends it if Moneta answers that it has ended.
3. Ending a subscription records when it ended, sets the deletion date the configured days later (30 by
   default), removes the connections at Pluggy (FR-BL-15) and emails the user (FR-BL-17).
4. It emails every user whose deletion is the configured days away (7 by default) and not yet warned.
5. It deletes the data of every profile whose deletion date has passed, keeping the profile and its
   subscription, and records when it did.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Moneta cannot be reached | That subscription waits for the next run; the others go on |
| AF-02 | Pluggy refuses or cannot take a deletion | The connection is removed in Fortuna and the deletion at Pluggy is retried until it succeeds |
| AF-03 | Hermes cannot be reached | The email is retried on the next run; the deletion is never delayed for it |
| AF-04 | The user subscribed again, or was granted a plan, before the deletion | Nothing is deleted |
| AF-05 | The runner missed a day | The next run does everything due; a second run the same day changes nothing |

### UC-92: Import a Personal-data Archive

| Field | Value |
| --- | --- |
| **ID** | UC-92 |
| **Name** | Import a Personal-data Archive |
| **Actors** | Account Owner, Job Runner |
| **Description** | Restore a personal-data archive (UC-79), written by the hosted API or by the native core, into the owner's account: moving local data up when subscribing, the server's data down when a subscription ends |
| **Preconditions** | With payments enabled on the hosted instance, the owner's subscription admits the server |
| **Postconditions** | The account holds exactly the archive's restorable records (FR-EX-19), or, on a refusal or failure, what it held before |
| **Requirements** | FR-EX-16 through FR-EX-22, FR-BL-14 |

**Main Flow**

1. The owner sends `POST /api/me/data-import` with the archive and `mode` (`empty` or `replace`).
2. Fortuna checks the size and mode, stores the archive and answers `202 Accepted` with the job's handle.
3. The runner validates the whole archive (FR-EX-21), then, in one transaction, in `replace` mode removes
   every record the account holds, and restores the records and attachment files with their public
   identifiers, timestamps and soft-deleted state.
4. The owner reads `GET /api/me/data-import/{jobId}` until it reports `Completed` with the count restored
   per part.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | `empty` mode and the account holds any record but its profile | `409 Conflict`, code `account-not-empty`; nothing is stored |
| AF-02 | The archive is refused (FR-EX-21) | The job reports `Failed` with the reason; the account is unchanged |
| AF-03 | The archive's attachments would pass the plan's allowance | `413 Content Too Large`, code `attachment-quota`, when known from the request; otherwise the job fails with that reason |
| AF-04 | The archive is larger than `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES` | `413 Content Too Large`; nothing is stored |
| AF-05 | The process stops during the import | The transaction is rolled back and the job is run again (FR-IM-21) |
| AF-06 | A foreign, absent or expired handle | `404 Not Found` |

Natively the core answers the same two routes: the archive travels as base64 in the JSON body's
`content`, and the import restores into the local database. A client moving data down reads the server's
archive (UC-79) and imports it into the core in `empty` mode, or `replace` mode when the device's own data
is to be replaced. The core holds the archive in memory only, so an import interrupted when its process stops
is failed as "interrupted" and is not run again (unlike AF-05): the database is unchanged, and the owner imports
again. The core refuses an archive over 512 MiB on desktop hosts and over 128 MiB in the web core and on
Android, answering `413 Content Too Large`; on every target, and on the server, an archive whose parts count
more than 500 000 records is refused before any part is parsed.

### UC-93: Read the Change Feed

| Field | Value |
| --- | --- |
| **ID** | UC-93 |
| **Name** | Read the Change Feed |
| **Actors** | Account Owner (through the Fortuna Client keeping a local copy) |
| **Description** | Take every change made to the owner's synced records since a cursor, wherever it was made, and the exchange rates changed since |
| **Preconditions** | The instance offers local copies; with payments enabled, the owner's subscription admits the server; the client holds a cursor (UC-96) |
| **Postconditions** | Nothing changes on the server; the client holds the page and the new cursor |
| **Requirements** | FR-SY-01 through FR-SY-07, FR-SY-09, FR-SY-19, FR-SY-20, FR-SY-22 |

**Main Flow**

1. The client sends `GET /api/sync/changes?after={cursor}&limit={n}`.
2. Fortuna reads the account's journal rows after the cursor's account part, in sequence order, at most
   `limit` of them (500 by default).
3. For each it answers the record's `resource`, public identifier, `version` and `kind`, and for an
   upsert the record's current body in the personal-data archive's record format.
4. Fortuna adds the exchange rates changed after the cursor's rate part.
5. Fortuna answers `200 OK` with the entries, the new `cursor` and `hasMore`.
6. The client applies the page to its local copy (UC-97), and reads again from the new cursor until
   `hasMore` is false.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A record changed several times since the cursor | It comes once, in its latest state and version, at the place of its last change |
| AF-02 | A record was purged | Its entry is a tombstone, `kind` purge, with no body |
| AF-03 | The cursor is older than the tombstones kept (FR-SY-09) | `410 Gone`; the client sends its pending changes, then takes a fresh copy (UC-96) |
| AF-04 | The cursor is malformed or not one of the owner's | `400 Bad Request` |
| AF-05 | `limit` is not a positive number, or is above 1 000 | `400 Bad Request` |
| AF-06 | With payments enabled, the subscription does not admit the server | `402 Payment Required`, code `subscription-required`; the client pauses syncing and shows the billing notice |
| AF-07 | The instance does not offer local copies | `404 Not Found` |

A change committed while the page is read is either in it or after its cursor, never skipped: one
account's changes commit in sequence order (FR-SY-02).

### UC-94: Read Records by Id

| Field | Value |
| --- | --- |
| **ID** | UC-94 |
| **Name** | Read Records by Id |
| **Actors** | Account Owner (through the Fortuna Client keeping a local copy) |
| **Description** | Read the server's current state of chosen records, so a device undoes a change the server refused |
| **Preconditions** | The instance offers local copies; with payments enabled, the owner's subscription admits the server |
| **Postconditions** | Nothing changes |
| **Requirements** | FR-SY-08, FR-SY-19, FR-SY-20 |

**Main Flow**

1. The client sends `GET /api/sync/records?ids=…` with the public identifiers of every record a refused
   change touched or created.
2. Fortuna answers `200 OK` with, for each identifier, the record's current body and version.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The account holds no record under an identifier, another user's record included | That identifier is answered *purged*, and the device removes its record |
| AF-02 | An identifier is not a well-formed GUID, or the call names more than 200 | `400 Bad Request` |
| AF-03 | With payments enabled, the subscription does not admit the server | `402 Payment Required`, code `subscription-required` |
| AF-04 | The instance does not offer local copies | `404 Not Found` |

### UC-95: Replay a Device's Change

| Field | Value |
| --- | --- |
| **ID** | UC-95 |
| **Name** | Replay a Device's Change |
| **Actors** | Account Owner (through the Fortuna Client keeping a local copy) |
| **Description** | Apply on the server, once, a write first made in a local copy, keeping the identifiers the device assigned |
| **Preconditions** | The client is signed in as the Heimdall subject the copy was made for (BR-60); with payments enabled, the owner's subscription admits the server |
| **Postconditions** | The write is applied once, or refused with nothing changed; either answer is kept as the replay's receipt |
| **Requirements** | FR-SY-10 through FR-SY-18, FR-SY-20, FR-SY-35 |

**Main Flow**

1. The client sends the outbox entry's request — its method, route, query and body — with
   `Fortuna-Replay-Id`, `Fortuna-Copy-Cursor`, `Fortuna-Assigned-Ids` and, for an update, delete, restore or purge, `If-Match`
   with the version the device based it on.
2. Fortuna finds no receipt for the replay identifier in the account.
3. Fortuna finds the target's current version not greater than `If-Match`.
4. Fortuna applies the write by its own rules, creating each record under the identifier its role names,
   and journals every record it changes with the replay identifier (FR-SY-01).
5. Fortuna answers as it answers that route, with `Fortuna-Versions` (each changed record's new version,
   the purged identifiers, and as *observed* the versions it reports of records it did not change, whose
   bodies the client reads before it takes them) and, when it matched a natural key, `Fortuna-Superseded`.
6. Right after the write commits, Fortuna keeps the answer as the replay's receipt.
7. The client settles the entry in its local copy (UC-98).

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A receipt exists for the replay identifier | Fortuna answers the receipt's status, headers and body; nothing is applied again |
| AF-02 | No receipt, but the target's journal row carries the replay identifier (the process stopped between the write and its receipt) | Answered as applied, with the current versions |
| AF-03 | The target's current version is greater than `If-Match` | `412 Precondition Failed`, code `changed-since`; nothing changes |
| AF-04 | A create's `id` already names a record of the same account and resource | Treated as already applied: the existing record is answered, unchanged |
| AF-05 | An assigned identifier is used by another account, or by another resource of the same account | `409 Conflict`, code `id-taken`, saying nothing about the record that has it; nothing changes |
| AF-06 | An assigned identifier is not a well-formed GUID | `400 Bad Request`, naming the header |
| AF-07 | The write finds a statement, counterparty, tag, category, the "Transfers" category or a recurring occurrence by its natural key | The existing record is used; `Fortuna-Superseded` maps the device's identifier to it, and the device rewrites its references |
| AF-08 | An assigned identifier is neither created under nor superseded | It is dropped; the device removes its record, and the server's own arrives through the feed |
| AF-09 | The server refuses the write by its rules (`400`, `403`, `404`, `409`, `413`, `422`), other than AF-13 | The refusal is answered as to any client and kept as the receipt; the client moves the entry to the conflict list (UC-98 AF-04) |
| AF-10 | A foreign-currency amount is converted at the server's own rate | Applied; the server's figure reaches the device through the feed and is not a conflict |
| AF-11 | A write carries no `If-Match` | It behaves as any write: the last writer wins |
| AF-12 | With payments enabled, the subscription does not admit the server | `402 Payment Required`, code `subscription-required`; nothing is applied, the client pauses and keeps the entry |
| AF-13 | The copy's feed cursor is missing or malformed, or names another account than the caller's current one (FR-SY-35) | `400 Bad Request`, code `invalid-cursor`, or `409 Conflict`, code `copy-account-erased` (the copy's account was erased); refused before the write runs, so nothing changes and no receipt is kept, and the client does not move the entry to the conflict list |

`Fortuna-Assigned-Ids` is honoured on every write from any client; a client in server-only mode sends none,
and its writes behave as before. File imports are not replayed: in a local copy they are sent to the
server and their results arrive through the feed (UC-59, UC-60).

### UC-96: Start a Local Copy

| Field | Value |
| --- | --- |
| **ID** | UC-96 |
| **Name** | Start a Local Copy |
| **Actors** | Account Owner, Fortuna Client, Job Runner |
| **Description** | Download the owner's data into the device's native core with the cursor it was taken at, so the copy syncs from there |
| **Preconditions** | The instance offers local copies; with payments enabled, the owner's subscription admits the server; the device's core is empty |
| **Postconditions** | The core holds a local copy of the owner's data, with its replica marker, device key and cursor |
| **Requirements** | FR-SY-19, FR-SY-21, FR-SY-23, FR-SY-24, FR-SY-33 |

**Main Flow**

1. The client reads `GET /api/server` and finds that the instance offers local copies.
2. The client requests the owner's personal-data archive (UC-79).
3. The runner reads the account's cursor, then builds the archive.
4. The client reads the job's handle until it reports `Completed`, and takes the archive and its cursor.
5. The client starts a local copy in the core (§5.13 of the System Requirements) with the server's
   address, the owner's Heimdall subject and a new device key, which it keeps in the platform's secure
   store.
6. The core imports the archive into its empty database (UC-92, natively) in replica mode, skipping the
   import jobs and imported records, which stay on the server, and records the replica marker, the device
   key's hash and the cursor.
7. The client reads the feed from that cursor (UC-93) and applies it (UC-97).

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | A record changed between the cursor's read and the archive's build | It comes again through the feed; applying it twice is harmless (FR-SY-32) |
| AF-02 | The core holds data | Refused, as UC-92 AF-01; the device's data is moved first, as Project 2's moves do (BR-56) |
| AF-03 | The instance does not offer local copies | The client does not offer the choice; the sync routes answer `404 Not Found` |
| AF-04 | The archive import fails | The core is left empty and holds no local copy; the owner starts again |
| AF-05 | With payments enabled, the subscription does not admit the server | `402 Payment Required`, code `subscription-required` |

### UC-97: Take in the Server's Changes

| Field | Value |
| --- | --- |
| **ID** | UC-97 |
| **Name** | Take in the Server's Changes |
| **Actors** | Fortuna Client |
| **Description** | Apply a page of the change feed to a local copy exactly as the server holds it |
| **Preconditions** | The core holds a local copy, opened with its device key; its outbox is empty |
| **Postconditions** | The copy holds the server's state of every record in the page, its versions and the new cursor |
| **Requirements** | FR-SY-27, FR-SY-31, FR-SY-32 |

**Main Flow**

1. The client passes a page read through UC-93 to the core's *Apply feed entries* operation.
2. The core applies each entry verbatim: an upsert by public identifier, keeping the server's timestamps,
   lifecycle state and server-owned fields through the archive's record mapping, or a purge; a profile
   entry is applied to the core's own profile, as the archive import does. It runs no business rule and
   adds no outbox entry.
3. The core stores each record's version and the new cursor, in the same transaction.
4. After the page with `hasMore` false, the core recomputes the statement offsets of every statement whose
   record or charges changed in the catch-up, so its totals equal the server's.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The outbox holds a pending entry | `409 Conflict`, code `outbox-not-empty`; nothing is applied, and the client sends the outbox first (UC-95) |
| AF-02 | An entry is already applied | Applying it again leaves the copy as it was |
| AF-03 | The page carries exchange rates | They are applied as instance data |
| AF-04 | The core does not hold a local copy | `409 Conflict`, code `not-a-replica`; nothing is applied |

### UC-98: Record and Settle a Local Copy's Changes

| Field | Value |
| --- | --- |
| **ID** | UC-98 |
| **Name** | Record and Settle a Local Copy's Changes |
| **Actors** | Account Owner, Fortuna Client |
| **Description** | Keep every write made in a local copy for replay, and settle or refuse each one by the server's answer |
| **Preconditions** | The core holds a local copy, opened with its device key |
| **Postconditions** | Every write applied in the copy is pending, settled, or in the conflict list |
| **Requirements** | FR-SY-25, FR-SY-26, FR-SY-28, FR-SY-29, FR-SY-30 |

**Main Flow**

1. The owner makes a change; the client sends the write to the core.
2. The core applies it, filling the role → identifier map of every record it creates, and in the same
   transaction records an outbox entry with the request, the map, a new replay identifier and the base
   version of each record the write targets.
3. The core answers the write with the map.
4. When the server can be reached, the client reads the pending entries in order and replays each
   (UC-95).
5. On a `2xx`, the client settles the entry in the core: the versions the server returned are stored,
   each superseded identifier is rewritten in every record that refers to it and the device's record
   removed, and each dropped record removed.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | The core refuses the write | No entry is recorded |
| AF-02 | A read, an export or a report | No entry is recorded |
| AF-03 | A route the client sends to the server: an Excel or PDF import, import jobs, their retry and review, reconciliation, a manual exchange rate, the personal-data import, erasure, or a local-account route | `409 Conflict`, code `replica-server-only`, doing no work; no entry is recorded |
| AF-04 | The server refuses the entry (`400`, `403`, `404`, `409`, `412`, `413`, `422`) | The client reads the records it touched or created (UC-94) and refuses the entry in the core: the core moves it to the conflict list with the server's status and message, and with it, unsent, every later pending entry whose route or body names one of those records, transitively, with the reason "depends on a refused change"; only then does it take in the records verbatim. The client goes on with the next pending entry |
| AF-05 | The server cannot be reached, times out or answers `5xx` | The entry stays pending; the client retries later |
| AF-06 | The server answers `401` or `402` | The entry stays pending until the same subject signs in again, or the subscription admits the server |
| AF-07 | The owner redoes a conflict and the server accepts it | The core removes the conflict; the records it touched arrive through the next feed pull (UC-97), never applied directly |
| AF-08 | The owner redoes a conflict and the server refuses it again | The conflict stays, with the new reason |
| AF-09 | The owner discards a conflict | The core removes it |

Conflicts are listed oldest first, so a dependent change is redone after the one it depends on. Redoing one sends it
straight to the server with a new replay identifier, the same body and assigned identifiers, and the
current version as its base; it does not go back through the core. The conflict list on screen is
fortuna-ui's.

### UC-99: End or Erase a Local Copy

| Field | Value |
| --- | --- |
| **ID** | UC-99 |
| **Name** | End or Erase a Local Copy |
| **Actors** | Account Owner, Fortuna Client |
| **Description** | Stop keeping a local copy: erase it when the device goes back to server only or the owner signs out, or keep it as free local data when the subscription ends |
| **Preconditions** | The core holds a local copy |
| **Postconditions** | The core holds no local copy: either nothing, or the same data as free local data |
| **Requirements** | FR-SY-34 |

**Main Flow**

1. The owner turns the copy off.
2. The client sends the pending entries first (UC-98), which needs a connection.
3. The client asks the core to erase the copy; the core removes its data, replica marker and device key's
   hash, and the client removes the device key from the secure store. The device works server only.

**Alternative Flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-01 | Conflicts remain when turning the copy off | The owner discards them or keeps the copy |
| AF-02 | The owner signs out | The copy and its device key are erased as in step 3; the next sign-in on the device downloads it again (UC-96). When changes are pending, the client first says how many, and the owner sends them, saves the whole copy as a personal-data archive and signs out, or cancels |
| AF-03 | The subscription has ended | The client tells the owner how many changes will not reach the server, then asks the core to end the copy keeping its data: the pending changes stay applied, the outbox and the conflict list are dropped, and the owner sets a local-account password to go on in local mode |

---

## 3. Use Case — Requirements Traceability

| Use Case | Requirements |
| --- | --- |
| UC-01: Authenticate a Request with a Heimdall Token | FR-ID-01, FR-ID-02, FR-ID-03, FR-ID-04, FR-ID-07, FR-ID-08, FR-ID-16, FR-ID-56 |
| UC-02: Provision a User Profile on First Access | FR-ID-05, FR-ID-06 |
| UC-03: Create a Desktop Local Account | FR-ID-09, FR-ID-10, FR-ID-15 |
| UC-04: Authenticate with a Local Account | FR-ID-11, FR-ID-14 |
| UC-05: Recover a Local Account with a Recovery Code | FR-ID-12 |
| UC-06: Regenerate Local Account Recovery Codes | FR-ID-13 |
| UC-07: List Supported Currencies | FR-CU-01, FR-CU-02 |
| UC-08: Synchronize Exchange Rates | FR-CU-05, FR-CU-06, FR-CU-11 |
| UC-09: Record a Manual Exchange Rate | FR-CU-08, FR-CU-09 |
| UC-10: View Figures in a Display Currency | FR-CU-03, FR-CU-04, FR-CU-07, FR-CU-10 |
| UC-11: Create a Financial Account | FR-AC-01, FR-AC-02, FR-AC-03 |
| UC-12: View Financial Accounts | FR-AC-04, FR-AC-05 |
| UC-13: Update a Financial Account | FR-AC-03, FR-AC-06 |
| UC-14: View an Account Balance | FR-AC-07, FR-AC-08 |
| UC-15: Delete a Financial Account | FR-AC-09, FR-AC-10, FR-AC-11 |
| UC-16: Create a Credit Card | FR-CC-01, FR-CC-02 |
| UC-17: View Credit Cards and Limits | FR-CC-10, FR-CC-14 |
| UC-18: Update a Credit Card | FR-CC-13 |
| UC-19: Delete a Credit Card | FR-CC-14 |
| UC-20: Assign a Charge to a Billing Cycle | FR-CC-03, FR-CC-04, FR-CC-08 |
| UC-21: Close a Statement | FR-CC-05, FR-CC-09 |
| UC-22: View a Statement | FR-CC-11, FR-CC-12 |
| UC-23: Settle a Statement | FR-CC-06, FR-CC-07 |
| UC-24: Create an Investment | FR-IV-01 |
| UC-25: Record an Investment Movement | FR-IV-02 |
| UC-26: Record an Investment Valuation | FR-IV-03, FR-IV-04 |
| UC-27: View Investments and Positions | FR-IV-05, FR-IV-06 |
| UC-28: Update an Investment | FR-IV-07 |
| UC-29: Delete an Investment | FR-IV-08 |
| UC-30: Record a Transaction | FR-TX-01, FR-TX-02, FR-TX-03, FR-TX-04, FR-TX-05, FR-TX-06, FR-TX-07, FR-TX-08, FR-RL-11 |
| UC-31: Search Transactions | FR-TX-09, FR-TX-10, FR-TX-11 |
| UC-32: Update a Transaction | FR-TX-12 |
| UC-33: Delete a Transaction | FR-TX-17, FR-TX-26 |
| UC-34: Record a Transfer | FR-TX-13, FR-TX-14, FR-TX-15, FR-TX-16 |
| UC-35: Delete a Transfer | FR-TX-17 |
| UC-36: Record an Installment Purchase | FR-TX-18, FR-TX-19, FR-TX-20 |
| UC-37: Define a Recurring Transaction | FR-TX-21, FR-TX-23 |
| UC-38: Materialize Recurring Occurrences | FR-TX-22 |
| UC-39: Update a Recurring Transaction | FR-TX-24 |
| UC-40: Reconcile a Transaction | FR-TX-25 |
| UC-41: Create a Category | FR-CT-01, FR-CT-02, FR-CT-03 |
| UC-42: View the Category Tree | FR-CT-04 |
| UC-43: Update a Category | FR-CT-03, FR-CT-05 |
| UC-44: Reassign Transactions Between Categories | FR-CT-06 |
| UC-45: Delete a Category | FR-CT-07, FR-CT-12 |
| UC-46: Manage Tags | FR-CT-08, FR-CT-09 |
| UC-47: Manage Counterparties | FR-CT-10, FR-CT-11 |
| UC-48: Define a Budget | FR-PL-01 |
| UC-49: Track Budget Consumption | FR-PL-02, FR-PL-03, FR-PL-04 |
| UC-50: Define a Goal | FR-PL-05 |
| UC-51: Track Goal Progress | FR-PL-06 |
| UC-52: Delete and Restore a Record | FR-RL-01, FR-RL-02, FR-RL-03, FR-RL-04, FR-RL-05, FR-RL-10, FR-CC-14, FR-IV-08, FR-CT-12, FR-PL-07 |
| UC-53: Read the Audit Trail | FR-RL-06, FR-RL-07, FR-RL-08, FR-RL-09 |
| UC-54: Discover Available Data Sources | FR-IM-01, FR-IM-02 |
| UC-55: Connect an Institution through Pluggy | FR-IM-12, FR-IM-13 |
| UC-56: Synchronize from a Connection | FR-IM-03, FR-IM-09, FR-IM-10, FR-IM-14 |
| UC-57: Reauthenticate a Connection | FR-IM-15 |
| UC-58: Revoke a Connection | FR-IM-16, FR-IM-23 |
| UC-59: Import Transactions from an Excel Workbook | FR-IM-07, FR-IM-09, FR-IM-11, FR-IM-17 |
| UC-60: Import a Nubank Credit Card Invoice PDF | FR-IM-18, FR-IM-19, FR-IM-20, FR-IM-24 … FR-IM-38 |
| UC-61: Monitor an Import Job | FR-IM-04, FR-IM-05, FR-IM-06 |
| UC-62: Retry a Failed Import Job | FR-IM-21, FR-IM-22 |
| UC-63: Review Imported Records | FR-IM-07, FR-IM-08 |
| UC-64: Attach a Document to a Transaction | FR-AT-01 … FR-AT-07, FR-AT-10 |
| UC-65: Download an Attachment | FR-AT-08 |
| UC-66: Delete an Attachment | FR-AT-09 |
| UC-67: Query Records as a Table | FR-RP-01 |
| UC-68: Aggregate Transactions for a Chart | FR-RP-02, FR-RP-03, FR-RP-04, FR-RP-05, FR-RP-07, FR-RP-08, FR-RP-11 |
| UC-69: Drill Into an Aggregation | FR-RP-06 |
| UC-70: View the Net Position | FR-AC-12, FR-RP-09, FR-RP-10 |
| UC-71: Project Cash Flow | FR-PJ-01, FR-PJ-02, FR-PJ-03, FR-PJ-05, FR-PJ-06 |
| UC-72: View Committed Obligations | FR-PJ-04 |
| UC-73: Export a Data Set | FR-EX-01, FR-EX-02, FR-EX-03, FR-EX-05, FR-EX-06, FR-EX-07 |
| UC-74: Retrieve a Completed Export | FR-EX-04, FR-EX-08 |
| UC-76: Authenticate through the Fortuna API | FR-ID-17 through FR-ID-24, FR-ID-49 |
| UC-77: Manage Credentials and Two-Factor Authentication through the Fortuna API | FR-ID-25 through FR-ID-35, FR-ID-44, FR-ID-49 |
| UC-78: Erase a User Account | FR-ID-36, FR-ID-37, FR-RL-12, FR-RL-13, FR-BL-20 |
| UC-79: Export All Personal Data | FR-EX-09 through FR-EX-15 |
| UC-80: Record Processing Consent | FR-ID-38 through FR-ID-43 |
| UC-81: Register through the Fortuna API | FR-ID-45 through FR-ID-49 |
| UC-82: Sign Up by Invitation through the Fortuna API | FR-ID-49 through FR-ID-55 |
| UC-83: Read the Plans and Prices | FR-BL-01, FR-BL-02, FR-BL-03 |
| UC-84: Subscribe through Moneta's Checkout | FR-BL-05, FR-BL-21, FR-BL-22 |
| UC-85: Read the Subscription | FR-BL-10 |
| UC-86: Change the Plan or Period | FR-BL-07, FR-BL-22 |
| UC-87: Cancel a Subscription | FR-BL-08, FR-BL-22 |
| UC-88: Open Moneta's Customer Area | FR-BL-09, FR-BL-22 |
| UC-89: Apply a Moneta Event | FR-BL-06, FR-BL-15, FR-BL-16, FR-BL-17 |
| UC-90: Grant a Plan, Remove a Grant | FR-BL-15, FR-BL-16, FR-BL-19, FR-BL-23 |
| UC-91: End a Subscription and Delete the Server Data | FR-BL-15 through FR-BL-18 |
| UC-92: Import a Personal-data Archive | FR-EX-16 through FR-EX-22, FR-BL-14 |
| UC-93: Read the Change Feed | FR-SY-01 through FR-SY-07, FR-SY-09, FR-SY-19, FR-SY-20, FR-SY-22 |
| UC-94: Read Records by Id | FR-SY-08, FR-SY-19, FR-SY-20 |
| UC-95: Replay a Device's Change | FR-SY-10 through FR-SY-18, FR-SY-20 |
| UC-96: Start a Local Copy | FR-SY-19, FR-SY-21, FR-SY-23, FR-SY-24, FR-SY-33 |
| UC-97: Take in the Server's Changes | FR-SY-27, FR-SY-31, FR-SY-32 |
| UC-98: Record and Settle a Local Copy's Changes | FR-SY-25, FR-SY-26, FR-SY-28, FR-SY-29, FR-SY-30 |
| UC-99: End or Erase a Local Copy | FR-SY-34 |

Every `FR-<AREA>-xx` defined in [System Requirements §3](System%20Requirements%20Document.md)
appears at least once above. The platform requirements `IR-xx` and the health check requirements
`FR-HC-xx` are traced in the
[Operations & Infrastructure Document](Operations%20%26%20Infrastructure%20Document.md), which also
carries UC-75, the one operational use case.

---

## 4. State Diagrams

### 4.1 Record Lifecycle

Every user-owned entity follows this, without exception.

```mermaid
stateDiagram-v2
    [*] --> Live : created
    Live --> SoftDeleted : delete
    SoftDeleted --> Live : restore
    SoftDeleted --> [*] : hard delete
    note right of SoftDeleted
        Excluded from balances, aggregates,
        projections, budgets and exports.
        Still retrievable and restorable.
    end note
```

There is deliberately no edge from `Live` to the terminal state. A record cannot be destroyed in one
step.

### 4.2 Statement Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Open : first charge falls in the cycle
    Open --> Open : charge attached
    Open --> Closed : closing date passes, total fixed
    Closed --> Closed : charge attached, total recomputed
    Closed --> Settled : payment recorded from an account
    Settled --> [*]
    note right of Settled
        Composition frozen. A charge arriving
        afterwards attaches to the next open
        statement, marked late-arriving.
    end note
```

### 4.3 Transaction Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Recorded : entered by hand or imported
    Recorded --> Reconciled : matched to an imported record
    Reconciled --> Recorded : unreconciled
    Recorded --> SoftDeleted : delete
    Reconciled --> SoftDeleted : delete
    SoftDeleted --> Recorded : restore
    SoftDeleted --> [*] : hard delete
```

A transaction that belongs to a settled statement leaves this diagram: it accepts no transition
until the statement is unsettled.

### 4.4 Import Job Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Pending : accepted, queued
    Pending --> Running : picked up by the runner
    Running --> Completed : every row processed
    Running --> Failed : the job itself could not proceed
    Failed --> Pending : retried
    Pending --> Pending : re-queued after a restart
    Running --> Pending : re-queued after a restart
    Completed --> [*]
```

A rejected **row** does not move the job to `Failed`. A job fails only when it cannot proceed at
all — an unrecognized layout, an unreachable source, an invoice that does not reconcile.

### 4.5 Connection Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Active : authorized at the aggregator
    Active --> RequiresReauthentication : the aggregator rejects the authorization
    RequiresReauthentication --> Active : reauthorized
    Active --> Revoked : revoked by the owner
    RequiresReauthentication --> Revoked : revoked by the owner
    Revoked --> [*]
    note right of Revoked
        Terminal for synchronization.
        Every imported record survives.
    end note
```

### 4.6 Local Account Recovery Code Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Unused : minted at creation or regeneration
    Unused --> Used : consumed to recover access
    Unused --> Invalidated : the code set is regenerated
    Used --> [*]
    Invalidated --> [*]
    note right of Used
        Single use, permanently.
        When the last unused code is spent
        and none is regenerated, the account
        cannot be recovered at all.
    end note
```
