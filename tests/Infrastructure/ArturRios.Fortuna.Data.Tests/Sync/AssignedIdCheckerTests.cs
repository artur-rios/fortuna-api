using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Data.Tests.Billing;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Data.Tests.Sync;

/// <summary>
///     Whether a request's assigned ids may be created: an id held by another account, or by a record of this account
///     other than the route's own (<c>id</c>), is taken; the route's own id held by this account is a repeat, which the
///     store answers.
/// </summary>
public sealed class AssignedIdCheckerTests
{
    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenIdOfAnotherAccount_WhenChecked_ThenTaken(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var other = new UserProfile(Guid.NewGuid(), "Other", data.Currency, StoreTestData.Now);
        context.UserProfiles.Add(other);
        var held = new FinancialAccount(
            other, "Theirs", null, FinancialAccountType.Checking, data.Currency, 0m, StoreTestData.Now);
        context.FinancialAccounts.Add(held);
        await context.SaveChangesAsync();

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, Ids(SyncRoles.Id, held.PublicId), CancellationToken.None);

        Assert.True(taken);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenMainIdOfThisAccount_WhenChecked_ThenNotTaken(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var mine = data.Account(context, "Mine");
        await context.SaveChangesAsync();

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, Ids(SyncRoles.Id, mine.PublicId), CancellationToken.None);

        Assert.False(taken);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenDerivedIdOfThisAccount_WhenChecked_ThenTaken(string provider)
    {
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var mine = data.Account(context, "Mine");
        await context.SaveChangesAsync();

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, Ids(SyncRoles.Outbound, mine.PublicId), CancellationToken.None);

