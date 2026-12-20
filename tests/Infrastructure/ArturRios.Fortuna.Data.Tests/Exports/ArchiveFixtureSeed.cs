using System.Text;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Auditing;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Ingestion;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Planning;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Attachments;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Tests.Exports;

/// <summary>The public identifiers of the seeded account that tests refer to.</summary>
internal sealed record ArchiveFixtureIds(
    Guid User,
    Guid CheckingAccount,
    Guid SavingsAccount,
    Guid Card,
    Guid Statement,
    Guid LiveTransaction,
    Guid DeletedTransaction,
    Guid TransactionWithDeletedCategory,
    Guid DeletedCategory,
    Guid InstallmentPlan,
    Guid FirstReceipt,
    Guid SecondReceipt,
    Guid RecurringTransaction,
    Guid ImportJob,
    Guid Connection);

/// <summary>
/// Seeds one profile with records of every restored part and the awkward cases a restore must
/// keep. Every public identifier is pinned and every timestamp comes from the supplied clock, so
/// the archive built from it is the same on every run.
/// </summary>
internal static class ArchiveFixtureSeed
{
    public const string ReceiptName = "receipt.pdf";

    public static readonly DateTimeOffset FixedNow = DateTimeOffset.Parse("2026-09-10T12:00:00Z");

