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
    ///     is: a repeat of the create, which the store answers unchanged (FR-SY-12). With sync on, the answer names the
    ///     record at its current version (<see cref="SyncRequest.Observed" />), so the device settles its create. Null
    ///     when no record holds the id or none was assigned. Throws <see cref="AssignedIdTakenException" /> when the id
    ///     names another account's record, another resource of the user, or a record of the resource that
    ///     <paramref name="belongs" /> says is not the route's (a valuation of another investment).
    /// </summary>
    public static async Task<TEntity?> FindExistingAsync<TEntity>(
        AppDbContext context,
        AssignedIds ids,
        long userId,
        CancellationToken cancellationToken,
        Func<TEntity, bool>? belongs = null)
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
        if (belongs is not null && !belongs(existing))
        {
            throw new AssignedIdTakenException(main);
        }

        foreach (var reference in context.Entry(existing).References.Where(reference => !reference.IsLoaded))
        {
            // The store builds its usual answer from the record: what it points at is read too.
            await reference.LoadAsync(cancellationToken);
        }

        await ObserveAsync(context, userId, main, cancellationToken);

        return existing;
    }

    /// <summary>
    ///     Records that <paramref name="role" />'s record is the server's existing <paramref name="serverId" /> (a natural
    ///     key, FR-SY-13): <c>Fortuna-Superseded</c> maps the assigned id to it and, with sync on,
    ///     <c>Fortuna-Versions</c> names it at its current version. Nothing when the role was not assigned.
    /// </summary>
    public static async Task SupersedeAsync(
        AppDbContext context,
        AssignedIds ids,
        string role,
        long userId,
        Guid serverId,
        CancellationToken cancellationToken)
    {
        if (!ids.TryGet(role, out _))
        {
            return;
        }

        ids.Supersede(role, serverId);
        await ObserveAsync(context, userId, serverId, cancellationToken);
    }

    /// <summary>
    ///     With sync on, names <paramref name="publicId" />, a record the request answers without changing it, at its
    ///     current version through the journal's one version read.
    /// </summary>
    private static async Task ObserveAsync(
        AppDbContext context,
        long userId,
        Guid publicId,
        CancellationToken cancellationToken)
    {
        if (context.SyncJournal is not { Enabled: true } journal || journal.Requests.Current is not { } request)
        {
            return;
        }

        request.Observed(publicId, await journal.CurrentVersionAsync(context, userId, publicId, cancellationToken));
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
