# UC-82 Sign Up by Invitation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a person sign up to Fortuna with a Heimdall invitation code — by password or by Google — and let a client
ask whether a code is valid and whether Fortuna's scope needs one.

**Architecture:** fortuna-api already relays Fortuna's anonymous auth routes to Heimdall through
`IHeimdallAuthGateway` (UC-76, UC-81). This adds an optional `invitationCode` to the register and Google relays, maps
Heimdall's new answers (`201` account created, `403` invitation only, `400` code not valid, `409` address held), and
adds two anonymous relays: the code check and the registration-mode lookup. Fortuna's scope id is always attached by
fortuna-api, never taken from the caller.

**Tech Stack:** .NET 10, ASP.NET Core, xUnit, the existing gateway/command/controller layers; `scripts/openapi.py`
for the committed OpenAPI document; the native core (`native/fortuna-core`) generates its operation table from it.

**Spec:** heimdall-api `docs/superpowers/specs/2026-12-02-registration-invitations-design.md` (§5.6 Fortuna) and
heimdall-api develop: `CHANGELOG.md` `[Unreleased]`, `docs/requirements/` UC-68, FR-RI-20..23, AF-25h/i, and
`src/Application/ArturRios.Heimdall.Shared/Messages/AuthMessages.cs` for the exact messages.

**Issue:** #279 (UC-82: Sign up by invitation through the Fortuna API).

## Global Constraints

- Heimdall endpoints used: `POST /api/auth/register` `{ name, email, password, scopeId, invitationCode? }`
  (`202` pending as today; with a code `201` `{ personId }`), `POST /api/auth/google`
  `{ idToken, scopeId, invitationCode? }`, `POST /api/auth/invitations/check` `{ code, scopeId }` →
  `{ valid, expiresAt }`, `GET /api/auth/registration-mode?scopeId=` → `{ mode }`. Mode names as Heimdall spells
  them: `Closed`, `InviteOnly`, `OpenWithInvites`, `OpenWithoutInvites`.
- Heimdall's messages relayed verbatim where named below: `"This scope accepts registrations by invitation only."`,
  `"This invitation code is not valid."`, `"This address already has an account. Sign in instead."`,
  `"Your account is ready. You can sign in now."`.
- Fortuna's new routes are anonymous and use `AnonymousRateLimitPolicy`, like UC-81. The trusted-caller headers
  (FR-ID-49) apply to them as to every relay.
- The invitation code is never logged, echoed or stored by fortuna-api (as the confirmation password, FR-ID-48).
  It is sent trimmed; Heimdall canonicalises it.
- No `personId` is returned to the client: Fortuna's profile is still provisioned on the first authenticated request.
- Tests: Given-When-Then names, `[Trait("Category", "Unit")]` / `"Functional"` as the projects already do.
  Gate per task: `dotnet build src/<solution>` and `dotnet test` with `--filter Category=Unit` on the touched test
  projects, plus the touched functional test classes one at a time; Task 4 also runs `python3 scripts/openapi.py
  --check` and `ci/native-build.sh`.
- Commits: lowercase Conventional Commits, ≤ 50 characters, body at 72 saying why, no attribution lines. Branch
  `feature/uc-82-sign-up-by-invitation` from `develop`; no push.

## Review Focus

1. A codeless register to an `InviteOnly` scope must tell the client to ask for a code, not "not accepting new
   accounts" — Task 2's tests.
2. A wrong code must give one answer whatever the cause, and never reveal an address — Task 2.
3. `201` vs `202`: a client must be able to tell "account ready, sign in" from "check your email" — Task 3.
4. The code must not reach a log line (request logging, exception logging on an upstream failure) — Task 3.
5. A caller-supplied `scopeId` on the new routes must be ignored; Fortuna's configured scope is used — Task 4.

---

### Task 1: Requirements

**Files:** `docs/requirements/Use Case Specification Document.md`, `System Requirements Document.md`,
`Testing Specification Document.md` (if it lists per-UC tests), `README.md` (tracker row ⬜ UC-82 linking the issue,
in the existing style).

