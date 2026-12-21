# System Requirements Document — Fortuna API

## 1. Introduction

### 1.1 Purpose

This document specifies the functional and non-functional requirements for the **Fortuna API**.

The concrete technology stack — platform and language versions, libraries, database, and tooling —
is defined in the [Technology Stack Document](Technology%20Stack%20Document.md). This document
states requirements and refers to that one for specific technologies and versions rather than
restating them. The *why* behind these requirements is in the [Vision Document](Vision%20Document.md);
the *how a user reaches them* is in the
[Use Case Specification Document](Use%20Case%20Specification%20Document.md).

Requirements are identified as `FR-<AREA>-xx` for functional requirements, numbered within their
area, and `NFR-xx` for non-functional requirements, numbered across the whole document.
Identifiers are never renumbered: a withdrawn requirement keeps its number and is marked withdrawn.

### 1.2 Scope

The Fortuna API covers: identity and access built on Heimdall-issued tokens plus a desktop-only
local account; multi-currency handling with officially published exchange rates; financial account,
credit card and investment tracking; transaction recording including transfers, installments and
recurring commitments; classification by category, tag and counterparty; budgets and goals;
data ingestion from Pluggy, Excel and supported PDF statement layouts behind one pluggable source
contract; attachments over a pluggable storage abstraction; tabular and aggregated read models with
drill-down; forward projections; export to CSV, Excel and PDF, and the personal-data archive with its import; a
two-stage deletion lifecycle with an append-only audit trail; on a hosted instance that takes
payments, the plans that keep a user's data on the server and add Open Finance, sold through Moneta; and,
on an instance that offers them, local copies of a user's data kept by the native core on a device and
synced with the server.

Platform concerns — solution layout, configuration, health checks, logging, deployment — are
specified as `IR-xx` and `FR-HC-xx` in the
[Operations & Infrastructure Document](Operations%20%26%20Infrastructure%20Document.md).

### 1.3 Definitions

Domain vocabulary is defined in [Vision Document §1.3](Vision%20Document.md). The terms below are
specific to this document.

| Term | Definition |
| --- | --- |
| **Acting user** | The user resolved from the authenticated request, whose ownership scopes every operation. |
| **Public identifier** | The GUID by which an entity is addressed from outside the database (§4.0). |
| **Live record** | A record that is neither soft-deleted nor hard-deleted. |
| **Billing cycle** | The period between a credit card's consecutive closing dates. |
| **Display currency** | The currency a caller asks a multi-currency aggregate to be expressed in. |
| **Ingestion source** | An implementation of the source contract: manual, Pluggy, Excel, or a PDF layout. |
| **Job** | A unit of work accepted by the API and executed off the request thread. |
| **Subscription** | A profile's paid plan, bought through Moneta, or its granted plan (§4.13). |
| **Admits the server** | Said of a subscription whose state lets its user read and write their data on a hosted instance that takes payments (§4.13.2). |
| **Drill-down key** | The value an aggregated bucket carries so a caller can request the finer breakdown behind it. |
| **Local copy** | A copy of a user's data kept by the native core on a device and synced with the server, whose copy stays the real one (§3.16). |
| **Synced record** | A record a local copy holds and the change journal tracks: the financial, classification, planning and attachment records the personal-data archive restores (FR-EX-19), the user's profile (display name and display currency), and the instance's exchange rates. |
| **Change journal** | The server's one row per synced record, with the sequence of its last change (§4.14). |
| **Version** | A synced record's current sequence in the change journal. |
| **Cursor** | An opaque position in an account's change journal and the exchange rates', after which the change feed answers. |
| **Tombstone** | The journal row a purged record leaves, kept so a device learns of the purge. |
| **Outbox** | The native core's ordered list of the writes made in a local copy and not yet accepted by the server. |
| **Replay** | Sending an outbox entry's request to the server, identified by its replay identifier. |

---

## 2. System Overview

```mermaid
graph LR
    subgraph Clients
        FC[Fortuna Client<br/>Flutter desktop / web / mobile]
        MON[Monitoring]
    end

    subgraph FortunaAPI[Fortuna API]
        SEC[Identity and Access]
        DOM[Accounts, Cards,<br/>Investments, Transactions]
        CLS[Classification<br/>and Planning]
        ING[Ingestion<br/>source contract]
        RPT[Reporting<br/>and Projections]
        EXP[Export]
        ATT[Attachments]
        JOB[Job runner]
    end

    subgraph Infrastructure
        DB[(PostgreSQL / SQLite)]
        FS[Filesystem / S3-compatible store]
        HD[Heimdall API]
        PL[Pluggy]
        PT[BCB PTAX]
    end

    FC --> SEC
    MON --> SEC
    SEC --> DOM
    SEC --> CLS
    SEC --> ING
    SEC --> RPT
    SEC --> EXP
    SEC --> ATT
    ING --> JOB
    EXP --> JOB
    DOM --> DB
    CLS --> DB
    ING --> DB
    RPT --> DB
    JOB --> DB
    ATT --> FS
    SEC -.credential exchange.-> HD
    SEC -.validates tokens issued by.-> HD
    JOB --> PL
    JOB --> PT
```

The dashed edges are the ones worth reading twice: clients exchange credentials with Heimdall
through Fortuna, which adds its configured scope identifier. Once a token is issued, every domain
request validates it locally, with the public keys Heimdall publishes. Fortuna caches them, so
verification calls Heimdall only to fetch its key set when a token names a key Fortuna does not
know, at most once a minute.

---

## 3. Functional Requirements

### 3.1 Identity and Access — `ID`

| ID | Requirement |
| --- | --- |
| FR-ID-01 | The system shall validate an incoming bearer token's signature, issuer, audience and expiration before any claim it carries is trusted |
| FR-ID-02 | The system shall validate tokens locally; the only call to the issuing identity provider on the request path shall be the fetch of its published key set, cached and made at most once a minute when a token names a key the system does not know, and a failed fetch shall keep the keys already known |
| FR-ID-03 | The system shall reject a request bearing a missing, malformed, expired or unverifiable token with `401 Unauthorized` |
| FR-ID-04 | The system shall resolve the acting user from the token's subject claim on every authenticated request |
| FR-ID-05 | The system shall create a local user profile, keyed by the token's subject, on that subject's first authenticated request, without administrator involvement |
| FR-ID-06 | The system shall never store, log or retain a password or credential belonging to a Heimdall identity; a credential may exist only in transit during an explicit exchange with Heimdall |
| FR-ID-07 | The system shall scope every domain operation to the acting user's owned records |
| FR-ID-08 | The system shall refuse an operation targeting a record owned by another user with the same response it returns for a record that does not exist |
| FR-ID-09 | The system shall create a desktop local account with a display name, a secret, and a set of recovery codes returned exactly once in the creation response |
| FR-ID-10 | The system shall store recovery codes only as hashes, and shall never return a recovery code after the response that generated it |
| FR-ID-11 | The system shall authenticate a local account and issue a token bearing the account-owner authority for that installation |
| FR-ID-12 | The system shall accept a recovery code to restore access, and shall invalidate that code once it has been used |
| FR-ID-13 | The system shall regenerate a local account's recovery codes on request, invalidating every previously issued code |
| FR-ID-14 | The system shall expose no password reset and no e-mail-based recovery for a local account |
| FR-ID-15 | The system shall expose the local account endpoints only when local authentication is enabled by configuration, and shall respond to them with `404 Not Found` otherwise |
| FR-ID-16 | The system shall permit an instance administrator to configure the instance and its integrations, and shall deny them read access to any user's financial records |
| FR-ID-17 | The system shall proxy email/password authentication to Heimdall and attach the configured Fortuna scope identifier rather than accepting a scope from the caller |
| FR-ID-18 | The system shall proxy Google sign-in and first-sign-in registration to Heimdall with the configured Fortuna scope identifier |
| FR-ID-19 | The system shall proxy completion of a Heimdall two-factor challenge by authenticator, email or recovery code |
| FR-ID-20 | The system shall proxy authenticated Google sign-out using the caller's validated bearer token |
| FR-ID-21 | The system shall preserve Heimdall's successful token and challenge data shape in the Fortuna response envelope |
| FR-ID-22 | The system shall collapse every rejected credential exchange, and every rejected challenge exchange, into one non-enumerating `401 Unauthorized` response per operation |
| FR-ID-23 | The system shall answer `503 Service Unavailable` without upstream details when Heimdall cannot be reached or returns a server failure |
| FR-ID-24 | The system shall refuse startup without a valid Heimdall base URL and non-empty Fortuna scope identifier, and rate-limit anonymous credential endpoints |
| FR-ID-25 | The system shall proxy password-recovery requests with the configured scope and return the same successful response whether or not the address is registered |
| FR-ID-26 | The system shall proxy password reset and email verification tokens without persisting, logging or echoing them, and shall map invalid or expired tokens to `400 Bad Request` |
| FR-ID-27 | The system shall let an authenticated caller resend their own verification message by forwarding their bearer token to Heimdall |
| FR-ID-28 | The system shall report the caller's two-factor active state, enabled methods and remaining recovery-code count without returning a secret |
| FR-ID-29 | The system shall begin two-factor setup for App, Email or both and preserve the authenticator URI and email-code indication returned by Heimdall |
| FR-ID-30 | The system shall confirm pending two-factor setup with the required first factor and return the new recovery codes exactly once |
| FR-ID-31 | The system shall disable two-factor authentication only through Heimdall's password-and-factor exchange and shall collapse secret mismatches into `401 Unauthorized` |
| FR-ID-32 | The system shall regenerate recovery codes through a valid factor and return the replacements exactly once |
| FR-ID-33 | The system shall require local bearer authentication for connected credential-management endpoints and forward that token only in the Heimdall authorization header |
| FR-ID-34 | The system shall map absent two-factor setup to `404 Not Found` and identity-provider unavailability or server failure to a sanitized `503 Service Unavailable` |
| FR-ID-35 | The system shall rate-limit anonymous recovery, reset and verification requests and shall never persist or log a password, token, factor or recovery code handled by UC-77 |
| FR-ID-36 | The system shall irreversibly erase an account only after the account owner or an instance administrator supplies the exact explicit confirmation required by the operation |
| FR-ID-37 | Account erasure shall remove the user profile, connected subject mapping, local account, secret hash, salt and recovery-code hashes; a missing, already-erased or unauthorized target shall be returned as `404 Not Found` |
| FR-ID-38 | The hosted API shall recognize the processing-consent purpose `external-data-processing` and report its configured current text version together with the caller's granted version and timestamp, if any |
| FR-ID-39 | The system shall record processing consent only from an explicit grant naming a recognized purpose and its exact current text version; use of a feature shall never imply consent |
| FR-ID-40 | Before creating a Pluggy connection, the hosted API shall require the owner's current `external-data-processing` consent and otherwise return `403 Forbidden` naming that purpose without calling Pluggy |
| FR-ID-41 | Withdrawing `external-data-processing` consent shall immediately remove the decision, revoke every dependent Pluggy connection, destroy its access token and stop unfinished synchronizations while retaining imported records |
| FR-ID-42 | Processing-consent reads, grants and withdrawals shall be owner-scoped; consent records shall be included in portability archives and removed during whole-account erasure rather than retained as audit entries |
| FR-ID-43 | Processing consent shall not gate manual entry, Excel import or PDF import; the native core, which has no external processor, shall declare hosted consent routes unavailable |
| FR-ID-44 | The system shall reissue the emailed second-factor code for an outstanding challenge, authorized by the challenge token alone, and shall answer identically whether the challenge is valid, unknown, forged, expired, or names a person without the email method |
| FR-ID-45 | The system shall accept an anonymous registration (name, email, password) on an anonymous route rate-limited like FR-ID-24's routes, shall forward it to Heimdall with the configured Fortuna scope identifier, shall store no part of it, and shall never log or echo the password |
| FR-ID-46 | The system shall answer a registration identically whether or not the address is already registered |
| FR-ID-47 | The system shall answer `403 Forbidden` when Heimdall reports the scope closed to self-registration, and shall otherwise map failures as UC-76 does |
| FR-ID-48 | The system shall forward the optional sign-up password on email verification, shall never log, echo or store that confirmation password, and shall answer Heimdall's password-required and password-incorrect outcomes with 422 and 401 and their messages |
| FR-ID-49 | When a Heimdall trusted caller key is configured, the system shall send it with the end user's address (IPv4-mapped addresses as IPv4) on every request it makes to Heimdall while serving a user's request, shall send neither otherwise, shall never log the key, and shall reject a configured key shorter than 32 characters or containing anything other than visible ASCII, or a comma, at startup without echoing it; the system shall group IPv6 clients by /64 in its own anonymous rate limiter; the system shall answer a Heimdall `429 Too Many Requests` with `429`, Heimdall's message and Heimdall's `Retry-After` when it is a whole number of seconds, and a Heimdall `409 Conflict` with `409` and Heimdall's message, except where FR-ID-54 answers `503`, using "Too many attempts. Wait a minute and try again." and "The identity request conflicts with the account's current state." when Heimdall's answer carries no message |
| FR-ID-50 | The system shall accept an optional `invitationCode` on the anonymous register and Google sign-in routes, send it to Heimdall trimmed with the configured Fortuna scope identifier and ignore any scope identifier the caller supplies |
| FR-ID-51 | The system shall answer a registration that carries an invitation code with `201 Created` and "Your account is ready. You can sign in now." when Heimdall creates the account, shall return no person identifier, and shall keep `202 Accepted` for a registration without a code, so a client can tell an account ready to sign in from one awaiting email confirmation |
| FR-ID-52 | The system shall check an invitation code on an anonymous, rate-limited route and answer Heimdall's `{ valid, expiresAt }`, never an address, using the configured Fortuna scope |
| FR-ID-53 | The system shall report the configured scope's registration mode on an anonymous, rate-limited route, answering Heimdall's `{ mode }` (`Closed`, `InviteOnly`, `OpenWithInvites` or `OpenWithoutInvites`) |
| FR-ID-54 | The system shall relay Heimdall's invitation outcomes with their status and message: `403` "This scope accepts registrations by invitation only." for a codeless request to an `InviteOnly` scope, `400` "This invitation code is not valid." for a code that is not valid whatever the cause, and, for a password registration, `409` "This address already has an account. Sign in instead." with the code not spent; it shall answer a password registration to a closed scope as FR-ID-47 does and a malformed request with `400` without calling Heimdall. A Google sign-up with a code for an address already held shall answer Heimdall's `409` "A person with this email already exists." with the code not spent, and Google in a `Closed` scope, where Heimdall answers that Google sign-in is not available, `401` as UC-76 answers any refused Google sign-in. On the code check and the mode lookup, any Heimdall refusal but its rate limit shall answer `503` without Heimdall's text |
| FR-ID-55 | The system shall never log, echo or store an invitation code, including when the upstream call fails |
| FR-ID-56 | The system shall admit a token Heimdall issued only for the configured Fortuna scope: a User's when its `scopeId` names that scope, a Scope Admin's when its `ownedScopeIds` include it, and a System Admin's whatever its scope; any other shall be refused with `401 Unauthorized` and the refusal logged with the token's scopes and Fortuna's. Local-account tokens are not subject to it |
| FR-ID-57 | The system shall report, without a session, whether a desktop local account exists, so a client offers sign-in or creation; the answer shall name no account, and the route shall be hidden where local accounts are off |

### 3.2 Currency and Exchange Rates — `CU`

