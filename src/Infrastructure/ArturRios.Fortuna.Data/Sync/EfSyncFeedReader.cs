using System.Data;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;
using Coverage = ArturRios.Fortuna.Data.Exports.PersonalDataArchiveCoverage;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     Reads an account's change feed and the current state of chosen records from the sync journal, each record in the
///     personal-data archive's record format (<see cref="ArchiveRecordWriter" />): an upsert's record is loaded with the
///     archive's includes, its foreign keys resolved by one query per principal type. An attachment's
///     <c>archivePath</c> is null (its file is downloaded separately), and the profile's record is
///     <c>{displayName, displayCurrency}</c>. The counters and versions are read through
///     <see cref="SyncJournalWriter" />'s reads, so the feed and the writes never disagree on them.
/// </summary>
public sealed class EfSyncFeedReader(AppDbContext context) : ISyncFeedReader
{
    private static readonly MethodInfo PublicIdsMethod = typeof(EfSyncFeedReader)
        .GetMethod(nameof(PublicIdsAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    // The archive resolves a foreign key to a record of one of its parts only; so does the feed.
    private static readonly HashSet<Type> ArchivedTypes = Coverage.Included.Select(part => part.EntityType).ToHashSet();

    // Each resource's records of an account under some public ids, with the archive's includes.
    private static readonly Dictionary<string, Func<AppDbContext, long, Guid[], CancellationToken,
        Task<IReadOnlyList<object>>>> Loaders = new(StringComparer.Ordinal)
        {
            [SyncResources.Profile] = (context, userId, ids, token) => BoxAsync(context.UserProfiles
                .Where(item => item.Id == userId && ids.Contains(item.PublicId)), token),
            [Coverage.FinancialAccounts.Name] = (context, userId, ids, token) => BoxAsync(context.FinancialAccounts
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.CreditCards.Name] = (context, userId, ids, token) => BoxAsync(context.CreditCards
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.CreditCardStatements.Name] = (context, userId, ids, token) => BoxAsync(context.CreditCardStatements
                .Where(item => item.CreditCard.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Investments.Name] = (context, userId, ids, token) => BoxAsync(context.Investments
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.InvestmentMovements.Name] = (context, userId, ids, token) => BoxAsync(context.InvestmentMovements
                .Where(item => item.Investment.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.InvestmentValuations.Name] = (context, userId, ids, token) => BoxAsync(context.InvestmentValuations
                .Where(item => item.Investment.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Transactions.Name] = (context, userId, ids, token) => BoxAsync(context.FinancialTransactions
                .Include(item => item.Tags)
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Transfers.Name] = (context, userId, ids, token) => BoxAsync(context.Transfers
                .Where(item => item.OutboundTransaction.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.InstallmentPlans.Name] = (context, userId, ids, token) => BoxAsync(context.InstallmentPlans
                .Where(item => item.CreditCard.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.RecurringTransactions.Name] = (context, userId, ids, token) => BoxAsync(context.RecurringTransactions
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Categories.Name] = (context, userId, ids, token) => BoxAsync(context.Categories
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Tags.Name] = (context, userId, ids, token) => BoxAsync(context.Tags
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Counterparties.Name] = (context, userId, ids, token) => BoxAsync(context.Counterparties
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Budgets.Name] = (context, userId, ids, token) => BoxAsync(context.Budgets
                .Include(item => item.Categories)
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Goals.Name] = (context, userId, ids, token) => BoxAsync(context.Goals
                .Include(item => item.Accounts)
                .Include(item => item.Investments)
                .Where(item => item.UserId == userId && ids.Contains(item.PublicId)), token),
            [Coverage.Attachments.Name] = (context, userId, ids, token) => BoxAsync(context.Attachments
                .Where(item => item.Transaction.UserId == userId && ids.Contains(item.PublicId)), token)
        };

    private readonly ArchiveRecordWriter writer = new(context.Model);

    public Task<SyncFeedPage> ReadChangesAsync(
        Guid accountId,
        SyncCursor after,
        int limit,
        CancellationToken cancellationToken) =>
        InSnapshotAsync(() => ReadPageAsync(accountId, after, limit, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<SyncRecordChange>> ReadRecordsAsync(
        Guid accountId,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken) =>
        InSnapshotAsync(() => ReadCurrentRecordsAsync(accountId, ids, cancellationToken), cancellationToken);

    private async Task<SyncFeedPage> ReadPageAsync(
        Guid accountId,
        SyncCursor after,
        int limit,
        CancellationToken cancellationToken)
    {
        var userId = await UserIdAsync(accountId, cancellationToken);
        var counter = await SyncJournalWriter.CounterAsync(context, userId, cancellationToken);
        // One row more than the page holds says whether more remain.
        var rows = await context.SyncChanges.AsNoTracking()
            .Where(row => row.UserId == userId && row.Sequence > after.AccountSequence)
            .OrderBy(row => row.Sequence)
            .Take(limit + 1)
            .Select(row => new JournalRow(row.Sequence, row.Resource, row.PublicId, row.Kind))
            .ToListAsync(cancellationToken);
        var rateRows = await context.SyncChanges.AsNoTracking()
            .Where(row => row.UserId == null && row.Resource == SyncResources.ExchangeRates &&
                          row.Sequence > after.RateSequence)
            .OrderBy(row => row.Sequence)
            .Take(limit + 1)
            .Select(row => new JournalRow(row.Sequence, row.Resource, row.PublicId, row.Kind))
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit || rateRows.Count > limit;
        rows = rows.Take(limit).ToList();
        rateRows = rateRows.Take(limit).ToList();

        var cursor = new SyncCursor(
            accountId,
            rows.Count > 0 ? rows[^1].Sequence : after.AccountSequence,
            rateRows.Count > 0 ? rateRows[^1].Sequence : after.RateSequence);

        return new SyncFeedPage(
            await ChangesAsync(userId, rows, cancellationToken),
            await RatesAsync(rateRows, cancellationToken),
            cursor,
            hasMore,
            after.AccountSequence < counter.RemovedThrough);
    }

    private async Task<IReadOnlyList<SyncRecordChange>> ReadCurrentRecordsAsync(
        Guid accountId,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        var userId = await UserIdAsync(accountId, cancellationToken);
        var asked = ids.Distinct().ToArray();
        var held = (await SyncResources.FindAsync(context, asked, cancellationToken))
            .Where(owner => owner.Value.UserId == userId)
            .ToDictionary(owner => owner.Key, owner => owner.Value.Resource);
        if (asked.Contains(accountId))
        {
            held[accountId] = SyncResources.Profile;
        }

        var versions = await SyncJournalWriter.CurrentVersionsAsync(context, userId, held.Keys, cancellationToken);
        var rows = held
            .Select(record => new JournalRow(
                versions.GetValueOrDefault(record.Key), record.Value, record.Key, SyncChangeKind.Upsert))
            .ToList();
        var found = (await ChangesAsync(userId, rows, cancellationToken))
            .Where(change => change.Kind == SyncChangeKind.Upsert)
            .ToDictionary(change => change.Id);

        // Each id as asked, a repeated one answered again.
        return ids
            .Select(id => found.TryGetValue(id, out var change)
                ? change
                : new SyncRecordChange(0, null, id, SyncChangeKind.Purge, 0, null))
            .ToList();
    }

    public async Task<(SyncCursor Cursor, long Sequence)> CurrentAsync(
        Guid accountId,
        CancellationToken cancellationToken) =>
        await ReadCurrentAsync(context, await UserIdAsync(accountId, cancellationToken), accountId, cancellationToken);

    /// <summary>
    ///     The cursor of <paramref name="userId" />'s account (whose profile has the public id
    ///     <paramref name="accountId" />) now: its counter's and the exchange rates' last sequences, and its account
    ///     sequence. Read before an archive is built, so a copy started from it takes in every later change.
    /// </summary>
    public static async Task<(SyncCursor Cursor, long Sequence)> ReadCurrentAsync(
        AppDbContext context,
        long userId,
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var account = await SyncJournalWriter.CounterAsync(context, userId, cancellationToken);
        var rates = await SyncJournalWriter.CounterAsync(context, null, cancellationToken);

        return (new SyncCursor(accountId, account.LastSequence, rates.LastSequence), account.LastSequence);
    }

    /// <summary>
    ///     Runs <paramref name="read" /> in one read-only snapshot (repeatable read): the counter's
    ///     <c>removed_through</c>, the journal rows and the records' bodies are all read as of one moment. Read order
    ///     invariant: a version label is never newer than its body, and a page is never missing a tombstone the
    ///     clean-up removed without being marked expired. The clean-up deletes purge rows and raises
    ///     <c>removed_through</c> in one transaction, so a snapshot sees both or neither; read apart, a clean-up committed
    ///     between the counter and the rows would drop tombstones from a page not marked expired. Inside a transaction
    ///     the caller holds, its snapshot is used. Sync runs on PostgreSQL only; SQLite would take its own (serializable)
    ///     transaction without the read-only mark.
    /// </summary>
    private async Task<T> InSnapshotAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is not null)
        {
            return await read();
        }

        await using var snapshot =
            await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        if (context.Database.IsNpgsql())
        {
            await context.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
        }

        var result = await read();
        await snapshot.CommitAsync(cancellationToken);

        return result;
    }

    private async Task<long> UserIdAsync(Guid accountId, CancellationToken cancellationToken) =>
        await context.UserProfiles
            .Where(profile => profile.PublicId == accountId)
            .Select(profile => (long?)profile.Id)
            .SingleOrDefaultAsync(cancellationToken) ??
        throw new InvalidOperationException($"No account has the profile {accountId}.");

    /// <summary>
    ///     The entry of each row, in the rows' order: an upsert carries its record, loaded now; an upsert whose record is
    ///     gone is answered as a purge, and a purge carries none.
    /// </summary>
    private async Task<IReadOnlyList<SyncRecordChange>> ChangesAsync(
        long userId,
        IReadOnlyList<JournalRow> rows,
        CancellationToken cancellationToken)
    {
        var records = new Dictionary<Guid, object>();
        foreach (var resource in rows.Where(row => row.Kind == SyncChangeKind.Upsert).GroupBy(row => row.Resource))
        {
            var ids = resource.Select(row => row.PublicId).ToArray();
            foreach (var record in await LoadAsync(resource.Key, userId, ids, cancellationToken))
            {
                records[PublicIdOf(record)] = record;
            }
        }

        var currencies = await context.Currencies.AsNoTracking()
            .ToDictionaryAsync(item => item.Id, item => item.Code, cancellationToken);
        var publicIds = await ReferencedPublicIdsAsync(records.Values, cancellationToken);

        return rows
            .Select(row => row.Kind == SyncChangeKind.Upsert && records.TryGetValue(row.PublicId, out var record)
                ? new SyncRecordChange(
                    row.Sequence, row.Resource, row.PublicId, SyncChangeKind.Upsert, row.Sequence,
                    Record(record, publicIds, currencies))
                : new SyncRecordChange(
                    row.Sequence, row.Resource, row.PublicId, SyncChangeKind.Purge, row.Sequence, null))
            .ToList();
    }

    private JsonObject Record(
        object record,
        IReadOnlyDictionary<(Type Type, long Id), Guid> publicIds,
        IReadOnlyDictionary<long, string> currencies)
    {
        if (record is Domain.Users.UserProfile profile)
        {
            return new JsonObject
            {
                ["displayName"] = profile.DisplayName,
                ["displayCurrency"] = currencies.GetValueOrDefault(profile.DisplayCurrencyId)
            };
        }

        var fields = writer.Write(
            record.GetType(),
            record,
            (type, id) => publicIds.TryGetValue((type, id), out var publicId) ? publicId : null,
            currencies,
            null);

        return JsonSerializer.SerializeToNode(fields, ArchiveRecordWriter.JsonOptions)!.AsObject();
    }

    /// <summary>The records of <paramref name="resource" /> under <paramref name="ids" /> the account holds.</summary>
    private Task<IReadOnlyList<object>> LoadAsync(
        string resource,
        long userId,
        Guid[] ids,
        CancellationToken cancellationToken) =>
        Loaders.TryGetValue(resource, out var load)
            ? load(context, userId, ids, cancellationToken)
            : throw new InvalidOperationException($"'{resource}' is not a sync resource.");

    /// <summary>
    ///     The public id of every record the <paramref name="records" />' foreign keys name, by type and numeric id: one
    ///     query per principal type. Currencies are written by code and numerically identified records by number.
    /// </summary>
    private async Task<IReadOnlyDictionary<(Type Type, long Id), Guid>> ReferencedPublicIdsAsync(
        IEnumerable<object> records,
        CancellationToken cancellationToken)
    {
        var referenced = new Dictionary<Type, HashSet<long>>();
        foreach (var record in records)
        {
            var entityType = context.Model.FindEntityType(record.GetType())!;
            foreach (var foreignKey in entityType.GetForeignKeys().Where(key => key.Properties.Count == 1))
            {
                var property = foreignKey.Properties[0];
                var principal = foreignKey.PrincipalEntityType.ClrType;
                if (property.PropertyInfo is null || !ArchiveRecordWriter.IsLong(property.ClrType) ||
                    principal == typeof(Currency) || ArchiveRecordWriter.NumericallyIdentified.Contains(principal) ||
                    !ArchivedTypes.Contains(principal) ||
                    property.PropertyInfo.GetValue(record) is not long id)
                {
                    continue;
                }

                if (!referenced.TryGetValue(principal, out var ids))
                {
                    referenced[principal] = ids = [];
                }

                ids.Add(id);
            }
        }

        var publicIds = new Dictionary<(Type Type, long Id), Guid>();
        foreach (var (type, ids) in referenced)
        {
            var found = await (Task<IReadOnlyList<KeyValuePair<long, Guid>>>)PublicIdsMethod
                .MakeGenericMethod(type)
                .Invoke(null, [context, ids.ToArray(), cancellationToken])!;
            foreach (var (id, publicId) in found)
            {
                publicIds[(type, id)] = publicId;
            }
        }

        return publicIds;
    }

    private static async Task<IReadOnlyList<KeyValuePair<long, Guid>>> PublicIdsAsync<T>(
        AppDbContext context,
        long[] ids,
        CancellationToken cancellationToken) where T : class =>
        (await context.Set<T>().AsNoTracking()
            .Where(item => ids.Contains(EF.Property<long>(item, "Id")))
            .Select(item => new { Id = EF.Property<long>(item, "Id"), PublicId = EF.Property<Guid>(item, "PublicId") })
            .ToListAsync(cancellationToken))
        .Select(item => KeyValuePair.Create(item.Id, item.PublicId))
        .ToList();

    /// <summary>The rates of <paramref name="rows" /> that are upserts of a rate still stored, in the rows' order.</summary>
    private async Task<IReadOnlyList<SyncRateChange>> RatesAsync(
        IReadOnlyList<JournalRow> rows,
        CancellationToken cancellationToken)
    {
        var keys = rows
            .Where(row => row.Kind == SyncChangeKind.Upsert)
            .Select(row => SyncRateKey.TryFromPublicId(row.PublicId, out var id) ? id : 0)
            .Where(id => id > 0)
            .ToList();
        if (keys.Count == 0)
        {
            return [];
        }

        var rates = await context.ExchangeRates.AsNoTracking()
            .Where(rate => keys.Contains(rate.Id))
            .Select(rate => new
            {
                rate.Id,
                Change = new SyncRateChange(
                    rate.BaseCurrency.Code, rate.QuoteCurrency.Code, rate.RateDate, rate.Source, rate.Rate)
            })
            .ToDictionaryAsync(rate => rate.Id, rate => rate.Change, cancellationToken);

        return keys.Where(rates.ContainsKey).Select(id => rates[id]).ToList();
    }

    private static Guid PublicIdOf(object record) =>
        (Guid)record.GetType().GetProperty("PublicId")!.GetValue(record)!;

    private static async Task<IReadOnlyList<object>> BoxAsync<TEntity>(
        IQueryable<TEntity> query,
        CancellationToken cancellationToken) where TEntity : class =>
        (await query.AsNoTracking().ToListAsync(cancellationToken)).Cast<object>().ToArray();

    /// <summary>A journal row as the feed reads it.</summary>
    private sealed record JournalRow(long Sequence, string Resource, Guid PublicId, SyncChangeKind Kind);
}
