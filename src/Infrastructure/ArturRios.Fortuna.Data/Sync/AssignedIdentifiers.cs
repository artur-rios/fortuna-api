using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Exports;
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
    ///     <paramref name="belongs" /> says is not the route's (a valuation of another investment); what the record
    ///     points at is loaded before <paramref name="belongs" /> looks at it.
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

        if (IsTaken(SyncRoles.Id, holder, userId, resource.Name, createRepeated: true))
        {
            throw new AssignedIdTakenException(main);
        }

        var existing = await context.Set<TEntity>().SingleAsync(item => item.PublicId == main, cancellationToken);
        foreach (var reference in context.Entry(existing).References.Where(reference => !reference.IsLoaded))
        {
            // The store builds its usual answer from the record, and belongs may look at it: what it points at is read.
            await reference.LoadAsync(cancellationToken);
        }

        if (belongs is not null && !belongs(existing))
        {
            throw new AssignedIdTakenException(main);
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

    /// <summary>
    ///     Gives a record a natural key's resolver creates the id assigned to <paramref name="role" />. The resolver
    ///     found no record by the key, so an assigned id the account already holds (<see cref="AssignedIds.Repeated" />)
    ///     names a record that no longer answers to it (renamed by another device, or deleted): creating under it would
    ///     break the public-id index, so the write is refused with <see cref="AssignedIdTakenException" /> (409
    ///     <c>id-taken</c>), which a device can settle, where a 5xx would be retried forever.
    /// </summary>
    public static void ApplyNaturalKey(RecordLifecycleEntity entity, AssignedIds ids, string role)
    {
        if (ids.TryGet(role, out var assigned) && ids.Repeated.Contains(assigned))
        {
            throw new AssignedIdTakenException(assigned);
        }

        Apply(entity, ids, role);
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
    ///     Whether <paramref name="holder" />, the record holding the id assigned to <paramref name="role" />, keeps the
    ///     user <paramref name="userId" /> from creating under it. Another account's record always does. The user's own
    ///     record does not when it is the record the role would name again, a create sent once more:
    ///     <list type="bullet">
    ///         <item>
    ///             the route's own id (<c>id</c>) held by a record of the route's <paramref name="resource" /> (null when
    ///             the caller does not know it: its store decides);
    ///         </item>
    ///         <item>
    ///             a natural key's role (a counterparty, tag or category by name, a statement by card and cycle, an
    ///             occurrence by rule and date) held by a record of the resource the role names: its resolver finds that
    ///             record by its key, so the create makes nothing again;
    ///         </item>
    ///         <item>
    ///             any other derived role (a transfer's legs, an installment's charge) held by a record of the resource
    ///             the role names when <paramref name="createRepeated" />, the route's own id being held by the user
    ///             too: the store answers that earlier application unchanged.
    ///         </item>
    ///     </list>
    ///     Every other record of the user takes the id, a role outside the contract's vocabulary or not in its exact form
    ///     (<see cref="SyncRoles.IsKnown" />) included.
    /// </summary>
    internal static bool IsTaken(
        string role,
        SyncRecordOwner holder,
        long userId,
        string? resource,
        bool createRepeated)
    {
        if (holder.UserId != userId)
        {
            return true;
        }

        if (role == SyncRoles.Id)
        {
            return resource is not null && !string.Equals(holder.Resource, resource, StringComparison.Ordinal);
        }

        // Only the contract's exact form names the record a resolver would find again (counterparty:acme does not).
        if (!SyncRoles.IsKnown(role) ||
            ResourceOf(role) is not { } named ||
            !string.Equals(holder.Resource, named, StringComparison.Ordinal))
        {
            return true;
        }

        return !IsNaturalKey(role) && !createRepeated;
    }

    /// <summary>The resource of the record a derived role names; null for a role outside the vocabulary.</summary>
    private static string? ResourceOf(string role)
    {
        if (role is SyncRoles.Outbound or SyncRoles.Inbound)
        {
            return PersonalDataArchiveCoverage.Transactions.Name;
        }

        if (role == SyncRoles.Transfer)
        {
            return PersonalDataArchiveCoverage.Transfers.Name;
        }

        return Prefix(role) switch
        {
            "charge" or "occurrence" => PersonalDataArchiveCoverage.Transactions.Name,
            "statement" => PersonalDataArchiveCoverage.CreditCardStatements.Name,
            "counterparty" => PersonalDataArchiveCoverage.Counterparties.Name,
            "tag" => PersonalDataArchiveCoverage.Tags.Name,
            "category" => PersonalDataArchiveCoverage.Categories.Name,
            _ => null
        };
    }

    private static bool IsNaturalKey(string role) =>
        Prefix(role) is "statement" or "occurrence" or "counterparty" or "tag" or "category";

    private static string? Prefix(string role)
    {
        var separator = role.IndexOf(':', StringComparison.Ordinal);

        return separator < 0 ? null : role[..separator];
    }
}
