using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     Finds who holds each assigned id (<see cref="SyncResources.FindAsync" />) and asks
///     <see cref="AssignedIdentifiers.IsTaken" />, the one rule, whether any of them is taken. When none is, the held ones
///     are a repeated create's: they are noted on the ids (<see cref="AssignedIds.NoteRepeated" />), so the answer names
///     them. Works on either provider, whatever the sync setting.
/// </summary>
public sealed class EfAssignedIdChecker(AppDbContext context) : IAssignedIdChecker
{
    public async Task<bool> IsTakenAsync(Guid accountId, AssignedIds ids, CancellationToken cancellationToken)
    {
        if (ids.All.Count == 0)
        {
            return false;
        }

        var holders = await SyncResources.FindAsync(context, ids.All.Values.ToArray(), cancellationToken);
        if (holders.Count == 0)
        {
            return false;
        }

        // Without a profile no record is the account's own: every held id is another account's.
        var userId = await context.UserProfiles
            .Where(profile => profile.PublicId == accountId)
            .Select(profile => (long?)profile.Id)
            .SingleOrDefaultAsync(cancellationToken) ?? long.MinValue;

        var createRepeated = ids.Main is { } main && holders.TryGetValue(main, out var route) && route.UserId == userId;
        var taken = ids.All.Any(role =>
            holders.TryGetValue(role.Value, out var holder) &&
            AssignedIdentifiers.IsTaken(role.Key, holder, userId, resource: null, createRepeated));
        if (!taken)
        {
            // None is taken, so every held one is the account's own record of a create sent again.
            ids.NoteRepeated(holders.Keys);
        }

        return taken;
    }
}
