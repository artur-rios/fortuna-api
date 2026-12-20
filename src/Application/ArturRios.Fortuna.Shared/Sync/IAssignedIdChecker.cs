namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>Whether the ids a request assigned may name the records it creates.</summary>
public interface IAssignedIdChecker
{
    /// <summary>
    ///     Whether any id of <paramref name="ids" /> is taken for the account whose profile has the public id
    ///     <paramref name="accountId" />: held by another account's record, or by a record of this account other than
    ///     the route's own id (<see cref="AssignedIds.Main" />). The route's own id held by this account is a repeat
    ///     of the create, which its store answers: not taken.
    /// </summary>
    Task<bool> IsTakenAsync(Guid accountId, AssignedIds ids, CancellationToken cancellationToken);
}
