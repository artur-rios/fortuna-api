# Billing on the server (Project 2, plan 1 of 4) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** fortuna-api sells its two plans through Moneta, keeps one subscription per profile, gates the hosted server, Open Finance and attachment storage by it, and ends lapsed subscriptions with the 30-day deletion — all behind `FORTUNA_PAYMENTS_ENABLED`, off by default.

**Architecture:** `ArturRios.Billing.Moneta` registered as Heimdall registers it; a `Subscription` aggregate per profile updated only by verified Moneta events (an idempotent ledger) or by the administrator's grants; gates as one middleware (the server) and one MVC filter (Open Finance, connection slots, attachment quota), so no existing handler changes; a daily runner ends, warns, deletes and retries. Mosaic's billing (`mosaic-api`) is the reference for gating and the daily jobs, Heimdall's (`heimdall-api`) for registration, the webhook and the ledger.

**Tech Stack:** .NET 10, EF Core (PostgreSQL + SQLite migrations), ArturRios.Mediator, ArturRios.Billing 0.3.0, ArturRios.Billing.Moneta 0.1.0, xUnit v3, Testcontainers.

**Spec:** `docs/superpowers/specs/2026-12-18-fortuna-billing-and-sync-design.md` (§3.1, §3.2, Project 2) and the requirements of pull request #335: System Requirements §3.15 (FR-BL-01…23), §4.13, §5.11; Use Cases UC-83…91 and UC-78 AF-06; Business Rules BR-47…57; Operations IR-29, IR-30, §3, §6.2.

## Global Constraints

- Payments are off unless `FORTUNA_PAYMENTS_ENABLED=true`. Off: no Moneta or Hermes setting is read, nothing is gated, every route of §5.11 but `GET /api/server` answers `404`, `GET /api/server` answers `paymentsEnabled: false` and no plans (FR-BL-01).
- Plans (§4.13.1): `Sync` (Moneta code `sync`) and `SyncOpenFinance` (`sync-open-finance`); both 1 GiB = `1_073_741_824` attachment bytes; connections 0 and 5; Open Finance only on `SyncOpenFinance`. Prices come only from Moneta's catalogue; no price id is ever returned.
- States (§4.13.2): `Active`, `PastDue`, `Suspended`, `Ended`; Moneta Active/Trialing→Active, PastDue→PastDue, Unpaid→Suspended, Canceled/IncompleteExpired/TrialEnded/Paused→Ended; Incomplete/Unknown recorded, not applied. Admits the server: every state but `Ended`. Pluggy synchronization: refused while `Suspended`.
- Codes in the failure envelope's `data.code`: `subscription-required` (402), `open-finance-required` (402), `payment-overdue` (402), `connection-limit` (409), `attachment-quota` (413, with `storedBytes`, `allowedBytes`), `billing-unavailable` (503), `subscription-exists`, `no-paid-subscription`, `paid-subscription-live` (409).
- Settings: `FORTUNA_PAYMENTS_ENABLED`, `FORTUNA_MONETA_BASE_URL|API_KEY|WEBHOOK_SECRET|PRICE_IDS|SUCCESS_URL|CANCEL_URL|RETURN_URL` (read by the library with `AddMonetaBilling(read, "FORTUNA", …)`), `FORTUNA_SUBSCRIPTION_RETENTION_DAYS` (default 30, 1–365), `FORTUNA_SUBSCRIPTION_WARNING_DAYS` (default 7, below the retention), `FORTUNA_HERMES_BASE_URL`, `FORTUNA_HERMES_API_KEY`.
- Only a Heimdall token with role `User` (3) is gated and may subscribe; the local account and administrators are never gated; the installation administrator here is `SystemAdmin` (1) only, since a local installation has no payments.
- Tests: Given-When-Then names; `[UnitFact]` for unit, `[FunctionalFact]` for WebApi. Every functional class that sets `FORTUNA_PAYMENTS_ENABLED` joins the `Billing` collection (`[CollectionDefinition("Billing", DisableParallelization = true)]`) and restores every variable it set in `DisposeAsync`, because environment variables are process-wide and other classes would otherwise start with payments on.
- Run one test project or class at a time; never the whole WebApi functional suite in one process (`ci/test.sh` shards it).
- Commits: lowercase Conventional Commits, ≤ 50-character subject, body at 72, ending `Claude-Session: https://claude.ai/code/session_01BAem18bfA19Ho4hyGpoBx6`; authored as the owner (`GIT_AUTHOR_*`/`GIT_COMMITTER_*` from `git config user.*`).
- Branch `feature/billing` from `develop` after #335 is merged; pull request into `develop`. No release before Project 3.

## Review Focus

1. **A user who is not subscribed must still be able to leave with their data:** `GET /api/me`, the archive export and its download, erasure, consents, `GET /api/server` and `/api/subscription/**` stay open behind the gate, with any letter case and a trailing slash (`/API/me/data-export/`). Test in Task 8.
2. **A replayed or reordered Moneta event never moves a subscription backwards:** an older `subscription.updated` after a newer `subscription.canceled` leaves it `Ended`. Test in Task 6.
3. **Another app's events on the shared seller:** an event whose reference and subscription name no Fortuna profile answers 200 and records nothing. Test in Task 6.
4. **Ending twice is harmless:** a grant removed while the daily run ends it, or an `Ended` event arriving after the run ended it, sets one deletion date and sends one email. Test in Task 9.
5. **Payments switched off after being on:** existing subscriptions stay in the database, nothing is gated, and the runner does nothing. Test in Task 9.

---

### Task 1: Packages and settings

