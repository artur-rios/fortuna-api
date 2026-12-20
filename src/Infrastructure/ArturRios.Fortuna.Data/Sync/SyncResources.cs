using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>One kind of record the journal follows: its wire name and its entity.</summary>
public sealed record SyncResource(string Name, Type EntityType);

/// <summary>The account and the resource of a record id.</summary>
public sealed record SyncRecordOwner(string Resource, long UserId);

/// <summary>
///     The journal's resources: the personal-data archive's parts a local copy holds, plus the profile.
///     Exchange rates are journaled on their own path and are not in this registry.
/// </summary>
public static class SyncResources
{
    public const string Profile = "profile";
    public const string ExchangeRates = "exchange-rates";

    private static readonly SyncResource[] Resources =
    [
        new(Profile, typeof(UserProfile)),
        Of(PersonalDataArchiveCoverage.FinancialAccounts),
        Of(PersonalDataArchiveCoverage.CreditCards),
        Of(PersonalDataArchiveCoverage.CreditCardStatements),
        Of(PersonalDataArchiveCoverage.Investments),
        Of(PersonalDataArchiveCoverage.InvestmentMovements),
        Of(PersonalDataArchiveCoverage.InvestmentValuations),
        Of(PersonalDataArchiveCoverage.Transactions),
        Of(PersonalDataArchiveCoverage.Transfers),
        Of(PersonalDataArchiveCoverage.InstallmentPlans),
        Of(PersonalDataArchiveCoverage.RecurringTransactions),
        Of(PersonalDataArchiveCoverage.Categories),
        Of(PersonalDataArchiveCoverage.Tags),
        Of(PersonalDataArchiveCoverage.Counterparties),
        Of(PersonalDataArchiveCoverage.Budgets),
        Of(PersonalDataArchiveCoverage.Goals),
        Of(PersonalDataArchiveCoverage.Attachments)
    ];

    private static readonly Dictionary<Type, SyncResource> ByType = Resources.ToDictionary(item => item.EntityType);
    private static readonly Dictionary<string, SyncResource> ByName =
        Resources.ToDictionary(item => item.Name, StringComparer.Ordinal);

    /// <summary>Every resource, the profile included.</summary>
    public static IReadOnlyList<SyncResource> All => Resources;

    /// <summary>The resource of an entity type; false for a type that is not journaled as a resource.</summary>
    public static bool TryGet(Type entityType, out SyncResource resource) =>
        ByType.TryGetValue(entityType, out resource!);

    public static SyncResource Named(string name) =>
        ByName.TryGetValue(name, out var resource)
            ? resource
            : throw new ArgumentException($"'{name}' is not a sync resource.", nameof(name));

    /// <summary>
    ///     The resource and account of each id that belongs to a synced record, one query per resource. The
    ///     profile is left out: a write never assigns a profile's id. An id no account holds is absent.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, SyncRecordOwner>> FindAsync(
        AppDbContext context,
        IReadOnlyCollection<Guid> publicIds,
        CancellationToken cancellationToken)
    {
        var owners = new Dictionary<Guid, SyncRecordOwner>();
        if (publicIds.Count == 0)
        {
            return owners;
        }

        var ids = publicIds.Distinct().ToArray();

        async Task Collect<T>(string name, IQueryable<T> query, Func<T, (Guid Id, long UserId)> select)
        {
            foreach (var row in await query.ToListAsync(cancellationToken))
            {
                var (id, userId) = select(row);
                owners[id] = new SyncRecordOwner(name, userId);
            }
        }

        await Collect(PersonalDataArchiveCoverage.FinancialAccounts.Name,
            context.FinancialAccounts.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.CreditCards.Name,
            context.CreditCards.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.CreditCardStatements.Name,
            context.CreditCardStatements.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.CreditCard.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Investments.Name,
            context.Investments.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.InvestmentMovements.Name,
            context.InvestmentMovements.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.Investment.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.InvestmentValuations.Name,
            context.InvestmentValuations.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.Investment.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Transactions.Name,
            context.FinancialTransactions.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Transfers.Name,
            context.Transfers.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.OutboundTransaction.UserId }),
            row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.InstallmentPlans.Name,
            context.InstallmentPlans.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.CreditCard.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.RecurringTransactions.Name,
            context.RecurringTransactions.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Categories.Name,
            context.Categories.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Tags.Name,
            context.Tags.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Counterparties.Name,
            context.Counterparties.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Budgets.Name,
            context.Budgets.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Goals.Name,
            context.Goals.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.UserId }), row => (row.PublicId, row.UserId));
        await Collect(PersonalDataArchiveCoverage.Attachments.Name,
            context.Attachments.Where(item => ids.Contains(item.PublicId))
                .Select(item => new { item.PublicId, item.Transaction.UserId }), row => (row.PublicId, row.UserId));

        return owners;
    }

    private static SyncResource Of(PersonalDataArchivePart part) => new(part.Name, part.EntityType);
}
