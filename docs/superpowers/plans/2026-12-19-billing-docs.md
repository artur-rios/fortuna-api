# Billing on the documentation site (Project 2, plan 4 of 4) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** fortuna-docs publishes the features, the plans and their prices, the terms, the refund policy and the privacy notice that must exist before payments are switched on, and documents billing for users, self-hosters and the owner.

**Architecture:** Hugo content pages on the existing Docsy site — three public pages at the top level (`/features/`, `/plans/`, `/legal/…`), the user guide and operations pages extended. The plans table is generated from one data file, `data/plans.yaml`, so the prices appear in one place. No code; each page is checked by the Hugo build and one link test.

**Tech Stack:** Hugo (extended, ≥ 0.158.0) with Docsy, Dart Sass from `node_modules`, `ci/build.sh`.

**Spec:** fortuna-api `docs/superpowers/specs/2026-12-18-fortuna-billing-and-sync-design.md` (Project 2, "Public pages" and "Owner set-up"), fortuna-api pull request #335 (FR-BL-24, BR-47…57, Operations §6.2) and fortuna-ui pull request #192 (FR-BL-01, UC-49…54).

**Depends on:** nothing to build, but the pages are published only when the owner has approved their wording (FR-BL-24). Branch `feature/billing-pages` in fortuna-docs from `develop`; the pull request stays a draft until the owner approves the texts.

## Global Constraints

- Addresses (the app links to them, plan 3 Task 5): `https://docs.artur-rios.tech/fortuna-docs/features/`, `…/plans/`, `…/legal/terms/`, `…/legal/refund-policy/`, `…/legal/privacy/`. They do not move once published.
- Plans and prices, exactly: **Sync** — $4 / R$ 19,90 a month, $40 / R$ 199,00 a year; 1 GB of attachments; no bank connections. **Sync + Open Finance** — $10 / R$ 49,90 a month, $100 / R$ 499,00 a year; 1 GB of attachments; 5 bank connections. No free trial. Everything else is free, on the device and on a self-hosted server.
- Seller and payments: the Owner (Artur Rios) sells the plans; payment by card only, on the checkout and customer area of **Moneta**, the owner's own billing system; **Stripe** processes card payments; card details never reach Fortuna. No merchant of record is named anywhere.
- Refunds (BR-53), as written: within 7 days of a payment, a full refund asked in Moneta's customer area, given at once, ending the subscription at once; any other refund at the seller's discretion; a cancelled subscription keeps its plan until the end of the period already paid.
- Ends and deletion (BR-48…51): changing to a smaller plan takes effect at the end of the period, then bank connections are removed; a payment more than the grace period overdue suspends bank synchronizations, never access to the data; a subscription that ends keeps the server copy for 30 days, with an email when it ends and 7 days before deletion; the data can be taken down to the device at any time before.
- Every legal page starts with the note, as Mosaic's do: "This page says only what Fortuna's requirements already fix. The owner's full text replaces it before the hosted service takes payments." and ends with "Last updated: {date}". The owner approves the wording before the pull request leaves draft.
- Style: the site's — sentence-case headings, second person for users, no marketing superlatives, British-neutral spelling as in the existing pages.

## Review Focus

1. **A price in one place differs from another** (the plans table, the features page, the user guide): all three read `data/plans.yaml`. Test in Task 1.
2. **A legal page linked from the app is moved or renamed later:** each address has an alias test in `ci/build.sh`. Test in Task 4.
3. **A self-hoster reads the plans page and thinks their server must pay:** the plans page and the installation page both say self-hosted instances have no plans. Checked in Task 1 and Task 3.
4. **A Portuguese-speaking reader** sees both currencies on every price, not only USD. Checked in Task 1.
5. **The refund page promises something Moneta does not do** (a refund after cancelling, a pro-rata refund): the page states only BR-53. Checked in Task 2 by comparing with BR-53's text.

---

### Task 1: Features and plans

