using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>One change the journal records: the record's resource, its public id and what happened to it.</summary>
public sealed record SyncJournalEntry(string Resource, Guid PublicId, SyncChangeKind Kind);

/// <summary>
///     A journal counter: the last sequence it handed out, and the highest sequence of a tombstone already removed (a
///     cursor below it has expired).
/// </summary>
public readonly record struct SyncCounter(long LastSequence, long RemovedThrough);

/// <summary>
///     Writes the sync journal (PostgreSQL only): hands out an account's sequences from its <c>sync_account</c> row and
///     keeps one <c>sync_change</c> row per record at its latest change. Every statement is a plain
///     <see cref="DbCommand" /> on the context's connection, inside the transaction of the change it records.
///     <para>
///         <see cref="LockAccountAsync(DbContext, DbTransaction, long?, CancellationToken)" /> is the one lock helper of
///         the lock order: a transaction that writes an account's synced records takes its counter's row lock first,
///         before any other row lock, so two writers of one account queue on the counter instead of deadlocking on the
///         rows behind it.
///     </para>
/// </summary>
public sealed class SyncJournalWriter
{
    private static readonly string Accounts = $"{AppDbContext.Schema}.sync_account";
    private static readonly string Changes = $"{AppDbContext.Schema}.sync_change";
    private static readonly string Users = $"{AppDbContext.Schema}.\"user\"";
    private static readonly string SupersededIds = $"{AppDbContext.Schema}.sync_superseded";

    private readonly SyncOptions options;
    private readonly ISyncRequestAccessor requests;
    private readonly TimeProvider time;
    private readonly ILogger? logger;
    private readonly ConditionalWeakTable<DbTransaction, TransactionLocks> locks = new();
    private long lateLocks;

    public SyncJournalWriter(
        SyncOptions options,
        ISyncRequestAccessor requests,
        TimeProvider time,
        ILogger<SyncJournalWriter>? logger = null)
    {
        this.options = options;
        this.requests = requests;
        this.time = time;
        this.logger = logger;
        Interceptor = new SyncJournalInterceptor(this);
    }

    public bool Enabled => options.Enabled;

    /// <summary>
    ///     How many times a counter was found not yet locked in a transaction already under way, and locked there,
    ///     late: a writer that skipped the lock order. It should stay 0.
    /// </summary>
    public long LateLocks => Interlocked.Read(ref lateLocks);

    internal ISyncRequestAccessor Requests => requests;

    internal SyncJournalInterceptor Interceptor { get; }