    public static async Task<ArchiveFixtureIds> SeedAsync(
        AppDbContext context,
        long userId,
        TimeProvider time,
        IAttachmentStore objects)
    {
        var now = time.GetUtcNow();
        var at = (int days) => now.AddDays(days);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var user = await context.UserProfiles.SingleAsync(item => item.Id == userId);
        var brl = await EnsureCurrencyAsync(context, "BRL", "Brazilian Real", 2);
        var usd = await EnsureCurrencyAsync(context, "USD", "US Dollar", 2);
        Pin(context, user, 1, 1);

        // Classification
        var housing = new Category(user, "Housing", at(-60));
        var groceries = new Category(user, "Groceries", at(-60));
        var salary = new Category(user, "Salary", at(-60));
        var hobby = new Category(user, "Old hobby", at(-60));
        context.AddRange(housing, groceries, salary, hobby);
        await context.SaveChangesAsync();
        var rent = new Category(user, "Rent", at(-59), housing);
        context.Add(rent);
        var tags = new[] { new Tag(user, "essential", at(-60)), new Tag(user, "shared", at(-60)) };
        var counterparties = new[]
        {
            new Counterparty(user, "Corner Market", at(-60)),
            new Counterparty(user, "Employer Inc", at(-60))
        };
        context.AddRange(tags);
        context.AddRange(counterparties);
        await context.SaveChangesAsync();

        // Accounts, cards, investments
        var checking = new FinancialAccount(
            user, "Checking", "Bank One", FinancialAccountType.Checking, brl, 1000.50m, at(-60));
        var savings = new FinancialAccount(
            user, "Savings", null, FinancialAccountType.Savings, brl, 250m, at(-60));
        var dollars = new FinancialAccount(
            user, "Dollar cash", null, FinancialAccountType.Cash, usd, 40m, at(-60));
        var card = new CreditCard(user, "Visa", "Bank One", brl, 5000m, 10, 20, "4242", at(-60));
        var secondCard = new CreditCard(user, "Mastercard", "Bank Two", brl, 2500m, 5, 15, null, at(-60));
        var bond = new Investment(user, "CDB 110%", "Bank One", InvestmentType.FixedIncome, brl, at(-60));
        var fund = new Investment(user, "Index fund", null, InvestmentType.Fund, brl, at(-60));
        context.AddRange(checking, savings, dollars, card, secondCard, bond, fund);
        await context.SaveChangesAsync();

        var cycle = BillingCycle.Containing(new DateOnly(2026, 9, 5), card.ClosingDay, card.DueDay);
        var statement = new CreditCardStatement(card, cycle, at(-30));
        var secondStatement = new CreditCardStatement(
            secondCard,
            BillingCycle.Containing(new DateOnly(2026, 9, 3), secondCard.ClosingDay, secondCard.DueDay),
            at(-30));
        context.AddRange(statement, secondStatement);
        var contribution = new InvestmentMovement(
            bond, InvestmentMovementType.Contribution, 300m, today.AddDays(-20), at(-20));
        var yield = new InvestmentMovement(
            bond, InvestmentMovementType.Yield, 3.1234m, today.AddDays(-10), at(-10));
        var fundContribution = new InvestmentMovement(
            fund, InvestmentMovementType.Contribution, 100m, today.AddDays(-8), at(-8));
        var fundFee = new InvestmentMovement(
            fund, InvestmentMovementType.Fee, 1.5m, today.AddDays(-4), at(-4));
        var transferContribution = new InvestmentMovement(
            fund, InvestmentMovementType.Contribution, 75m, today.AddDays(-3), at(-3));
        var valuations = new[]
        {
            new InvestmentValuation(bond, 303.1234m, today.AddDays(-10), at(-10)),
            new InvestmentValuation(bond, 305m, today.AddDays(-1), at(-1)),
            new InvestmentValuation(fund, 98.5m, today.AddDays(-4), at(-4)),
            new InvestmentValuation(fund, 175.25m, today.AddDays(-1), at(-1))
        };
        context.AddRange(contribution, yield, fundContribution, fundFee, transferContribution);
        context.AddRange(valuations);
        await context.SaveChangesAsync();

        // Ingestion
        var connection = new Connection(
            user, TransactionSourceType.Pluggy, "pluggy-item-1", Encoding.UTF8.GetBytes("SECRET"), at(-50));
        context.Add(connection);
        await context.SaveChangesAsync();
        var excelJob = new ImportJob(user, TransactionSourceType.Excel, at(-45));
        var pluggyJob = new ImportJob(user, connection, today.AddDays(-40), today.AddDays(-30), at(-35));
        context.AddRange(excelJob, pluggyJob);
        context.Add(new ConnectionResource(connection, "resource-1", checking, null));
        await context.SaveChangesAsync();
        var imported = new ImportedRecord(
            excelJob,
            "{\"description\":\"Market\",\"amount\":\"42.10\",\"token\":\"hidden\"}",
            ImportedRecordOutcome.Imported,
            42.10m,
            today.AddDays(-44),
            "excel-row-1");
        var duplicate = new ImportedRecord(
            excelJob,
            "{\"description\":\"Market\",\"amount\":\"42.10\"}",
            ImportedRecordOutcome.Duplicate,
            42.10m,
            today.AddDays(-44),
            "excel-row-2");
        var rejected = new ImportedRecord(
            excelJob,
            "{\"description\":\"???\"}",
            ImportedRecordOutcome.Rejected,
            null,
            null,
            "excel-row-3",
            "The amount is missing.");
        var pluggyRecord = new ImportedRecord(
            pluggyJob,
            "{\"id\":\"p-1\",\"amount\":12.9}",
            ImportedRecordOutcome.Imported,
            12.90m,
            today.AddDays(-31),
            "p-1");
        context.AddRange(imported, duplicate, rejected, pluggyRecord);
        await context.SaveChangesAsync();
        excelJob.Start(at(-44));
        excelJob.Complete(1, 1, 1, at(-44));
        pluggyJob.Start(at(-34));
        pluggyJob.Complete(1, 0, 0, at(-34));

        // Transactions
        var market = new FinancialTransaction(
            user, checking, groceries, TransactionDirection.Expense, 42.10m, today.AddDays(-44), at(-44),
            "Weekly market", counterparties[0], [tags[0], tags[1]]);
        market.Reconcile(imported, at(-44));
        var pay = new FinancialTransaction(
            user, checking, salary, TransactionDirection.Earning, 5000m, today.AddDays(-30), at(-30),
            "September salary", counterparties[1]);
        var deleted = new FinancialTransaction(
            user, checking, groceries, TransactionDirection.Expense, 9.99m, today.AddDays(-25), at(-25),
            "Entered twice");
        var withDeletedCategory = new FinancialTransaction(
            user, checking, hobby, TransactionDirection.Expense, 80m, today.AddDays(-22), at(-22),
            "Hobby supplies", null, [tags[0]]);
        var abroad = new FinancialTransaction(
            user, checking, groceries, TransactionDirection.Expense, 52.5m, today.AddDays(-20), at(-20),
            "Imported goods");
        abroad.RecordForeignCurrencyDetails(10m, usd, 5.25m, today.AddDays(-20), at(-20));
        var rentPayment = new FinancialTransaction(
            user, checking, rent, TransactionDirection.Expense, 1200m, today.AddDays(-15), at(-15),
            "September rent");
        var transferOut = new FinancialTransaction(
            user, checking, salary, TransactionDirection.Expense, 100m, today.AddDays(-12), at(-12),
            "To savings");
        var transferIn = new FinancialTransaction(
            user, savings, salary, TransactionDirection.Earning, 100m, today.AddDays(-12), at(-12),
            "From checking");
        var investOut = new FinancialTransaction(
            user, checking, salary, TransactionDirection.Expense, 75m, today.AddDays(-3), at(-3),
            "To the fund");
        var cardPurchase = new FinancialTransaction(
            user, card, groceries, TransactionDirection.Expense, 100m, new DateOnly(2026, 9, 5), at(-5),
            "Card purchase");
        var firstInstallment = new FinancialTransaction(
            user, card, groceries, TransactionDirection.Expense, 150m, new DateOnly(2026, 9, 6), at(-4),
            "Phone 1/2");
        var secondInstallment = new FinancialTransaction(
            user, card, groceries, TransactionDirection.Expense, 150m, new DateOnly(2026, 10, 6), at(-4),
            "Phone 2/2");
        var laptopOne = new FinancialTransaction(
            user, secondCard, groceries, TransactionDirection.Expense, 500m, new DateOnly(2026, 9, 2), at(-8),
            "Laptop 1/2");
        var laptopTwo = new FinancialTransaction(
            user, secondCard, groceries, TransactionDirection.Expense, 500m, new DateOnly(2026, 10, 2), at(-8),
            "Laptop 2/2");
        var pluggyTransaction = new FinancialTransaction(
            user, checking, groceries, TransactionDirection.Expense, 12.90m, today.AddDays(-31), at(-31),
            "Bakery");
        pluggyTransaction.MarkAsImported(pluggyRecord, TransactionSourceType.Pluggy, at(-31));
        var recurringMade = new FinancialTransaction(
            user, checking, rent, TransactionDirection.Expense, 1200m, today.AddDays(-45), at(-45),
            "Rent (recurring)");
        context.AddRange(
            market, pay, deleted, withDeletedCategory, abroad, rentPayment, transferOut, transferIn,
            investOut, cardPurchase, firstInstallment, secondInstallment, laptopOne, laptopTwo, pluggyTransaction, recurringMade);
        await context.SaveChangesAsync();

        var plan = new InstallmentPlan(card, 300m, 2, new DateOnly(2026, 9, 6), at(-4));
        context.Add(plan);
        await context.SaveChangesAsync();
        var laptopPlan = new InstallmentPlan(secondCard, 1000m, 2, new DateOnly(2026, 9, 2), at(-8));
        context.Add(laptopPlan);
        await context.SaveChangesAsync();
        laptopPlan.AddInstallment(laptopOne, 1, at(-8));
        laptopPlan.AddInstallment(laptopTwo, 2, at(-8));
        plan.AddInstallment(firstInstallment, 1, at(-4));
        plan.AddInstallment(secondInstallment, 2, at(-4));
        cardPurchase.AssignToStatement(statement, false, at(-5));
        statement.RecalculatePurchaseTotal(100m, at(-5));
        statement.Close(at(-2));
        var recurring = new RecurringTransaction(
            user, checking, null, rent, TransactionDirection.Expense, 1200m, RecurrenceFrequency.Monthly,
            today.AddDays(-45), null, at(-45), "Rent", counterparties[0]);
        var yearly = new RecurringTransaction(
            user, null, card, groceries, TransactionDirection.Expense, 90m, RecurrenceFrequency.Yearly,
            today.AddDays(-100), today.AddYears(2), at(-100), "Card annuity");
        context.AddRange(recurring, yearly);
        await context.SaveChangesAsync();
        recurringMade.MarkAsRecurringOccurrence(recurring, false, at(-45));
        recurring.MarkMaterializedThrough(today.AddDays(-45), at(-45));
        context.AddRange(
            new Transfer(transferOut, transferIn, null, null, at(-12)),
            new Transfer(investOut, transferContribution, null, null, at(-3)));
        var wireOut = new FinancialTransaction(
            user, dollars, salary, TransactionDirection.Expense, 10m, today.AddDays(-9), at(-9), "Wire out");
        var wireIn = new FinancialTransaction(
            user, checking, salary, TransactionDirection.Earning, 52.5m, today.AddDays(-9), at(-9), "Wire in");
        var wirePlan = new Transfer(wireOut, wireIn, 5.25m, today.AddDays(-9), at(-9));
        context.Add(wirePlan);

        // Planning
        context.AddRange(
            new Budget(user, 800m, brl, BudgetPeriodType.Monthly, new DateOnly(2026, 9, 1), [groceries], false, at(-60)),
            new Budget(user, 4000m, brl, BudgetPeriodType.Quarterly, new DateOnly(2026, 7, 1), [housing, rent], true, at(-60)),
            new Goal(user, "Emergency fund", 10000m, brl, new DateOnly(2027, 12, 31), [savings], [bond], at(-60)),
            new Goal(user, "Holiday", 3000m, brl, new DateOnly(2027, 6, 30), [checking], [], at(-60)));
        await context.SaveChangesAsync();

        // Attachments: two files with the same name on one transaction, one on another.
        var receiptOne = new Attachment(market, ReceiptName, "application/pdf", 11, "attachments/seed/one", at(-44));
        var receiptTwo = new Attachment(market, ReceiptName, "application/pdf", 12, "attachments/seed/two", at(-43));
        var invoice = new Attachment(rentPayment, "lease.txt", "text/plain", 5, "attachments/seed/three", at(-15));
        context.AddRange(receiptOne, receiptTwo, invoice);
        await context.SaveChangesAsync();
        await PutAsync(objects, "attachments/seed/one", "receipt one");
        await PutAsync(objects, "attachments/seed/two", "receipt two!");
        await PutAsync(objects, "attachments/seed/three", "lease");

        // Soft deletion (after the live references above were made)
        deleted.SoftDeleteFromCascade(Id(90, 1), at(-24));
        hobby.SoftDeleteFromCascade(Id(90, 2), at(-21));

        // One cascade over a transfer and both of its legs, as deleting the transfer does.
        var wireCascade = Id(90, 3);
        wirePlan.SoftDeleteFromCascade(wireCascade, at(-7));
        wireOut.SoftDeleteFromCascade(wireCascade, at(-7));
        wireIn.SoftDeleteFromCascade(wireCascade, at(-7));

        // Pin every public identifier last, in a fixed order, so nothing depends on insertion.
        PinAll(context, new object[] { housing, groceries, salary, hobby, rent }, 2);
        PinAll(context, tags, 3);
        PinAll(context, counterparties, 4);
        PinAll(context, new object[] { checking, savings, dollars }, 5);
        PinAll(context, new object[] { card, secondCard }, 6);
        PinAll(context, new object[] { statement, secondStatement }, 7);
        PinAll(context, new object[] { bond, fund }, 8);
        PinAll(context, new object[] { contribution, yield, fundContribution, fundFee, transferContribution }, 9);
        PinAll(context, valuations, 10);
        PinAll(context, new object[]
        {
            market, pay, deleted, withDeletedCategory, abroad, rentPayment, transferOut, transferIn, investOut,
            cardPurchase, firstInstallment, secondInstallment, laptopOne, laptopTwo, pluggyTransaction, recurringMade, wireOut, wireIn
        }, 11);
        PinAll(context, context.Transfers.Local.OrderBy(item => item.OutboundTransaction.OccurredOn).ToArray(), 12);
        PinAll(context, new object[] { plan, laptopPlan }, 13);
        PinAll(context, new object[] { recurring, yearly }, 14);
        PinAll(context, context.Budgets.Local.OrderBy(item => item.Amount).ToArray(), 15);
        PinAll(context, context.Goals.Local.OrderBy(item => item.TargetAmount).ToArray(), 16);
        PinAll(context, new object[] { connection }, 17);
        PinAll(context, new object[] { excelJob, pluggyJob }, 18);
        PinAll(context, new object[] { receiptOne, receiptTwo, invoice }, 19);
        // Audit trail (written once the ids are pinned, so its references are fixed too)
        var subject = new AuditSubject(user);
        context.Add(subject);
        Pin(context, subject, 20, 1);
        context.AddRange(
            new AuditEntry(subject.SubjectReference, "CreateTransaction", "Transaction", market.PublicId,
                AuditOutcome.Succeeded, null, at(-44)),
            new AuditEntry(subject.SubjectReference, "DeleteTransaction", "Transaction", deleted.PublicId,
                AuditOutcome.Succeeded, null, at(-24)));
        await context.SaveChangesAsync();

        return new ArchiveFixtureIds(
            user.PublicId, checking.PublicId, savings.PublicId, card.PublicId, statement.PublicId,
            market.PublicId, deleted.PublicId, withDeletedCategory.PublicId, hobby.PublicId, plan.PublicId,
            receiptOne.PublicId, receiptTwo.PublicId, recurring.PublicId, excelJob.PublicId, connection.PublicId);
    }

    /// <summary>A fixed identifier: kind in the first group, the position in the last.</summary>
    internal static Guid Id(int kind, int position) =>
        new($"{kind:00000000}-0000-4000-8000-{position:000000000000}");

    private static void PinAll(AppDbContext context, IEnumerable<object> entities, int kind)
    {
        var position = 0;
        foreach (var entity in entities)
        {
            Pin(context, entity, kind, ++position);
        }
    }

    private static void Pin(AppDbContext context, object entity, int kind, int position)
    {
        var name = entity is AuditSubject ? "SubjectReference" : "PublicId";
        context.Entry(entity).Property(name).CurrentValue = Id(kind, position);
    }

    private static async Task<Currency> EnsureCurrencyAsync(
        AppDbContext context, string code, string name, short digits)
    {
        var existing = await context.Currencies.SingleOrDefaultAsync(item => item.Code == code);
        if (existing is not null)
        {
            return existing;
        }

        var currency = new Currency(code, name, digits);
        context.Add(currency);
        await context.SaveChangesAsync();

        return currency;
    }

    private static async Task PutAsync(IAttachmentStore objects, string key, string content)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        await objects.WriteAsync(key, stream, CancellationToken.None);
    }
}