**Files:**
- Modify: `Directory.Packages.props` (add `ArturRios.Billing` 0.3.0, `ArturRios.Billing.Moneta` 0.1.0)
- Modify: `src/Application/ArturRios.Fortuna.Shared/ArturRios.Fortuna.Shared.csproj` (reference `ArturRios.Billing`), `src/Infrastructure/ArturRios.Fortuna.Integration/ArturRios.Fortuna.Integration.csproj` and `src/Presentation/ArturRios.Fortuna.WebApi/ArturRios.Fortuna.WebApi.csproj` (reference `ArturRios.Billing.Moneta`)
- Modify: `src/Presentation/ArturRios.Fortuna.WebApi/Configuration/FortunaOptions.cs`, `FortunaOptionsValidator.cs`
- Create: `src/Application/ArturRios.Fortuna.Shared/Billing/BillingOptions.cs`
- Modify: `src/Presentation/ArturRios.Fortuna.WebApi/Extensions/FortunaOptionsServiceCollectionExtensions.cs` (register `BillingOptions` singleton)
- Modify: `docker/*.env.example` (the new keys, empty values)
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/FortunaOptionsBillingTests.cs`

**Interfaces:**
- Produces: `public sealed record BillingOptions(bool PaymentsEnabled, int RetentionDays, int WarningDays, Uri? HermesBaseUri, string? HermesApiKey)` with `public static BillingOptions Disabled`; `FortunaOptions.Billing` of that type.

- [ ] **Step 1: Write the failing tests** — `GivenNoPaymentSetting_WhenParsed_ThenPaymentsAreOffWithDefaults` (PaymentsEnabled false, RetentionDays 30, WarningDays 7, no Hermes); `GivenPaymentsOnWithoutHermes_WhenParsed_ThenBothHermesSettingsAreNamed` (errors contain `FORTUNA_HERMES_BASE_URL` and `FORTUNA_HERMES_API_KEY`); `GivenPaymentsOff_WhenHermesUnset_ThenValid`; `GivenRetentionOutOfRange_WhenParsed_ThenRefused` (0 and 366); `GivenWarningNotBelowRetention_WhenParsed_ThenRefused` (30/30).
- [ ] **Step 2: Run** `dotnet test tests/Presentation/ArturRios.Fortuna.WebApi.Tests --filter "FullyQualifiedName~FortunaOptionsBillingTests"` — expect compile failure.
- [ ] **Step 3: Implement** with the existing `SettingsReader` helpers (`Boolean`, `PositiveInteger`, `OptionalAbsoluteUri`, `OptionalText`); Hermes settings read only when payments are on; the cross-field rules in `FortunaOptionsValidator`, collected with the other errors.
- [ ] **Step 4: Run** the same filter — PASS; then `--filter Category=Unit` on the WebApi tests project — PASS.
- [ ] **Step 5: Commit** `feat: read the payment settings`.

### Task 2: The subscription domain

**Files:**
- Create in `src/Domain/ArturRios.Fortuna.Domain/Billing/`: `Plan.cs` (`enum Plan { Sync = 1, SyncOpenFinance = 2 }`), `BillingPeriod.cs` (`Monthly = 1, Yearly = 2`), `SubscriptionSource.cs` (`Paid = 1, Grant = 2`), `SubscriptionState.cs` (`Active = 1, PastDue = 2, Suspended = 3, Ended = 4`), `PlanCatalog.cs`, `Subscription.cs`, `SubscriptionSnapshot.cs`, `BillingEvent.cs`, `PluggyItemDeletion.cs`
- Modify: `src/Domain/ArturRios.Fortuna.Domain/Users/UserProfile.cs` (`string? Email`, `void RecordEmail(string email)`; trimmed, ≤ 320, contains `@`)
- Test: `tests/Domain/ArturRios.Fortuna.Domain.Tests/Billing/SubscriptionTests.cs`, `PlanCatalogTests.cs`

**Interfaces:**
- Produces:
  - `PlanCatalog.AttachmentBytes(Plan) => 1_073_741_824L`; `PlanCatalog.Connections(Plan)` (0 / 5); `PlanCatalog.IncludesOpenFinance(Plan)`; `PlanCatalog.Code(Plan)` (`"sync"`, `"sync-open-finance"`); `PlanCatalog.TryParseCode(string, out Plan)`; `PlanCatalog.Codes`.
  - `record SubscriptionSnapshot(string SubscriptionId, string? CustomerId, SubscriptionState? State, Plan? Plan, BillingPeriod? Period, DateTimeOffset? PeriodEndsAt, bool CancelsAtPeriodEnd, Plan? ScheduledPlan, BillingPeriod? ScheduledPeriod, DateTimeOffset? ScheduledAt)` — `State` null means "not applied".
  - `Subscription` (fields of §4.13): `static Subscription ForUser(long userId)`; `bool AdmitsServer`; `bool IsLive`; `bool IsLivePaid`; `bool IncludesOpenFinance`; `bool PausesSynchronization` (Suspended); `SubscriptionChange Apply(SubscriptionSnapshot snapshot, DateTimeOffset occurredAt, DateTimeOffset now, int retentionDays)`; `SubscriptionChange Grant(Plan plan, DateTimeOffset? until, DateTimeOffset now)`; `SubscriptionChange End(DateTimeOffset now, int retentionDays)`; `void MarkDataDeleted(DateTimeOffset now)`; `void MarkEndEmailSent(DateTimeOffset)`; `void MarkWarningEmailSent(DateTimeOffset)`.
  - `record SubscriptionChange(bool Changed, bool LostOpenFinance, bool Ended, bool Resumed)` — what the caller must do next.
  - `BillingEvent(string provider, string providerEventId, string eventType, DateTimeOffset occurredAt, DateTimeOffset receivedAt)` with `long? UserId`, `bool Applied`, `void AppliedTo(long userId)`, `void RecordedFor(long userId)`.
  - `PluggyItemDeletion(string externalReference, DateTimeOffset requestedAt)` with `CompletedAt`, `Attempts`, `void Failed()`, `void Completed(DateTimeOffset)`.

- [ ] **Step 1: Write the failing tests** — each with exact values:
  - `GivenNoSubscription_WhenRead_ThenItAdmitsNothing` (new `ForUser`: no source, `AdmitsServer` false, `IsLive` false).
  - `GivenActiveSnapshot_WhenApplied_ThenPaidActiveAdmitsServer` (source Paid, plan, period, period end set; `LastEventAt` = occurredAt).
  - `GivenSnapshotOlderThanLastEvent_WhenApplied_ThenNothingChanges` (Review Focus 2).
  - `GivenSuspendedSnapshot_WhenApplied_ThenServerAdmittedAndSynchronizationPaused`.
  - `GivenEndedSnapshot_WhenApplied_ThenDeletionIsRetentionDaysAfterEnd` (retention 30 → `DataDeletesAt` = now + 30 days; `Ended` true in the change).
  - `GivenEndedSubscription_WhenEndedAgain_ThenDeletionDateIsKept` (Review Focus 4).
  - `GivenEndedSubscription_WhenActiveSnapshotArrives_ThenDeletionIsCancelledAndResumed` (`DataDeletesAt` null, `Resumed` true).
  - `GivenOpenFinancePlan_WhenSyncApplies_ThenLostOpenFinance`.
  - `GivenGrant_WhenPaidSnapshotArrives_ThenPaidReplacesGrant`.
  - `GivenLivePaid_WhenGranted_ThenRefused` (throws `InvalidOperationException`; the handler checks first).
  - `GivenGrantWithEnd_WhenEnded_ThenEndedWithDeletionDate`.
  - `GivenIncompleteSnapshot_WhenApplied_ThenNotChanged` (`State` null → `Changed` false).
  - `PlanCatalog`: allowances and codes as in Global Constraints; `TryParseCode("SYNC")` false (codes are exact).
- [ ] **Step 2: Run** `dotnet test tests/Domain/ArturRios.Fortuna.Domain.Tests --filter "FullyQualifiedName~Billing"` — FAIL (compile).
- [ ] **Step 3: Implement** the types. `Subscription` derives from nothing lifecycle-related (it is never soft-deleted) and keeps `UpdatedAt` as its concurrency token.
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: model subscriptions and plans`.