| ID | Requirement |
| --- | --- |
| FR-CU-01 | The system shall maintain a reference set of ISO 4217 currencies, each with its minor-unit precision |
| FR-CU-02 | The system shall represent every monetary amount as an exact decimal value paired with its currency and shall publish every decimal request or response property as an invariant JSON string matching the documented decimal schema |
| FR-CU-03 | The system shall never represent a monetary amount, at any layer, in binary floating point |
| FR-CU-04 | The system shall refuse to sum, net or compare amounts in different currencies unless an explicit conversion is applied |
| FR-CU-05 | The system shall fetch published exchange rates from the configured official source on a schedule, as a job |
| FR-CU-06 | The system shall derive a cross rate from published parities when the source publishes no direct quote for the requested pair |
| FR-CU-07 | The system shall record, alongside every converted figure, the rate applied and the date that rate was published for |
| FR-CU-08 | The system shall accept a manually entered rate for a currency pair and date, and shall prefer it over the published rate for that pair and date |
| FR-CU-09 | The system shall reject an exchange rate that is zero or negative, or whose base and quote currencies are the same |
| FR-CU-10 | The system shall apply rounding only where a figure is converted or presented, to the target currency's minor-unit precision, half away from zero, and never to an intermediate value |
| FR-CU-11 | The system shall complete a user request using the most recent known rate, marked as of its publication date, when the rate source is unreachable, and shall not fail the request |

### 3.3 Financial Account Management — `AC`

| ID | Requirement |
| --- | --- |
| FR-AC-01 | The system shall create a financial account with a name, institution, account type, currency and opening balance |
| FR-AC-02 | The system shall reject a financial account whose name duplicates another live financial account of the same user |
| FR-AC-03 | The system shall reject any attempt to change a financial account's currency after creation |
| FR-AC-04 | The system shall retrieve a financial account by its public identifier |
| FR-AC-05 | The system shall list a user's financial accounts with filtering, sorting and pagination |
| FR-AC-06 | The system shall update a financial account's name, institution and type |
| FR-AC-07 | The system shall compute a financial account's balance as its opening balance plus every live transaction recorded against it |
| FR-AC-08 | The system shall expose no operation that sets an account balance directly |
| FR-AC-09 | The system shall soft-delete a financial account together with its transactions |
| FR-AC-10 | The system shall restore a soft-deleted financial account together with the transactions soft-deleted with it |
| FR-AC-11 | The system shall hard-delete a financial account only when it is already soft-deleted and no live record references it |
| FR-AC-12 | The system shall report a user's total position across their financial accounts, investments and credit cards, expressed in a requested display currency |

### 3.4 Credit Card and Statement Management — `CC`

| ID | Requirement |
| --- | --- |
| FR-CC-01 | The system shall create a credit card with an issuer, credit limit, currency, closing day and due day |
| FR-CC-02 | The system shall reject a credit card whose limit is not greater than zero, or whose closing or due day falls outside 1–31 |
| FR-CC-03 | The system shall assign each charge to the statement whose billing cycle contains the charge's date, as determined by the card's closing day |
| FR-CC-04 | The system shall open a statement automatically when a charge falls in a cycle that has none |
| FR-CC-05 | The system shall close a statement once its closing date has passed, fixing its total |
| FR-CC-06 | The system shall settle a statement with a payment recorded from a financial account |
| FR-CC-07 | The system shall record a statement settlement as a transfer, and shall exclude it from expense totals |
| FR-CC-08 | The system shall attach a charge arriving after its cycle's statement was settled to the next open statement, marked as late-arriving |
| FR-CC-09 | The system shall reject any change to the composition of a settled statement |
| FR-CC-10 | The system shall report a credit card's used and available limit |
| FR-CC-11 | The system shall retrieve a statement, with its transactions, by its public identifier |
| FR-CC-12 | The system shall list a credit card's statements with filtering, sorting and pagination |
| FR-CC-13 | The system shall update a credit card's issuer, limit, closing day and due day, and shall reject a change to its currency |
| FR-CC-14 | The system shall apply the record lifecycle of §3.14 to a credit card and its statements |
| FR-CC-15 | The system shall list a user's credit cards with filtering, sorting and pagination |

### 3.5 Investment Management — `IV`

| ID | Requirement |
| --- | --- |
| FR-IV-01 | The system shall create an investment with an instrument name, institution, investment type and currency |
| FR-IV-02 | The system shall record an investment movement — contribution, withdrawal, yield or fee — with a date and an amount |
| FR-IV-03 | The system shall record a valuation of an investment on a given date |
| FR-IV-04 | The system shall compute an investment's position from its recorded movements and its most recent valuation, and shall derive no value from market data |
| FR-IV-05 | The system shall retrieve an investment by its public identifier, and list a user's investments with filtering, sorting and pagination |
| FR-IV-06 | The system shall return an investment's valuation history over a requested period |
| FR-IV-07 | The system shall update an investment's instrument name, institution and type, and shall reject a change to its currency |
| FR-IV-08 | The system shall apply the record lifecycle of §3.14 to an investment and its movements and valuations |

### 3.6 Transaction Management — `TX`

| ID | Requirement |
| --- | --- |
| FR-TX-01 | The system shall record a transaction with a date, an amount, a direction, an owning account and a category |
| FR-TX-02 | The system shall reject a transaction whose amount is not strictly greater than zero |
| FR-TX-03 | The system shall record a transaction's direction as expense or earning, and shall carry the sign in the direction rather than in the amount |
| FR-TX-04 | The system shall reject a transaction dated more than one day in the future |
| FR-TX-05 | The system shall reject a transaction whose account or category belongs to another user |
| FR-TX-06 | The system shall denominate a transaction in its owning account's currency |
| FR-TX-07 | The system shall retain the original amount and currency, alongside the converted amount, for a transaction whose source currency differs from its account's |
| FR-TX-08 | The system shall accept an optional description, counterparty and set of tags on a transaction |
| FR-TX-09 | The system shall retrieve a transaction by its public identifier |
| FR-TX-10 | The system shall search transactions by date range, account, credit card, category, tag, counterparty, direction, amount range and free text over the description |
| FR-TX-11 | The system shall sort and paginate any transaction search result |
| FR-TX-12 | The system shall update a transaction's date, amount, direction, category, counterparty, tags and description |
| FR-TX-13 | The system shall record a transfer as a single record producing paired movements in an origin and a destination account, applied atomically |
| FR-TX-14 | The system shall reject a transfer whose origin and destination are the same account |
| FR-TX-15 | The system shall reject a transfer whose origin or destination is not owned by the acting user |
| FR-TX-16 | The system shall exclude transfers from income and expense totals |
| FR-TX-17 | The system shall delete both movements of a transfer when either is deleted |
| FR-TX-18 | The system shall record an installment plan of at least two installments whose amounts sum exactly to the purchase total |
| FR-TX-19 | The system shall assign any rounding remainder of an installment plan to its first installment |
| FR-TX-20 | The system shall schedule each installment of a plan into the successive billing cycles of the card it was purchased on |
| FR-TX-21 | The system shall define a recurring transaction with a frequency, a start date and an optional end date not earlier than the start |
| FR-TX-22 | The system shall materialize a recurring transaction's due occurrences as real transactions, and shall produce no duplicate occurrence when materialization runs more than once |
| FR-TX-23 | The system shall treat a recurring transaction's unmaterialized future occurrences as projection input only, excluded from every balance and actual figure |
| FR-TX-24 | The system shall apply an edit to a recurring transaction to future occurrences only, leaving already-materialized occurrences unchanged |
| FR-TX-25 | The system shall mark a transaction reconciled when it is matched to an imported record, recording which record matched it |
| FR-TX-26 | The system shall apply the record lifecycle of §3.14 to a transaction |

### 3.7 Classification — `CT`

| ID | Requirement |
| --- | --- |
| FR-CT-01 | The system shall create a category with a name and an optional parent category |
| FR-CT-02 | The system shall reject a category whose name duplicates a live sibling under the same parent for the same user |
| FR-CT-03 | The system shall reject a parent assignment that would create a cycle in the category hierarchy |
| FR-CT-04 | The system shall return a user's categories as a tree |
| FR-CT-05 | The system shall update a category's name and parent |
| FR-CT-06 | The system shall reassign every transaction of one category to another category in a single operation |
| FR-CT-07 | The system shall reject the hard deletion of a category while any live transaction references it |
| FR-CT-08 | The system shall create, list, update and delete tags, each with a name unique among that user's live tags |
| FR-CT-09 | The system shall attach and detach any number of tags to and from a transaction |
| FR-CT-10 | The system shall create, list, update and delete counterparties, matching an incoming counterparty name to an existing one by its normalized form before creating a new one |
| FR-CT-11 | The system shall suggest a category for a transaction from the categories most recently used for the same counterparty by that user |
| FR-CT-12 | The system shall apply the record lifecycle of §3.14 to categories, tags and counterparties |

### 3.8 Planning — `PL`

| ID | Requirement |
| --- | --- |
| FR-PL-01 | The system shall define a budget over one or more categories, with an amount greater than zero and a period |
| FR-PL-02 | The system shall report a budget's consumption for a period as the total spent against its categories versus its amount |
| FR-PL-03 | The system shall report whether a budget's consumption has exceeded its amount, and by how much |
| FR-PL-04 | The system shall exclude transfers and soft-deleted transactions from budget consumption |
| FR-PL-05 | The system shall define a goal with a target amount greater than zero, a target date in the future at creation, and the accounts that count toward it |
| FR-PL-06 | The system shall report a goal's progress from the current balances of its linked accounts |
| FR-PL-07 | The system shall apply the record lifecycle of §3.14 to budgets and goals |

### 3.9 Data Ingestion — `IM`

| ID | Requirement |
| --- | --- |
| FR-IM-01 | The system shall define one ingestion-source contract that every data source implements |
| FR-IM-02 | The system shall permit a new ingestion source to be added by implementing that contract alone, with no change to any existing source or to any consumer of imported data |
| FR-IM-03 | The system shall accept an import or synchronization request, persist it as a job, and respond with the job's identifier without performing the work on the request thread |
| FR-IM-04 | The system shall track a job through the states Pending, Running, Completed and Failed |
| FR-IM-05 | The system shall report a job's progress and its per-row outcome — imported, skipped as duplicate, or rejected with a reason |
| FR-IM-06 | The system shall continue processing the remaining rows of an import when one row is rejected |
| FR-IM-07 | The system shall store every record read from a source exactly as received |
| FR-IM-08 | The system shall expose no operation that modifies or deletes a stored imported record |
| FR-IM-09 | The system shall link each imported transaction to the imported record it derives from and to the source that produced it |
| FR-IM-10 | The system shall treat an incoming record as a duplicate when it matches a live transaction on owning account, date and amount, and — where the source supplies one — on the source's own identifier |
| FR-IM-11 | The system shall import no duplicate when a previously imported period is imported again |
| FR-IM-12 | The system shall create a connection to an external source storing only that source's connection reference and access token |
| FR-IM-13 | The system shall never store, log or transmit a credential for a financial institution |
| FR-IM-14 | The system shall synchronize accounts, credit cards and transactions from a Pluggy connection |
| FR-IM-15 | The system shall mark a connection as requiring reauthentication when the external source reports its authorization is no longer valid, and shall surface that state to the user |
| FR-IM-16 | The system shall revoke a connection on request, stopping further synchronization and leaving every already-imported record in place |
| FR-IM-17 | The system shall import transactions from an Excel workbook using a caller-supplied mapping of columns to transaction fields |
| FR-IM-18 | The system shall identify a PDF statement's layout automatically from the document's own content |
| FR-IM-19 | The system shall import a Nubank credit card invoice PDF according to §3.9.1 |
| FR-IM-20 | The system shall reject a PDF whose layout it does not recognize, with a reason naming the supported layouts, and shall import nothing from it |
| FR-IM-21 | The system shall re-queue any job left in Pending or Running when the process restarts |
| FR-IM-22 | The system shall permit a Failed job to be retried, producing no duplicate from the rows its earlier attempt already imported |
| FR-IM-23 | The system shall record every import job, connection change and revocation in the audit trail |

#### 3.9.1 Nubank credit card invoice layout

The first supported PDF layout. Its rules are specified here because they are testable assertions
about a real document, and because they establish the shape every later layout specification
follows. A sample invoice, with the structure below, is the fixture the parser is tested against.

**Document structure.** The invoice carries a cover page, payment-option and charges pages, a
summary page, and one or more transaction pages. Only the summary and transaction sections are
imported; the payment-option and regulatory pages are ignored by design.

| ID | Requirement |
| --- | --- |
| FR-IM-24 | The system shall recognize the layout from the issuer's identifying text and the invoice heading, without the caller declaring it |
| FR-IM-25 | The system shall read the invoice's due date, issue date and billing period from the invoice header, and shall create or match the statement for that period |
| FR-IM-26 | The system shall read the summary section's previous-invoice balance, payments received, purchase total, international transaction tax total and amount due, and shall assert that the imported lines reconcile to the amount due |
| FR-IM-27 | The system shall parse each transaction line as a day-and-month date, an optional masked card number, a description and a signed amount |
| FR-IM-28 | The system shall infer each transaction's year from the invoice's billing period, correctly resolving a period that spans a year boundary |
| FR-IM-29 | The system shall parse amounts in Brazilian format, with `.` as the thousands separator and `,` as the decimal separator |
| FR-IM-30 | The system shall treat both the ASCII hyphen and the Unicode minus sign `U+2212` as marking a negative amount |
| FR-IM-31 | The system shall parse an installment marker of the form `Parcela n/N` in a description, and shall record the transaction as installment `n` of `N` of the same plan |
| FR-IM-32 | The system shall parse a foreign-currency purchase's original amount, original currency and stated conversion rate from the lines following its description, and shall record all three alongside the billed amount |
| FR-IM-33 | The system shall associate an international transaction tax line with the purchase named in it, and shall associate a reversal of that tax with the same purchase as a negative amount |
| FR-IM-34 | The system shall parse a reversal line, recording it as a negative amount against the statement and retaining the original purchase reference the line names |
| FR-IM-35 | The system shall parse a credit adjustment line as a negative amount with no counterparty |
| FR-IM-36 | The system shall parse the payments section's lines as settlements of the previous statement rather than as expenses of this one |
| FR-IM-37 | The system shall ignore the per-cardholder subtotal lines, the page headers repeated on every page, and the regulatory notices, importing none of them as transactions |
| FR-IM-38 | The system shall reject the import, importing nothing, when the parsed lines do not reconcile to the invoice's stated amount due |

### 3.10 Attachments — `AT`

| ID | Requirement |
| --- | --- |
| FR-AT-01 | The system shall attach a file to a transaction owned by the acting user |
| FR-AT-02 | The system shall reject an attachment exceeding the configured maximum size, or whose content type is not in the configured allowed set |
| FR-AT-03 | The system shall store attachment content through a storage abstraction rather than in the relational database |
| FR-AT-04 | The system shall provide a filesystem-backed implementation of that abstraction |
| FR-AT-05 | The system shall provide an S3-compatible object-storage implementation of that abstraction |
| FR-AT-06 | The system shall permit a new storage backing to be added by implementing the same abstraction, with no change to any caller |
| FR-AT-07 | The system shall select the active storage backing from configuration |
| FR-AT-08 | The system shall serve an attachment only to the user who owns the transaction it is filed against |
| FR-AT-09 | The system shall remove the stored object when an attachment is hard-deleted, and shall leave it in place when the attachment is only soft-deleted |
| FR-AT-10 | The system shall never write attachment content to a log or include it in an export |
| FR-AT-11 | The system shall list the attachments filed against a transaction owned by the acting user, with pagination, including soft-deleted attachments only on explicit request |

