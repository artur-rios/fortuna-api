# Personal-data archive format

This document is the contract of the personal-data archive: the one format the API writes
(`EfPersonalDataArchiveBuilder`), the native core writes (FR-EX-22) and both read back
(FR-EX-16 to FR-EX-22, UC-92, UC-78, BR-56). The API's archive is the format as it stands; the
committed fixture `native/fortuna-core/tests/fixtures/archives/api-v1.zip` is one such archive,
written by `ApiArchiveFixtureTests` (set `FORTUNA_WRITE_ARCHIVE_FIXTURES=1` to write it again).
The API restorer, the core's writer and the core's restorer implement the mappings below.

## Layout

| Entry | Content |
|---|---|
| `manifest.json` | `schemaVersion` (1), `archiveType` (`fortuna-personal-data`), `generatedAt`, `expiresAt`, `parts` (`[{name, path, schema, count}]`), `attachments` (every attachment path), `missingAttachments` (public ids of attachments whose file was gone when the archive was built; always written, `[]` when none), and, only from an instance with local copies on (`FORTUNA_SYNC_ENABLED`), `syncCursor` (string: the account's change-feed cursor) and `syncSequence` (integer: its account sequence), read before any record so a copy started from the archive misses no later change; a restore ignores both |
| `data/<part>.json` | `{"schemaVersion": 1, "records": [...]}` |
| `schemas/<part>.schema.json` | JSON Schema (2020-12) of the part's records |
| `attachments/{publicId:N}/{safeFileName}` | one attachment file; `publicId:N` is the id without dashes, `safeFileName` replaces path separators and invalid characters and never is `.` or `..` |

Every part of the API's archive is present, empty ones included (`count: 0`). On restore, a part
that is not restored may be present or absent; a restored part named in the manifest must exist
at its `path`, or the restore is refused naming it. Records carry no order; readers match
records by identifier, never by position.

## Parts

Restored (FR-EX-19): `profile` (display name and display currency only), `financial-accounts`,
`credit-cards`, `credit-card-statements`, `investments`, `investment-movements`,
`investment-valuations`, `transactions`, `transfers`, `installment-plans`,
`recurring-transactions`, `categories`, `tags`, `counterparties`, `budgets`, `goals`,
`attachments`, `import-jobs`, `imported-records`.

Never restored, but written (the core writes every part, empty when it holds none):
`local-account`, `connections`, `connection-resources`, `processing-consents`, `audit-entries`,
`export-history`. A restore ignores them; the secrets of the API (`accessTokenCipher`,
`secretHash`, `salt`, recovery codes) never appear in any archive.

## Encodings

- **Identifiers.** A record's `publicId` is a UUID (lower-case, dashes); the core calls it `id`
  and the restore keeps it. A reference to another record is that record's `publicId` in a field
  named `<x>Id`; the same name is the core's field. Skip navigations (many-to-many) are written
  as `<navigation>Ids`: the API names them after the navigation property (`tagsIds`,
  `categoriesIds`, `accountsIds`, `investmentsIds`, `goalIds`, `budgetIds`,
  `financialTransactionIds`), the core after the referenced record (`tagIds`, `categoryIds`,
  `accountIds`, `investmentIds`). Reference lists are written sorted ascending.
- **Currencies** are reference data, written as `currencyCode` (or `<x>CurrencyCode`, e.g.
  `originalCurrencyCode`) and resolved by code on restore. A code the target does not know
  refuses the restore. The API's `currencyId`/`displayCurrencyId` never appear.
- **Money and rates** are invariant decimal strings (`"42.1"`, `"5000.0"`, `"0.0001"`); the
  trailing zeros carry no meaning and a reader accepts any form of the same number. The core
  stores JSON numbers and writes them as strings. Never a float. The API stores amounts at 4
  decimal places and rates (`appliedRate`) at 8 (`numeric(19,4)`, `numeric(19,8)`), and its
  restore refuses finer values. Some core fields do not bound their scale, so a value finer
  than the API's scale is rounded half away from zero when the core writes it (amounts to 4
  places, rates to 8). A core→archive→core round trip therefore changes such a value.
- **Dates** are `yyyy-MM-dd`; **instants** are ISO 8601 with an offset (`+00:00` or `Z`) and
  compare as instants. The restore writes `createdAt` and `updatedAt` as given and does not
  stamp the records, so a round trip keeps them.
