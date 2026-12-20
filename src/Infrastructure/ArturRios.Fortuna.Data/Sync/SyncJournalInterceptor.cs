using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Domain.Cards;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Investments;
using ArturRios.Fortuna.Domain.Planning;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     Journals every change <c>SaveChanges</c> makes to a synced record, so no store has to know: the captured
///     changes are recorded by <see cref="SyncJournalWriter" /> in the save's own transaction (one is begun when none
///     is open), and their accounts' counters are locked before the save's first statement. A transaction started while
///     a request or a job names its account locks that counter first (the lock order). Every database call is a plain
///     command on the context's connection, never the context's query pipeline.
/// </summary>
internal sealed class SyncJournalInterceptor(SyncJournalWriter writer) : SaveChangesInterceptor, IDbTransactionInterceptor
{
    private const string UserId = "UserId";

    // A link of a many-to-many changes no row of its owner, yet changes the owner's record: it is the owner's upsert.
    private static readonly Dictionary<string, (string ForeignKey, Type Owner)> Links = new(StringComparer.Ordinal)
    {
        ["FinancialTransactionTag"] = ("FinancialTransactionId", typeof(FinancialTransaction)),
        ["BudgetCategory"] = ("BudgetId", typeof(Budget)),
        ["GoalAccount"] = ("GoalId", typeof(Goal)),
        ["GoalInvestment"] = ("GoalId", typeof(Goal))
    };

    // Records with no UserId of their own: their account is their parent's.
    private static readonly Dictionary<Type, (string ForeignKey, Type Parent)> OwnedThrough = new()
    {
        [typeof(CreditCardStatement)] = (nameof(CreditCardStatement.CreditCardId), typeof(CreditCard)),
        [typeof(InstallmentPlan)] = (nameof(InstallmentPlan.CreditCardId), typeof(CreditCard)),
        [typeof(InvestmentMovement)] = (nameof(InvestmentMovement.InvestmentId), typeof(Investment)),
        [typeof(InvestmentValuation)] = (nameof(InvestmentValuation.InvestmentId), typeof(Investment)),
        [typeof(Transfer)] = (nameof(Transfer.OutboundTransactionId), typeof(FinancialTransaction)),
        [typeof(Attachment)] = (nameof(Attachment.TransactionId), typeof(FinancialTransaction))
    };

    private static readonly ConcurrentDictionary<string, bool> CascadeReach = new(StringComparer.Ordinal);

    private readonly ConditionalWeakTable<DbContext, SaveState> saves = new();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await BeforeSaveAsync(eventData.Context, cancellationToken);

        return result;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        BeforeSaveAsync(eventData.Context, CancellationToken.None).GetAwaiter().GetResult();

        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        await AfterSaveAsync(eventData.Context, cancellationToken);

        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        AfterSaveAsync(eventData.Context, CancellationToken.None).GetAwaiter().GetResult();

