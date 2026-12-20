using System.Data;
using System.Data.Common;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     Keeps replay receipts in <c>replay_receipt</c>, one per account and replay id (PostgreSQL only: receipts exist
///     with sync on). Every call works on an isolated context of its own, with single statements and no transaction, so
///     a claim never takes part in the request's own transactions, nor waits on its account's counter lock.
/// </summary>
public sealed class EfReplayReceiptStore(AppDbContext context, SyncJournalWriter journal) : IReplayReceiptStore
{
    // A claim found released between the insert and the read is claimed again, a few times at most.
    private const int ClaimAttempts = 3;

    private static readonly string Receipts = $"{AppDbContext.Schema}.replay_receipt";

    public async Task<ReplayClaim> ClaimAsync(
        Guid accountId,
        string replayId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var isolated = context.CreateIsolatedContext();
        var userId = await UserOfAsync(isolated, accountId, cancellationToken);
        // As stored (PostgreSQL keeps microseconds), so the claim time names this claim in later statements.
        now = Stored(now);
        for (var attempt = 0; attempt < ClaimAttempts; attempt++)
        {
            // One statement: a new claim, or a stale one taken over. Two deliveries taking over one claim queue on its
            // row, and the second finds it young again.
            var claimed = await ExecuteAsync(
                isolated,
                $"INSERT INTO {Receipts} AS receipt (user_id, replay_id, created_at) VALUES (@user, @replay, @now) " +
                "ON CONFLICT (user_id, replay_id) DO UPDATE SET created_at = EXCLUDED.created_at " +
                "WHERE receipt.status IS NULL AND receipt.created_at <= @stale",
                command =>
                {
                    Parameter(command, "user", userId, DbType.Int64);
                    Parameter(command, "replay", replayId, DbType.String);
                    Parameter(command, "now", now, DbType.DateTimeOffset);
                    Parameter(command, "stale", now - ReplayReceipts.ClaimTimeout, DbType.DateTimeOffset);
                },
                cancellationToken);
            if (claimed > 0)
            {
                return new ReplayClaim(ReplayClaimOutcome.Claimed, null) { ClaimedAt = now };
            }

            var receipt = await isolated.ReplayReceipts.AsNoTracking()
                .Where(item => item.UserId == userId && item.ReplayId == replayId)
                .Select(item => new { item.Status, item.HeadersJson, item.Body })
                .SingleOrDefaultAsync(cancellationToken);
            if (receipt is null)
            {
                continue;
            }

            return receipt.Status is { } status
                ? new ReplayClaim(ReplayClaimOutcome.Answered, new StoredReplay(status, Headers(receipt.HeadersJson),
                    receipt.Body ?? []))
                : new ReplayClaim(ReplayClaimOutcome.InProgress, null);
        }

        return new ReplayClaim(ReplayClaimOutcome.InProgress, null);
    }

    public async Task<SyncVersions> AppliedAsync(
        Guid accountId,
        string replayId,
        IReadOnlyCollection<Guid> assignedIds,
        CancellationToken cancellationToken)
    {
        await using var isolated = context.CreateIsolatedContext();
        var userId = await UserOfAsync(isolated, accountId, cancellationToken);
        var rows = await isolated.SyncChanges.AsNoTracking()
            .Where(item => item.UserId == userId && item.ReplayId == replayId)
            .OrderBy(item => item.Sequence)
            .Select(item => new { item.PublicId, item.Sequence, item.Kind })
            .ToListAsync(cancellationToken);
        var superseded = await isolated.SyncSuperseded.AsNoTracking()
            .Where(item => item.UserId == userId && item.ReplayId == replayId)
            .ToDictionaryAsync(item => item.DeviceId, item => item.ServerId, cancellationToken);

        if (rows.Count == 0 && superseded.Count == 0)
        {
            return new SyncVersions(new Dictionary<Guid, long>(), [], superseded);
        }

        var versions = new Dictionary<Guid, long>();
        var purged = new List<Guid>();
        foreach (var row in rows)
        {
            if (row.Kind == SyncChangeKind.Upsert)
            {
                versions[row.PublicId] = row.Sequence;
            }
            else
            {
                purged.Add(row.PublicId);
            }
        }

        // A record the replay made under an assigned id whose row a later write took (changed or removed it since): it
        // is named as it is now, or the device's settle would drop an id the server still holds (FR-SY-14).
        var moved = assignedIds
            .Where(id => !versions.ContainsKey(id) && !purged.Contains(id) && !superseded.ContainsKey(id))
            .Distinct()
            .ToArray();
        var movedAdded = false;
        var observed = new List<Guid>();
        if (moved.Length > 0)
        {
            var current = await isolated.SyncChanges.AsNoTracking()
                .Where(item => item.UserId == userId && moved.Contains(item.PublicId))
                .OrderBy(item => item.Sequence)
                .Select(item => new { item.PublicId, item.Sequence, item.Kind })
                .ToListAsync(cancellationToken);
            foreach (var row in current)
            {
                movedAdded = true;
                if (row.Kind == SyncChangeKind.Upsert)
                {
                    versions[row.PublicId] = row.Sequence;
                    observed.Add(row.PublicId);
                }
                else
                {
                    purged.Add(row.PublicId);
                }
            }
        }

        // A superseding record the replay did not change is named at its current version, read as every write reads it.
        foreach (var server in superseded.Values.Distinct().Where(server => !versions.ContainsKey(server)))
        {
            versions[server] = await journal.CurrentVersionAsync(isolated, userId, server, cancellationToken);
            observed.Add(server);
        }

        // The range names the replay's rows only when they are one unbroken run and every record is among them: a row a
        // later write took leaves a gap (another writer's rows may lie in it), and a moved record is outside it (R36).
        var contiguous = rows.Count > 0 && rows[^1].Sequence - rows[0].Sequence + 1 == rows.Count;

        return new SyncVersions(versions, purged, superseded)
        {
            Range = contiguous && !movedAdded ? new SyncRange(rows[0].Sequence - 1, rows[^1].Sequence) : null,
            Observed = observed
        };
    }

    public async Task CompleteAsync(
        Guid accountId,
        string replayId,
        StoredReplay answer,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var isolated = context.CreateIsolatedContext();
        var userId = await UserOfAsync(isolated, accountId, cancellationToken);
        // The claim may be gone (released by a stale delivery's failure): the answer is kept all the same. A receipt
        // another delivery completed first keeps its answer.
        await ExecuteAsync(
            isolated,
            $"INSERT INTO {Receipts} AS receipt (user_id, replay_id, status, headers_json, body, created_at, completed_at) " +
            "VALUES (@user, @replay, @status, CAST(@headers AS jsonb), @body, @now, @now) " +
            "ON CONFLICT (user_id, replay_id) DO UPDATE SET status = EXCLUDED.status, " +
            "headers_json = EXCLUDED.headers_json, body = EXCLUDED.body, completed_at = EXCLUDED.completed_at " +
            "WHERE receipt.status IS NULL",
            command =>
            {
                Parameter(command, "user", userId, DbType.Int64);
                Parameter(command, "replay", replayId, DbType.String);
                Parameter(command, "status", answer.Status, DbType.Int32);
                Parameter(command, "headers", JsonSerializer.Serialize(answer.Headers), DbType.String);
                Parameter(command, "body", answer.Body, DbType.Binary);
                Parameter(command, "now", now, DbType.DateTimeOffset);
            },
            cancellationToken);
    }

    public async Task<DateTimeOffset?> RenewAsync(
        Guid accountId,
        string replayId,
        DateTimeOffset claimedAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var isolated = context.CreateIsolatedContext();
        var userId = await UserOfAsync(isolated, accountId, cancellationToken);
        now = Stored(now);
        var renewed = await ExecuteAsync(
            isolated,
            $"UPDATE {Receipts} SET created_at = @now " +
            "WHERE user_id = @user AND replay_id = @replay AND status IS NULL AND created_at = @claimed",
            command =>
            {
                Parameter(command, "user", userId, DbType.Int64);
                Parameter(command, "replay", replayId, DbType.String);
                Parameter(command, "claimed", claimedAt, DbType.DateTimeOffset);
                Parameter(command, "now", now, DbType.DateTimeOffset);
            },
            cancellationToken);

        return renewed > 0 ? now : null;
    }

    public async Task ReleaseAsync(
        Guid accountId,
        string replayId,
        DateTimeOffset claimedAt,
        CancellationToken cancellationToken)
    {
        await using var isolated = context.CreateIsolatedContext();
        var userId = await UserOfAsync(isolated, accountId, cancellationToken);
        // Only this delivery's claim: one another delivery took over (a newer claim time) stays.
        await ExecuteAsync(
            isolated,
            $"DELETE FROM {Receipts} " +
            "WHERE user_id = @user AND replay_id = @replay AND status IS NULL AND created_at = @claimed",
            command =>
            {
                Parameter(command, "user", userId, DbType.Int64);
                Parameter(command, "replay", replayId, DbType.String);
                Parameter(command, "claimed", claimedAt, DbType.DateTimeOffset);
            },
            cancellationToken);
    }

    // A time as PostgreSQL keeps it: UTC, to the microsecond.
    private static DateTimeOffset Stored(DateTimeOffset time) =>
        new(time.UtcTicks - time.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000), TimeSpan.Zero);

    private static async Task<long> UserOfAsync(AppDbContext context, Guid accountId, CancellationToken cancellationToken) =>
        await context.UserProfiles.AsNoTracking()
            .Where(profile => profile.PublicId == accountId)
            .Select(profile => (long?)profile.Id)
            .SingleOrDefaultAsync(cancellationToken) ??
        throw new InvalidOperationException("A replay is kept for an account whose profile exists.");

    private static IReadOnlyDictionary<string, string> Headers(string? json) =>
        json is null
            ? new Dictionary<string, string>()
            : JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();

    private static async Task<int> ExecuteAsync(
        AppDbContext context,
        string sql,
        Action<DbCommand> parameters,
        CancellationToken cancellationToken)
    {
        await context.Database.OpenConnectionAsync(cancellationToken);
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        parameters(command);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Parameter(DbCommand command, string name, object value, DbType type)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        parameter.DbType = type;
        command.Parameters.Add(parameter);
    }
}
