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
| `manifest.json` | `schemaVersion` (1), `archiveType` (`fortuna-personal-data`), `generatedAt`, `expiresAt`, `parts` (`[{name, path, schema, count}]`), `attachments` (every attachment path), `missingAttachments` (public ids of attachments whose file was gone when the archive was built; the API writes it, the core writes `[]`) |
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
  stores JSON numbers and writes them as strings. Never a float.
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
  `publicId` and so its own archive path. `sizeInBytes` is the file's length.
- **Imported records** are the only records with no `publicId`: `id` is an integer key, unique
  in the archive, that `transactions.importedRecordId` names.

## Terms used in the tables

- **Core field** is the field of the record in the core's store (the resource named above each
  table; its output schema is `docs/openapi/fortuna.json`, its stored shape is built in
  `native/fortuna-core/src`). A restore writes that field from the archive field.
- ***kept aside*** is an archive field the core does not serve. A restore ignores it (the API
  restorer reads it only when a rule below says so), and the core, which writes every field of
  every part, writes it from what it holds (`null`, or the value computed from other fields, as
  the note says).
- ***derived, not archived*** is a field of the core's output that the archive does not carry;
  the core recomputes it after a restore.
- A field's `userId` is the owner: a restore attaches every record to the restoring user and
  ignores the archive's value.
- Every field of a restored part is in exactly one row of its table; the `createdAt`,
  `updatedAt`, `isDeleted`, `deletionCascadeId`, `userId` and `normalizedName` rows of a part
  repeat the rules of the `Common fields` section below.

### Common fields

