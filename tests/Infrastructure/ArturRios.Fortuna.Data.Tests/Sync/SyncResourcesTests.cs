using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Data.Tests.Billing;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Data.Tests.Sync;

public sealed class SyncResourcesTests
{
    private static readonly string[] ContractParts =
    [
        "financial-accounts", "credit-cards", "credit-card-statements", "investments", "investment-movements",
        "investment-valuations", "transactions", "transfers", "installment-plans", "recurring-transactions",
        "categories", "tags", "counterparties", "budgets", "goals", "attachments"
    ];

    [UnitFact]
    public void GivenRegistry_WhenComparedWithArchiveParts_ThenEveryContractPartIsAResourceWithTheSameName()
    {
        var names = SyncResources.All.Select(resource => resource.Name).ToArray();

        Assert.Equal(ContractParts.Append(SyncResources.Profile).Order(StringComparer.Ordinal),
            names.Order(StringComparer.Ordinal));
        foreach (var part in PersonalDataArchiveCoverage.Included.Where(part => ContractParts.Contains(part.Name)))
        {
            Assert.Equal(part.EntityType, SyncResources.Named(part.Name).EntityType);
            Assert.True(SyncResources.TryGet(part.EntityType, out var resource));
            Assert.Equal(part.Name, resource.Name);
        }

        Assert.DoesNotContain("import-jobs", names);
        Assert.DoesNotContain("imported-records", names);
        Assert.Equal(typeof(UserProfile), SyncResources.Named(SyncResources.Profile).EntityType);
    }

    [UnitFact]
    public void GivenExchangeRateType_WhenLookedUp_ThenItIsNotAResource()
    {
        Assert.False(SyncResources.TryGet(typeof(Domain.Currencies.ExchangeRate), out _));
    }

    [UnitFact]
    public void GivenUnknownName_WhenNamed_ThenItThrows()
    {
        Assert.Throws<ArgumentException>(() => SyncResources.Named("exchange-rates"));
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenRecordsOfEveryResource_WhenOwnersFound_ThenResourceAndUserAnswered(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        var now = StoreTestData.Now;
        Dictionary<Guid, (string Resource, long UserId)> expected = [];
        await using (var context = database.CreateContext())
        {
            var data = await StoreTestData.SeedAsync(context);
            var source = data.Account(context, "Source");
            var target = data.Account(context, "Target");
            var card = new CreditCard(data.User, "Card", "Issuer", data.Currency, 1000m, 20, 5, null, now);
            var investment = new Investment(data.User, "Fund", null, InvestmentType.Fund, data.Currency, now);
            await context.SaveChangesAsync();
            var statement = new CreditCardStatement(card, new BillingCycle(
                StoreTestData.Today.AddDays(-20), StoreTestData.Today.AddDays(-5), StoreTestData.Today.AddDays(-5),
                StoreTestData.Today.AddDays(10)), now);
            var plan = new InstallmentPlan(card, 100m, 2, StoreTestData.Today, now);
            var movement = new InvestmentMovement(
                investment, InvestmentMovementType.Contribution, 10m, StoreTestData.Today, now);
            var valuation = new InvestmentValuation(investment, 50m, StoreTestData.Today, now);
            var transfer = data.Transfer(context, source, target, 5m);
            var attachment = new Domain.Attachments.Attachment(
                transfer.OutboundTransaction, "a.pdf", "application/pdf", 3, "key", now);
            context.AddRange(statement, plan, movement, valuation, attachment);
            await context.SaveChangesAsync();

            expected[source.PublicId] = ("financial-accounts", data.User.Id);
            expected[card.PublicId] = ("credit-cards", data.User.Id);
            expected[statement.PublicId] = ("credit-card-statements", data.User.Id);
            expected[plan.PublicId] = ("installment-plans", data.User.Id);
            expected[investment.PublicId] = ("investments", data.User.Id);
            expected[movement.PublicId] = ("investment-movements", data.User.Id);
            expected[valuation.PublicId] = ("investment-valuations", data.User.Id);
            expected[transfer.OutboundTransaction.PublicId] = ("transactions", data.User.Id);
            expected[transfer.PublicId] = ("transfers", data.User.Id);
            expected[attachment.PublicId] = ("attachments", data.User.Id);
            expected[data.Category.PublicId] = ("categories", data.User.Id);
        }

        await using var assertion = database.CreateContext();
        var owners = await SyncResources.FindAsync(assertion, expected.Keys.ToArray(), CancellationToken.None);

        Assert.Equal(expected.Count, owners.Count);
        foreach (var (id, owner) in expected)
        {
            Assert.Equal(owner.Resource, owners[id].Resource);
            Assert.Equal(owner.UserId, owners[id].UserId);
        }
    }

    [FunctionalFact]
    public async Task GivenUnknownId_WhenOwnersFound_ThenAbsent()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);

        var owners = await SyncResources.FindAsync(
            context, [Guid.NewGuid(), data.User.PublicId], CancellationToken.None);

        Assert.Empty(owners);
    }
}
