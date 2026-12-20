# Billing in the app (Project 2, plan 3 of 4) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** fortuna-ui shows the plans, subscribes on Moneta's checkout, manages the subscription, tells the user what it allows, moves their data between the device and the server, and lets the administrator grant plans — showing nothing of it where the instance takes no payments.

**Architecture:** A `billing` feature (data, state, ui) over the regenerated API client. The plans come from the instance the user would subscribe on, which in local mode is the build's default instance, through a dio of its own. Moneta's pages open outside the app through one `ExternalPageOpener` (web: a tab opened on the click; elsewhere: the system browser). Data moves use a short-lived `LocalCoreSession` — the core opened, signed in to the local account and closed again — so the server session and the local data never share a transport. Notices are one more wrapper in `MaterialApp.router(builder:)` beside `BackupReminderBanner`.

**Tech Stack:** Flutter 3.50.1, Riverpod, go_router, dio + the generated `fortuna_api_client`, `url_launcher` (added here), `package:web`, flutter_test.

**Spec:** fortuna-api `docs/superpowers/specs/2026-12-18-fortuna-billing-and-sync-design.md` (Project 2, "The app", "Moving data up and down", "Accounts") and fortuna-ui pull request #192: System Requirements §3.17 (FR-BL-01…18), §5, §7; Use Cases UC-49…54; Business Rules BR-43…46; Operations §6.3 *Billing return pages*. The API it calls is fortuna-api #335 (§5.11, §5.1), built by plans 1 and 2.

**Depends on:** fortuna-api plans 1 and 2 merged into fortuna-api `develop` (the contract, the header and the two native import exports). Branch `feature/billing` in fortuna-ui from `develop`.

## Global Constraints

- Payments disabled (`GET /api/server` → `paymentsEnabled: false`) or unknown (unreachable): no Plans entry, no Billing section, no notice, no billing refusal text anywhere (FR-BL-02, BR-43). The free app is never limited.
- The plans' instance (FR-BL-01): the configured instance in connected and self-hosted modes; in local mode `AppConfig.apiBaseUrl` when `hasDefaultInstance`, otherwise none.
- Prices: the locale's currency — `BRL` when the language is Portuguese, otherwise `USD`; the other currency if only it is listed; "Price at checkout" if none; amounts are minor units, formatted with the existing money formatter, never computed with `double`.
- Billing refusals are told apart by `data.code` only: `subscription-required`, `open-finance-required`, `payment-overdue`, `connection-limit`, `attachment-quota` (`storedBytes`, `allowedBytes`), `billing-unavailable`, `subscription-exists`, `no-paid-subscription`, `paid-subscription-live`, `account-not-empty`. The text shown is the API's message (FR-DA-14), except the copy this plan fixes below.
- Fixed copy: "Bank connections come with Sync + Open Finance." · "You have 5 of 5 bank connections. Remove one to add another." · "Your payment is overdue, so bank synchronizations are paused." · "Your payment is late. Moneta is retrying it." · "Your subscription ended on {date}. The server deletes your data on {date}." · "Waiting for Moneta to confirm your payment…" · "Everything else in Fortuna is free on this device." · "There is no free trial." · "An account on Fortuna's server needs an invitation." · "Price at checkout".
- External pages: only `https` with a host name; on the web the tab is opened synchronously in the click handler and navigated once the API answers (closed again if it fails); elsewhere `launchUrl(uri, mode: LaunchMode.externalApplication)`.
- Waiting after checkout: read `GET /api/subscription` every 5 s and on resume, stop when `admitsServer` is true, after 1 hour, or when the user stops.
- Tests: Given-When-Then names citing UC/AF ids; controls found by `Key('billing.…')`; the clock only through `clockProvider` (`tool/check_boundaries.dart`); `flutter test` and `flutter analyze` from `~/sdk/flutter/bin`; `dart format` clean.
- Commits as in plan 1 (lowercase Conventional Commits, ≤ 50 characters, `Claude-Session` trailer, authored as the owner). The pull request changes no `yggdrasil.yml`.

## Review Focus

