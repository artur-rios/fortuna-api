namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     A write expected its record at a version the record has moved past (<c>If-Match</c> older than the journal):
///     the write is refused and nothing it did commits.
/// </summary>
public sealed class SyncVersionMismatchException(Guid publicId, long current)
    : Exception($"Record {publicId:D} changed since the version the write expected; it is at {current}.")
{
    public Guid PublicId { get; } = publicId;
    public long Current { get; } = current;

    /// <summary>Whether <paramref name="exception" /> is a mismatch or wraps one (a save can wrap what it raised).</summary>
    public static bool IsIn(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SyncVersionMismatchException)
            {
                return true;
            }
        }

        return false;
    }
}