    /// <summary>
    ///     Locks <paramref name="userId" />'s counter on <paramref name="transaction" />, creating it if missing. A
    ///     second call in one transaction issues nothing; a null user (no owner) locks nothing.
    /// </summary>
    public async Task LockAccountAsync(
        DbContext context,
        DbTransaction transaction,
        long? userId,
        CancellationToken cancellationToken)
    {
        if (userId is not { } user)
        {
            return;
        }

        var held = locks.GetOrCreateValue(transaction);
        if (held.Users.Contains(user))
        {
            return;
        }

        await using (var command = Command(
                         context,
                         transaction,
                         $"INSERT INTO {Accounts} (user_id, last_sequence, removed_through) VALUES (@user, 0, 0) " +
                         $"ON CONFLICT (user_id) DO NOTHING; SELECT id FROM {Accounts} WHERE user_id = @user FOR UPDATE"))
        {
            Parameter(command, "user", user, DbType.Int64);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        held.Users.Add(user);
    }

    /// <summary>Locks the counter of the account whose profile has the public id <paramref name="accountId" />.</summary>
    public async Task LockAccountAsync(
        DbContext context,
        DbTransaction transaction,
        Guid accountId,
        CancellationToken cancellationToken)
    {
        await LockAccountAsync(
            context, transaction, await UserOfAsync(context, transaction, accountId, cancellationToken),
            cancellationToken);
    }

    // The user id of the request's account (a job's user, or the acting profile's), null when it names none.
    private async Task<long?> RequestUserAsync(
        DbContext context,
        DbTransaction transaction,
        SyncRequest request,
        CancellationToken cancellationToken) =>
        request.UserId ?? (request.AccountId is { } accountId
            ? await UserOfAsync(context, transaction, accountId, cancellationToken)
            : null);

    // The user id of the account whose profile has the public id, read once per transaction; null without a profile.
    private async Task<long?> UserOfAsync(
        DbContext context,
        DbTransaction transaction,
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var held = locks.GetOrCreateValue(transaction);
        if (!held.Accounts.TryGetValue(accountId, out var userId))
        {
            await using var command = Command(context, transaction, $"SELECT id FROM {Users} WHERE public_id = @account");
            Parameter(command, "account", accountId, DbType.Guid);
            userId = await command.ExecuteScalarAsync(cancellationToken) is long found ? found : null;
            held.Accounts[accountId] = userId;
        }

        return userId;
    }

    /// <summary>
    ///     Records <paramref name="entries" /> of <paramref name="userId" />'s account (null: the exchange rates) on the
    ///     context's current transaction: one sequence each, one row per record (a purge wins over an upsert of the same
    ///     record), the request's replay id and expectation, and each version reported to the request.
    /// </summary>
    public async Task RecordAsync(
        DbContext context,
        long? userId,
        IReadOnlyCollection<SyncJournalEntry> entries,
        CancellationToken cancellationToken)
    {
        var records = Distinct(entries);
        if (records.Count == 0)
        {
            return;
        }

        var transaction = context.Database.CurrentTransaction?.GetDbTransaction() ??
                          throw new InvalidOperationException(
                              "The sync journal is written in the transaction of the change it records.");
        if (userId is { } owner)
        {
            await EnsureLockedAsync(context, transaction, owner, true, records[0].Resource, cancellationToken);
        }

        var request = requests.Current;
        if (userId is { } account)
        {
            await CheckExpectationAsync(context, transaction, account, request, cancellationToken);
        }

        var last = await TakeSequencesAsync(context, transaction, userId, records.Count, cancellationToken);
        var first = last - records.Count + 1;
        await using (var command = Command(
                         context,
                         transaction,
                         $"INSERT INTO {Changes} (user_id, resource, public_id, sequence, kind, replay_id, changed_at) " +
                         "SELECT @user, item.resource, item.public_id, item.sequence, item.kind, @replay, @changed " +
                         "FROM unnest(@resources, @ids, @sequences, @kinds) AS item(resource, public_id, sequence, kind) " +
                         "ON CONFLICT (user_id, resource, public_id) DO UPDATE SET sequence = EXCLUDED.sequence, " +
                         "kind = EXCLUDED.kind, replay_id = EXCLUDED.replay_id, changed_at = EXCLUDED.changed_at"))
        {
            Parameter(command, "user", userId, DbType.Int64);
            Parameter(command, "replay", request?.ReplayId, DbType.String);
            Parameter(command, "changed", time.GetUtcNow(), DbType.DateTimeOffset);
            Parameter(command, "resources", records.Select(record => record.Resource).ToArray());
            Parameter(command, "ids", records.Select(record => record.PublicId).ToArray());
            Parameter(command, "sequences", records.Select((_, index) => first + index).ToArray());
            Parameter(command, "kinds", records.Select(record => (short)record.Kind).ToArray());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // An account's records and sequences only: exchange rates are the instance's, on a counter of their own, and
        // no record of the request's account.
        if (userId is not null && request is not null)
        {
            for (var index = 0; index < records.Count; index++)
            {
                request.Recorded(records[index].PublicId, first + index, records[index].Kind);
            }

            request.Sequenced(first, last);
        }
    }

    /// <summary>
    ///     Checks the request's <see cref="SyncRequest.Expected" /> version under <paramref name="userId" />'s counter
    ///     lock, once per transaction, whatever records the transaction journals: a route's <c>{id}</c> can name a
    ///     record its write never journals (a category's reassignment, a transaction's attachment, an investment's
    ///     movement), and a write that lands on that record after the precondition filter must still refuse this one.
    ///     Skipped once the request itself journaled the record (an earlier transaction of it moved the version), and
    ///     for another account's rows in the transaction: only the request's own account holds the record, so a check
    ///     there must not stand for it. Once per account and transaction when the request names no account.
    /// </summary>
    private async Task CheckExpectationAsync(
        DbContext context,
        DbTransaction transaction,
        long userId,
        SyncRequest? request,
        CancellationToken cancellationToken)
    {
        if (request is not { Expected: { } expected } || request.Wrote(expected.PublicId))
        {
            return;
        }

        if (await RequestUserAsync(context, transaction, request, cancellationToken) is { } own && own != userId)
        {
            return;
        }

        var held = locks.GetOrCreateValue(transaction);
        if (held.ExpectationChecked.Contains(userId))
        {
            return;
        }

        var current = await CurrentVersionAsync(context, userId, expected.PublicId, cancellationToken);
        if (current > expected.BaseVersion)
        {
            throw new SyncVersionMismatchException(expected.PublicId, current);
        }

        held.ExpectationChecked.Add(userId);
        request.ExpectationVerified = true;
    }

    /// <summary>
    ///     Stores <paramref name="mappings" /> (device id → server id) of the replay <paramref name="replayId" /> of
    ///     <paramref name="userId" />'s account on the context's current transaction, so they commit or roll back with
    ///     the write that superseded them; a mapping the replay already stored is kept as it is.
    /// </summary>
    public async Task RecordSupersededAsync(
        DbContext context,
        long userId,
        string replayId,
        IReadOnlyDictionary<Guid, Guid> mappings,
        CancellationToken cancellationToken)
    {
        if (mappings.Count == 0)
        {
            return;
        }

        var transaction = context.Database.CurrentTransaction?.GetDbTransaction() ??
                          throw new InvalidOperationException(
                              "Superseded ids are stored in the transaction of the write that superseded them.");
        await using var command = Command(
            context,
            transaction,
            $"INSERT INTO {SupersededIds} (user_id, replay_id, device_id, server_id, created_at) " +
            "SELECT @user, @replay, item.device_id, item.server_id, @created " +
            "FROM unnest(@devices, @servers) AS item(device_id, server_id) " +
            "ON CONFLICT (user_id, replay_id, device_id) DO NOTHING");
        Parameter(command, "user", userId, DbType.Int64);
        Parameter(command, "replay", replayId, DbType.String);
        Parameter(command, "created", time.GetUtcNow(), DbType.DateTimeOffset);
        Parameter(command, "devices", mappings.Keys.ToArray());
        Parameter(command, "servers", mappings.Values.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    ///     Stores, on <paramref name="transaction" />, the request's superseded mappings that neither a committed
    ///     transaction of it nor this one stored yet, when it carries a replay id. They count as stored once this
    ///     transaction commits (<see cref="Committed" />); a rollback takes them away, so a retry stores them again.
    /// </summary>
    internal async Task StoreSupersededAsync(
        DbContext context,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (requests.Current is not { ReplayId: { } replayId } request || request.AssignedIds.Superseded.Count == 0)
        {
            return;
        }

        var held = locks.GetOrCreateValue(transaction);
        var pending = request.AssignedIds.Superseded
            .Where(mapping => !request.StoredSuperseded.Contains(mapping.Key) && !held.Superseded.Contains(mapping.Key))
            .ToDictionary(mapping => mapping.Key, mapping => mapping.Value);
        if (pending.Count == 0)
        {
            return;
        }

        if (await RequestUserAsync(context, transaction, request, cancellationToken) is not { } user)
        {
            return;
        }

        await RecordSupersededAsync(context, user, replayId, pending, cancellationToken);
        held.Superseded.UnionWith(pending.Keys);
    }

    /// <summary>
    ///     Stores, in a transaction of their own, the request's superseded mappings no write of it stored: a request
    ///     that supersedes without writing (a resend whose records all exist) has no write transaction to carry them.
    ///     Called before the answer starts; nothing when every mapping is stored or the request has no replay id. When the
    ///     request wrote nothing, a crash before it leaves nothing applied, so the replay supersedes again.
    ///     Known gap: materialization commits each occurrence on its own, and an occurrence found by rule and date after
    ///     the run's last write is superseded too late for any write to carry it. Its mapping is stored here, after that
    ///     commit, so a crash between the two commits leaves the occurrences applied and that mapping unstored: an answer
    ///     given by the crash rule then misses it.
    /// </summary>
    public async Task StoreUnstoredSupersededAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (requests.Current is not { ReplayId: not null } request ||
            request.AssignedIds.Superseded.Keys.All(request.StoredSuperseded.Contains))
        {
            return;
        }

        await using var own = await context.Database.BeginTransactionAsync(cancellationToken);
        var transaction = own.GetDbTransaction();
        await StoreSupersededAsync(context, transaction, cancellationToken);
        await own.CommitAsync(cancellationToken);
        // The interceptor reports the commit too, when it is installed; a second report finds nothing held.
        Committed(transaction);
    }

    /// <summary>
    ///     <paramref name="transaction" /> committed: the mappings it stored count as stored for the request, and what
    ///     it held is forgotten.
    /// </summary>
    internal void Committed(DbTransaction transaction)
    {
        if (locks.TryGetValue(transaction, out var held) && held.Superseded.Count > 0)
        {
            requests.Current?.SupersededStored(held.Superseded);
        }

        Forget(transaction);
    }

    /// <summary>The exchange rates' last sequence (the counter with no user), 0 before the first rate is journaled.</summary>
    public async Task<long> RateSequenceAsync(DbContext context, CancellationToken cancellationToken) =>
        (await CounterAsync(context, null, cancellationToken)).LastSequence;

    /// <summary>
    ///     <paramref name="userId" />'s counter (null: the exchange rates'), read without locking it; zeros before its
    ///     first change.
    /// </summary>
    public static Task<SyncCounter> CounterAsync(DbContext context, long? userId, CancellationToken cancellationToken) =>
        QueryAsync(
            context,
            $"SELECT last_sequence, removed_through FROM {Accounts} WHERE " +
            (userId is null ? "user_id IS NULL" : "user_id = @user"),
            command =>
            {
                if (userId is { } user)
                {
                    Parameter(command, "user", user, DbType.Int64);
                }
            },
            async reader => await reader.ReadAsync(cancellationToken)
                ? new SyncCounter(reader.GetInt64(0), reader.GetInt64(1))
                : new SyncCounter(0, 0),
            cancellationToken);

    /// <summary>The record's version: its journal row's sequence, 0 when it has none (never journaled).</summary>
    public async Task<long> CurrentVersionAsync(
        DbContext context,
        long userId,
        Guid publicId,
        CancellationToken cancellationToken) =>
        (await CurrentVersionsAsync(context, userId, [publicId], cancellationToken)).GetValueOrDefault(publicId);

    /// <summary>
    ///     The version of each of <paramref name="publicIds" /> that has a journal row in <paramref name="userId" />'s
    ///     account; an id without one (never journaled, or another account's) is absent, its version 0.
    /// </summary>
    public static Task<IReadOnlyDictionary<Guid, long>> CurrentVersionsAsync(
        DbContext context,
        long userId,
        IReadOnlyCollection<Guid> publicIds,
        CancellationToken cancellationToken) =>
        QueryAsync<IReadOnlyDictionary<Guid, long>>(
            context,
            $"SELECT public_id, max(sequence) FROM {Changes} WHERE user_id = @user AND public_id = ANY(@ids) " +
            "GROUP BY public_id",
            command =>
            {
                Parameter(command, "user", userId, DbType.Int64);
                Parameter(command, "ids", publicIds.Distinct().ToArray());
            },
            async reader =>
            {
                var versions = new Dictionary<Guid, long>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    versions[reader.GetGuid(0)] = reader.GetInt64(1);
                }

                return versions;
            },
            cancellationToken);

    // One statement read on the context's connection (opened for the read when closed), in its transaction if one is
    // open.
    private static async Task<T> QueryAsync<T>(
        DbContext context,
        string sql,
        Action<DbCommand> parameters,
        Func<DbDataReader, Task<T>> read,
        CancellationToken cancellationToken)
    {
        var database = context.Database;
        var opened = database.GetDbConnection().State != ConnectionState.Open;
        if (opened)
        {
            await database.OpenConnectionAsync(cancellationToken);
        }

        try
        {
            await using var command = Command(context, database.CurrentTransaction?.GetDbTransaction(), sql);
            parameters(command);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            return await read(reader);
        }
        finally
        {
            if (opened)
            {
                await database.CloseConnectionAsync();
            }
        }
    }

    /// <summary>
    ///     Forgets what <paramref name="transaction" /> held: a provider reuses its transaction objects (Npgsql keeps one
    ///     per connection), so a new transaction may be the same object as an ended one.
    /// </summary>
    internal void Forget(DbTransaction transaction) => locks.Remove(transaction);

    internal bool IsLocked(DbTransaction transaction, long userId) =>
        locks.TryGetValue(transaction, out var held) && held.Users.Contains(userId);

    /// <summary>
    ///     Locks the counter unless the transaction holds it already; <paramref name="late" /> says the transaction was
    ///     already under way (it may hold other row locks): that is counted and logged.
    /// </summary>
    internal async Task EnsureLockedAsync(
        DbContext context,
        DbTransaction transaction,
        long userId,
        bool late,
        string firstWriter,
        CancellationToken cancellationToken)
    {
        if (IsLocked(transaction, userId))
        {
            return;
        }

        if (late)
        {
            Interlocked.Increment(ref lateLocks);
            logger?.LogWarning(
                "The journal counter of user {UserId} was locked late, in a transaction already under way " +
                "(first written: {FirstWriter}); its writer should take it when the transaction starts",
                userId,
                firstWriter);
        }

        await LockAccountAsync(context, transaction, userId, cancellationToken);
    }

    private static async Task<long> TakeSequencesAsync(
        DbContext context,
        DbTransaction transaction,
        long? userId,
        int count,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            context,
            transaction,
            $"INSERT INTO {Accounts} AS account (user_id, last_sequence, removed_through) VALUES (@user, @count, 0) " +
            "ON CONFLICT (user_id) DO UPDATE SET last_sequence = account.last_sequence + EXCLUDED.last_sequence " +
            "RETURNING last_sequence");
        Parameter(command, "user", userId, DbType.Int64);
        Parameter(command, "count", (long)count, DbType.Int64);

        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static List<SyncJournalEntry> Distinct(IReadOnlyCollection<SyncJournalEntry> entries) =>
        entries
            .GroupBy(entry => (entry.Resource, entry.PublicId))
            .Select(group => group.FirstOrDefault(entry => entry.Kind == SyncChangeKind.Purge) ?? group.First())
            .ToList();

    private static DbCommand Command(DbContext context, DbTransaction? transaction, string sql)
    {
        var command = context.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;

        return command;
    }

    private static void Parameter(DbCommand command, string name, object? value, DbType? type = null)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (type is { } dbType)
        {
            parameter.DbType = dbType;
        }

        command.Parameters.Add(parameter);
    }

    private sealed class TransactionLocks
    {
        public HashSet<long> Users { get; } = [];
        public Dictionary<Guid, long?> Accounts { get; } = [];

        /// <summary>The accounts under whose counter lock this transaction checked the request's expected version.</summary>
        public HashSet<long> ExpectationChecked { get; } = [];

        /// <summary>The device ids whose superseded mappings this transaction stored.</summary>
        public HashSet<Guid> Superseded { get; } = [];
    }
}