### 3.11 Reporting and Analytics — `RP`

| ID | Requirement |
| --- | --- |
| FR-RP-01 | The system shall return any record set as a table with caller-supplied filtering, sorting and pagination |
| FR-RP-02 | The system shall aggregate transactions by period, at a caller-chosen granularity of day, week, month, quarter or year |
| FR-RP-03 | The system shall aggregate transactions by category, optionally rolling child categories up into their parent |
| FR-RP-04 | The system shall aggregate transactions by financial account, credit card, counterparty and tag |
| FR-RP-05 | The system shall return, with every aggregated bucket, the drill-down key that identifies the records behind it |
| FR-RP-06 | The system shall resolve a drill-down key into the next finer aggregation, and at the finest level into the individual transactions |
| FR-RP-07 | The system shall exclude soft-deleted records from every aggregate |
| FR-RP-08 | The system shall exclude transfers from income and expense aggregates |
| FR-RP-09 | The system shall express an aggregate spanning several currencies in a caller-chosen display currency, reporting the rate and rate date used for each conversion |
| FR-RP-10 | The system shall report a net position across financial accounts and investments net of credit card balances, in a caller-chosen display currency |
| FR-RP-11 | The system shall return an aggregate over one year of a user's transactions within the bound stated in NFR-04 |

### 3.12 Projections — `PJ`

| ID | Requirement |
| --- | --- |
| FR-PJ-01 | The system shall project cash flow over a caller-supplied horizon from recurring transactions, unbilled installments and scheduled statement settlements |
| FR-PJ-02 | The system shall mark every projected figure as projected, distinguishably from a recorded one, in any result that contains both |
| FR-PJ-03 | The system shall persist no projected figure as a transaction, a balance or any other recorded fact |
| FR-PJ-04 | The system shall report committed obligations — remaining installments and statements not yet settled — with the dates they fall due |
| FR-PJ-05 | The system shall recompute a projection from current data on every request |
| FR-PJ-06 | The system shall include, when the caller requests it, a component estimated from the user's own historical averages, labelled as estimated separately from committed amounts |

### 3.13 Export — `EX`

| ID | Requirement |
| --- | --- |
| FR-EX-01 | The system shall export a tabular query result to CSV |
| FR-EX-02 | The system shall export a tabular query result to Excel |
| FR-EX-03 | The system shall export a tabular query result to PDF |
| FR-EX-04 | The system shall execute an export as a job when its result exceeds the configured synchronous threshold, and shall respond with the job identifier |
| FR-EX-05 | The system shall write every monetary value in an export as an exact decimal with its currency, formatted for the requested locale |
| FR-EX-06 | The system shall include in an export only records owned by the requesting user |
| FR-EX-07 | The system shall exclude soft-deleted records from every export |
| FR-EX-08 | The system shall make an export's produced file available only to the user who requested it |
| FR-EX-09 | The system shall accept a request for a complete personal-data archive as a durable asynchronous job and report status and progress through its handle |
| FR-EX-10 | A personal-data archive shall contain every record in the requesting user's ownership graph, including profile, soft-deleted records, connection metadata, import evidence and outcomes, audit entries and export history |
| FR-EX-11 | A personal-data archive shall be a ZIP containing a manifest plus versioned JSON data and JSON Schema documents for every included entity kind |
| FR-EX-12 | A personal-data archive shall exclude password and recovery-code material, credential hashes, connection tokens and other token-, secret- or credential-valued fields, including sensitive fields nested in imported payloads |
| FR-EX-13 | A personal-data archive shall include each owned attachment as a file under the path named by its portable metadata |
| FR-EX-14 | A personal-data archive shall encode every monetary value as an invariant exact decimal string without floating-point conversion |
| FR-EX-15 | A personal-data archive shall be available only to its owner until its stated expiry; foreign, absent and expired handles shall return not-found |
| FR-EX-16 | The system shall restore a personal-data archive of schema version 1 into the acting user's account as a durable asynchronous job, and report its status and outcome through its handle |
| FR-EX-17 | An archive import shall run in one of two modes: *empty*, refused with `409 Conflict` while the account holds any record but its profile, and *replace*, which removes every record the account holds, as FR-BL-16's deletion does, before restoring |
| FR-EX-18 | An archive import shall keep every restored record's public identifier, creation and last-update timestamps and soft-deleted state, rebuild its references from the public identifiers the archive carries, restore each attachment's file, and set the profile's display name and display currency from the archive |
| FR-EX-19 | An archive import shall restore the financial, classification, planning, attachment and import-evidence records (import jobs and imported records); it shall not restore the local account, connections, connection resources, processing consents, audit entries or export history, which belong to the side that wrote the archive. The import is audited as one operation |
| FR-EX-20 | An archive import shall apply in one transaction: a refused or failed import leaves the account as it was, and importing the same archive again in replace mode produces the same account |
| FR-EX-21 | An archive import shall refuse, naming the reason and restoring nothing, an archive that is not a ZIP, has no readable manifest, declares another archive type or schema version, misses a part or file its manifest lists, holds a record its entity's rules refuse or a reference to a record it does not contain, or exceeds the configured maximum size |
| FR-EX-22 | The hosted API and the native core shall write archives with the same parts, record fields and attachment paths, so that each restores the other's |

### 3.14 Record Lifecycle and Audit — `RL`

| ID | Requirement |
| --- | --- |
| FR-RL-01 | The system shall support soft deletion for every user-owned entity |
| FR-RL-02 | The system shall exclude soft-deleted records from every balance, aggregate, projection, budget figure and export, while keeping them retrievable |
| FR-RL-03 | The system shall restore a soft-deleted record on request |
| FR-RL-04 | The system shall permit hard deletion only of a record that is already soft-deleted |
| FR-RL-05 | The system shall reject a hard deletion while any live record references the target |
| FR-RL-06 | The system shall record one audit entry for every attempted write, whether it succeeded or was refused, capturing the acting identity, the operation, the affected entity where one was resolved, the outcome, and on a refusal the reason |
| FR-RL-07 | The system shall draw an audit entry's reason from its own messages, never from caller-supplied input |
| FR-RL-08 | The system shall never modify or delete an audit entry, including when the entity it describes is hard-deleted |
| FR-RL-09 | The system shall return to a user the audit entries concerning their own records |
| FR-RL-10 | The system shall maintain a creation and a last-update timestamp on every entity |
| FR-RL-11 | The system shall fix a record's owner at creation and reject any operation that would change it |
| FR-RL-12 | The system shall list only the soft-deleted transactions, or only the soft-deleted financial accounts, of the acting user on request, so a client can show what is restorable without reading every live record |
| FR-RL-12 | Account erasure shall remove every owned financial, classification, planning, ingestion, connection, attachment, export and background-job record in one explicit dependency-ordered transaction; any failure shall leave the account entirely intact |
| FR-RL-13 | Audit entries shall identify an actor only by a random opaque subject reference held in a separate revocable mapping, and account erasure shall append its final non-identifying entry before destroying that mapping |

### 3.15 Plans and Billing — `BL`

Fortuna is free on the device. On a hosted instance whose configuration enables payments, keeping the data
on the server and Open Finance are sold as two plans through Moneta, the owner's billing system, which
Fortuna reaches only through `ArturRios.Billing.Moneta` (IR-29). A self-hosted instance runs without
payments. The plans are defined in §4.13.1 and the subscription states in §4.13.2.

| ID | Requirement |
| --- | --- |
| FR-BL-01 | The system shall run without payments unless its configuration enables them; without payments it shall read no Moneta setting, give every signed-in user every feature with no plan limit, and answer every subscription, billing and grant route `404 Not Found` |
| FR-BL-02 | The system shall tell any caller, without a session, whether payments are enabled and, when they are, the plans with their attachment allowance, connection allowance and prices, monthly and yearly, in every currency Moneta's catalogue holds for them, in minor units; prices are read from Moneta's catalogue, never from Fortuna's code or configuration, and no Moneta price identifier is returned |
| FR-BL-03 | The system shall read Moneta's catalogue at most once an hour, again one minute after a failed read, and keep answering with the last prices it read while Moneta cannot be reached; before the first successful read it shall return the plans with no prices |
| FR-BL-04 | The system shall keep one subscription per user profile, paid or granted, with its plan, its period (none for a grant), its state, the end of its current period or the end of its grant, a plan change Moneta has scheduled, and the date its server data is deleted once it has ended |
| FR-BL-05 | The system shall start a Moneta hosted checkout for a plan and a period chosen by a user signed in through Heimdall and answer its address, carrying the profile's public identifier as the checkout's reference with its proof in the checkout's metadata and the address Heimdall holds for the person as the customer's; it shall refuse a checkout while the profile's paid subscription is live (§4.13.2), and a paid subscription replaces a grant |
| FR-BL-06 | The system shall apply Moneta's events only once `ArturRios.Billing.Moneta` has verified their signature, each event once, never an event older than the last one applied to the same profile, acting on the subscription state the event carries and never on its type's name; it shall answer every authentic event, recording and acting on none that names no Fortuna profile |
| FR-BL-07 | The system shall send an allowed change of plan or period to Moneta and follow Moneta's timing: a bigger plan on the same period, or a longer period, applies at once, Moneta charging the prorated difference or crediting the unused time; a smaller plan on the same period, or a shorter period, applies at the end of the period already paid. The subscription changes only when Moneta's event arrives |
| FR-BL-08 | The system shall cancel a paid subscription at Moneta at the end of the period already paid on the user's request; the plan holds until then |
| FR-BL-09 | The system shall answer a session link to Moneta's customer area for a profile that has paid through Moneta, for the payment methods, bills, receipts, refunds, cancellation and paying an overdue bill |
| FR-BL-10 | The system shall report to a signed-in user their subscription: whether they have one, paid or granted, its plan, period, state and period or grant end, a scheduled change, whether it is cancelled at the period end, the date its server data is deleted, the attachment storage and connections used against the plan's allowance, and whether the account holds any record but its profile, so a client knows whether to offer moving a device's data up (FR-EX-17) |
| FR-BL-11 | With payments enabled, the system shall refuse every route that reads or writes a user's financial data, for a user signed in through Heimdall whose subscription does not admit using the server (§4.13.2), with `402 Payment Required` and the code `subscription-required`; the profile, plans, subscription, consent, personal-data archive, erasure and authentication routes stay open, so a user can always subscribe, take their data and leave |
| FR-BL-12 | With payments enabled, the system shall refuse creating or reauthenticating a Pluggy connection unless the user's plan includes Open Finance (`402`, `open-finance-required`), and creating one while the user holds 5 connections that are not removed (`409`, `connection-limit`) |
| FR-BL-13 | With payments enabled, the system shall refuse a Pluggy synchronization unless the plan includes Open Finance (`402`, `open-finance-required`), and while Moneta holds the subscription suspended (`402`, `payment-overdue`) |
| FR-BL-14 | With payments enabled, the system shall refuse an attachment, or an archive import, that would take the stored size of the user's attachments, soft-deleted ones included, past the plan's allowance, with `413 Content Too Large`, the code `attachment-quota`, the bytes stored and the allowance |
| FR-BL-15 | When a user's plan stops including Open Finance (a change to Sync applied, a subscription or grant ended, a grant removed), the system shall delete each of the user's connections' items at Pluggy and mark the connections removed, keeping everything they imported; a deletion Pluggy refuses or cannot take is retried until it succeeds |
| FR-BL-16 | When a subscription ends (Moneta reports it ended, a grant reaches its end or is removed), the system shall stop admitting the user to the server (FR-BL-11), keep their data, and delete it the configured number of days after the end (30 by default) unless the user subscribes again first; the deletion removes every record the user owns, as account erasure does, but keeps the profile and its subscription so the user can sign in and subscribe again |
| FR-BL-17 | The system shall email a user whose subscription has ended, through Hermes, when it ends and again the configured number of days before the deletion (7 by default), saying when the data is deleted and that the app can download it; a failed email is retried and never delays the deletion |
| FR-BL-18 | The system shall, once a day, end the grants past their end, read back from Moneta every paid subscription that is cancelled, past due or suspended and still not ended a day after its period end, ending it when Moneta answers that it has ended, and delete the data of the subscriptions whose deletion date has passed; a missed day is caught up by the next run and a run repeated the same day changes nothing |
| FR-BL-19 | The system shall let only the installation administrator grant a user a plan without payment, until a date or with no end, and remove a grant; a grant is refused while the user's paid subscription is live |
| FR-BL-20 | The system shall cancel a user's live paid subscription at Moneta at once when the user's account is erased (UC-78) |
| FR-BL-21 | The system shall keep, on the user's profile, the email address of the person's Heimdall identity, read from Heimdall's record of the person with their own token on their first request once payments are enabled, and use it only for the checkout's customer address and the emails of FR-BL-17 |
| FR-BL-22 | The system shall answer `503 Service Unavailable` with the code `billing-unavailable` when Moneta cannot be reached for a checkout, a plan change, a cancellation or a customer-area link, and change nothing |
| FR-BL-23 | The system shall list the instance's user profiles to the installation administrator, paged, with each one's public identifier, display name, email address, creation date and subscription (source, plan, state, end and deletion date), and nothing of their financial data |
| FR-BL-24 | Fortuna's documentation site shall publish, before payments are enabled on any instance, pages with the features, the plans and their prices, the terms, the refund policy and the privacy notice; the terms and the privacy notice shall name the Owner as the seller, Stripe as the processor of card payments and Moneta as the Owner's own billing system, and name no merchant of record; the refund policy shall state Moneta's refund rules (BR-53). The wording is the Owner's to approve |

### 3.16 Sync — `SY`

A subscriber, or a user granted a plan, may keep a **local copy** of their data in the native core on a
device, use it offline, and have it synced with the server, whose copy stays the real one (BR-58). The core
records each write made in a local copy in an **outbox**, which the client replays against the server; the
server keeps a **change journal**, from which the client takes in every change made elsewhere. Import jobs,
imported records and reconciliation stay on the server; a transaction's reconciliation fields travel as
plain fields of the transaction. The device's side — its mode, the sync loop and the
conflict list on screen — is specified in fortuna-ui's requirements. The journal is in §4.14, the routes and
headers in §5.12 and the core's replica operations in §5.13.

