using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Data.Tests.Billing;
using ArturRios.Fortuna.Domain.Accounts;
using ArturRios.Fortuna.Domain.Classification;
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

    private static AssignedIds Ids(string role, Guid id)
    {
        Assert.True(AssignedIds.TryParse($$"""{"{{role}}":"{{id:D}}"}""", out var ids));

        return ids;
    }
}