### Task 3: Persistence

**Files:**
- Create: `src/Infrastructure/ArturRios.Fortuna.Data/EntityMaps/SubscriptionMap.cs`, `BillingEventMap.cs`, `PluggyItemDeletionMap.cs`
- Modify: `src/Infrastructure/ArturRios.Fortuna.Data/EntityMaps/UserProfileMap.cs` (`email varchar(320)` nullable), `Configuration/AppDbContext.cs` (three `DbSet`s)
- Create: migrations `AddBilling` in `src/Infrastructure/ArturRios.Fortuna.Data/Migrations/` and `src/Infrastructure/ArturRios.Fortuna.Data.Sqlite.Migrations/Migrations/`
- Create: `src/Application/ArturRios.Fortuna.Shared/Billing/ISubscriptionStore.cs`; `src/Infrastructure/ArturRios.Fortuna.Data/Billing/EfSubscriptionStore.cs`
- Test: `tests/Infrastructure/ArturRios.Fortuna.Data.Tests/Billing/SubscriptionPersistenceTests.cs`

**Interfaces:**
- Produces `ISubscriptionStore`:
  - `Task<Subscription?> FindByUserAsync(long userId, CancellationToken)`
  - `Task<Subscription> GetOrCreateAsync(long userId, CancellationToken)`
  - `Task<BillingUsage> UsageAsync(long userId, CancellationToken)` → `record BillingUsage(long AttachmentBytes, int Connections, bool HoldsData)`: attachment bytes are `SUM(SizeInBytes)` over the user's transactions' attachments, soft-deleted included; connections are those not `Revoked`; `HoldsData` is any owned record besides the profile (accounts, cards, investments, transactions, categories, tags, counterparties, budgets, goals, connections, attachments, imports).
  - `Task SaveAsync(CancellationToken)`.
- Table names snake_case as the others: `subscription` (unique `user_id`, FK cascade on erasure), `billing_event` (unique `(provider, provider_event_id)`, `user_id` FK set null), `pluggy_item_deletion` (no user FK).

