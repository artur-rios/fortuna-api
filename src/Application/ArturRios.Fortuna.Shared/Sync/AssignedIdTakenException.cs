namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     An id a request assigned is already held by another record (another account's, or another resource of the
///     account): the write is refused with <c>409 id-taken</c>, and the answer never names the record that holds it.
/// </summary>
public sealed class AssignedIdTakenException(Guid assignedId)
    : Exception($"The assigned id {assignedId:D} is already used by another record.")
{
    public Guid AssignedId { get; } = assignedId;

    /// <summary>Whether <paramref name="exception" /> is this refusal or wraps one (a save can wrap what it raised).</summary>
    public static bool IsIn(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is AssignedIdTakenException)
            {
                return true;
            }
        }

        return false;
    }
}
