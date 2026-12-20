//! Hard deletes (`DELETE /api/{resource}/{id}/hard`) as the HTTP host's lifecycle stores plan
//! them (`EfCategoryStore`, `EfFinancialAccountStore`, `EfCreditCardStore`, `EfInvestmentStore`,
//! `EfTransactionStore` and `TransactionHardDeletion`): a record goes together with the
//! soft-deleted records that only it holds up (its transactions with their attachments, the other
//! leg of a transfer, the rest of an installment plan, an investment's movements...), and a live
//! record or a `Restrict` reference refuses the delete with the HTTP host's conflict. Whatever is
//! left never names a record that is gone (`docs/archive-format.md`, "References", rule 11).

use std::collections::{BTreeSet, HashSet, VecDeque};

use serde_json::Value;
use uuid::Uuid;

use super::persistence::{DeletionOutcome, RecordTransaction, Refusal, StoreError, record_id};

const ACCOUNTS: &str = "accounts";
const ATTACHMENTS: &str = "attachments";
const BUDGETS: &str = "budgets";
const CARDS: &str = "credit-cards";
const CATEGORIES: &str = "categories";
const GOALS: &str = "goals";
const INVESTMENTS: &str = "investments";
const MOVEMENTS: &str = "investment-movements";
const PLANS: &str = "installment-plans";
const RULES: &str = "recurring-transactions";
const STATEMENTS: &str = "statements";
const TRANSACTIONS: &str = "transactions";
const TRANSFERS: &str = "transfers";
const VALUATIONS: &str = "investment-valuations";