| ID | Requirement |
| --- | --- |
| FR-SY-01 | While local copies are enabled (FR-SY-19), the system shall keep a change journal holding one row per synced record of an account — its resource, public identifier, sequence, kind (*upsert* or *purge*) and the replay identifier of the request that last changed it (FR-SY-16) — and shall replace a record's row with one under a new sequence in the same transaction as every write to that record; a purge row is the record's tombstone |
| FR-SY-02 | The system shall take an account's sequences from a counter of that account updated inside the write's transaction, so that one account's writes commit in sequence order and a change committed in the same instant as another is never missed by a cursor; writes of different accounts shall not wait on each other |
| FR-SY-03 | A synced record's version shall be its current sequence in the journal; the business tables shall carry no version of their own |
| FR-SY-04 | The system shall journal every write to a synced record, whoever makes it: derived records and cascades, Pluggy synchronizations, imports processed on the server, the archive import (FR-EX-16), background jobs, and bulk statements such as category reassignment, counterparty merging, replace-mode restore and the deletion of FR-BL-16; an operation that commits several times shall journal each part in the transaction it commits in (IR-31) |
| FR-SY-05 | The system shall journal exchange rates as instance data: rows with no owner, sequenced by an instance-wide counter of their own |
| FR-SY-06 | The system shall answer the acting user's change feed after a cursor: the account's journal rows after it, in sequence order, at most the requested limit (500 by default, at most 1 000), each with its resource, public identifier, version and kind and, for an upsert, the record's current body in the personal-data archive's record format, a purge carrying none; then the exchange rates changed after the cursor's rate part; with the new cursor and whether more remain |
| FR-SY-07 | A cursor shall be opaque to the client and encode the account's and the exchange rates' sequences; a cursor that is not one of the acting user's shall be refused as invalid input |
| FR-SY-08 | The system shall answer, for chosen public identifiers, each record's current body and version, or *purged* for an identifier the account holds no record under, another user's included (FR-ID-08); it shall take at most 200 identifiers per call and refuse more as invalid input |
| FR-SY-09 | The system shall keep a tombstone for the configured number of days (180 by default) and then remove it; a cursor older than the tombstones kept — one that a removed tombstone came after — shall be answered `410 Gone`, and the client then sends its pending changes and takes a fresh copy (FR-SY-21) |
| FR-SY-10 | The system shall accept on every write, from any client, a `Fortuna-Assigned-Ids` header: a JSON map from a role to a public identifier for the records the write creates — `id` for the main record, and `outbound`, `inbound`, `transfer`, `charge:{n}`, `statement:{cardId}:{closingDate}`, `occurrence:{ruleId}:{date}`, `counterparty:{normalizedName}`, `tag:{normalizedName}`, `category:{normalizedPath}`, `category:transfers`, `movement` and `transaction` for derived records — and create each record under its role's identifier, or under a new random one when the map names none. The hosted API and the native core shall implement the same roles, pinned by shared test fixtures |
| FR-SY-11 | The system shall refuse an assigned identifier that is not a well-formed GUID as invalid input, and one another account uses, or another resource of the same account uses, with `409 Conflict`, code `id-taken`, saying nothing about the record that has it |
| FR-SY-12 | The system shall treat a create whose `id` already names a record of the same account and resource as already applied, answering the existing record unchanged |
| FR-SY-13 | When a write finds an existing record by natural key instead of creating its role's record — a statement by card and closing date; a counterparty, tag or category by normalized name; the "Transfers" category; a recurring occurrence by rule and date — the system shall use the existing record and report the assigned identifier and the existing record's in a `Fortuna-Superseded` header (`{deviceId: serverId}`) |
| FR-SY-14 | The system shall answer every write with a `Fortuna-Versions` header: the new version of each record it changed and the identifiers it purged, the current version of each server record named in `Fortuna-Superseded` and of a create answered as already applied (FR-SY-12), and, as *observed*, the identifiers among those whose version it reports without having written them, whose current body the client reads (FR-SY-08) before it takes their version. A write that changes more than 1 000 records, and whose journal rows are one unbroken run of the account's sequences, names that range of the change feed instead, which the client reads; one whose rows have a gap (it committed more than once with another writer's change between) lists them all. An assigned identifier the write neither created a record under nor superseded is *dropped* |
| FR-SY-15 | The system shall compare an update's, delete's, restore's or purge's `If-Match` header, when present, with the target's current version (0 for a record never journaled), and refuse the write when the current version is greater than that version with `412 Precondition Failed`, code `changed-since`, changing nothing; a write without `If-Match` shall behave as before, the last writer winning |
| FR-SY-16 | The system shall keep, for a write carrying a `Fortuna-Replay-Id` header, a receipt per account and replay identifier — the status, the response headers and the body — written right after the write commits and kept the configured number of days (90 by default), or until the deletion of FR-BL-16; a repeat of that replay identifier shall be answered from the receipt and applied no second time |
| FR-SY-17 | A repeat that finds no receipt but finds its target's journal row carrying its replay identifier shall be answered as applied, with the current versions |
| FR-SY-18 | The system shall apply a replayed write by its own rules and data, converting a foreign-currency amount at its own rate; that result is the server's (BR-58), reaches the device through the feed and is not a refusal |
| FR-SY-19 | The system shall offer local copies only while its configuration enables them (`FORTUNA_SYNC_ENABLED`, off by default), and shall refuse to start with them enabled unless it runs on PostgreSQL with Heimdall sign-in and local accounts disabled; it shall say whether they are enabled in `GET /api/server` (FR-BL-02), and while they are not it shall answer the sync routes `404 Not Found` and write no change journal |
| FR-SY-20 | With payments enabled, the sync routes shall need the user's subscription to admit the server, as every route on the user's financial data does (FR-BL-11): otherwise `402 Payment Required`, code `subscription-required`. A grant admits the server; without payments nothing is gated |
| FR-SY-21 | The system shall read the account's cursor before it builds a personal-data archive (FR-EX-09) and report that cursor with the finished archive, so that a local copy started from the archive takes in through the feed every change made after that read |
| FR-SY-22 | The system shall remove, once a day, the tombstones and replay receipts older than their retention (IR-32); an account's erasure (FR-RL-12) shall remove its journal rows, counter and receipts with it, while the deletion of FR-BL-16 and a replace-mode archive import leave a tombstone for each record they remove, and the deletion of FR-BL-16 also removes the account's replay receipts and superseded-id mappings |
| FR-SY-23 | The native core shall hold a local copy only once started as one, and keep then a replica marker with the server's address, the Heimdall subject the copy was made for and the cursor, which it reports, so that the client replays the outbox only under that subject's session (BR-60); a replica operation (§5.13) other than starting a copy shall answer `409 Conflict`, code `not-a-replica`, outside a local copy |
| FR-SY-24 | The native core shall take, when a local copy is started, a device key of 32 random bytes, which the client keeps in the platform's secure store beside the session token, keep only its hash, and open a session on the copy with that key and no password. The key authenticates the client to the core; the database file is not encrypted on disk, as in free local mode |
| FR-SY-25 | The native core shall fill the assigned-identifier map (FR-SY-10) for every write it executes, with the identifiers it assigned, derived records' included, and return it with the response |
| FR-SY-26 | In a local copy, the native core shall record each successful write in its outbox in the same transaction as the write — sequence, replay identifier, method, route, query, body (an upload with its bytes, file name and content type), the assigned-identifier map and the base version of each record the write targets — so that a write and its entry commit together or not at all; reads, exports, reports and refused writes shall add no entry |
| FR-SY-27 | The native core shall keep, for each record of a local copy, the version the server last delivered or returned for it, and take an outbox entry's base versions from them |
| FR-SY-28 | The native core shall refuse in a local copy, with `409 Conflict`, code `replica-server-only`, doing no work and adding no outbox entry, every route the client sends to the server instead: the file imports (Excel, PDF), the import jobs, their retry and review, reconciliation, recording a manual exchange rate, the personal-data import, erasure, and the local-account routes |
| FR-SY-29 | The native core shall give the client its pending outbox entries in order, and settle an entry the server accepted: store the versions the server returned, rewrite each superseded identifier in every record that refers to it and then remove the device's record, and remove each dropped record |
| FR-SY-30 | The native core shall move an entry the server refused to a conflict list, with the server's status and message, and with it, unsent, every later pending entry whose route or body names a record a moved entry touched or created, transitively, with the reason "depends on a refused change"; only then, in the same operation, shall it take in the server's current state of the records the refused entry touched or created (FR-SY-08), which no pending entry then touches. It shall list conflicts oldest first, so a dependent change is redone after the one it depends on, record the new reason of a conflict redone and refused again, and remove a conflict only when the client reports it redone, bringing in the server's answer (the superseded ids rewritten and the records the client read applied at their versions, with no base version substituted), or the user discards it |
| FR-SY-31 | The native core shall apply a page of feed entries verbatim — an upsert by public identifier keeping the server's timestamps, lifecycle state and server-owned fields through the archive's record mapping, or a purge — applying a profile entry to the core's own profile as the archive import does, running no business rule, adding no outbox entry, and storing each record's version and the new cursor; it shall refuse a page with `409 Conflict`, code `outbox-not-empty`, while any outbox entry is pending |
| FR-SY-32 | After the last page of a catch-up, the native core shall recompute the statement offsets of every statement whose record or charges changed in it, so that its totals equal the server's stored ones; applying an entry twice shall leave the copy as applying it once |
| FR-SY-33 | The native core shall start a local copy only in an empty database, by importing the archive of FR-SY-21 (FR-EX-16, natively) in replica mode, which skips the import jobs and imported records, and recording the cursor reported with it |
| FR-SY-34 | The native core shall, on the client's request, either end a local copy keeping its data — its pending changes stay applied, its outbox and conflict list are dropped once the client has told the user how many changes will not reach the server, and it becomes free local data that a local account then opens — or erase the copy and its device key, with or without the device key (a copy whose key is lost is forgotten), refusing while entries are pending unless the client says to discard them (`discardPending`); in a database with no copy and no local account, forgetting clears leftovers as the start's own rule defines them — any leftover work row of a copy (outbox, conflict, statement to recompute or id to refresh), more than one profile, or records no single profile can adopt — erasing every profile as an erasure does and every work row with them, and it refuses, touching nothing, the data a copy ended keeping (exactly one profile and no work row, which the next local account opens), an empty database and a local account |
| FR-SY-35 | With sync on, the server shall refuse, before it runs, every write that carries a replay id unless it also carries the sending copy's feed cursor and that cursor names the caller's current account: a missing or malformed cursor with 400 `invalid-cursor`, and a cursor of another account — a copy taken before the account was erased — with 409 `copy-account-erased`, so a copy's unsent changes never reach the new, empty account of a person who erased theirs. |
| FR-SY-36 | The native core shall answer, without a session, whether it holds a local copy, a local account, the data a copy ended keeping (which the next local account opens), or rows no account there can open, using the same rule its start uses — a start is refused whenever it holds any of them — so that a client can decide before downloading the server's archive |

---

## 4. Data Model

### 4.0 Identifier Strategy

Every independently addressable entity carries two identifiers:

- **`Id`** — an auto-incrementing `bigint`, the physical primary key used for storage and every
  foreign key. Never exposed outside the database.
- **`PublicId`** — a GUID generated at creation, used everywhere the entity is addressed from
  outside the database: API path segments, request and response bodies, export contents, and job
  payloads.

Rows that are not independently addressable carry only an internal `Id`: join rows
(`TRANSACTION_TAG`), and rows reached solely through their parent (`RECOVERY_CODE`,
`IMPORTED_RECORD`, `INVESTMENT_VALUATION`). An imported record is addressable through its job, not
by an identifier of its own.

The split keeps record counts and creation order — which a raw auto-increment key reveals — out of
anything a caller can see. For a system holding financial history, "this user has 4,182
transactions" is itself information that need not leak.

### 4.1 Entity Relationship Diagram

```mermaid
erDiagram
    USER ||--o{ FINANCIAL_ACCOUNT : owns
    USER ||--o{ CREDIT_CARD : owns
    USER ||--o{ INVESTMENT : owns
    USER ||--o{ TRANSACTION : owns
    USER ||--o{ CATEGORY : owns
    USER ||--o{ TAG : owns
    USER ||--o{ COUNTERPARTY : owns
    USER ||--o{ BUDGET : owns
    USER ||--o{ GOAL : owns
    USER ||--o{ CONNECTION : owns
    USER ||--o{ AUDIT_ENTRY : concerns
    USER ||--o| LOCAL_ACCOUNT : "may have"

    LOCAL_ACCOUNT ||--o{ RECOVERY_CODE : "is recovered by"

    CURRENCY ||--o{ FINANCIAL_ACCOUNT : denominates
    CURRENCY ||--o{ CREDIT_CARD : denominates
    CURRENCY ||--o{ INVESTMENT : denominates
    CURRENCY ||--o{ EXCHANGE_RATE : "is base of"

    FINANCIAL_ACCOUNT ||--o{ TRANSACTION : records
    CREDIT_CARD ||--o{ TRANSACTION : records
    CREDIT_CARD ||--o{ STATEMENT : bills
    STATEMENT ||--o{ TRANSACTION : contains
    STATEMENT }o--o| TRANSACTION : "is settled by"

    TRANSACTION }o--|| CATEGORY : classifies
    TRANSACTION }o--o| COUNTERPARTY : "is paid to"
    TRANSACTION ||--o{ TRANSACTION_TAG : "is labelled by"
    TAG ||--o{ TRANSACTION_TAG : labels
    TRANSACTION ||--o{ ATTACHMENT : evidences
    TRANSACTION }o--o| INSTALLMENT_PLAN : "is part of"
    TRANSACTION }o--o| RECURRING_TRANSACTION : "was generated by"
    TRANSACTION }o--o| IMPORTED_RECORD : "derives from"
    TRANSFER ||--|| TRANSACTION : "outbound leg"
    TRANSFER ||--|| TRANSACTION : "inbound leg"

    CATEGORY ||--o{ CATEGORY : nests
    BUDGET ||--o{ CATEGORY : covers
    GOAL ||--o{ FINANCIAL_ACCOUNT : "counts toward"

    INVESTMENT ||--o{ INVESTMENT_TRANSACTION : moves
    INVESTMENT ||--o{ INVESTMENT_VALUATION : values

    DATA_SOURCE ||--o{ CONNECTION : "is reached by"
    CONNECTION ||--o{ IMPORT_JOB : runs
    IMPORT_JOB ||--o{ IMPORTED_RECORD : yields
```

### 4.2 User Fields

| Field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK, identity | Internal key. |
| PublicId | `uuid` | Required, unique | External identifier. |
| ExternalSubject | `text` | Unique, nullable | The Heimdall subject claim this profile was provisioned from. Null for a local-account-only profile. |
| DisplayName | `varchar(200)` | Required | Shown in the client; sourced from the token on provisioning. |
| Email | `varchar(320)` | Nullable | The Heimdall identity's address, read from Heimdall with the person's token; used only for billing (FR-BL-21). Null for a local-account profile. |
| DisplayCurrencyId | `bigint` | FK → Currency, required | The currency multi-currency aggregates default to. |
| IsDeleted | `boolean` | Required, default false | Soft-deletion flag. |
| CreatedAt / UpdatedAt | `timestamptz` | Required | Lifecycle timestamps. |

### 4.3 Local Account and Recovery Code Fields

| Field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK | Internal key. |
| PublicId | `uuid` | Required, unique | External identifier. |
| UserId | `bigint` | FK → User, required, unique | The profile this local identity authenticates. |
| Name | `varchar(200)` | Required, unique per installation | Local login name. |
| SecretHash / Salt | `bytea` | Required | The local secret, hashed. Never returned. |
| StorageMode | `smallint` | Required | In-memory, or the operating system credential store. |
| CreatedAt / UpdatedAt | `timestamptz` | Required | Lifecycle timestamps. |

| Recovery Code field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK | Internal key; a recovery code is never addressed by identifier. |
| LocalAccountId | `bigint` | FK → LocalAccount, required | Owning account. |
| CodeHash | `bytea` | Required | The code, hashed. Returned in the clear only in the response that generates it. |
| UsedAt | `timestamptz` | Nullable | Set when consumed; a code with a value here is spent. |

### 4.4 Currency and Exchange Rate Fields

| Field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK | Internal key. |
| Code | `char(3)` | Required, unique | ISO 4217 code. |
| Name | `varchar(100)` | Required | Display name. |
| MinorUnitDigits | `smallint` | Required, 0–4 | Decimal places the currency is rounded to. |