- [ ] **Step 1: Write the failing tests** — `GivenSubscription_WhenSavedAndRead_ThenEveryFieldRoundTrips`; `GivenSameProviderEvent_WhenInsertedTwice_ThenUniqueViolation`; `GivenAttachmentsAndSoftDeletedOne_WhenUsageRead_ThenBothCount`; `GivenRevokedConnection_WhenUsageRead_ThenItIsNotCounted`; `GivenOnlyProfile_WhenUsageRead_ThenHoldsNoData`; `GivenUserErased_WhenErasureRuns_ThenSubscriptionGoneAndEventsUnlinked` (the existing `EfUserErasureStore` must delete `subscription` and null `billing_event.user_id`; extend its order).
- [ ] **Step 2: Run** `dotnet test tests/Infrastructure/ArturRios.Fortuna.Data.Tests --filter "FullyQualifiedName~SubscriptionPersistenceTests"` — FAIL.
- [ ] **Step 3: Implement** the maps and store, then the migrations:
  `FORTUNA_DATA_CONNECTIONSTRING="Host=localhost;Database=design;Username=x;Password=x" dotnet ef migrations add AddBilling --project src/Infrastructure/ArturRios.Fortuna.Data` and
  `FORTUNA_DATA_CONNECTIONSTRING="Data Source=$TMPDIR/design.db" dotnet ef migrations add AddBilling --project src/Infrastructure/ArturRios.Fortuna.Data.Sqlite.Migrations` (`dotnet tool restore` first). Extend `EfUserErasureStore`'s dependency order and the archive coverage test's exclusions (subscription and billing events are not personal-data archive parts; `PersonalDataArchiveCoverage` must list them as excluded, with the reason "billing state, not the user's records").
- [ ] **Step 4: Run** the persistence tests, the existing `UserErasure` data tests and the SQLite migration tests (`--filter "FullyQualifiedName~Sqlite"`) — PASS.
- [ ] **Step 5: Commit** `feat: store subscriptions and billing events`.

### Task 4: Moneta registration, prices and `GET /api/server`

**Files:**
- Create: `src/Presentation/ArturRios.Fortuna.WebApi/Extensions/FortunaBillingServiceCollectionExtensions.cs` (`AddFortunaBilling(this IServiceCollection, FortunaOptions, Func<string,string?> read)`, chained in `Program.cs` after `AddFortunaIntegrations`, with `Environment.GetEnvironmentVariable`)
- Create: `src/Application/ArturRios.Fortuna.Shared/Billing/IPlanPrices.cs`; `src/Infrastructure/ArturRios.Fortuna.Integration/Billing/CachedPlanPrices.cs` (port of heimdall-api `src/Presentation/ArturRios.Heimdall.WebApi/Billing/CachedPlanPrices.cs`: 1 hour after success, 1 minute after failure, last prices kept)
- Create: `src/Application/ArturRios.Fortuna.Query/Input/GetServerQuery.cs`, `Handlers/GetServerQueryHandler.cs`, `Output/ServerQueryOutput.cs`; `src/Presentation/ArturRios.Fortuna.WebApi/Controllers/ServerController.cs`
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Billing/BillingCollection.cs`, `Billing/BillingTestHost.cs`, `Billing/FakeBillingProvider.cs` (port of heimdall-api's `tests/.../Support/FakeBillingProvider.cs`), `Billing/ServerEndpointTests.cs`, `Billing/BillingRegistrationTests.cs`; `tests/Infrastructure/ArturRios.Fortuna.Integration.Tests/Billing/CachedPlanPricesTests.cs`

**Interfaces:**
- Produces: `IPlanPrices.GetAsync(CancellationToken) → Task<IReadOnlyList<ArturRios.Billing.Price>>`; `ServerQueryOutput { bool PaymentsEnabled; IReadOnlyList<PlanOffer> Plans }`, `PlanOffer { Plan Plan; long AttachmentBytes; int Connections; IReadOnlyList<PlanPrice> Prices }`, `PlanPrice { BillingPeriod Period; IReadOnlyList<PriceAmount> Amounts }` (amounts `{ CurrencyCode, Amount }` in minor units, sorted by currency code).
- Produces (tests): `BillingTestHost.Start(FreshDatabase, Action<IServiceCollection>? configure = null, IDictionary<string,string?>? settings = null)` → `WebApplicationFactory<Program>`; it sets `FORTUNA_PAYMENTS_ENABLED=true`, the Hermes settings, `FORTUNA_MONETA_*` test values (`MonetaPayloads.Secret`, `MonetaPayloads.PriceIds = "sync:price_sync_m:price_sync_y,sync-open-finance:price_of_m:price_of_y"`), replaces `IBillingProvider` with a `FakeBillingProvider` unless the test passes its own, and `BillingTestHost.Authorize(HttpClient, Guid subject, HeimdallRoles role)`. `BillingTestHost.Restore()` clears every variable it set (call from `DisposeAsync`).
- Registration: payments on → `RequireCheckoutAddresses` (success and cancel URLs mandatory, as Heimdall's `BillingRegistrationExtensions`) then `services.AddMonetaBilling(read, "FORTUNA", new MonetaRegistrationOptions { PlanCodes = [.. PlanCatalog.Codes] })`; payments off → `IBillingProvider` → `NullBillingProvider`, `IPlanPrices` → empty.
- `ServerController`: `[AllowAnonymous] [HttpGet] [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any)]` at `api/server`.

- [ ] **Step 1: Write the failing tests** — `GivenPaymentsOff_WhenServerRead_ThenNoPlans` (anonymous, 200, `paymentsEnabled` false, empty plans); `GivenCatalogue_WhenServerRead_ThenPlansCarryMonetaPricesSortedByCurrency` (fake returns sync monthly BRL 1990 + USD 400 and yearly; the answer has both periods, `USD` after `BRL`, `attachmentBytes` 1073741824, `connections` 0/5, no `price_` text in the body); `GivenPriceIdNotInSettings_WhenServerRead_ThenIgnored` (UC-83 AF-04); `GivenMonetaDown_WhenServerRead_ThenPlansWithoutPrices`; `CachedPlanPrices`: `GivenFreshPrices_WhenReadWithinAnHour_ThenProviderCalledOnce`, `GivenFailure_WhenReadWithinAMinute_ThenNotRetried`, `GivenFailureAfterSuccess_WhenRead_ThenLastPricesServed`; `GivenPaymentsOnWithoutMonetaKey_WhenStarted_ThenStartupNamesTheSetting`.
- [ ] **Step 2: Run** the three classes one at a time — FAIL.
- [ ] **Step 3: Implement.** Price-to-plan mapping uses the library's `PlanMap` from `FORTUNA_MONETA_PRICE_IDS` through `Price.Code`/`Price.Cycle` as heimdall-api's `PlanOutput` mapping does.
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: read plans and prices from moneta`.