        return result;
    }

    public override async Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default) => await AbandonAsync(eventData.Context);

    public override void SaveChangesFailed(DbContextErrorEventData eventData) =>
        AbandonAsync(eventData.Context).GetAwaiter().GetResult();

    public override async Task SaveChangesCanceledAsync(
        DbContextEventData eventData,
        CancellationToken cancellationToken = default) => await AbandonAsync(eventData.Context);

    public override void SaveChangesCanceled(DbContextEventData eventData) =>
        AbandonAsync(eventData.Context).GetAwaiter().GetResult();

    public async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        writer.Forget(result);
        await LockRequestAccountAsync(eventData.Context, result, cancellationToken);

        return result;
    }

    public DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result)
    {
        writer.Forget(result);
        LockRequestAccountAsync(eventData.Context, result, CancellationToken.None).GetAwaiter().GetResult();

        return result;
    }

    public Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        writer.Committed(transaction);

        return Task.CompletedTask;
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        writer.Committed(transaction);

    public Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        writer.Forget(transaction);

        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        writer.Forget(transaction);

    // A request's or a job's transaction takes its account's counter first, before its first row lock. EF has not set
    // the context's current transaction yet, so the lock goes on the one just started.
    // Every transaction the request opens takes it, on any context: code that opens a transaction on a second context
    // (an isolated one, a new scope's) while a transaction of the request holds the counter waits on that lock, which
    // its own request holds, and blocks on itself until the command times out. Work that must run beside the request's
    // transaction uses single statements with no transaction (as the receipt store does), or runs after it commits.
    private async Task LockRequestAccountAsync(
        DbContext? context,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        var request = writer.Requests.Current;
        if (context is null || request is null)
        {
            return;
        }

        if (request.UserId is { } userId)
        {
            await writer.LockAccountAsync(context, transaction, userId, cancellationToken);
        }
        else if (request.AccountId is { } accountId)
        {
            await writer.LockAccountAsync(context, transaction, accountId, cancellationToken);
        }
    }

    private async Task BeforeSaveAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context is null)
        {
            return;
        }

        saves.Remove(context);
        if (context.ChangeTracker.AutoDetectChangesEnabled)
        {
            context.ChangeTracker.DetectChanges();
        }

        var pending = context.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();
        if (pending.Count == 0)
        {
            return;
        }

        var reads = new SaveReads(context, pending);
        var changes = new List<Change>();
        foreach (var entry in pending)
        {
            Capture(entry, changes);
        }

        var cascading = pending
            .Where(entry => entry.State == EntityState.Deleted && CascadesToSynced(entry.Metadata))
            .ToList();
        if (changes.Count == 0 && cascading.Count == 0)
        {
            return;
        }

        IDbContextTransaction? own = null;
        try
        {
            if (context.Database.CurrentTransaction is null)
            {
                own = await context.Database.BeginTransactionAsync(cancellationToken);
            }

            var transaction = context.Database.CurrentTransaction!.GetDbTransaction();
            foreach (var change in changes)
            {
                await ResolveAsync(change, reads, transaction, cancellationToken);
            }

            foreach (var deleted in cascading)
            {
                await CaptureCascadesAsync(deleted, changes, reads, transaction, cancellationToken);
            }

            if (changes.Count == 0)
            {
                await EndAsync(own, commit: false);

                return;
            }

            // Before EF's first statement: a lone save holds no row lock yet, and the counters go in one order.
            foreach (var owner in changes.Where(change => !change.AfterSave && change.Owner is not null)
                         .Select(change => change.Owner!.Value).Distinct().Order())
            {
                await writer.EnsureLockedAsync(
                    context, transaction, owner, own is null, changes[0].Resource, cancellationToken);
            }

            saves.AddOrUpdate(context, new SaveState(changes, own));
        }
        catch
        {
            await EndAsync(own, commit: false);
            throw;
        }
    }

    private async Task AfterSaveAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context is null || !saves.TryGetValue(context, out var state))
        {
            return;
        }

        saves.Remove(context);
        try
        {
            var transaction = context.Database.CurrentTransaction!.GetDbTransaction();
            var reads = new SaveReads(context, []);
            foreach (var change in state.Changes.Where(change => change.AfterSave))
            {
                Complete(change);
                await ResolveAsync(change, reads, transaction, cancellationToken);
            }

            foreach (var account in state.Changes.Where(change => change.Owner is not null)
                         .GroupBy(change => change.Owner!.Value).OrderBy(group => group.Key))
            {
                // An account created by this save (a new profile) is locked now, which no other writer can contend.
                await writer.EnsureLockedAsync(context, transaction, account.Key, false, account.First().Resource,
                    cancellationToken);
                await writer.RecordAsync(context, account.Key, Entries(account), cancellationToken);
            }

            var rates = state.Changes.Where(change => change.Owner is null && change.IsRate).ToList();
            if (rates.Count > 0)
            {
                await writer.RecordAsync(context, null, Entries(rates), cancellationToken);
            }

            // What the request's natural keys superseded so far rides in the transaction that commits this write, so
            // an answer given later from the replay id (the crash rule) names them too.
            await writer.StoreSupersededAsync(context, transaction, cancellationToken);
            await EndAsync(state.Own, commit: true, cancellationToken);
        }
        catch
        {
            await EndAsync(state.Own, commit: false);
            throw;
        }
    }

    private async Task AbandonAsync(DbContext? context)
    {
        if (context is not null && saves.TryGetValue(context, out var state))
        {
            saves.Remove(context);
            await EndAsync(state.Own, commit: false);
        }
    }

    private static async Task EndAsync(
        IDbContextTransaction? own,
        bool commit,
        CancellationToken cancellationToken = default)
    {
        if (own is null)
        {
            return;
        }

        try
        {
            if (commit)
            {
                await own.CommitAsync(cancellationToken);
            }
            else
            {
                await own.RollbackAsync(CancellationToken.None);
            }
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private static List<SyncJournalEntry> Entries(IEnumerable<Change> changes) =>
        changes.Select(change => new SyncJournalEntry(change.Resource, change.PublicId, change.Kind)).ToList();

    private static void Capture(EntityEntry entry, List<Change> changes)
    {
        var type = entry.Metadata;
        var kind = entry.State == EntityState.Deleted ? SyncChangeKind.Purge : SyncChangeKind.Upsert;
        if (type.ClrType == typeof(ExchangeRate))
        {
            var rate = new Change(SyncResources.ExchangeRates, kind, entry) { IsRate = true };
            if (entry.State == EntityState.Added)
            {
                rate.AfterSave = true;
            }
            else
            {
                rate.PublicId = SyncRateKey.ToPublicId(Value<long>(entry, "Id"));
            }

            changes.Add(rate);

            return;
        }

        if (type.HasSharedClrType && Links.TryGetValue(type.Name, out var link))
        {
            var key = entry.Property(link.ForeignKey);
            // A link to a record added by this same save: the record's own change covers it.
            if (!key.IsTemporary && SyncResources.TryGet(link.Owner, out var owner))
            {
                changes.Add(new Change(owner.Name, SyncChangeKind.Upsert, entry)
                {
                    Link = (link.Owner, Value<long>(entry, link.ForeignKey))
                });
            }

            return;
        }

        if (!SyncResources.TryGet(type.ClrType, out var resource))
        {
            return;
        }

        if (type.ClrType == typeof(UserProfile) &&
            (entry.State == EntityState.Deleted ||
             (entry.State == EntityState.Modified &&
              !entry.Property(nameof(UserProfile.DisplayName)).IsModified &&
              !entry.Property(nameof(UserProfile.DisplayCurrencyId)).IsModified)))
        {
            // Erasure removes the account's journal whole; an e-mail address is not part of the profile record.
            return;
        }

        changes.Add(new Change(resource.Name, kind, entry) { PublicId = Value<Guid>(entry, "PublicId") });
    }

    // Values the save itself generates (a rate's id) are read once it is done.
    private static void Complete(Change change)
    {
        if (change.IsRate)
        {
            change.PublicId = SyncRateKey.ToPublicId(Value<long>(change.Entry, "Id"));
        }
    }

    private static async Task ResolveAsync(
        Change change,
        SaveReads reads,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (change.IsRate)
        {
            return;
        }

        if (change.Link is { } link)
        {
            var (publicId, owner) = await reads.RecordAsync(link.Type, link.Id, transaction, cancellationToken);
            change.PublicId = publicId;
            change.Owner = owner;

            return;
        }

        var resolved = await OwnerAsync(change.Entry, reads, transaction, cancellationToken);
        change.AfterSave = resolved is null;
        change.Owner = resolved;
    }

    // The account that owns an entry's record; null while the save has yet to generate it (a profile or a record
    // added with its new owner).
    private static async Task<long?> OwnerAsync(
        EntityEntry entry,
        SaveReads reads,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        var type = entry.Metadata.ClrType;
        if (type == typeof(UserProfile))
        {
            return entry.Property("Id").IsTemporary ? null : Value<long>(entry, "Id");
        }

        if (entry.Metadata.FindProperty(UserId) is not null)
        {
            return entry.Property(UserId).IsTemporary ? null : Value<long>(entry, UserId);
        }

        if (!OwnedThrough.TryGetValue(type, out var parent))
        {
            return null;
        }

        var key = entry.Property(parent.ForeignKey);
        if (key.IsTemporary)
        {
            var target = entry.References
                .FirstOrDefault(reference => reference.Metadata is INavigation navigation &&
                                             navigation.ForeignKey.Properties.Any(property =>
                                                 property.Name == parent.ForeignKey))
                ?.TargetEntry;

            return target is null ? null : await OwnerAsync(target, reads, transaction, cancellationToken);
        }

        var id = Value<long>(entry, parent.ForeignKey);
        if (reads.Tracked(parent.Parent, id) is { } tracked)
        {
            return await OwnerAsync(tracked, reads, transaction, cancellationToken);
        }

        return (await reads.RecordAsync(parent.Parent, id, transaction, cancellationToken)).Owner;
    }

    // Rows the database deletes by cascade were never loaded: their ids are read before EF's delete, and each synced
    // one becomes a purge of the deleted record's account.
    private static async Task CaptureCascadesAsync(
        EntityEntry deleted,
        List<Change> changes,
        SaveReads reads,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (!HasLongId(deleted.Metadata))
        {
            return;
        }

        var owner = changes.FirstOrDefault(change => change.Entry == deleted)?.Owner;
        var visited = new HashSet<(Type, long)>();
        var principals = new Queue<(IEntityType Type, long[] Ids)>();
        principals.Enqueue((deleted.Metadata, [Value<long>(deleted, "Id")]));
        while (principals.TryDequeue(out var principal))
        {
            foreach (var foreignKey in principal.Type.GetReferencingForeignKeys()
                         .Where(item => item.DeleteBehavior == DeleteBehavior.Cascade && HasLongId(item.DeclaringEntityType)))
            {
                var dependent = foreignKey.DeclaringEntityType;
                var synced = SyncResources.TryGet(dependent.ClrType, out var resource);
                var rows = await reads.DependentsAsync(foreignKey, principal.Ids, synced, transaction, cancellationToken);
                var next = new List<long>();
                foreach (var row in rows.Where(row => visited.Add((dependent.ClrType, row.Id))))
                {
                    next.Add(row.Id);
                    var rowOwner = row.Owner ?? owner;
                    if (synced && row.PublicId is { } publicId && rowOwner is not null)
                    {
                        changes.Add(new Change(resource.Name, SyncChangeKind.Purge, deleted)
                        {
                            PublicId = publicId,
                            Owner = rowOwner
                        });
                    }
                }

                if (next.Count > 0)
                {
                    principals.Enqueue((dependent, next.ToArray()));
                }
            }
        }
    }

    private static bool CascadesToSynced(IEntityType type) =>
        CascadeReach.GetOrAdd(type.Name, _ => HasLongId(type) && Reaches(type, []));

    private static bool Reaches(IEntityType type, HashSet<string> seen) =>
        seen.Add(type.Name) &&
        type.GetReferencingForeignKeys()
            .Where(foreignKey => foreignKey.DeleteBehavior == DeleteBehavior.Cascade &&
                                 HasLongId(foreignKey.DeclaringEntityType))
            .Any(foreignKey => SyncResources.TryGet(foreignKey.DeclaringEntityType.ClrType, out _) ||
                               Reaches(foreignKey.DeclaringEntityType, seen));

    private static bool HasLongId(IEntityType type) =>
        type.FindPrimaryKey() is { Properties: [{ Name: "Id", ClrType: var clr }] } && clr == typeof(long);

    private static T Value<T>(EntityEntry entry, string property)
    {
        var value = entry.Property(property);

        return (T)(entry.State == EntityState.Deleted ? value.OriginalValue : value.CurrentValue)!;
    }

    private sealed class Change(string resource, SyncChangeKind kind, EntityEntry entry)
    {
        public string Resource { get; } = resource;
        public SyncChangeKind Kind { get; } = kind;
        public EntityEntry Entry { get; } = entry;
        public Guid PublicId { get; set; }
        public long? Owner { get; set; }
        public bool AfterSave { get; set; }
        public bool IsRate { get; init; }
        public (Type Type, long Id)? Link { get; init; }
    }

    private sealed record SaveState(List<Change> Changes, IDbContextTransaction? Own);

    private sealed record DependentRow(long Id, Guid? PublicId, long? Owner);

    /// <summary>The tracked entries of one save by key, and the plain reads it makes (no row lock).</summary>
    private sealed class SaveReads(DbContext context, IReadOnlyCollection<EntityEntry> entries)
    {
        private readonly Dictionary<(Type, long), (Guid PublicId, long? Owner)> records = [];
        private Dictionary<(Type, long), EntityEntry>? tracked;

        public EntityEntry? Tracked(Type type, long id)
        {
            tracked ??= context.ChangeTracker.Entries()
                .Concat(entries)
                .Where(entry => !entry.Metadata.HasSharedClrType && HasLongId(entry.Metadata) &&
                                !entry.Property("Id").IsTemporary)
                .DistinctBy(entry => (entry.Metadata.ClrType, Value<long>(entry, "Id")))
                .ToDictionary(entry => (entry.Metadata.ClrType, Value<long>(entry, "Id")));

            return tracked.GetValueOrDefault((type, id));
        }

        public async Task<(Guid PublicId, long? Owner)> RecordAsync(
            Type type,
            long id,
            DbTransaction transaction,
            CancellationToken cancellationToken)
        {
            if (records.TryGetValue((type, id), out var known))
            {
                return known;
            }

            if (Tracked(type, id) is { } entry)
            {
                return records[(type, id)] = (Value<Guid>(entry, "PublicId"), Value<long>(entry, UserId));
            }

            var entityType = context.Model.FindEntityType(type)!;
            await using var command = Command(
                transaction,
                $"SELECT public_id, user_id FROM {Table(entityType)} WHERE id = @id");
            Parameter(command, "id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var read = await reader.ReadAsync(cancellationToken)
                ? (reader.GetGuid(0), reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1))
                : (Guid.Empty, null);

            return records[(type, id)] = read;
        }

        public async Task<IReadOnlyList<DependentRow>> DependentsAsync(
            IForeignKey foreignKey,
            long[] principalIds,
            bool synced,
            DbTransaction transaction,
            CancellationToken cancellationToken)
        {
            var dependent = foreignKey.DeclaringEntityType;
            var table = StoreObjectIdentifier.Table(dependent.GetTableName()!, dependent.GetSchema());
            var column = foreignKey.Properties[0].GetColumnName(table);
            var publicId = synced ? "public_id" : "NULL::uuid";
            var owner = dependent.FindProperty(UserId) is { } user ? user.GetColumnName(table) : "NULL::bigint";
            await using var command = Command(
                transaction,
                $"SELECT id, {publicId}, {owner} FROM {Table(dependent)} WHERE \"{column}\" = ANY(@ids)");
            Parameter(command, "ids", principalIds);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<DependentRow>();
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new DependentRow(
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2)));
            }

            return rows;
        }

        private static string Table(IEntityType type) =>
            type.GetSchema() is { } schema ? $"\"{schema}\".\"{type.GetTableName()}\"" : $"\"{type.GetTableName()}\"";

        private DbCommand Command(DbTransaction transaction, string sql)
        {
            var command = context.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;

            return command;
        }

        private static void Parameter(DbCommand command, string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }
}