/// The records a hard delete erases, each once, in the order they were added.
#[derive(Default)]
pub(crate) struct Erasure<'a> {
    records: Vec<(&'a str, Uuid)>,
    seen: HashSet<(&'a str, Uuid)>,
}

impl<'a> Erasure<'a> {
    pub(crate) fn add(&mut self, resource: &'a str, id: Uuid) {
        if self.seen.insert((resource, id)) {
            self.records.push((resource, id));
        }
    }

    /// Adds `record` of `resource`, which must carry its id.
    fn add_record(&mut self, resource: &'a str, record: &Value) -> Result<(), StoreError> {
        self.add(resource, record_id(record).ok_or(StoreError)?);
        Ok(())
    }

    /// Adds the attachments of `transactions`, live or soft-deleted, which go with them
    /// (`IAttachmentLifecycleStore.RemoveForTransactionsAsync`).
    pub(crate) fn add_attachments_of(
        &mut self,
        records: &RecordTransaction<'_>,
        transactions: &HashSet<Uuid>,
    ) -> Result<(), StoreError> {
        for attachment in records.records(ATTACHMENTS, true)? {
            if uuid(&attachment["transactionId"]).is_some_and(|id| transactions.contains(&id)) {
                self.add_record(ATTACHMENTS, &attachment)?;
            }
        }
        Ok(())
    }

    /// Erases the records, unless a record left would still name one of them: then nothing
    /// changes and the delete is refused as the HTTP host's `Restrict` foreign keys refuse it.
    pub(crate) fn erase(
        self,
        records: &RecordTransaction<'_>,
    ) -> Result<DeletionOutcome, StoreError> {
        if records.names_any(&self.records)? {
            return Ok(DeletionOutcome::Referenced(Refusal::Dependents));
        }
        for (resource, id) in &self.records {
            records.remove(resource, *id)?;
        }
        Ok(DeletionOutcome::Changed)
    }
}

/// Hard-deletes record `id` of `resource` with what goes with it, or answers why not. A transfer
/// leg or an installment takes its own route first (`transfer::leg_lifecycle`,
/// `installment::member_lifecycle`).
pub(crate) fn hard_delete(
    records: &RecordTransaction<'_>,
    resource: &str,
    id: Uuid,
) -> Result<DeletionOutcome, StoreError> {
    let Some(record) = records.get(resource, id)? else {
        return Ok(DeletionOutcome::NotFound);
    };
    if !is_deleted(&record) {
        return Ok(DeletionOutcome::NotSoftDeleted);
    }
    let mut erasure = Erasure::default();
    let refusal = match resource {
        CATEGORIES => category(records, id, &mut erasure)?,
        ACCOUNTS => account(records, id, &mut erasure)?,
        CARDS => card(records, id, &mut erasure)?,
        INVESTMENTS => investment(records, id, &mut erasure)?,
        TRANSACTIONS => {
            erasure.add_attachments_of(records, &HashSet::from([id]))?;
            None
        }
        _ => None,
    };
    if let Some(refusal) = refusal {
        return Ok(refusal);
    }
    erasure.add(resource, id);
    erasure.erase(records)
}

/// As `EfCategoryStore.HardDeleteAsync`: the category, its subcategories, their recurring
/// transactions and the transactions of either go together; a live one of those transactions or
/// rules, a live subcategory, a budget or a live record the transactions are tied to refuses.
fn category<'a>(
    records: &RecordTransaction<'_>,
    id: Uuid,
    erasure: &mut Erasure<'a>,
) -> Result<Option<DeletionOutcome>, StoreError> {
    let categories = records.records(CATEGORIES, true)?;
    let mut subtree = Vec::new();
    let mut ids = HashSet::new();
    let mut pending = VecDeque::from([id]);
    while let Some(next) = pending.pop_front() {
        if !ids.insert(next) {
            continue;
        }
        for category in &categories {
            if record_id(category) == Some(next) {
                subtree.push(category);
            }
            if uuid(&category["parentId"]) == Some(next)
                && let Some(child) = record_id(category)
            {
                pending.push_back(child);
            }
        }
    }
    let rules: Vec<Value> = records
        .records(RULES, true)?
        .into_iter()
        .filter(|rule| uuid(&rule["categoryId"]).is_some_and(|id| ids.contains(&id)))
        .collect();
    let rule_ids: HashSet<Uuid> = rules.iter().filter_map(record_id).collect();
    let transactions: Vec<Value> = records
        .records(TRANSACTIONS, true)?
        .into_iter()
        .filter(|transaction| {
            uuid(&transaction["categoryId"]).is_some_and(|id| ids.contains(&id))
                || uuid(&transaction["recurringTransactionId"])
                    .is_some_and(|id| rule_ids.contains(&id))
        })
        .collect();
    if transactions
        .iter()
        .chain(&rules)
        .any(|record| !is_deleted(record))
    {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::LiveTransactions)));
    }
    if subtree.iter().any(|category| !is_deleted(category)) {
        return Ok(Some(DeletionOutcome::NotSoftDeleted));
    }
    if records
        .records(BUDGETS, true)?
        .iter()
        .any(|budget| names_any(&budget["categoryIds"], &ids))
    {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::Dependents)));
    }
    if expand(records, erasure, transactions, &HashSet::new())? {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::Dependents)));
    }
    for rule in &rules {
        erasure.add_record(RULES, rule)?;
    }
    for category in subtree {
        erasure.add_record(CATEGORIES, category)?;
    }
    Ok(None)
}

/// As `EfFinancialAccountStore.HardDeleteAsync`: the account's transactions go with it; a live
/// one, a goal or a recurring transaction naming the account, or a live record the transactions
/// are tied to refuses.
fn account<'a>(
    records: &RecordTransaction<'_>,
    id: Uuid,
    erasure: &mut Erasure<'a>,
) -> Result<Option<DeletionOutcome>, StoreError> {
    let transactions = of(records, TRANSACTIONS, "financialAccountId", id)?;
    if transactions
        .iter()
        .any(|transaction| !is_deleted(transaction))
    {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::LiveTransactions)));
    }
    let named_by_goal = records
        .records(GOALS, true)?
        .iter()
        .any(|goal| names_any(&goal["accountIds"], &HashSet::from([id])));
    if named_by_goal
        || !of(records, RULES, "financialAccountId", id)?.is_empty()
        || expand(records, erasure, transactions, &HashSet::new())?
    {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::Dependents)));
    }
    Ok(None)
}

