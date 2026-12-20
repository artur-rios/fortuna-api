using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     PostgreSQL's aborts of a transaction that met a concurrent one: the one place that recognizes them (by
///     <see cref="DbException.SqlState" />, so this assembly takes no provider reference), and the one retry of a
///     deadlock that the lock order of the sync journal leaves possible.
/// </summary>
public static class SyncDeadlock
{
    public const string DeadlockDetected = "40P01";
    public const string SerializationFailure = "40001";

    /// <summary>A deadlock abort (<c>40P01</c>) anywhere in the exception's inner-exception chain.</summary>
    public static bool IsDeadlock(Exception exception) => HasSqlState(exception, DeadlockDetected);

    /// <summary>A deadlock or serialization failure anywhere in the chain: the work may run again as it was.</summary>
    public static bool IsConcurrencyAbort(Exception exception) =>
        HasSqlState(exception, DeadlockDetected) || HasSqlState(exception, SerializationFailure);

    /// <summary>
    ///     Runs <paramref name="attempt" /> with 1; when a deadlock aborted it, logs a warning and runs it with 2. A
    ///     second deadlock, and every other failure, propagates. Each attempt must start from fresh state: the aborted
    ///     one's transaction was rolled back.
    /// </summary>
    public static async Task<T> RetryOnceAsync<T>(Func<int, Task<T>> attempt, ILogger? logger = null)
    {
        try
        {
            return await attempt(1);
        }
        catch (Exception exception) when (IsDeadlock(exception))
        {
            logger?.LogWarning(exception, "A database deadlock aborted the work; it runs once more");
        }

        return await attempt(2);
    }

    /// <inheritdoc cref="RetryOnceAsync{T}" />
    public static Task RetryOnceAsync(Func<int, Task> attempt, ILogger? logger = null) =>
        RetryOnceAsync<bool>(async number =>
        {
            await attempt(number);

            return true;
        }, logger);

    private static bool HasSqlState(Exception exception, string state)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: { } found } && string.Equals(found, state, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