| Exchange Rate field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK | Internal key. |
| BaseCurrencyId / QuoteCurrencyId | `bigint` | FK → Currency, required, different | The pair. |
| Rate | `numeric(19,8)` | Required, > 0 | Units of quote per unit of base. |
| RateDate | `date` | Required | The date the rate is published for. Unique with the pair and source. |
| Source | `smallint` | Required | Published, or manually entered. A manual rate takes precedence (FR-CU-08). |

### 4.5 Financial Account Fields

| Field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| UserId | `bigint` | FK → User, required | Owner; immutable. |
| Name | `varchar(200)` | Required, unique per live account of the user | Display name. |
| Institution | `varchar(200)` | Nullable | Bank or holder. |
| AccountType | `smallint` | Required | Checking, savings, cash, other. |
| CurrencyId | `bigint` | FK → Currency, required | Immutable after creation. |
| OpeningBalance | `numeric(19,4)` | Required | May be zero or negative. |
| IsDeleted | `boolean` | Required | Soft-deletion flag. |
| CreatedAt / UpdatedAt | `timestamptz` | Required | Lifecycle timestamps. |

There is no balance column. A balance is always computed (FR-AC-07, FR-AC-08).

### 4.6 Credit Card and Statement Fields

| Field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| UserId | `bigint` | FK → User, required | Owner; immutable. |
| Name | `varchar(200)` | Required, unique per live card of the user | Display name. |
| Issuer | `varchar(200)` | Required | Card issuer. |
| CurrencyId | `bigint` | FK → Currency, required | Immutable after creation. |
| CreditLimit | `numeric(19,4)` | Required, > 0 | Total limit. |
| ClosingDay / DueDay | `smallint` | Required, 1–31 | Billing cycle anchors. |
| LastFourDigits | `char(4)` | Nullable | Used to match imported lines to a card. |
| IsDeleted | `boolean` | Required | Soft-deletion flag. |

| Statement field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| CreditCardId | `bigint` | FK → CreditCard, required | Owning card. |
| PeriodStart / PeriodEnd | `date` | Required | The billing cycle. Unique per card. |
| ClosingDate / DueDate | `date` | Required | As printed on the invoice. |
| PreviousBalance / PaymentsReceived / PurchaseTotal / ForeignTaxTotal / OtherEntries / AmountDue | `numeric(19,4)` | Required | The summary figures, reconciled against the imported lines (FR-IM-26). |
| Status | `smallint` | Required | Open, Closed, Settled. |
| SettlementTransactionId | `bigint` | FK → Transaction, nullable | The payment that settled it. |

### 4.7 Investment Fields

| Field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| UserId | `bigint` | FK → User, required | Owner; immutable. |
| Instrument | `varchar(200)` | Required, unique per live investment of the user | What is held. |
| Institution | `varchar(200)` | Nullable | Broker or custodian. |
| InvestmentType | `smallint` | Required | Fixed income, equity, fund, other. |
| CurrencyId | `bigint` | FK → Currency, required | Immutable after creation. |
| IsDeleted | `boolean` | Required | Soft-deletion flag. |

| Investment movement / valuation field | Type | Constraints | Description |
| --- | --- | --- | --- |
| InvestmentId | `bigint` | FK, required | Owning investment. |
| MovementType | `smallint` | Required (movement only) | Contribution, withdrawal, yield, fee. |
| Amount | `numeric(19,4)` | Required, > 0 (movement only) | Direction carried by the type. |
| Value | `numeric(19,4)` | Required (valuation only) | Recorded position value. |
| OccurredOn / ValuedOn | `date` | Required | When it happened, or what date the value is for. |

### 4.8 Transaction Fields

| Field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| UserId | `bigint` | FK → User, required | Owner; immutable. |
| FinancialAccountId | `bigint` | FK, nullable | Set when the transaction is against an account. |
| CreditCardId | `bigint` | FK, nullable | Set when it is a card charge. Exactly one of the two is set. |
| StatementId | `bigint` | FK → Statement, nullable | The cycle it was billed in. |
| CategoryId | `bigint` | FK → Category, required | Classification. |
| CounterpartyId | `bigint` | FK, nullable | Merchant, payer or payee. |
| Direction | `smallint` | Required | Expense or earning. |
| Amount | `numeric(19,4)` | Required, > 0 | Always positive; the sign lives in `Direction`. |
| CurrencyId | `bigint` | FK → Currency, required | Equal to the owning account's or card's currency. |
| OriginalAmount / OriginalCurrencyId / AppliedRate / RateDate | `numeric(19,4)` / `bigint` / `numeric(19,8)` / `date` | Nullable, all four set together | The foreign-currency original and the conversion that produced `Amount`. |
| OccurredOn | `date` | Required, not more than one day ahead | Transaction date. |
| Description | `varchar(500)` | Nullable | Free text. |
| InstallmentPlanId / InstallmentNumber | `bigint` / `smallint` | Nullable, set together | Which installment of which plan. |
| RecurringTransactionId | `bigint` | FK, nullable | The rule that materialized it. |
| ImportedRecordId | `bigint` | FK, nullable | The raw record it derives from. |
| SourceType | `smallint` | Required | Manual, Pluggy, Excel, PDF. |
| IsReconciled | `boolean` | Required, default false | Matched against an imported record. |
| IsManuallyCorrected | `boolean` | Required, default false | An imported transaction has since been corrected by its owner. |
| IsLateArriving | `boolean` | Required, default false | Attached to a later statement than its date implies (FR-CC-08). |
| IsDeleted | `boolean` | Required | Soft-deletion flag. |

### 4.9 Transfer, Installment Plan and Recurring Transaction Fields

| Transfer field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| OutboundTransactionId / InboundTransactionId | `bigint` | FK → Transaction, required, different | The paired legs. Created and deleted together. |
| AppliedRate / RateDate | `numeric(19,8)` / `date` | Nullable, set together | The conversion, when the two accounts differ in currency. |

| Installment Plan field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| CreditCardId | `bigint` | FK, required | Card the purchase was made on. |
| TotalAmount | `numeric(19,4)` | Required, > 0 | Purchase total; the installments sum to it exactly. |
| InstallmentCount | `smallint` | Required, ≥ 2 | Number of parts. |
| PurchasedOn | `date` | Required | Purchase date. |

| Recurring Transaction field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| Frequency | `smallint` | Required | Weekly, monthly, quarterly, yearly. |
| StartsOn / EndsOn | `date` | Start required; end nullable and not before start | Schedule bounds. |
| LastMaterializedOn | `date` | Nullable | The idempotency anchor for FR-TX-22. |
| Template fields | — | — | Amount, direction, account or card, category, counterparty and description applied to each occurrence. |

### 4.10 Classification and Planning Fields

| Category field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| UserId | `bigint` | FK, required | Owner. |
| ParentCategoryId | `bigint` | FK → Category, nullable | Parent; no cycles (FR-CT-03). |
| Name | `varchar(200)` | Required, unique among live siblings | Display name. |

`TAG` and `COUNTERPARTY` carry the same identifier, owner, name and soft-deletion shape;
`COUNTERPARTY` additionally holds a `NormalizedName` used for matching (FR-CT-10).
`TRANSACTION_TAG` is a join row with no `PublicId`.

| Budget field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Amount | `numeric(19,4)` | Required, > 0 | The ceiling. |
| CurrencyId | `bigint` | FK, required | Currency of the ceiling. |
| PeriodType / PeriodStart | `smallint` / `date` | Required | Monthly, quarterly, yearly, from a start. |

| Goal field | Type | Constraints | Description |
| --- | --- | --- | --- |
| TargetAmount | `numeric(19,4)` | Required, > 0 | The target. |
| TargetDate | `date` | Required, future at creation | When it is due. |

### 4.11 Ingestion Fields

| Connection field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| UserId | `bigint` | FK, required | Owner. |
| DataSourceType | `smallint` | Required | Which source this reaches. |
| ExternalReference | `varchar(200)` | Required, unique per user and source | The source's own connection identifier. |
| AccessTokenCipher | `bytea` | Nullable | The source's access token, encrypted at rest. Never a bank credential (FR-IM-13). |
| Status | `smallint` | Required | Active, RequiresReauthentication, Revoked. |

| Processing Consent field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| UserId | `bigint` | FK, required | Owner; unique together with purpose. |
| Purpose | `smallint` | Required, `ExternalDataProcessing` | The recognized processing purpose (FR-ID-38). |
| Version | `varchar(50)` | Required | Exact disclosure version explicitly granted (FR-ID-39). |
| GrantedAt / UpdatedAt | `timestamptz` | Required | The current decision time and its last replacement time. |

| Import Job field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| UserId | `bigint` | FK, required | Owner. |
| ConnectionId | `bigint` | FK, nullable | Null for a file import. |
| SourceType | `smallint` | Required | Pluggy, Excel, PDF. |
| Status | `smallint` | Required | Pending, Running, Completed, Failed. |
| PeriodStart / PeriodEnd | `date` | Nullable | The range requested. |
| ImportedCount / DuplicateCount / RejectedCount | `integer` | Required, default 0 | Per-row outcome totals (FR-IM-05). |
| FailureReason | `varchar(1000)` | Nullable | Set when Failed; drawn from application messages only. |

| Imported Record field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK | Internal key; reached through its job. |
| ImportJobId | `bigint` | FK, required | Producing job. |
| RawPayload | `jsonb` | Required, immutable | Exactly as received (FR-IM-07). |
| ExternalId | `varchar(200)` | Nullable | The source's own record identifier, when it supplies one. |
| Outcome | `smallint` | Required | Imported, Duplicate, Rejected. |
| RejectionReason | `varchar(1000)` | Nullable | Why the row was rejected. |

### 4.12 Attachment and Audit Fields

| Attachment field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id / PublicId | `bigint` / `uuid` | PK / unique | Identifiers. |
| TransactionId | `bigint` | FK, required | What it evidences. |
| FileName | `varchar(300)` | Required | Original file name. |
| ContentType | `varchar(150)` | Required, in the allowed set | MIME type. |
| SizeInBytes | `bigint` | Required, within the configured maximum | File size. |
| StorageKey | `varchar(500)` | Required | Opaque key in the active store — a path or an object key. |
| IsDeleted | `boolean` | Required | Soft-deletion flag; the object survives until hard deletion (FR-AT-09). |

| Audit Entry field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK | Internal key. Append-only; no update, no delete. |
| SubjectReference | `uuid` | Nullable, no FK | A random opaque audit subject; retained after erasure but unlinkable once its separate mapping is destroyed. |
| Operation | `varchar(150)` | Required | What was attempted. |
| EntityType / EntityPublicId | `varchar(100)` / `uuid` | Nullable | The target, where one was resolved. |
| Outcome | `smallint` | Required | Succeeded or Refused. |
| Reason | `varchar(1000)` | Nullable | On refusal, from the application's own messages (FR-RL-07). |
| OccurredAt | `timestamptz` | Required | When. |

`AUDIT_SUBJECT` maps one internal user key to one random `SubjectReference`. It is operationally
required for owner-scoped audit reads but contains no audit facts itself. Account erasure deletes
this mapping; audit rows have no user foreign key, name, external subject, credential or record
content and therefore remain append-only without continuing to identify the erased person.

### 4.13 Subscription and Billing Event Fields

| Subscription field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK | Internal key. Not addressable: a profile has at most one. |
| UserId | `bigint` | FK → User, unique | The profile it belongs to. |
| Source | `smallint` | Required | `Paid` (through Moneta) or `Grant` (UC-90). |
| Plan | `smallint` | Required | `Sync` or `SyncOpenFinance` (§4.13.1). |
| Period | `smallint` | Nullable | `Monthly` or `Yearly`; none for a grant. |
| State | `smallint` | Required | §4.13.2. |
| CurrentPeriodEndsAt | `timestamptz` | Nullable | The end of the period paid, or of a grant; none for a grant with no end. |
| CancelsAtPeriodEnd | `boolean` | Required | Cancelled, holding its plan until the period end. |
| ScheduledPlan / ScheduledPeriod / ScheduledAt | `smallint` / `smallint` / `timestamptz` | Nullable | A change Moneta applies at the period end. |
| ProviderSubscriptionId / ProviderCustomerId | `varchar(200)` | Nullable | Moneta's identifiers; none for a grant. |
| EndedAt | `timestamptz` | Nullable | When it ended. |
| DataDeletesAt / DataDeletedAt | `timestamptz` | Nullable | When the server data is, or was, deleted (FR-BL-16). |
| EndEmailSentAt / WarningEmailSentAt | `timestamptz` | Nullable | The emails of FR-BL-17. |
| LastEventAt | `timestamptz` | Nullable | When the last Moneta event applied occurred; older events are not applied. |
| UpdatedAt | `timestamptz` | Required, concurrency token | Last change. |

| Billing Event field | Type | Constraints | Description |
| --- | --- | --- | --- |
| Id | `bigint` | PK | Internal key. |
| Provider / ProviderEventId | `varchar(50)` / `varchar(200)` | Required, unique together | Moneta's event, recorded once (FR-BL-06). |
| EventType | `varchar(100)` | Required | As Moneta names it; recorded, never acted on. |
| OccurredAt / ReceivedAt | `timestamptz` | Required | When Moneta and Fortuna saw it. |
| UserId | `bigint` | FK → User, nullable | The profile it applied to; cleared on erasure. |
| Applied | `boolean` | Required | Whether it changed the subscription. |

A user's erasure (UC-78) removes their subscription and clears `UserId` on their billing events, which hold
nothing else about them.

#### 4.13.1 Plans

| Plan | Moneta code | Attachments | Connections | Open Finance | Monthly | Yearly |
| --- | --- | --- | --- | --- | --- | --- |
| `Sync` | `sync` | 1 GiB | 0 | No | $4 / R$ 19,90 | $40 / R$ 199,00 |
| `SyncOpenFinance` | `sync-open-finance` | 1 GiB | 5 | Yes | $10 / R$ 49,90 | $100 / R$ 499,00 |

The allowances are Fortuna's, in code; 1 GiB is 1 073 741 824 bytes. The prices are the amounts in Moneta's
catalogue, shown here as the owner set them; Fortuna reads them from Moneta (FR-BL-02) and never from this
table. There is no free trial.

#### 4.13.2 Subscription States

| State | From Moneta's state | Admits the server | Pluggy synchronization | The app says |
| --- | --- | --- | --- | --- |
| `Active` | Active, Trialing | Yes | Yes, with Open Finance | The plan, and the renewal or the end if cancelled |
| `PastDue` | PastDue | Yes | Yes, with Open Finance | The payment is late; Moneta retries it |
| `Suspended` | Suspended (`Unpaid`) | Yes | No (FR-BL-13) | The payment is overdue; pay it in the customer area |
| `Ended` | Canceled, IncompleteExpired, TrialEnded, Paused | No | No | The date the server data is deleted |

A grant is `Active` until its end, then `Ended`. A subscription is **live** while it is not `Ended`. Moneta's
`Incomplete` and unknown states are recorded and not applied.

### 4.14 Sync Fields

The tables below hold what §3.16 needs. Their exact layouts — types, keys and indexes — are the plans' to
settle.

| Sync Change field (`sync_change`) | Type | Constraints | Description |
| --- | --- | --- | --- |
| UserId | `bigint` | FK → User, nullable | The account; none for an exchange rate (FR-SY-05). |
| Resource | `text` | Required | The record's kind, as the personal-data archive names it. |
| PublicId | `uuid` | Required, unique with the account and resource | The record: one row per record. |
| Sequence | `bigint` | Required | The record's version (FR-SY-03), replaced on every write. |
| Kind | `smallint` | Required | `Upsert`, or `Purge` for a tombstone. |
| ReplayId | `text` | Nullable | The replay identifier of the request that last changed the record (FR-SY-17). |
| ChangedAt | `timestamptz` | Required | When; a tombstone's retention counts from it (FR-SY-09). |