/// As `EfCreditCardStore.HardDeleteAsync`: the card's transactions, statements and installment
/// plans go with it; a live transaction, statement or settlement transaction, a recurring
/// transaction naming the card, or a live record the transactions are tied to refuses.
fn card<'a>(
    records: &RecordTransaction<'_>,
    id: Uuid,
    erasure: &mut Erasure<'a>,
) -> Result<Option<DeletionOutcome>, StoreError> {
    let transactions = of(records, TRANSACTIONS, "creditCardId", id)?;
    let statements = of(records, STATEMENTS, "creditCardId", id)?;
    let mut live = transactions
        .iter()
        .chain(&statements)
        .any(|record| !is_deleted(record));
    for statement in &statements {
        if let Some(settlement) = uuid(&statement["settlementTransactionId"])
            && let Some(transaction) = records.get(TRANSACTIONS, settlement)?
        {
            live |= !is_deleted(&transaction);
        }
    }
    if live {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::LiveTransactions)));
    }
    let statement_ids: HashSet<Uuid> = statements.iter().filter_map(record_id).collect();
    if !of(records, RULES, "creditCardId", id)?.is_empty()
        || expand(records, erasure, transactions, &statement_ids)?
    {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::Dependents)));
    }
    for plan in of(records, PLANS, "creditCardId", id)? {
        erasure.add_record(PLANS, &plan)?;
    }
    for statement in &statements {
        erasure.add_record(STATEMENTS, statement)?;
    }
    Ok(None)
}

/// As `EfInvestmentStore.HardDeleteAsync`: the investment's movements and valuations go with it,
/// with the transfers that paid into it; a goal naming it, or a live transfer leg, refuses.
fn investment<'a>(
    records: &RecordTransaction<'_>,
    id: Uuid,
    erasure: &mut Erasure<'a>,
) -> Result<Option<DeletionOutcome>, StoreError> {
    let goals: Vec<Value> = records
        .records(GOALS, true)?
        .into_iter()
        .filter(|goal| names_any(&goal["investmentIds"], &HashSet::from([id])))
        .collect();
    if goals.iter().any(|goal| !is_deleted(goal)) {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::LiveGoal)));
    }
    if !goals.is_empty() {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::Dependents)));
    }
    let movements = of(records, MOVEMENTS, "investmentId", id)?;
    let movement_ids: HashSet<Uuid> = movements.iter().filter_map(record_id).collect();
    let mut funding = Vec::new();
    for transfer in records.records(TRANSFERS, true)? {
        let transfer_id = record_id(&transfer).ok_or(StoreError)?;
        let paid_in = inbound_movement(records, transfer_id)?
            .and_then(|movement| record_id(&movement))
            .is_some_and(|movement| movement_ids.contains(&movement));
        if paid_in
            && let Some(outbound) = uuid(&transfer["outboundTransactionId"])
            && let Some(transaction) = records.get(TRANSACTIONS, outbound)?
        {
            funding.push(transaction);
        }
    }
    if funding.iter().any(|transaction| !is_deleted(transaction))
        || expand(records, erasure, funding, &HashSet::new())?
    {
        return Ok(Some(DeletionOutcome::Referenced(Refusal::Dependents)));
    }
    for movement in &movements {
        erasure.add_record(MOVEMENTS, movement)?;
    }
    for valuation in of(records, VALUATIONS, "investmentId", id)? {
        erasure.add_record(VALUATIONS, &valuation)?;
    }
    Ok(None)
}

