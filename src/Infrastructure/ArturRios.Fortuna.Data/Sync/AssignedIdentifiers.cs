using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Lifecycle;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     Creates under the ids a request assigned (<c>Fortuna-Assigned-Ids</c>, FR-SY-10), whatever the sync setting:
///     the one place that decides whether an assigned id is taken, the lookup of a repeated create's record, and the
///     assignment itself.
/// </summary>
public static class AssignedIdentifiers
{
    /// <summary>
    ///     The user's <typeparamref name="TEntity" /> under the route's own id (<see cref="AssignedIds.Main" />), as it
    ///     is: a repeat of the create, which the store answers unchanged (FR-SY-12). Null when no record holds the id or
    ///     none was assigned. Throws <see cref="AssignedIdTakenException" /> when the id names another account's record
    ///     or another resource of the user.
    /// </summary>
    public static async Task<TEntity?> FindExistingAsync<TEntity>(
        AppDbContext context,
        AssignedIds ids,
        long userId,
        CancellationToken cancellationToken)
        where TEntity : RecordLifecycleEntity
    {
        if (ids.Main is not { } main)
        {
            return null;
        }

        if (!SyncResources.TryGet(typeof(TEntity), out var resource))
        {
            throw new InvalidOperationException($"{typeof(TEntity).Name} is not a sync resource.");
        }

        var holders = await SyncResources.FindAsync(context, [main], cancellationToken);
        if (!holders.TryGetValue(main, out var holder))
        {
            return null;
        }

        if (IsTaken(main, holder, userId, ids, resource.Name))
        {
            throw new AssignedIdTakenException(main);
        }

        var existing = await context.Set<TEntity>().SingleAsync(item => item.PublicId == main, cancellationToken);
        foreach (var reference in context.Entry(existing).References.Where(reference => !reference.IsLoaded))
        {
            // The store builds its usual answer from the record: what it points at is read too.
            await reference.LoadAsync(cancellationToken);
        }

        return existing;
    }

    /// <summary>Gives a new record the id assigned to <paramref name="role" />, when the request assigned one.</summary>
    public static void Apply(RecordLifecycleEntity entity, AssignedIds ids, string role)
    {
        if (ids.TryGet(role, out var id))
        {
            entity.AssignPublicId(id);
        }
    }

    /// <summary>
    ///     Whether <paramref name="holder" />, the record holding the assigned <paramref name="id" />, keeps the user
    ///     <paramref name="userId" /> from creating under it: another account's record always does; the user's own
    ///     record does unless it is the route's own id (a repeat) of the route's <paramref name="resource" /> (null when
    ///     the caller does not know the route's resource: its store decides).
    /// </summary>
    internal static bool IsTaken(Guid id, SyncRecordOwner holder, long userId, AssignedIds ids, string? resource) =>
        holder.UserId != userId ||
        id != ids.Main ||
        (resource is not null && !string.Equals(holder.Resource, resource, StringComparison.Ordinal));
}