1. **A user in local mode who is not invited** follows *Subscribe*, cannot sign up, and comes back: the device is still in local mode with its data and its local session, untouched. Test in Task 6.
2. **The checkout tab is closed without paying**, then the app is resumed: the waiting stops at the hour or by the user, nothing changes, and *Subscribe* works again. Test in Task 6.
3. **Moving data up fails** (wrong local password, the server refuses the archive for storage): the device stays in local mode with its data; a wrong password is said as the core says it, and the user may retry. Test in Task 7.
4. **Taking data down on a device whose own local data the user refuses to save** (closes the save dialog): nothing changes and the offer stays. Test in Task 7.
5. **The instance switches payments off** while the app is open: the next read removes every notice and the Billing section without a restart, and a stale `402` is never shown. Test in Task 9.

---

### Task 1: The contract, the header and failures with codes

**Files:**
- Modify: `api/fortuna.json` (copied from fortuna-api `develop`), `packages/fortuna_api_client/**` (regenerated with `dart run tool/generate_api_client.dart`), `native/include/fortuna_core.h` (from fortuna-api `develop`), `lib/core/bindings/fortuna_bindings.dart` and `fortuna_routes.dart` (`dart run tool/generate_bindings.dart`), `native/CORE_VERSION` (fortuna-api's `develop` commit that carries plans 1 and 2)
- Modify: `lib/core/result/result.dart` (`FailureKind.paymentRequired`, `FailureKind.tooLarge`; `Failure` gains `final String? code` and `final Map<String, Object?> details` with `const {}` default; `map` keeps both), `lib/core/network/api_client.dart` (`402 → paymentRequired`, `413 → tooLarge`; `code` and `details` from the envelope's `data` when it is an object with a string `code`)
- Test: `test/core/network/failure_from_dio_test.dart` (extend), `test/core/result/result_test.dart` (extend)

**Interfaces:**
- Produces: `Failure.code`, `Failure.details`, `FailureKind.paymentRequired`, `FailureKind.tooLarge`.

- [ ] **Step 1: Write the failing tests** — `GivenA402WithCode_WhenMapped_ThenPaymentRequiredWithCodeAndApiMessage`; `GivenA413WithBytes_WhenMapped_ThenTooLargeWithDetails` (`details['storedBytes'] == 1073741000`); `GivenA409WithoutCode_WhenMapped_ThenConflictWithNullCode`; `GivenFailureWithCode_WhenMapped_ThenCodeKept`.
- [ ] **Step 2: Run** `~/sdk/flutter/bin/flutter test test/core/network/failure_from_dio_test.dart test/core/result/result_test.dart` — FAIL.
- [ ] **Step 3: Implement**; regenerate the client and bindings; run `ci/api-client-drift.sh`, `ci/header-drift.sh` and `ci/bindings-drift.sh` — exit 0.
- [ ] **Step 4: Run** the two test files, then `flutter analyze` — PASS, no issues.
- [ ] **Step 5: Commit** `build: take the billing contract and core`.

### Task 2: The billing repository and the plans' instance

**Files:**
- Create: `lib/features/billing/domain/plans.dart` (`enum PlanId { sync, syncOpenFinance }`, `enum BillingPeriod { monthly, yearly }`, `class PlanOffer`, `class PlanPrice`, `class ServerOffer { bool paymentsEnabled; List<PlanOffer> plans; }`), `lib/features/billing/domain/subscription.dart` (`class SubscriptionStatus` with every field of the API's `GET /api/subscription`, including `holdsData`; `enum SubscriptionSource { paid, grant }`, `enum SubscriptionStateKind { active, pastDue, suspended, ended }`)
- Create: `lib/features/billing/data/billing_repository.dart` (`abstract interface class BillingRepository` and `HttpBillingRepository.fromDio`), `lib/features/billing/data/plans_source.dart` (`plansDioProvider`: the main `dioProvider` in connected and self-hosted modes; in local mode a plain dio on `AppConfig.apiBaseUrl` without the token interceptor, or `null` without a default instance)
- Test: `test/features/billing/data/billing_repository_test.dart` (with `test/support/api_stub.dart`), `test/features/billing/data/plans_source_test.dart`

**Interfaces:**
- Produces `BillingRepository`: `Future<Result<ServerOffer>> offer()`; `Future<Result<SubscriptionStatus>> subscription()`; `Future<Result<Uri>> startCheckout(PlanId, BillingPeriod)`; `Future<Result<PlanChange>> changePlan(PlanId, BillingPeriod)` (`PlanChange { bool appliesNow; DateTime? at }`); `Future<Result<DateTime>> cancel()`; `Future<Result<Uri>> customerArea()`; `Future<Result<Page<UserSummary>>> users({int page})`; `Future<Result<void>> grant(String userId, PlanId, DateTime? until)`; `Future<Result<void>> removeGrant(String userId)`.
- Produces: `billingRepositoryProvider`, `offerProvider` (`FutureProvider<ServerOffer?>`, `null` when no plans' instance or unreachable — treated as payments off by every screen).

- [ ] **Step 1: Write the failing tests** — one per method mapping the generated client's answers (paths and bodies of fortuna-api §5.11) and a refusal keeping its code; `GivenLocalModeWithDefaultInstance_WhenPlansDioRead_ThenDefaultAddressWithoutToken`; `GivenLocalModeWithoutDefaultInstance_WhenOfferRead_ThenNull`.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: read plans and the subscription`.

### Task 3: Opening Moneta's pages

**Files:**
- Modify: `pubspec.yaml` (`flutter pub add url_launcher`, the version pub resolves), `android/app/src/main/AndroidManifest.xml` (`<queries>` with a `VIEW` intent for `https`)
- Create: `lib/core/navigation/external_page_opener.dart` (interface, `externalPageOpenerProvider`, `isAllowedExternalAddress(Uri)`), `platform_external_page_opener_web.dart`, `platform_external_page_opener_io.dart` (conditional import as `document_navigator` does), `test/support/fake_external_page_opener.dart`
- Test: `test/core/navigation/external_page_opener_test.dart`

**Interfaces:**
- Produces: `abstract interface class ExternalPageOpener { PendingExternalPage begin(); }` and `abstract interface class PendingExternalPage { Future<bool> open(Uri address); void abandon(); }` — `begin()` is called in the click handler (on the web it opens the blank tab then), `open` navigates it, `abandon` closes it.

- [ ] **Step 1: Write the failing tests** — `isAllowedExternalAddress`: `https://moneta.example/c/1` true; `http://…` false; `https://10.0.0.1/` false; `javascript:` false; the fake records the addresses it opened and abandoned.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS; `flutter analyze` clean.
- [ ] **Step 5: Commit** `feat: open moneta's pages outside the app`.

### Task 4: Routes and the guard

**Files:**
- Modify: `lib/app/routes.dart` (`plans = '/plans'`, `billingSubscribed = '/billing/subscribed'`, `billingCheckoutClosed = '/billing/checkout-closed'`, `billingDone = '/billing/done'`, `settingsBilling = '$settings/billing'`, `adminUsers = '$admin/users'`; a new `static const Set<String> open = {plans, billingSubscribed, billingCheckoutClosed, billingDone}` — reachable signed in or not, in every mode), `lib/app/route_guard.dart` (`open` checked first, before the instance is resolved for the three return pages and after it for `/plans`), `lib/app/router.dart` (the routes; return pages and Plans outside the `ShellRoute` when signed out, inside it when signed in)
- Create: `lib/features/billing/ui/return_page.dart` (`BillingReturnPage(kind)`: "Payment received. Go back to Fortuna to continue." / "The checkout was closed. Nothing was charged." / "You can go back to Fortuna now."; reads nothing)
- Test: `test/app/route_guard_test.dart` (extend), `test/features/billing/ui/return_page_test.dart`

- [ ] **Step 1: Write the failing tests** — `GivenSignedOut_WhenPlansOpened_ThenAdmitted`; `GivenSignedInOwner_WhenPlansOpened_ThenAdmittedNotSentHome`; `GivenUnresolvedInstance_WhenReturnPageOpened_ThenAdmitted`; `GivenAdministrator_WhenSettingsBillingOpened_ThenSentHome`; `GivenOwner_WhenAdminUsersOpened_ThenSentHome`; each return page shows its text and no button that calls anything.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: route plans and billing pages`.

### Task 5: The Plans screen (UC-49)

**Files:**
- Create: `lib/features/billing/state/plans_controller.dart`, `lib/features/billing/ui/plans_screen.dart`
- Create: `lib/features/billing/domain/public_pages.dart` — `abstract final class PublicPages` with `features`, `plans`, `terms`, `refundPolicy`, `privacy`: `https://docs.artur-rios.tech/fortuna-docs/features/`, `…/plans/`, `…/legal/terms/`, `…/legal/refund-policy/`, `…/legal/privacy/` (plan 4), opened through `ExternalPageOpener`
- Modify: `lib/features/preferences/ui/settings_screen.dart` (a *Plans* entry, `Key('settings.plans')`, when `offerProvider` reports payments on and the user has no admitting subscription), `lib/features/setup/ui/setup_screen.dart` (a *See plans* link under "Sign in to Fortuna's server" when the build has a default instance that takes payments)
- Test: `test/features/billing/ui/plans_screen_test.dart`

- [ ] **Step 1: Write the failing tests** — `GivenPortugueseLocale_WhenPlansShown_ThenBrlMonthlyAndYearly` (R$ 19,90 and R$ 199,00 for Sync from minor units 1990 and 19900); `GivenEnglishLocale_WhenPlansShown_ThenUsd`; `GivenOnlyUsdListed_WhenPortuguese_ThenUsdShown` (AF-02); `GivenNoPrices_WhenShown_ThenPriceAtCheckout`; `GivenPaymentsOff_WhenOpenedByAddress_ThenNoPlansMessage` (AF-01); `GivenUnreachable_WhenShown_ThenReasonAndTryAgain` (AF-03); `GivenSubscriber_WhenShown_ThenCurrentPlanMarkedAndChangeOffered` (AF-05); the three fixed statements present; `GivenPlans_WhenTermsTapped_ThenTermsPageOpenedOutsideApp` (fake opener records `PublicPages.terms`).
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: show the plans`.

### Task 6: Subscribing (UC-50)

**Files:**
- Modify: `lib/core/config/instance_config.dart` (`Future<void> useDefaultInstance()` — removes `instanceMode` and `instanceAddress`, sets `connected` on `AppConfig.apiBaseUrl`; refuses without a default instance; the core's database is not touched)
- Create: `lib/features/billing/state/subscribe_controller.dart` (states `SubscribeIdle`, `SubscribeNeedsAccount`, `SubscribeOpening`, `SubscribeWaiting(since)`, `SubscribeConfirmed`, `SubscribeStopped`, `SubscribeFailed(failure)`), `lib/features/billing/ui/subscribe_flow.dart` (the explanation for local or signed-out users with *Sign in* and *Sign up with an invitation*, the waiting view with *Stop waiting*)
- Test: `test/features/billing/state/subscribe_controller_test.dart`, `test/features/billing/ui/subscribe_flow_test.dart`, `test/core/config/instance_config_test.dart` (extend)

**Interfaces:**
- Consumes: `BillingRepository.startCheckout`, `.subscription` (Task 2); `ExternalPageOpener` (Task 3); `clockProvider`; `AppLifecycleListener` for resume.
- Produces: `subscribeControllerProvider`; `SubscribeConfirmed` hands over to Task 7's move-up offer.

- [ ] **Step 1: Write the failing tests** — `GivenLocalMode_WhenSubscribe_ThenNeedsAccountAndLocalSessionKept`; `GivenNeedsAccount_WhenSignInChosen_ThenDefaultInstanceUsedAndCoreUntouched`; `GivenUserReturnsWithoutAccount_WhenBackToLocal_ThenLocalModeWithData` (Review Focus 1: `useLocalMode()` restores local mode and the local sign-in screen); `GivenSignedIn_WhenSubscribe_ThenTabBegunBeforeCheckoutRequest` (fake opener: `begin` before the repository call, then `open` with the URL); `GivenCheckoutRefused_WhenSubscribe_ThenTabAbandonedAndApiMessage` (AF-07); `GivenWaiting_WhenSubscriptionAdmits_ThenConfirmed` (fake clock, polls at 5 s); `GivenWaiting_WhenAnHourPasses_ThenStopped` (Review Focus 2); `GivenWaiting_WhenResumed_ThenReadAtOnce`; `GivenStopped_WhenSubscribeAgain_ThenNewCheckout`.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: subscribe through moneta`.

### Task 7: Moving data (FR-BL-14…17, UC-50 AF-02/03, UC-53)

**Files:**
- Create: `lib/features/billing/data/local_core_session.dart` — `LocalCoreSession.open(Ref)`: builds a core dispatcher as `coreDispatcherProvider` does (same database path and configuration) wrapped as `api_client.dart` builds the offline dio, holding its own token in memory only; `Future<Result<bool>> localAccountExists()`; `Future<Result<void>> unlock(String password)`; `Future<Result<CreatedLocalAccount>> createLocalAccount(...)` (UC-06's request); `Future<Result<PersonalArchive>> exportArchive()` (the core's `POST /api/me/data-export` and its job); `Future<Result<ImportOutcome>> importArchive(Uint8List zip, ArchiveImportMode mode)` (`content` as base64); `Future<void> close()`. Only one may be open, and never in local mode (the main dispatcher holds the database lock; opening then fails with `openElsewhere`, reported as such).
- Create: `lib/features/billing/data/data_import_repository.dart` (`HttpDataImportRepository`: multipart `POST /api/me/data-import` with `archive` and `mode`, then polls `GET /api/me/data-import/{jobId}` every 2 s until `Completed`/`Failed`)
- Create: `lib/features/billing/state/data_move_controller.dart` with `moveUp()`, `saveLocalBeforeJoining()`, `takeDown()`, `replaceServerWithThisDevice()`; `lib/features/billing/ui/data_move_screens.dart` (password prompt, progress, outcomes)
- Modify: `lib/core/storage/preferences_store.dart` (`PreferenceKey.localDataSettledFor` — the server subject whose data question this device has answered, so FR-BL-15 is asked once)
- Test: `test/features/billing/state/data_move_controller_test.dart`, `test/features/billing/ui/data_move_screens_test.dart`

**Interfaces:**
- Consumes: `ArchiveSaver` and `PersonalExportRepository` (privacy feature) for saving and downloading archives; `SubscriptionStatus.holdsData` (Task 2); `InstanceConfigController.useLocalMode()`.
- Behaviour, in order: **up** — unlock → export from the core → upload in `empty` → on `Completed` record `localDataSettledFor`; **join** — when signed in through Heimdall, the server `holdsData`, a local account exists and `localDataSettledFor` is not this subject: unlock → export → save where the user chooses → record; the user may instead go back to local mode; **down** — download the server's archive → if a local account exists: unlock, export and save the local data, then import in `replace`; otherwise create the local account (show its recovery codes as UC-06 does) and import in `empty` → `useLocalMode()` → sign in locally with the same password; **resubscribe with this device's copy** — download and save the server's archive, then unlock, export and upload in `replace`.

- [ ] **Step 1: Write the failing tests** — `GivenEmptyServerAndLocalAccount_WhenMoveUp_ThenExportedAndImportedEmpty`; `GivenWrongPassword_WhenMoveUp_ThenCoreMessageAndRetryPossible` (Review Focus 3); `GivenServerRefusesQuota_WhenMoveUp_ThenStillLocalWithData` (Review Focus 3); `GivenServerHoldsDataAndLocalAccount_WhenSignedIn_ThenSaveRequiredBeforeUse`; `GivenSettledForThisSubject_WhenSignedInAgain_ThenNotAsked`; `GivenNoLocalAccount_WhenTakeDown_ThenAccountCreatedImportedEmptyAndLocalMode`; `GivenLocalData_WhenTakeDown_ThenSavedThenReplaced`; `GivenSaveDialogClosed_WhenTakeDown_ThenNothingChanges` (Review Focus 4); `GivenImportFails_WhenTakeDown_ThenStaysOnServer` (UC-53 AF-03); `GivenResubscribeWithThisDevice_WhenChosen_ThenServerArchiveSavedFirst`; `GivenLocalMode_WhenSessionOpened_ThenRefusedOpenElsewhere`.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: move data between device and server`.

### Task 8: Settings → Billing (UC-51)

**Files:**
- Create: `lib/features/billing/state/billing_controller.dart`, `lib/features/billing/ui/billing_settings_screen.dart` (FR-BL-08 facts; *Change plan* → Plans in change mode with FR-BL-09's confirmation; *Cancel* with FR-BL-10's confirmation; *Payments and receipts* → customer area; grant and ended states as UC-51 AF-03/04, *Take my data* → Task 7's `takeDown`)
- Modify: `lib/features/preferences/ui/settings_screen.dart` (a *Billing* section, `Key('settings.billing')`, signed in through Heimdall, payments on)
- Test: `test/features/billing/ui/billing_settings_screen_test.dart`

- [ ] **Step 1: Write the failing tests** — `GivenActiveMonthlySync_WhenShown_ThenPlanRenewalAndUsage` (attachments as "0.5 GB of 1 GB" formatted per locale, connections "0 of 0" hidden for Sync); `GivenChangeToSync_WhenConfirmed_ThenSaysConnectionsRemovedAtPeriodEnd`; `GivenMonthlyToYearly_WhenConfirming_ThenSaysNowAndYearlyPrice`; `GivenCancel_WhenConfirmed_ThenEndDateShown`; `GivenGrantWithoutEnd_WhenShown_ThenGrantedNoEndAndSubscribeOnly`; `GivenEnded_WhenShown_ThenDeletionDateAndTakeMyData`; `GivenCustomerArea_WhenChosen_ThenOpenedOutsideApp`; `GivenMonetaUnavailable_WhenCancel_ThenApiMessage`.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: manage the subscription in settings`.

### Task 9: Notices and refusals (UC-52)

**Files:**
- Create: `lib/features/billing/state/subscription_watch.dart` (`subscriptionWatchProvider`: reads on session start, on resume and hourly, as `backup_reminder_state.dart` does; invalidated by any `paymentRequired` failure), `lib/features/billing/ui/subscription_notice.dart` (the wrapper: the gate in place of the owner's screens for `subscription-required` / not admitting; banners for past due, suspended, ended-and-kept)
- Modify: `lib/app/app.dart` (nest `SubscriptionNotice` inside `BackupReminderBanner`), the Sources feature's connection create, reauthenticate and synchronize error display, and the attachments upload error display (use `Failure.code` for the fixed copy and the bytes)
- Test: `test/features/billing/ui/subscription_notice_test.dart`, extend `test/features/ingestion/…` and `test/features/attachments/…` widget tests for the codes

- [ ] **Step 1: Write the failing tests** — `GivenNotAdmitting_WhenAppShown_ThenGateWithPlansTakeDataAndSignOut`; `GivenPastDue_WhenShown_ThenLateBanner`; `GivenSuspended_WhenShown_ThenOverdueBannerWithPayNow`; `GivenEndedKept_WhenShown_ThenDeletionBannerWithTakeData`; `GivenPaymentsTurnedOff_WhenNextRead_ThenEveryNoticeGone` (Review Focus 5); `GivenLocalMode_WhenShown_ThenNoNotice`; `GivenOpenFinanceRequired_WhenConnecting_ThenFixedCopyAndSeePlans`; `GivenConnectionLimit_WhenConnecting_ThenFixedCopy`; `GivenPaymentOverdue_WhenSynchronizing_ThenFixedCopyAndPayNow`; `GivenAttachmentQuota_WhenUploading_ThenBytesUsedAndAllowed`.
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: say what the subscription allows`.

### Task 10: Users and grants (UC-54)

**Files:**
- Create: `lib/features/administration/ui/users_screen.dart`, `lib/features/administration/state/users_controller.dart` (paged list; *Grant* with plan and an end date or "No end"; *Remove grant* with the confirmation of FR-BL-18)
- Modify: `lib/app/navigation_shell.dart` (an administrator destination *Users* when the instance takes payments)
- Test: `test/features/administration/users_screen_test.dart`

- [ ] **Step 1: Write the failing tests** — `GivenUsers_WhenListed_ThenNameEmailCreatedAndSubscription`; `GivenUser_WhenGrantedWithNoEnd_ThenGrantSentAndRowUpdated`; `GivenGrant_WhenRemoved_ThenConfirmationStatesThirtyDays`; `GivenLivePaid_WhenGranted_ThenApiRefusalShown`; `GivenPaymentsOff_WhenAdminShown_ThenNoUsersDestination`; the screen shows no amount anywhere (FR-AD-03).
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `feat: grant plans from administration`.

### Task 11: Finish

- [ ] **Step 1: Run** `~/sdk/flutter/bin/flutter analyze`, `dart run tool/check_boundaries.dart`, `~/sdk/flutter/bin/dart format --set-exit-if-changed lib test`, then the whole `~/sdk/flutter/bin/flutter test` — all exit 0.
- [ ] **Step 2: Run** `ci-check analyze-and-test` in fortuna-ui (CI's image) and `~/sdk/flutter/bin/flutter build web --release` — exit 0. The Android build with `url_launcher` is proven by the `build` check when the release is cut; `ci-check build` needs the signing credentials, which stay in Jenkins.
- [ ] **Step 3: Update** `CHANGELOG.md` (`[Unreleased]` → Added: the plans, subscribing, Settings → Billing, the notices, moving data, the administrator's users and grants; nothing shows on an instance without payments).
- [ ] **Step 4: Commit** `docs: record billing in the changelog`.