- **Enums** are written by name in the archive and stored as integers by the core. The integer
  is the C# value, which is also the OpenAPI enum value:

| Enum (archive fields) | Values |
|---|---|
| `TransactionDirection` (`direction`) | `Expense` 1, `Earning` 2 |
| `TransactionSourceType` (`sourceType`) | `Manual` 1, `Pluggy` 2, `Excel` 3, `Pdf` 4 |
| `FinancialAccountType` (`accountType`) | `Checking` 1, `Savings` 2, `Cash` 3, `Other` 4 |
| `InvestmentType` (`investmentType`) | `FixedIncome` 1, `Equity` 2, `Fund` 3, `Other` 4 |
| `InvestmentMovementType` (`movementType`) | `Contribution` 1, `Withdrawal` 2, `Yield` 3, `Fee` 4 |
| `RecurrenceFrequency` (`frequency`) | `Weekly` 1, `Monthly` 2, `Quarterly` 3, `Yearly` 4 |
| `BudgetPeriodType` (`periodType`) | `Monthly` 1, `Quarterly` 2, `Yearly` 3 |
| `CreditCardStatementStatus` (`status` of a statement) | `Open` 1, `Closed` 2, `Settled` 3 |
| `ImportJobStatus` (`status` of an import job) | `Pending` 1, `Running` 2, `Completed` 3, `Failed` 4 |
| `ImportedRecordOutcome` (`outcome`) | `Imported` 1, `Duplicate` 2, `Rejected` 3 |

- **Soft deletion.** `isDeleted: true` records are archived like any other, with their
  `updatedAt`. A restore keeps them deleted: a soft-deleted transaction stays soft-deleted, and
  a live transaction may name a soft-deleted category, account or card; validation covers shape
  and references, not today's rules about live parents. A record of a child part (attachment,
  movement, valuation, installment) is as deleted as the archive says.
- **Attachments.** Two attachments of one transaction may share a `fileName`; each has its own
  `publicId` and so its own archive path. `sizeInBytes` is the file's length (an attachment listed in `missingAttachments` has no file).
- **Imported records** are the only records with no `publicId`: `id` is an integer key, unique
  within one archive and **not preserved**: a restore remaps it (the API restorer assigns new
  keys; the core stores it as `number` and numbers later records above the largest one restored),
  and rewrites `transactions.importedRecordId` through the same map.
- **Deletion cascades.** `deletionCascadeId` groups the records one deletion soft-deleted
  together (a transfer and its legs). It is preserved exactly by both sides.
- **Fixture bytes** are not meant to be compared: ZIP entry times differ on every write. Compare
  archives with `ArchiveComparer`.

## Terms used in the tables

- **Core field** is the field of the record in the core's store (the resource named above each
  table; its output schema is `docs/openapi/fortuna.json`, its stored shape is built in
  `native/fortuna-core/src`). A restore writes that field from the archive field.
- ***kept aside*** is an archive field the core has no field of its own for, or computes. The
  core stores the archive's value in `archive_extra_json` (a column of the record, or of the
  import job's `native_operation_job` row) and writes it back verbatim; it computes the field
  only for records it created itself. The API restorer reads such a field only where a note
  says so.
- ***derived*** is an archive field the core computes from other records each time it writes
  the archive, restored records included, as the API refreshes it. A restore checks it and does
  not store it.
- ***owner, not restored*** is a field that names the owner or the account (`userId`, and the
  profile's `publicId`, `email`, `externalSubject`, `createdAt`, `updatedAt`, `isDeleted`,
  `deletionCascadeId`). A restore ignores the archive's value, and the core writes its own,
  never the archive's: it never stores the API user's id, email or Heimdall subject.
- ***schema only*** is a field the schema declares and the builder never writes (the inverse
  side of a many-to-many relation: `financial-accounts.goalIds`, `investments.goalIds`,
  `categories.budgetIds`, `tags.financialTransactionIds`). Readers ignore it, writers omit it.
- ***derived, not archived*** is a field of the core's output that the archive does not carry;
  the core recomputes it after a restore.