- [ ] **Step 1:** Add `### UC-82: Sign Up by Invitation through the Fortuna API` after UC-81, in UC-81's format:
  actors, preconditions (Fortuna's scope mode accepts invitations: `InviteOnly` or `OpenWithInvites`), main flow
  (password sign-up with code → `201`, "Your account is ready. You can sign in now.", sign in through UC-76), and
  AFs: Google with a code; code check (`200` `{ valid, expiresAt }`); mode lookup (`200` `{ mode }`); code not valid
  → `400` Heimdall's message; address held → `409` Heimdall's message, code not spent; codeless in `InviteOnly` →
  `403` "This scope accepts registrations by invitation only."; Closed → `403` as UC-81 AF-02; malformed → `400`
  without calling Heimdall; Heimdall unreachable → `503`; rate limit → `429` as UC-81 AF-08.
- [ ] **Step 2:** Amend UC-81: its precondition reads "the scope's registration mode opens self-registration
  (`OpenWithInvites` or `OpenWithoutInvites`)", and AF-02 points to UC-82 for `InviteOnly`.
- [ ] **Step 3:** Add FR-ID-50.. for: the optional code on register and Google; the `201` answer; the code check
  route; the mode route; relaying the four Heimdall messages; never logging the code. Add the endpoint table rows
  and the traceability rows.
- [ ] **Step 4:** Commit `docs: specify uc-82 sign up by invitation`.

### Task 2: Gateway

**Files:** `src/Application/ArturRios.Fortuna.Shared/Security/IHeimdallAuthGateway.cs`,
`src/Infrastructure/ArturRios.Fortuna.Integration/Security/HeimdallAuthGateway.cs`,
`tests/Infrastructure/ArturRios.Fortuna.Integration.Tests/HeimdallAuthGatewayTests.cs`.

**Interfaces (produces):**
- `RegisterAsync(string name, string email, string password, Guid scopeId, string? invitationCode, CancellationToken)`
  → `HeimdallAuthResult<HeimdallRegistrationResult>` where `HeimdallRegistrationResult { bool AccountCreated }`
  (`true` on Heimdall `201`, `false` on `202`).
- `GoogleSignInAsync(string idToken, Guid scopeId, string? invitationCode, CancellationToken)`.
- `CheckInvitationCodeAsync(string code, Guid scopeId, CancellationToken)` →
  `HeimdallAuthResult<HeimdallInvitationCheckResult>` `{ bool Valid, DateTime? ExpiresAt }`.
- `GetRegistrationModeAsync(Guid scopeId, CancellationToken)` → `HeimdallAuthResult<HeimdallRegistrationModeResult>`
  `{ string Mode }`.
- New `HeimdallAuthOutcome.InvitationRequired` (next free value): produced by `RegisterAsync` and
  `GoogleSignInAsync` on a `403` whose message is Heimdall's `RegistrationByInvitationOnly`; any other `403` on
  register stays `Closed`. The match is on that one constant, kept in the gateway with a comment naming Heimdall's
  `AuthMessages.RegistrationByInvitationOnly`.
- `invitationCode` is omitted from the JSON body when null (so an older Heimdall sees today's body).

- [ ] **Step 1:** Write failing tests (fake `HttpMessageHandler`, as the file does): body carries `invitationCode`
  only when given; `201` → `AccountCreated = true`; `202` → `false`; `403` invite-only message →
  `InvitationRequired`; other `403` → `Closed`; `400` → `InvalidRequest` with Heimdall's message kept in
  `Message`; check and mode parse their bodies; the mode route sends `scopeId` as a query parameter.
- [ ] **Step 2:** Run them: FAIL. Implement. Run: PASS.
- [ ] **Step 3:** Commit `feat(uc-82): relay invitation codes to heimdall`.

### Task 3: Register and Google with a code

**Files:** the register and Google commands/outputs/validators in `src/Application/ArturRios.Fortuna.Command`,
`HeimdallAuthCommandHandlers.cs`, `src/Application/ArturRios.Fortuna.Shared/Messages/HeimdallAuthMessages.cs`,
`AuthController.cs` (`Register`, `Google`), their unit and functional tests (`HeimdallCredentialCommandHandlerTests`,
`HeimdallAuthProxyTests`, `HeimdallRelayEndToEndTests`), `CHANGELOG.md`.

- [ ] **Step 1:** Failing tests:
  - register with a code, Heimdall `201` → Fortuna `201` with message `AccountCreated`
    ("Your account is ready. You can sign in now."), no `personId`;
  - register without a code → `202` unchanged;
  - `InvitationRequired` → `403` "This scope accepts registrations by invitation only.";
  - `Closed` → `403` `RegistrationUnavailable` unchanged;
  - with a code, `InvalidRequest` → `400` with Heimdall's message, or `InvitationCodeInvalid` when it named none;
  - `409` relayed as today;
  - Google with a code passes it; Google `InvitationRequired` → `403` the same message; Google `400` with a code →
    Heimdall's message;
  - the validator accepts a missing code and refuses a code over 64 characters (`400`, Heimdall not called);
  - a functional test that the code never appears in captured log output.
- [ ] **Step 2:** Run: FAIL. Implement: add `string? InvitationCode` to both commands, the messages, the mappings
  (the controller picks `201` when the output says the account was created). Run: PASS.
- [ ] **Step 3:** CHANGELOG `[Unreleased]` `### Added` (UC-82, #279).
- [ ] **Step 4:** Commit `feat(uc-82): sign up with an invitation code`.

### Task 4: Code check and mode lookup routes

**Files:** new query/command + handler for each (follow how anonymous relays are laid out), `AuthController.cs`
(`POST invitations/check` `{ code }` → `200` `{ valid, expiresAt }`; `GET registration-mode` → `200` `{ mode }`),
tests as Task 3, `docs/openapi/fortuna.json` (regenerated by `python3 scripts/openapi.py`), the native core if its
generated table needs the new operations answered as offline-unavailable (`ci/native-build.sh` must pass),
`CHANGELOG.md`.

- [ ] **Step 1:** Failing tests: both routes anonymous and rate-limited; Fortuna's configured scope is sent even when
  the caller adds `scopeId` to the body or query; empty or over-64-character code → `400` without calling Heimdall;
  Heimdall `429` → `429` with `Retry-After`; unreachable → `503`.
- [ ] **Step 2:** Run: FAIL. Implement. Run: PASS.
- [ ] **Step 3:** `python3 scripts/openapi.py` then `--check`; `ci/native-build.sh`.
- [ ] **Step 4:** README tracker row → ✅; CHANGELOG entry extended.
- [ ] **Step 5:** Commit `feat(uc-82): check invitation codes and modes`.