| Sync Account field (`sync_account`) | Type | Constraints | Description |
| --- | --- | --- | --- |
| UserId | `bigint` | FK → User, unique, nullable | The account whose counter it is; one row with none is the exchange rates' counter. |
| LastSequence | `bigint` | Required | The last sequence taken. Updated inside every write's transaction, its row lock orders the account's writes (FR-SY-02). |
| RemovedThrough | `bigint` | Required | The sequence of the newest tombstone removed; a cursor before it is answered `410 Gone` (FR-SY-09). |

| Replay Receipt field | Type | Constraints | Description |
| --- | --- | --- | --- |
| UserId | `bigint` | FK → User, required | The account. |
| ReplayId | `text` | Required, unique with the account | The `Fortuna-Replay-Id` of the write. |
| Status / Headers / Body | — | Required | The answer the write was given, repeated to a repeat (FR-SY-16). |
| CreatedAt | `timestamptz` | Required | Its retention counts from it (90 days by default). |

The native core keeps a local copy's state in its own schema (IR-26):

| Replica field | Description |
| --- | --- |
| ServerAddress | The server the copy syncs with. |
| Subject | The Heimdall subject the copy was made for (FR-SY-23). |
| Cursor | The feed cursor after the last page applied. |
| DeviceKeyHash | The device key's hash (FR-SY-24). |
| Record versions | Each record's version, as the server last delivered or returned it (FR-SY-27); how they are stored is the plans'. |

| Outbox Entry field (`native_replica_outbox`) | Description |
| --- | --- |
| Sequence | The entry's order; entries are replayed in it. |
| ReplayId | Sent as `Fortuna-Replay-Id`. |
| Method / Route / Query / Body | The request, as the client sent it to the core; an upload keeps its bytes, file name and content type. |
| AssignedIds | The role → identifier map the core filled (FR-SY-25). |
| BaseVersions | The version of each record the write targets, sent as `If-Match`. |
| CreatedAt | When the write was made. |

| Conflict field | Description |
| --- | --- |
| The entry | The refused outbox entry's replay identifier, request, assigned identifiers and creation time. |
| Status / Reason | The server's status and message, or "depends on a refused change" for an entry moved with one; replaced when a redo is refused again (FR-SY-30). |
| RefusedAt | When the server refused it. |

---

## 5. HTTP and Native Interface Overview

Paths address entities by `PublicId`. Every endpoint requires a valid token except where noted, and
every endpoint is scoped to the acting user (FR-ID-07).

The tables below are also the source interface for desktop offline mode. The native build reads the
checked-in OpenAPI document and exports one C function for each eligible method/path pair, using the
deterministic name `fortuna_<path segments>_<method>` (route parameters become `by_<name>`). The C
request is `{"token":"...","route":{...},"query":{...},"body":{...}}`; `body` is the unchanged
HTTP JSON body. Anonymous local-account operations may pass that body directly. Every response uses
the matching HTTP numeric status and camel-case output envelope.

There are 118 generated offline route exports. `fortuna_capabilities` returns the method, path,
area, symbol and long-running flag of each one the native core implements (`operations`), the same
fields plus a reason for each one it exports but does not implement (`notImplemented`), and the
unavailable route families (`unavailable`). An export that is not implemented always answers `501`
with a failure envelope stating the reason and does no work; it never reports success. These are
file imports and import retry, data-set exports, reports and projections, transfers, installment
plans, statements, recurring materialization, budget consumption, goal progress and
reconciliation; [Use Case Specification §1.4](Use%20Case%20Specification%20Document.md) lists them
by use case. Connected `/api/auth/**`,
Pluggy data-source and connection routes, remote exchange-rate synchronization and host-only health
routes, hosted processing-consent routes, the sync routes (§5.12), plus the administrator-only
`DELETE /api/users/{id}`, are deliberately not generated. The native equivalents for health and local
recovery are `fortuna_health` and the recovery-code operations; native manual entry needs no consent. The
native core's replica operations (§5.13) are core-only exports: they have no HTTP route, are not
generated from the OpenAPI document, and are not among the 118.

### 5.1 Identity Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| GET | `/api/me` | The acting user's profile, provisioning it on first call | FR-ID-05 |
| PUT | `/api/me` | Update display name and display currency | FR-ID-05 |
| POST | `/api/me/data-export` | Queue a complete, expiring personal-data archive | FR-EX-09 … FR-EX-14 |
| GET | `/api/me/data-export/{jobId}` | Read progress or retrieve the owner's finished archive | FR-EX-15 |
| POST | `/api/me/data-import` | Queue the restore of a personal-data archive, in `empty` or `replace` mode | FR-EX-16 … FR-EX-21 |
| GET | `/api/me/data-import/{jobId}` | Read an archive import's progress and outcome | FR-EX-16 |
| POST | `/api/me/erasure` | Irreversibly erase the caller and every record they own after exact confirmation | FR-ID-36, FR-ID-37, FR-RL-12, FR-RL-13 |
| GET | `/api/me/consents` | Report recognized purposes, current versions and the caller's decisions | FR-ID-38, FR-ID-42 |
| POST | `/api/me/consents` | Explicitly grant a named current processing-consent version | FR-ID-39 |
| DELETE | `/api/me/consents/{purpose}` | Withdraw consent and revoke its dependent external connections | FR-ID-41, FR-ID-42 |
| DELETE | `/api/users/{id}` | Perform the same count-only erasure on an instance administrator's documented authority | FR-ID-36, FR-ID-37, FR-RL-12, FR-RL-13 |
| POST | `/api/local-accounts` | Create the desktop local account, returning its recovery codes once — *desktop mode only, anonymous* | FR-ID-09 |
| GET | `/api/local-accounts/status` | Whether the desktop local account exists, naming none — *desktop mode only, anonymous* | FR-ID-57 |
| POST | `/api/local-accounts/authenticate` | Authenticate a local account — *anonymous* | FR-ID-11 |
| POST | `/api/local-accounts/recover` | Consume a recovery code to restore access — *anonymous* | FR-ID-12 |
| POST | `/api/local-accounts/recovery-codes/regenerate` | Issue a new set of recovery codes | FR-ID-13 |
| POST | `/api/auth/login` | Exchange email/password credentials for a token or two-factor challenge — *anonymous* | FR-ID-17, FR-ID-21 through FR-ID-24, FR-ID-49 |
| POST | `/api/auth/google` | Exchange a Google ID token, with the optional invitation code, for a Heimdall token — *anonymous* | FR-ID-18, FR-ID-21 through FR-ID-24, FR-ID-49, FR-ID-50, FR-ID-54, FR-ID-55 |
| POST | `/api/auth/2fa/verify` | Complete a two-factor challenge — *anonymous* | FR-ID-19, FR-ID-21 through FR-ID-24, FR-ID-49 |
| POST | `/api/auth/2fa/challenge/resend` | Reissue an outstanding challenge's emailed code without disclosing whether it exists — *anonymous* | FR-ID-44, FR-ID-35, FR-ID-49 |
| POST | `/api/auth/google/sign-out` | End the caller's Google-authenticated session | FR-ID-20, FR-ID-23, FR-ID-49 |
| POST | `/api/auth/password-recovery` | Request password-recovery instructions without disclosing registration — *anonymous* | FR-ID-25, FR-ID-35, FR-ID-49 |
| POST | `/api/auth/register` | Register a connected identity without disclosing whether the address is taken, or with the optional invitation code create it at once — *anonymous* | FR-ID-45 through FR-ID-47, FR-ID-49, FR-ID-50, FR-ID-51, FR-ID-54, FR-ID-55 |
| POST | `/api/auth/invitations/check` | Check an invitation code and report whether it is valid and when it expires — *anonymous* | FR-ID-52, FR-ID-49, FR-ID-55 |
| GET | `/api/auth/registration-mode` | Report the configured scope's registration mode — *anonymous* | FR-ID-53, FR-ID-49 |
| POST | `/api/auth/password-reset` | Set a new password with a reset token — *anonymous* | FR-ID-26, FR-ID-35, FR-ID-49 |
| POST | `/api/auth/verify-email` | Verify an address with its token, or confirm a sign-up with the token and the optional `password` chosen at sign-up — *anonymous* | FR-ID-26, FR-ID-35, FR-ID-48, FR-ID-49 |
| POST | `/api/auth/resend-verification` | Resend verification to the authenticated caller | FR-ID-27, FR-ID-33, FR-ID-49 |
| GET | `/api/auth/2fa` | Report the caller's non-secret two-factor status | FR-ID-28, FR-ID-33, FR-ID-49 |
| POST | `/api/auth/2fa/enable` | Begin two-factor setup and return its setup payload | FR-ID-29, FR-ID-33, FR-ID-49 |
| POST | `/api/auth/2fa/confirm` | Confirm pending setup and return recovery codes once | FR-ID-30, FR-ID-33, FR-ID-49 |
| POST | `/api/auth/2fa/disable` | Disable active two-factor authentication with password and factor | FR-ID-31, FR-ID-33, FR-ID-34, FR-ID-49 |
| POST | `/api/auth/2fa/recovery-codes/regenerate` | Replace recovery codes and return them once | FR-ID-32, FR-ID-33, FR-ID-34, FR-ID-49 |

### 5.2 Currency Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| GET | `/api/currencies` | The supported currency reference set | FR-CU-01 |
| GET | `/api/exchange-rates` | Rates for a pair over a period | FR-CU-07 |
| POST | `/api/exchange-rates` | Record a manual rate | FR-CU-08 |
| POST | `/api/exchange-rates/sync` | Trigger a rate synchronization job | FR-CU-05 |

### 5.3 Financial Account Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| POST | `/api/accounts` | Create a financial account | FR-AC-01 |
| GET | `/api/accounts` | List with filter, sort and pagination; `DeletedOnly` lists only the soft-deleted | FR-AC-05, FR-RL-12 |
| GET | `/api/accounts/{id}` | Retrieve one | FR-AC-04 |
| GET | `/api/accounts/{id}/balance` | The derived balance | FR-AC-07 |
| PUT | `/api/accounts/{id}` | Update name, institution and type | FR-AC-06 |
| DELETE | `/api/accounts/{id}` | Soft delete, cascading to its transactions | FR-AC-09 |
| POST | `/api/accounts/{id}/restore` | Restore | FR-AC-10 |
| DELETE | `/api/accounts/{id}/hard` | Hard delete | FR-AC-11 |

### 5.4 Credit Card and Statement Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| POST | `/api/credit-cards` | Create a credit card | FR-CC-01 |
| GET | `/api/credit-cards` | List, optionally including soft-deleted cards | FR-CC-15, FR-CC-14 |
| GET | `/api/credit-cards/{id}` | Retrieve one, with used and available limit | FR-CC-10 |
| PUT | `/api/credit-cards/{id}` | Update | FR-CC-13 |
| DELETE | `/api/credit-cards/{id}` | Soft delete | FR-CC-14 |
| POST | `/api/credit-cards/{id}/restore` | Restore | FR-CC-14 |
| DELETE | `/api/credit-cards/{id}/hard` | Hard delete | FR-CC-14 |
| GET | `/api/credit-cards/{id}/statements` | List the card's statements | FR-CC-12 |
| GET | `/api/statements/{id}` | Retrieve a statement with its transactions | FR-CC-11 |
| POST | `/api/statements/{id}/settle` | Settle with a payment from a financial account | FR-CC-06 |

### 5.5 Investment Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| POST | `/api/investments` | Create | FR-IV-01 |
| GET | `/api/investments` | List, optionally including soft-deleted investments | FR-IV-05, FR-IV-08 |
| GET | `/api/investments/{id}` | Retrieve one with its computed position | FR-IV-04 |
| PUT | `/api/investments/{id}` | Update | FR-IV-07 |
| DELETE | `/api/investments/{id}` · `/hard` · `POST /restore` | Lifecycle | FR-IV-08 |
| POST | `/api/investments/{id}/movements` | Record a contribution, withdrawal, yield or fee | FR-IV-02 |
| POST | `/api/investments/{id}/valuations` | Record a valuation | FR-IV-03 |
| GET | `/api/investments/{id}/valuations` | Valuation history | FR-IV-06 |

### 5.6 Transaction Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| POST | `/api/transactions` | Record an expense or earning | FR-TX-01 |
| GET | `/api/transactions` | Search, filter, sort and paginate; `DeletedOnly` lists only the soft-deleted | FR-TX-10, FR-TX-11, FR-RL-12 |
| GET | `/api/transactions/{id}` | Retrieve one | FR-TX-09 |
| PUT | `/api/transactions/{id}` | Update | FR-TX-12 |
| DELETE | `/api/transactions/{id}` · `/hard` · `POST /restore` | Lifecycle | FR-TX-26 |
| POST | `/api/transactions/{id}/reconcile` | Mark reconciled against an imported record | FR-TX-25 |
| POST | `/api/transfers` | Record a transfer between own accounts | FR-TX-13 |
| GET · DELETE | `/api/transfers/{id}` | Retrieve, or delete both legs | FR-TX-17 |
| POST | `/api/installment-plans` | Record an installment purchase | FR-TX-18 |
| GET | `/api/installment-plans/{id}` | Retrieve a plan with its installments | FR-TX-20 |
| POST | `/api/recurring-transactions` | Define a recurring rule | FR-TX-21 |
| GET | `/api/recurring-transactions` | List the user's recurring rules | FR-TX-21 |
| GET · PUT · DELETE | `/api/recurring-transactions/{id}` | Retrieve, update, delete a rule | FR-TX-24 |
| POST | `/api/recurring-transactions/materialize` | Materialize every due occurrence | FR-TX-22 |

### 5.7 Classification and Planning Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| POST · GET · PUT | `/api/categories` , `/api/categories/{id}` | Create, list as a tree, update | FR-CT-01, FR-CT-04, FR-CT-05 |
| POST | `/api/categories/{id}/reassign` | Move every transaction to another category | FR-CT-06 |
| DELETE | `/api/categories/{id}` · `/hard` | Lifecycle | FR-CT-07 |
| POST · GET · PUT · DELETE | `/api/tags` , `/api/tags/{id}` | Manage tags | FR-CT-08 |
| POST · DELETE | `/api/transactions/{id}/tags/{tagId}` | Attach and detach a tag | FR-CT-09 |
| POST · GET · PUT · DELETE | `/api/counterparties` , `/api/counterparties/{id}` | Manage counterparties | FR-CT-10 |
| GET | `/api/counterparties/{id}/suggested-category` | The category most recently used for this counterparty | FR-CT-11 |
| POST · GET · PUT · DELETE | `/api/budgets` , `/api/budgets/{id}` | Manage budgets | FR-PL-01 |
| GET | `/api/budgets/{id}/consumption` | Consumption for a period | FR-PL-02, FR-PL-03 |
| POST · GET · PUT · DELETE | `/api/goals` , `/api/goals/{id}` | Manage goals | FR-PL-05 |
| GET | `/api/goals/{id}/progress` | Progress from linked account balances | FR-PL-06 |