**Files:**
- Create: `data/plans.yaml` (two plans: `id`, `name`, `monthly: {usd: 4.00, brl: "19,90"}`, `yearly`, `attachmentsGb: 1`, `connections`), `layouts/shortcodes/plans-table.html` (renders both currencies per price, caption "Prices in US dollars and Brazilian reais. The checkout charges one of them, as your billing country decides."), `content/en/features/_index.md` (what is free — every feature of the app, on the device, in the browser, on a self-hosted server — and what is paid — keeping the data on Fortuna's server and syncing devices; Open Finance bank connections; links to `/plans/`), `content/en/plans/_index.md` (the table, "There is no free trial.", "An account on Fortuna's server needs an invitation.", how subscribing works in the app, links to the three legal pages)
- Modify: `hugo.toml` (`[[menu.main]]` entries *Features* weight 5 and *Plans* weight 6), `content/en/_index.md` (a *Plans* button beside *Get started*)

- [ ] **Step 1: Write the check** in `ci/build.sh`, after the build: `grep -q 'R\$ 19,90' public/plans/index.html && grep -q '\$4' public/plans/index.html && grep -q 'R\$ 499,00' public/plans/index.html` — and the same three on `public/features/index.html` only if it shows prices (it links instead).
- [ ] **Step 2: Run** `ci/build.sh` — FAIL (no page).
- [ ] **Step 3: Write** the data file, shortcode and the two pages.
- [ ] **Step 4: Run** `ci/build.sh` — exit 0; `PATH=$PWD/node_modules/.bin:$PATH hugo server` and read both pages.
- [ ] **Step 5: Commit** `docs: publish the features and plans`.

### Task 2: Terms, refund policy and privacy notice

**Files:**
- Create: `content/en/legal/_index.md` (list), `content/en/legal/terms.md` (sections: The service; Who sells it; Payments; Changing the plan; Late payments; Cancelling; When a subscription ends; Grants; Availability; Your data; Self-hosted instances; Changes to these terms), `content/en/legal/refund-policy.md` (BR-53 as in Global Constraints; How to ask for a refund — in the app, Settings → Billing → *Payments and receipts*, then Moneta's customer area), `content/en/legal/privacy.md` (the hosted instance: who controls the data — the Owner; what is kept — the account through Heimdall, the email read from Heimdall for billing notices, financial data, attachments, Open Finance data through Pluggy; processors — Heimdall (the owner's identity system), Moneta and Stripe (payments), Pluggy (bank connections), Hermes (the owner's email service); retention — while the account exists, 30 days after a subscription ends, the personal-data archive on request; rights — export, erasure, consent withdrawal, as Privacy in the app does; local mode and self-hosted instances — nothing reaches the Owner)
- Modify: `content/en/docs/user-guide/data-rights.md` (a line linking the hosted instance's privacy notice)

- [ ] **Step 1: Write the check** in `ci/build.sh`: each of `public/legal/terms/index.html`, `refund-policy/index.html`, `privacy/index.html` contains "The owner's full text replaces it", "Moneta" and "Stripe"; none contains "merchant of record".
- [ ] **Step 2: Run** `ci/build.sh` — FAIL. **Step 3: Write** the pages. **Step 4: Run** — exit 0; compare the refund page line by line with BR-53 (Review Focus 5).
- [ ] **Step 5: Commit** `docs: publish the terms and policies`.

### Task 3: The user guide and self-hosting

**Files:**
- Create: `content/en/docs/user-guide/plans-and-billing.md` (weight after `local-mode.md`: the Plans screen; subscribing from local mode — the explanation, the sign-in, the waiting; moving data up; a second device joining; Settings → Billing; changing and cancelling; the notices and refusals with the fixed copy of fortuna-ui FR-BL-11…13; taking data down; subscribing again; grants)
- Modify: `content/en/docs/user-guide/local-mode.md` (a section *Moving to Fortuna's server* linking the new page), `content/en/docs/installation/_index.md` (a self-hosted instance has no payments, plans or limits; `FORTUNA_PAYMENTS_ENABLED` stays false; its Open Finance uses its own Pluggy credentials — BR-55), `content/en/docs/user-guide/exports.md` (the personal-data archive is now the same on the device and on a server, and the app imports it when data moves between them — link to *Plans and billing*; the API's `POST /api/me/data-import` for API users, modes `empty` and `replace` — FR-EX-16…22. The app has no import button of its own)

- [ ] **Step 1: Run** `ci/build.sh` after writing — exit 0, no broken `relref`.
- [ ] **Step 2: Commit** `docs: guide users through plans and billing`.

### Task 4: Operations — the owner's set-up

**Files:**
- Modify: `content/en/docs/operations/_index.md` — a section *Payments* with: the settings table (`FORTUNA_PAYMENTS_ENABLED`, `FORTUNA_MONETA_BASE_URL`, `…_API_KEY`, `…_WEBHOOK_SECRET`, `…_PRICE_IDS`, `…_SUCCESS_URL` = `https://fortuna.techcraftsmen.net/billing/subscribed`, `…_CANCEL_URL` = `…/billing/checkout-closed`, `…_RETURN_URL` = `…/billing/done`, `FORTUNA_SUBSCRIPTION_RETENTION_DAYS`, `FORTUNA_SUBSCRIPTION_WARNING_DAYS`, `FORTUNA_HERMES_BASE_URL`, `FORTUNA_HERMES_API_KEY`, `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES`), each with its default and range from fortuna-api Operations §6.2; and the set-up in order — 1. in Moneta, the four prices under the owner's one seller (`sync` and `sync-open-finance`, monthly and yearly, USD and BRL); 2. Fortuna's integration and its webhook `https://fortuna-api.techcraftsmen.net/api/billing/moneta/webhook`; 3. the Hermes client `fortuna` and its sender; 4. the ygg variables on the Application Server per environment (homologation first, Moneta in test mode); 5. grants to the users already on the hosted instance (BR-54) before `FORTUNA_PAYMENTS_ENABLED=true`; 6. the public pages approved and published; 7. production last, and only with Project 3.
- Modify: `ci/build.sh` — the address check of Review Focus 2: each of the five public addresses exists in `public/`.

- [ ] **Step 1: Write** the address check; **Run** `ci/build.sh` — exit 0.
- [ ] **Step 2: Write** the section; **Run** `ci/build.sh` — exit 0.
- [ ] **Step 3: Update** `CHANGELOG.md` (`[Unreleased]` → Added: features, plans, terms, refund policy and privacy notice; the billing user guide; payments in operations).
- [ ] **Step 4: Commit** `docs: document payments for the owner`; push; open the pull request as a draft, its body listing the texts the owner must approve.