/// As `TransactionHardDeletion.PlanAsync`: adds `transactions` to the erasure with both legs of
/// their transfers, the investment movement a transfer paid into, every installment of their
/// plans, and their attachments. Answers whether any of those is live outside `transactions`, or
/// a statement other than `deleted_statements` names one of them as its settlement.
fn expand<'a>(
    records: &RecordTransaction<'_>,
    erasure: &mut Erasure<'a>,
    transactions: Vec<Value>,
    deleted_statements: &HashSet<Uuid>,
) -> Result<bool, StoreError> {
    let mut live = false;
    let mut ids: HashSet<Uuid> = transactions.iter().filter_map(record_id).collect();
    let mut all = transactions;
    let transfers: Vec<Value> = records
        .records(TRANSFERS, true)?
        .into_iter()
        .filter(|transfer| {
            ["outboundTransactionId", "inboundTransactionId"]
                .iter()
                .any(|field| uuid(&transfer[*field]).is_some_and(|leg| ids.contains(&leg)))
        })
        .collect();
    for transfer in &transfers {
        for field in ["outboundTransactionId", "inboundTransactionId"] {
            if let Some(leg_id) = uuid(&transfer[field])
                && !ids.contains(&leg_id)
                && let Some(leg) = records.get(TRANSACTIONS, leg_id)?
            {
                live |= !is_deleted(&leg);
                ids.insert(leg_id);
                all.push(leg);
            }
        }
        let transfer_id = record_id(transfer).ok_or(StoreError)?;
        erasure.add(TRANSFERS, transfer_id);
        if let Some(movement) = inbound_movement(records, transfer_id)? {
            live |= !is_deleted(&movement);
            erasure.add_record(MOVEMENTS, &movement)?;
        }
    }
    let plans: BTreeSet<Uuid> = all
        .iter()
        .filter_map(|transaction| uuid(&transaction["installmentPlanId"]))
        .collect();
    if !plans.is_empty() {
        for installment in records.records(TRANSACTIONS, true)? {
            if uuid(&installment["installmentPlanId"]).is_some_and(|plan| plans.contains(&plan))
                && let Some(installment_id) = record_id(&installment)
                && ids.insert(installment_id)
            {
                live |= !is_deleted(&installment);
                all.push(installment);
            }
        }
        for plan in plans {
            if records.get(PLANS, plan)?.is_some() {
                erasure.add(PLANS, plan);
            }
        }
    }
    live |= records.records(STATEMENTS, true)?.iter().any(|statement| {
        uuid(&statement["settlementTransactionId"]).is_some_and(|paid| ids.contains(&paid))
            && record_id(statement).is_none_or(|id| !deleted_statements.contains(&id))
    });
    for transaction in &all {
        erasure.add_record(TRANSACTIONS, transaction)?;
    }
    erasure.add_attachments_of(records, &ids)?;
    Ok(live)
}

/// The investment movement transfer `id` paid into, which the core keeps aside from an archive.
pub(crate) fn inbound_movement(
    records: &RecordTransaction<'_>,
    id: Uuid,
) -> Result<Option<Value>, StoreError> {
    match records
        .archive_extra(TRANSFERS, id)?
        .and_then(|extra| uuid(&extra["inboundInvestmentMovementId"]))
    {
        Some(movement) => records.get(MOVEMENTS, movement),
        None => Ok(None),
    }
}

/// The owner's records of `resource`, live or soft-deleted, whose `field` names `id`.
fn of(
    records: &RecordTransaction<'_>,
    resource: &str,
    field: &str,
    id: Uuid,
) -> Result<Vec<Value>, StoreError> {
    Ok(records
        .records(resource, true)?
        .into_iter()
        .filter(|record| uuid(&record[field]) == Some(id))
        .collect())
}

fn names_any(list: &Value, ids: &HashSet<Uuid>) -> bool {
    list.as_array().is_some_and(|list| {
        list.iter()
            .any(|id| uuid(id).is_some_and(|id| ids.contains(&id)))
    })
}

fn is_deleted(record: &Value) -> bool {
    record["isDeleted"].as_bool().unwrap_or(false)
}

fn uuid(value: &Value) -> Option<Uuid> {
    value.as_str().and_then(|text| Uuid::parse_str(text).ok())
}