### 5.8 Ingestion Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| GET | `/api/data-sources` | The available ingestion sources | FR-IM-01 |
| POST | `/api/connections` | Create a connection to an external source | FR-IM-12 |
| GET | `/api/connections` · `/api/connections/{id}` | List and retrieve, with status | FR-IM-15 |
| POST | `/api/connections/{id}/sync` | Queue a synchronization job | FR-IM-03, FR-IM-14 |
| POST | `/api/connections/{id}/revoke` | Revoke, keeping imported data | FR-IM-16 |
| POST | `/api/imports/excel` | Queue an Excel import with a column mapping | FR-IM-17 |
| POST | `/api/imports/pdf` | Queue a PDF statement import | FR-IM-18, FR-IM-19 |
| GET | `/api/import-jobs` · `/api/import-jobs/{id}` | List and retrieve jobs with their progress | FR-IM-04, FR-IM-05 |
| GET | `/api/import-jobs/{id}/records` | The per-row outcomes | FR-IM-05 |
| POST | `/api/import-jobs/{id}/retry` | Retry a failed job | FR-IM-22 |

### 5.9 Attachment, Reporting, Projection and Export Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| POST | `/api/transactions/{id}/attachments` | Attach a file | FR-AT-01 |
| GET | `/api/transactions/{id}/attachments` | List the transaction's attachments | FR-AT-11 |
| GET | `/api/attachments/{id}` | Download an attachment | FR-AT-08 |
| DELETE | `/api/attachments/{id}` · `/hard` | Lifecycle | FR-AT-09 |
| POST | `/api/reports/table` | Query an owner-scoped record set as a typed table | FR-RP-01 |
| GET | `/api/reports/aggregate` | Aggregate by period, category, account, card, counterparty or tag | FR-RP-02 … FR-RP-04 |
| GET | `/api/reports/drill-down` | Resolve a drill-down key one level finer | FR-RP-06 |
| GET | `/api/reports/net-position` | Net position in a display currency | FR-RP-10 |
| GET | `/api/projections/cash-flow` | Cash flow over a horizon | FR-PJ-01 |
| GET | `/api/projections/commitments` | Committed obligations and their due dates | FR-PJ-04 |
| POST | `/api/exports` | Request an export in CSV, Excel or PDF | FR-EX-01 … FR-EX-04 |
| GET | `/api/exports/{id}` | Retrieve a completed export's file | FR-EX-08 |
| GET | `/api/audit-entries` | The acting user's own audit entries | FR-RL-09 |

### 5.10 Health Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| GET | `/healthcheck` | Anonymous dependency-free liveness with exactly service `Fortuna API` and the published OpenAPI contract version | FR-HC-01, FR-HC-11, FR-HC-12 |
| GET | `/healthcheck/detailed` | Administrator-only aggregate and per-dependency operational health | FR-HC-02 through FR-HC-11 |

The liveness `contractVersion` is the OpenAPI `info.version`, not an assembly or build version. A
client can therefore reject an incompatible contract before using a domain endpoint without
receiving deployment detail that it cannot act on.

### 5.11 Plans and Billing Endpoints

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| GET | `/api/server` | Whether payments are enabled, and the plans with their allowances and prices; whether the instance offers local copies — *anonymous* | FR-BL-01 … FR-BL-03, FR-SY-19 |
| GET | `/api/subscription` | The acting user's subscription, usage and deletion date | FR-BL-10 |
| POST | `/api/subscription/checkout` | Start a Moneta hosted checkout for a plan and period | FR-BL-05 |
| POST | `/api/subscription/change` | Change a paid subscription's plan or period, on Moneta's timing | FR-BL-07 |
| POST | `/api/subscription/cancellation` | Cancel a paid subscription at the period end | FR-BL-08 |
| POST | `/api/subscription/portal` | A session link to Moneta's customer area | FR-BL-09 |
| POST | `/api/billing/moneta/webhook` | Apply a Moneta event — *anonymous, signed by Moneta* | FR-BL-06 |
| GET | `/api/users` | The user profiles and their subscriptions, paged — *instance administrator* | FR-BL-23 |
| PUT | `/api/users/{id}/grant` | Grant a user a plan — *instance administrator* | FR-BL-19 |
| DELETE | `/api/users/{id}/grant` | Remove a user's grant — *instance administrator* | FR-BL-19 |

With payments disabled, every route of this table but `GET /api/server` answers `404 Not Found`. The native
core generates none of them: local mode has no plans, and a client in local mode reads the plans from the
hosted instance it would subscribe on. The native core does generate and implement the two archive-import
routes of §5.1.

Every refusal of FR-BL-11 to FR-BL-14 and FR-BL-22 carries its code in the failure envelope's `data.code`,
beside the message, so a client tells them apart without reading the text.

### 5.12 Sync Endpoints and Headers

| Method | Path | Description | Requirement |
| --- | --- | --- | --- |
| GET | `/api/sync/changes?after={cursor}&limit={n}` | The account's changes after a cursor, then the exchange rates', with the new cursor and `hasMore` | FR-SY-06, FR-SY-07, FR-SY-09 |
| GET | `/api/sync/records?ids=…` | The current body and version of chosen records, or *purged* | FR-SY-08 |