| Archive field | Core field | Notes |
|---|---|---|
| `publicId` | `id` | identity kept |
| `createdAt`, `updatedAt` | same | written as given |
| `isDeleted` | `isDeleted` | written as given |
| `deletionCascadeId` | *kept aside* | the core has no cascade identifier and writes `null`; a restorer that finds `isDeleted: true` with a `null` cascade identifier gives the record one of its own (the API's `SoftDelete` needs it) |
| `userId` | *kept aside* | the owner, implicit |
| `normalizedName`, `normalizedInstrument` | *kept aside* | the case- and accent-folded name; the core computes it (`normalize_name`) |

## Mapping per part

### `profile`

Core resource: profile (the signed-in user; not a record resource).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | *kept aside* | profile is restored for display name and currency only |
| `deletionCascadeId` | uuid, nullable | *kept aside* | profile is restored for display name and currency only |
| `displayCurrencyCode` | string | `displayCurrencyCode` | restored; stored by the core as the profile display currency (output field `displayCurrency`) |
| `displayName` | string | `displayName` | restored |
| `email` | string, nullable | *kept aside* | the sign-in identity belongs to Heimdall, not to the data |
| `externalSubject` | string, nullable | *kept aside* | the sign-in identity belongs to Heimdall, not to the data |
| `isDeleted` | boolean | *kept aside* | profile is restored for display name and currency only |
| `publicId` | uuid | *kept aside* | the account keeps its own identity; restore never replaces the profile id |
| `updatedAt` | date-time | *kept aside* | profile is restored for display name and currency only |

Core fields not in the archive (*derived, not archived*):

- `displayCurrencyRequiresConfirmation` (always false in the core)

### `financial-accounts`

Core resource: `accounts`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `accountType` | enum name | `accountType` | enum, see Encodings |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `currencyCode` | string | `currencyCode` | reference data, resolved by code; an unknown code refuses the restore |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `institution` | string, nullable | `institution` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the core derives the normalised name when it compares names; restore ignores it; the core writes `normalize_name(name)` |
| `openingBalance` | decimal string | `openingBalance` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |
| `goalIds` | array | *kept aside* | inverse side of `goals.accountsIds`; carried by the goals part |

### `credit-cards`

Core resource: `credit-cards`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `closingDay` | integer | `closingDay` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditLimit` | decimal string | `creditLimit` |  |
| `currencyCode` | string | `currencyCode` | reference data |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `dueDay` | integer | `dueDay` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `issuer` | string | `issuer` |  |
| `lastFourDigits` | string, nullable | `lastFourDigits` |  |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the core derives the normalised name when it compares names; restore ignores it; the core writes `normalize_name(name)` |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |

Core fields not in the archive (*derived, not archived*):

- `availableAmount`, `usedAmount`, `overageAmount` (computed from the card's charges)

### `credit-card-statements`

Core resource: statements (child of credit-cards).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amountDue` | decimal string | *kept aside* | the core computes it (`previousBalance - paymentsReceived + purchaseTotal + foreignTaxTotal + otherEntries`); the core writes its computed value |
| `closingDate` | date | `closingDate` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditCardId` | uuid | `creditCardId` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `dueDate` | date | `dueDate` |  |
| `foreignTaxTotal` | decimal string | `foreignTaxTotal` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `otherEntries` | decimal string | `otherEntries` |  |
| `paymentsReceived` | decimal string | `paymentsReceived` |  |
| `periodEnd` | date | `periodEnd` |  |
| `periodStart` | date | `periodStart` |  |
| `previousBalance` | decimal string | `previousBalance` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `purchaseTotal` | decimal string | *kept aside* | the core computes it from the statement's charges (`transactions.statementId`); the core writes its computed value |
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
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `institution` | string, nullable | `institution` |  |
| `instrument` | string | `instrument` |  |
| `investmentType` | enum name | `investmentType` | enum, see Encodings |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `normalizedInstrument` | string | *kept aside* | derived by the core; the core writes `normalize_name(instrument)` |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |
| `goalIds` | array | *kept aside* | inverse side of `goals.investmentsIds`; carried by the goals part |

Core fields not in the archive (*derived, not archived*):

- `position`, `latestValuationValue`, `latestValuationDate`, `isIndependentlyValued`, `displayCurrencyCode`, `displayPosition`, `appliedRate`, `rateDate`, `rateSource`, `unconvertedReason` (computed from movements and valuations)

### `investment-movements`

Core resource: investment-movements (child of investments).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amount` | decimal string | `amount` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `investmentId` | uuid | `investmentId` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `movementType` | enum name | `movementType` | enum, see Encodings |
| `occurredOn` | date | `occurredOn` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |

Core fields not in the archive (*derived, not archived*):

- `financialAccountId` (accepted when a movement is recorded; not archived, see open question 4)

### `investment-valuations`

Core resource: investment-valuations (child of investments).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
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
| `counterpartyId` | uuid, nullable | `counterpartyId` | the core also stores the counterparty name it was created with (`counterparty`); restore sets `counterpartyId` only |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditCardId` | uuid, nullable | `creditCardId` |  |
| `currencyCode` | string | `currencyCode` | the currency of the account or card; reference data |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `description` | string, nullable | `description` |  |
| `direction` | enum name | `direction` | enum, see Encodings |
| `financialAccountId` | uuid, nullable | `financialAccountId` | exactly one of account or card is set |
| `importedRecordId` | integer, nullable | `importedRecordId` | the integer `id` of an `imported-records` record (the core's `number`) |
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
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |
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
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `inboundInvestmentMovementId` | uuid, nullable | *kept aside* | the core records transfers between accounts only (open question 3) |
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
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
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
| `counterpartyId` | uuid, nullable | `counterpartyId` | the core also stores the counterparty name it was created with (`counterparty`) |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `creditCardId` | uuid, nullable | `creditCardId` |  |
| `currencyCode` | string | `currencyCode` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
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
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |

Core fields not in the archive (*derived, not archived*):

- `counterpartyName`, `nextOccurrences` (computed from the rule)

### `categories`

Core resource: `categories`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the core derives the normalised name when it compares names; restore ignores it; the core writes `normalize_name(name)` |
| `parentId` | uuid, nullable | `parentId` | a parent may be soft-deleted |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |
| `budgetIds` | array | *kept aside* | inverse side of `budgets.categoriesIds`; carried by the budgets part |

Core fields not in the archive (*derived, not archived*):

- `children`, `usageCount` (computed)

### `tags`

Core resource: `tags`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the core derives the normalised name when it compares names; restore ignores it; the core writes `normalize_name(name)` |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |
| `financialTransactionIds` | array | *kept aside* | inverse side of `transactions.tagsIds`; carried by the transactions part; the core writes it from `tagIds` |

### `counterparties`

Core resource: `counterparties`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `normalizedName` | string | *kept aside* | the core derives the normalised name when it compares names; restore ignores it; the core writes `normalize_name(name)` |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |

### `budgets`

Core resource: `budgets`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `amount` | decimal string | `amount` |  |
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `currencyCode` | string | `currencyCode` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `includeDescendants` | boolean | `includeDescendants` |  |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `periodStart` | date | `periodStart` |  |
| `periodType` | enum name | `periodType` | enum, see Encodings |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |
| `categoriesIds` | array | `categoryIds` | the archive names the skip navigation `categories`; the core field is `categoryIds` |

Core fields not in the archive (*derived, not archived*):

- `categories` (id and name objects), `currentPeriod` (consumption, computed)

### `goals`

Core resource: `goals`.

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `createdAt` | date-time | `createdAt` | written as given; restore does not stamp it |
| `currencyCode` | string | `currencyCode` |  |
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `name` | string | `name` |  |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `targetAmount` | decimal string | `targetAmount` |  |
| `targetDate` | date | `targetDate` | not required to lie in the future on restore (the archive is the truth) |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |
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
| `deletionCascadeId` | uuid, nullable | *kept aside* | the core has no deletion cascade identifier; the core writes `null` |
| `fileName` | string | `fileName` | the file name as uploaded; two attachments may share it |
| `isDeleted` | boolean | `isDeleted` | written as given, so a soft-deleted record stays soft-deleted |
| `publicId` | uuid | `id` | identity kept: restore stores the archive id as the record id |
| `sizeInBytes` | integer | `sizeInBytes` | must equal the file's length; a mismatch refuses the restore |
| `storageKey` | string | *kept aside* | the API's object-store key; restore stores the file under a key of its own; the core writes a key of its own (`attachments/{publicId:N}`), which no reader uses |
| `transactionId` | uuid | `transactionId` |  |
| `updatedAt` | date-time | `updatedAt` | written as given; restore does not stamp it (soft-deleted records keep their `updatedAt`) |
| `archivePath` | string, nullable | file content | `attachments/{publicId:N}/{safeFileName}`; the entry holds the file; the core stores it as base64 `content` |

### `import-jobs`

Core resource: import jobs (the core keeps them as operation jobs, not as a record resource).

| Archive field | Type | Core field | Notes |
|---|---|---|---|
| `connectionId` | uuid, nullable | *kept aside* | connections are never restored; the core writes `null` |
| `createdAt` | date-time | `createdAt` | written as given |
| `duplicateCount` | integer | *kept aside* | as `importedCount` |
| `failureReason` | string, nullable | `failureReason` |  |
| `importedCount` | integer | *kept aside* | the core counts the job's imported records (`outcome`); the core writes the count |
| `periodEnd` | date, nullable | `request.periodEnd` |  |
| `periodStart` | date, nullable | `request.periodStart` |  |
| `publicId` | uuid | `id` | identity kept |
| `rejectedCount` | integer | *kept aside* | as `importedCount` |
| `sourceType` | enum name | `kind` | `Excel` is `/api/imports/excel`, `Pdf` is `/api/imports/pdf`; `Manual` and `Pluggy` have no core kind (open question 5) |
| `status` | enum name | `status` | enum, see Encodings; restored as given (open question 6) |
| `updatedAt` | date-time | `updatedAt` | written as given |
| `userId` | uuid | *kept aside* | implicit owner: restore ignores it and attaches every record to the restoring user; the core writes its own user id |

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
| `id` | integer | `number` | the integer key; `transactions.importedRecordId` and the core's `number` are the same value; the core also gives the record a uuid `id` of its own, not archived |

Core fields not in the archive (*derived, not archived*):

- `hasLiveTransaction`, `transactionId` (from the transaction whose `importedRecordId` is this `number`)

## Rules a restore applies

1. **Refusals** (each a job failure whose reason names the part or file): not a ZIP; no or
   unreadable `manifest.json`; another `archiveType`; a `schemaVersion` other than 1 (manifest or
   part); a restored part or attachment file the manifest lists that is missing; a record its
   entity's rules refuse (shape, required fields, enum names, decimal strings, `sizeInBytes`
   that disagrees with the file); a reference to a record the archive does not contain; an
   unknown currency code.
2. **References** point to records of the archive only: `categoryId` to `categories`,
   `financialAccountId` to `financial-accounts`, and so on. A reference to a never-restored part
   (`import-jobs.connectionId`) is written as `null`.
3. **Order of writing** (dependencies first): categories, tags, counterparties, financial
   accounts, credit cards, statements, investments, movements, valuations, recurring
   transactions, installment plans, import jobs, imported records, transactions, transfers,
   attachments, budgets, goals; then the references that point forward (`statements.settlementTransactionId`,
   `transactions.statementId`) are set when both ends exist.
4. **Transfers.** The two transactions a `transfers` record names are its legs. The core marks
   them (`isTransfer: true`, `transferId`); the API needs no mark. The legs are archived as
   ordinary transactions in `transactions`.
5. **Counterparty names.** A transaction or rule stores `counterpartyId` only; the core's own
   `counterparty` name is set from the counterparty's `name`.
6. **Totals the core derives** (`purchaseTotal`, `amountDue` of a statement, the counts of an
   import job) are written by the core from its own records; the archive's values are *kept
   aside*. A core that restores an API archive therefore writes the same numbers back, or the
   archive was inconsistent.

## Comparing archives

`ArchiveComparer` (`tests/Infrastructure/ArturRios.Fortuna.Data.Tests/Exports`) is the test
support that decides whether two archives hold the same account. It compares part by part and
file by file and:

- ignores `manifest.generatedAt` and `expiresAt`, and the never-restored parts (their data,
  schemas and manifest rows);
- sorts records by `publicId` (imported records by `id`) and the `*Ids` lists, ignores property
  order, compares money fields as numbers and instants as instants;
- ignores `userId`, `deletionCascadeId` and `storageKey` everywhere, `connectionId` of import
  jobs, and, in `profile`, everything but `displayName` and `displayCurrencyCode` (they name the
  owner or are *kept aside*);
- compares attachment files byte for byte, by path.

## Open questions

These are mappings the sources do not settle; the owner of the task that meets them decides and
amends this document.

1. **Core `counterparty` name and `tags` objects.** The core stores `tagIds` and the counterparty
   name next to `counterpartyId`; this document restores `tagIds`/`counterpartyId` only and
   derives the name. If the core's search or reports need the stored name, the restore sets it.
2. **Imported record numbers.** The core numbers imported records itself (`number`, continuing
   across jobs), and `transactions.importedRecordId` is that number. This document restores the
   archive's `id` as `number`; if the core needs to keep issuing numbers above the largest
   restored one, the next number must start after it.
3. **Transfers to an investment.** The API archives transfers whose inbound side is an
   investment movement (`transfers.inboundInvestmentMovementId` with no
   `inboundTransactionId`); the core records transfers between accounts only. The fixture holds
   one such transfer. Until the core supports it, a core restore cannot represent it: it is
   *kept aside*, the movement and the outbound transaction are restored as ordinary records, and
   the pairing is lost. Decide in Task 6 whether the core refuses the archive or drops the
   pairing.
4. **Investment movements recorded from an account.** The core's movement command accepts a
   `financialAccountId`; the archive has no such field. Restored movements have none.
5. **Import job source types.** The core's import jobs are `Excel` or `Pdf` (their route is the
   `kind`). The archive also holds `Manual` and `Pluggy` jobs (a Pluggy job belongs to a
   connection, which is never restored). The fixture holds a Pluggy job. The core needs a kind
   for them, or refuses them; `connectionId` is `null` on restore.
6. **Unfinished import jobs.** A `Pending` or `Running` job in an archive is restored as given;
   the restorer may prefer to mark it `Failed` since nothing runs it. Not decided here.
7. **Statement composition.** `purchaseTotal` and `amountDue` are archived by the API from its
   statement rows; the core derives them from the charges assigned to the statement. For a
   statement whose rows were adjusted by an imported summary the two can differ; the core's
   figure wins on restore.
8. **Archive size.** The core stores a file as base64 `content` inside its record, so it refuses an
   archive over 512 MiB (`MAX_IMPORT_ARCHIVE_BYTES`) before reading it; the API's limit is
   `FORTUNA_ARCHIVE_IMPORT_MAX_BYTES` (2 GiB by default).
9. **Core archive path for attachments.** The core writes `attachments/{id}/{name}` with the id in
   dashed form; the format is `{publicId:N}` (no dashes). Task 4 aligns the core.
