using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     Finds who holds each assigned id (<see cref="SyncResources.FindAsync" />) and asks
///     <see cref="AssignedIdentifiers.IsTaken" />, the one rule, whether any of them is taken. Works on either provider,
///     whatever the sync setting.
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

        return holders.Any(holder =>
            AssignedIdentifiers.IsTaken(holder.Key, holder.Value, userId, ids, resource: null));
    }
}