| Header | Direction | Meaning | Requirement |
| --- | --- | --- | --- |
| `Fortuna-Assigned-Ids` | Request, on any write | The role → public identifier map of the records the write creates | FR-SY-10 … FR-SY-12 |
| `Fortuna-Replay-Id` | Request, on a replayed write | The outbox entry's identifier; a repeat is answered from its receipt | FR-SY-16, FR-SY-17 |
| `Fortuna-Copy-Cursor` | Request, on a replayed write | The feed cursor of the copy sending it: a missing or malformed one answers `400`, one of another account (the copy's account was erased) `409`, before the write runs | FR-SY-35 |
| `If-Match` | Request, on a replayed update, delete, restore or purge | The version the device based the change on; a greater current version answers `412` | FR-SY-15 |
| `Fortuna-Versions` | Response, on every write | The new version of each record changed, the identifiers purged, and the versions reported without the write having changed the record (*observed*); past 1 000 records, the write's range of the change feed | FR-SY-14 |
| `Fortuna-Superseded` | Response, on a write that matched a natural key | `{deviceId: serverId}` for each assigned identifier the server replaced with an existing record's | FR-SY-13 |

The sync routes are server-only: the native core generates neither, and an instance whose
`FORTUNA_SYNC_ENABLED` is off answers them `404 Not Found` (FR-SY-19). The headers are part of the contract published in
`docs/openapi/fortuna.json`; a client in server-only mode sends none of them, and its writes behave as
before. The refusals `409 id-taken`, `412 changed-since`, `409 copy-account-erased` and `400 invalid-cursor` carry
their code in the failure envelope's `data.code`.

### 5.13 Native Replica Operations

These are core-only exports (§5): a client calls them to keep a local copy, and they have no HTTP route.
Their symbols and request shapes are the plans' to name. Every one but *Start* answers `409 Conflict`,
code `not-a-replica`, outside a local copy (FR-SY-23); in a local copy, the routes the client sends to the
server answer `409 Conflict`, code `replica-server-only` (FR-SY-28).

| Operation | Description | Requirement |
| --- | --- | --- |
| Start a local copy | Into an empty database: record the server, the subject and the device key's hash, import the archive and record its cursor | FR-SY-23, FR-SY-24, FR-SY-33 |
| Open a local copy | A session on the copy from its device key, without a password | FR-SY-24 |
| Read the replica | Whether the database holds a local copy, and its server, subject and cursor | FR-SY-23 |
| Read the outbox | The pending entries, in order | FR-SY-26, FR-SY-29 |
| Settle an entry | Store the server's versions, rewrite superseded identifiers, remove dropped records | FR-SY-27, FR-SY-29 |
| Refuse an entry | Move it, and the later entries that depend on it, to the conflict list, then take in the server's records | FR-SY-30 |
| List, update and remove conflicts | Oldest first; a new reason; settled when redone, bringing in the server's answer (superseded ids rewritten, records applied at their versions, no base version substituted), or discarded | FR-SY-30 |
| Apply feed entries | A page applied verbatim, refused while the outbox is not empty; offsets recomputed after the last page | FR-SY-31, FR-SY-32 |
| End a local copy | Keep the data as free local data and drop the outbox and the conflict list | FR-SY-34 |
| Erase a local copy | Remove the copy and its device key, with or without the key; refused while entries are pending unless the client says to discard them | FR-SY-34 |
| Read what the core holds | Before a start, without a session: a copy, a local account, kept data, rows no account can open, or nothing, by the start's own rule | FR-SY-36 |

---

## 6. Non-Functional Requirements

| ID | Category | Requirement |
| --- | --- | --- |
| NFR-01 | Technology | The HTTP API shall be built on ASP.NET Core over the .NET platform; the in-process desktop core shall be a Rust native library, with both stacks and their versions defined in the [Technology Stack Document](Technology%20Stack%20Document.md) |
| NFR-02 | Performance | A single-record read, or one page of a list, shall complete within **200 ms at the 95th percentile** |
| NFR-03 | Performance | A write shall complete within **500 ms at the 95th percentile** |
| NFR-04 | Performance | An aggregation or drill-down over one year of a user's transactions shall complete within **1 second at the 95th percentile** |
| NFR-05 | Performance | An operation executed as a job shall be exempt from NFR-02 to NFR-04; the request that accepts it shall itself meet NFR-03 |
| NFR-06 | Correctness | Monetary values shall be exact decimals end to end. No binary floating-point type shall appear in an entity, a data transfer object, a query projection, an export cell, a JSON wire value, or an intermediate calculation involving money; hosted and native JSON responses shall serialize decimals as invariant strings |
| NFR-07 | Correctness | PostgreSQL monetary columns shall be `numeric(19,4)` and exchange rate columns `numeric(19,8)`; SQLite shall use a lossless non-floating representation. Rounding shall occur only at conversion or presentation |
| NFR-08 | Correctness | A computed balance shall equal the sum of its opening balance and its live transactions to the currency's minor unit, and shall be identical across repeated computations |
| NFR-09 | Security | No credential for a financial institution shall be stored, logged or transmitted, under any configuration |
| NFR-10 | Security | Every endpoint shall require a valid token, except the local-account authentication and recovery endpoints, the local-account creation endpoint, and the public liveness check defined in the [Operations & Infrastructure Document](Operations%20%26%20Infrastructure%20Document.md). Each shall be explicitly marked anonymous; no other endpoint may be |
| NFR-11 | Security | An operation targeting a record owned by another user shall be indistinguishable, in status code, body and timing class, from the same operation against a record that does not exist |
| NFR-12 | Security | Internal `bigint` keys shall never appear in an API path, an API response, an export or a job payload; only `PublicId` values shall be exposed |
| NFR-13 | Security | A recovery code shall be stored only as a hash, and an external access token only encrypted at rest; neither shall be returned to a caller after the response that first produces it |
| NFR-14 | Security | Because tokens are validated locally without asking the issuer about the token (FR-ID-02), a token revoked at Heimdall remains acceptable to Fortuna until it expires. Token lifetime shall therefore be configurable, and shall default to a value short enough to bound that window |
| NFR-15 | Security | Logs shall contain no monetary amount, no account or card identifier, no attachment content and no token |
| NFR-16 | Validation | Every input shall be validated before any processing, and a rejection shall name the failing field |
| NFR-17 | Auditability | Every attempted write shall produce exactly one audit entry, successful or refused, and audit entries shall be append-only |
| NFR-18 | Data Integrity | After any soft deletion, including a cascading one, every foreign key in the schema shall still resolve to an existing row |
| NFR-19 | Data Integrity | A hard deletion shall leave no dangling reference, and shall be refused rather than cascade into a live record |
| NFR-20 | Availability | The API shall hold no state in the process or on a local filesystem that a second instance would need: authentication is validated from token claims with no server-side session, and job state lives in the database |
| NFR-21 | Availability | A job left Pending or Running when the process stops shall be re-queued when it starts again, and re-running it shall import no duplicate |
| NFR-22 | Resilience | An external service being unreachable — the rate source, the aggregator, the object store — shall degrade the affected capability with a stated reason, and shall never surface as a `5xx` on an unrelated user request |
| NFR-23 | Resilience | Calls to an external service shall respect that service's published rate limits and shall back off rather than retry immediately |
| NFR-24 | Extensibility | Adding an ingestion source or an attachment storage backing shall require implementing one contract and registering it, with no modification to existing implementations or their callers |
| NFR-25 | Maintainability | Merged line coverage shall not fall below **90%**, enforced in continuous integration and reproducibly on a developer machine |
| NFR-26 | Portability | One `docker compose` invocation shall bring the instance up on Docker Desktop for Windows (the local environment) and on a Linux VPS (development, homologation and production), differing only in the environment file supplied |
| NFR-27 | Privacy | An export, an error message and a log line shall each contain only data the requesting user owns |
| NFR-28 | Portability | Shared deployments shall use the managed PostgreSQL persistence implementation and local mode on Windows, Linux, Android and the web shall use the native SQLite persistence implementation. Both shall implement the same documented business model and preserve exact monetary results; an operation the native core does not implement shall answer `501` rather than a result that differs from the HTTP API's |
| NFR-29 | Portability | Local mode shall be available as an in-process C ABI dynamic library on Windows x64, Linux x64, and Android arm64-v8a and x86_64, and on the web as the same core compiled to WebAssembly (`wasm32-unknown-unknown`) running in a Web Worker with its SQLite database in the browser's origin private file system (OPFS), without starting a process or opening a listening socket. The web build's module (`fortuna_core_bg.wasm`) shall be at most 2.5 MB gzip-compressed (gzip -9) after `wasm-opt -Oz`, and shall load only when local mode is in use |
| NFR-30 | Compatibility | The native ABI shall return HTTP-compatible numeric statuses and the same camel-case `DataOutput<T>` response shapes as corresponding HTTP operations; route, query and authorization metadata may be wrapped into the ABI's single JSON request object |
| NFR-31 | Memory safety | Every native response, successful or failed, shall be owned by the library, released through one exported free function, and protected so no Rust panic unwinds across the C boundary |
| NFR-32 | Concurrency | Native operations shall permit calls from concurrent background threads and synchronize lifecycle and authentication state without sharing an SQLite connection between calls. On the web there is one worker and one database owner at a time: a second browser tab shall be refused rather than open the same database |
| NFR-33 | Security | The native core shall never log credentials, shall zeroize its credential-bearing request copies, and shall retain local session tokens only as cryptographic hashes until expiration or shutdown. On the web, zeroization is best-effort and covers the core's own copies only: the JavaScript and Dart copies of a request, and the copies wasm-bindgen leaves while passing it, are outside the core's control |
| NFR-34 | Maintainability | The C header shall be generated from the exports, committed, drift-checked in continuous integration, and shipped with each Windows, Linux and Android native artifact |
| NFR-35 | Compatibility | The native build shall derive its offline operation registry from the checked-in OpenAPI contract, export one concrete symbol for every eligible method/path pair, and expose capability discovery that states the available operations, the exported operations it does not implement, and the deliberately unavailable operations |
| NFR-36 | Responsiveness | Native long-running operations (the personal data archive) shall return an accepted job with progress immediately; callers shall monitor completion through the generated job retrieval operations rather than block the calling thread |
| NFR-37 | Compatibility | Every integer enum published in OpenAPI shall include an `x-enum-varnames` entry whose names align positionally with its values, so generated clients preserve the domain vocabulary without changing the integer wire format |
| NFR-38 | Privacy | The hosted API shall log the start of every request with its client IP address, taking the address from `X-Forwarded-For` only when the connection comes from a configured trusted proxy; the address shall be kept only in the application logs, never in the database, an audit entry or an export |
| NFR-39 | Consistency | The change feed shall deliver an account's changes in the order they committed; a client that reads it from a cursor until no more remain shall have received every change committed before its last read, none missed for having committed in the same instant as another, each record in its latest state, and each purge as a tombstone |
| NFR-40 | Idempotency | A replayed write shall take effect once however often it is sent (while its receipt exists) — after a lost response, a retry, or a crash between the write and its receipt — and produce no duplicate; applying a feed entry to the native core twice shall leave the copy as applying it once |
| NFR-41 | Data Integrity | In a local copy, no write shall be applied without its outbox entry, no entry shall be lost unsent, no entry the server refused shall leave the device but through the conflict list (BR-59), and no server change shall be applied over a pending one (BR-61) |
| NFR-42 | Capacity | The change journal shall hold at most one row per synced record, so that it grows no faster than the data; tombstones and replay receipts are bounded by their retention |

---

## 7. Authorization Matrix

| Operation | Account Owner | Local Account | Instance Administrator | Anonymous |
| --- | :---: | :---: | :---: | :---: |
| Read own profile, update own preferences | ✅ | ✅ | ✅ (own only) | ❌ |
| Create, read, update, delete own accounts, cards, investments | ✅ | ✅ | ❌ | ❌ |
| Record, search, update, delete own transactions and transfers | ✅ | ✅ | ❌ | ❌ |
| Manage own categories, tags, counterparties, budgets, goals | ✅ | ✅ | ❌ | ❌ |
| Create and revoke own connections; run imports and synchronizations | ✅ | ⚠️ file imports only — no network source offline | ❌ | ❌ |
| Read reports, projections and exports over own data | ✅ | ✅ | ❌ | ❌ |
| Attach, download and delete own attachments | ✅ | ✅ | ❌ | ❌ |
| Read or modify **another user's** records of any kind | ❌ | ❌ | ❌ | ❌ |
| Hard-delete an own record already soft-deleted | ✅ | ✅ | ❌ | ❌ |
| Read own audit entries | ✅ | ✅ | ❌ | ❌ |
| Read instance-level operational health and job counts | ❌ | ❌ | ✅ | ❌ |
| Configure the instance and its integrations | ❌ | ❌ | ✅ | ❌ |
| Manage user access to the instance | ❌ | ❌ | ⚠️ through Heimdall, not through Fortuna | ❌ |
| Create a local account, authenticate it, consume a recovery code | ❌ | ⚠️ creation once, while none exists | ❌ | ⚠️ desktop mode only |
| Read whether the instance takes payments, and its plans and prices | ✅ | ✅ | ✅ | ✅ |
| Subscribe, change plan, cancel, open Moneta's customer area, read own subscription | ✅ | ❌ | ❌ | ❌ |
| List the users and their subscriptions; grant a user a plan, remove a grant | ❌ | ❌ | ✅ | ❌ |
| Import a personal-data archive into own account | ✅ | ✅ | ❌ | ❌ |
| Deliver a Moneta event | ❌ | ❌ | ❌ | ⚠️ signed by Moneta |
| Read own change feed and records by id; replay own changes with assigned identifiers, versions and replay identifiers | ⚠️ with a subscription that admits the server, a grant, or payments disabled | ❌ | ❌ | ❌ |
| Keep a local copy in the native core (§5.13) | ⚠️ in the core, opened with the copy's device key | ❌ | ❌ | ❌ |
| Public liveness check | ✅ | ✅ | ✅ | ✅ |

**Legend:** ✅ allowed · ⚠️ allowed under the stated condition · ❌ denied.

The row that matters most is *"Read or modify another user's records"*: it is `❌` in **every**
column, administrators included. There is no role in this system that reads another person's
financial data. Granting a plan (UC-90) reads and changes only the user's subscription.

With payments enabled, the rows on an owner's financial data are further subject to their subscription
admitting the server (FR-BL-11), and Open Finance to their plan (FR-BL-12, FR-BL-13).

The sync routes serve only the signed-in owner's own account, on an instance with local copies enabled
(FR-SY-19): the change feed, a record read by id and a replay never name another user's record, and an
identifier another account uses is refused without saying whose it is (FR-SY-08, FR-SY-11).

---

## 8. Deletion Strategy

```mermaid
flowchart TD
    A[Delete requested] --> B{Is the record live?}
    B -->|Yes| C[Soft delete]
    C --> D[Cascade soft delete to dependents]
    D --> E["Excluded from balances, aggregates,<br/>projections, budgets and exports<br/>— still retrievable"]
    E --> F{Next request}
    F -->|Restore| G[Restore record and<br/>the dependents deleted with it]
    G --> H[Live again]
    F -->|Hard delete| I{Already soft-deleted?}
    B -->|"No — already soft-deleted"| I
    I -->|No| J["Refused:<br/>soft delete first"]
    I -->|Yes| K{Any live record<br/>still references it?}
    K -->|Yes| L["Refused:<br/>would dangle a reference"]
    K -->|No| M[Rows removed]
    M --> N["Stored objects removed<br/>(attachments)"]
    M --> O["Audit entries retained —<br/>never deleted"]
```

**Cascades on soft deletion.** Deleting a financial account or credit card soft-deletes its
transactions; deleting a credit card soft-deletes its statements; deleting an investment
soft-deletes its movements and valuations; deleting a transaction soft-deletes its attachments, and
— if it is a leg of a transfer — the other leg with it. Restoring reverses exactly the cascade that
the deletion performed, and nothing else: a transaction deleted before its account was deleted stays
deleted when the account is restored.

**Refusals on hard deletion.** A category with live transactions, an account with live transactions,
a currency in use by any live account, and a statement with live transactions are each refused
(FR-RL-05). The remedy is to reassign or delete the dependents first — never a cascade, because a
cascading hard delete is how a year of history disappears from one request.

**Never deleted.** Audit entries (FR-RL-08) and imported records (FR-IM-08) survive the hard
deletion of what they describe. They are the evidence that the deletion happened and that the data
was once real.

**Account erasure is the deliberate exception.** UC-78 is not an ordinary record hard delete and
does not pass through a soft-deleted state (BR-38). It satisfies BR-40 rather than bypassing it by
removing links and dependents explicitly in this order: many-to-many links and stored-object
metadata; transfers, transactions, statements, movements and valuations; import rows, connection
resources, export/import jobs and their payloads; schedules and owner roots; classification rows;
revoked connections; local credentials and recovery codes; the audit-subject mapping; then the user
profile. Attachment and export objects are staged with compensation around the database transaction.
Imported records, normally immutable and retained, are erased here because the data subject—not one
financial record—is being erased. The final audit entry keeps only the opaque reference, operation,
outcome and time; deleting the mapping makes all retained entries unlinkable.

**The change journal follows the records it tracks.** A hard delete, and every other purge, leaves a
tombstone in the change journal so that a device with a local copy learns of it; the deletion of an ended
subscription's data (FR-BL-16) and a replace-mode archive import leave one for each record they remove; the
deletion of FR-BL-16 also removes the account's replay receipts and superseded-id mappings.
Tombstones are kept 180 days (`FORTUNA_SYNC_TOMBSTONE_DAYS`) and replay receipts 90 days
(`FORTUNA_SYNC_RECEIPT_DAYS`); the daily clean-up then removes them (FR-SY-09, FR-SY-16, FR-SY-22). An
account's erasure removes its journal rows, its sequence counter and its replay receipts with the rest of
its data. A journal row holds no record content, only what record changed and when.

---

## 9. Traceability

### 9.1 Feature → Requirements

| Feature | Requirements |
| --- | --- |
| F-01 Financial account tracking | FR-AC-01 through FR-AC-12 |
| F-02 Credit card and statement tracking | FR-CC-01 through FR-CC-15 |
| F-03 Investment tracking | FR-IV-01 through FR-IV-08 |
| F-04 Transaction recording | FR-TX-01 through FR-TX-26 |
| F-05 Classification | FR-CT-01 through FR-CT-12 |
| F-06 Multi-currency | FR-CU-01 through FR-CU-11 |
| F-07 Open-banking ingestion | FR-IM-12, FR-IM-13, FR-IM-14, FR-IM-15, FR-IM-16, FR-ID-38 through FR-ID-43 |
| F-08 Spreadsheet import | FR-IM-17 |
| F-09 PDF statement import | FR-IM-18, FR-IM-19, FR-IM-20, FR-IM-24 through FR-IM-38 |
| F-10 Pluggable ingestion | FR-IM-01, FR-IM-02 |
| F-11 Tabular queries | FR-RP-01, FR-TX-10, FR-TX-11 |
| F-12 Chart aggregations with drill-down | FR-RP-02 through FR-RP-11 |
| F-13 Forward projections | FR-PJ-01 through FR-PJ-06 |
| F-14 Export and data portability | FR-EX-01 through FR-EX-22 |
| F-15 Attachments | FR-AT-01 through FR-AT-11 |
| F-16 Budgets and goals | FR-PL-01 through FR-PL-07 |
| F-17 Identity and isolation | FR-ID-01 through FR-ID-08, FR-ID-16 through FR-ID-57 |
| F-18 Desktop offline account | FR-ID-09 through FR-ID-15 |
| F-19 Asynchronous operations | FR-IM-03, FR-IM-04, FR-IM-05, FR-IM-21, FR-IM-22, FR-CU-05, FR-EX-04, FR-EX-09 |
| F-20 Two-stage deletion, account erasure and audit | FR-RL-01 through FR-RL-13, FR-IM-23 |
| F-21 Plans and billing | FR-BL-01 through FR-BL-24, FR-EX-16 through FR-EX-22 |
| F-22 Local copies synced with the server | FR-SY-01 through FR-SY-36 |

### 9.2 Business Rule → Requirements

| Business Rule | Realized by |
| --- | --- |
| BR-01 Records belong to exactly one user | FR-ID-07, NFR-27 |
| BR-02 Administrators cannot read financial data | FR-ID-16, §7 |
| BR-03 Owner fixed at creation | FR-RL-11 |
| BR-04 Cross-user access refused as not-found | FR-ID-08, NFR-11 |
| BR-05 Exact decimal money, never floating point | FR-CU-02, FR-CU-03, NFR-06, NFR-07 |
| BR-06 No cross-currency arithmetic without conversion | FR-CU-04 |
| BR-07 Conversions record rate and date | FR-CU-07, FR-TX-07, FR-RP-09 |
| BR-08 One immutable currency per account | FR-AC-01, FR-AC-03, FR-CC-13, FR-IV-07 |
| BR-09 Transaction in its account's currency, original retained | FR-TX-06, FR-TX-07 |
| BR-10 Rounding only at presentation or conversion | FR-CU-10, NFR-07 |
| BR-11 Balances always derived | FR-AC-07, FR-AC-08, NFR-08 |
| BR-12 A card is not an account | FR-CC-06, FR-CC-07 |
| BR-13 Charges fall into the cycle's statement | FR-CC-03, FR-CC-04 |
| BR-14 Settled statements are frozen | FR-CC-08, FR-CC-09 |
| BR-15 Transfers are neither income nor expense, and move atomically | FR-TX-13, FR-TX-16, FR-RP-08, FR-PL-04 |
| BR-16 Transfer origin ≠ destination | FR-TX-14 |
| BR-17 Fortuna records valuations, never prices | FR-IV-03, FR-IV-04 |
| BR-18 Transactions carry date, amount, direction, account, category | FR-TX-01 |
| BR-19 Amount positive, sign in the direction | FR-TX-02, FR-TX-03 |
| BR-20 Installments sum exactly, remainder on the first | FR-TX-18, FR-TX-19 |
| BR-21 A recurring rule is not a movement | FR-TX-23, FR-PJ-01 |
| BR-22 Rule edits affect the future only | FR-TX-24 |
| BR-23 Category hierarchy without cycles | FR-CT-03 |
| BR-24 Imported records immutable | FR-IM-07, FR-IM-08 |
| BR-25 Every transaction records its provenance | FR-IM-09 |
| BR-26 Duplicate detection | FR-IM-10, FR-IM-11 |
| BR-27 Per-row import outcomes | FR-IM-05, FR-IM-06 |
| BR-28 Bank credentials never stored | FR-IM-12, FR-IM-13, NFR-09 |
| BR-29 Revoking a connection keeps imported data | FR-IM-16 |
| BR-30 New sources are additive | FR-IM-01, FR-IM-02, NFR-24 |
| BR-31 Projections are derived, never persisted | FR-PJ-03, FR-PJ-05 |
| BR-32 Projected figures distinguishable | FR-PJ-02, FR-PJ-06 |
| BR-33 Soft-deleted excluded from figures | FR-RL-02, FR-RP-07, FR-EX-07 |
| BR-34 Aggregates resolve to transactions | FR-RP-05, FR-RP-06 |
| BR-35 Fortuna never retains a password | FR-ID-06, FR-ID-17, FR-ID-22, FR-ID-23, FR-ID-26, FR-ID-31, FR-ID-35 |
| BR-36 Recovery codes are the only local recovery | FR-ID-10, FR-ID-12, FR-ID-13, FR-ID-14, NFR-13 |
| BR-37 Local data stays on its installation | FR-ID-15 |
| BR-38 Soft delete before hard delete | FR-RL-01, FR-RL-04; UC-78's confirmed whole-account erasure is explicitly outside the record lifecycle |
| BR-39 Soft-deleted records restorable | FR-RL-02, FR-RL-03 |
| BR-40 Hard delete refused while referenced | FR-RL-05, FR-RL-12, NFR-19 |
| BR-41 Audit entries append-only | FR-RL-06, FR-RL-08, NFR-17 |
| BR-42 Audit subject becomes unlinkable on erasure | FR-RL-13, FR-ID-37 |
| BR-43 Processing consent is explicit | FR-ID-39, FR-ID-40 |
| BR-44 Consent text is versioned | FR-ID-38, FR-ID-39 |
| BR-45 Withdrawal stops external access, not local use or history | FR-ID-41, FR-ID-43, FR-IM-16 |
| BR-46 Every request is logged with its client IP address | NFR-38 |
| BR-47 Only the server and Open Finance are paid | FR-BL-01, FR-BL-11 through FR-BL-14 |
| BR-48 Two plans, priced in Moneta's catalogue, no trial | FR-BL-02, FR-BL-03, §4.13.1 |
| BR-49 Moneta decides payment | FR-BL-05 through FR-BL-09, FR-BL-18 |
| BR-50 Moneta times a change; a smaller plan at the period end | FR-BL-07, FR-BL-15 |
| BR-51 A late payment changes nothing; a suspension pauses Open Finance | FR-BL-13, §4.13.2 |
| BR-52 An ended subscription keeps the data 30 days | FR-BL-15 through FR-BL-18 |
| BR-53 Refunds follow Moneta's rules | FR-BL-09, FR-BL-24 |
| BR-54 Only the administrator grants a plan | FR-BL-19, FR-BL-23 |
| BR-55 Self-hosting is free | FR-BL-01 |
| BR-56 Data moves between device and server whole | FR-EX-16 through FR-EX-22 |
| BR-57 Subscribing needs a Heimdall identity in Fortuna's scope | FR-BL-05, FR-BL-21 |
| BR-58 The server wins | FR-SY-15, FR-SY-18, FR-SY-30 |
| BR-59 Nothing applied on a device is dropped unsent or refused unseen | FR-SY-26, FR-SY-29, FR-SY-30, NFR-41 |
| BR-60 Changes are replayed only under the same subject | FR-SY-23 |
| BR-61 A server change never overwrites an unsent device change | FR-SY-31, NFR-41 |
| BR-62 Local copies only on Heimdall-signed PostgreSQL instances | FR-SY-19 |