### Task 5: The email on the profile

**Files:**
- Create: `src/Application/ArturRios.Fortuna.Shared/Security/IHeimdallPersonGateway.cs`; `src/Infrastructure/ArturRios.Fortuna.Integration/Security/HeimdallPersonGateway.cs` (`GET api/persons/{subjectId}` on `FORTUNA_HEIMDALL_BASE_URL` with the request's own bearer token and the trusted-caller headers, reads `data.email`)
- Modify: `src/Presentation/ArturRios.Fortuna.WebApi/Security/UserProfileProvisioningMiddleware.cs`; `src/Application/ArturRios.Fortuna.Shared/Users/IUserProfileProvisioner.cs` (+ `Task RecordEmailAsync(Guid subject, string email, CancellationToken)`, `Task<bool> HasEmailAsync(Guid subject, CancellationToken)`) and its EF implementation
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Billing/ProfileEmailTests.cs`

**Interfaces:**
- Produces: `IHeimdallPersonGateway.GetEmailAsync(string bearerToken, Guid subjectId, CancellationToken) → Task<string?>` (null when Heimdall is unreachable or refuses).
- Behaviour: with payments on, for a non-local `User` actor whose profile has no email, the middleware asks once per process per subject (remember a failure for 5 minutes in `IProvisionedProfileCache`) and records it; a failure never fails the request.

- [ ] **Step 1: Write the failing tests** — `GivenPaymentsOnAndNoEmail_WhenFirstRequest_ThenEmailRecorded`; `GivenEmailKnown_WhenRequest_ThenHeimdallNotAsked`; `GivenHeimdallDown_WhenRequest_ThenRequestSucceedsWithoutEmail`; `GivenPaymentsOff_WhenRequest_ThenHeimdallNotAsked`; `GivenLocalActor_WhenRequest_ThenHeimdallNotAsked` (a stub gateway counts calls).
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: keep the person's email for billing`.

### Task 6: Moneta's webhook and the ledger

**Files:**
- Create: `src/Presentation/ArturRios.Fortuna.WebApi/Controllers/BillingWebhookController.cs` (route `api/billing`, `[HttpPost("{provider}/webhook")]`, `[AllowAnonymous]`, `[RequestSizeLimit(65_536)]`, rate-limit policy `BillingWebhook` 300/min per address registered in `FortunaWebApiServiceCollectionExtensions`)
- Create: `src/Application/ArturRios.Fortuna.Command/Input/ReceiveBillingEventCommand.cs`, `Handlers/ReceiveBillingEventCommandHandler.cs`, `Output/ReceiveBillingEventCommandOutput.cs`; `src/Application/ArturRios.Fortuna.Shared/Billing/IBillingEventLedger.cs`, `BillingStateMapping.cs`, `ISubscriptionEffects.cs`; `src/Application/ArturRios.Fortuna.Shared/Messages/BillingMessages.cs`; `src/Infrastructure/ArturRios.Fortuna.Data/Billing/EfBillingEventLedger.cs`
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Billing/MonetaWebhookTests.cs`, `Billing/Moneta/MonetaPayloads.cs`, `Billing/Moneta/MonetaSigner.cs` (ports of heimdall-api's `tests/.../Support/Moneta/`); `tests/Application/ArturRios.Fortuna.Shared.Tests/Billing/BillingStateMappingTests.cs`

**Interfaces:**
- Produces: `BillingStateMapping.ToSnapshot(ProviderSubscription, PlanMap) → SubscriptionSnapshot` (state table of Global Constraints; plan from the price code via `PlanCatalog.TryParseCode`).
- Produces: `IBillingEventLedger.RecordAsync(string provider, BillingProviderEvent evt, Func<Subscription, Task<SubscriptionChange>> apply, CancellationToken) → Task<LedgerOutcome>` with `enum LedgerOutcome { Duplicate, UnknownProfile, NotApplied, Applied }`. In one transaction: find the profile by the verified reference (the profile's `PublicId`) or by `ProviderSubscriptionId`; none → `UnknownProfile`, nothing written; insert the `billing_event` (a unique violation → `Duplicate`); apply; save with the concurrency token, retrying the whole unit once on a concurrency conflict.
- Produces: `ISubscriptionEffects.AfterChangeAsync(long userId, SubscriptionChange change, CancellationToken)` — implemented in Task 9; this task registers a no-op so it compiles, and calls it after the ledger commits.
- Handler outcomes: payments off → 404 (`BillingMessages.PaymentsDisabled`); provider ≠ `moneta` → 404; `Invalid` → 401; `Unreadable` → 400; any authentic event → 200.

- [ ] **Step 1: Write the failing tests** (signed bodies with the real `FORTUNA_MONETA_*` test settings, no Moneta call):
  - `GivenSignedActivation_WhenPosted_ThenProfileSubscribedPaid` (reference = profile public id → `Active`, `Sync`, `Monthly`).
  - `GivenBadSignature_WhenPosted_Then401AndNothingRecorded`; `GivenUnreadableBody_WhenPosted_Then400`.
  - `GivenSameEventTwice_WhenPosted_ThenAppliedOnce` (one `billing_event`).
  - `GivenNewerCancelThenOlderUpdate_WhenPosted_ThenStaysEnded` (Review Focus 2).
  - `GivenEventForAnotherApp_WhenPosted_Then200AndNothingRecorded` (Review Focus 3: unknown reference, unknown subscription id).
  - `GivenIncompleteState_WhenPosted_ThenRecordedNotApplied`.
  - `GivenSuspendedEvent_WhenPosted_ThenStateSuspended`.
  - `GivenPaymentsOff_WhenPosted_Then404`.
  - `BillingStateMapping`: each Moneta state of the table; an unknown price code → plan null and state null.
- [ ] **Step 2: Run** the classes — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: apply moneta's subscription events`.

### Task 7: The subscription routes

**Files:**
- Create: `src/Presentation/ArturRios.Fortuna.WebApi/Controllers/SubscriptionController.cs` (route `api/subscription`, `[RoleRequirement((int)HeimdallRoles.User)]`)
- Create in Command: `StartCheckoutCommand` (`Plan`, `Period`) → `StartCheckoutCommandOutput { Uri CheckoutUrl }`; `ChangePlanCommand` (`Plan`, `Period`) → `ChangePlanCommandOutput { string Applies /* "now" | "periodEnd" */; DateTimeOffset? At }`; `CancelSubscriptionCommand` → `CancelSubscriptionCommandOutput { DateTimeOffset EndsAt }`; `OpenCustomerAreaCommand` → `OpenCustomerAreaCommandOutput { Uri Url }`; validators for plan/period enums
- Create in Query: `GetSubscriptionQuery` → `SubscriptionQueryOutput` (FR-BL-10 fields: `source`, `plan`, `period`, `state`, `admitsServer`, `currentPeriodEndsAt`, `cancelsAtPeriodEnd`, `scheduledChange { plan, period, at }`, `dataDeletesAt`, `attachmentBytes`, `attachmentBytesAllowed`, `connections`, `connectionsAllowed`, `holdsData`)
- Modify: `FortunaCommandsServiceCollectionExtensions.cs`, `FortunaQueriesServiceCollectionExtensions.cs`
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Billing/SubscriptionRoutesTests.cs`

**Interfaces:**
- Consumes: `ISubscriptionStore` (Task 3), `IBillingProvider`, `IHeimdallPersonGateway` (Task 5) for a profile without an email.
- Checkout: `CheckoutRequest.ForSubscription(PlanCatalog.Code(plan), cycle, profile.PublicId.ToString(), CheckoutStyles.Hosted, customerEmail: profile.Email)`; idempotency key `checkout:{profilePublicId}:{plan}:{period}:{yyyyMMddHHmm}`. Change timing for the answer: bigger plan or longer period → `now`; otherwise `periodEnd` at `CurrentPeriodEndsAt`. Cancel: `CancelSubscriptionAsync(id, SubscriptionCancellationTimings.AtPeriodEnd, …)`; already cancelled → same answer without calling Moneta. Portal: `CreatePortalSessionAsync(customerId, subscriptionId)`.
- Every refusal sets `data.code` (Global Constraints) through `BillingRefusal { string Code; long? StoredBytes; long? AllowedBytes }`, the output type of the 4xx/503 answers, documented with `[ProducesResponseType<DataOutput<BillingRefusal>>(…)]`.

- [ ] **Step 1: Write the failing tests** (UC-84…88, each AF): `GivenNoSubscription_WhenCheckout_ThenMonetaAskedWithReferenceAndEmail` (fake records `Reference` = profile public id, `CustomerEmail`); `GivenLivePaid_WhenCheckout_Then409SubscriptionExists`; `GivenGrant_WhenCheckout_ThenAllowed`; `GivenLocalAccount_WhenCheckout_Then403`; `GivenSystemAdmin_WhenCheckout_Then403`; `GivenMonetaUnavailable_WhenCheckout_Then503BillingUnavailable`; `GivenNoEmailAndHeimdallDown_WhenCheckout_Then503BillingUnavailable`; `GivenSyncMonthly_WhenChangedToOpenFinance_ThenAppliesNow`; `GivenYearly_WhenChangedToMonthly_ThenAppliesAtPeriodEnd`; `GivenSamePlan_WhenChanged_Then400`; `GivenSuspended_WhenChanged_Then409PaymentOverdue`; `GivenCancelled_WhenCancelledAgain_ThenMonetaNotAskedAgain`; `GivenGrant_WhenCancelled_Then409NoPaidSubscription`; `GivenNeverPaid_WhenPortal_Then409`; `GivenUsage_WhenRead_ThenAllowancesAndHoldsData`; `GivenPaymentsOff_WhenAnyRoute_Then404`.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: add the subscription routes`.

### Task 8: The gates

**Files:**
- Create: `src/Presentation/ArturRios.Fortuna.WebApi/Security/SubscriptionGateMiddleware.cs` (after `UserProfileProvisioningMiddleware` in `FortunaPipelineExtensions`)
- Create: `src/Presentation/ArturRios.Fortuna.WebApi/Filters/BillingGateAttribute.cs` (`[Flags] enum BillingGates { OpenFinance = 1, ConnectionSlot = 2, SynchronizationAllowed = 4, AttachmentQuota = 8 }`, an `IAsyncActionFilter` resolved through `TypeFilterAttribute`, and `IApiResponseMetadataProvider` for 402/409/413)
- Modify: `ConnectionsController` (create: `OpenFinance | ConnectionSlot`; reauthenticate: `OpenFinance`), `ConnectionSynchronizationController` (`OpenFinance | SynchronizationAllowed`), `AttachmentsController` upload (`AttachmentQuota`)
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Billing/SubscriptionGateTests.cs`, `Billing/BillingGateTests.cs`

**Interfaces:**
- Consumes: `ISubscriptionStore`, `BillingOptions`, `BillingRefusal` (Task 7).
- Produces: `SubscriptionGateMiddleware.OpenPaths` — `/api/me` (exact), `/api/me/consents`, `/api/me/data-export`, `/api/me/erasure`, `/api/server`, `/api/subscription`, `/api/billing`, `/api/auth`, `/api/currencies`, `/healthcheck`, each with its sub-paths, matched with `PathString.StartsWithSegments(…, OrdinalIgnoreCase)`; everything else under `/api` is gated for a non-local `User` actor without an admitting subscription.
- Attachment quota: allowed = `PlanCatalog.AttachmentBytes`; the upload's size is the form file's `Length` (the action's `IFormFile`), refused when `usage.AttachmentBytes + size > allowed`.

- [ ] **Step 1: Write the failing tests** — `GivenNoSubscription_WhenAccountsListed_Then402SubscriptionRequired`; `GivenNoSubscription_WhenOpenRoutesCalled_ThenNot402` (theory over the open list including `/API/me/data-export/` — Review Focus 1); `GivenActive_WhenAccountsListed_Then200`; `GivenSuspended_WhenAccountsListed_Then200`; `GivenEnded_WhenAccountsListed_Then402`; `GivenLocalActor_WhenAnyRoute_ThenNotGated` (local auth on); `GivenSystemAdmin_WhenHealthDetailed_ThenNotGated`; `GivenPaymentsOff_WhenNoSubscription_ThenNothingGated`; `GivenSyncPlan_WhenConnectionCreated_Then402OpenFinanceRequired`; `GivenFiveConnections_WhenSixthCreated_Then409ConnectionLimit`; `GivenRevokedConnections_WhenCreated_ThenTheyDoNotCount`; `GivenSuspended_WhenSynchronized_Then402PaymentOverdue`; `GivenNearlyFullStorage_WhenAttachmentPushesPast_Then413WithBytes` (stored 1 073 741 000, upload 1 000 → 413, `storedBytes` and `allowedBytes` in `data`).
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS; then run `ConnectionCreationTests` and `AttachmentApiTests` (payments off) — unchanged, PASS.
- [ ] **Step 5: Commit** `feat: gate the server by the subscription`.

### Task 9: Ending, Pluggy removal, emails and the daily run

**Files:**
- Create: `src/Application/ArturRios.Fortuna.Shared/Billing/SubscriptionEffects.cs` (replaces Task 6's no-op), `IPluggyItemGateway.cs`, `IBillingEmailSender.cs`, `IUserDataPurge.cs`, `BillingRun.cs`
- Create: `src/Infrastructure/ArturRios.Fortuna.Integration/Ingestion/PluggyItemGateway.cs` (`DELETE items/{id}` with `PluggyApiKeyClient`; 404 is success), `src/Infrastructure/ArturRios.Fortuna.Integration/Email/HermesClient.cs` (port of moneta-api's `Infrastructure/Hermes/HermesClient.cs`: `POST api/emails`, bearer key, outcomes Accepted / RetryLater / Refused), `src/Infrastructure/ArturRios.Fortuna.Data/Billing/EfUserDataPurge.cs` (reuses `EfUserErasureStore`'s ordered deletion, keeping the profile, its subscription and its audit subject)
- Create: `src/Presentation/ArturRios.Fortuna.WebApi/Services/BillingRunHostedService.cs` (cron `0 3 * * *` UTC through the existing `CronSchedule`; does nothing with payments off)
- Test: `tests/Application/ArturRios.Fortuna.Shared.Tests/Billing/BillingRunTests.cs`, `SubscriptionEffectsTests.cs`; `tests/Infrastructure/ArturRios.Fortuna.Integration.Tests/Billing/PluggyItemGatewayTests.cs`, `HermesClientTests.cs`; `tests/Infrastructure/ArturRios.Fortuna.Data.Tests/Billing/UserDataPurgeTests.cs`

**Interfaces:**
- `SubscriptionEffects.AfterChangeAsync(userId, change, ct)`: `LostOpenFinance` or `Ended` → mark every non-revoked connection revoked (wiping its token as `Connection.Revoke()` does) and add a `PluggyItemDeletion` per item, then try each deletion at once; `Ended` → try the end email at once.
- `IPluggyItemGateway.DeleteAsync(string itemId, CancellationToken) → Task<bool>` (true when gone).
- `IBillingEmailSender.SendEndedAsync(string to, string displayName, DateTimeOffset deletesAt, CancellationToken)` and `SendWarningAsync(…)` → `Task<bool>` (accepted). Subjects: "Your Fortuna subscription has ended" and "Fortuna deletes your data on {date}"; bodies say the date in the profile's locale, that the app's Settings → Billing takes the data into the device, and that subscribing again keeps it.
- `BillingRun.ExecuteAsync(DateTimeOffset now, CancellationToken)` in this order, each step selecting only what is due and continuing past one item's failure: (1) end grants past their end; (2) for paid subscriptions `CancelsAtPeriodEnd`, `PastDue` or `Suspended` with `CurrentPeriodEndsAt + 1 day < now`, `GetSubscriptionStateAsync` and end the ended ones; (3) send end emails not yet sent; (4) send warnings where `DataDeletesAt - WarningDays <= now` and none sent; (5) purge where `DataDeletesAt <= now` and `DataDeletedAt` null and still `Ended`; (6) retry pending `PluggyItemDeletion`s. A profile without an email skips its emails (logged at warning, no address in the log).

- [ ] **Step 1: Write the failing tests** — `GivenGrantPastEnd_WhenRun_ThenEndedAndDeletionScheduled`; `GivenCancelledPastPeriodEndAndMonetaEnded_WhenRun_ThenEnded`; `GivenMonetaStillActive_WhenRun_ThenNotEnded`; `GivenMonetaDown_WhenRun_ThenOthersStillProcessed` (UC-91 AF-01); `GivenEndedSevenDaysBeforeDeletion_WhenRun_ThenWarningSentOnce` (run twice → one email); `GivenDeletionDue_WhenRun_ThenRecordsGoneProfileAndSubscriptionKept`; `GivenResubscribedBeforeDeletion_WhenRun_ThenNothingDeleted`; `GivenHermesDown_WhenRun_ThenDeletionNotDelayed`; `GivenPluggyRefuses_WhenRun_ThenDeletionRetriedNextRun`; `GivenEndedTwice_WhenEffectsRun_ThenOneEmailOneDeletionDate` (Review Focus 4); `GivenPaymentsOff_WhenRun_ThenNothingHappens` (Review Focus 5); `PluggyItemGateway`: 204 and 404 → true, 500 → false; `HermesClient`: 202 → accepted, 429 → retry later.
- [ ] **Step 2: Run** each class — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: end subscriptions and delete their data`.

### Task 10: Users, grants and erasure

**Files:**
- Modify: `src/Presentation/ArturRios.Fortuna.WebApi/Controllers/UsersController.cs` (`[HttpGet]` paged list; `[HttpPut("{id:guid}/grant")]`; `[HttpDelete("{id:guid}/grant")]`; all `[RoleRequirement((int)HeimdallRoles.SystemAdmin)]`)
- Create: `ListUsersQuery` → `UserSummaryOutput { Guid Id; string DisplayName; string? Email; DateTimeOffset CreatedAt; SubscriptionSummary? Subscription }`; `GrantPlanCommand` (`UserId`, `Plan`, `Until?`); `RemoveGrantCommand` (`UserId`)
- Modify: `src/Application/ArturRios.Fortuna.Command/Handlers/EraseUserCommandHandler.cs` (FR-BL-20: with payments on and a live paid subscription, `CancelSubscriptionAsync(…, Immediately)` first; unavailable → 503 `billing-unavailable`, nothing erased; then queue the user's Pluggy item deletions before the erasure removes the connections)
- Test: `tests/Presentation/ArturRios.Fortuna.WebApi.Tests/Billing/GrantTests.cs`, `Billing/ErasureBillingTests.cs`

**Interfaces:**
- Consumes: `Subscription.Grant`/`End` (Task 2), `ISubscriptionEffects` (Task 9).

- [ ] **Step 1: Write the failing tests** — `GivenAdmin_WhenUsersListed_ThenNamesEmailsAndSubscriptionsWithoutFinancialData` (body has none of the seeded account's name or amount); `GivenUser_WhenUsersListed_Then403`; `GivenUserWithoutSubscription_WhenGranted_ThenActiveGrantAdmitsServer`; `GivenEndedSubscription_WhenGranted_ThenDeletionCancelled`; `GivenLivePaid_WhenGranted_Then409PaidSubscriptionLive`; `GivenPastUntil_WhenGranted_Then400`; `GivenGrant_WhenRemoved_ThenEndedWithDeletionDate`; `GivenOpenFinanceGrant_WhenChangedToSync_ThenConnectionsRemoved`; `GivenNoGrant_WhenRemoved_Then404`; `GivenPaymentsOff_WhenGrantRoutes_Then404`; `GivenLivePaid_WhenErased_ThenCancelledImmediatelyThenErased`; `GivenMonetaDown_WhenErasedWithLivePaid_Then503AndNothingErased`.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS, plus the existing `UserErasure*` WebApi classes.
- [ ] **Step 5: Commit** `feat: grant plans and list users`.

### Task 11: Contract, native exclusions and documents

**Files:**
- Modify: `docs/openapi/fortuna.json`, `src/Presentation/ArturRios.Fortuna.WebApi/OpenApi/handler-messages.json` (regenerated)
- Modify: `native/fortuna-core/build.rs` (`exclusion_reason()`: `/api/server`, `/api/subscription*`, `/api/billing*` → "hosted billing"); `native/fortuna-core/include/fortuna_core.h` only if it changes (it must not: the route count stays 116)
- Modify: `README.md` (What it does: plans on a hosted instance; Backlog rows UC-83…91 without issue links, marked ✅), `CHANGELOG.md` (`[Unreleased]` → Added: plans and billing behind `FORTUNA_PAYMENTS_ENABLED`; the new settings; migration `AddBilling`)

- [ ] **Step 1: Regenerate** `python3 scripts/openapi.py`; then `python3 scripts/openapi.py --check` — exit 0.
- [ ] **Step 2: Run** `ci/native-build.sh` (fmt, clippy, tests, release build, header unchanged) — exit 0.
- [ ] **Step 3: Run** `dotnet test src/ArturRios.Fortuna.sln -m:1 --filter "Category=Unit"` and the OpenAPI functional classes (`--filter "Category=Functional&FullyQualifiedName~OpenApi"`) — PASS; then `ci/test.sh` once, alone — PASS.
- [ ] **Step 4: Commit** `docs: record billing in the contract and readme`.
