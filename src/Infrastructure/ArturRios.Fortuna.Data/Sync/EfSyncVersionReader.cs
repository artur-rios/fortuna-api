using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     Reads a record's version outside a write, through the journal's own read
///     (<see cref="SyncJournalWriter.CurrentVersionAsync" />, the one the save checks again under the counter lock), so
///     the two never disagree on what a version is. PostgreSQL only: it is read with sync on.
/// </summary>
public sealed class EfSyncVersionReader(AppDbContext context, SyncJournalWriter journal) : ISyncVersionReader
{
    public async Task<long> CurrentAsync(Guid accountId, Guid publicId, CancellationToken cancellationToken)
    {
        var userId = await context.UserProfiles
            .Where(profile => profile.PublicId == accountId)
            .Select(profile => (long?)profile.Id)
            .SingleOrDefaultAsync(cancellationToken);

        return userId is { } user
            ? await journal.CurrentVersionAsync(context, user, publicId, cancellationToken)
            : 0;
    }
}