- Every field of a restored part is in exactly one row of its table; the `createdAt`,
  `updatedAt`, `isDeleted`, `deletionCascadeId`, `userId` and `normalizedName` rows of a part
  apply the rules of the `Common fields` section below. The profile is the exception: its rows carry their own rules.

### Common fields

| Archive field | Core field | Notes |
|---|---|---|
| `publicId` | `id` | identity kept |
| `createdAt`, `updatedAt` | same | written as given |
| `isDeleted` | `isDeleted` | written as given |
| `deletionCascadeId` | *kept aside* | preserved exactly by both sides: the API restorer writes it as given; the core keeps it in `archive_extra_json` and writes it back. Once the core restores the record or deletes it again, it drops the kept value: the deletion is then its own. A record the core soft-deleted itself gets a non-null id (its own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `userId` | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |
| `normalizedName`, `normalizedInstrument` | *kept aside* | the name upper-cased for uniqueness checks (API: `ToUpperInvariant`; core: trimmed, upper-cased); the core stores the archive's value, computing it only for records it created |

## Mapping per part

### `profile`

Core resource: profile (the signed-in user; not a record resource).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | *owner, not restored* | profile is restored for display name and currency only; the core writes its own value, never the archive's |
| `deletionCascadeId` | uuid, nullable | *owner, not restored* | profile is restored for display name and currency only; the core writes its own value, never the archive's |
| `displayCurrencyCode` | string | `displayCurrencyCode` | restored; stored by the core as the profile display currency (output field `displayCurrency`) |
| `displayName` | string | `displayName` | restored |
| `email` | string, nullable | *owner, not restored* | the sign-in identity belongs to Heimdall, not to the data; the core writes its own user's email (or `null`), never the archive's |
| `externalSubject` | string, nullable | *owner, not restored* | as `email`: the core writes its own subject, never the archive's |
| `isDeleted` | boolean | *owner, not restored* | profile is restored for display name and currency only; the core writes its own value, never the archive's |
| `publicId` | uuid | *owner, not restored* | the account keeps its own identity; the core writes its own profile id, never the archive's |
| `updatedAt` | date-time | *owner, not restored* | profile is restored for display name and currency only; the core writes its own value, never the archive's |

Core fields not in the archive (*derived, not archived*):

- `displayCurrencyRequiresConfirmation` (always false in the core)

### `financial-accounts`

Core resource: `accounts`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `accountType` | enum name | `accountType` | enum, see Encodings |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `currencyCode` | string | `currencyCode` | reference data, resolved by code; an unknown code refuses the restore |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `institution` | string, nullable | `institution` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the name upper-cased for uniqueness checks (API: `ToUpperInvariant`; core: trimmed, upper-cased); the API restorer recomputes it from `name`; the core stores the archive's value and writes it back, computing it only for records it created |
| `openingBalance` | decimal string | `openingBalance` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |
| `goalIds` | array | *schema only* | declared in the schema, never written; readers ignore, writers omit (the relation is `goals.accountsIds`) |

### `credit-cards`

Core resource: `credit-cards`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `closingDay` | integer | `closingDay` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditLimit` | decimal string | `creditLimit` |  |
| `currencyCode` | string | `currencyCode` | reference data |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `dueDay` | integer | `dueDay` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `issuer` | string | `issuer` |  |
| `lastFourDigits` | string, nullable | `lastFourDigits` |  |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the name upper-cased for uniqueness checks (API: `ToUpperInvariant`; core: trimmed, upper-cased); the API restorer recomputes it from `name`; the core stores the archive's value and writes it back, computing it only for records it created |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |

Core fields not in the archive (*derived, not archived*):

- `availableAmount`, `usedAmount`, `overageAmount` (computed from the card's charges)

### `credit-card-statements`

Core resource: statements (child of credit-cards).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amountDue` | decimal string | *derived* | `previousBalance - paymentsReceived + purchaseTotal + foreignTaxTotal + otherEntries`, computed by the core for every statement, restored ones included, plus the offset a restore kept (rule 6) |
| `closingDate` | date | `closingDate` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditCardId` | uuid | `creditCardId` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `dueDate` | date | `dueDate` |  |
| `foreignTaxTotal` | decimal string | `foreignTaxTotal` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `otherEntries` | decimal string | `otherEntries` |  |
| `paymentsReceived` | decimal string | `paymentsReceived` |  |
| `periodEnd` | date | `periodEnd` |  |
| `periodStart` | date | `periodStart` |  |
| `previousBalance` | decimal string | `previousBalance` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `purchaseTotal` | decimal string | *derived* | the live charges with this `statementId`, expenses less earnings, computed by the core for every statement, restored ones included, as the API refreshes it, plus the offset a restore kept (rule 6) |
| `settlementTransactionId` | uuid, nullable | `settlementTransactionId` |  |
| `status` | enum name | `status` | enum, see Encodings |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |

Core fields not in the archive (*derived, not archived*):

- `currencyCode` (the card's), `transactions` (the charges, from `transactions.statementId`)

### `investments`

Core resource: `investments`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `currencyCode` | string | `currencyCode` | reference data |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `institution` | string, nullable | `institution` |  |
| `instrument` | string | `instrument` |  |
| `investmentType` | enum name | `investmentType` | enum, see Encodings |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `normalizedInstrument` | string | *kept aside* | as `normalizedName`, for `instrument` |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |
| `goalIds` | array | *schema only* | declared in the schema, never written; readers ignore, writers omit (the relation is `goals.investmentsIds`) |

Core fields not in the archive (*derived, not archived*):

- `position`, `latestValuationValue`, `latestValuationDate`, `isIndependentlyValued`, `displayCurrencyCode`, `displayPosition`, `appliedRate`, `rateDate`, `rateSource`, `unconvertedReason` (computed from movements and valuations)

### `investment-movements`

Core resource: investment-movements (child of investments).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amount` | decimal string | `amount` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `investmentId` | uuid | `investmentId` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `movementType` | enum name | `movementType` | enum, see Encodings |
| `occurredOn` | date | `occurredOn` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |

Core fields not in the archive (*derived, not archived*):

- `financialAccountId` (accepted when a movement is recorded; not archived: restored movements have none)

### `investment-valuations`

Core resource: investment-valuations (child of investments).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `investmentId` | uuid | `investmentId` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `value` | decimal string | `value` |  |
| `valuedOn` | date | `valuedOn` |  |

Core fields not in the archive (*derived, not archived*):

- `currencyCode` (the investment's)

### `transactions`

Core resource: `transactions`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amount` | decimal string | `amount` |  |
| `appliedRate` | decimal string, nullable | `appliedRate` |  |
| `categoryId` | uuid | `categoryId` | may name a soft-deleted category: the archive is the truth |
| `counterpartyId` | uuid, nullable | `counterpartyId` | restore writes `counterpartyId` only; the counterparty name is derived from it (not archived) |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditCardId` | uuid, nullable | `creditCardId` |  |
| `currencyCode` | string | `currencyCode` | the currency of the account or card; reference data |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `description` | string, nullable | `description` |  |
| `direction` | enum name | `direction` | enum, see Encodings |
| `financialAccountId` | uuid, nullable | `financialAccountId` | exactly one of account or card is set |
| `importedRecordId` | integer, nullable | `importedRecordId` | the archive-local `id` of an `imported-records` record; remapped on restore with it |
| `installmentNumber` | integer, nullable | `installmentNumber` |  |
| `installmentPlanId` | uuid, nullable | `installmentPlanId` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `isLateArriving` | boolean | `isLateArriving` |  |
| `isManuallyCorrected` | boolean | `isManuallyCorrected` |  |
| `isPossibleDuplicate` | boolean | `isPossibleDuplicate` |  |
| `isReconciled` | boolean | `isReconciled` |  |
| `occurredOn` | date | `occurredOn` |  |
| `originalAmount` | decimal string, nullable | `originalAmount` | foreign-currency details |
| `originalCurrencyCode` | string, nullable | `originalCurrencyCode` | reference data |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `rateDate` | date, nullable | `rateDate` |  |
| `recurringTransactionId` | uuid, nullable | `recurringTransactionId` |  |
| `sourceType` | enum name | `sourceType` | enum, see Encodings |
| `statementId` | uuid, nullable | `statementId` |  |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |
| `tagsIds` | array | `tagIds` | the archive names the skip navigation `tags`; the core field is `tagIds` |

Core fields not in the archive (*derived, not archived*):

- `categoryName`, `counterpartyName`, `creditCardName`, `financialAccountName` (names resolved from ids)
- `importJobId`, `importedAmount`, `importedOccurredOn` (resolved from the imported record named by `importedRecordId`)
- `isTransfer`, `transferId` (a transfer leg; restore sets them on the two legs a `transfers` record names)
- `tags` (objects built from `tagIds`)

### `transfers`

Core resource: `transfers`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `appliedRate` | decimal string, nullable | `appliedRate` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `inboundInvestmentMovementId` | uuid, nullable | *kept aside* | an account-to-investment transfer is restored (outbound transaction, movement and the transfer record); the core stores the field verbatim and writes it back |
| `inboundTransactionId` | uuid, nullable | `inboundTransactionId` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `outboundTransactionId` | uuid | `outboundTransactionId` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `rateDate` | date, nullable | `rateDate` |  |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |

Core fields not in the archive (*derived, not archived*):

- `originFinancialAccountId`, `destinationFinancialAccountId`, `outboundAmount`, `outboundCurrencyCode`, `inboundAmount`, `inboundCurrencyCode`, `occurredOn`, `outboundIsDeleted`, `inboundIsDeleted`, `destinationStatementId`, `destinationCreditCardId`, `destinationInvestmentId` (copied from the two legs)

### `installment-plans`

Core resource: `installment-plans`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditCardId` | uuid | `creditCardId` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `installmentCount` | integer | `installmentCount` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `purchasedOn` | date | `purchasedOn` |  |
| `totalAmount` | decimal string | `totalAmount` |  |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |

Core fields not in the archive (*derived, not archived*):

- `currencyCode`, `originalCurrencyCode`, `originalTotalAmount`, `appliedRate`, `rateDate` (from the card and the installments)
- `installments` (the transactions with this `installmentPlanId`, ordered by `installmentNumber`)

### `recurring-transactions`

Core resource: `recurring-transactions`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amount` | decimal string | `amount` |  |
| `categoryId` | uuid | `categoryId` |  |
| `counterpartyId` | uuid, nullable | `counterpartyId` | the counterparty name is derived from it (not archived) |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditCardId` | uuid, nullable | `creditCardId` |  |
| `currencyCode` | string | `currencyCode` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `description` | string, nullable | `description` |  |
| `direction` | enum name | `direction` | enum, see Encodings |
| `endsOn` | date, nullable | `endsOn` |  |
| `financialAccountId` | uuid, nullable | `financialAccountId` |  |
| `frequency` | enum name | `frequency` | enum, see Encodings |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `lastMaterializedOn` | date, nullable | `lastMaterializedOn` | the materialisation marker; the HTTP operations drop it from client bodies, so restore writes it through the store, not the create operation |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `startsOn` | date | `startsOn` |  |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |

Core fields not in the archive (*derived, not archived*):

- `counterpartyName` (derived from `counterpartyId`), `nextOccurrences` (computed from the rule)

### `categories`

Core resource: `categories`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the name upper-cased for uniqueness checks (API: `ToUpperInvariant`; core: trimmed, upper-cased); the API restorer recomputes it from `name`; the core stores the archive's value and writes it back, computing it only for records it created |
| `parentId` | uuid, nullable | `parentId` | a parent may be soft-deleted |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |
| `budgetIds` | array | *schema only* | declared in the schema, never written; readers ignore, writers omit (the relation is `budgets.categoriesIds`) |

Core fields not in the archive (*derived, not archived*):

- `children`, `usageCount` (computed)

### `tags`

Core resource: `tags`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the name upper-cased for uniqueness checks (API: `ToUpperInvariant`; core: trimmed, upper-cased); the API restorer recomputes it from `name`; the core stores the archive's value and writes it back, computing it only for records it created |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |
| `financialTransactionIds` | array | *schema only* | declared in the schema, never written; readers ignore, writers omit (the relation is `transactions.tagsIds`) |

### `counterparties`

Core resource: `counterparties`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the name upper-cased for uniqueness checks (API: `ToUpperInvariant`; core: trimmed, upper-cased); the API restorer recomputes it from `name`; the core stores the archive's value and writes it back, computing it only for records it created |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |

### `budgets`

Core resource: `budgets`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amount` | decimal string | `amount` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `currencyCode` | string | `currencyCode` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `includeDescendants` | boolean | `includeDescendants` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `periodStart` | date | `periodStart` |  |
| `periodType` | enum name | `periodType` | enum, see Encodings |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |
| `categoriesIds` | array | `categoryIds` | the archive names the skip navigation `categories`; the core field is `categoryIds` |

Core fields not in the archive (*derived, not archived*):

- `categories` (id and name objects), `currentPeriod` (consumption, computed)

### `goals`

Core resource: `goals`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `currencyCode` | string | `currencyCode` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `targetAmount` | decimal string | `targetAmount` |  |
| `targetDate` | date | `targetDate` | not required to lie in the future on restore (the archive is the truth) |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |
| `accountsIds` | array | `accountIds` | the skip navigation `accounts` |
| `investmentsIds` | array | `investmentIds` | the skip navigation `investments` |

Core fields not in the archive (*derived, not archived*):

- `accounts`, `investments` (id and name objects), `currentProgress` (computed)

### `attachments`

Core resource: attachments (child of transactions).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `contentType` | string | `contentType` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | preserved exactly: the API restorer writes it as given; the core stores the value in `archive_extra_json` and writes it back; for a record the core soft-deleted itself it writes a non-null id (the record's own id, a cascade of one), so `isDeleted: true` never carries `null` |
| `fileName` | string | `fileName` | the file name as uploaded; two attachments may share it |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `sizeInBytes` | integer | `sizeInBytes` | must equal the file's length, a mismatch refuses the restore; except for an attachment listed in `missingAttachments` (its `archivePath` is `null`), which has no file to check |
| `storageKey` | string | *kept aside* | the API's object-store key: the API restorer stores the file under a key of its own; the core stores the value and writes it back, or `attachments/{publicId:N}` for attachments it created; no reader uses it |
| `transactionId` | uuid | `transactionId` |  |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `archivePath` | string, nullable | file content | `attachments/{publicId:N}/{safeFileName}`, or `null` when the file was missing (the id is in the manifest's `missingAttachments`); a missing-listed attachment restores without a file; the core stores a file as base64 `content` |

### `import-jobs`

Core resource: import jobs (the core keeps them as operation jobs, not as a record resource).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `connectionId` | uuid, nullable | *kept aside* | connections are never restored: the API restorer writes `null`; the core stores the archive's value and writes it back |
| `createdAt` | date-time | `createdAt` | written as given |
| `duplicateCount` | integer | *kept aside* | as `importedCount` |
| `failureReason` | string, nullable | `failureReason` |  |
| `importedCount` | integer | *kept aside* | the core stores the archive's count and writes it back; it counts the job's records only for jobs it created |
| `periodEnd` | date, nullable | `request.periodEnd` |  |
| `periodStart` | date, nullable | `request.periodStart` |  |
| `publicId` | uuid | `id` | identity kept |
| `rejectedCount` | integer | *kept aside* | as `importedCount` |
| `sourceType` | enum name | `kind` and *kept aside* | `Excel` is `/api/imports/excel`, `Pdf` is `/api/imports/pdf`; `Manual` and `Pluggy` jobs are restored as records whose `sourceType` is kept aside (stored verbatim, written back); a restored job is never re-run |
| `status` | enum name | `status` | enum, see Encodings; restored as given, a `Pending` or `Running` job included; it is never re-run |
| `updatedAt` | date-time | `updatedAt` | written as given |
| `userId` | uuid | *owner, not restored* | the owner: restore ignores the archive's value and attaches every record to the restoring user; the core writes its own user id, never the archive's |

Core fields not in the archive (*derived, not archived*):

- `progress` (derived from `status`: 100 once finished, else 0), `processedCount` (sum of the three counts), `request` (other request fields)

### `imported-records`

Core resource: `imported-records`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amount` | decimal string, nullable | `amount` |  |
| `externalId` | string, nullable | `externalId` |  |
| `importJobId` | uuid | `importJobId` |  |
| `occurredOn` | date, nullable | `occurredOn` |  |
| `outcome` | enum name | `outcome` | enum, see Encodings |
| `rawPayload` | any JSON | `rawPayload` | a JSON value in the archive (secret-looking members redacted to `[redacted]` by the API); the core stores it as JSON text |
| `rejectionReason` | string, nullable | `rejectionReason` |  |
| `id` | integer | `number` | archive-local: unique within one archive, not preserved. The API restorer remaps it (and `transactions.importedRecordId` with it); the core stores it as `number` and numbers later records above the largest one restored. The core also gives the record a uuid `id` of its own, not archived |

Core fields not in the archive (*derived, not archived*):

- `hasLiveTransaction`, `transactionId` (from the transaction whose `importedRecordId` is this `number`)

## Rules a restore applies

1. **Refusals** (each a job failure whose reason names the part or file): not a ZIP; no or
   unreadable `manifest.json`; another `archiveType`; a `schemaVersion` other than 1 (manifest or
   part); a restored part or attachment file the manifest lists that is missing; a record its
   entity's rules refuse (shape, required fields, enum names, decimal strings, `sizeInBytes`
   that disagrees with the file, unless the attachment is listed in `missingAttachments`, which has no file to check); a reference to a record the archive does not contain; an
   unknown currency code.
2. **References** point to records of the archive only: `categoryId` to `categories`,
   `financialAccountId` to `financial-accounts`, and so on. A reference to a never-restored part
   (`import-jobs.connectionId`) is written as `null`.
3. **Order of writing** (the plan's `ArchiveRestoreOrder`, dependencies first): categories, tags,
   counterparties, financial-accounts, credit-cards, credit-card-statements, investments,
   investment-movements, investment-valuations, import-jobs, imported-records,
   installment-plans, recurring-transactions, transactions, transfers, budgets, goals,
   attachments. References that point forward (`credit-card-statements.settlementTransactionId`,
   `transactions.statementId`, `transactions.installmentPlanId`) are resolved once both ends
   exist.
4. **Transfers.** The two transactions a `transfers` record names are its legs (or the outbound
   transaction and the investment movement of an account-to-investment transfer, which both
   sides keep). The core marks the legs (`isTransfer: true`, `transferId`); the API needs no
   mark. The legs are archived as ordinary transactions in `transactions`.
5. **Counterparty names.** A transaction or rule is archived with `counterpartyId` only; the name
   is derived from the counterparty record, never archived and never restored.
6. **Totals and counts.** A statement's `purchaseTotal` and `amountDue` are *derived*: the core
   computes them from the statement's live charges every time it writes the archive, for
   restored statements too, so a restored open statement that gains charges in the core never
   carries frozen totals. Where an archive's totals differ from what its charges give (a PDF
   invoice's own figures, say), the restore keeps the difference aside as an offset
   (`purchaseTotalOffset`, `amountDueOffset`) and the core adds it to the totals it computes:
   every archive round-trips unchanged, and a charge added in the core still moves the totals
   by its amount. The counts of an import job are *kept aside*: the core stores and
   writes back the archive's values, and counts the job's records only for jobs it created. The
   API restorer writes the archive's values for both.
7. **Never re-run.** An import job in an archive (`Pending`, `Running`, `Pluggy`, `Manual`
   included) is restored as a record and never executed again.
8. **Missing attachments.** An attachment listed in `missingAttachments` restores without a
   file; its `archivePath` is `null`.
9. **Size.** The core refuses an archive over its limit before reading it, answering 413, since
   the archive is held whole in memory and each file is stored as base64 `content` inside its
   record. A desktop host takes up to 512 MiB (`MAX_IMPORT_ARCHIVE_BYTES`); the web core and
   Android take up to 128 MiB (`MAX_WEB_IMPORT_ARCHIVE_BYTES`), because wasm32's memory is 4 GiB
   at most, never shrinks, and holds the request and the decoded archive at once, and a phone's
   low-memory killer stops an app long before that: a larger archive is imported on a desktop
   build. What an archive inflates to is limited too, on the bytes actually inflated: a desktop
   host reads up to 512 MiB of data parts and 1 GiB in all, the web core and Android up to
   128 MiB of data parts and 256 MiB in all (`ReadLimits::for_target`), since the parts are held
   parsed while the restore is planned. The API's limits are `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES`
   (the upload, 2 GiB by default) and `FORTUNA_ARCHIVE_IMPORT_MAX_DATA_BYTES` (the manifest and
   data parts inflated, 128 MiB by default); it reads at most 4 GiB in all. Within those, both
   sides refuse, before parsing it, a manifest over 16 MiB ("manifest.json is larger than
   16777216 bytes."): one listing 100 000 attachments, the most entries an archive holds, with
   40-character file names is about 9 MiB written indented, 93 bytes a path. They refuse a
   record, or another field of a part document, over 1 MiB too, once its bytes are read and
   before it is parsed ("{part}: {path} holds a record or field larger than 1048576 bytes."):
   a record listing millions of ids deflates to a few kilobytes. The API's
   `ArchiveReadLimits.DefaultMaximumManifestBytes` and `DefaultMaximumRecordBytes`, the core's
   `MAX_MANIFEST_BYTES` and `MAX_RECORD_BYTES`, the same on every target.
10. **Records.** A few kilobytes of deflated `{}` count millions of records, so bytes alone do
    not bound what a restore holds. The counts the manifest gives the restored parts are summed
    before any part is parsed, and an archive counting more than 500 000 records is refused
    ("The archive's parts count more than 500000 records."): the API's
    `FORTUNA_ARCHIVE_IMPORT_MAX_RECORDS` (500 000 by default) and the core's
    `MAX_IMPORT_RECORDS`, on every target. Each part is then parsed as a stream, a record at a
    time, and refused as soon as it holds one record more than its count ("{part}: the manifest
    counts {n} records, but {path} holds more."); what follows is never parsed. A part holding
    fewer records than its count is refused once it is read whole.
11. **References the core writes.** The core never writes an archive whose references name a
    record it no longer holds. A delete for good (`/hard`) follows the API's plan: the record goes
    with the soft-deleted records only it holds up (a transaction with its attachments, the other
    leg of its transfer and the rest of its installment plan; a category with its soft-deleted
    subcategories, transactions and recurring transactions; an account, card or investment with
    its soft-deleted transactions, statements, plans, movements and valuations), and a live
    referrer or a reference the API restricts (a budget, a goal, a recurring transaction naming
    an account or card) refuses it with 409 in the API's wording. A reference made dangling
    another way (the database edited by hand) is settled when the archive is written: a nullable
    one is written as `null`, a dangling id is dropped from a list, and a required one fails the
    export, naming the part, record and field.

## Comparing archives

`ArchiveComparer` (`tests/Infrastructure/ArturRios.Fortuna.Data.Tests/Exports`) is the test
support that decides whether two archives hold the same account. It compares part by part and
file by file and:

- ignores `manifest.generatedAt` and `expiresAt`, and the never-restored parts (their data,
  schemas and manifest rows); a missing `attachments` or `missingAttachments` is a difference;
- sorts records by `publicId` and the `*Ids` lists, ignores property order, compares money fields
  (those matching `^-?[0-9]+(?:\.[0-9]+)?$`) as numbers, since scale varies by provider, and
  instants as instants; nothing under `rawPayload` is normalised;
- renumbers imported records canonically (by `importJobId`, `externalId`, canonical
  `rawPayload`, then the remaining fields) on both sides and rewrites
  `transactions.importedRecordId` through the same map;
- compares `deletionCascadeId` strictly;
- ignores `userId` and `storageKey` everywhere, and in `profile` everything but `displayName` and
  `displayCurrencyCode` (they name the owner or the API's object store);
- accepts an import job's `connectionId` that is `null` in the actual archive whatever the
  expected one was (connections are never restored);
- compares attachment files byte for byte, by path.

## Decisions

The questions the first draft left open are settled:

1. Account-to-investment transfers are kept: restored with their movement, and the core keeps
   `inboundInvestmentMovementId` as a kept-aside field.
2. Imported-record ids are archive-local and remapped (see Encodings).
3. Pluggy and Manual import jobs, like `Pending` and `Running` ones, are restored in the core as
   records with `sourceType` kept aside and are never re-run.
4. Counterparty names and `tags` objects are derived; the restore writes `counterpartyId` and
   `tagIds` only.
5. Investment movements recorded from an account have no `financialAccountId` in the archive;
   restored movements have none.
6. Attachment files sit at `attachments/{publicId:N}/{safeFileName}` (the core aligns its dashed
   form to it), `missingAttachments` is always written, and a missing-listed attachment restores
   without a file.