        Assert.True(taken);
    }

    [FunctionalTheory]
    [InlineData(BillingTestDatabase.Sqlite)]
    [InlineData(BillingTestDatabase.PostgreSql)]
    public async Task GivenNaturalKeyRoleHeldByTheAccountsRecordOfItsResource_WhenChecked_ThenARepeat(string provider)
    {
        // A resend of a create whose first application made the counterparty under the device's id: its resolver finds
        // it by its name, so the id is the same record again, not another one.
        await using var database = await BillingTestDatabase.CreateAsync(provider);
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var mine = new Counterparty(data.User, "Acme", StoreTestData.Now);
        context.Counterparties.Add(mine);
        await context.SaveChangesAsync();
        var ids = Ids(SyncRoles.Counterparty("ACME"), mine.PublicId);

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, ids, CancellationToken.None);

        Assert.False(taken);
        Assert.Equal([mine.PublicId], ids.Repeated);
    }

    [FunctionalFact]
    public async Task GivenNaturalKeyRoleHeldByAnotherResourceOfTheAccount_WhenChecked_ThenTaken()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var tag = new Tag(data.User, "Acme", StoreTestData.Now);
        context.Tags.Add(tag);
        await context.SaveChangesAsync();

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, Ids(SyncRoles.Counterparty("ACME"), tag.PublicId), CancellationToken.None);

        Assert.True(taken);
    }

    [FunctionalFact]
    public async Task GivenPositionalRoleHeldAndTheCreateRepeated_WhenChecked_ThenARepeat()
    {
        // The route's own id names the transfer the first application made: its store answers it unchanged, so the
        // legs it made under the device's ids are that same application's.
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var transfer = data.Transfer(context, data.Account(context, "From"), data.Account(context, "To"), 10m);
        await context.SaveChangesAsync();
        var ids = Ids(
            (SyncRoles.Id, transfer.PublicId),
            (SyncRoles.Outbound, transfer.OutboundTransaction.PublicId),
            (SyncRoles.Inbound, transfer.InboundTransaction!.PublicId));

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, ids, CancellationToken.None);

        Assert.False(taken);
        Assert.Equal(
            new[] { transfer.PublicId, transfer.OutboundTransaction.PublicId, transfer.InboundTransaction.PublicId }
                .Order(),
            ids.Repeated.Order());
    }

    [FunctionalFact]
    public async Task GivenPositionalRoleHeldWithoutARepeatedCreate_WhenChecked_ThenTaken()
    {
        // No route id names an earlier application (a settle, or a new transfer): the store would make the leg again.
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var held = data.Transaction(context, data.Account(context, "Mine"), TransactionDirection.Expense, 10m);
        await context.SaveChangesAsync();

        var withoutMain = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, Ids(SyncRoles.Outbound, held.PublicId), CancellationToken.None);
        var withNewMain = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId,
            Ids((SyncRoles.Id, Guid.NewGuid()), (SyncRoles.Outbound, held.PublicId)),
            CancellationToken.None);

        Assert.True(withoutMain);
        Assert.True(withNewMain);
    }

    [FunctionalFact]
    public async Task GivenRoleOutsideTheVocabularyHeldByTheAccount_WhenChecked_ThenTaken()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var held = data.Transaction(context, data.Account(context, "Mine"), TransactionDirection.Expense, 10m);
        await context.SaveChangesAsync();

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, Ids("transaction", held.PublicId), CancellationToken.None);

        Assert.True(taken);
    }

    [FunctionalTheory]
    [InlineData("counterparty:acme")]
    [InlineData("counterparty: ACME")]
    [InlineData("statement:garbage")]
    [InlineData("statement:{card}:2026-09-20T00:00")]
    public async Task GivenMalformedDerivedRoleHeldByTheAccountsRecordOfItsResource_WhenChecked_ThenTaken(string role)
    {
        // Only the contract's form of a natural key is the record the resolver would find again.
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var card = new CreditCard(data.User, "Card", "Issuer", data.Currency, 1000m, 20, 5, null, StoreTestData.Now);
        var statement = new CreditCardStatement(
            card, BillingCycle.Containing(StoreTestData.Today, 20, 5), StoreTestData.Now);
        var counterparty = new Counterparty(data.User, "Acme", StoreTestData.Now);
        context.AddRange(card, statement, counterparty);
        await context.SaveChangesAsync();
        var held = role.StartsWith("statement:", StringComparison.Ordinal) ? statement.PublicId : counterparty.PublicId;
        var ids = Ids(role.Replace("{card}", card.PublicId.ToString("D")), held);

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(data.User.PublicId, ids, CancellationToken.None);

        Assert.True(taken);
        Assert.Empty(ids.Repeated);
    }

    [FunctionalFact]
    public async Task GivenUnheldIds_WhenChecked_ThenNotTaken()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);

        var taken = await new EfAssignedIdChecker(context).IsTakenAsync(
            data.User.PublicId, Ids(SyncRoles.Id, Guid.NewGuid()), CancellationToken.None);

        Assert.False(taken);
    }

    [FunctionalFact]
    public async Task GivenMainHeldByTheUsersRecordOfTheResource_WhenFound_ThenThatRecord()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var mine = data.Account(context, "Mine");
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var found = await AssignedIdentifiers.FindExistingAsync<FinancialAccount>(
            context, Ids(SyncRoles.Id, mine.PublicId), data.User.Id, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(mine.PublicId, found.PublicId);
        Assert.Equal("BRL", found.Currency.Code);
    }

    [FunctionalFact]
    public async Task GivenMainHeldByAnotherResourceOfTheUser_WhenFound_ThenTaken()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);

        await Assert.ThrowsAsync<AssignedIdTakenException>(() =>
            AssignedIdentifiers.FindExistingAsync<FinancialAccount>(
                context, Ids(SyncRoles.Id, data.Category.PublicId), data.User.Id, CancellationToken.None));
    }

    [FunctionalFact]
    public async Task GivenMainHeldByTheUsersRecordThatDoesNotBelong_WhenFound_ThenTaken()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var mine = data.Account(context, "Mine");
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<AssignedIdTakenException>(() =>
            AssignedIdentifiers.FindExistingAsync<FinancialAccount>(
                context, Ids(SyncRoles.Id, mine.PublicId), data.User.Id, CancellationToken.None,
                belongs: _ => false));
    }

    [FunctionalFact]
    public async Task GivenMainHeldByAnotherAccount_WhenFound_ThenTaken()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var data = await StoreTestData.SeedAsync(context);
        var other = new UserProfile(Guid.NewGuid(), "Other", data.Currency, StoreTestData.Now);
        var theirs = new Category(other, "Theirs", StoreTestData.Now);
        context.AddRange(other, theirs);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<AssignedIdTakenException>(() =>
            AssignedIdentifiers.FindExistingAsync<Category>(
                context, Ids(SyncRoles.Id, theirs.PublicId), data.User.Id, CancellationToken.None));
    }

    [UnitFact]
    public void GivenRoleAssigned_WhenApplied_ThenTheRecordTakesItsId()
    {
        var assigned = Guid.NewGuid();
        var user = new UserProfile(Guid.NewGuid(), "Owner", new Domain.Currencies.Currency("BRL", "Real", 2),
            StoreTestData.Now);
        var assignedRecord = new Category(user, "Assigned", StoreTestData.Now);
        var plainRecord = new Category(user, "Plain", StoreTestData.Now);
        var generated = plainRecord.PublicId;

        AssignedIdentifiers.Apply(assignedRecord, Ids(SyncRoles.Id, assigned), SyncRoles.Id);
        AssignedIdentifiers.Apply(plainRecord, Ids(SyncRoles.Outbound, assigned), SyncRoles.Id);

        Assert.Equal(assigned, assignedRecord.PublicId);
        Assert.Equal(generated, plainRecord.PublicId);
    }

    private static AssignedIds Ids(string role, Guid id) => Ids((role, id));

    private static AssignedIds Ids(params (string Role, Guid Id)[] roles)
    {
        var header = "{" + string.Join(",", roles.Select(item => $"\"{item.Role}\":\"{item.Id:D}\"")) + "}";
        Assert.True(AssignedIds.TryParse(header, out var ids));

        return ids;
    }
}
